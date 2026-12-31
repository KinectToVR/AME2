using System.ComponentModel.Composition;
using System.Diagnostics;
using System.Numerics;
using Amethyst.Contract;

namespace plugin_Sample;

[Export(typeof(IServiceEndpoint))]
[ExportMetadata("Name", "Sample Service")]
[ExportMetadata("Guid", SampleService.PluginGuid)]
[ExportMetadata("Publisher", "K2VR Team")]
[ExportMetadata("Version", "2.0.0.0")]
[ExportMetadata("Website", "https://github.com/KinectToVR/AME2")]
[ExportMetadata("CoreSetupData", typeof(ServiceSetupData))]
[ExportMetadata("DependencyInstaller", typeof(SampleServiceSetupInstaller))]
public class SampleService : IServiceEndpoint, IPoseInterceptSink
{
    public const string PluginGuid = "K2VRTEAM-AME2-APII-SNDP-STUBSERVICE";

    private const string HmdTargetKey = "sample::role::Hmd";
    private const string LeftControllerTargetKey = "sample::role::LeftController";
    private const string RightControllerTargetKey = "sample::role::RightController";

    private const string LeftXGuid = "1E44B3A4-CAE2-4C58-9392-F4B384D23A01";
    private const string LeftYGuid = "42B8C926-2B1E-4B5B-9E0B-C13F946B8A02";
    private const string RightAGuid = "2A234AC4-0F31-4E6C-A97F-31896F8DA103";
    private const string RightBGuid = "A64DDC7C-F7EB-475E-A122-16AC14A21C04";
    private const string LeftJoystickXGuid = "80E266EF-627C-4B53-B3DA-C6A911AA2F05";
    private const string LeftJoystickYGuid = "0B684BF0-BF44-48D8-AF3A-6E88EE956206";
    private const string RightJoystickXGuid = "4DE4F7B4-C8F5-438F-B49F-520E2A912F07";
    private const string RightJoystickYGuid = "4231F0C9-6B70-47AB-AAB6-25CD7A28CF08";

    private static readonly IReadOnlyDictionary<TrackerType, string> RoleSerials =
        new Dictionary<TrackerType, string>
        {
            [TrackerType.TrackerHanded] = "vive_tracker_handed",
            [TrackerType.TrackerLeftFoot] = "vive_tracker_left_foot",
            [TrackerType.TrackerRightFoot] = "vive_tracker_right_foot",
            [TrackerType.TrackerLeftShoulder] = "vive_tracker_left_shoulder",
            [TrackerType.TrackerRightShoulder] = "vive_tracker_right_shoulder",
            [TrackerType.TrackerLeftElbow] = "vive_tracker_left_elbow",
            [TrackerType.TrackerRightElbow] = "vive_tracker_right_elbow",
            [TrackerType.TrackerLeftKnee] = "vive_tracker_left_knee",
            [TrackerType.TrackerRightKnee] = "vive_tracker_right_knee",
            [TrackerType.TrackerWaist] = "vive_tracker_waist",
            [TrackerType.TrackerChest] = "vive_tracker_chest",
            [TrackerType.TrackerCamera] = "vive_tracker_camera",
            [TrackerType.TrackerHead] = "vive_tracker_head",
            [TrackerType.TrackerLeftHand] = "vive_tracker_left_hand",
            [TrackerType.TrackerRightHand] = "vive_tracker_right_hand"
        };

    private readonly object _lifecycleLock = new();
    private readonly object _trackerLock = new();
    private readonly object _inputLock = new();
    private readonly object _interceptLock = new();
    private readonly HashSet<uint> _interceptedDeviceIds = [];
    private readonly Dictionary<uint, PoseOverrideCommand> _poseOverrides = [];
    private readonly Dictionary<string, TrackerBase> _trackers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _buttonStates = new(StringComparer.Ordinal);
    private readonly KeyInputAction<bool> _leftMenu;
    private readonly KeyInputAction<bool> _leftTrigger;
    private readonly KeyInputAction<bool> _leftGrip;
    private readonly KeyInputAction<bool> _leftX;
    private readonly KeyInputAction<bool> _leftY;
    private readonly KeyInputAction<double> _leftJoystickX;
    private readonly KeyInputAction<double> _leftJoystickY;
    private readonly KeyInputAction<bool> _rightMenu;
    private readonly KeyInputAction<bool> _rightTrigger;
    private readonly KeyInputAction<bool> _rightGrip;
    private readonly KeyInputAction<bool> _rightA;
    private readonly KeyInputAction<bool> _rightB;
    private readonly KeyInputAction<double> _rightJoystickX;
    private readonly KeyInputAction<double> _rightJoystickY;
    private SampleServiceSettings _settings = new();
    private Vector2 _leftJoystick;
    private Vector2 _rightJoystick;
    private int _initialized;
    private bool _loaded;

