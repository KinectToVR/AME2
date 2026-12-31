using System.Collections.ObjectModel;
using System.Numerics;
using System.Threading;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Controls;
using Amethyst.Installer.ViewModels;
using Amethyst.Installer.Views;
using Amethyst.Models;
using Amethyst.Pages;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Amethyst.Views;
using Amethyst.Views.General;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Labs.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;
using TrackingDevice = Amethyst.Models.TrackingDevice;

namespace Amethyst.Tests.UI;

/// <summary>
///     Wave 2 real headless Avalonia UI &amp; visual-tree behavioral test suite.
///     Mounts real views and dialogs in headless Windows, drives real UI
///     interactions, and asserts visual-tree, localization, and state invariants.
/// </summary>
public class RealUiBehaviorTests
{
    private static int _loggerInitialized;

    static RealUiBehaviorTests()
    {
        AppSettings.DoNotSaveSettings = true;
    }

    private static void EnsureInitialized()
    {
        if (Interlocked.Exchange(ref _loggerInitialized, 1) == 0)
        {
            Logger.Init(Path.Combine(AppContext.BaseDirectory,
                $"Amethyst.Tests_{DateTime.Now:yyyyMMdd-HHmmss.ffffff}.log"));
        }

        Interfacing.LoadJsonStringResourcesEnglish();
        Interfacing.LoadJsonStringResources("en");
    }

    private sealed class TestState
    {
        public AppSettings Settings { get; init; }
        public AppDataContainer LocalSettings { get; init; }
        public bool SettingsTabSetupFinished { get; init; }
        public bool GeneralTabSetupFinished { get; init; }
        public bool AppTrackersInitialized { get; init; }
        public bool AppTrackersSpawned { get; init; }
        public string ServiceEndpointId { get; init; }
    }

    private static TestState Reset()
    {
        var state = new TestState
        {
            Settings = AppData.Settings,
            LocalSettings = PathsHandler.LocalSettings,
            SettingsTabSetupFinished = Shared.Settings.SettingsTabSetupFinished,
            GeneralTabSetupFinished = Shared.General.GeneralTabSetupFinished,
            AppTrackersInitialized = Interfacing.AppTrackersInitialized,
            AppTrackersSpawned = Interfacing.AppTrackersSpawned,
            ServiceEndpointId = AppData.Settings?.ServiceEndpointPluginId
        };

        foreach (var d in LargeDialog.OpenDialogs.ToList())
            d.HideImmediate();

        AppPlugins.TrackingDevicesList.Clear();
        AppPlugins.TrackingDevicesByKeys.Clear();
        AppPlugins.ServiceEndpointsList.Clear();
        AppPlugins.LoadAttemptedPluginsList.Clear();
        GeneralViewModel.SetPreviewDeviceKey(string.Empty);

        AppData.Settings = AppSettings.CreateDefaults();
        AppData.Settings.TeachingTipShownSilhouetteOverride = true;
        AppData.Settings.PoseCaptureTipShown = true;
        PathsHandler.LocalSettings = new AppDataContainer();
        Interfacing.AppTrackersInitialized = false;
        Interfacing.AppTrackersSpawned = false;
        Shared.Settings.SettingsTabSetupFinished = false;
        Shared.General.GeneralTabSetupFinished = true;
        return state;
    }

    private static void Restore(TestState state)
    {
        foreach (var d in LargeDialog.OpenDialogs.ToList())
            d.HideImmediate();

        AppData.Settings = state.Settings;
        PathsHandler.LocalSettings = state.LocalSettings;
        Shared.Settings.SettingsTabSetupFinished = state.SettingsTabSetupFinished;
        Shared.General.GeneralTabSetupFinished = state.GeneralTabSetupFinished;
        Interfacing.AppTrackersInitialized = state.AppTrackersInitialized;
        Interfacing.AppTrackersSpawned = state.AppTrackersSpawned;

        AppPlugins.TrackingDevicesList.Clear();
        AppPlugins.TrackingDevicesByKeys.Clear();
        AppPlugins.ServiceEndpointsList.Clear();
        AppPlugins.LoadAttemptedPluginsList.Clear();
        GeneralViewModel.SetPreviewDeviceKey(string.Empty);
        AppTrackingRuntime.App.Engine.ApplyConfig(new TrackingEngineConfig());
    }

