
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Text;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Services.Relay;
using Amethyst.Utils;
using Avalonia.Threading;

namespace Amethyst.Models;

/// <summary>
///     Shell-side driver of the tracking pipeline: a dedicated background
///     thread that, every frame, builds the engine config from the live
///     settings store, syncs the device lifecycle, polls the devices (or
///     lets the engine poll them in Stage 1), mirrors the raw AppTracker
///     poses, and runs the engine's dispatch. The base class owns the loop
///     mechanics and crash supervision; the app subclass
///     (<see cref="AppTrackingRuntime" />) provides the glue to the app
///     shell (settings, plugins, endpoint, replay).
///     Deliberate loop rules:
///     - the engine runs every non-relay frame, even while frozen or
///       pre-spawn; those states gate per-tracker IsActive instead. This
///       keeps flip hysteresis, the DeviceJointPoses cache, and the raw
///       mirror live even while devices are frozen;
///     - exactly one Update() per configured device per frame: the engine
///       polls Stage-1 devices itself, so the runtime only polls when the
///       engine was skipped (relay);
///     - exactly one endpoint heartbeat per frame: engine Stage 6 when it
///       runs, the relay path in OnFrameCompletedAsync otherwise;
///     - FrameSyncRoot (app: Interfacing.UpdateLock) is held only around
///       the synchronous poll/cache and the raw mirror, never across the
///       engine's awaited endpoint dispatch: endpoint implementations may
///       marshal to the UI thread while it's blocked on the same lock.
/// </summary>
public class TrackingRuntime
{
    /// <summary> Consumer id under which the shell holds tracking devices active </summary>
    protected internal const string ShellConsumerId = "shell:tracking-runtime";

    private readonly object _startGate = new();
    private readonly CancellationTokenSource _exitSignal = new();
    private Thread _loopThread;

    private string _appliedFingerprint;
    private TrackingEngineConfig _appliedConfig;
    private int _crashCount;
    private long _frameCounter;
    private readonly Stopwatch _frameStopwatch = new();

    protected TrackingRuntime(
        IServiceEndpoint endpoint,
        ILifecycleScheduler scheduler = null,
        IPoseInterceptSink interceptSink = null,
        IReplayOverrideSource replayOverride = null)
    {
        Engine = new TrackingEngine(endpoint, interceptSink, replayOverride);
        Lifecycle = new DeviceLifecycleManager(scheduler ?? new TaskQueueLifecycleScheduler());
    }

    public TrackingEngine Engine { get; }

    public DeviceLifecycleManager Lifecycle { get; }

    /// <summary> Whether the tracking loop thread is alive </summary>
    public bool IsLoopRunning => _loopThread is { IsAlive: true };

