using System.Collections.ObjectModel;
using System.Numerics;
using System.Threading;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Controls;
using Amethyst.Models;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Amethyst.Tests.UI;

/// <summary>
///     Headless coverage of the Fusion Configurator and the Tracking Handoff
///     Manager view models: the ordered fusion cards (Recommended native
///     handlers, then host models, then Supported handlers), applying a native
///     whole-skeleton fusion (a DeviceFusionRecord) vs. a host model (per
///     tracker JointFusionConfig), the driver gate states, the 1-click WMR /
///     controller quick-bind, and the rule toggle wiring (lifecycle consumer
///     ref-counts + the endpoint's intercept state).
/// </summary>
public class FusionAndHandoffTests
{
    private const string LeftControllerTargetKey = "openvr::role::LeftController";
    private const string RightControllerTargetKey = "openvr::role::RightController";

    private static int _loggerInitialized;

    static FusionAndHandoffTests()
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
    ///     Swap in fresh settings and empty device / endpoint registries.
    ///     Returns the previous state for the finally-restore.
    /// </summary>
    private static AppSettings Reset()
    {
        var previousSettings = AppData.Settings;

        AppPlugins.TrackingDevicesList.Clear();
        AppPlugins.TrackingDevicesByKeys.Clear();
        AppPlugins.ServiceEndpointsList.Clear();

        AppData.Settings = new AppSettings();
        return previousSettings;
    }

    private static void Restore(AppSettings previousSettings)
    {
        AppData.Settings = previousSettings;

        AppPlugins.TrackingDevicesList.Clear();
        AppPlugins.TrackingDevicesByKeys.Clear();
        AppPlugins.ServiceEndpointsList.Clear();
    }

    private static TrackedJoint Joint(TrackedJointType role) => new()
    {
        Name = role.ToString(),
        Role = role,
        Position = new Vector3(1f, 0f, 0f),
        Orientation = Quaternion.Identity,
        TrackingState = TrackedJointState.StateTracked
    };

    /// <summary> A plain device stub exposing the given joint roles </summary>
    private static (TrackingDevice Wrapper, StubDevice Stub) RegisterDevice(
        string guid, string name, params TrackedJointType[] jointRoles)
    {
        var stub = new StubDevice();
        foreach (var role in jointRoles.Length > 0
                     ? jointRoles
                     : [TrackedJointType.JointSpineWaist])
            stub.TrackedJoints.Add(Joint(role));

        var wrapper = new TrackingDevice(name, guid, "", new Version(1, 0), stub);
        AppPlugins.RegisterDeviceWrapper(guid, wrapper);
        return (wrapper, stub);
    }

    /// <summary> A device stub that also acts as a native fusion handler </summary>
    private static (TrackingDevice Wrapper, StubFusionDevice Stub) RegisterFusionDevice(
        string guid, string name, FusionSupportLevel compatibility, FusionScope scope,
        params TrackedJointType[] jointRoles)
    {
        var stub = new StubFusionDevice(compatibility, scope);
        foreach (var role in jointRoles.Length > 0
                     ? jointRoles
                     : [TrackedJointType.JointSpineWaist])
            stub.TrackedJoints.Add(Joint(role));

        var wrapper = new TrackingDevice(name, guid, "", new Version(1, 0), stub);
        AppPlugins.RegisterDeviceWrapper(guid, wrapper);
        return (wrapper, stub);
    }

    private static AppTracker AddTracker(TrackerType role, bool enabled = true) => new()
    {
        Role = role,
        Serial = TypeUtils.TrackerTypeRoleSerialDictionary.GetValueOrDefault(role) ?? string.Empty,
        IsActiveEnabled = enabled
    };

    private static AppTracker FindTracker(TrackerType role) =>
        AppData.Settings.Trackers.FirstOrDefault(tracker => tracker.Role == role);

    // ------------------------------------------------------------------
    // The fusion cards: ordering + auto-selection
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void FusionCardsOrderRecommendedHandlersThenHostModelsThenSupported()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            // The base device's plugin fuses whole skeletons (Recommended);
            // an override device also acts as a handler, but only Supported
            var (baseWrapper, _) = RegisterFusionDevice("FUSEBASE", "Fusing base",
                FusionSupportLevel.Recommended, FusionScope.DeviceFullSkeleton,
                TrackedJointType.JointSpineWaist, TrackedJointType.JointFootLeft);
            var (overrideWrapper, _) = RegisterFusionDevice("FUSEOVER", "Other handler",
                FusionSupportLevel.Supported, FusionScope.PerJoint,
                TrackedJointType.JointSpineWaist);
            AppData.Settings.ConfigureDevice(baseWrapper);
            AppData.Settings.ConfigureDevice(overrideWrapper);
            AppData.Settings.Trackers.Add(AddTracker(TrackerType.TrackerWaist));

