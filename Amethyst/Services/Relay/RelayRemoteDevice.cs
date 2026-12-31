using System.Collections.ObjectModel;
using Amethyst.Contract;
using Avalonia;
using Avalonia.Threading;

namespace Amethyst.Services.Relay;

internal interface IDeviceOriginSubtitle
{
    string OriginSubtitle { get; }
    string DetailSubtitle { get; }
}

public sealed class RelayRemoteDevice : ITrackingDevice, IDeviceOriginSubtitle
{
    private readonly object _poseLock = new();
    private readonly List<TrackedJoint> _jointList = [];

    private object _settingsInterfaceRoot;
    private bool _isConnected;
    private bool _isPaused;
    private int _remoteDeviceStatus = -1;
    private string _remoteDeviceStatusString = string.Empty;
    private string _disconnectReason = string.Empty;
    private bool _isSkeletonTracked;

    public static Func<RelayRemoteDevice, object> SettingsViewFactory { get; set; }

    public RelayRemoteDevice(
        string connectionId,
        string host,
        int port,
        string senderInstanceId,
        string senderDisplayName,
        RelayDeviceManifest manifest,
        RelayReceiverClient client)
    {
        ConnectionId = connectionId ?? throw new ArgumentNullException(nameof(connectionId));
        Host = host ?? string.Empty;
        Port = port;
        SenderInstanceId = senderInstanceId ?? string.Empty;
        SenderDisplayName = senderDisplayName ?? string.Empty;
        Client = client;

        if (manifest is null)
        {
            IsPendingPlaceholder = true;
            RemoteDeviceKey = string.Empty;
            Serial = $"pending::{ConnectionId}";
            DisplayName = $"Relay ({Host}:{Port})";
            _isConnected = false;
        }
        else
        {
            IsPendingPlaceholder = false;
            RemoteDeviceKey = manifest.RemoteDeviceKey ?? string.Empty;
            Serial = $"{SenderInstanceId}/{RemoteDeviceKey}";
            ApplyManifest(manifest);
        }
    }

    public string ConnectionId { get; }
    public string SenderInstanceId { get; private set; }
    public string RemoteDeviceKey { get; }
    public ushort SlotId { get; private set; }
    public bool IsPendingPlaceholder { get; }
    public RelayReceiverClient Client { get; internal set; }

    public string Host { get; private set; }
    public int Port { get; private set; }
    public string SenderDisplayName { get; private set; }
    public string OriginPluginName { get; private set; } = string.Empty;
    public string VariantName { get; private set; } = string.Empty;
    public string DeviceFamilyId { get; private set; } = string.Empty;
    public string VariantId { get; private set; } = string.Empty;
    public long LastFrameTimestampUs { get; private set; }

    public event Action StateChanged;

    public string OriginSubtitle =>
        $"Relay / {(string.IsNullOrWhiteSpace(SenderDisplayName) ? Host : SenderDisplayName)}";

    public string DetailSubtitle =>
        string.IsNullOrWhiteSpace(SenderDisplayName)
            ? $"{Host}:{Port}"
            : $"{SenderDisplayName} ({Host}:{Port})";

    // === ITrackingDevice ===

    public ObservableCollection<TrackedJoint> TrackedJoints { get; } = [];

    public bool IsInitialized => _isConnected && !_isPaused;

    public bool IsSkeletonTracked => _isConnected && !_isPaused && _isSkeletonTracked;

    public bool IsPositionFilterBlockingEnabled { get; private set; }

    public bool IsPhysicsOverrideEnabled { get; private set; }

    public bool IsSelfUpdateEnabled => false;

    public bool IsFlipSupported { get; private set; }

    public bool IsAppOrientationSupported { get; private set; }

    public object SettingsInterfaceRoot =>
        _settingsInterfaceRoot ??= SettingsViewFactory?.Invoke(this);

    public int DeviceStatus
    {
        get
        {
            if (_isPaused)
                return 1;
            if (!_isConnected || IsPendingPlaceholder)
                return -1;
            return _remoteDeviceStatus;
        }
    }