    // ------------------------------------------------------------------
    // 1. Full visual-tree localization & placeholder audit
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void AllPrimaryViewsAndDialogsHaveResolvedLocalizationAndNonZeroBounds()
    {
        EnsureInitialized();
        var state = Reset();
        try
        {
            var sink = new StubInterceptSink
            {
                IsInterceptAvailable = true,
                Devices =
                [
                    new InterceptableDeviceInfo(
                        "openvr::role::LeftController",
                        1,
                        "Left Controller",
                        "LCTRL-1",
                        "holographic",
                        InterceptDeviceClass.LeftController)
                ]
            };
            RegisterEndpoint("TEST-ENDPOINT", "TestVR", sink: sink);

            var (optical, _) = RegisterDevice("OPTICAL-1", "Optical Camera", "OPT-001",
                TrackedJointType.JointHead, TrackedJointType.JointSpineWaist,
                TrackedJointType.JointFootLeft, TrackedJointType.JointFootRight,
                TrackedJointType.JointHandLeft, TrackedJointType.JointHandRight);
            var (imu, _) = RegisterDevice("IMU-1", "Waist IMU", "IMU-001",
                TrackedJointType.JointSpineWaist);
            AppData.Settings.ConfigureDevice(optical);
            AppData.Settings.ConfigureDevice(imu);

            TrackingProfileManager.CreateProfileFromCurrent("Custom Audit Profile");

            var waist = AppData.Settings.Trackers.First(t => t.Role == TrackerType.TrackerWaist);

            var views = new (string Name, Func<Control> Factory)[]
            {
                ("Devices", () => new Amethyst.Pages.Devices()),
                ("Settings", () => new Amethyst.Pages.Settings()),
                ("General", () => new Amethyst.Pages.General()),
                ("ProfilesView", () => new ProfilesView { ViewModel = new ProfilesViewModel() }),
                ("HandoffManagerView", () => new HandoffManagerView { ViewModel = new HandoffManagerViewModel() }),
                ("FusionConfigurator", () => new FusionConfigurator
                {
                    ViewModel = new FusionConfiguratorViewModel(optical, [imu])
                }),
                ("SmartPresetConfigurator", () => new SmartPresetConfigurator
                {
                    ViewModel = new SmartPresetConfiguratorViewModel(optical)
                }),
                ("JointSourcePicker", () => new JointSourcePicker
                {
                    DataContext = new JointSourcePickerViewModel(waist)
                }),
                ("DeviceConfiguratorView", () => new DeviceConfiguratorView
                {
                    ViewModel = new DeviceConfiguratorViewModel([
                        new DeviceConfiguratorEntry("SAMPLE-CAM", "Sample Camera", IsSupported: true)
                    ])
                }),
                ("GuidedSetupView", () => new GuidedSetupView
                {
                    ViewModel = new GuidedSetupViewModel(new GuidedSetupOptions
                    {
                        DevicePlugins =
                        [
                            new SetupPlugin
                            {
                                Name = "Sample Camera",
                                Guid = "SAMPLE-CAM:SETUP",
                                Publisher = "Test Publisher",
                                Website = "https://example.org"
                            }
                        ],
                        ServicePlugins =
                        [
                            new SetupPlugin
                            {
                                Name = "Sample VR",
                                Guid = "SAMPLE-VR:SETUP",
                                Publisher = "Test Publisher",
                                Website = "https://example.org"
                            }
                        ]
                    })
                })
            };

            var violations = new List<string>();
            foreach (var (name, factory) in views)
            {
                var control = factory();
                var window = new Window { Content = control, Width = 1280, Height = 800 };
                try
                {
                    window.Show();
                    FlushLayout(window);

                    if (control.Bounds.Width <= 0 || control.Bounds.Height <= 0)
                        violations.Add($"{name}: zero bounds ({control.Bounds.Width}x{control.Bounds.Height})");

                    var visibleTexts = control.GetVisualDescendants()
                        .OfType<TextBlock>()
                        .Where(tb => tb.IsVisible && !string.IsNullOrWhiteSpace(tb.Text))
                        .ToList();

                    foreach (var tb in visibleTexts)
                    {
                        var text = tb.Text!.Trim();
                        if (text.StartsWith('/'))
                            violations.Add($"{name}: raw translation key \"{text}\"");
                        if (text.Contains("{0}") || text.Contains("{1}") ||
                            text.Contains("{2}") || text.Contains("{3}"))
                            violations.Add($"{name}: unformatted placeholder \"{text}\"");
                    }
                }
                finally
                {
                    if (control is SmartPresetConfigurator spc)
                        spc.ViewModel?.Close();
                    window.Close();
                }
            }

            Assert.True(violations.Count == 0,
                "Localization/placeholder/bounds audit failures:\n" + string.Join("\n", violations));
        }
        finally
        {
            Restore(state);
        }
    }

    // ------------------------------------------------------------------
    // 2. JointSettingsExpander real toggle & pairing behavior
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void JointSettingsExpanderToggleUpdatesStateAndLocksLastActiveTracker()
    {
        EnsureInitialized();
        var state = Reset();
        var window = new Window();
        try
        {
            AppData.Settings.Trackers.Clear();
            AppData.Settings.UseTrackerPairs = false;

            var waist = new AppTracker
            {
                Role = TrackerType.TrackerWaist,
                Serial = "AME-WAIST",
                IsActiveEnabled = true
            };
            var leftFoot = new AppTracker
            {
                Role = TrackerType.TrackerLeftFoot,
                Serial = "AME-LFOOT",
                IsActiveEnabled = true
            };
            AppData.Settings.Trackers.Add(waist);
            AppData.Settings.Trackers.Add(leftFoot);

            var waistExpander = new JointSettingsExpander { Role = TrackerType.TrackerWaist };
            var footExpander = new JointSettingsExpander { Role = TrackerType.TrackerLeftFoot };
            var stack = new StackPanel { Children = { waistExpander, footExpander } };

            window = new Window { Content = stack, Width = 800, Height = 600 };
            window.Show();
            FlushLayout(window);

            Shared.Settings.SettingsTabSetupFinished = true;

            var waistToggle = GetAll<ToggleSwitch>(waistExpander).First();
            var footToggle = GetAll<ToggleSwitch>(footExpander).First();

            Assert.True(waistToggle.IsChecked);
            Assert.True(waistToggle.IsEnabled);
            Assert.True(footToggle.IsChecked);
            Assert.True(footToggle.IsEnabled);

            // Real UI click on Waist ToggleSwitch turns it off without infinite re-entry
            Click(window, waistToggle);
            FlushLayout(window);

            Assert.False(waist.IsActive);
            Assert.False(waistExpander.IsActive);

            // Only 1 active tracker remains: its ToggleSwitch must lock disabled
            Assert.True(leftFoot.IsActive);
            Assert.False(footExpander.CanToggleTracker);
            Assert.False(footToggle.IsEnabled);
        }
        finally
        {
            window.Close();
            Restore(state);
        }
    }