            var viewModel = new FusionConfiguratorViewModel(baseWrapper);

            // Plan 5.5 order: Recommended native, the three host models,
            // then the Supported native handler
            Assert.Equal(new[]
            {
                $"native::{baseWrapper.Guid}::stub.fusion",
                "host::HostPriorityFallback",
                "host::HostWeightedBlend",
                "host::HostComplementary",
                $"native::{overrideWrapper.Guid}::stub.fusion"
            }, viewModel.Cards.Select(card => card.Id).ToList());

            Assert.True(viewModel.Cards[0].IsRecommended);
            Assert.False(viewModel.Cards[^1].IsRecommended);

            // The Recommended card is pre-selected; the override device is
            // the only source candidate (the target never fuses into itself)
            Assert.Equal(viewModel.Cards[0], viewModel.SelectedCard);
            Assert.Equal(overrideWrapper.DeviceKey,
                Assert.Single(viewModel.SourceDevices).Device.DeviceKey);
            Assert.True(viewModel.SourceDevices[0].IsSelected);
            Assert.True(viewModel.IsScopeFixed); // DeviceFullSkeleton handler
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void NativeWholeSkeletonFusionPersistsDeviceFusionRecord()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (baseWrapper, _) = RegisterFusionDevice("FUSEBASE", "Fusing base",
                FusionSupportLevel.Recommended, FusionScope.DeviceFullSkeleton,
                TrackedJointType.JointSpineWaist, TrackedJointType.JointFootLeft);
            var (overrideWrapper, _) = RegisterDevice("FUSEOVER", "Plain override",
                TrackedJointType.JointSpineWaist);
            AppData.Settings.ConfigureDevice(baseWrapper);
            AppData.Settings.ConfigureDevice(overrideWrapper);
            AppData.Settings.Trackers.Add(AddTracker(TrackerType.TrackerWaist));

            var viewModel = new FusionConfiguratorViewModel(baseWrapper);
            Assert.True(viewModel.CanApply); // Recommended card + a source

            var applied = 0;
            viewModel.Applied += (_, _) => applied++;

            viewModel.Apply();
            Assert.Equal(1, applied);

            // Exactly one DeviceFusionRecord: the target, the handler's
            // plugin, and the attached (selected) source devices
            var record = Assert.Single(AppData.Settings.DeviceFusions);
            Assert.Equal(baseWrapper.DeviceKey, record.TargetDeviceKey);
            Assert.True(record.Enabled);
            Assert.Equal(baseWrapper.Guid, record.NativeFusionPluginId);
            Assert.Equal("stub.fusion", record.NativeFusionId);
            Assert.Equal(new[] { overrideWrapper.DeviceKey }, record.AttachedSourceDeviceKeys.ToList());

            // Whole-skeleton fusions never write per-tracker configs
            Assert.Null(FindTracker(TrackerType.TrackerWaist)!.Fusion);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void HostModelFusionAppliesToSharedTrackersOnly()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (baseWrapper, _) = RegisterDevice("HOSTBASE", "Host base",
                TrackedJointType.JointSpineWaist, TrackedJointType.JointFootLeft);
            var (overrideWrapper, _) = RegisterDevice("HOSTOVER", "Host override",
                TrackedJointType.JointSpineWaist); // Shares the waist, not the foot
            AppData.Settings.ConfigureDevice(baseWrapper);
            AppData.Settings.ConfigureDevice(overrideWrapper);
            AppData.Settings.Trackers.Add(AddTracker(TrackerType.TrackerWaist));
            AppData.Settings.Trackers.Add(AddTracker(TrackerType.TrackerLeftFoot));

            var viewModel = new FusionConfiguratorViewModel(baseWrapper);
            viewModel.SelectedCard = viewModel.Cards.First(
                card => card.HostModel == FusionModelType.HostWeightedBlend);