    public string DeviceStatusString
    {
        get
        {
            if (_isPaused)
                return $"Paused\nE_RELAY_PAUSED\nRelay device from {DetailSubtitle} is paused. Click Initialize to resume.";

            if (!_isConnected || IsPendingPlaceholder)
            {
                var detail = string.IsNullOrWhiteSpace(_disconnectReason)
                    ? $"Waiting for connection to {DetailSubtitle}..."
                    : $"Waiting for connection to {DetailSubtitle} ({_disconnectReason})...";
                return $"Disconnected\nE_RELAY_DISCONNECTED\n{detail}";
            }

            if (!string.IsNullOrWhiteSpace(_remoteDeviceStatusString))
                return _remoteDeviceStatusString;

            return _remoteDeviceStatus == 0
                ? $"Connected\nS_OK\nReceiving live tracking data from {DetailSubtitle}."
                : $"Remote Device Error\nE_RELAY_REMOTE_DEVICE\nRemote device on {DetailSubtitle} reported status {_remoteDeviceStatus}.";
        }
    }

    public Uri ErrorDocsUri => null;

    public string Serial { get; }

    public string HardwareSerial { get; private set; }

    public string DisplayName { get; private set; } = "Relay Device";

    public TrackerPresetId DefaultRecommendedPreset { get; private set; } = TrackerPresetId.FivePoint;

    public Task OnLoad() => Task.CompletedTask;

    public async Task Initialize()
    {
        _isPaused = false;

        if (Client is null)
            return;

        if (!Client.IsConnected)
        {
            Client.ForceReconnect();
        }
        else if (!IsPendingPlaceholder && !string.IsNullOrEmpty(RemoteDeviceKey))
        {
            try
            {
                await Client.SendReconnectDeviceAsync(RemoteDeviceKey).ConfigureAwait(false);
            }
            catch
            {
                // Ignore transient send error.
            }
        }

        StateChanged?.Invoke();
    }

    public Task Shutdown()
    {
        _isPaused = true;
        _isSkeletonTracked = false;
        StateChanged?.Invoke();
        return Task.CompletedTask;
    }

    public void Update()
    {
        // Poses are pushed asynchronously by the network receiver thread via ApplyFrame.
    }

    public void SignalJoint(int jointId)
    {
        if (IsPendingPlaceholder || Client is null || !Client.IsConnected || string.IsNullOrEmpty(RemoteDeviceKey))
            return;

        _ = Client.SendSignalJointAsync(RemoteDeviceKey, jointId);
    }

    // === Relay state updates ===

    public void UpdateEndpointMetadata(string host, int port, string senderDisplayName, string senderInstanceId = null)
    {
        Host = host ?? Host;
        Port = port > 0 ? port : Port;
        if (!string.IsNullOrWhiteSpace(senderDisplayName))
            SenderDisplayName = senderDisplayName;
        if (!string.IsNullOrWhiteSpace(senderInstanceId))
            SenderInstanceId = senderInstanceId;
        if (IsPendingPlaceholder)
            DisplayName = $"Relay ({Host}:{Port})";

        StateChanged?.Invoke();
    }

    public void ApplyManifest(RelayDeviceManifest manifest)
    {
        if (manifest is null)
            return;

        SlotId = manifest.SlotId;
        DisplayName = string.IsNullOrWhiteSpace(manifest.DisplayName) ? "Relay Device" : manifest.DisplayName;
        OriginPluginName = manifest.OriginPluginName ?? string.Empty;
        VariantName = manifest.VariantName ?? string.Empty;
        DeviceFamilyId = manifest.DeviceFamilyId ?? string.Empty;
        VariantId = manifest.VariantId ?? string.Empty;
        HardwareSerial = string.IsNullOrWhiteSpace(manifest.HardwareSerial) ? null : manifest.HardwareSerial;

        IsFlipSupported = manifest.IsFlipSupported;
        IsAppOrientationSupported = manifest.IsAppOrientationSupported;
        IsPositionFilterBlockingEnabled = manifest.IsPositionFilterBlockingEnabled;
        IsPhysicsOverrideEnabled = manifest.IsPhysicsOverrideEnabled;
        DefaultRecommendedPreset = Enum.IsDefined(typeof(TrackerPresetId), manifest.DefaultRecommendedPreset)
            ? (TrackerPresetId)manifest.DefaultRecommendedPreset
            : TrackerPresetId.FivePoint;

        _remoteDeviceStatus = manifest.DeviceStatus;
        _remoteDeviceStatusString = manifest.DeviceStatusString ?? string.Empty;
        _isConnected = true;
        _disconnectReason = string.Empty;

        SyncJointDefinitions(manifest.Joints ?? []);
        StateChanged?.Invoke();
    }

