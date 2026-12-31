using System.Collections.ObjectModel;
using System.Numerics;
using System.Threading;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Controls;
using Amethyst.Models;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;
using static Amethyst.Contract.PoseOverrideChannels;

namespace Amethyst.Tests.UI;

/// <summary>
///     Headless UI coverage of the pipeline diagnostics drawer (2.7): the
///     view-model mapping live <see cref="TrackingFrameSnapshot" /> data
///     (per-device rates, per-tracker states, handoff overrides) driven by
///     a stub engine, and the real drawer view interacted with over the
///     keyboard (General launcher, dismiss, per-device preview, automatic refresh) the way
///     a controller or keyboard user would. All tests run on stubs with the
///     settings store swapped out; nothing touches the app runtime.
/// </summary>
public class DiagnosticsTests
{
    private const string DeviceKey = "TESTBASE::TEST-SERIAL";
    private const string HandoffTargetKey = "openvr::role::LeftController";

    private const float FrameDelta = 0.05f; // Deterministic: "20.0 Hz" pipeline rate

    private static int _loggerInitialized;

    static DiagnosticsTests()
    {
        AppSettings.DoNotSaveSettings = true;
    }

    private static void EnsureLoggerInitialized()
    {
        // View constructors and localized-string lookups log, which throws
        // unless a log file was configured
        if (Interlocked.Exchange(ref _loggerInitialized, 1) == 1) return;

        Logger.Init(Path.Combine(AppContext.BaseDirectory,
            $"Amethyst.Tests_{DateTime.Now:yyyyMMdd-HHmmss.ffffff}.log"));
    }

    /// <summary>
    ///     Swap in fresh settings, empty device registries, an isolated
    ///     local-settings container, and a neutral skeleton preview key.
    /// </summary>
    private static (AppSettings Settings, AppDataContainer LocalSettings) Reset()
    {
        var previousSettings = AppData.Settings;
        var previousLocalSettings = PathsHandler.LocalSettings;

        AppPlugins.TrackingDevicesList.Clear();
        AppPlugins.TrackingDevicesByKeys.Clear();
        AppPlugins.ServiceEndpointsList.Clear();
        AppPlugins.LoadAttemptedPluginsList.Clear();
        GeneralViewModel.SetPreviewDeviceKey(string.Empty);

        AppData.Settings = AppSettings.CreateDefaults();
        PathsHandler.LocalSettings = new AppDataContainer();
        return (previousSettings, previousLocalSettings);
    }

    private static void Restore(
        (AppSettings Settings, AppDataContainer LocalSettings) previous)
    {
        AppData.Settings = previous.Settings;
        PathsHandler.LocalSettings = previous.LocalSettings;

        AppPlugins.TrackingDevicesList.Clear();
        AppPlugins.TrackingDevicesByKeys.Clear();
        AppPlugins.ServiceEndpointsList.Clear();
        AppPlugins.LoadAttemptedPluginsList.Clear();
        GeneralViewModel.SetPreviewDeviceKey(string.Empty);
    }

    // ------------------------------------------------------------------
    // View-model level: the live snapshot mapping
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public async Task RefreshSurfacesDeviceStatsFromTheLiveSnapshot()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (wrapper, device, engine) = NewEngine(registerWrapper: true);
            engine.ApplyConfig(Config(device));
            await engine.ProcessFrameAsync(deltaSecondsOverride: FrameDelta);

            var viewModel = new DiagnosticsViewModel(engine);
            viewModel.Refresh();

            // One device row: the registered wrapper's name, the joint count,
            // and the still-unknown rate (first frame has no interval yet)
            var row = Assert.Single(viewModel.Devices);
            Assert.Equal(DeviceKey, row.DeviceKey);
            Assert.Equal(wrapper.Name, row.DisplayName);
            Assert.Equal("2", row.JointsText);
            Assert.Equal("0 Hz", row.FpsText);
            Assert.False(row.IsFlipped);
            Assert.False(row.IsPreviewSource); // The preview key is neutral

            // The pipeline rate is the driven frame delta (0.05 s is
            // inside the engine's delta clamp, so nothing is clamped)
            Assert.True(viewModel.HasSnapshot);
            Assert.Equal("20.0 Hz", viewModel.PipelineFpsText);
            Assert.EndsWith(" ms", viewModel.SnapshotAgeText);