            // No native handler devices: host cards only, and the scope is
            // the user's choice
            Assert.True(viewModel.ShowScopeChooser);
            Assert.True(viewModel.IsScopeAllShared);
            Assert.Equal(2, viewModel.TrackerItems.Count);

            var waistItem = viewModel.TrackerItems.First(item => item.Tracker.Role == TrackerType.TrackerWaist);
            var footItem = viewModel.TrackerItems.First(item => item.Tracker.Role == TrackerType.TrackerLeftFoot);
            Assert.True(waistItem.IsShared); // The override can feed the waist too
            Assert.False(footItem.IsShared);
            Assert.True(waistItem.IsSelected); // 'All shared' pre-selects it
            Assert.False(footItem.IsSelected);
            Assert.True(viewModel.CanApply);

            viewModel.Apply();

            // The shared waist gains a fusion config: the primary (base)
            // binding plus the override's role-mapped joint on both channels
            var waist = FindTracker(TrackerType.TrackerWaist)!;
            Assert.NotNull(waist.Fusion);
            Assert.Equal(FusionModelType.HostWeightedBlend, waist.Fusion!.Model);
            Assert.Null(waist.Fusion.NativeFusionPluginId);
            Assert.Equal(new[] { baseWrapper.DeviceKey, overrideWrapper.DeviceKey },
                waist.Fusion.PositionSources.Select(source => source.DeviceKey).ToList());
            Assert.Equal(new[] { baseWrapper.DeviceKey, overrideWrapper.DeviceKey },
                waist.Fusion.OrientationSources.Select(source => source.DeviceKey).ToList());

            // The un-shared foot tracker is left untouched
            Assert.Null(FindTracker(TrackerType.TrackerLeftFoot)!.Fusion);
            Assert.Empty(AppData.Settings.DeviceFusions);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void FusionConfiguratorViewLoadsWithCardsAndScope()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (baseWrapper, _) = RegisterDevice("HOSTBASE", "Host base",
                TrackedJointType.JointSpineWaist, TrackedJointType.JointFootLeft);
            var (overrideWrapper, _) = RegisterDevice("HOSTOVER", "Host override",
                TrackedJointType.JointSpineWaist);
            AppData.Settings.ConfigureDevice(baseWrapper);
            AppData.Settings.ConfigureDevice(overrideWrapper);
            AppData.Settings.Trackers.Add(AddTracker(TrackerType.TrackerWaist));

            var viewModel = new FusionConfiguratorViewModel(baseWrapper);

            var view = new FusionConfigurator { ViewModel = viewModel };
            var window = new Window { Content = view, Width = 1000, Height = 640 };
            window.Show();