    [AvaloniaFact]
    public void JointSettingsExpanderPairsOnlyMatchingActiveStates()
    {
        EnsureInitialized();
        var state = Reset();
        var window = new Window();
        try
        {
            AppData.Settings.Trackers.Clear();
            AppData.Settings.UseTrackerPairs = true;

            AppData.Settings.Trackers.Add(new AppTracker
            {
                Role = TrackerType.TrackerLeftElbow,
                Serial = "AME-LELBOW",
                IsActiveEnabled = false
            });
            AppData.Settings.Trackers.Add(new AppTracker
            {
                Role = TrackerType.TrackerRightElbow,
                Serial = "AME-RELBOW",
                IsActiveEnabled = true
            });
            AppData.Settings.Trackers.Add(new AppTracker
            {
                Role = TrackerType.TrackerLeftFoot,
                Serial = "AME-LFOOT",
                IsActiveEnabled = true
            });
            AppData.Settings.Trackers.Add(new AppTracker
            {
                Role = TrackerType.TrackerRightFoot,
                Serial = "AME-RFOOT",
                IsActiveEnabled = true
            });

            var rightElbowExpander = new JointSettingsExpander { Role = TrackerType.TrackerRightElbow };
            var leftFootExpander = new JointSettingsExpander { Role = TrackerType.TrackerLeftFoot };
            var stack = new StackPanel { Children = { rightElbowExpander, leftFootExpander } };

            window = new Window { Content = stack, Width = 800, Height = 600 };
            window.Show();
            FlushLayout(window);

            // Mixed active/inactive elbows must NOT pair into "Elbow Trackers"
            Assert.Equal(1, rightElbowExpander.TrackersCount);
            Assert.False(rightElbowExpander.IsPairedTracker);
            Assert.DoesNotContain("Trackers", rightElbowExpander.Header, StringComparison.OrdinalIgnoreCase);

            // Both feet active with UseTrackerPairs == true must group into one paired expander
            Assert.Equal(2, leftFootExpander.TrackersCount);
            Assert.True(leftFootExpander.IsPairedTracker);
            Assert.Equal(
                Interfacing.LocalizedJsonString($"/SharedStrings/Joints/Pairs/{(int)TrackerType.TrackerLeftFoot}"),
                leftFootExpander.Header);
        }
        finally
        {
            window.Close();
            Restore(state);
        }
    }

    // ------------------------------------------------------------------
    // 3. JointSourcePicker real interaction, Euler readout & auto-anchor
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void JointSourcePickerRealSelectionFormatsEulerAndAppliesOnUseClick()
    {
        EnsureInitialized();
        var state = Reset();
        var window = new Window();
        try
        {
            var (wrapper, stub) = RegisterDevice("PICKER-DEV", "Picker Camera", "PC-01",
                TrackedJointType.JointSpineWaist, TrackedJointType.JointFootLeft);
            stub.TrackedJoints[0].Position = new Vector3(0.123f, 1.050f, -0.456f);
            stub.TrackedJoints[0].Orientation = Quaternion.CreateFromYawPitchRoll(0.5f, 0.25f, -0.1f);
            stub.TrackedJoints[0].PositionConfidence = 0.90f;
            stub.TrackedJoints[0].OrientationConfidence = 0.80f;
            AppData.Settings.ConfigureDevice(wrapper);

            var tracker = new AppTracker
            {
                Role = TrackerType.TrackerWaist,
                Serial = "AME-WAIST",
                IsActiveEnabled = true
            };
            AppData.Settings.Trackers.Add(tracker);

            var vm = new JointSourcePickerViewModel(tracker);
            var picker = new JointSourcePicker { DataContext = vm };

            window = new Window { Content = new Grid(), Width = 1200, Height = 800 };
            window.Show();
            FlushLayout(window);

            var dialog = new LargeDialog { Child = picker };
            dialog.Show(window);
            FlushLayout(window);

            // Real ListBox selection must not cause StackOverflowException
            var deviceRow = Assert.Single(vm.Devices);
            picker.DeviceListBox.SelectedItem = deviceRow;
            FlushLayout(window);

            Assert.True(vm.IsJointPanelOpen);
            Assert.Equal(2, vm.Joints.Count);

            picker.JointListBox.SelectedItem = vm.Joints[0];
            FlushLayout(window);

            vm.UpdateLivePose();
            Assert.StartsWith("Yaw:", vm.LiveYaw);
            Assert.EndsWith("°", vm.LiveYaw);
            Assert.StartsWith("Pitch:", vm.LivePitch);
            Assert.EndsWith("°", vm.LivePitch);
            Assert.StartsWith("Roll:", vm.LiveRoll);
            Assert.EndsWith("°", vm.LiveRoll);
            Assert.DoesNotContain("W:", vm.LiveOrientation);
            Assert.Contains("(", vm.LiveState);
            Assert.Contains(")", vm.LiveState);

            // Click UseButton to apply source to tracker
            Assert.True(picker.UseButton.IsEnabled);
            Click(window, picker.UseButton);
            FlushLayout(window);

            Assert.NotNull(tracker.PositionSource);
            Assert.Equal(wrapper.DeviceKey, tracker.PositionSource.DeviceKey);
            Assert.Equal(TrackedJointType.JointSpineWaist, tracker.PositionSource.JointRole);
            Assert.NotNull(tracker.OrientationSource);
            Assert.Equal(wrapper.DeviceKey, tracker.OrientationSource.DeviceKey);
        }
        finally
        {
            window.Close();
            Restore(state);
        }
    }