    /// <summary> Desired frame interval (~110 fps) </summary>
    protected virtual TimeSpan FrameInterval =>
        TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 110);

    /// <summary> Endpoint dispatch timeout (500000 ticks ≈ 50 ms) </summary>
    protected virtual TimeSpan FrameDispatchTimeout => TimeSpan.FromTicks(500000);

    /// <summary> Lock held around device polling and raw mirroring (app: UpdateLock) </summary>
    protected virtual object FrameSyncRoot { get; } = new();

    /// <summary> Called at the loop top; true stops the loop thread </summary>
    protected virtual bool IsExitRequested() => false;

    /// <summary> Build this frame's engine config; null skips the frame (pacing only) </summary>
    protected virtual TrackingEngineConfig BuildConfig() => null;

    /// <summary> Whether the engine should process this frame (app: false for relay) </summary>
    protected virtual bool ShouldProcessFrame(TrackingEngineConfig config) => true;

    /// <summary> Register newly configured devices and sync shell consumers </summary>
    protected virtual void SyncLifecycleDevices(TrackingEngineConfig config)
    {
    }

    /// <summary>
    ///     Poll the used devices when the engine won't (it polls in Stage 1),
    ///     and refresh the host-side joint pose cache. Runs under
    ///     <see cref="FrameSyncRoot" />.
    /// </summary>
    protected virtual void PollDevicesForJointCache(bool pollDevices)
    {
    }

    /// <summary>
    ///     Mirror the raw (uncalibrated) poses into the shell's tracker model.
    ///     Runs under <see cref="FrameSyncRoot" />,
    ///     after the engine frame; the snapshot is null when the engine was
    ///     skipped (relay) or before its first frame.
    /// </summary>
    protected virtual void MirrorRawTrackers(TrackingFrameSnapshot snapshot)
    {
    }

    /// <summary>
    ///     Post-frame shell work: endpoint state pushes and replay marks.
    ///     Never under <see cref="FrameSyncRoot" />.
    /// </summary>
    protected virtual Task OnFrameCompletedAsync(TrackingFrameSnapshot snapshot) =>
        Task.CompletedTask;

    protected virtual void OnLoopStarted()
    {
    }

    protected virtual void OnLoopStopped()
    {
    }

    /// <summary>
    ///     Crash supervisor hook, cumulative and never reset.
    ///     Return true to stop the loop thread.
    /// </summary>
    protected virtual bool OnLoopCrashed(int crashCount, Exception e) => false;

    /// <summary> Raised around the inter-frame sleep (app: Win32 timer resolution) </summary>
    protected virtual void BeginFrameTiming()
    {
    }

    protected virtual void EndFrameTiming()
    {
    }

    /// <summary> Start the tracking loop thread; idempotent </summary>
    public void Start()
    {
        lock (_startGate)
        {
            if (_loopThread is { IsAlive: true }) return;
            _loopThread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "Amethyst Tracking Runtime"
            };
            _loopThread.Start();
        }
    }

    /// <summary>
    ///     Signal the loop to stop and poll for the thread's exit. Returns
    ///     false when it was still alive after the timeout.
    /// </summary>
    public async Task<bool> StopAsync(TimeSpan? joinTimeout = null)
    {
        Thread thread;
        lock (_startGate)
        {
            thread = _loopThread;
            _exitSignal.Cancel();
        }

        if (thread is null) return true;

        // Poll instead of Thread.Join: the loop may be awaiting an endpoint
        // dispatch, and Join from the UI thread could outlive the timeout
        var deadline = DateTime.UtcNow + (joinTimeout ?? TimeSpan.FromSeconds(3));
        while (thread.IsAlive && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        return !thread.IsAlive;
    }

    /// <summary>
    ///     Wait for a lifecycle-queued device to finish initializing: the
    ///     lifecycle reports devices active once their initialization is only
    ///     QUEUED, so tracked joints may not exist yet when it returns.
    /// </summary>
    public async Task<bool> WaitForDeviceInitializedAsync(
        ITrackingDevice device, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (device.IsInitialized) return true;
            await Task.Delay(100);
        }

        return device.IsInitialized;
    }

    private void Loop()
    {
        Logger.Info("[TrackingRuntime] Starting the main app loop now...");
        Logger.Info($"Desired loop rate: >{1000.0 / FrameInterval.TotalMilliseconds:0} 1/s");

        OnLoopStarted();

        try
        {
            while (!_exitSignal.IsCancellationRequested && !IsExitRequested())
            {
                _frameStopwatch.Restart();

                try
                {
                    RunFrame();
                }
                catch (Exception e)
                {
                    // Cumulative, never reset
                    _crashCount++;

                    Logger.Fatal(new AggregateException(
                        "The tracking loop has crashed! Restarting it now... " +
                        $"{e.GetType().Name} in {e.Source}: {e.Message}\n{e.StackTrace}"));

                    if (OnLoopCrashed(_crashCount, e)) break;
                }

                PaceFrame();
            }
        }
        finally
        {
            OnLoopStopped();
            Logger.Info("[TrackingRuntime] The main app loop has exited.");
        }
    }

    private void RunFrame()
    {
        var config = BuildConfig();
        if (config is null) return; // Exiting: keep pacing only

        SyncConfig(config);

        var processFrame = ShouldProcessFrame(config);

        lock (FrameSyncRoot)
        {
            // The engine polls Stage-1 devices itself; poll only when it won't
            PollDevicesForJointCache(pollDevices: !processFrame);
        }

        TrackingFrameSnapshot snapshot = null;
        if (processFrame)
        {
            // Try sending all poses to the server, cancel on timeout
            using var cancellation = new CancellationTokenSource(FrameDispatchTimeout);
            Engine.ProcessFrameAsync(cancellation.Token).GetAwaiter().GetResult();
            snapshot = Engine.CurrentSnapshot;
        }

        lock (FrameSyncRoot)
        {
            MirrorRawTrackers(snapshot);
        }

        OnFrameCompletedAsync(snapshot).GetAwaiter().GetResult();
    }

    /// <summary>
    ///     Sync the engine config: a structural change swaps it wholesale
    ///     (resetting filter state, like a settings reload), while offset and
    ///     calibration changes are patched in place so their effect passes
    ///     through the live filters (sliders and recalibration never snap
    ///     poses). Also drives the lifecycle consumer sync.
    /// </summary>
    internal void SyncConfig(TrackingEngineConfig config)
    {
        SyncLifecycleDevices(config);

        var fingerprint = BuildStructuralFingerprint(config);
        if (fingerprint != _appliedFingerprint)
        {
            try
            {
                // Full swap: reorders devices/trackers, resets filter state
                Engine.ApplyConfig(config);
            }
            catch (InvalidOperationException)
            {
                // The configuration contains a cycle: keep the last known-good
                Logger.Error("Rejected a tracking engine config with a dependency cycle; " +
                             "keeping the previously applied one.");
                return;
            }

            _appliedFingerprint = fingerprint;
            _appliedConfig = config;
            return;
        }

        // Same structure: refresh what can be patched without a filter reset
        if (_appliedConfig is { } applied)
        {
            foreach (var tracker in config.Trackers)
            {
                var appliedTracker = applied.Trackers.FirstOrDefault(
                    candidate => candidate.Role == tracker.Role);
                if (appliedTracker is null) continue;

                // Offset changes are filter-smoothed, not snapped
                if (appliedTracker.PositionOffset != tracker.PositionOffset ||
                    appliedTracker.OrientationOffsetDegrees != tracker.OrientationOffsetDegrees)
                    Engine.TryUpdateTrackerOffsets(
                        tracker.Role, tracker.PositionOffset, tracker.OrientationOffsetDegrees);
            }

            // Calibration changes likewise: filter-smoothed, never snapped
            if (!CalibrationsEqual(applied.Calibrations, config.Calibrations))
                Engine.UpdateCalibrations(config.Calibrations);
        }

        _appliedConfig = config;
    }

    /// <summary>
    ///     Deterministic structural fingerprint of a config: everything except
    ///     the manual offsets (patched via TryUpdateTrackerOffsets) and the
    ///     calibration transforms (updated via UpdateCalibrations), which must
    ///     not reset filter state. Handoff timing scalars are included: a
    ///     timing change legitimately re-pushes the rules.
    /// </summary>
    private static string BuildStructuralFingerprint(TrackingEngineConfig config)
    {
        var builder = new StringBuilder();

        foreach (var device in config.Devices)
        {
            builder.Append(device.DeviceKey).Append('|')
                .Append(device.FlipEnabled).Append('|')
                .Append(device.ExternalFlipEnabled).Append('|')
                .Append(device.ExternalFlipSourceDeviceKey ?? string.Empty).Append('|')
                .Append(device.DeviceFusionHandler is not null).Append('|')
                .Append(device.FusionSourceDeviceKeys.Count).Append('|');
            foreach (var sourceKey in device.FusionSourceDeviceKeys)
                builder.Append(sourceKey).Append(',');
            builder.Append(';');
        }

        builder.Append('#');

        foreach (var tracker in config.Trackers)
        {
            builder.Append(tracker.Role).Append('|')
                .Append(tracker.Serial).Append('|')
                .Append(tracker.IsActive).Append('|')
                .Append(tracker.OrientationTrackingOption).Append('|')
                .Append(tracker.PositionFilterOption).Append('|')
                .Append(tracker.OrientationFilterOption).Append('|')
                .Append(FusionFingerprint(tracker.Fusion)).Append('|')
                .Append(tracker.NativeFusionHandler is not null).Append('|')
                .Append(AnchorFingerprint(tracker.Anchor)).Append('|');
        }

        builder.Append('#');

        foreach (var rule in config.HandoffRules)
        {
            builder.Append(rule.TargetKey).Append('|')
                .Append(rule.Enabled).Append('|')
                .Append((int)rule.OverrideChannels).Append('|')
                .Append(rule.RawDeviceKey).Append('|')
                .Append(FusionFingerprint(rule.AuxiliaryFusion)).Append('|')
                .Append(SourceFingerprint(rule.AuxiliarySource)).Append('|');

            var timing = rule.Timing;
            builder.Append(timing.CrossfadeInSeconds).Append('|')
                .Append(timing.CrossfadeOutSeconds).Append('|')
                .Append(timing.RecoveryHoldSeconds).Append('|')
                .Append(timing.OpticalLossGraceSeconds).Append('|')
                .Append(timing.DropoutConsecutiveFrames).Append('|');
        }

        return builder.ToString();
    }

    private static string SourceFingerprint(JointSourceRef source)
    {
        if (source is null) return "null";
        return $"{source.PluginId}::{source.Serial}::{source.JointRole}::" +
               $"{source.ManualJointIndex ?? -1}::{source.Weight:0.###}";
    }

    private static string FusionFingerprint(JointFusionConfig fusion)
    {
        if (fusion is null) return "null";

        var builder = new StringBuilder();
        builder.Append(fusion.Model).Append('|')
            .Append($"{fusion.ConfidenceThreshold:0.###}").Append('|')
            .Append($"{fusion.CrossfadeDurationSeconds:0.###}").Append('|')
            .Append($"{fusion.ComplementaryYawCorrectionRate:0.###}").Append('|')
            .Append(fusion.NativeFusionPluginId ?? string.Empty).Append('|')
            .Append(fusion.NativeFusionId ?? string.Empty).Append('|');
        foreach (var reference in fusion.PositionSources)
            builder.Append(SourceFingerprint(reference)).Append(',');
        builder.Append(';');
        foreach (var reference in fusion.OrientationSources)
            builder.Append(SourceFingerprint(reference)).Append(',');
        return builder.ToString();
    }

    private static string AnchorFingerprint(RelativeAnchorConfig anchor)
    {
        if (anchor is null) return "null";
        return $"{anchor.TargetKind}|{anchor.TargetTrackerRole}|{anchor.FrameMode}|" +
               $"{anchor.PositionBehavior}|{anchor.LocalOffset}|{anchor.LocalRotationOffset}";
    }

    private static bool CalibrationsEqual(
        IReadOnlyDictionary<string, CalibrationRecord> left,
        IReadOnlyDictionary<string, CalibrationRecord> right)
    {
        if (left.Count != right.Count) return false;

        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out var other)) return false;
            if (value.Translation != other.Translation ||
                value.Rotation != other.Rotation ||
                value.Origin != other.Origin) return false;
        }

        return true;
    }

    private void PaceFrame()
    {
        var frameTicks = (long)(FrameInterval.TotalSeconds * TimeSpan.TicksPerSecond);
        var diffTicks = frameTicks - _frameStopwatch.ElapsedTicks;
        if (diffTicks <= 0)
        {
            // Cry if the loop took longer than 30ms for some weird reason
            if (_frameStopwatch.ElapsedMilliseconds > 30)
                Logger.Warn($"Can't keep up! The last loop took {_frameStopwatch.ElapsedTicks} [ticks]. " +
                            $"(Ran at approximately {1000.0 / _frameStopwatch.ElapsedMilliseconds} fps (1/s))");
            return;
        }

        _frameCounter++;

        BeginFrameTiming();
        try
        {
            Task.Delay(TimeSpan.FromTicks(diffTicks), _exitSignal.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            // StopAsync: exit without waiting out the frame
        }
        finally
        {
            EndFrameTiming();
        }

        // Check the loop time occasionally (every 10'000 loops)
        if (_frameCounter % 10000 == 0)
            Logger.Info($"10000 loops have passed: the last loop took {_frameStopwatch.ElapsedTicks} [ticks].");
    }
}