            Assert.Equal(viewModel, view.ViewModel);
            Assert.True(view.ConfiguratorRoot.IsVisible); // The card / scope tree rendered
        }
        finally
        {
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // The handoff manager: driver gate states
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void HandoffManagerCollapsesWithoutAnInterceptCapableEndpoint()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            // No service endpoint registered: the placeholder wrapper's
            // service is not an IPoseInterceptSink
            var viewModel = new HandoffManagerViewModel();

            Assert.False(viewModel.IsSinkAvailable);
            Assert.False(viewModel.IsDriverGateVisible); // No gate without a sink
            Assert.False(viewModel.ShowContent);
            Assert.Empty(viewModel.Devices);
            Assert.Empty(viewModel.Rules);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void HooklessDriverShowsGateAndRequestsTheHookedDriver()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            // The endpoint can hook devices, but the hookless driver is
            // active: IsInterceptAvailable == false
            var (service, viewModel) = RegisterHandoffManager(interceptAvailable: false);

            Assert.True(viewModel.IsSinkAvailable);
            Assert.True(viewModel.IsDriverGateVisible);
            Assert.False(viewModel.ShowContent);
            Assert.False(viewModel.CanQuickBindWmr);
            Assert.Empty(viewModel.Devices); // Not discovered while gated

            // The 1-click gate action asks the endpoint to re-load with the
            // hooked 00Amethyst driver
            viewModel.EnableHookedDriver();
            Assert.Contains("00Amethyst", Assert.Single(service.RestartReasons));

            // Still gated: the hookless driver stays active until the plugin
            // side applies the restart
            Assert.True(viewModel.IsDriverGateVisible);
        }
        finally
        {
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // The handoff manager: the 1-click WMR / controller quick-bind
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void QuickBindCreatesTheControllerHandoffPair()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (baseWrapper, _) = RegisterDevice("HANDSRC", "Hand source",
                TrackedJointType.JointHandLeft, TrackedJointType.JointHandRight);
            AppData.Settings.ConfigureDevice(baseWrapper);

            var (service, viewModel) = RegisterHandoffManager(interceptAvailable: true);

            Assert.True(viewModel.ShowContent);
            Assert.True(viewModel.CanQuickBindWmr);
            Assert.Equal(3, viewModel.Devices.Count);

            // A clean slate before the quick-bind
            Assert.Equal(0, AppTrackingRuntime.App.Lifecycle.RefCount(baseWrapper.DeviceKey));

            viewModel.EnableWmrHandoff();

            // The controller pair, bound to the tracking hands with the
            // position / velocity / validity channels and default timing
            var left = AppData.Settings.HandoffRules.Single(rule => rule.TargetKey == LeftControllerTargetKey);
            var right = AppData.Settings.HandoffRules.Single(rule => rule.TargetKey == RightControllerTargetKey);
            Assert.Equal(2, AppData.Settings.HandoffRules.Count);

            Assert.True(left.Enabled);
            Assert.Equal(PoseOverrideChannels.Position | PoseOverrideChannels.Velocity |
                         PoseOverrideChannels.Validity, left.OverrideChannels);
            Assert.Equal(baseWrapper.Guid, left.AuxiliarySource!.PluginId);
            Assert.Equal(TrackedJointType.JointHandLeft, left.AuxiliarySource.JointRole);
            Assert.Equal(0.12f, left.Timing.CrossfadeInSeconds);

            Assert.True(right.Enabled);
            Assert.Equal(TrackedJointType.JointHandRight, right.AuxiliarySource!.JointRole);

            // Both rules hold the hand source active (2 rule consumers)
            Assert.Equal(2, AppTrackingRuntime.App.Lifecycle.RefCount(baseWrapper.DeviceKey));

            // Interception switched on for both controllers immediately
            Assert.Equal(new[] { (1u, true), (2u, true) }, service.InterceptCalls);

            // The rules show up in the manager, resolved to their devices
            Assert.Equal(2, viewModel.Rules.Count);
            Assert.Equal("Left controller",
                viewModel.Rules.First(rule => rule.TargetKey == LeftControllerTargetKey).TargetDisplayName);

            // A second quick-bind replaces the pair instead of duplicating
            viewModel.EnableWmrHandoff();
            Assert.Equal(2, AppData.Settings.HandoffRules.Count);
            Assert.Equal(2, AppTrackingRuntime.App.Lifecycle.RefCount(baseWrapper.DeviceKey));

            // The replacement released each old rule and re-enabled its
            // successor, one target at a time
            Assert.Equal(new[]
            {
                (1u, true), (2u, true), // The initial pair
                (1u, false), (1u, true), // Left replaced: release, re-enable
                (2u, false), (2u, true) // Right replaced: release, re-enable
            }, service.InterceptCalls);
        }
        finally
        {
            ReleaseHandoffConsumers();
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public async Task RuleToggleReleasesConsumerAndPushesInterceptState()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (baseWrapper, _) = RegisterDevice("HANDSRC", "Hand source",
                TrackedJointType.JointHandLeft, TrackedJointType.JointHandRight);
            AppData.Settings.ConfigureDevice(baseWrapper);

            var (service, viewModel) = RegisterHandoffManager(interceptAvailable: true);
            viewModel.EnableWmrHandoff();
            service.InterceptCalls.Clear();

            var left = viewModel.Rules.Single(rule => rule.TargetKey == LeftControllerTargetKey);
            var right = viewModel.Rules.Single(rule => rule.TargetKey == RightControllerTargetKey);

            // Channel edits write through to the persisted rule
            left.OverrideOrientation = true;
            Assert.Equal(PoseOverrideChannels.Position | PoseOverrideChannels.Orientation |
                         PoseOverrideChannels.Velocity | PoseOverrideChannels.Validity,
                left.Rule.OverrideChannels);

            // Timing edits clamp into the persisted rule
            left.CrossfadeIn = 0.55;
            Assert.Equal(0.55, (double)left.Rule.Timing.CrossfadeInSeconds, 3);

            // Disabling the left rule releases its lifecycle consumer and
            // switches interception off for the left controller only
            left.IsEnabled = false;
            Assert.False(left.Rule.Enabled);
            Assert.Equal(2, AppData.Settings.HandoffRules.Count); // Off, not removed
            Assert.True(right.Rule.Enabled);
            Assert.Equal(1, AppTrackingRuntime.App.Lifecycle.RefCount(baseWrapper.DeviceKey));
            Assert.Equal(new[] { (1u, false) }, service.InterceptCalls);

            // Re-enabling re-holds the consumer and re-enables interception
            left.IsEnabled = true;
            Assert.Equal(2, AppTrackingRuntime.App.Lifecycle.RefCount(baseWrapper.DeviceKey));
            Assert.Equal(new[] { (1u, false), (1u, true) }, service.InterceptCalls);

            // An unresolvable target key (device departed) is a safe no-op
            service.InterceptCalls.Clear();
            var orphan = new HandoffRule
            {
                TargetKey = "openvr::serial::GONE",
                Enabled = true,
                AuxiliarySource = new JointSourceRef
                {
                    PluginId = baseWrapper.Guid,
                    Serial = baseWrapper.Serial,
                    JointRole = TrackedJointType.JointHandLeft
                }
            };
            await viewModel.ApplyInterceptStateAsync(orphan, false);
            Assert.Empty(service.InterceptCalls);
        }
        finally
        {
            ReleaseHandoffConsumers();
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void HandoffManagerViewRendersDevicesAndRules()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (baseWrapper, _) = RegisterDevice("HANDSRC", "Hand source",
                TrackedJointType.JointHandLeft, TrackedJointType.JointHandRight);
            AppData.Settings.ConfigureDevice(baseWrapper);

            var (_, viewModel) = RegisterHandoffManager(interceptAvailable: true);
            viewModel.EnableWmrHandoff();

            var view = new HandoffManagerView { ViewModel = viewModel };
            var window = new Window { Content = view, Width = 1000, Height = 600 };
            window.Show();

            Assert.Equal(viewModel, view.ViewModel);
            Assert.True(view.ManagerRoot.IsVisible); // The sink-dependent root is visible
        }
        finally
        {
            ReleaseHandoffConsumers();
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // Test helpers
    // ------------------------------------------------------------------

    /// <summary>
    ///     Register an intercept-capable service endpoint as the active one
    ///     and build the handoff manager view model over it.
    /// </summary>
    private static (TestServiceEndpoint Service, HandoffManagerViewModel Manager)
        RegisterHandoffManager(bool interceptAvailable)
    {
        var service = new TestServiceEndpoint
        {
            InterceptAvailable = interceptAvailable,
            InterceptableDevices = new List<InterceptableDeviceInfo>
            {
                new InterceptableDeviceInfo("openvr::role::Hmd", 0,
                    "HMD-1", "TestVR HMD", "Headset", InterceptDeviceClass.Hmd),
                new InterceptableDeviceInfo(LeftControllerTargetKey, 1,
                    "LHR-1", "TestVR", "Left controller", InterceptDeviceClass.LeftController),
                new InterceptableDeviceInfo(RightControllerTargetKey, 2,
                    "LHR-2", "TestVR", "Right controller", InterceptDeviceClass.RightController)
            }
        };

        var wrapper = new ServiceEndpoint("Test VR", "TESTVR", "", new Version(1, 0), service);
        AppPlugins.ServiceEndpointsList[wrapper.Guid] = wrapper;
        AppData.Settings.ServiceEndpointPluginId = wrapper.Guid;

        return (service, new HandoffManagerViewModel());
    }

    /// <summary>
    ///     Release every handoff-rule consumer the tests could have added to
    ///     the shared static runtime, so the lifecycle manager stays clean.
    /// </summary>
    private static void ReleaseHandoffConsumers()
    {
        var lifecycle = AppTrackingRuntime.App.Lifecycle;
        foreach (var device in AppPlugins.TrackingDevicesList.Values)
        {
            lifecycle.RemoveConsumer(device.DeviceKey, "handoff:" + LeftControllerTargetKey);
            lifecycle.RemoveConsumer(device.DeviceKey, "handoff:" + RightControllerTargetKey);
        }
    }

    // ------------------------------------------------------------------
    // Stubs
    // ------------------------------------------------------------------

    private class StubDevice : ITrackingDevice
    {
        public ObservableCollection<TrackedJoint> TrackedJoints { get; } = [];

        public bool IsInitialized { get; set; }
        public bool IsSkeletonTracked => true;
        public bool IsPositionFilterBlockingEnabled => false;
        public bool IsPhysicsOverrideEnabled => false;
        public bool IsSelfUpdateEnabled => false;
        public bool IsFlipSupported => false;
        public bool IsAppOrientationSupported => false;

        public object SettingsInterfaceRoot => new();

        public int DeviceStatus => 0;
        public string DeviceStatusString => "OK";
        public Uri ErrorDocsUri => new("https://example.org/docs");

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
        }

        public void SignalJoint(int jointId)
        {
        }
    }

    /// <summary> A device stub that is also a native fusion handler </summary>
    private sealed class StubFusionDevice(
        FusionSupportLevel compatibility, FusionScope scope) : StubDevice, IFusionHandler
    {
        private FusionSupportLevel Compatibility { get; } = compatibility;

        public string FusionId => "stub.fusion";
        public string DisplayName => "Stub native fusion";

        public FusionScope Scope { get; } = scope;

        public FusionCompatibility CheckCompatibility(
            ITrackingDevice candidate, DeviceIdentity candidateIdentity)
        {
            return new FusionCompatibility(Compatibility);
        }

        public void AttachSource(ITrackingDevice sourceDevice, IFusionSourceContext sourceContext)
        {
        }

        public void DetachSource(ITrackingDevice sourceDevice)
        {
        }

        public void OnFusionUpdate(in FusionUpdateArgs args)
        {
        }

        public bool TryEvaluateJoint(TrackedJointType joint, out JointSample fusedSample)
        {
            fusedSample = default;
            return false;
        }
    }

    /// <summary> An intercept-capable service endpoint recording every hook </summary>
    private sealed class TestServiceEndpoint : IServiceEndpoint, IPoseInterceptSink
    {
        public bool InterceptAvailable { get; set; }

        public IReadOnlyList<InterceptableDeviceInfo> InterceptableDevices { get; set; } = [];

        public List<(uint RuntimeId, bool Enabled)> InterceptCalls { get; } = [];
        public List<string> RestartReasons { get; } = [];

        // IServiceEndpoint
        public object SettingsInterfaceRoot { get; } = new();

        public int ServiceStatus { get; private set; }

        public string ServiceStatusString { get; private set; } = "OK";

        public SortedSet<TrackerType> AdditionalSupportedTrackerTypes { get; } = [];

        public bool IsRestartOnChangesNeeded => false;

        public InputActions ControllerInputActions { get; set; } = new();

        public bool CanAutoStartAmethyst => false;

        public bool AutoStartAmethyst { get; set; }

        public bool AutoCloseAmethyst { get; set; } = true;

        public bool IsAmethystVisible => true;

        public (Vector3 Position, Quaternion Orientation)? HeadsetPose { get; set; }
            = (new Vector3(0f, 1.6f, 0f), Quaternion.Identity);

        public string TrackingSystemName { get; private set; } = "TestVR";

        public Uri ErrorDocsUri { get; } = new("https://example.org/docs");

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

        public bool? RequestServiceRestart(string reason, bool wantReply = false)
        {
            RestartReasons.Add(reason);
            return null;
        }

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

        // IPoseInterceptSink
        public bool IsInterceptAvailable => InterceptAvailable;

        public IReadOnlyList<InterceptableDeviceInfo> GetInterceptableDevices() => InterceptableDevices;

        public bool TryResolveRuntimeDeviceId(string targetKey, out uint runtimeDeviceId)
        {
            var device = InterceptableDevices.FirstOrDefault(candidate =>
                string.Equals(candidate.TargetKey, targetKey, StringComparison.OrdinalIgnoreCase));
            if (device is null)
            {
                runtimeDeviceId = 0;
                return false;
            }

            runtimeDeviceId = device.RuntimeDeviceId;
            return true;
        }

        public ITrackingDeviceProvider RawDevicesTap => null!;

        public Task<bool> SetInterceptEnabledAsync(
            uint runtimeDeviceId, bool enabled, CancellationToken ct = default)
        {
            InterceptCalls.Add((runtimeDeviceId, enabled));
            return Task.FromResult(true);
        }

        public void WritePoseOverrides(ReadOnlySpan<PoseOverrideCommand> commands)
        {
        }
    }
}