    [AvaloniaFact]
    public void JointSourcePickerSmartAutoAnchorChoosesHmdOrOpticalHeadDeviceJoint()
    {
        EnsureInitialized();
        var state = Reset();
        try
        {
            var (optical, _) = RegisterDevice("OPTICAL-HEAD", "Optical Sensor", "OPT-HEAD",
                TrackedJointType.JointHead, TrackedJointType.JointSpineWaist);
            var (imu, imuStub) = RegisterDevice("IMU-WAIST", "OwoTrack IMU", "IMU-W",
                TrackedJointType.JointSpineWaist);
            imuStub.DefaultRecommendedPreset = TrackerPresetId.WaistOnly;
            imuStub.TrackedJoints[0].PositionConfidence = 0f;
            imuStub.TrackedJoints[0].OrientationConfidence = 1f;

            AppData.Settings.ConfigureDevice(optical);
            AppData.Settings.ConfigureDevice(imu);

            // Case 1: Endpoint provides HeadsetPose -> auto-anchor to HMD
            RegisterEndpoint("EP-HMD", "SteamVR",
                headsetPose: (new Vector3(0f, 1.65f, 0f), Quaternion.Identity));

            var tracker1 = new AppTracker { Role = TrackerType.TrackerWaist, Serial = "AME-W1", IsActiveEnabled = true };
            var vm1 = new JointSourcePickerViewModel(tracker1);
            var imuRow1 = vm1.Devices.Single(d => d.Device.DeviceKey == imu.DeviceKey);
            vm1.SelectDeviceCommand.Execute(imuRow1);

            Assert.Equal(AnchorTargetKind.Hmd, vm1.AnchorTarget);
            Assert.Equal(AnchorFrameMode.YawOnly, vm1.AnchorFrameMode);
            Assert.Equal(AnchorPositionBehavior.ReplacePosition, vm1.AnchorPositionBehavior);

            // Case 2: Endpoint HeadsetPose == null (VRChat OSC / Null HMD) -> auto-anchor to optical JointHead
            AppPlugins.ServiceEndpointsList.Clear();
            RegisterEndpoint("EP-OSC", "VRChat OSC", headsetPose: null);

            var tracker2 = new AppTracker { Role = TrackerType.TrackerWaist, Serial = "AME-W2", IsActiveEnabled = true };
            var vm2 = new JointSourcePickerViewModel(tracker2);
            var imuRow2 = vm2.Devices.Single(d => d.Device.DeviceKey == imu.DeviceKey);
            vm2.SelectDeviceCommand.Execute(imuRow2);

            Assert.Equal(AnchorTargetKind.DeviceJoint, vm2.AnchorTarget);
            Assert.Equal(optical.DeviceKey, vm2.AnchorDeviceKey);
            Assert.Equal(TrackedJointType.JointHead, vm2.AnchorJointRole);
            Assert.Equal(AnchorFrameMode.YawOnly, vm2.AnchorFrameMode);
            Assert.Equal(AnchorPositionBehavior.ReplacePosition, vm2.AnchorPositionBehavior);
        }
        finally
        {
            Restore(state);
        }
    }

    [AvaloniaFact]
    public async Task TrackingEngineResolvesDeviceJointAnchorEndToEnd()
    {
        EnsureInitialized();
        var state = Reset();
        try
        {
            var opticalStub = new StubDevice("OPT-01");
            opticalStub.TrackedJoints.Add(new TrackedJoint
            {
                Name = "Head",
                Role = TrackedJointType.JointHead,
                Position = new Vector3(1.0f, 1.7f, -0.5f),
                Orientation = Quaternion.Identity,
                TrackingState = TrackedJointState.StateTracked
            });

            var imuStub = new StubDevice("IMU-01");
            imuStub.TrackedJoints.Add(new TrackedJoint
            {
                Name = "Waist",
                Role = TrackedJointType.JointSpineWaist,
                Position = Vector3.Zero,
                Orientation = Quaternion.Identity,
                PositionConfidence = 0f,
                OrientationConfidence = 1f,
                TrackingState = TrackedJointState.StateTracked
            });

            const string opticalKey = "OPT::OPT-01";
            const string imuKey = "IMU::IMU-01";

            var endpoint = new StubServiceEndpoint { HeadsetPose = null };
            var engine = new TrackingEngine(endpoint);
            engine.ApplyConfig(new TrackingEngineConfig
            {
                Devices =
                [
                    new EngineDeviceConfig { DeviceKey = opticalKey, Device = opticalStub },
                    new EngineDeviceConfig { DeviceKey = imuKey, Device = imuStub }
                ],
                Trackers =
                [
                    new EngineTrackerConfig
                    {
                        Role = TrackerType.TrackerWaist,
                        Serial = "AME-WAIST",
                        IsActive = true,
                        PositionFilterOption = JointPositionTrackingOption.NoPositionTrackingFilter,
                        PositionOffset = Vector3.Zero,
                        Fusion = new JointFusionConfig
                        {
                            Model = FusionModelType.Single,
                            PositionSources = [new JointSourceRef { PluginId = "IMU", Serial = "IMU-01", JointRole = TrackedJointType.JointSpineWaist }],
                            OrientationSources = [new JointSourceRef { PluginId = "IMU", Serial = "IMU-01", JointRole = TrackedJointType.JointSpineWaist }]
                        },
                        Anchor = new RelativeAnchorConfig
                        {
                            TargetKind = AnchorTargetKind.DeviceJoint,
                            TargetDeviceKey = opticalKey,
                            TargetJointRole = TrackedJointType.JointHead,
                            FrameMode = AnchorFrameMode.YawOnly,
                            PositionBehavior = AnchorPositionBehavior.ReplacePosition,
                            LocalOffset = new Vector3(0f, -0.6f, 0f)
                        }
                    }
                ],
                Calibrations = new Dictionary<string, CalibrationRecord>()
            });

            await engine.ProcessFrameAsync(deltaSecondsOverride: 0.05f);

            var snapshot = engine.CurrentSnapshot;
            Assert.NotNull(snapshot);
            var waistSnapshot = Assert.Single(snapshot.Trackers);
            Assert.Equal(1.0f, waistSnapshot.OutputPosition.X, precision: 3);
            Assert.Equal(1.1f, waistSnapshot.OutputPosition.Y, precision: 3);
            Assert.Equal(-0.5f, waistSnapshot.OutputPosition.Z, precision: 3);
        }
        finally
        {
            Restore(state);
        }
    }

