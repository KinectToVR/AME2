using System.Collections.ObjectModel;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.Numerics;
using Amethyst.Contract;

namespace plugin_Sample;

[Export(typeof(ITrackingDeviceProvider))]
[ExportMetadata("Name", "Sample Device")]
[ExportMetadata("Guid", SampleDevice.PluginGuid)]
[ExportMetadata("Publisher", "K2VR Team")]
[ExportMetadata("Version", "2.0.0.0")]
[ExportMetadata("Website", "https://github.com/KinectToVR/AME2")]
[ExportMetadata("CoreSetupData", typeof(DeviceSetupData))]
[ExportMetadata("DependencyInstaller", typeof(SampleDeviceSetupInstaller))]
public class SampleDeviceProvider : ITrackingDeviceProvider
{
    private int _nextIndex;

    [Import(typeof(IAmethystHost))]
    public IAmethystHost Host { get; set; }

    public DeviceDiscoveryMode DiscoveryMode => DeviceDiscoveryMode.StaticOrManual;
    public ObservableCollection<ITrackingDevice> Devices { get; } = [];
    public object ProviderSettingsRoot => null;
    public bool SupportsMultipleDevices => true;

    public Task OnLoad() => Task.CompletedTask;

    public async Task<ITrackingDevice> CreateDeviceAsync(string savedSerial = null, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(savedSerial) &&
            Devices.FirstOrDefault(d => d.Serial == savedSerial) is { } existing)
            return existing;

        string serial;
        if (!string.IsNullOrWhiteSpace(savedSerial))
        {
            serial = savedSerial;
        }
        else
        {
            do
            {
                _nextIndex++;
                serial = _nextIndex == 1 ? "sample" : $"sample-{_nextIndex}";
            } while (Devices.Any(d => d.Serial == serial));
        }

        var device = new SampleDevice(serial) { Host = Host };
        await device.OnLoad();
        Devices.Add(device);
        return device;
    }

    public async Task RemoveDeviceAsync(ITrackingDevice device, CancellationToken ct = default)
    {
        if (device is null) return;
        await device.Shutdown();
        Devices.Remove(device);
    }

    public async Task Shutdown()
    {
        foreach (var device in Devices.ToList())
            await device.Shutdown();
    }
}

/// <summary>
///     Hardware-free full-body source. Raw poses are intentionally not flipped here:
///     Amethyst owns the per-device flip and calibration transforms.
/// </summary>
public class SampleDevice : ITrackingDevice
{
    public const string PluginGuid = "K2VRTEAM-AME2-APII-DVCE-STUBDEVICE";

    private static readonly TrackedJointType[] JointRoles = Enum.GetValues<TrackedJointType>()
        .Where(role => role != TrackedJointType.JointManual).ToArray();

    private readonly object _lifecycleLock = new();
    private readonly string _serial;
    private SampleDeviceSettings _settings = new();
    private bool _loaded;
    private int _initialized;
    private int _signaledJoint = -1;
    private long _signalUntilTimestamp;

    public SampleDevice(string serial = "sample")
    {
        _serial = string.IsNullOrWhiteSpace(serial) ? "sample" : serial;
        FusionHandler = new SampleFusionHandler(this);
    }

    [Import(typeof(IAmethystHost))]
    public IAmethystHost Host { get; set; }

    public string Serial => _serial;
    public string HardwareSerial => null;
    public string DisplayName => Text("DeviceName", "Sample Device");
    public TrackerPresetId DefaultRecommendedPreset => TrackerPresetId.FivePoint;
    public bool IsReadOnlySource => false;
    public bool IsInitialized => Volatile.Read(ref _initialized) != 0;
    public bool IsSkeletonTracked => IsInitialized && _settings.TrackingMode != SampleTrackingMode.NotTracked;
    public bool IsPositionFilterBlockingEnabled => false;
    public bool IsPhysicsOverrideEnabled => true;
    public bool IsSelfUpdateEnabled => false;
    public bool IsFlipSupported => true;
    public bool IsAppOrientationSupported => true;
    public object SettingsInterfaceRoot { get; private set; }
    public ICalibrationProvider CalibrationProvider { get; private set; }
    public IFusionHandler FusionHandler { get; }

