
using System.Numerics;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Utils;

namespace Amethyst.Models;

/// <summary>
///     Pre-hook tracking result codes of the intercepted (external) device,
///     as reported by the service endpoint's raw devices tap. OpenVR-style:
///     200 = fully running, 300 = rotation-only fallback (arm model).
/// </summary>
public static class RawTrackingResult
{
    /// <summary> TrackingResult_Running_OK: position and orientation are valid </summary>
    public const int RunningOk = 200;

    /// <summary> TrackingResult_Running_OutOfRange: degraded position, orientation alive </summary>
    public const int RunningOutOfRange = 201;

    /// <summary> TrackingResult_Fallback_RotationOnly: position lost, orientation alive </summary>
    public const int FallbackRotationOnly = 300;
}

/// <summary> State of one handoff target inside the state machine </summary>
public enum HandoffState
{
    /// <summary> The raw device passes through unmodified (blendAlpha = 0) </summary>
    Native,

    /// <summary> The auxiliary source drives the overridden channels (blendAlpha ramping to 1) </summary>
    ActiveHandoff,

    /// <summary> The raw device recovered: blending back to native (blendAlpha ramping to 0) </summary>
    Recovering
}

/// <summary>
///     One enabled handoff rule, as consumed by the tracking engine: the
///     stable external TargetKey, the overridden channels, and the ramp /
///     hold timings. The runtime device id is re-resolved every frame by the
///     engine (SteamVR renumbers devices), so it is passed to Evaluate.
/// </summary>
public sealed record HandoffTargetRule(
    string TargetKey,
    PoseOverrideChannels OverrideChannels,
    TrackingHandoffConfig Timing);

/// <summary> Per-frame handoff inputs for one target </summary>
public readonly struct HandoffFrameInput
{
    /// <summary> Pre-hook raw device sample, in raw world space </summary>
    public required JointSample RawSample { get; init; }

    /// <summary> Pre-hook tracking result (RawTrackingResult codes) </summary>
    public required int RawTrackingResult { get; init; }

    /// <summary> Pre-hook pose validity flag, as reported by the raw status tap </summary>
    public required bool RawPoseValid { get; init; }

    /// <summary> Fused auxiliary pose (playspace), null when unavailable </summary>
    public required JointSample? AuxiliarySample { get; init; }

    public required float DeltaTimeSeconds { get; init; }
}

/// <summary> Handoff state exposed to the frame snapshot / diagnostics UI </summary>
public sealed record HandoffFrameDiagnostics(
    string TargetKey,
    HandoffState State,
    float BlendAlpha);

/// <summary>
///     The tracking handoff state machine. Per target:
///     Native -> ActiveHandoff on Fallback_RotationOnly or after
///     DropoutConsecutiveFrames low-confidence frames (provided the auxiliary
///     source is healthy); Recovering after RecoveryHoldSeconds of continuous
///     raw OK (hysteresis against edge-of-FOV flicker); dual-loss guard ramps
///     back to the controller's own pose when the auxiliary source drops for
///     more than OpticalLossGraceSeconds. Strictly separate from virtual FBT
///     trackers: this manager only emits PoseOverrideCommands.
/// </summary>
public sealed class TrackingHandoffManager
{
    // Rules are swapped atomically by the shell; the tracking loop only reads
    private volatile IReadOnlyList<HandoffTargetRule> _rules = [];
    private readonly object _stateGate = new();
    private readonly Dictionary<string, HandoffTargetState> _states = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> Replace the active rule set (config change time) </summary>
    public void ApplyRules(IReadOnlyList<HandoffTargetRule> rules)
    {
        _rules = rules.ToList();

        // Drop states of removed rules so re-added rules start fresh
        lock (_stateGate)
        {
            var activeKeys = _rules.Select(rule => rule.TargetKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var staleKey in _states.Keys
                         .Where(key => !activeKeys.Contains(key)).ToList())
                _states.Remove(staleKey);
        }
    }

    public IReadOnlyList<HandoffTargetRule> Rules => _rules;