            // No trackers or handoff rules were configured
            Assert.Empty(viewModel.Trackers);
            Assert.Empty(viewModel.Handoffs);
            Assert.False(viewModel.HasTrackers);
            Assert.False(viewModel.HasHandoffs);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task RefreshSurfacesTrackerStatesAndHandoffOverrides()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (_, device, engine) = NewEngine(registerWrapper: false, withSink: true);
            engine.ApplyConfig(Config(device,
                trackers: [Tracker(TrackerType.TrackerWaist,
                    Single(Source(TrackedJointType.JointSpineWaist)))],
                handoffRules: [new EngineHandoffRule
                {
                    TargetKey = HandoffTargetKey,
                    RawDeviceKey = DeviceKey,
                    AuxiliarySource = Source(TrackedJointType.JointSpineWaist)
                }]));
            await engine.ProcessFrameAsync(deltaSecondsOverride: FrameDelta);

            var viewModel = new DiagnosticsViewModel(engine);
            viewModel.Refresh();

            // One tracker row: configured serial, localized role name, and
            // the tracked state of its source joint
            var trackerRow = Assert.Single(viewModel.Trackers);
            Assert.Equal("AME-WAIST", trackerRow.Serial);
            Assert.False(string.IsNullOrWhiteSpace(trackerRow.RoleName));
            Assert.True(trackerRow.StateText is "Tracked"
                        || trackerRow.StateText.Contains("StateTracked"),
                $"Unexpected state text: {trackerRow.StateText}");

            // One handoff row: the target key is not a known device wrapper,
            // so it is shown as-is; the state machine has evaluated a frame
            var handoffRow = Assert.Single(viewModel.Handoffs);
            Assert.Equal(HandoffTargetKey, handoffRow.TargetName);
            Assert.False(string.IsNullOrWhiteSpace(handoffRow.StateText));
            Assert.EndsWith("%", handoffRow.BlendText);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task PreviewCommandPointsTheSkeletonAtTheDevice()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (wrapper, device, engine) = NewEngine(registerWrapper: true);
            engine.ApplyConfig(Config(device,
                trackers: [Tracker(TrackerType.TrackerWaist,
                    Single(Source(TrackedJointType.JointSpineWaist)))]));
            await engine.ProcessFrameAsync(deltaSecondsOverride: FrameDelta);

            var viewModel = new DiagnosticsViewModel(engine);
            viewModel.Refresh();

            var row = Assert.Single(viewModel.Devices);
            Assert.False(row.IsPreviewSource);

            // The row's action switches the skeleton preview source
            viewModel.PreviewDeviceCommand.Execute(row);
            Assert.Same(wrapper, GeneralViewModel.GetPreviewDevice());
            Assert.Equal(DeviceKey, row.DeviceKey);

            // ...and the refreshed rows now mark the device as the source
            viewModel.Refresh();
            Assert.True(Assert.Single(viewModel.Devices).IsPreviewSource);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void EffectivePreviewKeyMirrorsTheSelectorFallbacks()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            // No active devices: the fused output is the effective preview
            Assert.Equal(GeneralViewModel.FusedOutputKey,
                GeneralViewModel.GetEffectivePreviewDeviceKey());

            // With an active configured device, it becomes the effective preview
            var (wrapper, _, _) = NewEngine(registerWrapper: true);
            AppData.Settings.ConfigureDevice(wrapper);
            Assert.Equal(wrapper.DeviceKey, GeneralViewModel.GetEffectivePreviewDeviceKey());