    public int DeviceStatus => !IsInitialized ? 1 :
        _settings.TrackingMode == SampleTrackingMode.NotTracked ? 2 : 0;

    public string DeviceStatusString => !IsInitialized
        ? Text("DeviceStatusStopped", "S_STOPPED\nSTOPPED\nInitialize the device to start the simulated skeleton.")
        : _settings.TrackingMode == SampleTrackingMode.NotTracked
            ? Text("DeviceStatusLost", "E_TRACKING_LOST\nTRACKING LOST\nTracking simulation is set to Not tracked.")
            : Text("DeviceStatusReady", "S_OK\nTRACKING\n25 deterministic joints are available; no hardware is required.");

    public Uri ErrorDocsUri => new("https://docs.k2vr.tech/");

    public ObservableCollection<TrackedJoint> TrackedJoints { get; } = new(JointRoles.Select(role =>
        new TrackedJoint
        {
            Name = role.ToString(),
            Role = role,
            Position = SampleSimulation.EvaluateJoint(role, 0, new SampleDeviceSettings()).Position,
            Orientation = Quaternion.Identity,
            TrackingState = TrackedJointState.StateTracked,
            PositionConfidence = 1f,
            OrientationConfidence = 1f
        }));

    public Task OnLoad()
    {
        lock (_lifecycleLock)
        {
            if (_loaded) return Task.CompletedTask;
            _loaded = true;
            LoadSettings();
            SampleSimulation.DeviceSettings = _settings;
            CalibrationProvider = new SampleCalibrationProvider(Host);
            BuildSettingsInterface();
        }

        return Task.CompletedTask;
    }

    public Task Initialize()
    {
        lock (_lifecycleLock)
        {
            if (IsInitialized) return Task.CompletedTask;
            if (!_loaded) OnLoad();
            Volatile.Write(ref _initialized, 1);
        }

        Update();
        Host?.RefreshStatusInterface();
        return Task.CompletedTask;
    }

    public Task Shutdown()
    {
        lock (_lifecycleLock)
        {
            Volatile.Write(ref _initialized, 0);
            _signaledJoint = -1;
            foreach (var joint in TrackedJoints)
            {
                joint.TrackingState = TrackedJointState.StateNotTracked;
                joint.PositionConfidence = 0f;
                joint.OrientationConfidence = 0f;
                joint.Velocity = Vector3.Zero;
                joint.Acceleration = Vector3.Zero;
                joint.AngularVelocity = Vector3.Zero;
                joint.AngularAcceleration = Vector3.Zero;
            }
        }

        Host?.RefreshStatusInterface();
        return Task.CompletedTask;
    }

    public void Update()
    {
        if (!IsInitialized) return;

        var settings = _settings;
        var seconds = SampleSimulation.NowSeconds;
        SampleSimulation.DeviceSettings = settings;
        for (var i = 0; i < TrackedJoints.Count; i++)
        {
            var joint = TrackedJoints[i];
            var pose = SampleSimulation.EvaluateJoint(joint.Role, seconds, settings);
            var state = SampleSimulation.EvaluateTrackingState(joint.Role, seconds, settings,
                out var positionConfidence, out var orientationConfidence);

            joint.Position = pose.Position;
            joint.Orientation = pose.Orientation;
            joint.Velocity = pose.Velocity;
            joint.Acceleration = pose.Acceleration;
            joint.AngularVelocity = pose.AngularVelocity;
            joint.AngularAcceleration = pose.AngularAcceleration;
            joint.TrackingState = state;
            joint.PositionConfidence = positionConfidence;
            joint.OrientationConfidence = orientationConfidence;

            if (i == Volatile.Read(ref _signaledJoint) && Stopwatch.GetTimestamp() <= _signalUntilTimestamp &&
                state != TrackedJointState.StateNotTracked)
            {
                joint.OrientationConfidence = 0.5f;
                joint.PositionConfidence = Math.Min(positionConfidence, 0.75f);
            }
        }

        if (Stopwatch.GetTimestamp() > _signalUntilTimestamp) Volatile.Write(ref _signaledJoint, -1);
    }