    /// <summary> Current per-target state, for the frame snapshot </summary>
    public IReadOnlyList<HandoffFrameDiagnostics> GetDiagnostics()
    {
        lock (_stateGate)
        {
            return _states.Select(pair =>
                    new HandoffFrameDiagnostics(pair.Key, pair.Value.State, pair.Value.BlendAlpha))
                .ToList();
        }
    }

    /// <summary>
    ///     Evaluate one target for one frame. Returns null while native: the
    ///     raw device passes through and no override is injected.
    /// </summary>
    /// <param name="runtimeDeviceId">
    ///     The target's current runtime device index, re-resolved by the
    ///     engine every frame from the service endpoint
    /// </param>
    public PoseOverrideCommand? Evaluate(string targetKey, uint runtimeDeviceId, in HandoffFrameInput input)
    {
        var rule = _rules.FirstOrDefault(candidate =>
            string.Equals(candidate.TargetKey, targetKey, StringComparison.OrdinalIgnoreCase));
        if (rule is null) return null;

        var raw = input.RawSample;
        var aux = input.AuxiliarySample;
        var dt = TrackingMath.ClampDt(input.DeltaTimeSeconds);

        var auxConfidence = aux?.PositionConfidence ?? 0f;
        var auxHealthy = auxConfidence >= 0.5f;

        lock (_stateGate)
        {
            var state = GetOrCreateState(targetKey);

            // Live controller-to-hand offset calibration: only while the raw
            // position is fully trusted and the auxiliary pose is healthy
            if (aux is not null &&
                raw.PositionConfidence >= 0.9f && auxConfidence >= 0.7f)
            {
                // Controller-local offset between the raw and auxiliary poses
                var deltaLocal = Vector3.Transform(
                    raw.Position - aux.Value.Position, Quaternion.Inverse(raw.Orientation));
                var alpha = TrackingMath.Alpha(dt, rule.Timing.HandOffsetEmaTauSeconds);
                if (!state.HasHandOffset)
                {
                    state.EmAHandOffset = deltaLocal;
                    state.HasHandOffset = true;
                }
                else
                {
                    state.EmAHandOffset = Vector3.Lerp(state.EmAHandOffset, deltaLocal, alpha);
                }
            }

            switch (state.State)
            {
                case HandoffState.Native:
                    // Immediate takeover on the rotation-only fallback
                    if (input.RawTrackingResult == RawTrackingResult.FallbackRotationOnly &&
                        auxHealthy)
                    {
                        TransitionToActiveHandoff(state);
                    }
                    else
                    {
                        // Non-fallback glitch filter: consecutive low-confidence frames
                        if (raw.PositionConfidence < 0.5f)
                        {
                            state.ConsecutiveDropoutFrames++;
                            if (state.ConsecutiveDropoutFrames >= rule.Timing.DropoutConsecutiveFrames &&
                                auxHealthy)
                                TransitionToActiveHandoff(state);
                        }
                        else
                        {
                            state.ConsecutiveDropoutFrames = 0;
                        }
                    }

                    break;

                case HandoffState.ActiveHandoff:
                    // Dual loss guard: the optical auxiliary dropped too
                    if (!auxHealthy)
                    {
                        state.AuxiliaryLossSeconds += dt;
                        if (state.AuxiliaryLossSeconds > rule.Timing.OpticalLossGraceSeconds)
                            state.State = HandoffState.Recovering; // ramp back to the controller's own pose
                    }
                    else
                    {
                        state.AuxiliaryLossSeconds = 0f;
                    }

                    // Recovery: continuous raw OK for the hold time (hysteresis)
                    if (input.RawTrackingResult == RawTrackingResult.RunningOk &&
                        input.RawPoseValid && raw.PositionConfidence >= 0.5f)
                    {
                        state.NativeOkHoldSeconds += dt;
                        if (state.NativeOkHoldSeconds >= rule.Timing.RecoveryHoldSeconds)
                            state.State = HandoffState.Recovering;
                    }
                    else
                    {
                        state.NativeOkHoldSeconds = 0f;
                    }

                    state.BlendAlpha = MathF.Min(1f,
                        state.BlendAlpha + dt / MathF.Max(rule.Timing.CrossfadeInSeconds, 1e-4f));
                    break;

                case HandoffState.Recovering:
                    state.BlendAlpha = MathF.Max(0f,
                        state.BlendAlpha - dt / MathF.Max(rule.Timing.CrossfadeOutSeconds, 1e-4f));

                    if (state.BlendAlpha <= 0f)
                    {
                        // Fully back to the raw device
                        state.State = HandoffState.Native;
                        state.ConsecutiveDropoutFrames = 0;
                        state.NativeOkHoldSeconds = 0f;
                        state.AuxiliaryLossSeconds = 0f;
                    }
                    else if (input.RawTrackingResult != RawTrackingResult.RunningOk ||
                             !input.RawPoseValid || raw.PositionConfidence < 0.5f)
                    {
                        // The raw device dropped again mid-recovery
                        if (auxHealthy) TransitionToActiveHandoff(state);
                        state.NativeOkHoldSeconds = 0f;
                    }

                    break;
            }

            // Native passthrough: nothing to inject
            if (state.State == HandoffState.Native)
                return null;

            // Compose the override: auxiliary pose + calibrated hand offset.
            // During Recovering after a dual loss (aux unavailable), hold the
            // last composed position (or raw position) rather than jumping to origin.
            Vector3 position;
            if (aux is not null)
            {
                position = aux.Value.Position;
                if (state.HasHandOffset)
                    position += Vector3.Transform(state.EmAHandOffset, raw.Orientation);
            }
            else
            {
                position = state.HasLastOutput ? state.LastOutputPosition : raw.Position;
            }

            // Velocity from finite differences of the composed output
            var velocity = Vector3.Zero;
            if (state.HasLastOutput && dt > 0f)
                velocity = (position - state.LastOutputPosition) / dt;
            state.LastOutputPosition = position;
            state.HasLastOutput = true;

            var channels = rule.OverrideChannels;
            return new PoseOverrideCommand
            {
                RuntimeDeviceId = runtimeDeviceId,
                Channels = channels,
                PositionRawWorld = (channels & PoseOverrideChannels.Position) != 0 ? position : default,
                OrientationRawWorld = (channels & PoseOverrideChannels.Orientation) != 0
                    ? (aux?.Orientation ?? raw.Orientation)
                    : Quaternion.Identity, // native controller IMU orientation preserved by default
                VelocityRawWorld = (channels & PoseOverrideChannels.Velocity) != 0 ? velocity : default,
                BlendAlpha = state.BlendAlpha,
                ForceValid = (channels & PoseOverrideChannels.Validity) != 0 && state.BlendAlpha > 0f
            };
        }
    }

    private static void TransitionToActiveHandoff(HandoffTargetState state)
    {
        state.State = HandoffState.ActiveHandoff;
        state.ConsecutiveDropoutFrames = 0;
        state.NativeOkHoldSeconds = 0f;
        state.AuxiliaryLossSeconds = 0f;
        state.HasLastOutput = false; // velocity restarts from this frame
    }

    private HandoffTargetState GetOrCreateState(string targetKey)
    {
        if (!_states.TryGetValue(targetKey, out var state))
        {
            state = new HandoffTargetState();
            _states[targetKey] = state;
        }

        return state;
    }

    private sealed class HandoffTargetState
    {
        public HandoffState State { get; set; } = HandoffState.Native;
        public float BlendAlpha { get; set; }
        public int ConsecutiveDropoutFrames { get; set; }
        public float NativeOkHoldSeconds { get; set; }
        public float AuxiliaryLossSeconds { get; set; }

        public Vector3 EmAHandOffset { get; set; }
        public bool HasHandOffset { get; set; }

        public Vector3 LastOutputPosition { get; set; }
        public bool HasLastOutput { get; set; }
    }
}