            // An explicit key (e.g. set by the diagnostics drawer) wins
            GeneralViewModel.SetPreviewDeviceKey(GeneralViewModel.FusedOutputKey);
            Assert.Equal(GeneralViewModel.FusedOutputKey,
                GeneralViewModel.GetEffectivePreviewDeviceKey());
        }
        finally
        {
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // View level: the rendered drawer, driven over the keyboard
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public async Task DrawerStartsCollapsedWithTheNoDataHint()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        var window = new Window();
        try
        {
            var (_, device, engine) = NewEngine(registerWrapper: true);
            engine.ApplyConfig(Config(device));

            var drawer = new DiagnosticsDrawer();
            var viewModel = new DiagnosticsViewModel(engine);
            drawer.ViewModel = viewModel;

            window = new Window { Content = drawer, Width = 900, Height = 500 };
            window.Show();
            FlushLayout(window);

            // Collapsed by default: the body stays hidden, nothing rendered
            Assert.False(viewModel.IsExpanded);
            Assert.False(drawer.BodyScroller.IsVisible);
            Assert.False(viewModel.HasSnapshot);

            // Expanding shows the no-data hint (no frames were driven)
            viewModel.IsExpanded = true;
            FlushLayout(window);
            Assert.True(drawer.BodyScroller.IsVisible);
            Assert.True(drawer.NoDataHint.IsVisible);
            Assert.Empty(drawer.DeviceList.Items.OfType<object>().ToList());
        }
        finally
        {
            window.Close();
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task ExpandingTheDrawerRevealsTheRowsBehindTheToggle()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        var window = new Window();
        try
        {
            var (wrapper, device, engine) = NewEngine(registerWrapper: true);
            engine.ApplyConfig(Config(device));
            await engine.ProcessFrameAsync(deltaSecondsOverride: FrameDelta);

            var drawer = new DiagnosticsDrawer();
            drawer.ViewModel = new DiagnosticsViewModel(engine);

            window = new Window { Content = drawer, Width = 900, Height = 500 };
            window.Show();
            FlushLayout(window);

            // No manual refresh action is offered; expanding immediately
            // refreshes the rows through the drawer's own VM state.
            Assert.DoesNotContain(GetAll<Button>(drawer),
                button => ReferenceEquals(button.Command, drawer.ViewModel.RefreshCommand));

            drawer.ViewModel.IsExpanded = true;
            FlushLayout(window);
            Assert.True(drawer.ViewModel.IsExpanded);
            Assert.True(drawer.BodyScroller.IsVisible);
            Assert.False(drawer.NoDataHint.IsVisible); // A frame was driven

            // The device row realized its template: the wrapper name and
            // the per-device preview action are on screen
            Assert.Equal("0 Hz", FpsLabelOf(drawer).Text); // No interval yet

            var nameLabel = GetAll<TextBlock>(drawer.DeviceList)
                .FirstOrDefault(text => text.Text == wrapper.Name);
            Assert.NotNull(nameLabel);

            Assert.NotNull(GetPreviewButton(drawer));
        }
        finally
        {
            window.Close();
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task ClickingTheRowPreviewButtonSwitchesTheSkeletonSource()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        var window = new Window();
        try
        {
            var (wrapper, device, engine) = NewEngine(registerWrapper: true);
            engine.ApplyConfig(Config(device));
            await engine.ProcessFrameAsync(deltaSecondsOverride: FrameDelta);

            var drawer = new DiagnosticsDrawer();
            drawer.ViewModel = new DiagnosticsViewModel(engine);

            window = new Window { Content = drawer, Width = 900, Height = 500 };
            window.Show();
            FlushLayout(window);

            drawer.ViewModel.IsExpanded = true; // Open the drawer
            FlushLayout(window);

            // The row's own button drives the skeleton preview switch
            var previewButton = GetPreviewButton(drawer);
            Assert.True(previewButton.IsEnabled); // Not the preview source yet
            Click(window, previewButton);

            Assert.Same(wrapper, GeneralViewModel.GetPreviewDevice());
            Assert.Equal(DeviceKey, Assert.Single(drawer.ViewModel.Devices).DeviceKey);
            Assert.True(Assert.Single(drawer.ViewModel.Devices).IsPreviewSource);
        }
        finally
        {
            window.Close();
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task AutomaticRefreshRunsOnlyWhileExpandedAndAttached()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        var window = new Window();
        try
        {
            var (_, device, engine) = NewEngine(registerWrapper: true);
            engine.ApplyConfig(Config(device));

            // First frame: no joint interval is known yet (the stub moved
            // the joints exactly once, when the frame polled it)
            await engine.ProcessFrameAsync(deltaSecondsOverride: FrameDelta);

            var drawer = new DiagnosticsDrawer();
            drawer.ViewModel = new DiagnosticsViewModel(engine);

            window = new Window { Content = drawer, Width = 900, Height = 500 };
            window.Show();
            FlushLayout(window);

            drawer.ViewModel.IsExpanded = true; // Open the drawer
            FlushLayout(window);
            Assert.Equal("0 Hz", FpsLabelOf(drawer).Text);

            // A second frame advances the joint timestamps. The attached,
            // expanded drawer pulls it in without any refresh button.
            await engine.ProcessFrameAsync(deltaSecondsOverride: FrameDelta);
            await Task.Delay(750);
            FlushLayout(window);

            var refreshed = FpsLabelOf(drawer).Text;
            Assert.EndsWith(" Hz", refreshed);
            Assert.NotEqual("0 Hz", refreshed);

            // Collapsing stops the timer and freezes the last visible rows.
            drawer.ViewModel.IsExpanded = false;
            await engine.ProcessFrameAsync(deltaSecondsOverride: FrameDelta);
            await Task.Delay(650);
            FlushLayout(window);
            Assert.Equal(refreshed, FpsLabelOf(drawer).Text);

            // Detaching also stops refresh, even if the VM remains expanded.
            drawer.ViewModel.IsExpanded = true;
            FlushLayout(window);
            var beforeDetach = FpsLabelOf(drawer).Text;
            window.Close();
            await engine.ProcessFrameAsync(deltaSecondsOverride: FrameDelta);
            await Task.Delay(650);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(beforeDetach, FpsLabelOf(drawer).Text);
        }
        finally
        {
            window.Close();
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task GeneralSkeletonViewShowsSubtleRefreshRateReadout()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        var window = new Window();
        try
        {
            var (_, device, _) = NewEngine(registerWrapper: true);
            AppTrackingRuntime.App.Engine.ApplyConfig(Config(device));
            await AppTrackingRuntime.App.Engine.ProcessFrameAsync(deltaSecondsOverride: FrameDelta);
            GeneralViewModel.SetPreviewDeviceKey(GeneralViewModel.FusedOutputKey);

            var page = new Amethyst.Pages.General();
            window = new Window { Content = page, Width = 1280, Height = 800 };
            window.Show();
            FlushLayout(window);

            // SkeletonView fills DiagnosticsPreviewHost with no overlay drawer resizing it
            var previewBounds = page.SkeletonView.Bounds;
            var hostBounds = page.DiagnosticsPreviewHost.Bounds;
            Assert.Equal(hostBounds.Size, previewBounds.Size);
            Assert.True(previewBounds.Width > 0 && previewBounds.Height > 0);

            // Let the 30 ms SkeletonView draw timer tick once so PreviewRefreshRateLabel updates
            await Task.Delay(80);
            FlushLayout(window);

            Assert.NotNull(page.SkeletonView.PreviewRefreshRateLabel);
            Assert.Equal("20 Hz", page.SkeletonView.PreviewRefreshRateLabel.Text);
        }
        finally
        {
            window.Close();
            AppTrackingRuntime.App.Engine.ApplyConfig(new TrackingEngineConfig());
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // Interaction / tree helpers
    // ------------------------------------------------------------------

    /// <summary>
    ///     Click a control the way a controller or pointer user would: a real
    ///     headless mouse press + release at the control's center, routed
    ///     through the full input stack (hit-testing, focus, capture).
    /// </summary>
    private static void Click(Window window, Control control)
    {
        var center = new Point(control.Bounds.Width / 2, control.Bounds.Height / 2);
        var inWindow = control.TranslatePoint(center, window);
        Assert.True(inWindow.HasValue,
            $"{control.Name ?? control.GetType().Name} is not inside the window");

        window.MouseDown(inWindow.Value, MouseButton.Left);
        window.MouseUp(inWindow.Value, MouseButton.Left);
    }

    /// <summary> Flush pending UI jobs and force a layout pass </summary>
    private static void FlushLayout(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static IEnumerable<T> GetAll<T>(Visual root) where T : Visual
        => root.GetVisualDescendants().OfType<T>();

    /// <summary> The first device row's rate label (inside the device list) </summary>
    private static TextBlock FpsLabelOf(DiagnosticsDrawer drawer)
    {
        var label = GetAll<TextBlock>(drawer.DeviceList)
            .FirstOrDefault(text => text.Text?.EndsWith(" Hz") == true);
        Assert.NotNull(label);
        return label;
    }

    /// <summary> The per-device 'Preview in skeleton' action of a device row </summary>
    private static Button GetPreviewButton(DiagnosticsDrawer drawer)
    {
        var button = GetAll<Button>(drawer)
            .FirstOrDefault(candidate => candidate.CommandParameter is DeviceDiagnosticsRow);
        Assert.NotNull(button);
        return button;
    }

    // ------------------------------------------------------------------
    // Stub engine wiring (mirrors TrackingRuntimeTests' shapes)
    // ------------------------------------------------------------------

    /// <summary>
    ///     A stand-alone engine over a stub device: no runtime loop is
    ///     needed, tests drive <see cref="TrackingEngine.ProcessFrameAsync" />
    ///     directly. Optionally holds an intercept sink for handoff rules
    ///     and registers the device wrapper for name resolution.
    /// </summary>
    private static (TrackingDevice Wrapper, StubDevice Device, TrackingEngine Engine)
        NewEngine(bool registerWrapper = true, bool withSink = false)
    {
        var device = new StubDevice();
        var wrapper = new TrackingDevice("Base", "TESTBASE", "", new Version(1, 0), device);
        if (registerWrapper)
            AppPlugins.RegisterDeviceWrapper("TESTBASE", wrapper);

        var engine = new TrackingEngine(new RecordingEndpoint(),
            withSink ? new StubInterceptSink() : null);
        return (wrapper, device, engine);
    }

    private static TrackingEngineConfig Config(
        StubDevice device,
        IReadOnlyList<EngineTrackerConfig> trackers = null,
        IReadOnlyList<EngineHandoffRule> handoffRules = null) => new()
    {
        Devices = [new EngineDeviceConfig { DeviceKey = DeviceKey, Device = device }],
        Trackers = trackers ?? [],
        HandoffRules = handoffRules ?? [],
        Calibrations = new Dictionary<string, CalibrationRecord>()
    };

    private static EngineTrackerConfig Tracker(
        TrackerType role, JointFusionConfig fusion, bool isActive = true) => new()
    {
        Role = role,
        Serial = "AME-WAIST",
        IsActive = isActive,
        Fusion = fusion,
        PositionFilterOption = JointPositionTrackingOption.NoPositionTrackingFilter,
        PositionOffset = Vector3.Zero
    };

    private static JointSourceRef Source(TrackedJointType jointRole) => new()
    {
        PluginId = "TESTBASE",
        Serial = "TEST-SERIAL",
        JointRole = jointRole
    };

    private static JointFusionConfig Single(params JointSourceRef[] sources) => new()
    {
        Model = FusionModelType.Single,
        PositionSources = sources.ToList(),
        OrientationSources = sources.ToList()
    };

    // =====================================================================
    // Fakes
    // =====================================================================

    /// <summary>
    ///     A camera-shaped stub device with two live joints. Every engine
    ///     poll moves the joints slightly, which advances their monotonic
    ///     pose timestamps — the source of the engine's per-device rate
    ///     estimates.
    /// </summary>
    private sealed class StubDevice : ITrackingDevice
    {
        public StubDevice()
        {
            TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, new Vector3(0f, 1f, 0f)));
            TrackedJoints.Add(Joint(TrackedJointType.JointFootLeft, new Vector3(-0.1f, 0f, 0f)));
        }

        private static TrackedJoint Joint(TrackedJointType role, Vector3 position) => new()
        {
            Name = role.ToString(),
            Role = role,
            Position = position,
            Orientation = Quaternion.Identity
        };

        public ObservableCollection<TrackedJoint> TrackedJoints { get; } = new();

        public bool IsInitialized { get; set; }

        public bool IsSkeletonTracked => true;
        public bool IsPositionFilterBlockingEnabled => false;
        public bool IsPhysicsOverrideEnabled => false;
        public bool IsSelfUpdateEnabled => false;
        public bool IsFlipSupported => true;
        public bool IsAppOrientationSupported => false;
        public object SettingsInterfaceRoot => new();
        public int DeviceStatus => 0;
        public string DeviceStatusString => "OK";
        public Uri ErrorDocsUri => new("https://example.org/docs");
        public string Serial => "TEST-SERIAL";

        public Task OnLoad() => Task.CompletedTask;

        public Task Initialize()
        {
            IsInitialized = true;
            return Task.CompletedTask;
        }

        public Task Shutdown()
        {
            IsInitialized = false;
            return Task.CompletedTask;
        }

        public void Update()
        {
            // Pose change = new monotonic timestamp = a measurable interval
            foreach (var joint in TrackedJoints)
                joint.Position += new Vector3(1e-4f, 0f, 0f);
        }

        public void SignalJoint(int jointId)
        {
        }
    }

    /// <summary> Records nothing; answers the engine's per-frame queries </summary>
    private sealed class RecordingEndpoint : IServiceEndpoint
    {
        public (Vector3 Position, Quaternion Orientation)? HeadsetPose { get; set; }
            = (new Vector3(0f, 1.6f, 0f), Quaternion.Identity);

        public object SettingsInterfaceRoot => new();
        public int ServiceStatus => 0;
        public string ServiceStatusString => "OK";
        public SortedSet<TrackerType> AdditionalSupportedTrackerTypes { get; } = new();
        public bool IsRestartOnChangesNeeded => false;
        public InputActions ControllerInputActions { get; set; } = new();
        public bool CanAutoStartAmethyst => false;
        public bool AutoStartAmethyst { get; set; }
        public bool AutoCloseAmethyst { get; set; } = true;
        public bool IsAmethystVisible => true;
        public string TrackingSystemName => "FakeVR";
        public Uri ErrorDocsUri => new("https://example.org/docs");
        public Dictionary<TrackerType, SortedSet<IKeyInputAction>> SupportedInputActions { get; } = new();

        public Task OnLoad() => Task.CompletedTask;

        public void Heartbeat()
        {
        }

        public Task Initialize() => Task.CompletedTask;

        public Task Shutdown() => Task.CompletedTask;

        public void DisplayToast((string Title, string Text) message)
        {
        }

        public bool? RequestServiceRestart(string reason, bool wantReply = false) => null;

        public TrackerBase GetTrackerPose(string contains, bool canBeFromAmethyst = true) => null!;

        public Task<IEnumerable<(TrackerBase Tracker, bool Success)>> SetTrackerStates(
            IEnumerable<TrackerBase> trackerBases, bool wantReply = true) =>
            Task.FromResult<IEnumerable<(TrackerBase Tracker, bool Success)>>(
                trackerBases.Select(tracker => (tracker, true)));

        public Task<IEnumerable<(TrackerBase Tracker, bool Success)>> UpdateTrackerPoses(
            IEnumerable<TrackerBase> trackerBases, bool wantReply = true, CancellationToken? token = null) =>
            Task.FromResult<IEnumerable<(TrackerBase Tracker, bool Success)>>(
                trackerBases.Select(tracker => (tracker, true)));

        public Task<(int Status, string StatusMessage, long PingTime)> TestConnection() =>
            Task.FromResult((0, "OK", 0L));

        public Task ProcessKeyInput(IKeyInputAction action, object data,
            TrackerType? receiver, CancellationToken? token = null) => Task.CompletedTask;
    }

    /// <summary> Intercept-sink stub: always available, resolves every target </summary>
    private sealed class StubInterceptSink : IPoseInterceptSink
    {
        public bool IsInterceptAvailable => true;

        public IReadOnlyList<InterceptableDeviceInfo> GetInterceptableDevices() =>
            Array.Empty<InterceptableDeviceInfo>();

        public bool TryResolveRuntimeDeviceId(string targetKey, out uint runtimeDeviceId)
        {
            runtimeDeviceId = 1;
            return true;
        }

        public ITrackingDeviceProvider RawDevicesTap => null!;

        public Task<bool> SetInterceptEnabledAsync(
            uint runtimeDeviceId, bool enabled, CancellationToken ct = default) =>
            Task.FromResult(true);

        public void WritePoseOverrides(ReadOnlySpan<PoseOverrideCommand> commands)
        {
        }
    }
}