/// <summary>
///     The app-side tracking runtime: builds the engine config from the live
///     settings store each frame, mirrors raw AppTracker poses, and keeps the
///     shell state (flip flags, tracker state pushes, replay, overlapping-
///     tracker scan) working on top of the pipeline. The merged AppSettings
///     store is the single source of truth.
/// </summary>
public sealed class AppTrackingRuntime : TrackingRuntime
{
    /// <summary> The shared app runtime instance </summary>
    public static AppTrackingRuntime App { get; } = new();

    // Consumer ids for the 4 DeviceConsumerKind categories
    private const string SkeletonPreviewConsumerId = "ui:skeleton-preview";
    private const string DevicesInspectionConsumerId = "ui:devices-inspection";

    // The last AppTrackersInitialized value pushed to the endpoint
    private bool _lastTrackerStatesInitialized;

    // Active (deviceKey -> consumerIds) managed by SyncLifecycleDevices (TrackerBinding + DeviceFusion)
    private readonly Dictionary<string, HashSet<string>> _syncedConsumers = new(StringComparer.OrdinalIgnoreCase);
    private string _skeletonPreviewDeviceKey;
    private string _devicesInspectionDeviceKey;
    private readonly object _consumerGate = new();

    // Internal for tests: lets them inject a synchronous lifecycle scheduler
    internal AppTrackingRuntime(ILifecycleScheduler scheduler = null, IPoseInterceptSink interceptSink = null)
        : base(new AppServiceEndpointProxy(), scheduler,
            interceptSink ?? new AppPoseInterceptSinkProxy(), new ReplayOverrideAdapter())
    {
    }

    private static bool IsRelaySenderMode => Interfacing.IsRelaySenderMode;

    /// <summary>
    ///     Register a device wrapper with the lifecycle manager, including its
    ///     IDeviceVariantMetadata (DeviceFamilyId, VariantId, ExclusiveHardwareFamily)
    ///     so USB contention detection and calibration inheritance work in runtime.
    /// </summary>
    public void RegisterDevice(TrackingDevice wrapper)
    {
        if (wrapper is null) return;

        var variant = AppPlugins.DeviceSetupDataList.TryGetValue(wrapper.Guid, out var setupData)
            ? setupData?.Variant
            : null;

        Lifecycle.RegisterDevice(new LifecycleDeviceInfo
        {
            DeviceKey = wrapper.DeviceKey,
            Device = wrapper.Device,
            DeviceFamilyId = variant?.DeviceFamilyId,
            VariantId = variant?.VariantId,
            ExclusiveHardwareFamily = variant?.ExclusiveHardwareFamily,

            // Wrapper methods: wire/unwire TrackedJoints.CollectionChanged
            InitializeOverride = wrapper.Initialize,
            ShutdownOverride = wrapper.Shutdown
        });
    }

    /// <summary> Unregister a departed device (DynamicHub removal / provider unload) </summary>
    public void UnregisterDevice(string deviceKey)
    {
        if (string.IsNullOrEmpty(deviceKey)) return;
        Lifecycle.UnregisterDevice(deviceKey);
    }

    /// <summary>
    ///     Register a device with the lifecycle and hold it active under the
    ///     shell consumer. Idempotent: used both at startup (MainWindow) and
    ///     by the per-frame config sync.
    /// </summary>
    public void EnsureDeviceActive(TrackingDevice wrapper)
    {
        RegisterDevice(wrapper);
        AddSyncedConsumer(wrapper.DeviceKey, DeviceConsumerKind.TrackerBinding, ShellConsumerId);
    }

    /// <summary> Hold or release the SkeletonPreview consumer for a device </summary>
    public void SetSkeletonPreviewConsumer(string deviceKey)
    {
        string previous;
        lock (_consumerGate)
        {
            if (string.Equals(_skeletonPreviewDeviceKey, deviceKey, StringComparison.OrdinalIgnoreCase))
                return;

            previous = _skeletonPreviewDeviceKey;
            _skeletonPreviewDeviceKey = string.IsNullOrEmpty(deviceKey) ? null : deviceKey;
        }

        if (!string.IsNullOrEmpty(previous))
            Lifecycle.RemoveConsumer(previous, SkeletonPreviewConsumerId);

        if (!string.IsNullOrEmpty(deviceKey))
        {
            if (AppPlugins.GetDeviceByKeyOrGuid(deviceKey) is { } wrapper)
                RegisterDevice(wrapper);
            Lifecycle.AddConsumer(deviceKey, DeviceConsumerKind.SkeletonPreview, SkeletonPreviewConsumerId);
        }
    }

    /// <summary> Hold or release the DevicesInspection consumer for a device </summary>
    public void SetDevicesInspectionConsumer(string deviceKey)
    {
        string previous;
        lock (_consumerGate)
        {
            if (string.Equals(_devicesInspectionDeviceKey, deviceKey, StringComparison.OrdinalIgnoreCase))
                return;

            previous = _devicesInspectionDeviceKey;
            _devicesInspectionDeviceKey = string.IsNullOrEmpty(deviceKey) ? null : deviceKey;
        }

        if (!string.IsNullOrEmpty(previous))
            Lifecycle.RemoveConsumer(previous, DevicesInspectionConsumerId);

        if (!string.IsNullOrEmpty(deviceKey))
        {
            if (AppPlugins.GetDeviceByKeyOrGuid(deviceKey) is { } wrapper)
                RegisterDevice(wrapper);
            Lifecycle.AddConsumer(deviceKey, DeviceConsumerKind.DevicesInspection, DevicesInspectionConsumerId);
        }
    }

