using System.Collections.ObjectModel;
using System.Numerics;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Installer.ViewModels;
using Amethyst.Models;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Avalonia;
using Avalonia.Controls;

namespace Amethyst.DesignTime;

/// <summary>
///     Design-time sample data. The Avalonia previewer boots the real App
///     (App.Initialize) and then instantiates the opened page or control,
///     but never runs the desktop startup: no plugins are composed and no
///     settings file is read. This seeder fills the shared stores instead,
///     so every page and control rendered in the designer always has data:
///     sample device wrappers and providers, a healthy sample service with
///     input actions and pose interception, configured-device records with
///     an active profile, default trackers, handoff rules, and plugin-list
///     entries.
///     The <see cref="DesignSampleSwitcher" /> cycles a few scenarios
///     (full setup, single device, device errors, empty) by re-applying
///     this seed. Everything here is strictly design-mode-only and is
///     never persisted: the runtime never calls into this class.
/// </summary>
public static class DesignData
{
    // Sample plugin GUIDs; the service reuses the primary device's GUID
    // (the dictionaries are separate, so the overlap is harmless)
    public const string KinectGuid = "STUB";
    public const string ControllerGuid = "STUB2";
    public const string ServiceGuid = "STUB";

    // Scenario ids, cycled by the design sample switcher
    private const int ScenarioFullSetup = 0;
    private const int ScenarioSingleDevice = 1;
    private const int ScenarioDeviceErrors = 2;
    private const int ScenarioEmpty = 3;

    private static readonly string[] ScenarioNames =
        ["Full setup", "Single device", "Device errors", "Empty"];

    private static bool _seeded;
    private static int _scenario;

    private static TrackingDevice _kinect;
    private static TrackingDevice _controllerHealthy;
    private static TrackingDevice _controllerError;

    /// <summary> Name of the currently applied sample scenario </summary>
    public static string CurrentScenario => ScenarioNames[_scenario];

    /// <summary>
    ///     Fill the shared stores with sample data. Called once from
    ///     App.Initialize in design mode; re-applying a scenario later
    ///     only rewrites the mutable parts.
    /// </summary>
    public static void Seed()
    {
        if (!Design.IsDesignMode || _seeded) return;
        _seeded = true;

        // Sample device wrappers: a healthy depth sensor and a secondary
        // controller tracker whose instance turns error in one scenario
        _kinect = new TrackingDevice("Sample Kinect", KinectGuid, "",
            new Version(1, 2, 0), new SampleDevice(
                "Azure Kinect (Sample)", "SAMPLE-001", "USB-SAMPLE-001",
                TrackerPresetId.SevenPoint, flipSupported: true, errorState: false));

        _controllerHealthy = new TrackingDevice("Sample Controller Tracker", ControllerGuid, "",
            new Version(0, 9, 5), new SampleDevice(
                "PS Move Controller (Sample)", "SAMPLE-002", "USB-SAMPLE-002",
                TrackerPresetId.ThreePoint, flipSupported: false, errorState: false));

        _controllerError = new TrackingDevice("Sample Controller Tracker", ControllerGuid, "",
            new Version(0, 9, 5), new SampleDevice(
                "PS Move Controller (Sample)", "SAMPLE-002", "USB-SAMPLE-002",
                TrackerPresetId.ThreePoint, flipSupported: false, errorState: true));

        // The 'Add device' flow and the grouped sidebar need providers
        AppPlugins.DeviceProvidersList[KinectGuid] =
            new SampleProvider(_kinect.Device, supportsMultipleDevices: true);
        AppPlugins.DeviceProvidersList[ControllerGuid] =
            new SampleProvider(_controllerHealthy.Device, supportsMultipleDevices: false);

        // A healthy sample service: controller inputs and pose interception,
        // so the handoff manager and joint expanders have data to render
        AppPlugins.ServiceEndpointsList.Clear();
        AppPlugins.ServiceEndpointsList[ServiceGuid] =
            new ServiceEndpoint("Sample VR (OpenXR)", ServiceGuid, "",
                new Version(1, 0, 0), new SampleService());
        AppData.Settings.ServiceEndpointPluginId = ServiceGuid;

        ApplyScenario(ScenarioFullSetup);
    }

