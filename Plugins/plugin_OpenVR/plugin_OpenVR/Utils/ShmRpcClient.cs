using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Amethyst.Contract;

namespace plugin_OpenVR.Utils;

/// <summary>
///     High-level managed endpoint client over <see cref="ShmTransport"/>.
///     Writes hot tracker/override/input state directly to seqlock data planes
///     and sends cold lifecycle commands over the SPSC control ring.
/// </summary>
public sealed class ShmRpcClient : IDisposable
{
    private readonly ShmTransport _transport;
    private readonly SemaphoreSlim _cmdLock = new(1, 1);
    private int _nextRequestId;

    // Cached controller input state for Left (0) and Right (1) hands
    private readonly uint[] _boolMasks = new uint[2];
    private readonly float[,] _scalars = new float[2, 4];
    private readonly ulong[] _epochs = new ulong[2];
    private readonly object _inputLock = new();

    public ShmRpcClient(ShmTransport transport)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
    }

    public ShmTransport Transport => _transport;

    public bool IsDriverAlive => _transport.IsDriverAlive();
    public bool HooksActive => _transport.IsDriverAlive() && _transport.HooksActive;
    public bool NullHmdActive => _transport.IsDriverAlive() && _transport.NullHmdActive;

    public void PulseHostHeartbeat()
    {
        _transport.UpdateHostHeartbeat();
    }

    public unsafe void WriteVirtualTrackerPose(TrackerBase tracker, bool standableMode)
    {
        if (tracker is null || !_transport.IsMapped) return;
        int roleIdx = (int)tracker.Role;
        if (roleIdx < 0 || roleIdx >= ShmConstants.MaxVirtualTrackers) return;

        // Preserve 3-state semantics: NotTracked vs Inferred vs Tracked
        bool poseValid = standableMode
            ? tracker.TrackingState == TrackedJointState.StateTracked
            : tracker.TrackingState != TrackedJointState.StateNotTracked;

        uint flags = 0u;
        if (tracker.ConnectionState) flags |= ShmConstants.VtFlagConnected;
        if (poseValid) flags |= ShmConstants.VtFlagPoseValid;
        if (standableMode) flags |= ShmConstants.VtFlagStandable;
        if (tracker.TrackingState == TrackedJointState.StateInferred) flags |= ShmConstants.VtFlagStateInferred;

        var slot = new ShmVirtualTrackerSlot
        {
            TimestampUs = ShmTransport.GetMonotonicTimeUs()
        };

        slot.Pos[0] = tracker.Position.X;
        slot.Pos[1] = tracker.Position.Y;
        slot.Pos[2] = tracker.Position.Z;

        var q = tracker.Orientation;
        if (q.LengthSquared() < 1e-8f) q = Quaternion.Identity;
        slot.Rot[0] = q.X;
        slot.Rot[1] = q.Y;
        slot.Rot[2] = q.Z;
        slot.Rot[3] = q.W;

        if (tracker.Velocity is { } vel)
        {
            flags |= ShmConstants.VtFlagHasVelocity;
            slot.Vel[0] = vel.X;
            slot.Vel[1] = vel.Y;
            slot.Vel[2] = vel.Z;
        }

        if (tracker.Acceleration is { } acc)
        {
            flags |= ShmConstants.VtFlagHasAcceleration;
            slot.Acc[0] = acc.X;
            slot.Acc[1] = acc.Y;
            slot.Acc[2] = acc.Z;
        }

        if (tracker.AngularVelocity is { } angVel)
        {
            flags |= ShmConstants.VtFlagHasAngVelocity;
            slot.AngVel[0] = angVel.X;
            slot.AngVel[1] = angVel.Y;
            slot.AngVel[2] = angVel.Z;
        }

        if (tracker.AngularAcceleration is { } angAcc)
        {
            flags |= ShmConstants.VtFlagHasAngAccel;
            slot.AngAcc[0] = angAcc.X;
            slot.AngAcc[1] = angAcc.Y;
            slot.AngAcc[2] = angAcc.Z;
        }

        slot.Flags = flags;

        _transport.WriteVirtualTracker(roleIdx, slot);
        _transport.SetActiveTrackerMaskBit(roleIdx, tracker.ConnectionState);
    }

    public unsafe void WritePoseOverride(in PoseOverrideCommand command)
    {
        if (!_transport.IsMapped || command.RuntimeDeviceId >= ShmConstants.MaxOpenVrDevices)
            return;

        uint flags = ShmConstants.OvFlagEnabled;
        if (command.ForceValid) flags |= ShmConstants.OvFlagForceValid;

        var slot = new ShmPoseOverrideSlot
        {
            ChannelMask = (uint)command.Channels,
            Flags = flags,
            BlendAlpha = Math.Clamp(command.BlendAlpha, 0f, 1f),
            TimestampUs = ShmTransport.GetMonotonicTimeUs()
        };

        slot.PosRawWorld[0] = command.PositionRawWorld.X;
        slot.PosRawWorld[1] = command.PositionRawWorld.Y;
        slot.PosRawWorld[2] = command.PositionRawWorld.Z;

        var q = command.OrientationRawWorld;
        if (q.LengthSquared() < 1e-8f) q = Quaternion.Identity;
        slot.RotRawWorld[0] = q.X;
        slot.RotRawWorld[1] = q.Y;
        slot.RotRawWorld[2] = q.Z;
        slot.RotRawWorld[3] = q.W;

        slot.VelRawWorld[0] = command.VelocityRawWorld.X;
        slot.VelRawWorld[1] = command.VelocityRawWorld.Y;
        slot.VelRawWorld[2] = command.VelocityRawWorld.Z;

        _transport.WritePoseOverride(command.RuntimeDeviceId, slot);
        _transport.SetActiveOverrideMaskBit(command.RuntimeDeviceId, command.BlendAlpha > 0f);
    }

    public void UpdateControllerInputBoolean(TrackerType handRole, string actionGuid, bool value)
    {
        int hand = handRole == TrackerType.TrackerLeftHand ? 0 : handRole == TrackerType.TrackerRightHand ? 1 : -1;
        if (hand < 0 || !_transport.IsMapped) return;

        lock (_inputLock)
        {
            switch (actionGuid)
            {
                // System / Menu
                case "1A3ABE96-B1B3-4ABF-9969-C87BB15B2C13":
                case "6169CB90-4997-4266-AC33-83FF3FEF16AA":
                    SetBoolBit(hand, ShmConstants.InputBoolSystemClick, value);
                    break;
                // Trigger
                case "54B78337-23B6-4E36-A9C8-047061FB9256":
                case "CC84BF86-6846-4A7D-9111-7919F22D0FA7":
                    _scalars[hand, ShmConstants.InputScalarTrigger] = value ? 1f : 0f;
                    SetBoolBit(hand, ShmConstants.InputBoolTriggerTouch, value);
                    break;
                // Grip
                case "36DE93FB-01DD-4DEC-ACE6-E9ADD96027B7":
                case "65EAFD83-C5D6-496F-BA3C-7FB0F9FED824":
                    _scalars[hand, ShmConstants.InputScalarGrip] = value ? 1f : 0f;
                    SetBoolBit(hand, ShmConstants.InputBoolGripTouch, value);
                    break;
                // X / A
                case "DAE6AD34-B3E4-46D0-AFEE-1CACFB1387A1":
                case "98279522-D951-4EAC-9705-71EB5A9151D0":
                    SetBoolBit(hand, ShmConstants.InputBoolPrimaryClick, value);
                    SetBoolBit(hand, ShmConstants.InputBoolPrimaryTouch, value);
                    break;
                // Y / B
                case "130B197B-EFC9-4A3A-9D3F-91A35BB83291":
                case "1D7238C7-3391-44BA-B40F-5F33AEE64114":
                    SetBoolBit(hand, ShmConstants.InputBoolSecondaryClick, value);
                    SetBoolBit(hand, ShmConstants.InputBoolSecondaryTouch, value);
                    break;
                default:
                    return;
            }

            FlushControllerInputLocked(hand);
        }
    }

    public void UpdateControllerInputScalar(TrackerType handRole, string actionGuid, float value)
    {
        int hand = handRole == TrackerType.TrackerLeftHand ? 0 : handRole == TrackerType.TrackerRightHand ? 1 : -1;
        if (hand < 0 || !_transport.IsMapped) return;

        lock (_inputLock)
        {
            switch (actionGuid)
            {
                case "54B78337-23B6-4E36-A9C8-047061FB9256":
                case "CC84BF86-6846-4A7D-9111-7919F22D0FA7":
                    _scalars[hand, ShmConstants.InputScalarTrigger] = value;
                    SetBoolBit(hand, ShmConstants.InputBoolTriggerTouch, value >= 0.5f);
                    break;
                case "36DE93FB-01DD-4DEC-ACE6-E9ADD96027B7":
                case "65EAFD83-C5D6-496F-BA3C-7FB0F9FED824":
                    _scalars[hand, ShmConstants.InputScalarGrip] = value;
                    SetBoolBit(hand, ShmConstants.InputBoolGripTouch, value >= 0.5f);
                    break;
                case "5F519116-9A5C-48BA-9693-D9A3741AF0AB":
                case "46CD8C05-16F6-42D5-9265-133E57E0933B":
                    _scalars[hand, ShmConstants.InputScalarJoyX] = value;
                    SetBoolBit(hand, ShmConstants.InputBoolJoystickTouch,
                        MathF.Abs(value) > 0.01f || MathF.Abs(_scalars[hand, ShmConstants.InputScalarJoyY]) > 0.01f);
                    break;
                case "FF80F249-7F8D-4FA1-AC88-B9A1F5D623CB":
                case "14E62950-A538-422E-B688-82CCB5B1E179":
                    _scalars[hand, ShmConstants.InputScalarJoyY] = value;
                    SetBoolBit(hand, ShmConstants.InputBoolJoystickTouch,
                        MathF.Abs(value) > 0.01f || MathF.Abs(_scalars[hand, ShmConstants.InputScalarJoyX]) > 0.01f);
                    break;
                default:
                    return;
            }

            FlushControllerInputLocked(hand);
        }
    }

    private void SetBoolBit(int hand, uint bit, bool value)
    {
        if (value) _boolMasks[hand] |= bit;
        else _boolMasks[hand] &= ~bit;
    }

    private unsafe void FlushControllerInputLocked(int hand)
    {
        _epochs[hand]++;
        var slot = new ShmControllerInputSlot
        {
            BoolMask = _boolMasks[hand],
            Epoch = _epochs[hand]
        };
        slot.Scalars[0] = _scalars[hand, 0];
        slot.Scalars[1] = _scalars[hand, 1];
        slot.Scalars[2] = _scalars[hand, 2];
        slot.Scalars[3] = _scalars[hand, 3];
        _transport.WriteControllerInput(hand, slot);
    }

    #region Cold SPSC Commands

    public Task<bool> SetTrackerStateAsync(TrackerBase tracker, bool standableMode, CancellationToken ct = default)
    {
        if (tracker is null) return Task.FromResult(false);

        // Also update data plane immediately so first RunFrame sees latest state
        WriteVirtualTrackerPose(tracker, standableMode);

        // Head tracker uses PoseOverride on HMD index 0 rather than spawning a BodyTracker
        if (tracker.Role == TrackerType.TrackerHead)
            return SetInterceptEnabledAsync(0, tracker.ConnectionState, ct);

        var cmd = new ShmCommand
        {
            OpCode = ShmConstants.CmdSetTrackerState,
            Arg0 = (uint)tracker.Role,
            Arg1 = (tracker.ConnectionState ? 1u : 0u) | (standableMode ? 2u : 0u)
        };
        cmd.SetPayloadUtf8(tracker.Serial);
        return SendCommandAndWaitOkAsync(cmd, TimeSpan.FromMilliseconds(500), ct);
    }

    public Task<bool> RequestVrRestartAsync(string reason, CancellationToken ct = default)
    {
        var cmd = new ShmCommand
        {
            OpCode = ShmConstants.CmdRequestVrRestart
        };
        cmd.SetPayloadUtf8(reason ?? string.Empty);
        return SendCommandAndWaitOkAsync(cmd, TimeSpan.FromMilliseconds(500), ct);
    }

    public async Task<bool> SetInterceptEnabledAsync(uint runtimeDeviceId, bool enabled, CancellationToken ct = default)
    {
        if (runtimeDeviceId >= ShmConstants.MaxOpenVrDevices || !_transport.IsMapped)
            return false;

        // Update override mask immediately and clear override slot if disabling
        _transport.SetActiveOverrideMaskBit(runtimeDeviceId, enabled);
        if (!enabled)
        {
            var cleared = new ShmPoseOverrideSlot
            {
                ChannelMask = 0u,
                Flags = 0u,
                BlendAlpha = 0f,
                TimestampUs = ShmTransport.GetMonotonicTimeUs()
            };
            _transport.WritePoseOverride(runtimeDeviceId, cleared);
        }

        var cmd = new ShmCommand
        {
            OpCode = ShmConstants.CmdSetInterceptEnabled,
            Arg0 = runtimeDeviceId,
            Arg1 = enabled ? 1u : 0u
        };
        return await SendCommandAndWaitOkAsync(cmd, TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
    }

    public Task<bool> RefreshDeviceMetaAsync(CancellationToken ct = default)
    {
        var cmd = new ShmCommand
        {
            OpCode = ShmConstants.CmdRefreshDeviceMeta
        };
        return SendCommandAndWaitOkAsync(cmd, TimeSpan.FromMilliseconds(500), ct);
    }

    public async Task<ShmResponse?> SendCommandAsync(ShmCommand cmd, TimeSpan timeout, CancellationToken ct = default)
    {
        if (!_transport.IsMapped) return null;

        await _cmdLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Drain any stale responses first
            while (_transport.TryDequeueResponse(out _)) { }

            uint reqId = (uint)Interlocked.Increment(ref _nextRequestId);
            if (reqId == 0) reqId = (uint)Interlocked.Increment(ref _nextRequestId);
            cmd.RequestId = reqId;

            long deadlineUs = ShmTransport.GetMonotonicTimeUs() + (long)(timeout.TotalMilliseconds * 1000.0);

            // Retry enqueue briefly if ring is temporarily full
            while (!_transport.TryEnqueueCommand(cmd))
            {
                if (ct.IsCancellationRequested || ShmTransport.GetMonotonicTimeUs() >= deadlineUs)
                    return null;
                await Task.Delay(1, ct).ConfigureAwait(false);
            }

            // Wait for matching RequestId response
            while (ShmTransport.GetMonotonicTimeUs() < deadlineUs)
            {
                if (ct.IsCancellationRequested)
                    return null;

                while (_transport.TryDequeueResponse(out var resp))
                {
                    if (resp.RequestId == reqId)
                        return resp;
                }

                await Task.Delay(2, ct).ConfigureAwait(false);
            }

            return null;
        }
        finally
        {
            _cmdLock.Release();
        }
    }

    private async Task<bool> SendCommandAndWaitOkAsync(ShmCommand cmd, TimeSpan timeout, CancellationToken ct)
    {
        var resp = await SendCommandAsync(cmd, timeout, ct).ConfigureAwait(false);
        return resp is { StatusCode: 0 };
    }

    #endregion

    public void Dispose()
    {
        _cmdLock.Dispose();
    }
}