    public void ApplyStatusUpdate(RelayDeviceStatusUpdate update)
    {
        if (update is null)
            return;

        _remoteDeviceStatus = update.DeviceStatus;
        _remoteDeviceStatusString = update.DeviceStatusString ?? string.Empty;
        _isConnected = true;
        StateChanged?.Invoke();
    }

    public void ApplyFrame(RelayDeviceFrameSnapshot snapshot, Func<long, long> mapTimestampUs = null)
    {
        if (snapshot is null || _isPaused)
            return;

        lock (_poseLock)
        {
            _isConnected = true;
            _isSkeletonTracked = snapshot.IsSkeletonTracked;

            var joints = snapshot.Joints;
            if (joints is null || joints.Length == 0)
                return;

            var count = Math.Min(joints.Length, _jointList.Count);
            for (var i = 0; i < count; i++)
            {
                ref readonly var src = ref joints[i];
                var dst = _jointList[i];

                dst.Position = src.Position;
                dst.Orientation = src.Orientation;
                dst.TrackingState = Enum.IsDefined(typeof(TrackedJointState), (int)src.TrackingState)
                    ? (TrackedJointState)src.TrackingState
                    : TrackedJointState.StateNotTracked;
                dst.PositionConfidence = src.Confidence;
                dst.OrientationConfidence = src.Confidence;

                if (snapshot.HasPhysics)
                {
                    dst.Velocity = src.Velocity;
                    dst.Acceleration = src.Acceleration;
                    dst.AngularVelocity = src.AngularVelocity;
                    dst.AngularAcceleration = src.AngularAcceleration;
                }

                var ts = mapTimestampUs is not null ? mapTimestampUs(src.PoseTimestampUs) : src.PoseTimestampUs;
                if (ts > LastFrameTimestampUs)
                    LastFrameTimestampUs = ts;
            }
        }
    }

    public void SetConnectionDisconnected(string error)
    {
        _isConnected = false;
        _isSkeletonTracked = false;
        _disconnectReason = error ?? string.Empty;

        lock (_poseLock)
        {
            foreach (var joint in _jointList)
                joint.TrackingState = TrackedJointState.StateNotTracked;
        }

        StateChanged?.Invoke();
    }

    private void SyncJointDefinitions(List<RelayJointDefinition> defs)
    {
        bool structureChanged;
        lock (_poseLock)
        {
            structureChanged = _jointList.Count != defs.Count;
            if (!structureChanged)
            {
                for (var i = 0; i < defs.Count; i++)
                {
                    var expectedRole = Enum.IsDefined(typeof(TrackedJointType), defs[i].Role)
                        ? (TrackedJointType)defs[i].Role
                        : TrackedJointType.JointManual;
                    if (_jointList[i].Role != expectedRole ||
                        !string.Equals(_jointList[i].Name, defs[i].Name, StringComparison.Ordinal))
                    {
                        structureChanged = true;
                        break;
                    }
                }
            }

            if (!structureChanged)
                return;

            _jointList.Clear();
            foreach (var def in defs)
            {
                var role = Enum.IsDefined(typeof(TrackedJointType), def.Role)
                    ? (TrackedJointType)def.Role
                    : TrackedJointType.JointManual;

                _jointList.Add(new TrackedJoint
                {
                    Name = string.IsNullOrWhiteSpace(def.Name) ? role.ToString() : def.Name,
                    Role = role,
                    TrackingState = TrackedJointState.StateNotTracked
                });
            }
        }

        var snapshot = _jointList.ToList();
        RunOnUiOrDirect(() =>
        {
            TrackedJoints.Clear();
            foreach (var joint in snapshot)
                TrackedJoints.Add(joint);
        });
    }

    private static void RunOnUiOrDirect(Action action)
    {
        if (Application.Current is null)
        {
            action();
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(action);
    }
}