    // ------------------------------------------------------------------
    // 4. LargeDialog real nested modal stack
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public async Task LargeDialogNestedStackSuspendsParentAndRestoresCleanly()
    {
        EnsureInitialized();
        var state = Reset();
        var window = new Window { Content = new Grid(), Width = 1000, Height = 700 };
        try
        {
            window.Show();
            FlushLayout(window);

            var parent = new LargeDialog { Child = new TextBlock { Text = "Parent" } };
            var child = new LargeDialog { Child = new TextBlock { Text = "Child" } };

            parent.Show(window);
            FlushLayout(window);

            Assert.Single(LargeDialog.OpenDialogs);
            Assert.True(parent.IsOpen);
            Assert.False(parent.IsSuspended);
            Assert.True(parent.IsHitTestVisible);

            // Opening child suspends/hides parent visually and from hit-testing
            child.Show(window);
            FlushLayout(window);

            Assert.Equal(2, LargeDialog.OpenDialogs.Count);
            Assert.True(parent.IsSuspended);
            Assert.False(parent.IsHitTestVisible);
            Assert.True(child.IsOpen);
            Assert.False(child.IsSuspended);

            // Wait past the 180 ms wall-clock fade transition and tick the headless render clock
            await Task.Delay(250);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(5);
            FlushLayout(window);
            Assert.Equal(0.0, parent.Backdrop.Opacity, precision: 2);
            Assert.Equal(0.0, parent.ContentBorder.Opacity, precision: 2);

            // Closing child restores parent
            child.HideImmediate();
            FlushLayout(window);

            Assert.Single(LargeDialog.OpenDialogs);
            Assert.False(parent.IsSuspended);
            Assert.True(parent.IsHitTestVisible);

            await Task.Delay(250);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(5);
            FlushLayout(window);
            Assert.Equal(1.0, parent.Backdrop.Opacity, precision: 2);
            Assert.Equal(1.0, parent.ContentBorder.Opacity, precision: 2);

            // Closing parent removes overlay cleanly
            parent.HideImmediate();
            FlushLayout(window);

            Assert.Empty(LargeDialog.OpenDialogs);
            Assert.False(parent.IsOpen);
            var overlay = OverlayLayer.GetOverlayLayer(window);
            Assert.DoesNotContain(overlay?.Children ?? [], c => c is DialogHost);
        }
        finally
        {
            window.Close();
            Restore(state);
        }
    }

    // ------------------------------------------------------------------
    // 5. SmartPresetConfigurator & BodySilhouetteControl visual behavior
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void SmartPresetConfiguratorStagesCustomEditsUntilApply()
    {
        EnsureInitialized();
        var state = Reset();
        SmartPresetConfiguratorViewModel vm = null;
        try
        {
            var (optical, _) = RegisterDevice("STAGE-OPT", "Optical", "SO-1",
                TrackedJointType.JointSpineWaist, TrackedJointType.JointFootLeft, TrackedJointType.JointFootRight);
            var (imu, _) = RegisterDevice("STAGE-IMU", "IMU", "SI-1",
                TrackedJointType.JointSpineWaist);
            AppData.Settings.ConfigureDevice(optical);
            AppData.Settings.ConfigureDevice(imu);

            var waist = AppData.Settings.Trackers.First(t => t.Role == TrackerType.TrackerWaist);
            waist.PositionSource = null;
            waist.OrientationSource = null;

            vm = new SmartPresetConfiguratorViewModel(optical);

            var staged = vm.GetStagedTrackerForEdit(TrackerType.TrackerWaist);
            staged.OrientationSource = new JointSourceRef
            {
                PluginId = imu.Guid,
                Serial = imu.Serial,
                JointRole = TrackedJointType.JointSpineWaist
            };
            vm.StageCustomTrackerEdit(staged);

            // Must NOT mutate AppData.Settings.Trackers before ApplyCommand
            Assert.True(vm.HasPendingCustomChanges);
            Assert.Null(waist.OrientationSource);

            vm.ApplyCommand.Execute(null);

            Assert.False(vm.HasPendingCustomChanges);
            Assert.NotNull(waist.OrientationSource);
            Assert.Equal(imu.DeviceKey, waist.OrientationSource.DeviceKey);
        }
        finally
        {
            vm?.Close();
            Restore(state);
        }
    }

    [AvaloniaFact]
    public void BodySilhouetteShowsSplitDividerAndSpecialNodeRegisterTip()
    {
        EnsureInitialized();
        var state = Reset();
        var window = new Window();
        SmartPresetConfiguratorViewModel vm = null;
        try
        {
            // Intercept sink present but hooked driver not active yet
            var sink = new StubInterceptSink { IsInterceptAvailable = false };
            RegisterEndpoint("EP-UNHOOKED", "SteamVR", sink: sink);

            var (devA, _) = RegisterDevice("SPLIT-A", "Camera A", "SA-1",
                TrackedJointType.JointHead, TrackedJointType.JointSpineWaist,
                TrackedJointType.JointHandLeft, TrackedJointType.JointFootLeft, TrackedJointType.JointFootRight);
            var (devB, _) = RegisterDevice("SPLIT-B", "IMU B", "SB-1",
                TrackedJointType.JointSpineWaist);
            AppData.Settings.ConfigureDevice(devA);
            AppData.Settings.ConfigureDevice(devB);

            var waist = AppData.Settings.Trackers.First(t => t.Role == TrackerType.TrackerWaist);
            waist.IsActiveEnabled = true;
            waist.PositionSource = new JointSourceRef
            {
                PluginId = devA.Guid,
                Serial = devA.Serial,
                JointRole = TrackedJointType.JointSpineWaist
            };
            waist.OrientationSource = new JointSourceRef
            {
                PluginId = devB.Guid,
                Serial = devB.Serial,
                JointRole = TrackedJointType.JointSpineWaist
            };

            vm = new SmartPresetConfiguratorViewModel(devA);
            var silhouette = new BodySilhouetteControl { ViewModel = vm };
            window = new Window { Content = silhouette, Width = 500, Height = 640 };
            window.Show();
            FlushLayout(window);

            // Waist node has split sources and its vertical divider Border is visible
            var waistNode = vm.Joints.Single(j => j.Role == TrackerType.TrackerWaist);
            Assert.True(waistNode.HasSplitSources);

            var waistButton = GetAll<Button>(silhouette)
                .Single(b => b.DataContext is SilhouetteJointNode { Role: TrackerType.TrackerWaist });
            var splitDivider = GetAll<Border>(waistButton)
                .Single(b => Math.Abs(b.Width - 2.0) < 0.01 && Grid.GetColumnSpan(b) == 2);
            Assert.True(splitDivider.IsVisible);

            // Clicking Head node when IsInterceptAvailable == false opens SpecialNodeTeachingTip with register action
            var headButton = GetAll<Button>(silhouette)
                .Single(b => b.DataContext is SilhouetteJointNode { Role: TrackerType.TrackerHead });
            Click(window, headButton);
            FlushLayout(window);

            Assert.True(silhouette.SpecialNodeTeachingTip.IsOpen);
            Assert.False(string.IsNullOrWhiteSpace(silhouette.SpecialNodeTeachingTip.ActionButtonContent?.ToString()));
        }
        finally
        {
            window.Close();
            vm?.Close();
            Restore(state);
        }
    }

