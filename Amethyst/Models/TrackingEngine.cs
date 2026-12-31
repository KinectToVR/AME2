
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Utils;

namespace Amethyst.Models;

/// <summary>
///     Replay playback override points. Implemented by
///     the shell around the existing ReplayManager: GetJointsOr replaces a
///     device's joint snapshot while a recording plays, GetTrackersOr
///     replaces the dispatched tracker poses, GetTrackingStateOr overrides
///     the per-device tracking state. Only the key mapping (DeviceKey -&gt;
///     plugin GUID) is the shell's concern.
/// </summary>
public interface IReplayOverrideSource
{
    List<TrackedJoint> GetJointsOr(string deviceKey, List<TrackedJoint> fallback);
    List<TrackerBase> GetTrackersOr(List<TrackerBase> fallback);
    bool GetTrackingStateOr(string deviceKey, bool fallback);
}

/// <summary>
///     One device participating in the tracking pipeline, as configured by the
///     shell: the lifecycle-registered ITrackingDevice plus its per-device
///     settings (flip) and its optional device-level native fusion.
///     When <see cref="DeviceFusionHandler" /> is set, its source devices
///     must already be attached by the host; the engine only orders and
///     invokes it.
/// </summary>
public sealed record EngineDeviceConfig
{
    public required string DeviceKey { get; init; }

    public required ITrackingDevice Device { get; init; }

    /// <summary> Optional full device identity for IFusionSourceContext; synthesized from DeviceKey if null </summary>
    public DeviceIdentity Identity { get; init; }

    public bool FlipEnabled { get; init; }
    public bool ExternalFlipEnabled { get; init; }
    public string ExternalFlipSourceDeviceKey { get; init; }

    /// <summary> DeviceFullSkeleton fusion handler driving this device's skeleton </summary>
    public IFusionHandler DeviceFusionHandler { get; init; }

    /// <summary> Attached fusion sources; ordered before this device (Kahn) </summary>
    public IReadOnlyList<string> FusionSourceDeviceKeys { get; init; } = [];
}

/// <summary>
///     One virtual FBT tracker, as configured by the shell: everything the
///     engine needs per frame, distilled from AppTracker + the fusion
///     records. Filter and offset options keep their original meanings.
/// </summary>
public sealed record EngineTrackerConfig
{
    public required TrackerType Role { get; init; }
    public required string Serial { get; init; }
    public bool IsActive { get; init; }

    public JointRotationTrackingOption OrientationTrackingOption { get; init; } =
        JointRotationTrackingOption.DeviceInferredRotation;

    public JointPositionTrackingOption PositionFilterOption { get; init; } =
        JointPositionTrackingOption.PositionTrackingFilterLerp;

    public RotationTrackingFilterOption OrientationFilterOption { get; init; } =
        RotationTrackingFilterOption.OrientationTrackingFilterSlerpSlow;

    /// <summary> Manual position offset [m], added after anchors </summary>
    public Vector3 PositionOffset { get; init; }

    /// <summary> Manual orientation offset [deg], yaw-pitch-roll </summary>
    public Vector3 OrientationOffsetDegrees { get; init; }

    /// <summary> Per-joint fusion sources; null = raw single-source binding </summary>
    public JointFusionConfig Fusion { get; init; }

    /// <summary> Resolved PluginNative handler (Fusion.Model == PluginNative) </summary>
    public IFusionHandler NativeFusionHandler { get; init; }

    /// <summary> Relative anchor configuration; null or None = no anchor </summary>
    public RelativeAnchorConfig Anchor { get; init; }
}

/// <summary>
///     One enabled handoff rule, as consumed by the engine. The pre-hook raw
///     device is referenced by its engine-side cache key; the auxiliary pose
///     comes from a JointSourceRef or a full fusion config.
/// </summary>
public sealed record EngineHandoffRule
{
    /// <summary> Stable external key, e.g. "openvr::role::LeftController" </summary>
    public required string TargetKey { get; init; }

    public bool Enabled { get; init; } = true;

    public PoseOverrideChannels OverrideChannels { get; init; } =
        PoseOverrideChannels.Position | PoseOverrideChannels.Velocity | PoseOverrideChannels.Validity;

    /// <summary> Cache key of the pre-hook raw device backing this target </summary>
    public required string RawDeviceKey { get; init; }

    public JointSourceRef AuxiliarySource { get; init; }
    public JointFusionConfig AuxiliaryFusion { get; init; }
    public TrackingHandoffConfig Timing { get; init; } = new();

    /// <summary>
    ///     Optional per-frame raw status mapping. When null, the engine
    ///     derives it from the raw sample confidences: Running_OK with a
    ///     valid position, or Fallback_RotationOnly when only orientation
    ///     is confident.
    /// </summary>
    public Func<JointSample, (int Result, bool PoseValid)> RawStatusMapper { get; init; }
}

/// <summary>
///     The immutable tracking pipeline configuration, swapped atomically by
///     the shell on every settings change. The engine never mutates it.
/// </summary>
public sealed record TrackingEngineConfig
{
    public IReadOnlyList<EngineDeviceConfig> Devices { get; init; } = [];
    public IReadOnlyList<EngineTrackerConfig> Trackers { get; init; } = [];
    public IReadOnlyList<EngineHandoffRule> HandoffRules { get; init; } = [];

    /// <summary> DeviceKey -&gt; calibration transform, per settings Calibrations </summary>
    public IReadOnlyDictionary<string, CalibrationRecord> Calibrations { get; init; }
        = new Dictionary<string, CalibrationRecord>(StringComparer.OrdinalIgnoreCase);
}

/// <summary> Per-device diagnostics of one processed frame </summary>
public sealed record DeviceFrameStats(
    string DeviceKey,
    float EstimatedFps,
    bool IsFlipped,
    int JointCount);

/// <summary> Per-tracker raw vs output poses of one processed frame </summary>
public sealed record TrackerFramePose(
    TrackerType Role,
    string Serial,
    TrackedJointState TrackingState,
    Vector3 RawPosition,
    Quaternion RawOrientation,
    Vector3 OutputPosition,
    Quaternion OutputOrientation);

/// <summary>
///     The immutable per-frame snapshot published for the UI.
///     Never locked for: the UI reads it via
///     <see cref="TrackingEngine.CurrentSnapshot" /> while the tracking
///     thread publishes the next one.
/// </summary>
public sealed record TrackingFrameSnapshot(
    long FrameTimestampUs,
    float DeltaTimeSeconds,
    IReadOnlyList<DeviceFrameStats> Devices,
    IReadOnlyList<TrackerFramePose> Trackers,
    IReadOnlyList<HandoffFrameDiagnostics> Handoffs);

/// <summary>
///     The six-stage lock-free tracking pipeline. One frame:
///     device snapshot &amp; ordering, per-device calibration &amp; flip,
///     multi-model fusion + handoff, relative anchors, real-dt filters,
///     physics + replay override + endpoint dispatch + UI snapshot. The
///     engine itself owns no threads: the shell drives ProcessFrameAsync
///     from a dedicated tracking loop.
/// </summary>
public sealed class TrackingEngine
{
    private static readonly double TicksToMicroseconds = 1_000_000.0 / Stopwatch.Frequency;

    /// <summary> Weighted-blend jitter penalty (stability = 1 / (1 + k * jitterRms)) </summary>
    private const float BlendJitterK = 5.0f;

    /// <summary> Complementary yaw correction speed cap [rad/s] (10 deg/s) </summary>
    private const float MaxComplementaryYawRadPerSecond = 10f * MathF.PI / 180f;

    /// <summary> Flip hysteresis threshold: cos(65 deg) </summary>
    private const float FlipThresholdDot = 0.4226182f;