    public SampleService()
    {
        _leftMenu = Action<bool>("E0F0B73F-03B4-46AA-8490-7589BF07B911", "Left Menu", "Left controller menu button");
        _leftTrigger = Action<bool>("D8CBCB3F-406F-4594-BC1B-443E99366312", "Left Trigger", "Left controller trigger");
        _leftGrip = Action<bool>("B7E0AAAF-B821-4E8E-BFE4-CE5CEAC10713", "Left Grip", "Left controller grip");
        _leftX = Action<bool>(LeftXGuid, "Left X", "Switch manual-calibration mode");
        _leftY = Action<bool>(LeftYGuid, "Left Y", "Toggle tracking freeze");
        _leftJoystickX = Action<double>(LeftJoystickXGuid, "Left Joystick X", "Horizontal move or yaw adjustment");
        _leftJoystickY = Action<double>(LeftJoystickYGuid, "Left Joystick Y", "Forward/backward move adjustment");
        _rightMenu = Action<bool>("D85B6A1E-F6F4-46C7-8898-2F5FE2E50414", "Right Menu", "Right controller menu button");
        _rightTrigger = Action<bool>("16AA23F1-1B5A-43C9-927A-009DF7451F15", "Right Trigger", "Right controller trigger");
        _rightGrip = Action<bool>("75B5C713-6C67-4B28-A09D-86E209A7C016", "Right Grip", "Right controller grip");
        _rightA = Action<bool>(RightAGuid, "Right A", "Confirm manual calibration");
        _rightB = Action<bool>(RightBGuid, "Right B", "Toggle skeleton flip");
        _rightJoystickX = Action<double>(RightJoystickXGuid, "Right Joystick X", "Reserved right-stick horizontal axis");
        _rightJoystickY = Action<double>(RightJoystickYGuid, "Right Joystick Y", "Height or pitch adjustment");

        SupportedInputActions = new Dictionary<TrackerType, SortedSet<IKeyInputAction>>
        {
            [TrackerType.TrackerLeftHand] =
            [
                _leftMenu, _leftTrigger, _leftGrip, _leftX, _leftY, _leftJoystickX, _leftJoystickY
            ],
            [TrackerType.TrackerRightHand] =
            [
                _rightMenu, _rightTrigger, _rightGrip, _rightA, _rightB, _rightJoystickX, _rightJoystickY
            ]
        };
    }

    [Import(typeof(IAmethystHost))]
    public IAmethystHost Host { get; set; }

    private bool IsInitialized => Volatile.Read(ref _initialized) != 0;
    public bool IsRestartOnChangesNeeded => false;
    public InputActions ControllerInputActions { get; set; } = new();
    public bool CanAutoStartAmethyst => false;
    public bool AutoStartAmethyst { get; set; }
    public bool AutoCloseAmethyst { get; set; }
    public bool IsAmethystVisible => true;
    public string TrackingSystemName => "SampleVR";

    public (Vector3 Position, Quaternion Orientation)? HeadsetPose
    {
        get
        {
            if (!IsInitialized || !_settings.HeadsetEnabled) return null;
            return SampleSimulation.EvaluateHeadset(SampleSimulation.NowSeconds, _settings);
        }
    }

    public object SettingsInterfaceRoot { get; private set; }
    public int ServiceStatus => IsInitialized ? 0 : 1;
    public string ServiceStatusString => IsInitialized
        ? Text("ServiceStatusReady", "S_OK\nCONNECTED\nIn-memory HMD, controllers, and tracker storage are ready.")
        : Text("ServiceStatusStopped", "S_STOPPED\nSTOPPED\nInitialize the local endpoint to accept tracker data.");
    public Uri ErrorDocsUri => new("https://docs.k2vr.tech/");
    public Dictionary<TrackerType, SortedSet<IKeyInputAction>> SupportedInputActions { get; }

    public SortedSet<TrackerType> AdditionalSupportedTrackerTypes { get; } = new(RoleSerials.Keys);