    /// <summary> Switch to the next sample scenario (design mode only) </summary>
    public static void CycleScenario()
    {
        if (!Design.IsDesignMode) return;

        _scenario = (_scenario + 1) % ScenarioNames.Length;
        ApplyScenario(_scenario);
    }

    // ------------------------------------------------------------------
    // Scenario application
    // ------------------------------------------------------------------

    private static void ApplyScenario(int scenario)
    {
        var settings = AppData.Settings;

        // The controller instance turns unhealthy in the error scenario
        AppPlugins.RegisterDeviceWrapper(KinectGuid, _kinect);
        AppPlugins.RegisterDeviceWrapper(ControllerGuid,
            scenario == ScenarioDeviceErrors ? _controllerError : _controllerHealthy);

        // Fresh stores: the designer never persists any of this
        settings.ConfiguredDevices.Clear();
        settings.Profiles.Clear();
        settings.HandoffRules.Clear();
        settings.Trackers.Clear();
        AppSettings.EnsureDefaultTrackers(settings);

        var profile = new TrackingProfile { Id = "default", DisplayName = "Default" };
        settings.Profiles.Add(profile);
        settings.ActiveProfileId = profile.Id;

        // Plugin list: one healthy provider pair, plus a permanently broken
        // plugin so the manager's error section always has a row
        AppPlugins.LoadAttemptedPluginsList.Clear();
        if (scenario != ScenarioEmpty)
        {
            AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
            {
                Name = "Sample Kinect",
                Guid = KinectGuid,
                Publisher = "K2VR Team",
                Website = "https://docs.k2vr.tech/",
                Version = new Version(1, 2, 0),
                Folder = "plugins/SampleKinect",
                Status = AppPlugins.PluginLoadError.NoError
            });

            if (scenario == ScenarioFullSetup || scenario == ScenarioDeviceErrors)
                AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
                {
                    Name = "Sample Controller Tracker",
                    Guid = ControllerGuid,
                    Publisher = "K2VR Team",
                    Website = "https://docs.k2vr.tech/",
                    Version = new Version(0, 9, 5),
                    Folder = "plugins/SampleController",
                    Status = AppPlugins.PluginLoadError.NoError
                });
        }

        AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
        {
            Name = "Sample Broken Sensor",
            Guid = "SAMPLE-BROKEN-SENSOR",
            Publisher = "Sample Corp",
            Website = "https://docs.k2vr.tech/",
            Version = new Version(0, 1, 0),
            Folder = "plugins/SampleBroken",
            Status = AppPlugins.PluginLoadError.Other,
            Error = "Could not load the plugin assembly (design sample)."
        });

        switch (scenario)
        {
            case ScenarioFullSetup:
                AddConfiguredDevice(settings, profile, _kinect, flipEnabled: true);
                AddConfiguredDevice(settings, profile, _controllerHealthy);
                AddHandoffRule(settings, "openvr::role::LeftController",
                    TrackedJointType.JointHandLeft, enabled: true);
                break;

            case ScenarioSingleDevice:
                AddConfiguredDevice(settings, profile, _kinect, flipEnabled: true);
                break;

            case ScenarioDeviceErrors:
                AddConfiguredDevice(settings, profile, _kinect, flipEnabled: true);
                AddConfiguredDevice(settings, profile, _controllerError);
                AddHandoffRule(settings, "openvr::role::LeftController",
                    TrackedJointType.JointHandLeft, enabled: true);
                AddHandoffRule(settings, "openvr::role::RightController",
                    TrackedJointType.JointHandRight, enabled: false);
                break;
        }

        // Refresh every design surface bound to these stores
        settings.Trackers.ToList().ForEach(tracker => tracker.OnPropertyChanged());
        settings.OnPropertyChanged();
        DevicesPageViewModel.NotifyExternalChange();
    }

    private static void AddConfiguredDevice(
        AppSettings settings, TrackingProfile profile, TrackingDevice device, bool flipEnabled = false)
    {
        var record = new ConfiguredDeviceRecord
        {
            PluginId = device.Guid,
            Serial = device.Serial,
            HardwareSerial = device.Device.HardwareSerial,
            FlipEnabled = flipEnabled
        };

        settings.ConfiguredDevices.Add(record);
        profile.ActiveDeviceKeys.Add(record.DeviceKey);
    }

    private static void AddHandoffRule(
        AppSettings settings, string targetKey, TrackedJointType jointRole, bool enabled)
    {
        settings.HandoffRules.Add(new HandoffRule
        {
            TargetKey = targetKey,
            Enabled = enabled,
            AuxiliarySource = new JointSourceRef
            {
                PluginId = KinectGuid,
                Serial = _kinect.Serial,
                JointRole = jointRole
            }
        });
    }

    // ------------------------------------------------------------------
    // Sample view models, for controls opened directly in the designer
    // ------------------------------------------------------------------

    /// <summary> A device configurator over sample plugin metadata </summary>
    public static DeviceConfiguratorViewModel SampleDeviceConfigurator()
    {
        if (!Design.IsDesignMode) return null;
        Seed();

        return new DeviceConfiguratorViewModel(
        [
            new DeviceConfiguratorEntry(
                KinectGuid, "Sample Kinect",
                Publisher: "K2VR Team", Version: "1.2.0",
                Website: "https://docs.k2vr.tech/",
                HasDependencyInstaller: true, IsSupported: true),
            new DeviceConfiguratorEntry(
                ControllerGuid, "Sample Controller Tracker",
                Publisher: "K2VR Team", Version: "0.9.5",
                Website: "https://docs.k2vr.tech/", IsSupported: true),
            new DeviceConfiguratorEntry(
                "SAMPLE-BROKEN-SENSOR", "Sample Deprecated Sensor",
                Publisher: "Sample Corp", Version: "0.1.0",
                Website: "https://docs.k2vr.tech/", IsSupported: false,
                UnsupportedReason: DeviceUnsupportedReason.AlreadyConfigured)
        ]);
    }

    /// <summary> A preset configurator over the healthy sample device </summary>
    public static SmartPresetConfiguratorViewModel SamplePresetConfigurator()
    {
        if (!Design.IsDesignMode) return null;
        Seed();

        return new SmartPresetConfiguratorViewModel(_kinect);
    }

    /// <summary> A joint source picker over the sample waist tracker </summary>
    public static JointSourcePickerViewModel SampleJointSourcePicker()
    {
        if (!Design.IsDesignMode) return null;
        Seed();

        var tracker = AppData.Settings.Trackers
                       .FirstOrDefault(candidate => candidate.Role == TrackerType.TrackerWaist)
                   ?? AppData.Settings.Trackers.FirstOrDefault();
        return tracker is null ? null : new JointSourcePickerViewModel(tracker);
    }

    /// <summary> A fusion configurator fusing the controller into the Kinect </summary>
    public static FusionConfiguratorViewModel SampleFusionConfigurator()
    {
        if (!Design.IsDesignMode) return null;
        Seed();

        return new FusionConfiguratorViewModel(_kinect, [_controllerHealthy]);
    }

    /// <summary> A handoff manager over the sample interceptable devices </summary>
    public static HandoffManagerViewModel SampleHandoffManager()
    {
        if (!Design.IsDesignMode) return null;
        Seed();

        var viewModel = new HandoffManagerViewModel
        {
            // The sample endpoint is intercept-ready; the rows below are
            // sample content, Refresh() never runs in the designer
            IsInterceptAvailable = true
        };

        var leftRule = new HandoffRule
        {
            TargetKey = "openvr::role::LeftController",
            Enabled = true,
            AuxiliarySource = new JointSourceRef
            {
                PluginId = KinectGuid,
                Serial = _kinect.Serial,
                JointRole = TrackedJointType.JointHandLeft
            }
        };

        foreach (var info in SampleInterceptableDevices())
        {
            var item = new HandoffDeviceItem { Info = info };
            if (info.TargetKey == leftRule.TargetKey)
            {
                item.Rule = new HandoffRuleItem { Rule = leftRule, Owner = viewModel };
                item.HandoffStateText = "Active handoff";
                item.BlendAlpha = 0.85;
            }

            viewModel.Devices.Add(item);
        }

        viewModel.Rules.Add(new HandoffRuleItem { Rule = leftRule, Owner = viewModel });
        return viewModel;
    }

    private static IReadOnlyList<InterceptableDeviceInfo> SampleInterceptableDevices() =>
    [
        new InterceptableDeviceInfo(
            "openvr::role::Hmd", 0, "HMD-SAMPLE", "Sample VR",
            "Sample HMD", InterceptDeviceClass.Hmd),
        new InterceptableDeviceInfo(
            "openvr::role::LeftController", 1, "LHR-SAMPLE-01", "Sample VR",
            "Sample Left Controller", InterceptDeviceClass.LeftController),
        new InterceptableDeviceInfo(
            "openvr::role::RightController", 2, "LHR-SAMPLE-02", "Sample VR",
            "Sample Right Controller", InterceptDeviceClass.RightController),
        new InterceptableDeviceInfo(
            "openvr::serial::TRACKER-SAMPLE", 3, "TRACKER-SAMPLE", "Sample VR",
            "Sample Generic Tracker", InterceptDeviceClass.GenericTracker)
    ];

    /// <summary> A diagnostics drawer snapshot with sample rows </summary>
    public static DiagnosticsViewModel SampleDiagnostics()
    {
        if (!Design.IsDesignMode) return null;
        Seed();

        var viewModel = new DiagnosticsViewModel
        {
            // Open by default so the drawer renders content in the designer
            IsExpanded = true
        };

        viewModel.Devices.Add(new DeviceDiagnosticsRow
        {
            DeviceKey = _kinect.DeviceKey,
            DisplayName = "Sample Kinect",
            FpsText = "30 Hz",
            JointsText = "21",
            IsFlipped = false,
            IsPreviewSource = true
        });
        viewModel.Devices.Add(new DeviceDiagnosticsRow
        {
            DeviceKey = _controllerHealthy.DeviceKey,
            DisplayName = "Sample Controller Tracker",
            FpsText = "60 Hz",
            JointsText = "6",
            IsFlipped = true,
            IsPreviewSource = false
        });

        viewModel.Trackers.Add(new TrackerDiagnosticsRow
        {
            RoleName = "Waist", Serial = "1", StateText = "Tracked"
        });
        viewModel.Trackers.Add(new TrackerDiagnosticsRow
        {
            RoleName = "Left foot", Serial = "3", StateText = "Tracked"
        });
        viewModel.Trackers.Add(new TrackerDiagnosticsRow
        {
            RoleName = "Right foot", Serial = "4", StateText = "Inferred"
        });

        viewModel.Handoffs.Add(new HandoffDiagnosticsRow
        {
            TargetName = "Sample Left Controller",
            StateText = "Active handoff",
            BlendText = "85%"
        });

        return viewModel;
    }

    /// <summary> Profiles over the seeded settings store </summary>
    public static ProfilesViewModel SampleProfiles()
    {
        if (!Design.IsDesignMode) return null;
        Seed();

        return new ProfilesViewModel();
    }

    /// <summary> A guided setup over sample plugin metadata </summary>
    public static GuidedSetupViewModel SampleGuidedSetup()
    {
        if (!Design.IsDesignMode) return null;

        return new GuidedSetupViewModel(new GuidedSetupOptions
        {
            DevicePlugins =
            [
                new SetupPlugin
                {
                    Name = "Sample Kinect", Guid = KinectGuid,
                    Publisher = "K2VR Team", Website = "https://docs.k2vr.tech/"
                },
                new SetupPlugin
                {
                    Name = "Sample Controller Tracker", Guid = ControllerGuid,
                    Publisher = "K2VR Team", Website = "https://docs.k2vr.tech/"
                }
            ],
            ServicePlugins =
            [
                new SetupPlugin
                {
                    Name = "Sample VR (OpenXR)", Guid = ServiceGuid,
                    Publisher = "K2VR Team", Website = "https://docs.k2vr.tech/"
                }
            ],
            InitialDevicePluginId = KinectGuid,
            InitialServicePluginId = ServiceGuid
        });
    }

    // ------------------------------------------------------------------
    // Sample contract implementations (design-mode-only)
    // ------------------------------------------------------------------

    /// <summary>
    ///     A design-time tracking device: a standing skeleton with a healthy
    ///     or error status, a flip flag, and a small settings panel. Never
    ///     exported, never loaded outside the designer.
    /// </summary>
    private sealed class SampleDevice : ITrackingDevice
    {
        private readonly string _displayName;
        private readonly string _serial;
        private readonly string _hardwareSerial;
        private readonly TrackerPresetId _recommendedPreset;
        private readonly bool _flipSupported;
        private readonly bool _errorState;

        public SampleDevice(string displayName, string serial, string hardwareSerial,
            TrackerPresetId recommendedPreset, bool flipSupported, bool errorState)
        {
            _displayName = displayName;
            _serial = serial;
            _hardwareSerial = hardwareSerial;
            _recommendedPreset = recommendedPreset;
            _flipSupported = flipSupported;
            _errorState = errorState;

            SettingsInterfaceRoot = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"{displayName} — settings (design sample)",
                        FontWeight = Avalonia.Media.FontWeight.SemiBold
                    },
                    new TextBlock
                    {
                        Text = "This panel stands in for the plugin's own settings UI " +
                               "while editing the layout in the Avalonia designer.",
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        Opacity = 0.7
                    }
                }
            };
        }

        // The joints shown: a static, standing skeleton
        public ObservableCollection<TrackedJoint> TrackedJoints { get; } =
            PluginPlaceholders.StandingSkeletonJoints();

        // Identity
        public string Serial => _serial;
        public string HardwareSerial => _hardwareSerial;
        public string DisplayName => _displayName;
        public TrackerPresetId DefaultRecommendedPreset => _recommendedPreset;
        public bool IsReadOnlySource => false;

        // The sample is "connected" unless it plays the error scenario
        public bool IsInitialized => !_errorState;
        public bool IsSkeletonTracked => !_errorState;
        public bool IsPositionFilterBlockingEnabled => false;
        public bool IsPhysicsOverrideEnabled => false;
        public bool IsSelfUpdateEnabled => false;
        public bool IsFlipSupported => _flipSupported;
        public bool IsAppOrientationSupported => !_errorState;

        public object SettingsInterfaceRoot { get; }

        public int DeviceStatus => _errorState ? 1 : 0;
        public string DeviceStatusString => _errorState
            ? "E_FAIL\nDEVICE LOST\nThe sample device could not connect (design sample)"
            : "S_OK\nCONNECTED\nThe sample device is tracking a standing skeleton (design sample)";
        public Uri ErrorDocsUri => new("https://docs.k2vr.tech/");

        public Task OnLoad() => Task.CompletedTask;
        public Task Initialize() => Task.CompletedTask;
        public Task Shutdown() => Task.CompletedTask;

        // The pose table is static: nothing to update
        public void Update()
        {
        }

        public void SignalJoint(int jointId)
        {
        }
    }

    /// <summary>
    ///     A design-time service endpoint: healthy, with two controller
    ///     input actions and pose interception over sample external
    ///     devices. Never exported, never loaded outside the designer.
    /// </summary>
    private sealed class SampleService : IServiceEndpoint, IPoseInterceptSink
    {
        public bool IsRestartOnChangesNeeded => false;
        public InputActions ControllerInputActions { get; set; } = new();

        // Amethyst lifecycle hooks the service may request; unused here
        public bool CanAutoStartAmethyst => false;
        public bool AutoStartAmethyst { get; set; }
        public bool AutoCloseAmethyst { get; set; }
        public bool IsAmethystVisible => true;

        public string TrackingSystemName => "Sample VR";

        // A neutral headset pose so calibration views have a reference
        public (Vector3 Position, Quaternion Orientation)? HeadsetPose =>
            (Vector3.Zero, Quaternion.Identity);

        public object SettingsInterfaceRoot { get; } = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock
                {
                    Text = "Sample VR (OpenXR) — settings (design sample)",
                    FontWeight = Avalonia.Media.FontWeight.SemiBold
                },
                new TextBlock
                {
                    Text = "This panel stands in for the service plugin's own settings UI " +
                           "while editing the layout in the Avalonia designer.",
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    Opacity = 0.7
                }
            }
        };

        public int ServiceStatus => 0;
        public string ServiceStatusString =>
            "S_OK\nRUNNING\nThe sample service endpoint is active (design sample)";
        public Uri ErrorDocsUri => new("https://docs.k2vr.tech/");

        // Two input actions per controller-fed tracker, for the joint
        // expanders' input binding pickers
        public Dictionary<TrackerType, SortedSet<IKeyInputAction>> SupportedInputActions { get; } =
            new()
            {
                [TrackerType.TrackerLeftFoot] = NewActions("Sample left foot press", "Sample left foot slide"),
                [TrackerType.TrackerRightFoot] = NewActions("Sample right foot press", "Sample right foot slide"),
                [TrackerType.TrackerWaist] = NewActions("Sample waist press", "Sample waist slide")
            };

        public SortedSet<TrackerType> AdditionalSupportedTrackerTypes { get; } =
            [TrackerType.TrackerLeftElbow, TrackerType.TrackerRightElbow];

        private static SortedSet<IKeyInputAction> NewActions(string pressName, string slideName) =>
        [
            new KeyInputAction<bool> { Name = pressName },
            new KeyInputAction<double> { Name = slideName }
        ];

        public Task OnLoad() => Task.CompletedTask;
        public Task Initialize() => Task.CompletedTask;
        public Task Shutdown() => Task.CompletedTask;

        public void Heartbeat()
        {
        }

        public void DisplayToast((string Title, string Text) message)
        {
        }

        public bool? RequestServiceRestart(string reason, bool wantReply = false) => false;

        public TrackerBase GetTrackerPose(string contains, bool canBeFromAmethyst = true)
        {
            return new TrackerBase { Serial = "SAMPLE-HMD", Role = TrackerType.TrackerHead };
        }

        public Task<IEnumerable<(TrackerBase Tracker, bool Success)>> SetTrackerStates(
            IEnumerable<TrackerBase> trackerBases, bool wantReply = true)
        {
            return Task.FromResult(wantReply
                ? trackerBases.Select(tracker => (tracker, true))
                : null);
        }

        public Task<IEnumerable<(TrackerBase Tracker, bool Success)>> UpdateTrackerPoses(
            IEnumerable<TrackerBase> trackerBases, bool wantReply = true,
            CancellationToken? token = null)
        {
            return Task.FromResult(wantReply
                ? trackerBases.Select(tracker => (tracker, true))
                : null);
        }

        public Task<(int Status, string StatusMessage, long PingTime)> TestConnection()
        {
            return Task.FromResult<(int Status, string StatusMessage, long PingTime)>(
                (0, "The sample service endpoint is active", 4));
        }

        public Task ProcessKeyInput(IKeyInputAction action, object data, TrackerType? receiver,
            CancellationToken? token = null)
        {
            return Task.CompletedTask;
        }

        // === IPoseInterceptSink: the handoff manager's design data ===

        public bool IsInterceptAvailable => true;

        public IReadOnlyList<InterceptableDeviceInfo> GetInterceptableDevices() =>
            SampleInterceptableDevices();

        public bool TryResolveRuntimeDeviceId(string targetKey, out uint runtimeDeviceId)
        {
            foreach (var info in SampleInterceptableDevices())
                if (string.Equals(info.TargetKey, targetKey, StringComparison.OrdinalIgnoreCase))
                {
                    runtimeDeviceId = info.RuntimeDeviceId;
                    return true;
                }

            runtimeDeviceId = 0;
            return false;
        }

        public ITrackingDeviceProvider RawDevicesTap => null;

        public Task<bool> SetInterceptEnabledAsync(
            uint runtimeDeviceId, bool enabled, CancellationToken ct = default)
        {
            return Task.FromResult(true);
        }

        public void WritePoseOverrides(ReadOnlySpan<PoseOverrideCommand> commands)
        {
        }
    }

    /// <summary>
    ///     A design-time device provider: exposes one sample device, either
    ///     as a single-instance provider or one allowing more instances.
    /// </summary>
    private sealed class SampleProvider : ITrackingDeviceProvider
    {
        private readonly ITrackingDevice _device;

        public SampleProvider(ITrackingDevice device, bool supportsMultipleDevices)
        {
            _device = device;
            SupportsMultipleDevices = supportsMultipleDevices;
        }

        public DeviceDiscoveryMode DiscoveryMode => DeviceDiscoveryMode.StaticOrManual;

        public ObservableCollection<ITrackingDevice> Devices { get; } = [];

        public object ProviderSettingsRoot { get; } = new TextBlock
        {
            Text = "Sample provider settings (design data).",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Opacity = 0.7
        };

        public bool SupportsMultipleDevices { get; }

        public Task OnLoad()
        {
            Devices.Clear();
            Devices.Add(_device);
            return Task.CompletedTask;
        }

        public Task<ITrackingDevice> CreateDeviceAsync(
            string savedSerial = null, CancellationToken ct = default)
        {
            return Task.FromResult(_device);
        }

        public Task RemoveDeviceAsync(ITrackingDevice device, CancellationToken ct = default)
        {
            return Task.CompletedTask;
        }

        public Task Shutdown() => Task.CompletedTask;
    }
}