    private void AddSyncedConsumer(string deviceKey, DeviceConsumerKind kind, string consumerId)
    {
        if (string.IsNullOrEmpty(deviceKey)) return;

        bool added;
        lock (_consumerGate)
        {
            if (!_syncedConsumers.TryGetValue(deviceKey, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _syncedConsumers[deviceKey] = set;
            }

            added = set.Add(consumerId);
        }

        if (added)
            Lifecycle.AddConsumer(deviceKey, kind, consumerId);
    }

    /// <summary> Wait for a lifecycle-queued device to finish initializing </summary>
    public async Task<bool> WaitForDeviceInitializedAsync(
        TrackingDevice wrapper, TimeSpan timeout)
    {
        return await base.WaitForDeviceInitializedAsync(wrapper.Device, timeout);
    }

    protected override object FrameSyncRoot => Interfacing.UpdateLock;

    protected override bool IsExitRequested() => Interfacing.IsExitingNow;

    protected override void BeginFrameTiming()
    {
#pragma warning disable CA1806 // Do not ignore method results
        ISystemShell.Instance.TimeBeginPeriod(1);
#pragma warning restore CA1806 // Do not ignore method results
    }

    protected override void EndFrameTiming()
    {
#pragma warning disable CA1806 // Do not ignore method results
        ISystemShell.Instance.TimeEndPeriod(1);
#pragma warning restore CA1806 // Do not ignore method results
    }

    protected override TrackingEngineConfig BuildConfig()
    {
        // Skip everything if we're getting ready to exit
        if (Interfacing.IsExitingNow) return null;
        return TrackingRuntimeConfigBuilder.Build(AppData.Settings);
    }

    protected override bool ShouldProcessFrame(TrackingEngineConfig config)
    {
        // In Relay Sender mode, local devices are polled and published directly
        // to remote Receiver hosts instead of running the local service endpoint pipeline.
        return !IsRelaySenderMode;
    }

    protected override void SyncLifecycleDevices(TrackingEngineConfig config)
    {
        // Reconcile desired TrackerBinding and DeviceFusion consumers from
        // the live engine config. SkeletonPreview and DevicesInspection are
        // managed independently by their UI hooks.
        var desired = new Dictionary<string, Dictionary<string, DeviceConsumerKind>>(
            StringComparer.OrdinalIgnoreCase);

        void Want(string deviceKey, DeviceConsumerKind kind, string consumerId)
        {
            if (string.IsNullOrEmpty(deviceKey)) return;
            if (!desired.TryGetValue(deviceKey, out var consumers))
            {
                consumers = new Dictionary<string, DeviceConsumerKind>(StringComparer.OrdinalIgnoreCase);
                desired[deviceKey] = consumers;
            }

            consumers[consumerId] = kind;
        }

        foreach (var deviceConfig in config.Devices)
        {
            var wrapper = AppPlugins.GetDeviceByKeyOrGuid(deviceConfig.DeviceKey);
            if (wrapper is not null) RegisterDevice(wrapper);

            // Active configured devices remain alive while in the active profile
            Want(deviceConfig.DeviceKey, DeviceConsumerKind.TrackerBinding, ShellConsumerId);

            // Device-level native fusion holds both target and attached sources
            if (deviceConfig.DeviceFusionHandler is not null)
            {
                var fusionToken = $"fusion:device:{deviceConfig.DeviceKey}";
                Want(deviceConfig.DeviceKey, DeviceConsumerKind.DeviceFusion, fusionToken);
                foreach (var sourceKey in deviceConfig.FusionSourceDeviceKeys)
                    Want(sourceKey, DeviceConsumerKind.DeviceFusion, fusionToken);
            }
        }

        // Per-tracker bindings (enabled trackers referencing specific sources)
        var primaryDeviceKey = config.Devices.FirstOrDefault()?.DeviceKey;
        foreach (var tracker in config.Trackers)
        {
            if (!tracker.IsActive) continue;
            var token = $"tracker:{tracker.Role}";
            if (tracker.Fusion is { } fusion)
            {
                foreach (var src in fusion.PositionSources)
                    Want(src.DeviceKey, DeviceConsumerKind.TrackerBinding, token);
                foreach (var src in fusion.OrientationSources)
                    Want(src.DeviceKey, DeviceConsumerKind.TrackerBinding, token);
            }
            else if (!string.IsNullOrEmpty(primaryDeviceKey))
            {
                Want(primaryDeviceKey, DeviceConsumerKind.TrackerBinding, token);
            }
        }

        // Per-handoff-rule bindings (raw tap + auxiliary sources)
        foreach (var rule in config.HandoffRules)
        {
            if (!rule.Enabled) continue;
            var token = $"handoff:{rule.TargetKey}";
            Want(rule.RawDeviceKey, DeviceConsumerKind.TrackerBinding, token);
            if (rule.AuxiliarySource is { } auxSrc)
                Want(auxSrc.DeviceKey, DeviceConsumerKind.TrackerBinding, token);
            if (rule.AuxiliaryFusion is { } auxFusion)
            {
                foreach (var src in auxFusion.PositionSources)
                    Want(src.DeviceKey, DeviceConsumerKind.TrackerBinding, token);
                foreach (var src in auxFusion.OrientationSources)
                    Want(src.DeviceKey, DeviceConsumerKind.TrackerBinding, token);
            }
        }

        // Apply additions and removals against _syncedConsumers
        var toAdd = new List<(string DeviceKey, DeviceConsumerKind Kind, string ConsumerId)>();
        var toRemove = new List<(string DeviceKey, string ConsumerId)>();

        lock (_consumerGate)
        {
            foreach (var (deviceKey, wantedMap) in desired)
            {
                if (!_syncedConsumers.TryGetValue(deviceKey, out var current))
                {
                    current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    _syncedConsumers[deviceKey] = current;
                }

                foreach (var (consumerId, kind) in wantedMap)
                    if (current.Add(consumerId))
                        toAdd.Add((deviceKey, kind, consumerId));
            }

            foreach (var (deviceKey, current) in _syncedConsumers.ToList())
            {
                desired.TryGetValue(deviceKey, out var wantedMap);
                foreach (var consumerId in current.ToList())
                {
                    if (wantedMap is not null && wantedMap.ContainsKey(consumerId)) continue;
                    current.Remove(consumerId);
                    toRemove.Add((deviceKey, consumerId));
                }

                if (current.Count == 0)
                    _syncedConsumers.Remove(deviceKey);
            }
        }

        foreach (var (deviceKey, kind, consumerId) in toAdd)
            Lifecycle.AddConsumer(deviceKey, kind, consumerId);

        foreach (var (deviceKey, consumerId) in toRemove)
            Lifecycle.RemoveConsumer(deviceKey, consumerId);
    }

    protected override void PollDevicesForJointCache(bool pollDevices)
    {
        foreach (var wrapper in UsedWrappers())
        {
            if (IsRelaySenderMode &&
                string.Equals(wrapper.Guid, RelayReceiverProvider.PluginGuid, StringComparison.OrdinalIgnoreCase))
                continue;

            // The engine polls Stage-1 devices itself; poll only when it won't
            if (pollDevices && !wrapper.IsSelfUpdateEnabled) wrapper.Update();

            // Cache all joint poses of this device under its DeviceKey.
            // Plugins query these snapshots via IAmethystHost.GetJointPose,
            // possibly from inside their own Update() -> keep this lock-free.
            // The wrapper property overlays replay recordings.
            var joints =
                new SortedDictionary<TrackedJointType, (Vector3 Position, Quaternion Orientation)>();
            foreach (var joint in wrapper.TrackedJoints)
                joints[joint.Role] = (joint.Position, joint.Orientation);
            Interfacing.DeviceJointPoses[wrapper.DeviceKey] = joints;
        }
    }

    protected override void MirrorRawTrackers(TrackingFrameSnapshot snapshot)
    {
        // Compose the RAW (uncalibrated) poses for all
        // shell-side consumers (SkeletonView, calibration preview, the
        // settings UI). Engine-side trackers are dispatched independently.

        if (IsRelaySenderMode) return;

        var settings = AppData.Settings;
        var primaryWrapper = AppPlugins.PrimaryDevice;

        // Mirror the engine's flip decision (stage 2 hysteresis) for the
        // remaining shell consumers; non-primary devices are never flipped
        Interfacing.PrimaryFlip = IsDeviceFlipped(snapshot, primaryWrapper.DeviceKey);

        // Per tracker, resolve both channels' joints: an explicit source
        // binds to its device's joint, a null source falls back to the
        // primary device's role-mapped joint (the same binding the engine
        // builds). A source whose device/joint isn't ready this frame also
        // falls back, so the UI keeps rendering the primary pose.
        {
            var baseJoints = primaryWrapper.TrackedJoints;
            var hmdOrientation = Interfacing.Plugins.GetHmdPose.Orientation;
            var isBaseFlipped = Interfacing.PrimaryFlip;

            foreach (var tracker in settings.Trackers)
            {
                var baseBinding = TryGetBaseRoleJointBinding(primaryWrapper, tracker.Role);
                var positionBinding = ResolveJointBinding(tracker.PositionSource) ?? baseBinding;
                var orientationBinding = ResolveJointBinding(tracker.OrientationSource) ?? baseBinding;

                if (positionBinding is null && orientationBinding is null)
                    continue; // No joints ready yet: skip this tracker this frame

                // Orientation channel
                if (orientationBinding is { } orientation)
                {
                    // Flip applies only to joints read from the (flipped)
                    // primary device; other devices are never flipped
                    var isJointFlipped = isBaseFlipped && orientation.Wrapper == primaryWrapper &&
                                         orientation.Joint.Role != TrackedJointType.JointManual;

                    var joint = isJointFlipped
                        ? baseJoints.FirstOrDefault(x => x.Role == TypeUtils.FlippedJointTypeDictionary
                                .GetValueOrDefault(orientation.Joint.Role, orientation.Joint.Role),
                            orientation.Joint)
                        : orientation.Joint;

                    tracker.Orientation = tracker.OrientationTrackingOption switch
                    {
                        // Optionally overwrite the rotation with HMD orientation
                        // Not the "calibrated" variant, as the fix will be applied after everything else
                        JointRotationTrackingOption.FollowHmdRotation =>
                            Quaternion.CreateFromYawPitchRoll(
                                Support.QuaternionYaw(hmdOrientation), 0, 0),

                        // Optionally overwrite the rotation with NONE
                        JointRotationTrackingOption.DisableJointRotation => Quaternion.Identity,

                        // Default
                        _ => isJointFlipped ? Quaternion.Inverse(joint.Orientation) : joint.Orientation
                    };

                    // Copy the previous orientation to the tracker
                    tracker.PreviousOrientation = tracker.OrientationTrackingOption switch
                    {
                        JointRotationTrackingOption.FollowHmdRotation =>
                            Quaternion.CreateFromYawPitchRoll(
                                Support.QuaternionYaw(hmdOrientation), 0, 0),

                        JointRotationTrackingOption.DisableJointRotation => Quaternion.Identity,

                        _ => isJointFlipped
                            ? Quaternion.Inverse(joint.PreviousOrientation)
                            : joint.PreviousOrientation
                    };

                    // If math-based orientation is supported, overwrite the orientation with it.
                    // The math reads the primary skeleton, so the primary flip state drives it,
                    // regardless of the orientation source device.
                    if (primaryWrapper.IsAppOrientationSupported &&
                        tracker.Role is TrackerType.TrackerLeftFoot or TrackerType.TrackerRightFoot)
                    {
                        // Mirror the LEFT leg joints for either foot, flipped
                        // on demand (the skeleton is roughly symmetric)
                        var flipFeet = tracker.Role != TrackerType.TrackerLeftFoot ^ isBaseFlipped;

                        if (tracker.OrientationTrackingOption ==
                            JointRotationTrackingOption.SoftwareCalculatedRotation &&
                            TryGetJoint(baseJoints, TypeUtils.FlipJointType(
                                TrackedJointType.JointFootLeft, flipFeet), out var foot) &&
                            TryGetJoint(baseJoints, TypeUtils.FlipJointType(
                                TrackedJointType.JointFootTipLeft, flipFeet), out var footTip) &&
                            TryGetJoint(baseJoints, TypeUtils.FlipJointType(
                                TrackedJointType.JointKneeLeft, flipFeet), out var knee))
                        {
                            tracker.Orientation = Support.FeetSoftwareOrientation(
                                    foot.Position, footTip.Position, knee.Position)
                                .Inversed(isBaseFlipped); // Also inverse if flipped (via an extension)
                        }
                        else if (tracker.OrientationTrackingOption ==
                                 JointRotationTrackingOption.SoftwareCalculatedRotationV2 &&
                                 TryGetJoint(baseJoints, TypeUtils.FlipJointType(
                                     TrackedJointType.JointFootLeft, flipFeet), out var footV2) &&
                                 TryGetJoint(baseJoints, TypeUtils.FlipJointType(
                                     TrackedJointType.JointKneeLeft, flipFeet), out var kneeV2))
                        {
                            tracker.Orientation = Support.FeetSoftwareOrientationV2(
                                footV2.Position, kneeV2.Position)
                                .Inversed(isBaseFlipped); // Also inverse if flipped (via an extension)
                        }
                    }

                    // Apply calibration-related flipped orientation fixes
                    if (isJointFlipped && tracker.OrientationTrackingOption
                        != JointRotationTrackingOption.FollowHmdRotation)
                    {
                        // Note: only in flip mode
                        tracker.Orientation = Support.FixFlippedOrientation(tracker.Orientation);
                        tracker.PreviousOrientation =
                            Support.FixFlippedOrientation(tracker.PreviousOrientation);
                    }
                }

                // Position channel
                if (positionBinding is { } position)
                {
                    // Flip applies only to joints read from the (flipped)
                    // primary device; other devices are never flipped
                    var isJointFlipped = isBaseFlipped && position.Wrapper == primaryWrapper &&
                                         position.Joint.Role != TrackedJointType.JointManual;

                    var joint = isJointFlipped
                        ? baseJoints.FirstOrDefault(x => x.Role == TypeUtils.FlippedJointTypeDictionary
                                .GetValueOrDefault(position.Joint.Role, position.Joint.Role),
                            position.Joint)
                        : position.Joint;

                    // Push raw positions and timestamps
                    tracker.Position = joint.Position;
                    tracker.TrackingState = joint.TrackingState;
                    tracker.PreviousPosition = joint.PreviousPosition;

                    tracker.PoseTimestamp = joint.PoseTimestampUs;
                    tracker.PreviousPoseTimestamp = joint.PreviousPoseTimestampUs;

                    // Optionally disable position filtering (on-demand)
                    tracker.NoPositionFilteringRequested = position.Wrapper.IsPositionFilterBlockingEnabled;

                    // Push raw physics (if valid)
                    if (position.Wrapper.IsPhysicsOverrideEnabled)
                    {
                        tracker.PoseVelocity = joint.Velocity;
                        tracker.PoseAcceleration = joint.Acceleration;
                        tracker.PoseAngularVelocity = joint.AngularVelocity;
                        tracker.PoseAngularAcceleration = joint.AngularAcceleration;

                        tracker.OverridePhysics = true;
                    }
                    else
                    {
                        // Else entirely disable physics
                        tracker.OverridePhysics = false;
                    }
                }
            }
        }
    }

    /// <summary> A resolved (device, joint) pair feeding one tracker channel </summary>
    private readonly record struct JointBinding(TrackingDevice Wrapper, TrackedJoint Joint);

    /// <summary>
    ///     Resolve an explicit joint source to its device and joint; null when
    ///     the source is null, or its device/joint isn't currently available.
    /// </summary>
    private static JointBinding? ResolveJointBinding(JointSourceRef source)
    {
        if (AppTracker.TryResolveSource(source, out var wrapper, out var jointIndex))
            return new JointBinding(wrapper, wrapper.TrackedJoints[jointIndex]);

        return null;
    }

    /// <summary> The base device's role-mapped joint of a tracker, when present </summary>
    private static JointBinding? TryGetBaseRoleJointBinding(
        TrackingDevice baseWrapper, TrackerType trackerRole)
    {
        var jointRole = TypeUtils.TrackerTypeJointDictionary.GetValueOrDefault(
            trackerRole, TrackedJointType.JointManual);
        if (jointRole == TrackedJointType.JointManual) return null;

        var joint = baseWrapper.TrackedJoints.FirstOrDefault(x => x.Role == jointRole);
        return joint is null ? null : new JointBinding(baseWrapper, joint);
    }

    protected override async Task OnFrameCompletedAsync(TrackingFrameSnapshot snapshot)
    {
        var settings = AppData.Settings;

        // If we're recording the tracking data, mark the loop time (every frame)
        Interfacing.ReplayManager.MarkLoopTime();

        // Relay Sender mode: the engine did not run; publish local device poses to connected receivers
        if (snapshot is null)
        {
            if (IsRelaySenderMode)
            {
                RelayManager.Instance.PublishSenderFrame(
                    UsedWrappers()
                        .Where(d => !string.Equals(d.Guid, RelayReceiverProvider.PluginGuid, StringComparison.OrdinalIgnoreCase))
                        .ToList());
            }
            return;
        }

        // Update endpoint tracker states right after any change (try 3 times)
        if (_lastTrackerStatesInitialized != Interfacing.AppTrackersInitialized &&
            Interfacing.AppTrackersSpawned && !Interfacing.ServiceEndpointFailure)
            for (var i = 0; i < 3; i++)
            {
                // Update status in server
                await AppPlugins.CurrentServiceEndpoint.SetTrackerStates(
                    settings.Trackers
                        .Where(tracker => tracker.IsActive)
                        .Select(tracker =>
                        {
                            var trackerBase = tracker.GetTrackerBase();
                            trackerBase.ConnectionState = Interfacing.AppTrackersInitialized;
                            return trackerBase;
                        }).ToList());

                // Update internal status
                _lastTrackerStatesInitialized = Interfacing.AppTrackersInitialized;
            }

        // Keep the AppTracker-side filters live for their accessor consumers.
        // Filters (and the dispatch) run only when initialized, and never
        // when everything is frozen (freeze-lower-body still updates them)
        if (Interfacing.AppTrackersInitialized &&
            (!Interfacing.IsTrackingFrozen || settings.FreezeLowerBodyOnly))
            foreach (var tracker in settings.Trackers.ToList())
                tracker.UpdateFilters();

        // Scan for trackers already added in the endpoint, if requested
        if (Interfacing.AlreadyAddedTrackersScanRequested)
        {
            // Mark the request as done
            Interfacing.AlreadyAddedTrackersScanRequested = false;

            // Run the worker (if applicable)
            if (settings.CheckForOverlappingTrackers &&
                Interfacing.AppTrackersSpawned && Interfacing.AppTrackersInitialized &&
                !Interfacing.ServiceEndpointFailure &&
                !Interfacing.IsAlreadyAddedTrackersScanRunning)
                Dispatcher.UIThread.Post(async void () =>
                {
                    Interfacing.IsAlreadyAddedTrackersScanRunning = true;
                    var wereChangesMade = false; // At least not yet

                    // Snapshot before awaiting / calling CheckSettings so mutating Trackers won't break enumeration.
                    // Pass canBeFromAmethyst: false so we only detect external overlapping trackers, never our own.
                    var overlappingTrackers = AppData.Settings.Trackers
                        .ToList()
                        .Where(tracker => tracker.IsActive)
                        .Where(tracker => AppPlugins.CurrentServiceEndpoint
                            .GetTrackerPose(TypeUtils.TrackerTypeSerialDictionary[tracker.Role], false) != null)
                        .ToList();

                    foreach (var tracker in overlappingTrackers)
                    {
                        // Make actual changes (self-updates)
                        tracker.IsActive = false;

                        // Try even 5 times (cause why not)
                        for (var i = 0; i < 5; i++)
                        {
                            var trackerBase = tracker.GetTrackerBase();
                            trackerBase.ConnectionState = false;

                            await AppPlugins.CurrentServiceEndpoint.SetTrackerStates([trackerBase]);
                            await Task.Delay(25);
                        }

                        // Check and save settings
                        AppData.Settings.CheckSettings();
                        AppData.Settings.SaveSettings();
                        wereChangesMade = true;
                    }

                    // Check if anything's changed
                    Interfacing.IsAlreadyAddedTrackersScanRunning = false;
                    if (!wereChangesMade) return;

                    Interfacing.ShowToast(
                        Interfacing.LocalizedJsonString(
                            "/SharedStrings/Toasts/TrackersAutoDisabled/Title"),
                        Interfacing.LocalizedJsonString(
                            "/SharedStrings/Toasts/TrackersAutoDisabled"),
                        true, "focus_trackers");

                    Interfacing.ShowServiceToast(
                        Interfacing.LocalizedJsonString(
                            "/SharedStrings/Toasts/TrackersAutoDisabled/Title"),
                        Interfacing.LocalizedJsonString(
                            "/SharedStrings/Toasts/TrackersAutoDisabled"));
                });
        }
    }

    protected override bool OnLoopCrashed(int crashCount, Exception e)
    {
        switch (crashCount)
        {
            case > 0 when e is TaskCanceledException:
                // It's probably the dispatch timeout, just don't care...
                return false;

            case > 3 and <= 7:
                // We've crashed the third time now. Something's off.. really...
                Logger.Fatal(new AggregateException(
                    "Server loop has already crashed 3 times. Checking the joint config..."));

                Dispatcher.UIThread.Post(() => { AppData.Settings.CheckSettings(); });
                return false; // Check the joint configuration and retry for now

            case > 7:
                // We've crashed the seventh time now. Something's off.. really...
                Logger.Fatal(new ApplicationException(
                    "Server loop has already crashed 7 times. Giving up..."));

                // Mark exiting as true
                Interfacing.IsExitingNow = true;

                // Mark trackers as inactive
                Interfacing.AppTrackersInitialized = false;

                // Wait a moment, then show the crash handler
                Task.Run(async () =>
                {
                    await Task.Delay(200);
                    Interfacing.Fail(Interfacing.LocalizedJsonString(
                        "/CrashHandler/Content/Crash/Panic"));
                });
                return true;
        }

        return false;
    }

    private static IEnumerable<TrackingDevice> UsedWrappers()
    {
        // The devices used this frame: every configured instance enabled
        // by the active profile, in configuration order
        return AppPlugins.ActiveDevices();
    }

    private static bool IsDeviceFlipped(TrackingFrameSnapshot snapshot, string deviceKey)
    {
        if (snapshot is null) return false; // Before the first engine frame

        foreach (var device in snapshot.Devices)
            if (string.Equals(device.DeviceKey, deviceKey, StringComparison.OrdinalIgnoreCase))
                return device.IsFlipped;

        return false;
    }

    private static bool TryGetJoint(
        IReadOnlyList<TrackedJoint> joints, TrackedJointType role,
        [NotNullWhen(true)] out TrackedJoint joint)
    {
        joint = joints.FirstOrDefault(candidate => candidate.Role == role);
        return joint is not null;
    }
}

/// <summary>
///     Projects the live settings store into a <see cref="TrackingEngineConfig" />
///     each frame. Spawn / failure / freeze gates mirror the
///     UpdateServerTrackers dispatch rules, expressed as builder IsActive
///     flags so the engine keeps running (flip hysteresis, raw mirror) even
///     while dispatch is suppressed.
/// </summary>
public static class TrackingRuntimeConfigBuilder
{
    private sealed record DeviceConfigurationInput(
        TrackingDevice Wrapper, ConfiguredDeviceRecord Record);