    // ------------------------------------------------------------------
    // 6. ProfilesView real inline rename & summary
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void ProfilesViewDefaultIsReadOnlyCustomSupportsInlineRenameAndFourPartSummary()
    {
        EnsureInitialized();
        var state = Reset();
        var window = new Window();
        try
        {
            var (dev, _) = RegisterDevice("PROF-DEV", "Profile Camera", "PD-1", TrackedJointType.JointSpineWaist);
            AppData.Settings.ConfigureDevice(dev);
            AppData.Settings.DeviceFusions.Add(new DeviceFusionRecord { Id = "f1", TargetDeviceKey = dev.DeviceKey });
            AppData.Settings.HandoffRules.Add(new HandoffRule { TargetKey = "openvr::role::LeftController", Enabled = true });

            var custom = TrackingProfileManager.CreateProfileFromCurrent("Gaming");
            var vm = new ProfilesViewModel();
            var view = new ProfilesView { ViewModel = vm };
            window = new Window { Content = view, Width = 980, Height = 640 };
            window.Show();
            FlushLayout(window);

            // Select Default profile: read-only title, no TextBox, Delete hidden
            var defaultCard = vm.Profiles.Single(p => p.IsDefault);
            view.ProfilesListBox.SelectedItem = defaultCard;
            FlushLayout(window);

            Assert.False(view.ProfileNameTextBox.IsVisible);
            var deleteButton = GetAll<Button>(view)
                .Single(b => ReferenceEquals(b.Command, vm.DeleteSelectedProfileCommand));
            Assert.False(deleteButton.IsVisible);

            // Select custom profile: editable TextBox, Delete visible, 4-part summary formatted
            var customCard = vm.Profiles.Single(p => p.Id == custom.Id);
            view.ProfilesListBox.SelectedItem = customCard;
            FlushLayout(window);

            Assert.True(view.ProfileNameTextBox.IsVisible);
            Assert.True(deleteButton.IsVisible);
            Assert.DoesNotContain("{0}", customCard.SummaryText);
            Assert.DoesNotContain("{1}", customCard.SummaryText);
            Assert.DoesNotContain("{2}", customCard.SummaryText);
            Assert.DoesNotContain("{3}", customCard.SummaryText);
            Assert.Contains("1", customCard.SummaryText);

            // Inline rename via TextBox + CommitRename updates TrackingProfileManager & sidebar
            view.ProfileNameTextBox.Text = "VRChat Dance";
            FlushLayout(window);
            vm.CommitRename();
            FlushLayout(window);

            Assert.Equal("VRChat Dance",
                AppData.Settings.Profiles.Single(p => p.Id == custom.Id).DisplayName);
            var sidebarTexts = GetAll<TextBlock>(view.ProfilesListBox).Select(tb => tb.Text).ToList();
            Assert.Contains("VRChat Dance", sidebarTexts);
        }
        finally
        {
            window.Close();
            Restore(state);
        }
    }

    // ------------------------------------------------------------------
    // 7. HandoffManagerView + Settings.HandoffStatusSummary
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void HandoffManagerViewUpdatesSettingsHandoffStatusSummaryOnDialogClose()
    {
        EnsureInitialized();
        var state = Reset();
        var window = new Window();
        try
        {
            var sink = new StubInterceptSink
            {
                IsInterceptAvailable = true,
                Devices =
                [
                    new InterceptableDeviceInfo(
                        "openvr::role::LeftController",
                        1,
                        "WMR Left Controller",
                        "WMR-L",
                        "holographic",
                        InterceptDeviceClass.LeftController)
                ]
            };
            RegisterEndpoint("EP-HANDOFF", "SteamVR", sink: sink);

            var (optical, _) = RegisterDevice("HO-OPT", "Optical", "HO-1", TrackedJointType.JointHandLeft);
            AppData.Settings.ConfigureDevice(optical);

            var settingsPage = new Amethyst.Pages.Settings();
            window = new Window { Content = settingsPage, Width = 1280, Height = 800 };
            window.Show();
            FlushLayout(window);

            var initialSummary = settingsPage.HandoffStatusSummary;
            Assert.Equal(Translator.Get.String("/HandoffManager/Rules/None"), initialSummary);

            // Click the Handoff Manager launcher card on the Settings page
            var handoffTitle = Translator.Get.String("/HandoffManager/Title");
            var handoffButton = GetAll<Button>(settingsPage)
                .First(b => GetAll<TextBlock>(b).Any(tb => tb.Text == handoffTitle));
            handoffButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            FlushLayout(window);

            var dialog = Assert.Single(LargeDialog.OpenDialogs);
            var handoffView = Assert.IsType<HandoffManagerView>(dialog.Child);
            var handoffVm = handoffView.ViewModel;
            Assert.NotNull(handoffVm.SelectedDevice);

            // Add a rule, toggle it off then back on
            handoffVm.AddRuleForSelectedDeviceCommand.Execute(null);
            FlushLayout(window);
            Assert.NotNull(handoffVm.SelectedRule);
            Assert.True(handoffVm.SelectedRule.IsEnabled);

            handoffVm.SelectedRule.IsEnabled = false;
            handoffVm.SelectedRule.IsEnabled = true;

            // Close dialog -> Settings.HandoffStatusSummary must update immediately
            dialog.HideImmediate();
            FlushLayout(window);

            Assert.Equal("1 active", settingsPage.HandoffStatusSummary);
        }
        finally
        {
            window.Close();
            Restore(state);
        }
    }

