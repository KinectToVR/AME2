using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Numerics;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Models;
using Amethyst.Utils;
using Xunit;

namespace Amethyst.Tests.Core;

// The shell-side tracking runtime - loop mechanics, crash supervision,
// config sync (structural swap vs. in-place offset patch), and its glue to
// the app (config builder gates, lifecycle consumers, key mapping).
// Base-loop tests run on a real background thread with a fast frame
// interval; app-glue tests prepare the app statics (AppData.Settings,
// AppPlugins maps, Interfacing flags) and restore them afterwards.
// AppTracker.IsActive is never set here: its setter writes settings to
// disk; IsActiveEnabled + always-supported roles dodge that.
public class TrackingRuntimeTests
{
    private static void EnsureLoggerInitialized()
    {
        // Runtime failure paths log via Logger.Fatal / Logger.Error
        TestLogging.EnsureInitialized("Amethyst.Tests.TrackingRuntime");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        Assert.True(condition(), "The expected condition was not met within the timeout");
    }

    // =====================================================================
    // Base loop mechanics (threaded)
    // =====================================================================

    [Fact]
    public async Task LoopDispatchesEngineFramesAndStopsCleanly()
    {
        EnsureLoggerInitialized();

        var device = new StubDevice();
        device.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, new Vector3(1f, 0f, 0f)));

        var endpoint = new RecordingEndpoint();
        var runtime = new TestRuntime(endpoint)
        {
            NextConfig = Config(device, Tracker(TrackerType.TrackerWaist,
                Single(Source("dev::stub", TrackedJointType.JointSpineWaist))))
        };

        runtime.Start();
        Assert.True(runtime.IsLoopRunning);

        await WaitUntilAsync(() => endpoint.DispatchCalls > 0, TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => endpoint.Heartbeats > 0, TimeSpan.FromSeconds(10));

        // The engine polls Stage-1 devices itself: the runtime must NOT
        // have double-polled, and the device was updated exactly once per frame
        Assert.True(device.UpdateCalls > 0, "The engine's Stage-1 poll never ran");
        Assert.Equal(0, runtime.PollCallsWithDevices);

        var stopped = await runtime.StopAsync(TimeSpan.FromSeconds(10));
        Assert.True(stopped);
        Assert.False(runtime.IsLoopRunning);

        var dispatchesBefore = endpoint.DispatchCalls;
        await Task.Delay(100);
        Assert.Equal(dispatchesBefore, endpoint.DispatchCalls); // The loop is really gone
    }

    [Fact]
    public async Task RelayPathSkipsTheEngineButStillPollsDevices()
    {
        EnsureLoggerInitialized();

        var device = new StubDevice();
        device.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, new Vector3(1f, 0f, 0f)));

        var endpoint = new RecordingEndpoint();
        var runtime = new TestRuntime(endpoint)
        {
            // Relay mode: devices update themselves, the engine never runs
            SkipEngine = true,
            NextConfig = Config(device, Tracker(TrackerType.TrackerWaist,
                Single(Source("dev::stub", TrackedJointType.JointSpineWaist))))
        };

        runtime.Start();
        await WaitUntilAsync(() => runtime.PollCallsWithDevices > 2, TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => runtime.MirrorCalls > 2, TimeSpan.FromSeconds(10));

        var stopped = await runtime.StopAsync(TimeSpan.FromSeconds(10));
        Assert.True(stopped);

        // No engine frames: no dispatch, no engine-side heartbeat
        Assert.Equal(0, endpoint.DispatchCalls);
        Assert.Equal(0, endpoint.Heartbeats);
        Assert.Null(runtime.Engine.CurrentSnapshot);
    }

    [Fact]
    public async Task InactiveTrackersProduceNoDispatch()
    {
        EnsureLoggerInitialized();

        // The freeze / pre-spawn / failure product: trackers gated off in the
        // builder produce zero dispatch, while the engine (flip hysteresis,
        // snapshots, mirror) keeps running
        var device = new StubDevice();
        device.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, new Vector3(1f, 0f, 0f)));

        var endpoint = new RecordingEndpoint();
        var runtime = new TestRuntime(endpoint)
        {
            NextConfig = Config(device, Tracker(TrackerType.TrackerWaist,
                Single(Source("dev::stub", TrackedJointType.JointSpineWaist)), isActive: false))
        };

        runtime.Start();
        await WaitUntilAsync(() => runtime.MirrorCalls > 2, TimeSpan.FromSeconds(10));

        var stopped = await runtime.StopAsync(TimeSpan.FromSeconds(10));
        Assert.True(stopped);

        Assert.Equal(0, endpoint.DispatchCalls);
        Assert.NotNull(runtime.Engine.CurrentSnapshot); // Engine frames still processed
        Assert.Empty(endpoint.LastDispatch);
    }

    [Fact]
    public async Task CrashSupervisorStopsLoopWhenHookGivesUp()
    {
        EnsureLoggerInitialized();

        var endpoint = new RecordingEndpoint();
        var runtime = new TestRuntime(endpoint)
        {
            ConfigError = new InvalidOperationException("boom"),
            GiveUpAfterCrashes = 2
        };

        runtime.Start();
        await WaitUntilAsync(() => !runtime.IsLoopRunning, TimeSpan.FromSeconds(10));

        // The crash count is cumulative and passed to the hook verbatim
        Assert.Equal(new[] { 1, 2 }, runtime.CrashCounts);
    }

    // =====================================================================
    // Config sync (deterministic, no loop thread)
    // =====================================================================

    [Fact]
    public async Task StructuralChangeSwapsEngineConfig()
    {
        EnsureLoggerInitialized();

        var device = new StubDevice();
        device.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, new Vector3(1f, 0f, 0f)));
        device.TrackedJoints.Add(Joint(TrackedJointType.JointHandLeft, new Vector3(2f, 0f, 0f)));

        var endpoint = new RecordingEndpoint();
        var runtime = new TestRuntime(endpoint);

        runtime.SyncConfig(Config(device, Tracker(TrackerType.TrackerWaist,
            Single(Source("dev::stub", TrackedJointType.JointSpineWaist)))));
        await runtime.Engine.ProcessFrameAsync();
        Assert.Single(endpoint.LastDispatch);

        // Adding a tracker is structural: the engine config must be re-applied
        runtime.SyncConfig(Config(device,
            Tracker(TrackerType.TrackerWaist, Single(Source("dev::stub", TrackedJointType.JointSpineWaist))),
            Tracker(TrackerType.TrackerLeftHand, Single(Source("dev::stub", TrackedJointType.JointHandLeft)))));
        await runtime.Engine.ProcessFrameAsync();

        Assert.Equal(2, endpoint.LastDispatch.Count);
        Assert.Contains(endpoint.LastDispatch, tracker => tracker.Role == TrackerType.TrackerLeftHand);
    }

    [Fact]
    public async Task OffsetOnlyChangeIsFilterSmoothedNotSnapped()
    {
        EnsureLoggerInitialized();

        var device = new StubDevice();
        device.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, new Vector3(1f, 0f, 0f)));

        var endpoint = new RecordingEndpoint();
        var runtime = new TestRuntime(endpoint);

        // Fixed dt for deterministic blending: one 1/90 s step blends
        // 1 - e^(-(1/90)/0.025) ~ 35.9% of the remaining distance
        const float dt = 1f / 90f;

        runtime.SyncConfig(Config(device, Tracker(TrackerType.TrackerWaist,
            Single(Source("dev::stub", TrackedJointType.JointSpineWaist)),
            positionFilter: JointPositionTrackingOption.PositionTrackingFilterLerp)));
        await runtime.Engine.ProcessFrameAsync(deltaSecondsOverride: dt);

        // Baseline: no offset, the filtered output is the raw position
        AssertNear(new Vector3(1f, 0f, 0f), Assert.Single(endpoint.LastDispatch).Position);

        // Same structure, only the manual offset changed: must patch in place
        runtime.SyncConfig(Config(device, Tracker(TrackerType.TrackerWaist,
            Single(Source("dev::stub", TrackedJointType.JointSpineWaist)),
            positionFilter: JointPositionTrackingOption.PositionTrackingFilterLerp,
            positionOffset: new Vector3(0f, 0.5f, 0f))));

        await runtime.Engine.ProcessFrameAsync(deltaSecondsOverride: dt);
        var afterPatch = Assert.Single(endpoint.LastDispatch).Position;

        // Filter state was preserved: the output moved only part of the way.
        // An ApplyConfig (filter reset) would have snapped to the full offset
        Assert.True(afterPatch.Y > 0.05f && afterPatch.Y < 0.3f,
            $"The offset change was snapped ({afterPatch.Y}) instead of filter-smoothed");

        await runtime.Engine.ProcessFrameAsync(deltaSecondsOverride: dt);
        var afterSecondFrame = Assert.Single(endpoint.LastDispatch).Position;
        Assert.True(afterSecondFrame.Y > afterPatch.Y, "Blending must be monotonic");
        Assert.True(afterSecondFrame.Y < 0.5f, "Blending must converge toward, not overshoot, the offset");
    }

    // =====================================================================
    // App glue: lifecycle consumers, builder gates, key mapping
    // (mutates the app statics; all within this sequentially-run class)
    // =====================================================================

    [Fact]
    public async Task AppRuntimeLifecycleConsumersFollowConfigDevices()
    {
        EnsureLoggerInitialized();
        AppSettings.DoNotSaveSettings = true;

        var scheduler = new ManualLifecycleScheduler();
        var runtime = new AppTrackingRuntime(scheduler);

        var previousSettings = AppData.Settings;
        AppPlugins.TrackingDevicesList.Clear();
        AppPlugins.TrackingDevicesByKeys.Clear();
        try
        {
            var settings = new AppSettings();
            AppData.Settings = settings;

            var primaryStub = new StubDevice();
            primaryStub.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, new Vector3(1f, 0f, 0f)));
            var primaryWrapper = new TrackingDevice("Primary", "TESTBASE", "", new Version(1, 0), primaryStub);
            AppPlugins.RegisterDeviceWrapper("TESTBASE", primaryWrapper);
            settings.ConfigureDevice(primaryWrapper);

            var additionalStub = new StubDevice();
            var additionalWrapper = new TrackingDevice("Additional", "TESTOVR", "", new Version(1, 0), additionalStub);
            AppPlugins.RegisterDeviceWrapper("TESTOVR", additionalWrapper);
            settings.ConfigureDevice(additionalWrapper);

            // Both active configured devices gain a shell consumer and initialize
            runtime.SyncConfig(TrackingRuntimeConfigBuilder.Build(settings));

            Assert.Equal(2, scheduler.Initializations.Count);
            Assert.True(primaryStub.IsInitialized);
            Assert.True(additionalStub.IsInitialized);

            // Re-syncing the same config must not re-initialize anything
            runtime.SyncConfig(TrackingRuntimeConfigBuilder.Build(settings));
            Assert.Equal(2, scheduler.Initializations.Count);

            // The additional device leaves the active config: its consumer
            // is released and the shutdown debounce is scheduled for it (and only it)
            settings.SetDeviceActive(additionalWrapper, false);
            runtime.SyncConfig(TrackingRuntimeConfigBuilder.Build(settings));

            var debounce = Assert.Single(scheduler.Debounces);
            Assert.Equal(additionalWrapper.DeviceKey, debounce.DeviceKey);
            Assert.Equal(TimeSpan.FromSeconds(4), debounce.Delay);

            debounce.Elapsed(); // Fire the debounce expiry
            await WaitUntilAsync(() => !additionalStub.IsInitialized, TimeSpan.FromSeconds(10));

            Assert.True(primaryStub.IsInitialized); // The primary device stays active
        }
        finally
        {
            AppData.Settings = previousSettings;
            AppPlugins.TrackingDevicesList.Clear();
            AppPlugins.TrackingDevicesByKeys.Clear();
        }
    }

    [Fact]
    public void BuilderFreezeGatesMirrorDispatchRules()
    {
        EnsureLoggerInitialized();
        AppSettings.DoNotSaveSettings = true;

        var previousSettings = AppData.Settings;
        var previousSpawned = Interfacing.AppTrackersSpawned;
        var previousInitialized = Interfacing.AppTrackersInitialized;
        var previousFailure = Interfacing.ServiceEndpointFailure;
        var previousFrozen = Interfacing.IsTrackingFrozen;
        try
        {
            var settings = new AppSettings();
            AppData.Settings = settings;

            var baseStub = new StubDevice();
            baseStub.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, new Vector3(1f, 0f, 0f)));
            var baseWrapper = new TrackingDevice("Base", "TESTBASE", "", new Version(1, 0), baseStub);

            // Register a service endpoint that accepts left hand trackers
            var serviceWrapper = new ServiceEndpoint(
                "Test service", "TESTSVC", "", new Version(1, 0),
                new RecordingEndpoint(TrackerType.TrackerLeftHand));
            AppPlugins.ServiceEndpointsList[serviceWrapper.Guid] = serviceWrapper;
            settings.ServiceEndpointPluginId = serviceWrapper.Guid;

            // Waist: always supported; LeftHand: supported by the test service endpoint
            var waist = new AppTracker
            {
                Role = TrackerType.TrackerWaist, Serial = "waist-serial",
                IsActiveEnabled = true
            };
            var leftHand = new AppTracker
            {
                Role = TrackerType.TrackerLeftHand, Serial = "hand-serial",
                IsActiveEnabled = true
            };
            settings.Trackers.Add(waist);
            settings.Trackers.Add(leftHand);

            TrackingEngineConfig Build() =>
                TrackingRuntimeConfigBuilder.Build(AppData.Settings, baseWrapper, []);

            // Live and initialized: everything dispatches
            Interfacing.AppTrackersSpawned = true;
            Interfacing.AppTrackersInitialized = true;
            Interfacing.ServiceEndpointFailure = false;
            Interfacing.IsTrackingFrozen = false;
            Assert.True(Build().Trackers.All(tracker => tracker.IsActive));

            // Frozen entirely: nothing dispatches
            Interfacing.IsTrackingFrozen = true;
            settings.FreezeLowerBodyOnly = false;
            Assert.DoesNotContain(Build().Trackers, tracker => tracker.IsActive);

            // Frozen 'lower body only': the < 16 rule keeps only upper joints
            settings.FreezeLowerBodyOnly = true;
            var frozenLower = Build();
            Assert.False(frozenLower.Trackers.Single(t => t.Role == TrackerType.TrackerWaist).IsActive);
            Assert.True(frozenLower.Trackers.Single(t => t.Role == TrackerType.TrackerLeftHand).IsActive);

            // Pre-spawn (or a failed endpoint): nothing dispatches even unfrozen
            Interfacing.IsTrackingFrozen = false;
            Interfacing.AppTrackersSpawned = false;
            Assert.DoesNotContain(Build().Trackers, tracker => tracker.IsActive);
        }
        finally
        {
            Interfacing.AppTrackersSpawned = previousSpawned;
            Interfacing.AppTrackersInitialized = previousInitialized;
            Interfacing.ServiceEndpointFailure = previousFailure;
            Interfacing.IsTrackingFrozen = previousFrozen;
            AppData.Settings = previousSettings;
            AppPlugins.ServiceEndpointsList.Clear();
        }
    }

    [Fact]
    public void BuilderUsesActiveConfiguredInstancesAndTheirIndependentFlipSettings()
    {
        EnsureLoggerInitialized();
        AppSettings.DoNotSaveSettings = true;
        var previousSettings = AppData.Settings;
        try
        {
            AppPlugins.TrackingDevicesList.Clear();
            AppPlugins.TrackingDevicesByKeys.Clear();
            var settings = new AppSettings();
            AppData.Settings = settings;
            settings.IsFlipEnabled = false; // Legacy global value must not leak into v3 records

            var first = new TrackingDevice("First", "TESTCONFIG1", "", new Version(1, 0), new StubDevice());
            var second = new TrackingDevice("Second", "TESTCONFIG2", "", new Version(1, 0), new StubDevice());
            AppPlugins.RegisterDeviceWrapper(first.Guid, first);
            AppPlugins.RegisterDeviceWrapper(second.Guid, second);
            settings.ConfiguredDevices.Add(new ConfiguredDeviceRecord
            {
                PluginId = first.Guid, Serial = first.Serial, FlipEnabled = true,
                ExternalFlipEnabled = true, ExternalFlipSourceDeviceKey = second.DeviceKey
            });
            settings.ConfiguredDevices.Add(new ConfiguredDeviceRecord
            {
                PluginId = second.Guid, Serial = second.Serial, FlipEnabled = false
            });
            var profile = settings.GetOrCreateActiveProfile();
            profile.ActiveDeviceKeys.Add(first.DeviceKey);
            profile.ActiveDeviceKeys.Add(second.DeviceKey);

            var config = TrackingRuntimeConfigBuilder.Build(settings);

            Assert.Equal(2, config.Devices.Count);
            var firstConfig = config.Devices.Single(device => device.DeviceKey == first.DeviceKey);
            var secondConfig = config.Devices.Single(device => device.DeviceKey == second.DeviceKey);
            Assert.True(firstConfig.FlipEnabled);
            Assert.True(firstConfig.ExternalFlipEnabled);
            Assert.Equal(second.DeviceKey, firstConfig.ExternalFlipSourceDeviceKey);
            Assert.False(secondConfig.FlipEnabled);
            Assert.False(secondConfig.ExternalFlipEnabled);
            Assert.Equal(config.Devices.Select(device => device.DeviceKey).OrderBy(key => key),
                config.Calibrations.Keys.OrderBy(key => key));

            profile.ActiveDeviceKeys.Remove(second.DeviceKey);
            var filtered = TrackingRuntimeConfigBuilder.Build(settings);
            Assert.Equal(first.DeviceKey, Assert.Single(filtered.Devices).DeviceKey);
            Assert.DoesNotContain(filtered.Calibrations.Keys, key => key == second.DeviceKey);
        }
        finally
        {
            AppData.Settings = previousSettings;
            AppPlugins.TrackingDevicesList.Clear();
            AppPlugins.TrackingDevicesByKeys.Clear();
        }
    }

    [Fact]
    public void BuilderEmitsExplicitSingleSourceFusionPerTracker()
    {
        EnsureLoggerInitialized();
        AppSettings.DoNotSaveSettings = true;

        var previousSettings = AppData.Settings;
        var previousSpawned = Interfacing.AppTrackersSpawned;
        var previousInitialized = Interfacing.AppTrackersInitialized;
        var previousFailure = Interfacing.ServiceEndpointFailure;
        var previousFrozen = Interfacing.IsTrackingFrozen;
        try
        {
            var settings = new AppSettings();
            AppData.Settings = settings;

            // Joints: [0] waist role, [1] manual
            var baseStub = new StubDevice();
            baseStub.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, new Vector3(1f, 1f, 1f)));
            baseStub.TrackedJoints.Add(Joint(TrackedJointType.JointManual, new Vector3(2f, 2f, 2f)));
            var baseWrapper = new TrackingDevice("Base", "TESTBASE", "", new Version(1, 0), baseStub);

            var waist = new AppTracker
            {
                Role = TrackerType.TrackerWaist, Serial = "waist-serial",
                IsActiveEnabled = true,

                // Both channels read the manual joint [1]
                PositionSource = new JointSourceRef
                {
                    PluginId = "TESTBASE", Serial = "TEST-SERIAL",
                    JointRole = TrackedJointType.JointManual, ManualJointIndex = 1
                },
                OrientationSource = new JointSourceRef
                {
                    PluginId = "TESTBASE", Serial = "TEST-SERIAL",
                    JointRole = TrackedJointType.JointManual, ManualJointIndex = 1
                }
            };
            settings.Trackers.Add(waist);

            Interfacing.AppTrackersSpawned = true;
            Interfacing.AppTrackersInitialized = true;
            Interfacing.ServiceEndpointFailure = false;
            Interfacing.IsTrackingFrozen = false;

            var config = TrackingRuntimeConfigBuilder.Build(settings, baseWrapper, []);

            var tracker = Assert.Single(config.Trackers);
            Assert.NotNull(tracker.Fusion);
            Assert.Equal(FusionModelType.Single, tracker.Fusion!.Model);

            var source = Assert.Single(tracker.Fusion.PositionSources);
            Assert.Equal("TESTBASE", source.PluginId);
            Assert.Equal(baseWrapper.Serial, source.Serial);
            Assert.Equal(TrackedJointType.JointManual, source.JointRole);
            Assert.Equal(1, source.ManualJointIndex); // Manual joints resolve by index

            // JointSourceRef is a class (reference equality): compare members
            var orientationSource = Assert.Single(tracker.Fusion.OrientationSources);
            Assert.Equal(source.PluginId, orientationSource.PluginId);
            Assert.Equal(source.Serial, orientationSource.Serial);
            Assert.Equal(source.JointRole, orientationSource.JointRole);
            Assert.Equal(source.ManualJointIndex, orientationSource.ManualJointIndex);

            // Calibrations are keyed by DeviceKey
            Assert.True(config.Calibrations.ContainsKey(baseWrapper.DeviceKey));

            // An unresolvable explicit source is passed through raw: the engine
            // drops it per-frame instead of the shell guessing validity here
            waist.PositionSource = new JointSourceRef
            {
                PluginId = "TESTBASE", Serial = "TEST-SERIAL",
                JointRole = TrackedJointType.JointManual, ManualJointIndex = 99
            };
            waist.OrientationSource = waist.PositionSource;
            var passthrough = TrackingRuntimeConfigBuilder.Build(settings, baseWrapper, []);
            var passthroughFusion = Assert.Single(passthrough.Trackers).Fusion;
            Assert.NotNull(passthroughFusion);
            Assert.Equal(99, Assert.Single(passthroughFusion!.PositionSources).ManualJointIndex);

            // No explicit sources at all: the engine's fallback binding takes over
            waist.PositionSource = null;
            waist.OrientationSource = null;
            var fallback = TrackingRuntimeConfigBuilder.Build(settings, baseWrapper, []);
            Assert.Null(Assert.Single(fallback.Trackers).Fusion);
        }
        finally
        {
            Interfacing.AppTrackersSpawned = previousSpawned;
            Interfacing.AppTrackersInitialized = previousInitialized;
            Interfacing.ServiceEndpointFailure = previousFailure;
            Interfacing.IsTrackingFrozen = previousFrozen;
            AppData.Settings = previousSettings;
        }
    }

    [Fact]
    public async Task WaitForDeviceInitializedAsyncTimesOutOnStuckDevice()
    {
        EnsureLoggerInitialized();

        var runtime = new TestRuntime(new RecordingEndpoint());
        var stuck = new StubDevice { FailInitialize = true };

        var stopwatch = Stopwatch.StartNew();
        Assert.False(await runtime.WaitForDeviceInitializedAsync(stuck, TimeSpan.FromMilliseconds(300)));
        Assert.True(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(250));

        // A device that initializes is reported as ready (within one poll)
        var fine = new StubDevice();
        await fine.Initialize();
        Assert.True(await runtime.WaitForDeviceInitializedAsync(fine, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void ReplayAdapterMapsDeviceKeysToPluginGuids()
    {
        EnsureLoggerInitialized();

        var stub = new StubDevice();
        var wrapper = new TrackingDevice("Base", "TESTBASE", "", new Version(1, 0), stub);

        AppPlugins.TrackingDevicesByKeys.Clear();
        try
        {
            AppPlugins.RegisterDeviceWrapper("TESTBASE", wrapper);
            Assert.Equal("TESTBASE", ReplayOverrideAdapter.ResolveGuid(wrapper.DeviceKey));

            // Unknown device keys fall back to splitting at "::"
            Assert.Equal("UNKNOWN", ReplayOverrideAdapter.ResolveGuid("UNKNOWN::serial"));

            // No separator: the key is returned as-is
            Assert.Equal("NOSEPARATOR", ReplayOverrideAdapter.ResolveGuid("NOSEPARATOR"));
        }
        finally
        {
            AppPlugins.TrackingDevicesByKeys.Clear();
        }
    }

    [Fact]
    public async Task StopAsyncWithoutStartReturnsTrue()
    {
        EnsureLoggerInitialized();

        var runtime = new TestRuntime(new RecordingEndpoint());
        Assert.True(await runtime.StopAsync(TimeSpan.FromSeconds(1)));
        Assert.False(runtime.IsLoopRunning);
    }

    private static void AssertNear(Vector3 expected, Vector3 actual, float tolerance = 1e-4f)
    {
        Assert.True((expected - actual).Length() < tolerance,
            $"Expected {expected}, got {actual}");
    }

    // =====================================================================
    // Config / tracker helpers (mirrors TrackingEngineTests' shapes)
    // =====================================================================

    private static TrackingEngineConfig Config(
        ITrackingDevice device, params EngineTrackerConfig[] trackers) => new()
    {
        Devices = [new EngineDeviceConfig { DeviceKey = "dev::stub", Device = device }],
        Trackers = trackers.ToList(),
        Calibrations = new Dictionary<string, CalibrationRecord>()
    };

    private static EngineTrackerConfig Tracker(
        TrackerType role, JointFusionConfig fusion,
        bool isActive = true,
        JointPositionTrackingOption positionFilter = JointPositionTrackingOption.NoPositionTrackingFilter,
        Vector3? positionOffset = null) => new()
    {
        Role = role,
        Serial = $"AME-{role}",
        IsActive = isActive,
        Fusion = fusion,
        PositionFilterOption = positionFilter,
        PositionOffset = positionOffset ?? Vector3.Zero
    };

    private static JointSourceRef Source(string deviceKey, TrackedJointType role)
    {
        var separator = deviceKey.IndexOf("::", StringComparison.Ordinal);
        return new JointSourceRef
        {
            PluginId = deviceKey[..separator],
            Serial = deviceKey[(separator + 2)..],
            JointRole = role
        };
    }

    private static JointFusionConfig Single(params JointSourceRef[] sources) => new()
    {
        Model = FusionModelType.Single,
        PositionSources = sources.ToList(),
        OrientationSources = sources.ToList()
    };

    private static TrackedJoint Joint(TrackedJointType role, Vector3 position,
        TrackedJointState state = TrackedJointState.StateTracked) => new()
    {
        Name = role.ToString(),
        Role = role,
        Position = position,
        Orientation = Quaternion.Identity,
        TrackingState = state
    };

    // =====================================================================
    // Fakes
    // =====================================================================

    private sealed class TestRuntime : TrackingRuntime
    {
        public TestRuntime(RecordingEndpoint endpoint) : base(endpoint)
        {
            Endpoint = endpoint;
        }

        public RecordingEndpoint Endpoint { get; }

        public TrackingEngineConfig NextConfig;
        public Exception ConfigError;
        public bool SkipEngine;

        public int PollCalls;
        public int PollCallsWithDevices;
        public int MirrorCalls;
        public readonly List<int> CrashCounts = new();
        public int GiveUpAfterCrashes = int.MaxValue;

        protected override TimeSpan FrameInterval => TimeSpan.FromMilliseconds(1);

        protected override TrackingEngineConfig BuildConfig()
        {
            if (ConfigError is not null) throw ConfigError;
            return NextConfig;
        }

        protected override bool IsExitRequested() => false;

        protected override bool ShouldProcessFrame(TrackingEngineConfig config) => !SkipEngine;

        protected override void PollDevicesForJointCache(bool pollDevices)
        {
            PollCalls++;
            if (pollDevices) PollCallsWithDevices++;
        }

        protected override void MirrorRawTrackers(TrackingFrameSnapshot snapshot)
        {
            MirrorCalls++;
        }

        protected override bool OnLoopCrashed(int crashCount, Exception e)
        {
            lock (CrashCounts) CrashCounts.Add(crashCount);
            return crashCount >= GiveUpAfterCrashes;
        }
    }

    private sealed class ManualLifecycleScheduler : ILifecycleScheduler
    {
        public readonly List<(string DeviceKey, Func<Task> Init)> Initializations = new();
        public readonly List<(string DeviceKey, TimeSpan Delay, Action Elapsed)> Debounces = new();

        public void QueueInitialization(string deviceKey, Func<Task> initialization)
        {
            Initializations.Add((deviceKey, initialization));
            initialization().GetAwaiter().GetResult(); // Synchronous tests
        }

        public IDisposable ScheduleShutdownDebounce(string deviceKey, TimeSpan delay, Action elapsed)
        {
            Debounces.Add((deviceKey, delay, elapsed));
            return new NoopDisposable();
        }

        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    private sealed class StubDevice : ITrackingDevice
    {
        public ObservableCollection<TrackedJoint> TrackedJoints { get; } = new();

        public bool IsInitialized { get; set; }
        public bool FailInitialize { get; set; }
        public int UpdateCalls { get; private set; }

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
            if (!FailInitialize) IsInitialized = true;
            return Task.CompletedTask;
        }

        public Task Shutdown()
        {
            IsInitialized = false;
            return Task.CompletedTask;
        }

        public void Update() => UpdateCalls++;

        public void SignalJoint(int jointId)
        {
        }
    }

    private sealed class RecordingEndpoint : IServiceEndpoint
    {
        public RecordingEndpoint(params TrackerType[] supportedTypes)
        {
            AdditionalSupportedTrackerTypes = new SortedSet<TrackerType>(supportedTypes);
        }

        public int Heartbeats { get; private set; }
        public int DispatchCalls { get; private set; }
        public List<TrackerBase> LastDispatch { get; private set; } = new();

        public (Vector3 Position, Quaternion Orientation)? HeadsetPose { get; set; }
            = (new Vector3(0f, 1.6f, 0f), Quaternion.Identity);

        public object SettingsInterfaceRoot => new();
        public int ServiceStatus => 0;
        public string ServiceStatusString => "OK";
        public SortedSet<TrackerType> AdditionalSupportedTrackerTypes { get; }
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

        public void Heartbeat() => Heartbeats++;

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
            IEnumerable<TrackerBase> trackerBases, bool wantReply = true, CancellationToken? token = null)
        {
            DispatchCalls++;
            LastDispatch = trackerBases.ToList();
            return Task.FromResult<IEnumerable<(TrackerBase Tracker, bool Success)>>(
                LastDispatch.Select(tracker => (tracker, true)));
        }

        public Task<(int Status, string StatusMessage, long PingTime)> TestConnection() =>
            Task.FromResult((0, "OK", 0L));

        public Task ProcessKeyInput(IKeyInputAction action, object data,
            TrackerType? receiver, CancellationToken? token = null) => Task.CompletedTask;
    }
}