    public static TrackingEngineConfig Build(AppSettings settings)
    {
        // A record survives disconnects, but only currently resolvable
        // instances can enter the frame pipeline. Its profile membership
        // is evaluated independently for every device instance.
        var inputs = settings.GetActiveDevices()
            .Select(record => (record, wrapper: AppPlugins.GetDeviceByKeyOrGuid(record.DeviceKey)))
            .Where(entry => entry.wrapper is not null)
            .Select(entry => new DeviceConfigurationInput(entry.wrapper, entry.record))
            .ToList();

        // Include any read-only RawDevicesTap sources referenced by enabled handoff rules
        var profile = settings.ActiveProfile;
        var existingKeys = inputs.Select(i => i.Wrapper.DeviceKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in settings.HandoffRules.Where(r =>
                     r.Enabled && (profile is null || profile.EnabledHandoffTargetKeys.Count == 0 ||
                                   profile.EnabledHandoffTargetKeys.Contains(r.TargetKey))))
        {
            var rawKey = ResolveRawDeviceKey(rule.TargetKey);
            if (existingKeys.Contains(rawKey)) continue;
            var rawWrapper = AppPlugins.GetDeviceByKeyOrGuid(rawKey);
            if (rawWrapper is null) continue;

            existingKeys.Add(rawWrapper.DeviceKey);
            inputs.Add(new DeviceConfigurationInput(rawWrapper, new ConfiguredDeviceRecord
            {
                PluginId = rawWrapper.Guid,
                Serial = rawWrapper.Serial,
                HardwareSerial = rawWrapper.HardwareSerial
            }));
        }

        return Build(settings, inputs);
    }