    // ------------------------------------------------------------------
    // 8. Explorer-style unique device naming across all pickers
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void ExplorerStyleUniqueDeviceNamingAppliesAcrossAllPickers()
    {
        EnsureInitialized();
        var state = Reset();
        try
        {
            var (dev1, _) = RegisterDevice("DUP-1", "Sample Device", "SER-1", TrackedJointType.JointSpineWaist);
            var (dev2, _) = RegisterDevice("DUP-2", "Sample Device", "SER-2", TrackedJointType.JointSpineWaist);
            AppData.Settings.ConfigureDevice(dev1);
            AppData.Settings.ConfigureDevice(dev2);

            // 1. DevicesPageViewModel
            DevicesPageViewModel.Instance.Rebuild();
            var devicePageNames = DevicesPageViewModel.Instance.FlatRows.Select(d => d.DisplayName).ToList();
            Assert.Equal(["Sample Device", "Sample Device (1)"], devicePageNames);

            // 2. JointSourcePickerViewModel
            var tracker = AppData.Settings.Trackers.First(t => t.Role == TrackerType.TrackerWaist);
            var pickerVm = new JointSourcePickerViewModel(tracker);
            var pickerNames = pickerVm.Devices.Select(d => d.DisplayName).ToList();
            Assert.Equal(["Sample Device", "Sample Device (1)"], pickerNames);

            // 3. GeneralViewModel.PreviewDevices
            var previewNames = GeneralViewModel.PreviewDevices
                .Where(p => !p.IsFused)
                .Select(p => p.DisplayName)
                .ToList();
            Assert.Equal(["Sample Device", "Sample Device (1)"], previewNames);

            // 4. CalibrationView (GeneralViewModel.CalibrationDevices)
            var calibrationNames = GeneralViewModel.CalibrationDevices
                .Select(c => c.DisplayName)
                .ToList();
            Assert.Equal(["Sample Device", "Sample Device (1)"], calibrationNames);
        }
        finally
        {
            Restore(state);
        }
    }

