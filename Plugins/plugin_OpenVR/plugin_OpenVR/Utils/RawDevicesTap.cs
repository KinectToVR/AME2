using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Amethyst.Contract;

namespace plugin_OpenVR.Utils;

/// <summary>
///     DynamicHub provider exposing pre-hook external SteamVR devices (HMD, Left/Right Controllers,
///     Generic Trackers) captured from 00Amethyst's RawExternalDevices[64] SHM tap.
/// </summary>
public sealed class RawDevicesTapProvider : ITrackingDeviceProvider
{
    private readonly ShmTransport _transport;
    private readonly object _sync = new();
    private readonly Dictionary<string, RawExternalTrackingDevice> _devicesByKey = new(StringComparer.OrdinalIgnoreCase);

    public RawDevicesTapProvider(ShmTransport transport)
    {
        _transport = transport;
    }

    public DeviceDiscoveryMode DiscoveryMode => DeviceDiscoveryMode.DynamicHub;
    public ObservableCollection<ITrackingDevice> Devices { get; } = [];
    public object ProviderSettingsRoot => null;
    public bool SupportsMultipleDevices => true;

    public Task OnLoad() => Task.CompletedTask;

    public Task<ITrackingDevice> CreateDeviceAsync(string savedSerial = null, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(savedSerial))
            return Task.FromResult<ITrackingDevice>(null);

        lock (_sync)
        {
            return Task.FromResult<ITrackingDevice>(
                _devicesByKey.TryGetValue(savedSerial, out var dev) ? dev : null);
        }
    }

    public Task RemoveDeviceAsync(ITrackingDevice device, CancellationToken ct = default) => Task.CompletedTask;

    public Task Shutdown()
    {
        lock (_sync)
        {
            _devicesByKey.Clear();
            Devices.Clear();
        }
        return Task.CompletedTask;
    }

    /// <summary>
    ///     Reconciles the DynamicHub Devices collection against the latest external device topology.
    /// </summary>
    public void SyncDiscoveredDevices(IReadOnlyList<InterceptableDeviceInfo> discovered)
    {
        if (discovered is null) return;

        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        lock (_sync)
        {
            foreach (var info in discovered)
            {
                seenKeys.Add(info.TargetKey);
                if (_devicesByKey.TryGetValue(info.TargetKey, out var existing))
                {
                    existing.UpdateMetadata(info);
                }
                else
                {
                    var created = new RawExternalTrackingDevice(_transport, info);
                    _devicesByKey[info.TargetKey] = created;
                    Devices.Add(created);
                }
            }

            // Remove devices that disappeared from SteamVR
            var toRemove = new List<string>();
            foreach (var kv in _devicesByKey)
            {
                if (!seenKeys.Contains(kv.Key))
                    toRemove.Add(kv.Key);
            }

            foreach (var key in toRemove)
            {
                var dev = _devicesByKey[key];
                _devicesByKey.Remove(key);
                Devices.Remove(dev);
            }
        }
    }

    /// <summary>
    ///     Updates all tapped devices from RawExternalDevices[64] SHM slots.
    /// </summary>
    public void UpdateAllFromShm()
    {
        if (_transport is null || !_transport.IsMapped) return;

        lock (_sync)
        {
            foreach (var dev in _devicesByKey.Values)
                dev.Update();
        }
    }
}

/// <summary>
///     Read-only ITrackingDevice representing a single pre-hook external SteamVR device.
/// </summary>
public sealed class RawExternalTrackingDevice : ITrackingDevice
{
    private const long StaleSampleUs = 150_000;

    private readonly ShmTransport _transport;
    private InterceptableDeviceInfo _info;
    private readonly TrackedJoint _joint;

    public RawExternalTrackingDevice(ShmTransport transport, InterceptableDeviceInfo info)
    {
        _transport = transport;
        _info = info;
        _joint = new TrackedJoint
        {
            Name = info.DisplayName,
            Role = MapJointRole(info.Class),
            TrackingState = TrackedJointState.StateNotTracked,
            PositionConfidence = 0f,
            OrientationConfidence = 0f
        };
        TrackedJoints = [_joint];
    }

    public ObservableCollection<TrackedJoint> TrackedJoints { get; }