    /// <summary>
    ///     Explicit-wrapper overload used by engine tests and isolated hosts:
    ///     the first wrapper acts as the primary (automatic binding source).
    ///     Existing per-instance records still take precedence.
    /// </summary>
    public static TrackingEngineConfig Build(
        AppSettings settings,
        TrackingDevice primaryWrapper,
        IReadOnlyCollection<TrackingDevice> additionalWrappers)
    {
        var inputs = additionalWrappers.Prepend(primaryWrapper)
            .Where(wrapper => wrapper is not null)
            .DistinctBy(wrapper => wrapper.DeviceKey)
            .Select((wrapper, index) => new DeviceConfigurationInput(
                wrapper, LegacyRecord(settings, wrapper, index == 0)))
            .ToList();
        return Build(settings, inputs);
    }

    private static TrackingEngineConfig Build(
        AppSettings settings, IReadOnlyList<DeviceConfigurationInput> inputs)
    {
        // UpdateServerTrackers dispatch gates
        var dispatchEnabled = Interfacing.AppTrackersSpawned &&
                              Interfacing.AppTrackersInitialized &&
                              !Interfacing.ServiceEndpointFailure;
        var frozen = Interfacing.IsTrackingFrozen;
        var frozenLowerOnly = frozen && settings.FreezeLowerBodyOnly;
        var frozenAll = frozen && !settings.FreezeLowerBodyOnly;
        var profile = settings.ActiveProfile;
        var primaryWrapper = inputs.FirstOrDefault()?.Wrapper;

        var devices = inputs.Select(input => BuildDeviceConfig(settings, inputs, input)).ToList();

        // Calibrations: per-DeviceKey records, defaulted for uncalibrated devices
        var calibrations = new Dictionary<string, CalibrationRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var input in inputs)
            calibrations[input.Wrapper.DeviceKey] = settings.Calibrations
                .GetValueOrDefault(input.Wrapper.DeviceKey) ?? new CalibrationRecord();