    private static readonly Quaternion FlipYaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI);

    private readonly IServiceEndpoint _endpoint;
    private readonly IPoseInterceptSink _interceptSink;
    private readonly IReplayOverrideSource _replayOverride;

    private volatile TrackingEngineConfig _config;
    private TrackingFrameSnapshot _publishedSnapshot;

    private IReadOnlyList<EngineDeviceConfig> _orderedDevices = [];
    private IReadOnlyList<EngineTrackerConfig> _orderedTrackers = [];
    private readonly Dictionary<TrackerType, TrackerRuntime> _trackerRuntimes = new();
    private readonly Dictionary<string, JointFusionEvaluator> _auxiliaryFusionEvaluators = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<TrackerType, (Vector3 Position, Quaternion Orientation)> _anchorPoseCache = new();

    // Previous-frame state used across stages (external flip source, anchors)
    private readonly Dictionary<string, Quaternion> _lastDeviceOrientation = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _lastDeviceFlipState = new(StringComparer.OrdinalIgnoreCase);

    private long _lastFrameTimestampUs;
    private readonly Dictionary<string, float> _deviceUpdateIntervalEma = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _deviceLastTimestampUs = new(StringComparer.OrdinalIgnoreCase);

    // Live per-device source contexts and currently attached (handler -> {sourceKey -> sourceDevice}) pairs
    private readonly Dictionary<string, EngineFusionSourceContext> _fusionSourceContexts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<IFusionHandler, Dictionary<string, ITrackingDevice>> _attachedFusionSources =
        new(ReferenceEqualityComparer.Instance);

    public TrackingEngine(
        IServiceEndpoint endpoint,
        IPoseInterceptSink interceptSink = null,
        IReplayOverrideSource replayOverride = null)
    {
        _endpoint = endpoint;
        _interceptSink = interceptSink;
        _replayOverride = replayOverride;
    }

    /// <summary> Handoff rules state machine; rules are pushed in by ApplyConfig </summary>
    public TrackingHandoffManager Handoffs { get; } = new();

    /// <summary> The latest immutable frame snapshot, or null before the first frame </summary>
    public TrackingFrameSnapshot CurrentSnapshot => Volatile.Read(ref _publishedSnapshot);

    /// <summary>
    ///     Swap the active configuration. Recomputes topological orderings
    ///     (fusion sources before targets, anchor parents before children)
    ///     and resets all per-tracker filter / fusion state.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     The configuration contains a cycle (rejected at config mutation time)
    /// </exception>
    public void ApplyConfig(TrackingEngineConfig config)
    {
        if (!TryOrderDevices(config.Devices, out var orderedDevices))
            throw new InvalidOperationException(
                "Device fusion configuration contains a cycle; rejecting the config");

        if (!TryOrderTrackers(config.Trackers, out var orderedTrackers))
            throw new InvalidOperationException(
                "Relative anchor configuration contains a cycle; rejecting the config");

        _orderedDevices = orderedDevices;
        _orderedTrackers = orderedTrackers;

        // Rebuild per-tracker runtime state (filters, fusion, motion)
        _trackerRuntimes.Clear();
        _auxiliaryFusionEvaluators.Clear();
        foreach (var tracker in orderedTrackers)
            _trackerRuntimes[tracker.Role] = new TrackerRuntime(tracker);

        // Push the handoff rules into the state machine
        Handoffs.ApplyRules(config.HandoffRules
            .Where(rule => rule.Enabled)
            .Select(rule => new HandoffTargetRule(rule.TargetKey, rule.OverrideChannels, rule.Timing))
            .ToList());

        // Reconcile native fusion source attachments (AttachSource / DetachSource)
        SyncFusionAttachments(orderedDevices, orderedTrackers);

        // Publish the new config; the next frame runs on it
        _config = config;
    }

    private void SyncFusionAttachments(
        IReadOnlyList<EngineDeviceConfig> devices,
        IReadOnlyList<EngineTrackerConfig> trackers)
    {
        var devicesByKey = new Dictionary<string, EngineDeviceConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in devices)
        {
            devicesByKey[device.DeviceKey] = device;
            if (!_fusionSourceContexts.ContainsKey(device.DeviceKey))
                _fusionSourceContexts[device.DeviceKey] =
                    new EngineFusionSourceContext(ResolveDeviceIdentity(device));
        }

        // Remove stale source contexts for devices no longer in config
        foreach (var staleKey in _fusionSourceContexts.Keys.Where(k => !devicesByKey.ContainsKey(k)).ToList())
            _fusionSourceContexts.Remove(staleKey);

        // Collect desired (handler -> { sourceKey -> EngineDeviceConfig })
        var desired = new Dictionary<IFusionHandler, Dictionary<string, EngineDeviceConfig>>(
            ReferenceEqualityComparer.Instance);

        void AddDesired(IFusionHandler handler, string sourceKey)
        {
            if (handler is null || string.IsNullOrEmpty(sourceKey)) return;
            if (!devicesByKey.TryGetValue(sourceKey, out var sourceConfig)) return;

            if (!desired.TryGetValue(handler, out var map))
            {
                map = new Dictionary<string, EngineDeviceConfig>(StringComparer.OrdinalIgnoreCase);
                desired[handler] = map;
            }

            map[sourceKey] = sourceConfig;
        }

        foreach (var device in devices)
        {
            if (device.DeviceFusionHandler is not { } handler) continue;
            foreach (var sourceKey in device.FusionSourceDeviceKeys)
                AddDesired(handler, sourceKey);
        }

        foreach (var tracker in trackers)
        {
            if (tracker.Fusion is not { Model: FusionModelType.PluginNative } fusion ||
                tracker.NativeFusionHandler is not { } handler) continue;

            foreach (var source in fusion.PositionSources)
                AddDesired(handler, source.DeviceKey);
            foreach (var source in fusion.OrientationSources)
                AddDesired(handler, source.DeviceKey);
        }

        // Detach sources that are no longer desired
        foreach (var (handler, currentSources) in _attachedFusionSources.ToList())
        {
            desired.TryGetValue(handler, out var targetSources);
            foreach (var (sourceKey, sourceDevice) in currentSources.ToList())
            {
                if (targetSources is not null &&
                    targetSources.TryGetValue(sourceKey, out var targetConfig) &&
                    ReferenceEquals(targetConfig.Device, sourceDevice))
                    continue;

                try
                {
                    handler.DetachSource(sourceDevice);
                }
                catch (Exception e)
                {
                    Logger.Error($"Detaching fusion source \"{sourceKey}\" from \"{handler.FusionId}\" failed: {e.Message}");
                }

                currentSources.Remove(sourceKey);
            }

            if (currentSources.Count == 0)
                _attachedFusionSources.Remove(handler);
        }

        // Attach newly desired sources
        foreach (var (handler, targetSources) in desired)
        {
            if (!_attachedFusionSources.TryGetValue(handler, out var currentSources))
            {
                currentSources = new Dictionary<string, ITrackingDevice>(StringComparer.OrdinalIgnoreCase);
                _attachedFusionSources[handler] = currentSources;
            }

            foreach (var (sourceKey, sourceConfig) in targetSources)
            {
                if (currentSources.TryGetValue(sourceKey, out var existingDevice) &&
                    ReferenceEquals(existingDevice, sourceConfig.Device))
                    continue;

                var context = _fusionSourceContexts[sourceKey];
                try
                {
                    handler.AttachSource(sourceConfig.Device, context);
                    currentSources[sourceKey] = sourceConfig.Device;
                }
                catch (Exception e)
                {
                    Logger.Error($"Attaching fusion source \"{sourceKey}\" to \"{handler.FusionId}\" failed: {e.Message}");
                }
            }
        }
    }

    private static DeviceIdentity ResolveDeviceIdentity(EngineDeviceConfig config)
    {
        if (config.Identity is not null) return config.Identity;

        var sep = config.DeviceKey.IndexOf("::", StringComparison.Ordinal);
        var pluginId = sep >= 0 ? config.DeviceKey[..sep] : config.DeviceKey;
        var serial = sep >= 0 ? config.DeviceKey[(sep + 2)..] : config.Device.Serial;
        return new DeviceIdentity(pluginId, serial, config.Device.HardwareSerial, null, null);
    }

    /// <summary>
    ///     Patch one tracker's manual offsets in place, preserving all filter /
    ///     fusion state (offset changes are filter-smoothed instead
    ///     of snapping). Structural changes must go through <see cref="ApplyConfig" />
    ///     instead. Call from the thread that drives <see cref="ProcessFrameAsync" />
    ///     (the tracking loop reads <c>_orderedTrackers</c> without synchronization).
    ///     Returns false when the role is not configured.
    /// </summary>
    public bool TryUpdateTrackerOffsets(
        TrackerType role, Vector3 positionOffset, Vector3 orientationOffsetDegrees)
    {
        for (var i = 0; i < _orderedTrackers.Count; i++)
        {
            if (_orderedTrackers[i].Role != role) continue;

            // Copy-on-write: the next frame reads the patched record; per-tracker
            // runtimes keep their filter state, so the change passes through
            var patchedTrackers = new EngineTrackerConfig[_orderedTrackers.Count];
            for (var j = 0; j < patchedTrackers.Length; j++)
                patchedTrackers[j] = _orderedTrackers[j];
            patchedTrackers[i] = _orderedTrackers[i] with
            {
                PositionOffset = positionOffset,
                OrientationOffsetDegrees = orientationOffsetDegrees
            };
            _orderedTrackers = patchedTrackers;
            return true;
        }

        return false;
    }

    /// <summary>
    ///     Swap the per-device calibration records in place, preserving all
    ///     filter / fusion state (recalibrating a device never
    ///     snapped its tracker poses). Structurally, this is not a config
    ///     change: <see cref="ApplyConfig" /> stays untouched. Call from the
    ///     thread that drives <see cref="ProcessFrameAsync" />.
    /// </summary>
    public void UpdateCalibrations(IReadOnlyDictionary<string, CalibrationRecord> calibrations)
    {
        var config = _config;
        if (config is null) return;
        _config = config with { Calibrations = calibrations };
    }

    /// <summary>
    ///     Topologically order devices: device fusion sources before their
    ///     targets. Kahn's algorithm; false on a cycle.
    ///     Exposed so config mutation and UI pickers can reject cycles.
    /// </summary>
    public static bool TryOrderDevices(
        IReadOnlyList<EngineDeviceConfig> devices, out IReadOnlyList<EngineDeviceConfig> orderedDevices)
    {
        var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var adjacency = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var device in devices)
        {
            inDegree.TryAdd(device.DeviceKey, 0);
            adjacency.TryAdd(device.DeviceKey, []);
        }

        foreach (var device in devices)
        foreach (var sourceKey in device.FusionSourceDeviceKeys)
        {
            if (!inDegree.ContainsKey(sourceKey)) continue; // Unknown source: no edge
            if (string.Equals(sourceKey, device.DeviceKey, StringComparison.OrdinalIgnoreCase)) continue;

            if (!adjacency[sourceKey].Contains(device.DeviceKey))
                adjacency[sourceKey].Add(device.DeviceKey);
            inDegree[device.DeviceKey]++;
        }

        return TryKahn(devices, device => device.DeviceKey, inDegree, adjacency, out orderedDevices);
    }

    /// <summary>
    ///     Topologically order trackers: anchor parent roles before children.
    ///     Kahn's algorithm; false on a cycle.
    /// </summary>
    public static bool TryOrderTrackers(
        IReadOnlyList<EngineTrackerConfig> trackers, out IReadOnlyList<EngineTrackerConfig> orderedTrackers)
    {
        var inDegree = new Dictionary<TrackerType, int>();
        var adjacency = new Dictionary<TrackerType, List<TrackerType>>();

        foreach (var tracker in trackers)
        {
            inDegree.TryAdd(tracker.Role, 0);
            adjacency.TryAdd(tracker.Role, []);
        }

        foreach (var tracker in trackers)
        {
            var anchor = tracker.Anchor;
            if (anchor is null || anchor.TargetKind != AnchorTargetKind.TrackerRole ||
                anchor.TargetTrackerRole is not { } parentRole)
                continue;

            if (!inDegree.ContainsKey(parentRole)) continue; // Unknown parent: no edge
            if (parentRole == tracker.Role) continue;

            if (!adjacency[parentRole].Contains(tracker.Role))
                adjacency[parentRole].Add(tracker.Role);
            inDegree[tracker.Role]++;
        }

        return TryKahn(trackers, tracker => tracker.Role, inDegree, adjacency, out orderedTrackers);
    }

    private static bool TryKahn<T, TKey>(
        IReadOnlyList<T> items,
        Func<T, TKey> keyOf,
        Dictionary<TKey, int> inDegree,
        Dictionary<TKey, List<TKey>> adjacency,
        out IReadOnlyList<T> ordered) where TKey : notnull
    {
        var result = new List<T>(items.Count);
        var emitted = new HashSet<TKey>();

        // Deterministic: among the ready items, keep the original config order
        while (result.Count < items.Count)
        {
            var ready = items
                .Where(item => !emitted.Contains(keyOf(item)) && inDegree[keyOf(item)] == 0)
                .ToList();

            if (ready.Count == 0)
            {
                ordered = [];
                return false; // Cycle
            }

            foreach (var item in ready)
            {
                result.Add(item);
                emitted.Add(keyOf(item));

                if (adjacency.TryGetValue(keyOf(item), out var dependents))
                    foreach (var dependent in dependents)
                        inDegree[dependent]--;
            }
        }

        ordered = result;
        return true;
    }

    /// <summary>
    ///     Process one frame of the whole pipeline (Stage 1 through 6).
    ///     <paramref name="deltaSecondsOverride" /> fixes the frame delta for
    ///     deterministic stepping (tests, replay playback); null measures
    ///     the real elapsed time.
    /// </summary>
    public async Task ProcessFrameAsync(
        CancellationToken token = default, float? deltaSecondsOverride = null)
    {
        var config = _config;
        if (config is null) return;

        // Frame timing: monotonic, clamped to the sane filtering range
        var frameTimestampUs = (long)(Stopwatch.GetTimestamp() * TicksToMicroseconds);
        var deltaSeconds = deltaSecondsOverride ?? (_lastFrameTimestampUs > 0
            ? (frameTimestampUs - _lastFrameTimestampUs) / 1_000_000f
            : 1f / 90f);
        _lastFrameTimestampUs = frameTimestampUs;
        deltaSeconds = TrackingMath.ClampDt(deltaSeconds);

        var hmdPose = _endpoint.HeadsetPose;

        // Stage 1 + 2: device snapshots, flip, and calibration (device order)
        var frames = new Dictionary<string, DeviceFrame>(StringComparer.OrdinalIgnoreCase);
        var anyFlipChanged = false;
        foreach (var deviceConfig in _orderedDevices)
        {
            var frame = SnapshotDevice(deviceConfig, frameTimestampUs);
            frames[deviceConfig.DeviceKey] = frame;
            ApplyFlipAndCalibration(frame, config, hmdPose, ref anyFlipChanged);
        }

        // Flip transitions are positional discontinuities: reset all filters
        if (anyFlipChanged)
            foreach (var runtime in _trackerRuntimes.Values)
                runtime.ResetFilters();

        // Stage 3A: device-level native fusion in topological order
        foreach (var deviceConfig in _orderedDevices)
        {
            if (deviceConfig.DeviceFusionHandler is not { } handler) continue;
            if (!frames.TryGetValue(deviceConfig.DeviceKey, out var frame)) continue;

            try
            {
                handler.OnFusionUpdate(new FusionUpdateArgs
                {
                    DeltaTimeSeconds = deltaSeconds,
                    FrameTimestampUs = frameTimestampUs,
                    TargetJoint = null,
                    HmdPose = hmdPose
                });

                // The handler wrote fused joints into the target device's
                // live skeleton: refresh the raw and playspace snapshots
                // from it, then re-apply the calibration transform
                frame.SourceJoints = frame.Device.TrackedJoints.ToList();
                RebuildFrameSamples(frame);
                ApplyCalibration(frame, config);
            }
            catch (Exception e)
            {
                Logger.Error($"Device fusion of \"{deviceConfig.DeviceKey}\" failed: {e.Message}");
            }
        }

        // Stage 3B + 4 + 5: per-tracker fusion, anchors, filters (anchor order)
        var trackerPoses = new Dictionary<TrackerType, (Vector3 Position, Quaternion Orientation)>();
        var trackerBases = new List<TrackerBase>();
        var trackerFramePoses = new List<TrackerFramePose>();

        foreach (var trackerConfig in _orderedTrackers)
        {
            if (!trackerConfig.IsActive) continue;
            if (!_trackerRuntimes.TryGetValue(trackerConfig.Role, out var runtime)) continue;

            var composed = ProcessTracker(
                trackerConfig, runtime, frames, config, trackerPoses,
                hmdPose, deltaSeconds, frameTimestampUs);

            // Cache the composed pose for anchored children (this frame)
            trackerPoses[trackerConfig.Role] = (composed.OutputPosition, composed.OutputOrientation);
            _anchorPoseCache[trackerConfig.Role] = (composed.OutputPosition, composed.OutputOrientation);

            trackerFramePoses.Add(new TrackerFramePose(
                trackerConfig.Role, trackerConfig.Serial, composed.TrackingState,
                composed.RawPosition, composed.RawOrientation,
                composed.OutputPosition, composed.OutputOrientation));

            trackerBases.Add(new TrackerBase
            {
                Serial = trackerConfig.Serial,
                Role = trackerConfig.Role,
                ConnectionState = true,
                TrackingState = composed.TrackingState,
                Position = composed.OutputPosition,
                Orientation = composed.OutputOrientation,
                Velocity = composed.Velocity,
                Acceleration = composed.Acceleration,
                AngularVelocity = composed.AngularVelocity,
                AngularAcceleration = composed.AngularAcceleration
            });
        }

        // Stage 3C: handoff rules against the device frame cache
        var handoffCommands = new List<PoseOverrideCommand>();
        foreach (var rule in config.HandoffRules.Where(candidate => candidate.Enabled))
        {
            if (_interceptSink is null || !_interceptSink.IsInterceptAvailable) break;
            if (!_interceptSink.TryResolveRuntimeDeviceId(rule.TargetKey, out var runtimeDeviceId)) continue;
            if (!frames.TryGetValue(rule.RawDeviceKey, out var rawFrame) ||
                rawFrame.PlayspaceSamples.Length == 0) continue;

            var rawSample = rawFrame.PlayspaceSamples[0]; // Raw tap: one pose per target
            var rawStatus = rule.RawStatusMapper?.Invoke(rawSample) ?? DefaultRawStatus(rawSample);

            var auxiliary = ResolveAuxiliaryPose(rule, frames, deltaSeconds);

            var command = Handoffs.Evaluate(rule.TargetKey, runtimeDeviceId, new HandoffFrameInput
            {
                RawSample = rawSample,
                RawTrackingResult = rawStatus.Result,
                RawPoseValid = rawStatus.PoseValid,
                AuxiliarySample = auxiliary,
                DeltaTimeSeconds = deltaSeconds
            });

            if (command is not null) handoffCommands.Add(command.Value);
        }

        // Stage 6: replay override, endpoint dispatch, handoff injection
        try
        {
            _endpoint.Heartbeat();

            var dispatchList = _replayOverride?.GetTrackersOr(trackerBases) ?? trackerBases;
            if (dispatchList.Count > 0)
                await _endpoint.UpdateTrackerPoses(dispatchList, false, token);
        }
        catch (Exception e)
        {
            Logger.Error($"Endpoint dispatch failed: {e.Message}");
        }

        if (handoffCommands.Count > 0 && _interceptSink is not null)
        {
            try
            {
                _interceptSink.WritePoseOverrides(CollectionsMarshal.AsSpan(handoffCommands));
            }
            catch (Exception e)
            {
                Logger.Error($"Pose override injection failed: {e.Message}");
            }
        }

        // Publish the immutable UI snapshot
        var deviceStats = frames.Values.Select(frame => new DeviceFrameStats(
                frame.Config.DeviceKey,
                frame.EstimatedFps,
                frame.IsFlipped,
                frame.PlayspaceSamples.Length))
            .ToList();

        Volatile.Write(ref _publishedSnapshot, new TrackingFrameSnapshot(
            frameTimestampUs, deltaSeconds, deviceStats, trackerFramePoses, Handoffs.GetDiagnostics()));
    }

    private static (int Result, bool PoseValid) DefaultRawStatus(JointSample rawSample)
    {
        var positionValid = rawSample.PositionConfidence >= 0.5f;
        return positionValid
            ? (RawTrackingResult.RunningOk, true)
            : (RawTrackingResult.FallbackRotationOnly, false);
    }

    /// <summary> Stage 1: poll the device and copy its joints into the frame cache </summary>
    private DeviceFrame SnapshotDevice(EngineDeviceConfig deviceConfig, long frameTimestampUs)
    {
        var device = deviceConfig.Device;

        try
        {
            if (!device.IsSelfUpdateEnabled) device.Update();
        }
        catch (Exception e)
        {
            Logger.Error($"Update of \"{deviceConfig.DeviceKey}\" failed: {e.Message}");
        }

        var joints = device.TrackedJoints.ToList();
        joints = _replayOverride?.GetJointsOr(deviceConfig.DeviceKey, joints) ?? joints;

        var frame = new DeviceFrame
        {
            Config = deviceConfig,
            Device = device,
            SourceJoints = joints
        };
        RebuildFrameSamples(frame);

        // Per-device FPS estimate from the joints' monotonic timestamps
        var newestTimestamp = frame.RawSamples.Length > 0
            ? frame.RawSamples.Max(sample => sample.TimestampUs)
            : 0L;

        if (newestTimestamp > 0 &&
            _deviceLastTimestampUs.TryGetValue(deviceConfig.DeviceKey, out var lastTimestamp) &&
            newestTimestamp > lastTimestamp)
        {
            var interval = (newestTimestamp - lastTimestamp) / 1_000_000f;
            _deviceUpdateIntervalEma.TryGetValue(deviceConfig.DeviceKey, out var ema);
            ema = ema <= 0f ? interval : ema + (interval - ema) * 0.1f;
            _deviceUpdateIntervalEma[deviceConfig.DeviceKey] = ema;
        }

        if (newestTimestamp > 0) _deviceLastTimestampUs[deviceConfig.DeviceKey] = newestTimestamp;
        _deviceUpdateIntervalEma.TryGetValue(deviceConfig.DeviceKey, out var intervalEma);
        frame.EstimatedFps = intervalEma > 0f ? 1f / intervalEma : 0f;

        return frame;
    }

    private static void RebuildFrameSamples(DeviceFrame frame)
    {
        var rawSamples = new JointSample[frame.SourceJoints.Count];
        for (var i = 0; i < frame.SourceJoints.Count; i++)
        {
            var joint = frame.SourceJoints[i];
            rawSamples[i] = new JointSample
            {
                JointRole = joint.Role,
                Position = joint.Position,
                Orientation = joint.Orientation,
                PositionConfidence = joint.PositionConfidence,
                OrientationConfidence = joint.OrientationConfidence,
                TrackingState = joint.TrackingState,
                TimestampUs = joint.PoseTimestampUs
            };
        }

        frame.RawSamples = rawSamples;
        frame.PlayspaceSamples = new JointSample[rawSamples.Length];
    }

    /// <summary> Stage 2: flip state, then the per-device calibration transform </summary>
    private void ApplyFlipAndCalibration(
        DeviceFrame frame, TrackingEngineConfig config,
        (Vector3 Position, Quaternion Orientation)? hmdPose, ref bool anyFlipChanged)
    {
        var deviceConfig = frame.Config;
        var device = frame.Device;

        // Calibration transform (settings Calibrations, keyed by DeviceKey)
        config.Calibrations.TryGetValue(deviceConfig.DeviceKey, out var calibration);
        var rotation = calibration?.Rotation ?? Quaternion.Identity;
        var translation = calibration?.Translation ?? Vector3.Zero;
        var origin = calibration?.Origin ?? Vector3.Zero;

        // Flip state: user-enabled and hardware-supported only
        var flipEligible = deviceConfig.FlipEnabled && device.IsFlipSupported;

        // Facing reference: the external source's calibrated orientation, or the HMD
        Quaternion facing;
        if (flipEligible && deviceConfig.ExternalFlipEnabled &&
            !string.IsNullOrEmpty(deviceConfig.ExternalFlipSourceDeviceKey) &&
            _lastDeviceOrientation.TryGetValue(deviceConfig.ExternalFlipSourceDeviceKey, out var external))
        {
            facing = external;
        }
        else if (hmdPose is not null)
        {
            facing = hmdPose.Value.Orientation;
        }
        else
        {
            facing = Quaternion.Identity; // No reference available: don't flip
        }

        var isFlipped = _lastDeviceFlipState.GetValueOrDefault(deviceConfig.DeviceKey, false);
        if (flipEligible)
        {
            var dotFacing = Support.OrientationDot(facing, rotation);
            if (MathF.Abs(dotFacing) >= FlipThresholdDot) isFlipped = dotFacing < 0f;
        }
        else
        {
            isFlipped = false;
        }

        _lastDeviceFlipState.TryGetValue(deviceConfig.DeviceKey, out var wasFlipped);
        if (wasFlipped != isFlipped) anyFlipChanged = true;
        _lastDeviceFlipState[deviceConfig.DeviceKey] = isFlipped;
        frame.IsFlipped = isFlipped;

        ApplyCalibration(frame, config);
    }

    /// <summary>
    ///     Stage 2 core: transform raw samples into playspace
    ///     (p' = R * (p - origin) + origin + translation, q' = normalize(R * q)),
    ///     mirroring left/right joints and rotating them by 180 deg when flipped.
    /// </summary>
    private void ApplyCalibration(DeviceFrame frame, TrackingEngineConfig config)
    {
        var deviceConfig = frame.Config;
        config.Calibrations.TryGetValue(deviceConfig.DeviceKey, out var calibration);
        var rotation = calibration?.Rotation ?? Quaternion.Identity;
        var translation = calibration?.Translation ?? Vector3.Zero;
        var origin = calibration?.Origin ?? Vector3.Zero;

        for (var i = 0; i < frame.RawSamples.Length; i++)
        {
            var raw = frame.RawSamples[i];

            JointSample sample;
            if (frame.IsFlipped)
            {
                // Mirror the joint role and rotate the pose by 180 deg yaw
                var mirroredRole = TypeUtils.FlippedJointTypeDictionary.TryGetValue(
                    raw.JointRole, out var flipped) ? flipped : raw.JointRole;

                sample = new JointSample
                {
                    JointRole = mirroredRole,
                    Position = Vector3.Transform(raw.Position - origin, FlipYaw) + origin,
                    Orientation = Quaternion.Normalize(FlipYaw * raw.Orientation),
                    PositionConfidence = raw.PositionConfidence,
                    OrientationConfidence = raw.OrientationConfidence,
                    TrackingState = raw.TrackingState,
                    TimestampUs = raw.TimestampUs
                };
            }
            else
            {
                sample = raw;
            }

            // Calibration transform into playspace:
            // p' = R * (p - origin) + origin + translation, q' = normalize(R * q)
            frame.PlayspaceSamples[i] = new JointSample
            {
                JointRole = sample.JointRole,
                Position = Vector3.Transform(sample.Position - origin, rotation) + origin + translation,
                Orientation = Quaternion.Normalize(rotation * sample.Orientation),
                PositionConfidence = sample.PositionConfidence,
                OrientationConfidence = sample.OrientationConfidence,
                TrackingState = sample.TrackingState,
                TimestampUs = sample.TimestampUs
            };
        }

        // Cache the calibrated primary orientation for external flip sources
        if (frame.PlayspaceSamples.Length > 0)
            _lastDeviceOrientation[deviceConfig.DeviceKey] = frame.PlayspaceSamples[0].Orientation;

        // Publish tear-free snapshot to IFusionSourceContext for downstream native fusion handlers
        if (_fusionSourceContexts.TryGetValue(deviceConfig.DeviceKey, out var sourceContext))
        {
            var latestTs = frame.PlayspaceSamples.Length > 0
                ? frame.PlayspaceSamples.Max(s => s.TimestampUs)
                : _lastFrameTimestampUs;

            sourceContext.UpdateSnapshot(
                frame.PlayspaceSamples,
                new DeviceCalibrationTransform
                {
                    Rotation = rotation,
                    Translation = translation,
                    Origin = origin,
                    IsFlipped = frame.IsFlipped,
                    IsCalibrated = calibration is not null
                },
                latestTs);
        }
    }

    private JointSample? ResolveAuxiliaryPose(
        EngineHandoffRule rule, IReadOnlyDictionary<string, DeviceFrame> frames, float deltaSeconds)
    {
        if (rule.AuxiliaryFusion is { } fusion)
        {
            // One evaluator per target: crossfade / yaw-correction state
            // must persist across frames
            if (!_auxiliaryFusionEvaluators.TryGetValue(rule.TargetKey, out var evaluator))
            {
                evaluator = new JointFusionEvaluator();
                _auxiliaryFusionEvaluators[rule.TargetKey] = evaluator;
            }

            var positionSources = ResolveSources(fusion.PositionSources, frames);
            var orientationSources = ResolveSources(fusion.OrientationSources, frames);
            var fused = evaluator.Evaluate(fusion, positionSources, orientationSources, deltaSeconds);
            if (fused.TrackingState == TrackedJointState.StateNotTracked) return null;

            return new JointSample
            {
                Position = fused.Position,
                Orientation = fused.Orientation,
                PositionConfidence = fused.PrimaryPositionSource?.Sample.PositionConfidence ?? 0f,
                OrientationConfidence = fused.PrimaryOrientationSource?.Sample.OrientationConfidence ?? 0f,
                TrackingState = fused.TrackingState,
                TimestampUs = fused.PrimaryPositionSource?.Sample.TimestampUs ?? 0
            };
        }

        if (rule.AuxiliarySource is { } auxiliary)
        {
            var sources = ResolveSources([auxiliary], frames);
            return sources.Count > 0 ? sources[0].Sample : null;
        }

        return null;
    }

    /// <summary> Build a JointSourceRef from a "PluginId::Serial" device key </summary>
    private static JointSourceRef TryBuildFallbackSource(string deviceKey, TrackedJointType jointRole)
    {
        var separatorIndex = deviceKey.IndexOf("::", StringComparison.Ordinal);
        if (separatorIndex < 0) return null;

        return new JointSourceRef
        {
            PluginId = deviceKey[..separatorIndex],
            Serial = deviceKey[(separatorIndex + 2)..],
            JointRole = jointRole
        };
    }

    private static List<ResolvedSource> ResolveSources(
        IReadOnlyList<JointSourceRef> references, IReadOnlyDictionary<string, DeviceFrame> frames)
    {
        var resolved = new List<ResolvedSource>(references.Count);
        foreach (var reference in references)
        {
            if (!frames.TryGetValue(reference.DeviceKey, out var frame)) continue;

            var index = -1;
            if (reference.JointRole == TrackedJointType.JointManual &&
                reference.ManualJointIndex is { } manualIndex &&
                manualIndex >= 0 && manualIndex < frame.RawSamples.Length)
            {
                index = manualIndex;
            }
            else
            {
                for (var i = 0; i < frame.PlayspaceSamples.Length; i++)
                    if (frame.PlayspaceSamples[i].JointRole == reference.JointRole)
                    {
                        index = i;
                        break;
                    }
            }

            if (index < 0) continue;

            resolved.Add(new ResolvedSource(
                reference, frame.PlayspaceSamples[index],
                frame.Device, frame.SourceJoints.Count > index ? frame.SourceJoints[index] : null));
        }

        return resolved;
    }

    /// <summary> Stages 3B + 4 + 5 + 6 for one tracker </summary>
    private ComposedTrackerPose ProcessTracker(
        EngineTrackerConfig tracker, TrackerRuntime runtime,
        IReadOnlyDictionary<string, DeviceFrame> frames, TrackingEngineConfig config,
        IReadOnlyDictionary<TrackerType, (Vector3 Position, Quaternion Orientation)> trackerPoses,
        (Vector3 Position, Quaternion Orientation)? hmdPose,
        float deltaSeconds, long frameTimestampUs)
    {
        JointFusionConfig fusion;
        if (tracker.Fusion is { } configuredFusion)
        {
            fusion = configuredFusion;
        }
        else
        {
            // No explicit fusion config: bind the tracker's role-mapped joint
            // of the first (base) device as a single source
            var jointRole = TypeUtils.TrackerTypeJointDictionary.GetValueOrDefault(
                tracker.Role, TrackedJointType.JointManual);
            var fallbackSource = _orderedDevices.Count > 0
                ? TryBuildFallbackSource(_orderedDevices[0].DeviceKey, jointRole)
                : null;

            fusion = fallbackSource is not null
                ? new JointFusionConfig
                {
                    PositionSources = [fallbackSource],
                    OrientationSources = [fallbackSource]
                }
                : new JointFusionConfig();
        }

        var positionSources = ResolveSources(fusion.PositionSources, frames);
        var orientationSources = ResolveSources(fusion.OrientationSources, frames);

        // Stage 3B: fusion (or the native handler)
        FusedJointSample fused;
        if (fusion.Model == FusionModelType.PluginNative && tracker.NativeFusionHandler is { } handler)
        {
            var jointRole = TypeUtils.TrackerTypeJointDictionary.GetValueOrDefault(
                tracker.Role, TrackedJointType.JointManual);

            try
            {
                handler.OnFusionUpdate(new FusionUpdateArgs
                {
                    DeltaTimeSeconds = deltaSeconds,
                    FrameTimestampUs = frameTimestampUs,
                    TargetJoint = jointRole,
                    HmdPose = hmdPose
                });

                if (handler.TryEvaluateJoint(jointRole, out var fusedSample))
                {
                    fused = new FusedJointSample
                    {
                        Position = fusedSample.Position,
                        Orientation = fusedSample.Orientation,
                        TrackingState = fusedSample.TrackingState,
                        PrimaryPositionSource = positionSources.Count > 0 ? positionSources[0] : null,
                        PrimaryOrientationSource = orientationSources.Count > 0 ? orientationSources[0] : null
                    };
                }
                else
                {
                    fused = NotTracked(positionSources, orientationSources);
                }
            }
            catch (Exception e)
            {
                Logger.Error($"Native fusion of tracker \"{tracker.Serial}\" failed: {e.Message}");
                fused = NotTracked(positionSources, orientationSources);
            }
        }
        else
        {
            fused = runtime.Fusion.Evaluate(fusion, positionSources, orientationSources, deltaSeconds);
        }

        // Stage 4: orientation tracking option
        var orientation = tracker.OrientationTrackingOption switch
        {
            JointRotationTrackingOption.SoftwareCalculatedRotation =>
                SoftwareFootOrientation(tracker, fused, frames),

            JointRotationTrackingOption.SoftwareCalculatedRotationV2 =>
                SoftwareFootOrientationV2(tracker, fused, frames),

            JointRotationTrackingOption.FollowHmdRotation =>
                hmdPose is not null
                    ? Quaternion.CreateFromYawPitchRoll(
                        Support.QuaternionYaw(hmdPose.Value.Orientation), 0f, 0f)
                    : Quaternion.Identity,

            JointRotationTrackingOption.DisableJointRotation => Quaternion.Identity,

            _ => fused.Orientation
        };

        var position = fused.Position;

        // Stage 4: relative anchor
        if (tracker.Anchor is { TargetKind: not AnchorTargetKind.None } anchor)
        {
            var anchorPose = ResolveAnchorPose(anchor, frames, trackerPoses, hmdPose);
            if (anchorPose is not null)
            {
                var (anchorPosition, anchorOrientation) = anchorPose.Value;

                var frameRotation = anchor.FrameMode switch
                {
                    AnchorFrameMode.PositionOnly => Quaternion.Identity,
                    AnchorFrameMode.FullTransform => anchorOrientation,
                    _ => Quaternion.CreateFromAxisAngle(Vector3.UnitY,
                        Support.QuaternionYaw(anchorOrientation)) // YawOnly
                };

                position = anchor.PositionBehavior switch
                {
                    AnchorPositionBehavior.ReplacePosition =>
                        anchorPosition + Vector3.Transform(anchor.LocalOffset, frameRotation),

                    _ => anchorPosition +
                         Vector3.Transform(position + anchor.LocalOffset, frameRotation)
                };

                // The anchor frame doesn't rotate the tracker's own orientation;
                // LocalRotationOffset remains available as a user trim
                orientation = anchor.LocalRotationOffset * orientation;
            }
        }

        // Manual user offsets
        position += tracker.PositionOffset;
        orientation = Quaternion.CreateFromYawPitchRoll(
            tracker.OrientationOffsetDegrees.Y * MathF.PI / 180f,
            tracker.OrientationOffsetDegrees.X * MathF.PI / 180f,
            tracker.OrientationOffsetDegrees.Z * MathF.PI / 180f) * orientation;

        var rawPosition = position;
        var rawOrientation = orientation;

        // Stage 5: real-dt filters. Devices may block position filtering.
        var primaryDevice = fused.PrimaryPositionSource?.SourceDevice;
        var positionFilterBlocked = primaryDevice?.IsPositionFilterBlockingEnabled ?? false;

        var outputPosition = positionFilterBlocked
            ? position
            : runtime.ApplyPositionFilter(position, tracker.PositionFilterOption, deltaSeconds);
        var outputOrientation = runtime.ApplyOrientationFilter(
            orientation, tracker.OrientationFilterOption, deltaSeconds);

        // Stage 6: physics derivatives (or the source device's own)
        Vector3 velocity, acceleration, angularVelocity, angularAcceleration;
        if (primaryDevice is { IsPhysicsOverrideEnabled: true } &&
            fused.PrimaryPositionSource?.SourceJoint is { } sourceJoint)
        {
            velocity = sourceJoint.Velocity;
            acceleration = sourceJoint.Acceleration;
            angularVelocity = sourceJoint.AngularVelocity;
            angularAcceleration = sourceJoint.AngularAcceleration;
        }
        else
        {
            runtime.Motion.Update(outputPosition, outputOrientation, deltaSeconds);
            velocity = runtime.Motion.Velocity;
            acceleration = runtime.Motion.Acceleration;
            angularVelocity = runtime.Motion.AngularVelocity;
            angularAcceleration = runtime.Motion.AngularAcceleration;
        }

        return new ComposedTrackerPose
        {
            TrackingState = fused.TrackingState,
            RawPosition = rawPosition,
            RawOrientation = rawOrientation,
            OutputPosition = outputPosition,
            OutputOrientation = outputOrientation,
            Velocity = velocity,
            Acceleration = acceleration,
            AngularVelocity = angularVelocity,
            AngularAcceleration = angularAcceleration
        };
    }

    private static FusedJointSample NotTracked(
        IReadOnlyList<ResolvedSource> positionSources, IReadOnlyList<ResolvedSource> orientationSources)
    {
        // Keep the last output pose moving through the filters; mark not tracked
        var position = positionSources.Count > 0 ? positionSources[0].Sample.Position : Vector3.Zero;
        var orientation = orientationSources.Count > 0
            ? orientationSources[0].Sample.Orientation
            : Quaternion.Identity;

        return new FusedJointSample
        {
            Position = position,
            Orientation = orientation,
            TrackingState = TrackedJointState.StateNotTracked,
            PrimaryPositionSource = positionSources.Count > 0 ? positionSources[0] : null,
            PrimaryOrientationSource = orientationSources.Count > 0 ? orientationSources[0] : null
        };
    }

    /// <summary> Stage 4: software-calculated foot rotation from the position source's playspace </summary>
    private static Quaternion SoftwareFootOrientation(
        EngineTrackerConfig tracker, FusedJointSample fused,
        IReadOnlyDictionary<string, DeviceFrame> frames)
    {
        var source = fused.PrimaryPositionSource;
        if (source is null) return fused.Orientation;

        if (!frames.TryGetValue(source.Reference.DeviceKey, out var frame)) return fused.Orientation;

        var isLeft = tracker.Role != TrackerType.TrackerRightFoot; // left by default
        var foot = SampleByRole(frame, isLeft ? TrackedJointType.JointFootLeft : TrackedJointType.JointFootRight);
        var footTip = SampleByRole(frame, isLeft ? TrackedJointType.JointFootTipLeft : TrackedJointType.JointFootTipRight);
        var knee = SampleByRole(frame, isLeft ? TrackedJointType.JointKneeLeft : TrackedJointType.JointKneeRight);

        if (foot is null || footTip is null || knee is null) return fused.Orientation;

        try
        {
            return Support.FeetSoftwareOrientation(foot.Value.Position, footTip.Value.Position, knee.Value.Position);
        }
        catch (Exception)
        {
            return fused.Orientation;
        }
    }

    /// <summary> Stage 4: V2 software foot rotation (ankle + knee only) </summary>
    private static Quaternion SoftwareFootOrientationV2(
        EngineTrackerConfig tracker, FusedJointSample fused,
        IReadOnlyDictionary<string, DeviceFrame> frames)
    {
        var source = fused.PrimaryPositionSource;
        if (source is null) return fused.Orientation;

        if (!frames.TryGetValue(source.Reference.DeviceKey, out var frame)) return fused.Orientation;

        var isLeft = tracker.Role != TrackerType.TrackerRightFoot;
        var foot = SampleByRole(frame, isLeft ? TrackedJointType.JointFootLeft : TrackedJointType.JointFootRight);
        var knee = SampleByRole(frame, isLeft ? TrackedJointType.JointKneeLeft : TrackedJointType.JointKneeRight);

        if (foot is null || knee is null) return fused.Orientation;

        try
        {
            return Support.FeetSoftwareOrientationV2(foot.Value.Position, knee.Value.Position);
        }
        catch (Exception)
        {
            return fused.Orientation;
        }
    }

    private static JointSample? SampleByRole(DeviceFrame frame, TrackedJointType role)
    {
        foreach (var sample in frame.PlayspaceSamples)
            if (sample.JointRole == role)
                return sample;

        return null;
    }

    private (Vector3 Position, Quaternion Orientation)? ResolveAnchorPose(
        RelativeAnchorConfig anchor,
        IReadOnlyDictionary<string, DeviceFrame> frames,
        IReadOnlyDictionary<TrackerType, (Vector3 Position, Quaternion Orientation)> trackerPoses,
        (Vector3 Position, Quaternion Orientation)? hmdPose)
    {
        switch (anchor.TargetKind)
        {
            case AnchorTargetKind.Hmd:
                return hmdPose;

            case AnchorTargetKind.LeftController:
            case AnchorTargetKind.RightController:
            {
                var role = anchor.TargetKind == AnchorTargetKind.LeftController
                    ? TrackerType.TrackerLeftHand
                    : TrackerType.TrackerRightHand;

                var serial = TypeUtils.TrackerTypeSerialDictionary.GetValueOrDefault(role, "");
                if (string.IsNullOrEmpty(serial)) return null;

                try
                {
                    var trackerBase = _endpoint.GetTrackerPose(serial, false);
                    if (trackerBase is null) return null;
                    return (trackerBase.Position, trackerBase.Orientation);
                }
                catch (Exception)
                {
                    return null;
                }
            }

            case AnchorTargetKind.TrackerRole:
            {
                if (anchor.TargetTrackerRole is not { } parentRole) return null;

                // This frame's evaluated pose when already computed,
                // else the previous frame's cached pose
                if (trackerPoses.TryGetValue(parentRole, out var pose)) return pose;
                if (_anchorPoseCache.TryGetValue(parentRole, out var cached)) return cached;
                return null;
            }

            case AnchorTargetKind.DeviceJoint:
            {
                var targetKey = anchor.TargetDeviceKey;
                if (string.IsNullOrEmpty(targetKey)) return null;

                // 1. Active device in the current engine frame (calibrated playspace pose)
                if (!frames.TryGetValue(targetKey, out var deviceFrame))
                {
                    deviceFrame = frames.Values.FirstOrDefault(f =>
                        string.Equals(f.Device.Serial, targetKey, StringComparison.OrdinalIgnoreCase) ||
                        f.Config.DeviceKey.EndsWith($"::{targetKey}", StringComparison.OrdinalIgnoreCase));
                }

                if (deviceFrame is not null && deviceFrame.PlayspaceSamples.Length > 0)
                {
                    if (anchor.TargetJointRole is { } role)
                    {
                        var sample = SampleByRole(deviceFrame, role);
                        if (sample is not null)
                            return (sample.Value.Position, sample.Value.Orientation);
                    }

                    var first = deviceFrame.PlayspaceSamples[0];
                    return (first.Position, first.Orientation);
                }

                // 2. RawDevicesTap external OpenVR devices (HMD, controllers, generic trackers)
                var rawTapDevices = _interceptSink?.RawDevicesTap?.Devices;
                if (rawTapDevices is not null)
                {
                    ITrackingDevice matchedRaw = null;
                    foreach (var rawDevice in rawTapDevices)
                    {
                        if (string.Equals(rawDevice.Serial, targetKey, StringComparison.OrdinalIgnoreCase) ||
                            targetKey.EndsWith($"::{rawDevice.Serial}", StringComparison.OrdinalIgnoreCase))
                        {
                            matchedRaw = rawDevice;
                            break;
                        }
                    }

                    if (matchedRaw is not null && matchedRaw.TrackedJoints.Count > 0)
                    {
                        TrackedJoint matchedJoint = null;
                        if (anchor.TargetJointRole is { } role)
                            matchedJoint = matchedRaw.TrackedJoints.FirstOrDefault(j => j.Role == role);

                        matchedJoint ??= matchedRaw.TrackedJoints[0];
                        return (matchedJoint.Position, matchedJoint.Orientation);
                    }
                }

                return null;
            }

            default:
                return null;
        }
    }

    private sealed class DeviceFrame
    {
        public required EngineDeviceConfig Config { get; init; }
        public required ITrackingDevice Device { get; init; }

        public required List<TrackedJoint> SourceJoints { get; set; }
        public JointSample[] RawSamples { get; set; } = [];
        public JointSample[] PlayspaceSamples { get; set; } = [];

        public bool IsFlipped { get; set; }
        public float EstimatedFps { get; set; }
    }

    /// <summary>
    ///     Lock-free, tear-free IFusionSourceContext backed by an immutable
    ///     per-frame snapshot swapped via Volatile.Write/Read.
    /// </summary>
    private sealed class EngineFusionSourceContext(DeviceIdentity identity) : IFusionSourceContext
    {
        private sealed record Snapshot(
            JointSample[] Samples,
            DeviceCalibrationTransform Calibration,
            long LastUpdateTimestampUs);

        private Snapshot _snapshot = new([], new DeviceCalibrationTransform(), 0);

        public DeviceIdentity Identity { get; } = identity;

        public DeviceCalibrationTransform Calibration => Volatile.Read(ref _snapshot).Calibration;

        public long LastUpdateTimestampUs => Volatile.Read(ref _snapshot).LastUpdateTimestampUs;

        public int CopyLatestJoints(Span<JointSample> destination)
        {
            var samples = Volatile.Read(ref _snapshot).Samples;
            var count = Math.Min(samples.Length, destination.Length);
            if (count > 0) samples.AsSpan(0, count).CopyTo(destination);
            return count;
        }

        public void UpdateSnapshot(
            JointSample[] playspaceSamples,
            DeviceCalibrationTransform calibration,
            long lastUpdateTimestampUs)
        {
            var copy = playspaceSamples.Length == 0 ? [] : (JointSample[])playspaceSamples.Clone();
            Volatile.Write(ref _snapshot, new Snapshot(copy, calibration, lastUpdateTimestampUs));
        }
    }

    private sealed record ResolvedSource(
        JointSourceRef Reference,
        JointSample Sample,
        ITrackingDevice SourceDevice,
        TrackedJoint SourceJoint);

    private readonly struct FusedJointSample
    {
        public Vector3 Position { get; init; }
        public Quaternion Orientation { get; init; }
        public TrackedJointState TrackingState { get; init; }
        public ResolvedSource PrimaryPositionSource { get; init; }
        public ResolvedSource PrimaryOrientationSource { get; init; }
    }

    private sealed record ComposedTrackerPose
    {
        public required TrackedJointState TrackingState { get; init; }
        public required Vector3 RawPosition { get; init; }
        public required Quaternion RawOrientation { get; init; }
        public required Vector3 OutputPosition { get; init; }
        public required Quaternion OutputOrientation { get; init; }
        public required Vector3 Velocity { get; init; }
        public required Vector3 Acceleration { get; init; }
        public required Vector3 AngularVelocity { get; init; }
        public required Vector3 AngularAcceleration { get; init; }
    }

    /// <summary> Per-tracker stateful filter / fusion / motion runtime </summary>
    private sealed class TrackerRuntime
    {
        private readonly RealDtOneEuroFilterVector3 _euroFilter = new();
        private readonly RealDtLowPassFilter _lowPassFilter = new();
        private Vector3 _lerpPosition;
        private bool _hasLerpPosition;
        private Quaternion _slerpOrientation = Quaternion.Identity;
        private Quaternion _slerpSlowOrientation = Quaternion.Identity;
        private bool _hasSlerpOrientation;
        private bool _hasSlerpSlowOrientation;

        public TrackerRuntime(EngineTrackerConfig tracker)
        {
            Fusion = new JointFusionEvaluator();
            Motion = new MotionIntegrator();
        }

        public JointFusionEvaluator Fusion { get; }
        public MotionIntegrator Motion { get; }

        public void ResetFilters()
        {
            _euroFilter.Reset();
            _lowPassFilter.Reset();
            _hasLerpPosition = false;
            _hasSlerpOrientation = false;
            _hasSlerpSlowOrientation = false;
            _slerpOrientation = Quaternion.Identity;
            _slerpSlowOrientation = Quaternion.Identity;
            Motion.Reset();
        }

        public Vector3 ApplyPositionFilter(
            Vector3 position, JointPositionTrackingOption option, float deltaSeconds)
        {
            switch (option)
            {
                case JointPositionTrackingOption.PositionTrackingFilterLerp:
                    _lerpPosition = _hasLerpPosition
                        ? TrackingMath.LerpExp(_lerpPosition, position, deltaSeconds, TrackingMath.LerpTauSeconds)
                        : position;
                    _hasLerpPosition = true;
                    return _lerpPosition;

                case JointPositionTrackingOption.PositionTrackingFilterLowpass:
                    return _lowPassFilter.Filter(position, deltaSeconds);

                case JointPositionTrackingOption.PositionTrackingFilterKalman:
                    return _euroFilter.Filter(position, deltaSeconds);

                case JointPositionTrackingOption.PositionTrackingFilterPrediction:
                    // One-frame lookahead along the finite-difference velocity
                    _lerpPosition = _hasLerpPosition
                        ? TrackingMath.LerpExp(_lerpPosition, position, deltaSeconds, TrackingMath.LerpTauSeconds)
                        : position;
                    _hasLerpPosition = true;
                    return _lerpPosition + Motion.Velocity * deltaSeconds;

                default: // NoPositionTrackingFilter
                    return position;
            }
        }

        public Quaternion ApplyOrientationFilter(
            Quaternion orientation, RotationTrackingFilterOption option, float deltaSeconds)
        {
            switch (option)
            {
                case RotationTrackingFilterOption.OrientationTrackingFilterSlerp:
                    if (!_hasSlerpOrientation)
                    {
                        // First sample passes through; the blend starts from it
                        _slerpOrientation = orientation;
                        _hasSlerpOrientation = true;
                    }
                    else
                    {
                        _slerpOrientation = TrackingMath.SlerpExp(
                            _slerpOrientation, orientation, deltaSeconds, TrackingMath.SlerpTauSeconds);
                    }

                    return _slerpOrientation;

                case RotationTrackingFilterOption.OrientationTrackingFilterSlerpSlow:
                    if (!_hasSlerpSlowOrientation)
                    {
                        _slerpSlowOrientation = orientation;
                        _hasSlerpSlowOrientation = true;
                    }
                    else
                    {
                        _slerpSlowOrientation = TrackingMath.SlerpExp(
                            _slerpSlowOrientation, orientation, deltaSeconds, TrackingMath.SlerpSlowTauSeconds);
                    }

                    return _slerpSlowOrientation;

                default: // NoOrientationTrackingFilter
                    return orientation;
            }
        }
    }

    /// <summary> Stage 3B: the four host fusion models over resolved sources </summary>
    private sealed class JointFusionEvaluator
    {
        // Priority-fallback crossfade state (per channel): the last fused
        // output is the crossfade source when the active source switches
        private int _lastPositionSourceIndex = -1;
        private int _lastOrientationSourceIndex = -1;
        private Vector3 _lastPositionOutput;
        private Quaternion _lastOrientationOutput = Quaternion.Identity;
        private Vector3? _positionCrossfadeFrom;
        private Quaternion? _orientationCrossfadeFrom;
        private float _positionCrossfadeElapsed;
        private float _orientationCrossfadeElapsed;

        // Weighted-blend jitter tracking, per source key
        private readonly Dictionary<string, float> _jitterRms = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Vector3> _lastBlendPosition = new(StringComparer.OrdinalIgnoreCase);

        // Complementary slow yaw correction
        private float _complementaryYawOffset;

        public FusedJointSample Evaluate(
            JointFusionConfig config,
            IReadOnlyList<ResolvedSource> positionSources,
            IReadOnlyList<ResolvedSource> orientationSources,
            float deltaSeconds)
        {
            if (positionSources.Count == 0 && orientationSources.Count == 0)
                return NotTracked(positionSources, orientationSources);

            return config.Model switch
            {
                FusionModelType.Single => EvaluateSingle(config, positionSources, orientationSources),
                FusionModelType.HostPriorityFallback =>
                    EvaluatePriorityFallback(config, positionSources, orientationSources, deltaSeconds),
                FusionModelType.HostWeightedBlend =>
                    EvaluateWeightedBlend(config, positionSources, orientationSources),
                FusionModelType.HostComplementary =>
                    EvaluateComplementary(config, positionSources, orientationSources, deltaSeconds),
                _ => EvaluateSingle(config, positionSources, orientationSources)
            };
        }

        private static FusedJointSample NotTracked(
            IReadOnlyList<ResolvedSource> positionSources, IReadOnlyList<ResolvedSource> orientationSources)
        {
            return new FusedJointSample
            {
                Position = positionSources.Count > 0 ? positionSources[0].Sample.Position : Vector3.Zero,
                Orientation = orientationSources.Count > 0
                    ? orientationSources[0].Sample.Orientation
                    : Quaternion.Identity,
                TrackingState = TrackedJointState.StateNotTracked,
                PrimaryPositionSource = positionSources.Count > 0 ? positionSources[0] : null,
                PrimaryOrientationSource = orientationSources.Count > 0 ? orientationSources[0] : null
            };
        }

        private static FusedJointSample EvaluateSingle(
            JointFusionConfig config,
            IReadOnlyList<ResolvedSource> positionSources,
            IReadOnlyList<ResolvedSource> orientationSources)
        {
            var position = positionSources.Count > 0 ? positionSources[0].Sample.Position : Vector3.Zero;
            var orientation = orientationSources.Count > 0
                ? orientationSources[0].Sample.Orientation
                : Quaternion.Identity;

            var trackingState = CombineStates(
                positionSources.Count > 0 ? positionSources[0].Sample.TrackingState : TrackedJointState.StateNotTracked,
                orientationSources.Count > 0 ? orientationSources[0].Sample.TrackingState : TrackedJointState.StateNotTracked);

            return new FusedJointSample
            {
                Position = position,
                Orientation = orientation,
                TrackingState = trackingState,
                PrimaryPositionSource = positionSources.Count > 0 ? positionSources[0] : null,
                PrimaryOrientationSource = orientationSources.Count > 0 ? orientationSources[0] : null
            };
        }

        private FusedJointSample EvaluatePriorityFallback(
            JointFusionConfig config,
            IReadOnlyList<ResolvedSource> positionSources,
            IReadOnlyList<ResolvedSource> orientationSources,
            float deltaSeconds)
        {
            var positionIndex = PickPrioritySource(positionSources, config.ConfidenceThreshold, true);
            var orientationIndex = PickPrioritySource(orientationSources, config.ConfidenceThreshold, false);

            // Position channel: crossfade from the previous fused output on a source switch
            var position = Vector3.Zero;
            ResolvedSource primaryPosition = null;
            if (positionIndex >= 0)
            {
                var target = positionSources[positionIndex].Sample.Position;

                if (_positionCrossfadeFrom is null &&
                    _lastPositionSourceIndex >= 0 && positionIndex != _lastPositionSourceIndex)
                {
                    _positionCrossfadeFrom = _lastPositionOutput;
                    _positionCrossfadeElapsed = 0f;
                }

                if (_positionCrossfadeFrom is { } fadeFrom)
                {
                    _positionCrossfadeElapsed += deltaSeconds;
                    var alpha = CrossfadeAlpha(_positionCrossfadeElapsed, config.CrossfadeDurationSeconds);
                    position = Vector3.Lerp(fadeFrom, target, alpha);
                    if (alpha >= 1f) _positionCrossfadeFrom = null;
                }
                else
                {
                    position = target;
                }

                _lastPositionOutput = position;
                primaryPosition = positionSources[positionIndex];
            }

            _lastPositionSourceIndex = positionIndex >= 0 ? positionIndex : _lastPositionSourceIndex;

            // Orientation channel
            var orientation = Quaternion.Identity;
            ResolvedSource primaryOrientation = null;
            if (orientationIndex >= 0)
            {
                var target = orientationSources[orientationIndex].Sample.Orientation;

                if (_orientationCrossfadeFrom is null &&
                    _lastOrientationSourceIndex >= 0 && orientationIndex != _lastOrientationSourceIndex)
                {
                    _orientationCrossfadeFrom = _lastOrientationOutput;
                    _orientationCrossfadeElapsed = 0f;
                }

                if (_orientationCrossfadeFrom is { } fadeFrom)
                {
                    _orientationCrossfadeElapsed += deltaSeconds;
                    var alpha = CrossfadeAlpha(_orientationCrossfadeElapsed, config.CrossfadeDurationSeconds);
                    orientation = Quaternion.Slerp(fadeFrom, target, alpha);
                    if (alpha >= 1f) _orientationCrossfadeFrom = null;
                }
                else
                {
                    orientation = target;
                }

                _lastOrientationOutput = orientation;
                primaryOrientation = orientationSources[orientationIndex];
            }

            _lastOrientationSourceIndex = orientationIndex >= 0 ? orientationIndex : _lastOrientationSourceIndex;

            var trackingState = CombineStates(
                primaryPosition?.Sample.TrackingState ?? TrackedJointState.StateNotTracked,
                primaryOrientation?.Sample.TrackingState ?? TrackedJointState.StateNotTracked);

            return new FusedJointSample
            {
                Position = position,
                Orientation = orientation,
                TrackingState = trackingState,
                PrimaryPositionSource = primaryPosition,
                PrimaryOrientationSource = primaryOrientation
            };
        }

        private static float CrossfadeAlpha(float elapsed, float durationSeconds)
        {
            return durationSeconds <= 0f ? 1f : Math.Clamp(elapsed / durationSeconds, 0f, 1f);
        }

        private static int PickPrioritySource(
            IReadOnlyList<ResolvedSource> sources, float confidenceThreshold, bool positionChannel)
        {
            var best = -1;
            for (var i = 0; i < sources.Count; i++)
            {
                var sample = sources[i].Sample;
                var confidence = positionChannel
                    ? sample.PositionConfidence
                    : sample.OrientationConfidence;

                if (sample.TrackingState == TrackedJointState.StateTracked &&
                    confidence >= confidenceThreshold)
                    return i;

                // Track the best available fallback (highest confidence)
                if (best < 0 || confidence > (positionChannel
                        ? sources[best].Sample.PositionConfidence
                        : sources[best].Sample.OrientationConfidence))
                    best = i;
            }

            return best; // No tracked source: the best-effort one
        }

        private FusedJointSample EvaluateWeightedBlend(
            JointFusionConfig config,
            IReadOnlyList<ResolvedSource> positionSources,
            IReadOnlyList<ResolvedSource> orientationSources)
        {
            var position = BlendPositions(config, positionSources, out var primaryPosition);
            var orientation = BlendOrientations(config, orientationSources, out var primaryOrientation);

            var trackingState = CombineStates(
                primaryPosition?.Sample.TrackingState ?? TrackedJointState.StateNotTracked,
                primaryOrientation?.Sample.TrackingState ?? TrackedJointState.StateNotTracked);

            return new FusedJointSample
            {
                Position = position,
                Orientation = orientation,
                TrackingState = trackingState,
                PrimaryPositionSource = primaryPosition,
                PrimaryOrientationSource = primaryOrientation
            };
        }

        private Vector3 BlendPositions(
            JointFusionConfig config, IReadOnlyList<ResolvedSource> sources,
            out ResolvedSource primary)
        {
            primary = null;
            if (sources.Count == 0) return Vector3.Zero;

            var kept = KeepAboveThreshold(sources, config.ConfidenceThreshold, true);
            if (kept.Count == 0) return Vector3.Zero;

            var sumWeight = 0f;
            var sumPosition = Vector3.Zero;
            var bestWeight = -1f;

            foreach (var source in kept)
            {
                var key = SourceKey(source);
                var position = source.Sample.Position;

                // Per-source jitter EMA: lerp(jitter, |p - lastP|, 0.25)
                var deltaNorm = _lastBlendPosition.TryGetValue(key, out var lastPosition)
                    ? Vector3.Distance(position, lastPosition) : 0f;
                _lastBlendPosition[key] = position;
                var jitter = _jitterRms.GetValueOrDefault(key, 0f);
                jitter += (deltaNorm - jitter) * 0.25f;
                _jitterRms[key] = jitter;

                var weight = EffectiveWeight(source, positionChannel: true, jitter);
                sumWeight += weight;
                sumPosition += position * weight;
                if (weight > bestWeight)
                {
                    bestWeight = weight;
                    primary = source;
                }
            }

            return sumWeight > 0f ? sumPosition / sumWeight : Vector3.Zero;
        }

        private Quaternion BlendOrientations(
            JointFusionConfig config, IReadOnlyList<ResolvedSource> sources,
            out ResolvedSource primary)
        {
            primary = null;
            if (sources.Count == 0) return Quaternion.Identity;

            var kept = KeepAboveThreshold(sources, config.ConfidenceThreshold, false);
            if (kept.Count == 0) return Quaternion.Identity;

            // Hemisphere-aligned weighted blend (Markley): align every q_i to
            // the reference q_0, accumulate weighted components, normalize
            var reference = Quaternion.Normalize(kept[0].Sample.Orientation);

            var sumWeight = 0f;
            var sum = Vector4.Zero;
            var bestWeight = -1f;

            foreach (var source in kept)
            {
                var aligned = Quaternion.Dot(reference, source.Sample.Orientation) < 0f
                    ? Negate(source.Sample.Orientation)
                    : source.Sample.Orientation;

                var weight = EffectiveWeight(source, positionChannel: false,
                    _jitterRms.GetValueOrDefault(SourceKey(source), 0f));

                sum += new Vector4(aligned.X, aligned.Y, aligned.Z, aligned.W) * weight;
                sumWeight += weight;
                if (weight > bestWeight)
                {
                    bestWeight = weight;
                    primary = source;
                }
            }

            return sumWeight > 0f
                ? Quaternion.Normalize(new Quaternion(sum.X, sum.Y, sum.Z, sum.W))
                : Quaternion.Identity;
        }

        private static string SourceKey(ResolvedSource source)
            => $"{source.Reference.DeviceKey}::{source.Reference.JointRole}";

        private static Quaternion Negate(Quaternion q)
        {
            return new Quaternion(-q.X, -q.Y, -q.Z, -q.W);
        }

        private static List<ResolvedSource> KeepAboveThreshold(
            IReadOnlyList<ResolvedSource> sources, float threshold, bool positionChannel)
        {
            if (sources.Count == 0) return [];

            var kept = sources.Where(source => positionChannel
                    ? source.Sample.PositionConfidence >= threshold
                    : source.Sample.OrientationConfidence >= threshold)
                .ToList();

            if (kept.Count > 0) return kept;

            // All below threshold: keep the single most confident source
            var best = sources[0];
            foreach (var source in sources)
            {
                var confidence = positionChannel
                    ? source.Sample.PositionConfidence
                    : source.Sample.OrientationConfidence;
                var bestConfidence = positionChannel
                    ? best.Sample.PositionConfidence
                    : best.Sample.OrientationConfidence;

                if (confidence > bestConfidence) best = source;
            }

            return [best];
        }

        private static float EffectiveWeight(ResolvedSource source, bool positionChannel, float jitter)
        {
            var sample = source.Sample;

            // State factor: 1.0 tracked, 0.35 inferred, 0.0 not tracked
            var stateFactor = sample.TrackingState switch
            {
                TrackedJointState.StateTracked => 1.0f,
                TrackedJointState.StateInferred => 0.35f,
                _ => 0.0f
            };

            var confidence = positionChannel ? sample.PositionConfidence : sample.OrientationConfidence;

            // Stability: 1 / (1 + k * jitterRms), jitter tracked per source
            var stability = 1f / (1f + BlendJitterK * jitter);
            return source.Reference.Weight * stateFactor * confidence * stability;
        }

        private FusedJointSample EvaluateComplementary(
            JointFusionConfig config,
            IReadOnlyList<ResolvedSource> positionSources,
            IReadOnlyList<ResolvedSource> orientationSources,
            float deltaSeconds)
        {
            // Position: the optical source
            var positionIndex = PickPrioritySource(positionSources, config.ConfidenceThreshold, true);
            var position = positionIndex >= 0 ? positionSources[positionIndex].Sample.Position : Vector3.Zero;
            var primaryPosition = positionIndex >= 0 ? positionSources[positionIndex] : null;

            // Orientation: the IMU source
            var orientationIndex = PickPrioritySource(orientationSources, config.ConfidenceThreshold, false);
            var orientation = orientationIndex >= 0
                ? orientationSources[orientationIndex].Sample.Orientation
                : Quaternion.Identity;
            var primaryOrientation = orientationIndex >= 0 ? orientationSources[orientationIndex] : null;

            // Slow yaw drift correction while the optical orientation is confident:
            // yawOffset += clamp(dYaw * rate * dt, +-maxStep), maxStep = 10 deg/s * dt
            if (primaryPosition is not null && primaryOrientation is not null &&
                primaryPosition.Sample.OrientationConfidence >= 0.7f)
            {
                var delta = TrackingMath.WrapPi(
                    Support.QuaternionYaw(primaryPosition.Sample.Orientation) -
                    Support.QuaternionYaw(orientation));

                var rate = MathF.Max(config.ComplementaryYawCorrectionRate, 0f);
                var maxStep = MaxComplementaryYawRadPerSecond * deltaSeconds;
                _complementaryYawOffset += Math.Clamp(delta * rate * deltaSeconds, -maxStep, maxStep);

                orientation = Quaternion.CreateFromYawPitchRoll(_complementaryYawOffset, 0f, 0f) * orientation;
            }

            var trackingState = CombineStates(
                primaryPosition?.Sample.TrackingState ?? TrackedJointState.StateNotTracked,
                primaryOrientation?.Sample.TrackingState ?? TrackedJointState.StateNotTracked);

            return new FusedJointSample
            {
                Position = position,
                Orientation = orientation,
                TrackingState = trackingState,
                PrimaryPositionSource = primaryPosition,
                PrimaryOrientationSource = primaryOrientation
            };
        }

        private static TrackedJointState CombineStates(
            TrackedJointState positionState, TrackedJointState orientationState)
        {
            if (positionState == TrackedJointState.StateTracked ||
                orientationState == TrackedJointState.StateTracked)
                return TrackedJointState.StateTracked;

            if (positionState == TrackedJointState.StateInferred ||
                orientationState == TrackedJointState.StateInferred)
                return TrackedJointState.StateInferred;

            return TrackedJointState.StateNotTracked;
        }
    }
}