    public void SignalJoint(int jointId)
    {
        if (jointId < 0 || jointId >= TrackedJoints.Count) return;
        Volatile.Write(ref _signaledJoint, jointId);
        Volatile.Write(ref _signalUntilTimestamp,
            Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 1.5));
        Debug.WriteLine($"Sample joint signaled: {TrackedJoints[jointId].Role}");
    }

    private string Text(string key, string fallback) => SampleText.Get(Host, key, fallback);

    private void LoadSettings()
    {
        if (Host?.PluginSettings is null) return;
        var settings = Host.PluginSettings;
        _settings = new SampleDeviceSettings
        {
            MotionMode = Enum.IsDefined(typeof(SampleMotionMode),
                settings.GetSetting("MotionMode", (int)SampleMotionMode.GuidedRoute))
                ? (SampleMotionMode)settings.GetSetting("MotionMode", (int)SampleMotionMode.GuidedRoute)
                : SampleMotionMode.GuidedRoute,
            MotionSpeed = Math.Clamp(settings.GetSetting("MotionSpeed", 1.0), 0.25, 2.0),
            TrackingMode = Enum.IsDefined(typeof(SampleTrackingMode),
                settings.GetSetting("TrackingMode", (int)SampleTrackingMode.Tracked))
                ? (SampleTrackingMode)settings.GetSetting("TrackingMode", (int)SampleTrackingMode.Tracked)
                : SampleTrackingMode.Tracked
        };
    }

    private void SaveSettings(SampleDeviceSettings settings)
    {
        _settings = settings;
        SampleSimulation.DeviceSettings = settings;
        Host?.PluginSettings.SetSetting("MotionMode", (int)settings.MotionMode);
        Host?.PluginSettings.SetSetting("MotionSpeed", settings.MotionSpeed);
        Host?.PluginSettings.SetSetting("TrackingMode", (int)settings.TrackingMode);
        Host?.RefreshStatusInterface();
    }

    private void BuildSettingsInterface()
    {
        var panel = SampleUi.CreatePanel();
        SampleUi.AddHeader(panel, Text("DeviceSettingsTitle", "Simulated full-body device"));
        SampleUi.AddDescription(panel, Text("DeviceSettingsDescription",
            "Generates all 25 non-manual joints with deterministic motion, orientations, confidence, physics, and monotonic timestamps. Flip is applied by Amethyst using this device's calibration transform."));

        SampleUi.AddChoice(panel, Text("MotionMode", "Motion mode"), _settings.MotionMode,
            [
                (SampleMotionMode.GuidedRoute, Text("MotionGuidedRoute", "Guided calibration route")),
                (SampleMotionMode.Idle, Text("MotionIdle", "Idle sway and breathing")),
                (SampleMotionMode.WalkInPlace, Text("MotionWalk", "Walk in place")),
                (SampleMotionMode.Stationary, Text("MotionStationary", "Stationary"))
            ], value => SaveSettings(_settings with { MotionMode = value }));
        SampleUi.AddDescription(panel, Text("GuidedRouteDescription",
            "The guided route pauses at three non-collinear stations, then travels between them. Use it for automatic calibration; switch to Stationary for fixed-pose tests."));

        SampleUi.AddNumber(panel, Text("MotionSpeed", "Motion speed"), _settings.MotionSpeed,
            0.25, 2.0, 0.25, value => SaveSettings(_settings with { MotionSpeed = value }));
        SampleUi.AddChoice(panel, Text("TrackingMode", "Tracking state simulation"), _settings.TrackingMode,
            [
                (SampleTrackingMode.Tracked, Text("TrackingTracked", "Fully tracked")),
                (SampleTrackingMode.Occlusions, Text("TrackingOcclusions", "Intermittent hand and foot occlusions")),
                (SampleTrackingMode.NotTracked, Text("TrackingNotTracked", "Tracking lost"))
            ], value => SaveSettings(_settings with { TrackingMode = value }));

        SettingsInterfaceRoot = panel;
    }
}