        // Trackers: retain disabled configurations in the engine so their
        // filters/anchors stay well-defined, but dispatch only profile members.
        var trackers = new List<EngineTrackerConfig>();
        foreach (var tracker in settings.Trackers)
        {
            var inProfile = profile is null || profile.EnabledTrackerSerials.Count == 0 ||
                            profile.EnabledTrackerSerials.Contains(tracker.Serial);
            var isActive = tracker.IsActive && inProfile && dispatchEnabled && !frozenAll;
            if (frozenLowerOnly)
            {
                var jointType = TypeUtils.TrackerTypeJointDictionary
                    .GetValueOrDefault(tracker.Role, TrackedJointType.JointManual);
                if ((int)jointType >= 16) isActive = false;
            }

            var fusion = BuildFusionConfig(tracker, primaryWrapper);
            trackers.Add(new EngineTrackerConfig
            {
                Role = tracker.Role,
                Serial = tracker.Serial,
                IsActive = isActive,

                OrientationTrackingOption = BuildOrientationOption(primaryWrapper, tracker),
                PositionFilterOption = tracker.PositionTrackingFilterOption,
                OrientationFilterOption = tracker.OrientationTrackingFilterOption,

                PositionOffset = tracker.PositionOffset,
                OrientationOffsetDegrees = tracker.OrientationOffset,

                Fusion = fusion,
                NativeFusionHandler = ResolveFusionHandler(fusion, inputs),
                Anchor = tracker.Anchor
            });
        }

        return new TrackingEngineConfig
        {
            Devices = devices,
            Trackers = trackers,
            HandoffRules = BuildHandoffRules(settings, profile),
            Calibrations = calibrations
        };
    }

    private static JointRotationTrackingOption BuildOrientationOption(
        TrackingDevice primaryWrapper, AppTracker tracker)
    {
        var option = tracker.OrientationTrackingOption;

        // Software-calculated rotations require primary device support and a
        // foot tracker; the raw mirror falls back to the device-inferred
        // orientation in that case
        if (option is JointRotationTrackingOption.SoftwareCalculatedRotation
                or JointRotationTrackingOption.SoftwareCalculatedRotationV2 &&
            (primaryWrapper?.IsAppOrientationSupported != true ||
             tracker.Role is not (TrackerType.TrackerLeftFoot or TrackerType.TrackerRightFoot)))
            return JointRotationTrackingOption.DeviceInferredRotation;

        return option;
    }

    private static JointFusionConfig BuildFusionConfig(
        AppTracker tracker, TrackingDevice primaryWrapper)
    {
        // User-configured multi-source fusion (Fusion Configurator): host
        // fusion models and per-joint native handlers take precedence over
        // the single-source derivation below
        if (tracker.Fusion is { } configuredFusion) return configuredFusion;

        // Explicit joint sources; a channel without one falls back to the
        // primary device's role-mapped joint (the engine's own fallback
        // binding, re-expressed per channel here)
        var positionSource = tracker.PositionSource;
        var orientationSource = tracker.OrientationSource;
        if (positionSource is null && orientationSource is null)
            return null; // Engine fallback: role-mapped primary binding

        var fallbackSource = TryBuildRoleSourceRef(primaryWrapper, tracker.Role);
        var positionRef = positionSource ?? fallbackSource;
        var orientationRef = orientationSource ?? fallbackSource;
        return new JointFusionConfig
        {
            Model = FusionModelType.Single,
            PositionSources = positionRef is null ? [] : [positionRef],
            OrientationSources = orientationRef is null ? [] : [orientationRef]
        };
    }

    /// <summary> The primary device's role-mapped joint of a tracker, as a source ref </summary>
    private static JointSourceRef TryBuildRoleSourceRef(TrackingDevice wrapper, TrackerType trackerRole)
    {
        if (wrapper is null) return null;

        var jointRole = TypeUtils.TrackerTypeJointDictionary.GetValueOrDefault(
            trackerRole, TrackedJointType.JointManual);
        if (jointRole == TrackedJointType.JointManual) return null;

        var joints = wrapper.TrackedJoints;
        var jointIndex = joints.FindIndex(joint => joint.Role == jointRole);
        if (jointIndex < 0) return null;

        return new JointSourceRef
        {
            PluginId = wrapper.Guid,
            Serial = wrapper.Serial,
            JointRole = jointRole
        };
    }

    /// <summary>
    ///     The record for a wrapper without one: used by the explicit-wrapper
    ///     overload (engine tests, isolated hosts). The first wrapper acts as
    ///     the primary and inherits the legacy global flip flags.
    /// </summary>
    private static ConfiguredDeviceRecord LegacyRecord(
        AppSettings settings, TrackingDevice wrapper, bool isPrimary)
    {
        var configured = settings.GetConfiguredDevice(wrapper.DeviceKey);
        if (configured is not null) return configured;

        var waistOrientationSource = settings.Trackers
            .FirstOrDefault(tracker => tracker.Role == TrackerType.TrackerWaist)
            ?.OrientationSource;
        return new ConfiguredDeviceRecord
        {
            PluginId = wrapper.Guid,
            Serial = wrapper.Serial,
            HardwareSerial = wrapper.HardwareSerial,
            FlipEnabled = isPrimary && settings.IsFlipEnabled,
            ExternalFlipEnabled = isPrimary && settings.IsFlipEnabled && settings.IsExternalFlipEnabled,
            ExternalFlipSourceDeviceKey = isPrimary && settings.IsExternalFlipEnabled
                ? waistOrientationSource?.DeviceKey
                : null
        };
    }

    private static EngineDeviceConfig BuildDeviceConfig(
        AppSettings settings,
        IReadOnlyList<DeviceConfigurationInput> inputs,
        DeviceConfigurationInput input)
    {
        var wrapper = input.Wrapper;
        var record = input.Record;
        var profile = settings.ActiveProfile;
        var deviceFusion = settings.DeviceFusions.FirstOrDefault(fusion =>
            fusion.Enabled &&
            string.Equals(fusion.TargetDeviceKey, wrapper.DeviceKey, StringComparison.OrdinalIgnoreCase) &&
            (profile is null || profile.EnabledDeviceFusionIds.Count == 0 ||
             profile.EnabledDeviceFusionIds.Contains(fusion.Id)));

        return new EngineDeviceConfig
        {
            DeviceKey = wrapper.DeviceKey,
            Device = wrapper.Device,
            Identity = wrapper.Identity,
            FlipEnabled = record.FlipEnabled,
            ExternalFlipEnabled = record.FlipEnabled && record.ExternalFlipEnabled,
            ExternalFlipSourceDeviceKey = record.FlipEnabled && record.ExternalFlipEnabled
                ? record.ExternalFlipSourceDeviceKey
                : null,
            DeviceFusionHandler = ResolveFusionHandler(
                deviceFusion?.NativeFusionPluginId, deviceFusion?.NativeFusionId, inputs),
            FusionSourceDeviceKeys = deviceFusion?.AttachedSourceDeviceKeys.ToList() ?? []
        };
    }

    private static IFusionHandler ResolveFusionHandler(
        JointFusionConfig fusion, IReadOnlyList<DeviceConfigurationInput> inputs) =>
        fusion is { Model: FusionModelType.PluginNative }
            ? ResolveFusionHandler(fusion.NativeFusionPluginId, fusion.NativeFusionId, inputs)
            : null;

    private static IFusionHandler ResolveFusionHandler(
        string pluginId, string fusionId, IReadOnlyList<DeviceConfigurationInput> inputs)
    {
        if (string.IsNullOrEmpty(pluginId) || string.IsNullOrEmpty(fusionId)) return null;

        // Prefer the actual instances in this config; registered read-only
        // sources are also considered for handoff/native-fusion providers.
        var candidates = inputs.Select(input => input.Wrapper)
            .Concat(AppPlugins.TrackingDevicesByKeys.Values)
            .Distinct();
        foreach (var wrapper in candidates)
        {
            if (!string.Equals(wrapper.Guid, pluginId, StringComparison.OrdinalIgnoreCase)) continue;
            var handler = wrapper.Device.FusionHandler ?? wrapper.Device as IFusionHandler;
            if (handler is not null &&
                string.Equals(handler.FusionId, fusionId, StringComparison.OrdinalIgnoreCase))
                return handler;
        }

        return null;
    }