    // ------------------------------------------------------------------
    // 9. 1-Point Fixed-Height (1.70 m) Calibration
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void FixedHeightCalibrationMapsHeadTo170MetersAndAlignsForwardToMinusZ()
    {
        // Sensor sees user standing at (0.4, 1.2, 2.3), facing +X (left shoulder at -Z, right shoulder at +Z)
        var sensorHead = new Vector3(0.4f, 1.2f, 2.3f);
        var leftShoulder = new Vector3(0.4f, 1.0f, 2.1f);
        var rightShoulder = new Vector3(0.4f, 1.0f, 2.5f);

        var (origin, rotation) = CalibrationView.ComputeFixedHeightCalibration(
            sensorHead, leftShoulder, rightShoulder, 1.70f);

        Assert.True(float.IsFinite(origin.X) && float.IsFinite(origin.Y) && float.IsFinite(origin.Z));
        Assert.True(float.IsFinite(rotation.X) && float.IsFinite(rotation.Y) &&
                    float.IsFinite(rotation.Z) && float.IsFinite(rotation.W));
        Assert.InRange(rotation.Length(), 0.999f, 1.001f);

        // Transformed standing head must land at (0, 1.70, 0)
        var calibratedHead = Vector3.Transform(sensorHead, rotation) + origin;
        Assert.Equal(0f, calibratedHead.X, precision: 4);
        Assert.Equal(1.70f, calibratedHead.Y, precision: 4);
        Assert.Equal(0f, calibratedHead.Z, precision: 4);

        // Transformed forward vector (UnitY x (right - left)) must point to -Z
        var sensorForward = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, rightShoulder - leftShoulder));
        var calibratedForward = Vector3.Normalize(Vector3.Transform(sensorForward, rotation));
        Assert.Equal(0f, calibratedForward.X, precision: 4);
        Assert.Equal(0f, calibratedForward.Y, precision: 4);
        Assert.Equal(-1f, calibratedForward.Z, precision: 4);
    }

    [AvaloniaFact]
    public void CalibrationViewAllowsFixedHeightCalibrationWhenHeadsetPoseIsNull()
    {
        EnsureInitialized();
        var state = Reset();
        var window = new Window();
        try
        {
            RegisterEndpoint("EP-NULL-HMD", "VRChat OSC", headsetPose: null, withControllerInputActions: false);
            var (optical, _) = RegisterDevice("CAL-OPT", "Optical Camera", "CAL-1",
                TrackedJointType.JointHead, TrackedJointType.JointSpineWaist);
            AppData.Settings.ConfigureDevice(optical);

            var calView = new CalibrationView { DataContext = new GeneralViewModel() };
            window = new Window { Content = calView, Width = 1000, Height = 700 };
            window.Show();
            FlushLayout(window);

            calView.OpenCalibrationPaneCommand.Execute(null);
            FlushLayout(window);

            Assert.False(calView.NoCalibrationTeachingTip.IsOpen);
            Assert.True(calView.AutoCalibrationPane.IsVisible);
            Assert.True(calView.FixedHeightRow.IsVisible);
        }
        finally
        {
            window.Close();
            Restore(state);
        }
    }

    // ------------------------------------------------------------------
    // Helpers & stubs
    // ------------------------------------------------------------------

    private static void FlushLayout(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static IEnumerable<T> GetAll<T>(Visual root) where T : Visual
        => root.GetVisualDescendants().OfType<T>();

    private static void Click(Window window, Control control)
    {
        var center = new Point(control.Bounds.Width / 2, control.Bounds.Height / 2);
        var inWindow = control.TranslatePoint(center, window);
        Assert.True(inWindow.HasValue,
            $"{control.Name ?? control.GetType().Name} is not inside the window");

        window.MouseDown(inWindow.Value, MouseButton.Left);
        window.MouseUp(inWindow.Value, MouseButton.Left);
    }

    private static (TrackingDevice Wrapper, StubDevice Stub) RegisterDevice(
        string guid, string name, string serial, params TrackedJointType[] roles)
    {
        var stub = new StubDevice(serial);
        foreach (var role in roles)
        {
            stub.TrackedJoints.Add(new TrackedJoint
            {
                Name = role.ToString(),
                Role = role,
                Position = new Vector3(0f, 1f, 0f),
                Orientation = Quaternion.Identity,
                TrackingState = TrackedJointState.StateTracked
            });
        }

        var wrapper = new TrackingDevice(name, guid, "", new Version(1, 0), stub);
        AppPlugins.RegisterDeviceWrapper(guid, wrapper);
        return (wrapper, stub);
    }

    private static ServiceEndpoint RegisterEndpoint(
        string guid, string name,
        (Vector3 Position, Quaternion Orientation)? headsetPose = null,
        bool withControllerInputActions = true,
        IPoseInterceptSink sink = null)
    {
        var service = new StubServiceEndpoint
        {
            HeadsetPose = headsetPose,
            ControllerInputActions = withControllerInputActions ? new InputActions() : null,
            Sink = sink
        };
        var wrapper = new ServiceEndpoint(name, guid, "", new Version(1, 0), service);
        AppPlugins.ServiceEndpointsList[guid] = wrapper;
        AppData.Settings.ServiceEndpointPluginId = guid;
        return wrapper;
    }

    private sealed class StubDevice(string serial) : ITrackingDevice
    {
        public ObservableCollection<TrackedJoint> TrackedJoints { get; } = [];
        public bool IsInitialized { get; set; } = true;
        public bool IsSkeletonTracked => true;
        public bool IsPositionFilterBlockingEnabled => false;
        public bool IsPhysicsOverrideEnabled => false;
        public bool IsSelfUpdateEnabled => false;
        public bool IsFlipSupported => true;
        public bool IsAppOrientationSupported => false;
        public object SettingsInterfaceRoot => new();
        public int DeviceStatus => 0;
        public string DeviceStatusString => "OK\n0\nReady";
        public Uri ErrorDocsUri => new("https://example.org/docs");
        public string Serial => serial;
        public TrackerPresetId DefaultRecommendedPreset { get; set; } = TrackerPresetId.ThreePoint;

        public Task OnLoad() => Task.CompletedTask;
        public Task Initialize() { IsInitialized = true; return Task.CompletedTask; }
        public Task Shutdown() { IsInitialized = false; return Task.CompletedTask; }
        public void Update() { }
        public void SignalJoint(int jointId) { }
    }

    private sealed class StubServiceEndpoint : IServiceEndpoint, IPoseInterceptSink
    {
        public IPoseInterceptSink Sink { get; init; }
        public (Vector3 Position, Quaternion Orientation)? HeadsetPose { get; set; }
        public object SettingsInterfaceRoot => new();
        public int ServiceStatus => 0;
        public string ServiceStatusString => "OK\n0\nReady";
        public SortedSet<TrackerType> AdditionalSupportedTrackerTypes { get; } = [];
        public bool IsRestartOnChangesNeeded => false;
        public InputActions ControllerInputActions { get; set; } = new();
        public bool CanAutoStartAmethyst => false;
        public bool AutoStartAmethyst { get; set; }
        public bool AutoCloseAmethyst { get; set; } = true;
        public bool IsAmethystVisible => true;
        public string TrackingSystemName => "TestVR";
        public Uri ErrorDocsUri => new("https://example.org/docs");
        public Dictionary<TrackerType, SortedSet<IKeyInputAction>> SupportedInputActions { get; } = [];

        public Task OnLoad() => Task.CompletedTask;
        public void Heartbeat() { }
        public Task Initialize() => Task.CompletedTask;
        public Task Shutdown() => Task.CompletedTask;
        public void DisplayToast((string Title, string Text) message) { }
        public bool? RequestServiceRestart(string reason, bool wantReply = false) => null;
        public TrackerBase GetTrackerPose(string contains, bool canBeFromAmethyst = true) => null;
        public Task<IEnumerable<(TrackerBase Tracker, bool Success)>> SetTrackerStates(
            IEnumerable<TrackerBase> trackerBases, bool wantReply = true) =>
            Task.FromResult<IEnumerable<(TrackerBase, bool)>>(trackerBases.Select(t => (t, true)));
        public Task<IEnumerable<(TrackerBase Tracker, bool Success)>> UpdateTrackerPoses(
            IEnumerable<TrackerBase> trackerBases, bool wantReply = true, CancellationToken? token = null) =>
            Task.FromResult<IEnumerable<(TrackerBase, bool)>>(trackerBases.Select(t => (t, true)));
        public Task<(int Status, string StatusMessage, long PingTime)> TestConnection() =>
            Task.FromResult((0, "OK", 0L));
        public Task ProcessKeyInput(IKeyInputAction action, object data, TrackerType? receiver,
            CancellationToken? token = null) => Task.CompletedTask;

        // IPoseInterceptSink forwarding when Sink is provided
        public bool IsInterceptAvailable => Sink?.IsInterceptAvailable ?? false;
        public IReadOnlyList<InterceptableDeviceInfo> GetInterceptableDevices() =>
            Sink?.GetInterceptableDevices() ?? Array.Empty<InterceptableDeviceInfo>();
        public bool TryResolveRuntimeDeviceId(string targetKey, out uint runtimeDeviceId)
        {
            if (Sink is not null) return Sink.TryResolveRuntimeDeviceId(targetKey, out runtimeDeviceId);
            runtimeDeviceId = 0;
            return false;
        }
        public ITrackingDeviceProvider RawDevicesTap => Sink?.RawDevicesTap;
        public Task<bool> SetInterceptEnabledAsync(uint runtimeDeviceId, bool enabled, CancellationToken ct = default) =>
            Sink?.SetInterceptEnabledAsync(runtimeDeviceId, enabled, ct) ?? Task.FromResult(false);
        public void WritePoseOverrides(ReadOnlySpan<PoseOverrideCommand> commands) =>
            Sink?.WritePoseOverrides(commands);
    }

    private sealed class StubInterceptSink : IPoseInterceptSink
    {
        public bool IsInterceptAvailable { get; set; }
        public IReadOnlyList<InterceptableDeviceInfo> Devices { get; set; } = [];
        public IReadOnlyList<InterceptableDeviceInfo> GetInterceptableDevices() => Devices;
        public bool TryResolveRuntimeDeviceId(string targetKey, out uint runtimeDeviceId)
        {
            runtimeDeviceId = 1;
            return true;
        }
        public ITrackingDeviceProvider RawDevicesTap => null;
        public Task<bool> SetInterceptEnabledAsync(uint runtimeDeviceId, bool enabled, CancellationToken ct = default) =>
            Task.FromResult(true);
        public void WritePoseOverrides(ReadOnlySpan<PoseOverrideCommand> commands) { }
    }
}