    public Task OnLoad()
    {
        lock (_lifecycleLock)
        {
            if (_loaded) return Task.CompletedTask;
            _loaded = true;
            LoadSettings();
            LocalizeActions();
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

        Heartbeat();
        Host?.RefreshStatusInterface();
        return Task.CompletedTask;
    }

    public Task Shutdown()
    {
        lock (_lifecycleLock)
        {
            Volatile.Write(ref _initialized, 0);
            lock (_trackerLock) _trackers.Clear();
            lock (_interceptLock)
            {
                _interceptedDeviceIds.Clear();
                _poseOverrides.Clear();
            }
            ResetInput();
        }

        Host?.RefreshStatusInterface();
        return Task.CompletedTask;
    }

    public void Heartbeat()
    {
        if (!IsInitialized || !_settings.ControllersEnabled)
        {
            ControllerInputActions.MovePositionValues = Vector3.Zero;
            ControllerInputActions.AdjustRotationValues = Vector2.Zero;
            return;
        }

        Vector2 left;
        Vector2 right;
        lock (_inputLock)
        {
            left = _leftJoystick;
            right = _rightJoystick;
        }

        var positionScale = _settings.FineAdjustment ? 0.0015f : 0.015f;
        var rotationScale = _settings.FineAdjustment ? 0.1f : 1f;
        ControllerInputActions.MovePositionValues = new Vector3(left.X * positionScale,
            right.Y * positionScale, -left.Y * positionScale);
        ControllerInputActions.AdjustRotationValues = new Vector2(
            right.Y * MathF.PI / 280f * rotationScale,
            -left.X * MathF.PI / 280f * rotationScale);
    }

    public void DisplayToast((string Title, string Text) message)
    {
        Debug.WriteLine($"Sample Service toast: {message.Title} - {message.Text}");
    }

    public bool? RequestServiceRestart(string reason, bool wantReply = false)
    {
        lock (_lifecycleLock)
        {
            Volatile.Write(ref _initialized, 0);
            lock (_trackerLock) _trackers.Clear();
            ResetInput();
            Volatile.Write(ref _initialized, 1);
        }

        Heartbeat();
        Host?.RefreshStatusInterface();
        return true;
    }

    public TrackerBase GetTrackerPose(string contains, bool canBeFromAmethyst = true)
    {
        if (!IsInitialized || string.IsNullOrWhiteSpace(contains)) return null;
        var query = contains.Trim();

        foreach (var native in NativeTrackers())
        {
            if (Matches(native, query)) return Clone(native);
        }

        if (!canBeFromAmethyst) return null;
        lock (_trackerLock)
        {
            var match = _trackers.Values.FirstOrDefault(tracker =>
                tracker.ConnectionState && Matches(tracker, query));
            return match is null ? null : Clone(match);
        }
    }

    public Task<IEnumerable<(TrackerBase Tracker, bool Success)>> SetTrackerStates(
        IEnumerable<TrackerBase> trackerBases, bool wantReply = true)
    {
        var results = new List<(TrackerBase Tracker, bool Success)>();
        if (trackerBases is null) return Task.FromResult<IEnumerable<(TrackerBase Tracker, bool Success)>>(results);

        foreach (var tracker in trackerBases)
        {
            var success = IsInitialized && IsValidIdentity(tracker) && IsValidPose(tracker) &&
                          !IsNativeSerial(tracker.Serial);
            if (success)
            {
                lock (_trackerLock) _trackers[tracker.Serial] = Clone(tracker);
            }

            results.Add((tracker, success));
        }

        return Task.FromResult(wantReply
            ? (IEnumerable<(TrackerBase Tracker, bool Success)>)results
            : null);
    }

    public Task<IEnumerable<(TrackerBase Tracker, bool Success)>> UpdateTrackerPoses(
        IEnumerable<TrackerBase> trackerBases, bool wantReply = true,
        CancellationToken? token = null)
    {
        var results = new List<(TrackerBase Tracker, bool Success)>();
        if (trackerBases is null) return Task.FromResult<IEnumerable<(TrackerBase Tracker, bool Success)>>(results);

        foreach (var tracker in trackerBases)
        {
            var success = IsInitialized && token?.IsCancellationRequested != true &&
                          IsValidIdentity(tracker) && IsValidPose(tracker);
            if (success)
            {
                lock (_trackerLock)
                {
                    if (_trackers.TryGetValue(tracker.Serial, out var existing) && existing.Role == tracker.Role)
                        _trackers[tracker.Serial] = Clone(tracker);
                    else
                        success = false;
                }
            }

            results.Add((tracker, success));
        }

        return Task.FromResult(wantReply
            ? (IEnumerable<(TrackerBase Tracker, bool Success)>)results
            : null);
    }

    public Task<(int Status, string StatusMessage, long PingTime)> TestConnection()
    {
        var start = Stopwatch.GetTimestamp();
        var status = ServiceStatus;
        var message = ServiceStatusString;
        var elapsedMilliseconds = (Stopwatch.GetTimestamp() - start) * 1000L / Stopwatch.Frequency;
        return Task.FromResult((status, message, elapsedMilliseconds));
    }

    public Task ProcessKeyInput(IKeyInputAction action, object data, TrackerType? receiver,
        CancellationToken? token = null)
    {
        if (!IsInitialized || !_settings.ControllersEnabled || action is null || data is null ||
            token?.IsCancellationRequested == true || data.GetType() != action.DataType) return Task.CompletedTask;

        var supported = SupportedInputActions.Any(pair =>
            (!receiver.HasValue || pair.Key == receiver.Value) && pair.Value.Any(item => item.Guid == action.Guid));
        if (!supported) return Task.CompletedTask;

        EventHandler eventToRaise = null;
        lock (_inputLock)
        {
            if (data is double axis)
            {
                var clamped = Math.Clamp(axis, -1.0, 1.0);
                if (Math.Abs(clamped) < 0.05) clamped = 0.0;
                switch (action.Guid)
                {
                    case LeftJoystickXGuid: _leftJoystick.X = (float)clamped; break;
                    case LeftJoystickYGuid: _leftJoystick.Y = (float)clamped; break;
                    case RightJoystickXGuid: _rightJoystick.X = (float)clamped; break;
                    case RightJoystickYGuid: _rightJoystick.Y = (float)clamped; break;
                    default: return Task.CompletedTask;
                }
            }
            else if (data is bool pressed)
            {
                var knownButton = SupportedInputActions.SelectMany(pair => pair.Value)
                    .Any(item => item.Guid == action.Guid && item.DataType == typeof(bool));
                if (!knownButton) return Task.CompletedTask;

                var wasPressed = _buttonStates.GetValueOrDefault(action.Guid);
                _buttonStates[action.Guid] = pressed;
                if (pressed && !wasPressed)
                {
                    eventToRaise = action.Guid switch
                    {
                        LeftXGuid => ControllerInputActions.CalibrationModeChanged,
                        LeftYGuid => ControllerInputActions.TrackingFreezeToggled,
                        RightAGuid => ControllerInputActions.CalibrationConfirmed,
                        RightBGuid => ControllerInputActions.SkeletonFlipToggled,
                        _ => null
                    };
                }
            }
            else
            {
                return Task.CompletedTask;
            }
        }

        Heartbeat();
        eventToRaise?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    private KeyInputAction<T> Action<T>(string guid, string name, string description) => new()
    {
        Guid = guid,
        Name = name,
        Description = description,
        GetHost = () => Host
    };

    private string Text(string key, string fallback) => SampleText.Get(Host, key, fallback);

    private void LoadSettings()
    {
        if (Host?.PluginSettings is null) return;
        var settings = Host.PluginSettings;
        _settings = new SampleServiceSettings
        {
            HeadsetEnabled = settings.GetSetting("HeadsetEnabled", true),
            ControllersEnabled = settings.GetSetting("ControllersEnabled", true),
            SynchronizeReference = settings.GetSetting("SynchronizeReference", true),
            AnimateControllers = settings.GetSetting("AnimateControllers", true),
            FineAdjustment = settings.GetSetting("FineAdjustment", false),
            HeadsetYawDegrees = Math.Clamp(settings.GetSetting("HeadsetYawDegrees", 0.0), -180.0, 180.0)
        };
        ControllerInputActions.TrackingFreezeActionTitleString = Text("FreezeActionTitle", "Toggle freeze from the Sample Service");
        ControllerInputActions.TrackingFreezeActionContentString = Text("FreezeActionContent", "Press the simulated left Y button.");
        ControllerInputActions.SkeletonFlipActionTitleString = Text("FlipActionTitle", "Toggle flip from the Sample Service");
        ControllerInputActions.SkeletonFlipActionContentString = Text("FlipActionContent", "Press the simulated right B button.");
    }

    private void SaveSettings(SampleServiceSettings settings)
    {
        _settings = settings;
        Host?.PluginSettings.SetSetting("HeadsetEnabled", settings.HeadsetEnabled);
        Host?.PluginSettings.SetSetting("ControllersEnabled", settings.ControllersEnabled);
        Host?.PluginSettings.SetSetting("SynchronizeReference", settings.SynchronizeReference);
        Host?.PluginSettings.SetSetting("AnimateControllers", settings.AnimateControllers);
        Host?.PluginSettings.SetSetting("FineAdjustment", settings.FineAdjustment);
        Host?.PluginSettings.SetSetting("HeadsetYawDegrees", settings.HeadsetYawDegrees);
        if (!settings.ControllersEnabled) ResetInput();
        Heartbeat();
        Host?.RefreshStatusInterface();
    }

    private void LocalizeActions()
    {
        SetActionText(_leftX, "ActionLeftX", "Left X: calibration mode", "ActionLeftXDescription", "Switch between position and rotation adjustment.");
        SetActionText(_leftY, "ActionLeftY", "Left Y: freeze", "ActionLeftYDescription", "Toggle tracking freeze.");
        SetActionText(_rightA, "ActionRightA", "Right A: confirm calibration", "ActionRightADescription", "Confirm and save manual calibration.");
        SetActionText(_rightB, "ActionRightB", "Right B: flip", "ActionRightBDescription", "Toggle skeleton flip.");
    }

    private void SetActionText<T>(KeyInputAction<T> action, string nameKey, string fallbackName,
        string descriptionKey, string fallbackDescription)
    {
        action.Name = Text(nameKey, fallbackName);
        action.Description = Text(descriptionKey, fallbackDescription);
    }

    private void BuildSettingsInterface()
    {
        var panel = SampleUi.CreatePanel();
        SampleUi.AddHeader(panel, Text("ServiceSettingsTitle", "In-memory VR endpoint"));
        SampleUi.AddDescription(panel, Text("ServiceSettingsDescription",
            "Stores Amethyst trackers locally and supplies an HMD plus left/right controllers. No sockets, VR runtime, or hardware are used."));
        SampleUi.AddToggle(panel, Text("HeadsetEnabled", "Simulate headset"), _settings.HeadsetEnabled,
            value => SaveSettings(_settings with { HeadsetEnabled = value }));
        SampleUi.AddToggle(panel, Text("ControllersEnabled", "Simulate controllers"), _settings.ControllersEnabled,
            value => SaveSettings(_settings with { ControllersEnabled = value }));
        SampleUi.AddToggle(panel, Text("SynchronizeReference", "Follow device motion and calibration route"),
            _settings.SynchronizeReference, value => SaveSettings(_settings with { SynchronizeReference = value }));
        SampleUi.AddToggle(panel, Text("AnimateControllers", "Animate controller poses"), _settings.AnimateControllers,
            value => SaveSettings(_settings with { AnimateControllers = value }));
        SampleUi.AddNumber(panel, Text("HeadsetYaw", "Headset yaw (degrees)"), _settings.HeadsetYawDegrees,
            -180, 180, 5, value => SaveSettings(_settings with { HeadsetYawDegrees = value }));

        SampleUi.AddHeader(panel, Text("ControllerInputTitle", "Virtual controller input"));
        SampleUi.AddDescription(panel, Text("ControllerInputDescription",
            "Use these controls to exercise bindings and calibration: left X changes mode, left Y freezes, right A confirms, and right B flips. Trigger and grip switches remain available to custom input bindings."));
        SampleUi.AddButton(panel, Text("CalibrationModeButton", "Left X: switch calibration mode"), () => Pulse(_leftX));
        SampleUi.AddButton(panel, Text("ConfirmCalibrationButton", "Right A: confirm calibration"), () => Pulse(_rightA));
        SampleUi.AddButton(panel, Text("FreezeButton", "Left Y: toggle freeze"), () => Pulse(_leftY));
        SampleUi.AddButton(panel, Text("FlipButton", "Right B: toggle flip"), () => Pulse(_rightB));
        SampleUi.AddToggle(panel, Text("LeftTrigger", "Left trigger"), false, value => Send(_leftTrigger, value));
        SampleUi.AddToggle(panel, Text("RightTrigger", "Right trigger"), false, value => Send(_rightTrigger, value));
        SampleUi.AddToggle(panel, Text("LeftGrip", "Left grip"), false, value => Send(_leftGrip, value));
        SampleUi.AddToggle(panel, Text("RightGrip", "Right grip"), false, value => Send(_rightGrip, value));

        SampleUi.AddToggle(panel, Text("FineAdjustment", "Fine manual-calibration adjustment"), _settings.FineAdjustment,
            value => SaveSettings(_settings with { FineAdjustment = value }));
        SampleUi.AddNumber(panel, Text("LeftStickX", "Left stick X"), _leftJoystick.X, -1, 1, 0.1,
            value => Send(_leftJoystickX, value));
        SampleUi.AddNumber(panel, Text("LeftStickY", "Left stick Y"), _leftJoystick.Y, -1, 1, 0.1,
            value => Send(_leftJoystickY, value));
        SampleUi.AddNumber(panel, Text("RightStickY", "Right stick Y"), _rightJoystick.Y, -1, 1, 0.1,
            value => Send(_rightJoystickY, value));
        SampleUi.AddButton(panel, Text("CenterSticks", "Center both joysticks"), CenterSticks);
        SampleUi.AddButton(panel, Text("RestartEndpoint", "Restart local endpoint and clear stored trackers"),
            () => RequestServiceRestart("User requested a local restart", true));

        SettingsInterfaceRoot = panel;
    }

    private void Pulse(KeyInputAction<bool> action)
    {
        Send(action, true);
        Send(action, false);
    }

    private void Send<T>(KeyInputAction<T> action, T value)
    {
        var receiver = SupportedInputActions.FirstOrDefault(pair => pair.Value.Contains(action)).Key;
        action.Invoke(value);
        _ = ProcessKeyInput(action, value, receiver);
    }

    private void CenterSticks()
    {
        Send(_leftJoystickX, 0.0);
        Send(_leftJoystickY, 0.0);
        Send(_rightJoystickX, 0.0);
        Send(_rightJoystickY, 0.0);
    }

    private void ResetInput()
    {
        lock (_inputLock)
        {
            _leftJoystick = Vector2.Zero;
            _rightJoystick = Vector2.Zero;
            _buttonStates.Clear();
        }

        ControllerInputActions.MovePositionValues = Vector3.Zero;
        ControllerInputActions.AdjustRotationValues = Vector2.Zero;
    }

    private IEnumerable<TrackerBase> NativeTrackers()
    {
        var seconds = SampleSimulation.NowSeconds;
        if (_settings.HeadsetEnabled)
        {
            var hmd = SampleSimulation.EvaluateHeadset(seconds, _settings);
            yield return new TrackerBase
            {
                Serial = "sample_hmd",
                Role = TrackerType.TrackerHead,
                ConnectionState = true,
                TrackingState = TrackedJointState.StateTracked,
                Position = hmd.Position,
                Orientation = hmd.Orientation,
                Velocity = Vector3.Zero,
                Acceleration = Vector3.Zero,
                AngularVelocity = Vector3.Zero,
                AngularAcceleration = Vector3.Zero
            };
        }

        if (_settings.ControllersEnabled)
        {
            yield return SampleSimulation.EvaluateController(true, seconds, _settings);
            yield return SampleSimulation.EvaluateController(false, seconds, _settings);
        }
    }

    private static bool Matches(TrackerBase tracker, string query)
    {
        return tracker.Serial.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               query.Contains(tracker.Serial, StringComparison.OrdinalIgnoreCase) ||
               (RoleSerials.TryGetValue(tracker.Role, out var serial) &&
                (serial.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 query.Contains(serial, StringComparison.OrdinalIgnoreCase))) ||
               RoleAliasMatches(tracker.Role, query);
    }

    private static bool RoleAliasMatches(TrackerType role, string query)
    {
        if (role == TrackerType.TrackerHead)
            return query.Contains("hmd", StringComparison.OrdinalIgnoreCase) ||
                   query.Contains("headset", StringComparison.OrdinalIgnoreCase) ||
                   query.Contains("head", StringComparison.OrdinalIgnoreCase);
        if (role == TrackerType.TrackerLeftHand)
            return query.Contains("left", StringComparison.OrdinalIgnoreCase) &&
                   (query.Contains("hand", StringComparison.OrdinalIgnoreCase) ||
                    query.Contains("controller", StringComparison.OrdinalIgnoreCase));
        if (role == TrackerType.TrackerRightHand)
            return query.Contains("right", StringComparison.OrdinalIgnoreCase) &&
                   (query.Contains("hand", StringComparison.OrdinalIgnoreCase) ||
                    query.Contains("controller", StringComparison.OrdinalIgnoreCase));
        return false;
    }

    private static bool IsValidIdentity(TrackerBase tracker)
    {
        return tracker is not null && !string.IsNullOrWhiteSpace(tracker.Serial) &&
               tracker.Serial.Length <= 256 && Enum.IsDefined(typeof(TrackerType), tracker.Role);
    }

    private static bool IsValidPose(TrackerBase tracker)
    {
        return SampleSimulation.IsFinite(tracker.Position) && SampleSimulation.IsValid(tracker.Orientation) &&
               OptionalFinite(tracker.Velocity) && OptionalFinite(tracker.Acceleration) &&
               OptionalFinite(tracker.AngularVelocity) && OptionalFinite(tracker.AngularAcceleration);
    }

    private static bool OptionalFinite(Vector3? value) => !value.HasValue || SampleSimulation.IsFinite(value.Value);

    private static bool IsNativeSerial(string serial)
    {
        return serial.Equals("sample_hmd", StringComparison.OrdinalIgnoreCase) ||
               serial.Equals("sample_left_controller", StringComparison.OrdinalIgnoreCase) ||
               serial.Equals("sample_right_controller", StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------
    // IPoseInterceptSink (simulated handoff target for testing)
    // ------------------------------------------------------------------

    public bool IsInterceptAvailable => IsInitialized;

    public ITrackingDeviceProvider RawDevicesTap => null;

    public IReadOnlyList<InterceptableDeviceInfo> GetInterceptableDevices()
    {
        if (!IsInitialized) return [];

        var list = new List<InterceptableDeviceInfo>(3);
        if (_settings.HeadsetEnabled)
            list.Add(new InterceptableDeviceInfo(
                HmdTargetKey, 0, "sample_hmd", "samplevr",
                "Sample HMD", InterceptDeviceClass.Hmd));

        if (_settings.ControllersEnabled)
        {
            list.Add(new InterceptableDeviceInfo(
                LeftControllerTargetKey, 1, "sample_left_controller", "samplevr",
                "Sample Left Controller", InterceptDeviceClass.LeftController));
            list.Add(new InterceptableDeviceInfo(
                RightControllerTargetKey, 2, "sample_right_controller", "samplevr",
                "Sample Right Controller", InterceptDeviceClass.RightController));
        }

        return list;
    }

    public bool TryResolveRuntimeDeviceId(string targetKey, out uint runtimeDeviceId)
    {
        foreach (var device in GetInterceptableDevices())
        {
            if (string.Equals(device.TargetKey, targetKey, StringComparison.OrdinalIgnoreCase))
            {
                runtimeDeviceId = device.RuntimeDeviceId;
                return true;
            }
        }

        runtimeDeviceId = 0;
        return false;
    }

    public Task<bool> SetInterceptEnabledAsync(uint runtimeDeviceId, bool enabled, CancellationToken ct = default)
    {
        if (!IsInitialized) return Task.FromResult(false);

        lock (_interceptLock)
        {
            if (enabled)
                _interceptedDeviceIds.Add(runtimeDeviceId);
            else
            {
                _interceptedDeviceIds.Remove(runtimeDeviceId);
                _poseOverrides.Remove(runtimeDeviceId);
            }
        }

        return Task.FromResult(true);
    }

    public void WritePoseOverrides(ReadOnlySpan<PoseOverrideCommand> commands)
    {
        if (!IsInitialized || commands.IsEmpty) return;

        lock (_interceptLock)
        {
            foreach (var command in commands)
            {
                if (_interceptedDeviceIds.Contains(command.RuntimeDeviceId))
                    _poseOverrides[command.RuntimeDeviceId] = command;
            }
        }
    }

    private static TrackerBase Clone(TrackerBase tracker) => new()
    {
        Serial = tracker.Serial,
        Role = tracker.Role,
        ConnectionState = tracker.ConnectionState,
        TrackingState = tracker.TrackingState,
        Position = tracker.Position,
        Orientation = Quaternion.Normalize(tracker.Orientation),
        Velocity = tracker.Velocity,
        Acceleration = tracker.Acceleration,
        AngularVelocity = tracker.AngularVelocity,
        AngularAcceleration = tracker.AngularAcceleration
    };
}