    public bool IsInitialized => _transport is { IsMapped: true } && _transport.IsDriverAlive();
    public bool IsSkeletonTracked => _joint.TrackingState != TrackedJointState.StateNotTracked;
    public bool IsPositionFilterBlockingEnabled => true;
    public bool IsPhysicsOverrideEnabled => true;
    public bool IsSelfUpdateEnabled => false;
    public bool IsFlipSupported => false;
    public bool IsAppOrientationSupported => false;
    public object SettingsInterfaceRoot => null;
    public int DeviceStatus => IsInitialized ? 0 : -1;
    public string DeviceStatusString => IsInitialized ? "Success\nI_OK\nPre-hook SHM tap active." : "Not Connected\nE_DISCONNECTED\n00Amethyst SHM not active.";
    public Uri ErrorDocsUri => null;

    public string Serial => _info.TargetKey;
    public string HardwareSerial => _info.Serial;
    public string DisplayName => _info.DisplayName;
    public TrackerPresetId DefaultRecommendedPreset => TrackerPresetId.Custom;
    public bool IsReadOnlySource => true;

    public uint RuntimeDeviceId => _info.RuntimeDeviceId;
    public int RawTrackingResult { get; private set; }
    public bool RawPoseValid { get; private set; }
    public bool IsNullDriver { get; private set; }

    public void UpdateMetadata(InterceptableDeviceInfo info)
    {
        _info = info;
    }

    public Task OnLoad() => Task.CompletedTask;
    public Task Initialize() => Task.CompletedTask;
    public Task Shutdown() => Task.CompletedTask;
    public void SignalJoint(int jointId) { }

    public unsafe void Update()
    {
        if (_transport is null || !_transport.IsMapped)
        {
            MarkNotTracked();
            return;
        }

        if (!_transport.TryReadRawExternalDevice(_info.RuntimeDeviceId, out var slot))
            return; // Keep previous sample on momentary seqlock contention

        bool connected = (slot.Flags & ShmConstants.RawFlagConnected) != 0u;
        bool poseValid = (slot.Flags & ShmConstants.RawFlagPoseValid) != 0u;
        bool isNull = (slot.Flags & ShmConstants.RawFlagIsNullDriver) != 0u;
        long ageUs = ShmTransport.GetMonotonicTimeUs() - slot.TimestampUs;

        RawTrackingResult = slot.TrackingResult;
        RawPoseValid = poseValid;
        IsNullDriver = isNull;

        _joint.Position = new Vector3(slot.PosRawWorld[0], slot.PosRawWorld[1], slot.PosRawWorld[2]);
        var q = new Quaternion(slot.RotRawWorld[0], slot.RotRawWorld[1], slot.RotRawWorld[2], slot.RotRawWorld[3]);
        _joint.Orientation = q.LengthSquared() > 1e-8f ? Quaternion.Normalize(q) : Quaternion.Identity;
        _joint.Velocity = new Vector3(slot.VelRawWorld[0], slot.VelRawWorld[1], slot.VelRawWorld[2]);
        _joint.AngularVelocity = new Vector3(slot.AngVelRawWorld[0], slot.AngVelRawWorld[1], slot.AngVelRawWorld[2]);

        // Exact PLAN.md §3.4 confidence mapping:
        if (!connected || ageUs > StaleSampleUs)
        {
            MarkNotTracked();
        }
        else if (slot.TrackingResult == 200 && poseValid) // TrackingResult_Running_OK
        {
            _joint.TrackingState = TrackedJointState.StateTracked;
            _joint.PositionConfidence = 1.0f;
            _joint.OrientationConfidence = 1.0f;
        }
        else if (slot.TrackingResult == 201 && poseValid) // TrackingResult_Running_OutOfRange
        {
            _joint.TrackingState = TrackedJointState.StateInferred;
            _joint.PositionConfidence = 0.25f;
            _joint.OrientationConfidence = 1.0f;
        }
        else if (slot.TrackingResult == 300) // TrackingResult_Fallback_RotationOnly
        {
            _joint.TrackingState = TrackedJointState.StateInferred;
            _joint.PositionConfidence = 0.0f;
            _joint.OrientationConfidence = 1.0f;
        }
        else
        {
            MarkNotTracked();
        }
    }

    private void MarkNotTracked()
    {
        _joint.TrackingState = TrackedJointState.StateNotTracked;
        _joint.PositionConfidence = 0f;
        _joint.OrientationConfidence = 0f;
    }

    private static TrackedJointType MapJointRole(InterceptDeviceClass cls) => cls switch
    {
        InterceptDeviceClass.Hmd => TrackedJointType.JointHead,
        InterceptDeviceClass.LeftController => TrackedJointType.JointHandLeft,
        InterceptDeviceClass.RightController => TrackedJointType.JointHandRight,
        _ => TrackedJointType.JointManual
    };
}