    private static IReadOnlyList<EngineHandoffRule> BuildHandoffRules(
        AppSettings settings, TrackingProfile profile)
    {
        return settings.HandoffRules
            .Where(rule => rule.Enabled &&
                           (profile is null || profile.EnabledHandoffTargetKeys.Count == 0 ||
                            profile.EnabledHandoffTargetKeys.Contains(rule.TargetKey)))
            .Select(rule => new EngineHandoffRule
            {
                TargetKey = rule.TargetKey,
                Enabled = rule.Enabled,
                OverrideChannels = rule.OverrideChannels,
                RawDeviceKey = ResolveRawDeviceKey(rule.TargetKey),
                AuxiliarySource = rule.AuxiliarySource,
                AuxiliaryFusion = rule.AuxiliaryFusion,
                Timing = rule.Timing
            })
            .ToList();
    }

    private static string ResolveRawDeviceKey(string targetKey)
    {
        var candidates = AppPlugins.TrackingDevicesByKeys.Values
            .Where(wrapper => wrapper.IsReadOnlySource)
            .Distinct()
            .ToList();
        var targetInfo = (AppPlugins.CurrentServiceEndpoint.Service as IPoseInterceptSink)?
            .GetInterceptableDevices()
            .FirstOrDefault(info => string.Equals(
                info.TargetKey, targetKey, StringComparison.OrdinalIgnoreCase));

        var match = candidates.FirstOrDefault(wrapper =>
                        string.Equals(wrapper.DeviceKey, targetKey, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(wrapper.Serial, targetKey, StringComparison.OrdinalIgnoreCase) ||
                        (targetInfo is not null &&
                         (string.Equals(wrapper.Serial, targetInfo.Serial, StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(wrapper.HardwareSerial, targetInfo.Serial,
                              StringComparison.OrdinalIgnoreCase))));
        return match?.DeviceKey ?? targetKey;
    }

}

/// <summary>
///     Forwards the engine's endpoint calls to the currently selected service
///     endpoint, so switching endpoints doesn't need a runtime restart: the
///     endpoint is resolved live on every call.
/// </summary>
public sealed class AppServiceEndpointProxy : IServiceEndpoint
{
    private static IServiceEndpoint Current => AppPlugins.CurrentServiceEndpoint.Service;

    public object SettingsInterfaceRoot => Current.SettingsInterfaceRoot;

    public int ServiceStatus => Current.ServiceStatus;

    public string ServiceStatusString => Current.ServiceStatusString;

    public SortedSet<TrackerType> AdditionalSupportedTrackerTypes =>
        Current.AdditionalSupportedTrackerTypes;

    public bool IsRestartOnChangesNeeded => Current.IsRestartOnChangesNeeded;

    public InputActions ControllerInputActions
    {
        get => Current.ControllerInputActions;
        set => Current.ControllerInputActions = value;
    }

    public bool CanAutoStartAmethyst => Current.CanAutoStartAmethyst;

    public bool AutoStartAmethyst
    {
        get => Current.AutoStartAmethyst;
        set => Current.AutoStartAmethyst = value;
    }

    public bool AutoCloseAmethyst
    {
        get => Current.AutoCloseAmethyst;
        set => Current.AutoCloseAmethyst = value;
    }

    public bool IsAmethystVisible => Current.IsAmethystVisible;

    public string TrackingSystemName => Current.TrackingSystemName;

    public Uri ErrorDocsUri => Current.ErrorDocsUri;

    public Dictionary<TrackerType, SortedSet<IKeyInputAction>> SupportedInputActions =>
        Current.SupportedInputActions;

    public (Vector3 Position, Quaternion Orientation)? HeadsetPose => Current.HeadsetPose;

    public Task OnLoad() => Current.OnLoad();

    public void Heartbeat() => Current.Heartbeat();

    public Task Initialize() => Current.Initialize();

    public Task Shutdown() => Current.Shutdown();

    public void DisplayToast((string Title, string Text) message) => Current.DisplayToast(message);

    public bool? RequestServiceRestart(string reason, bool wantReply = false) =>
        Current.RequestServiceRestart(reason, wantReply);

    public TrackerBase GetTrackerPose(string contains, bool canBeFromAmethyst = true) =>
        Current.GetTrackerPose(contains, canBeFromAmethyst);

    public Task<IEnumerable<(TrackerBase Tracker, bool Success)>> SetTrackerStates(
        IEnumerable<TrackerBase> trackerBases, bool wantReply = true) =>
        Current.SetTrackerStates(trackerBases, wantReply);

    public Task<IEnumerable<(TrackerBase Tracker, bool Success)>> UpdateTrackerPoses(
        IEnumerable<TrackerBase> trackerBases, bool wantReply = true, CancellationToken? token = null) =>
        Current.UpdateTrackerPoses(trackerBases, wantReply, token);

    public Task<(int Status, string StatusMessage, long PingTime)> TestConnection() =>
        Current.TestConnection();

    public Task ProcessKeyInput(IKeyInputAction action, object data,
        TrackerType? receiver, CancellationToken? token = null) =>
        Current.ProcessKeyInput(action, data, receiver, token);
}

/// <summary>
///     Forwards pose-interception calls to the currently active service endpoint's
///     <see cref="IPoseInterceptSink" /> facet, if implemented, so switching endpoints
///     updates interception live without restarting the tracking runtime.
/// </summary>
public sealed class AppPoseInterceptSinkProxy : IPoseInterceptSink
{
    private static IPoseInterceptSink Current => AppPlugins.CurrentServiceEndpoint?.PoseInterceptSink;

    public bool IsInterceptAvailable => Current?.IsInterceptAvailable ?? false;

    public IReadOnlyList<InterceptableDeviceInfo> GetInterceptableDevices() =>
        Current?.GetInterceptableDevices() ?? [];

    public bool TryResolveRuntimeDeviceId(string targetKey, out uint runtimeDeviceId)
    {
        if (Current is { } sink)
            return sink.TryResolveRuntimeDeviceId(targetKey, out runtimeDeviceId);

        runtimeDeviceId = 0;
        return false;
    }

    public ITrackingDeviceProvider RawDevicesTap => Current?.RawDevicesTap;

    public Task<bool> SetInterceptEnabledAsync(uint runtimeDeviceId, bool enabled, CancellationToken ct = default) =>
        Current?.SetInterceptEnabledAsync(runtimeDeviceId, enabled, ct) ?? Task.FromResult(false);

    public void WritePoseOverrides(ReadOnlySpan<PoseOverrideCommand> commands) =>
        Current?.WritePoseOverrides(commands);
}

/// <summary>
///     Bridges the engine's DeviceKey-keyed replay override points onto the
///     GUID-keyed Interfacing.ReplayManager.
/// </summary>
public sealed class ReplayOverrideAdapter : IReplayOverrideSource
{
    public List<TrackedJoint> GetJointsOr(string deviceKey, List<TrackedJoint> fallback)
    {
        return Interfacing.ReplayManager.GetJointsOr(ResolveGuid(deviceKey), fallback);
    }

    public List<TrackerBase> GetTrackersOr(List<TrackerBase> fallback)
    {
        return Interfacing.ReplayManager.GetTrackersOr(fallback);
    }

    public bool GetTrackingStateOr(string deviceKey, bool fallback)
    {
        return Interfacing.ReplayManager.GetTrackingStateOr(ResolveGuid(deviceKey), fallback);
    }

    internal static string ResolveGuid(string deviceKey)
    {
        if (AppPlugins.TrackingDevicesByKeys.TryGetValue(deviceKey, out var wrapper))
            return wrapper.Guid;

        // Fallback: the device key is "PluginGuid::Serial"
        var separatorIndex = deviceKey.IndexOf("::", StringComparison.Ordinal);
        return separatorIndex > 0 ? deviceKey[..separatorIndex] : deviceKey;
    }
}
