using System.Collections.ObjectModel;
using System.Numerics;
using System.Threading;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Models;
using Amethyst.Utils;
using Xunit;

namespace Amethyst.Tests.Core;

// The tracking pipeline's rate-invariant filters, the six-stage engine,
// and the handoff state machine - all driven by fake devices, endpoints,
// and intercept sinks with explicit frame deltas.
// Nothing here constructs an AppTracker or touches the Avalonia dispatcher.
public class TrackingEngineTests
{
    private static void EnsureLoggerInitialized()
    {
        // Engine failure paths log via Logger.Error, which requires Init.
        // Shared with the other test classes: Logger.Init races on its
        // static LogFilePath when classes run in parallel (see TestLogging)
        TestLogging.EnsureInitialized("Amethyst.Tests.TrackingEngine");
    }

    // =====================================================================
    // Real-dt filter primitives
    // =====================================================================

    [Fact]
    public void TrackingMath_ClampsDeltasAndWrapsAngles()
    {
        Assert.Equal(TrackingMath.MinDeltaSeconds, TrackingMath.ClampDt(0f));
        Assert.Equal(TrackingMath.MaxDeltaSeconds, TrackingMath.ClampDt(1f));
        Assert.Equal(1f / 60f, TrackingMath.ClampDt(1f / 60f));

        Assert.Equal(0f, TrackingMath.WrapPi(0f));
        // Wrap range is (-PI, PI]: 3PI/2 is a quarter turn past PI -> -PI/2
        AssertNear(-MathF.PI / 2, TrackingMath.WrapPi(3f * MathF.PI / 2), 1e-6f);
        AssertNear(MathF.PI, TrackingMath.WrapPi(-MathF.PI), 1e-6f);
        AssertNear(MathF.PI / 2, TrackingMath.WrapPi(-3f * MathF.PI / 2), 1e-6f);
    }

    [Fact]
    public void LerpExp_IsExactlyRateInvariantOverEqualWallTime()
    {
        // Exponential blends are exactly time-domain: 0.1 s of blending toward
        // a step gives 1 - e^(-0.1 / tau) regardless of the frame rate
        const float tau = TrackingMath.LerpTauSeconds;

        var at30 = Vector3.Zero;
        for (var i = 0; i < 3; i++)
            at30 = TrackingMath.LerpExp(at30, Vector3.UnitX, 1f / 30f, tau);

        var at120 = Vector3.Zero;
        for (var i = 0; i < 12; i++)
            at120 = TrackingMath.LerpExp(at120, Vector3.UnitX, 1f / 120f, tau);

        var expected = (1f - MathF.Exp(-0.1f / tau)) * Vector3.UnitX;
        AssertNear(expected, at30, 1e-5f);
        AssertNear(at30, at120, 1e-5f);
    }

    [Fact]
    public void SlerpExp_RateInvariantYawRotation()
    {
        const float tau = TrackingMath.SlerpTauSeconds;
        var target = Quaternion.CreateFromYawPitchRoll(MathF.PI / 2, 0f, 0f);

        var at30 = Quaternion.Identity;
        for (var i = 0; i < 3; i++)
            at30 = TrackingMath.SlerpExp(at30, target, 1f / 30f, tau);

        var at120 = Quaternion.Identity;
        for (var i = 0; i < 12; i++)
            at120 = TrackingMath.SlerpExp(at120, target, 1f / 120f, tau);

        // Same fraction of the way toward the target quaternion
        var expectedAngle = (MathF.PI / 2) * (1f - MathF.Exp(-0.1f / tau));
        AssertNear(expectedAngle, Support.QuaternionYaw(at30), 1e-3f);
        AssertNear(Support.QuaternionYaw(at30), Support.QuaternionYaw(at120), 1e-4f);
    }

    [Fact]
    public void OneEuroFilter_RateInvariantOnRamp_FirstSamplePassesThrough()
    {
        // A slow ramp over 1 s must produce (nearly) the same output at 30,
        // 60, and 120 Hz - the legacy filter hardcoded a 120 Hz rate
        float Run(float rate)
        {
            var filter = new RealDtOneEuroFilter();
            var value = 0f;
            for (var i = 1; i <= (int)(rate * 1f); i++)
            {
                value = i / rate;
                filter.Filter(value, 1f / rate);
            }

            return filter.Current;
        }

        // First sample always passes through unfiltered
        var firstSample = new RealDtOneEuroFilter();
        Assert.Equal(0.25f, firstSample.Filter(0.25f, 1f / 60f));

        var at30 = Run(30f);
        var at60 = Run(60f);
        var at120 = Run(120f);

        AssertNear(at60, at30, 5e-3f);
        AssertNear(at60, at120, 5e-3f);
        // The filter tracks the ramp with a small (rate-invariant) lag
        Assert.InRange(at60, 0.5f, 1f);
    }

    [Fact]
    public void OneEuroFilter_Reset_RestartsPassthrough()
    {
        var filter = new RealDtOneEuroFilter();
        filter.Filter(1f, 1f / 60f);
        filter.Filter(1f, 1f / 60f);

        filter.Reset();
        Assert.Equal(0f, filter.Current);

        // After a reset the next sample is a fresh passthrough
        Assert.Equal(5f, filter.Filter(5f, 1f / 60f));
    }

    [Fact]
    public void LowPassFilter_RateInvariantStepResponse()
    {
        Vector3 Run(float rate, float seconds)
        {
            var filter = new RealDtLowPassFilter();
            Assert.Equal(Vector3.One, filter.Filter(Vector3.One, 1f / rate)); // first sample passes

            for (var i = 1; i < (int)(rate * seconds); i++)
                filter.Filter(Vector3.One, 1f / rate);

            return filter.Current;
        }

        var at30 = Run(30f, 1f);
        var at60 = Run(60f, 1f);
        var at120 = Run(120f, 1f);

        Assert.True(at30.X > 0.999f, $"30 Hz settled to {at30}");
        AssertNear(at60, at30, 1e-4f);
        AssertNear(at120, at60, 1e-4f);
    }

    [Fact]
    public void MotionIntegrator_ConstantVelocity_YieldsExactDerivatives()
    {
        var motion = new MotionIntegrator();
        const float velocity = 1.5f;

        // First update only primes the last pose
        motion.Update(new Vector3(0, 0, 0), Quaternion.Identity, 1f / 60f);
        for (var i = 1; i <= 60; i++)
            motion.Update(new Vector3(velocity * i / 60f, 0, 0), Quaternion.Identity, 1f / 60f);

        AssertNear(velocity, motion.Velocity.X, 1e-4f);
        AssertNear(0f, motion.Acceleration.Length(), 1e-2f);
        AssertNear(0f, motion.AngularVelocity.Length(), 1e-4f);
    }

    [Fact]
    public void MotionIntegrator_ConstantYawRate_IsRateInvariant()
    {
        const float yawRate = MathF.PI / 2;

        Vector3 AngularVelocityAt(float rate)
        {
            var motion = new MotionIntegrator();
            motion.Update(Vector3.Zero, Quaternion.Identity, 1f / rate);
            for (var i = 1; i <= (int)(rate * 1f); i++)
                motion.Update(
                    Vector3.Zero,
                    Quaternion.CreateFromYawPitchRoll(yawRate * i / rate, 0f, 0f),
                    1f / rate);

            return motion.AngularVelocity;
        }

        var at30 = AngularVelocityAt(30f);
        var at120 = AngularVelocityAt(120f);

        AssertNear(yawRate, at30.Y, 1e-3f);
        AssertNear(yawRate, at120.Y, 1e-3f);
        AssertNear(at30.X, at120.X, 1e-4f);
        AssertNear(at30.Z, at120.Z, 1e-4f);
    }

    // =====================================================================
    // Topological ordering (Stage 1 / Stage 4 config validation)
    // =====================================================================

    [Fact]
    public void TryOrderDevices_FusionSourcesComeBeforeTarget()
    {
        var a = DeviceCfg("a", new FakeTrackingDevice());
        var b = DeviceCfg("b", new FakeTrackingDevice());
        var c = DeviceCfg("c", new FakeTrackingDevice(), fusionSources: ["a", "b"]);

        // Config order lists the target first: ordering must fix that
        var result = TrackingEngine.TryOrderDevices([c, a, b], out var ordered);
        Assert.True(result);
        Assert.Equal(3, ordered.Count);

        Assert.Equal("c", ordered[2].DeviceKey);
        Assert.True(ordered[0].DeviceKey is "a" or "b");
        Assert.True(ordered[1].DeviceKey is "a" or "b");
        Assert.NotEqual(ordered[0].DeviceKey, ordered[1].DeviceKey);
    }

    [Fact]
    public void TryOrderDevices_RejectsFusionCycles()
    {
        var a = DeviceCfg("a", new FakeTrackingDevice(), fusionSources: ["b"]);
        var b = DeviceCfg("b", new FakeTrackingDevice(), fusionSources: ["a"]);

        Assert.False(TrackingEngine.TryOrderDevices([a, b], out var ordered));
        Assert.Empty(ordered);
    }

    [Fact]
    public void TryOrderDevices_IgnoresSelfAndUnknownSources()
    {
        var a = DeviceCfg("a", new FakeTrackingDevice(), fusionSources: ["a", "ghost"]);
        var b = DeviceCfg("b", new FakeTrackingDevice());

        Assert.True(TrackingEngine.TryOrderDevices([a, b], out var ordered));
        Assert.Equal(2, ordered.Count);
    }

    [Fact]
    public void TryOrderTrackers_AnchorParentsComeBeforeChildren_CyclesRejected()
    {
        var waist = Tracker(TrackerType.TrackerWaist);
        var chest = Tracker(TrackerType.TrackerChest,
            anchor: new RelativeAnchorConfig
            {
                TargetKind = AnchorTargetKind.TrackerRole,
                TargetTrackerRole = TrackerType.TrackerWaist
            });

        // Config order lists the anchored child first
        Assert.True(TrackingEngine.TryOrderTrackers([chest, waist], out var ordered));
        Assert.Equal(TrackerType.TrackerWaist, ordered[0].Role);
        Assert.Equal(TrackerType.TrackerChest, ordered[1].Role);

        // A mutual anchor is a cycle and must be rejected
        var waistLoop = Tracker(TrackerType.TrackerWaist,
            anchor: new RelativeAnchorConfig
            {
                TargetKind = AnchorTargetKind.TrackerRole,
                TargetTrackerRole = TrackerType.TrackerChest
            });
        Assert.False(TrackingEngine.TryOrderTrackers([waistLoop, chest], out var rejected));
        Assert.Empty(rejected);
    }

    // =====================================================================
    // Stage 2: calibration transform and skeleton flip
    // =====================================================================

    [Fact]
    public async Task Calibration_TransformsJointIntoPlayspace()
    {
        EnsureLoggerInitialized();

        var device = new FakeTrackingDevice();
        var joint = device.TrackedJoints.AddAndReturn(Joint(TrackedJointType.JointSpineWaist,
            new Vector3(1, 3, 4), Quaternion.Identity));

        var calibrations = new Dictionary<string, CalibrationRecord>(StringComparer.OrdinalIgnoreCase)
        {
            ["dev::one"] = new()
            {
                Rotation = Quaternion.CreateFromYawPitchRoll(MathF.PI / 2, 0f, 0f),
                Translation = new Vector3(0.1f, 0.2f, 0.3f),
                Origin = new Vector3(1, 2, 3)
            }
        };

        var endpoint = new FakeServiceEndpoint();
        var engine = new TrackingEngine(endpoint);
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices = [DeviceCfg("dev::one", device)],
            Trackers = [Tracker(TrackerType.TrackerWaist, Single(Source("dev::one", TrackedJointType.JointSpineWaist)))],
            Calibrations = calibrations
        });

        await engine.ProcessFrameAsync();

        // p' = R * (p - origin) + origin + translation with R = yaw 90:
        // p - origin = (0, 1, 1) -> yaw90 -> (1, 1, 0) -> + (1,2,3) + (0.1,0.2,0.3)
        var expected = new Vector3(2.1f, 3.2f, 3.3f);
        var dispatched = Assert.Single(endpoint.LastDispatch);
        Assert.Equal(TrackerType.TrackerWaist, dispatched.Role);
        AssertNear(expected, dispatched.Position);
        AssertNear(expected, engine.CurrentSnapshot!.Trackers[0].OutputPosition);
    }

    [Fact]
    public async Task Flip_MirrorsRolesAndRotatesAroundOrigin()
    {
        EnsureLoggerInitialized();

        var device = new FakeTrackingDevice();
        device.TrackedJoints.Add(Joint(TrackedJointType.JointHandLeft,
            new Vector3(2, 0.5f, 0.5f), Quaternion.Identity));

        var calibrations = new Dictionary<string, CalibrationRecord>(StringComparer.OrdinalIgnoreCase)
        {
            ["dev::one"] = new() { Origin = new Vector3(1, 0, 0) }
        };

        var endpoint = new FakeServiceEndpoint
        {
            // The HMD turned around: facing is opposite to the calibrated forward
            HeadsetPose = (Vector3.Zero, Quaternion.CreateFromYawPitchRoll(MathF.PI, 0f, 0f))
        };

        var engine = new TrackingEngine(endpoint);
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices = [DeviceCfg("dev::one", device, flipEnabled: true)],
            // After the flip, the device's JointHandLeft pose carries the
            // JointHandRight role - the tracker must resolve it there
            Trackers = [Tracker(TrackerType.TrackerRightHand,
                Single(Source("dev::one", TrackedJointType.JointHandRight)))],
            Calibrations = calibrations
        });

        await engine.ProcessFrameAsync();

        Assert.True(engine.CurrentSnapshot!.Devices[0].IsFlipped);

        // 180 deg yaw around the origin (1, 0, 0):
        // (2, 0.5, 0.5) - (1,0,0) = (1, 0.5, 0.5) -> (-1, 0.5, -0.5) -> (0, 0.5, -0.5)
        var dispatched = Assert.Single(endpoint.LastDispatch);
        AssertNear(new Vector3(0, 0.5f, -0.5f), dispatched.Position);
    }

    [Fact]
    public async Task Flip_Hysteresis_HoldsStateForAmbiguousFacings()
    {
        EnsureLoggerInitialized();

        var device = new FakeTrackingDevice();
        device.TrackedJoints.Add(Joint(TrackedJointType.JointHead, new Vector3(0, 1, 0), Quaternion.Identity));

        var endpoint = new FakeServiceEndpoint();
        var engine = new TrackingEngine(endpoint);
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices = [DeviceCfg("dev::one", device, flipEnabled: true)],
            Trackers = []
        });

        async Task<bool> FrameWithFacing(float yaw)
        {
            endpoint.HeadsetPose = (Vector3.Zero, Quaternion.CreateFromYawPitchRoll(yaw, 0f, 0f));
            await engine.ProcessFrameAsync();
            return engine.CurrentSnapshot!.Devices[0].IsFlipped;
        }

        // 75 deg off the calibration: |dot| = cos(75) < cos(65) - ambiguous,
        // so the initial (unflipped) state is kept
        Assert.False(await FrameWithFacing(Deg(75)));

        // Facing the other way: decisive, flip
        Assert.True(await FrameWithFacing(Deg(180)));

        // Ambiguous again: the previous (flipped) state must hold
        Assert.True(await FrameWithFacing(Deg(75)));

        // Decisively back to normal: unflip
        Assert.False(await FrameWithFacing(Deg(0)));
    }

    // =====================================================================
    // Stage 3B: host fusion models
    // =====================================================================

    [Fact]
    public async Task SingleModel_PassesTheSourceThrough()
    {
        EnsureLoggerInitialized();

        var device = new FakeTrackingDevice();
        device.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist,
            new Vector3(0, 1, 0), Quaternion.CreateFromYawPitchRoll(0.5f, 0f, 0f)));

        var endpoint = new FakeServiceEndpoint();
        var engine = new TrackingEngine(endpoint);
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices = [DeviceCfg("dev::one", device)],
            Trackers = [Tracker(TrackerType.TrackerWaist,
                Single(Source("dev::one", TrackedJointType.JointSpineWaist)))]
        });

        await engine.ProcessFrameAsync();

        var dispatched = Assert.Single(endpoint.LastDispatch);
        AssertNear(new Vector3(0, 1, 0), dispatched.Position);
        AssertNear(0.5f, Support.QuaternionYaw(dispatched.Orientation), 1e-4f);
        Assert.Equal(TrackedJointState.StateTracked, dispatched.TrackingState);
    }

    [Fact]
    public async Task ManualJointIndex_BindsSourceByListPosition()
    {
        EnsureLoggerInitialized();

        var device = new FakeTrackingDevice();
        device.TrackedJoints.Add(Joint(TrackedJointType.JointHead, new Vector3(0, 2, 0), Quaternion.Identity));
        device.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, new Vector3(0, 1, 0), Quaternion.Identity));

        var endpoint = new FakeServiceEndpoint();
        var engine = new TrackingEngine(endpoint);
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices = [DeviceCfg("dev::one", device)],
            Trackers = [Tracker(TrackerType.TrackerWaist, new JointFusionConfig
            {
                Model = FusionModelType.Single,
                PositionSources =
                {
                    new JointSourceRef
                    {
                        PluginId = "dev", Serial = "one",
                        JointRole = TrackedJointType.JointManual, ManualJointIndex = 0
                    }
                },
                OrientationSources =
                {
                    new JointSourceRef
                    {
                        PluginId = "dev", Serial = "one",
                        JointRole = TrackedJointType.JointManual, ManualJointIndex = 0
                    }
                }
            })]
        });

        await engine.ProcessFrameAsync();

        // Manual index 0 is the head joint, not the waist
        AssertNear(new Vector3(0, 2, 0), endpoint.LastDispatch[0].Position);
    }

    [Fact]
    public async Task PriorityFallback_SwitchesSourceAndCrossfadesFromPreviousOutput()
    {
        EnsureLoggerInitialized();

        var deviceA = new FakeTrackingDevice();
        var jointA = deviceA.TrackedJoints.AddAndReturn(Joint(TrackedJointType.JointSpineWaist,
            new Vector3(0, 1, 0), Quaternion.Identity));

        var deviceB = new FakeTrackingDevice();
        var jointB = deviceB.TrackedJoints.AddAndReturn(Joint(TrackedJointType.JointSpineWaist,
            new Vector3(1, 1, 0), Quaternion.Identity,
            positionConfidence: 0f, state: TrackedJointState.StateNotTracked));

        var fusion = new JointFusionConfig
        {
            Model = FusionModelType.HostPriorityFallback,
            ConfidenceThreshold = 0.5f,
            CrossfadeDurationSeconds = 0.15f,
            PositionSources =
            {
                Source("a::dev", TrackedJointType.JointSpineWaist),
                Source("b::dev", TrackedJointType.JointSpineWaist)
            },
            OrientationSources =
            {
                Source("a::dev", TrackedJointType.JointSpineWaist),
                Source("b::dev", TrackedJointType.JointSpineWaist)
            }
        };

        var endpoint = new FakeServiceEndpoint();
        var engine = new TrackingEngine(endpoint);
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices = [DeviceCfg("a::dev", deviceA), DeviceCfg("b::dev", deviceB)],
            Trackers = [Tracker(TrackerType.TrackerWaist, fusion)]
        });

        const float dt = 1f / 60f;

        // Frames 1-3: A is the confident source
        for (var i = 0; i < 3; i++)
            await engine.ProcessFrameAsync(deltaSecondsOverride: dt);
        AssertNear(0f, endpoint.LastDispatch[0].Position.X);

        // Frame 4: A drops out, B takes over - the crossfade starts from the
        // last fused output (0, 1, 0) with alpha = dt / 0.15
        jointA.TrackingState = TrackedJointState.StateNotTracked;
        jointA.PositionConfidence = 0f;
        jointB.TrackingState = TrackedJointState.StateTracked;
        jointB.PositionConfidence = 1f;

        await engine.ProcessFrameAsync(deltaSecondsOverride: dt);
        var alphaAfterSwitch = dt / 0.15f;
        AssertNear(alphaAfterSwitch, endpoint.LastDispatch[0].Position.X, 1e-3f);

        // Four more frames: elapsed = 5 * dt, alpha = 5/9 = 0.555...
        for (var i = 0; i < 4; i++)
            await engine.ProcessFrameAsync(deltaSecondsOverride: dt);
        AssertNear(5f / 9f, endpoint.LastDispatch[0].Position.X, 1e-3f);
    }

    [Fact]
    public async Task PriorityFallback_CrossfadeIsRateInvariant()
    {
        EnsureLoggerInitialized();

        async Task<float> BlendAtAsync(float rate)
        {
            var deviceA = new FakeTrackingDevice();
            var jointA = deviceA.TrackedJoints.AddAndReturn(Joint(TrackedJointType.JointSpineWaist,
                new Vector3(0, 1, 0), Quaternion.Identity));

            var deviceB = new FakeTrackingDevice();
            var jointB = deviceB.TrackedJoints.AddAndReturn(Joint(TrackedJointType.JointSpineWaist,
                new Vector3(1, 1, 0), Quaternion.Identity,
                positionConfidence: 0f, state: TrackedJointState.StateNotTracked));

            var fusion = new JointFusionConfig
            {
                Model = FusionModelType.HostPriorityFallback,
                ConfidenceThreshold = 0.5f,
                CrossfadeDurationSeconds = 0.15f,
                PositionSources =
                {
                    Source("a::dev", TrackedJointType.JointSpineWaist),
                    Source("b::dev", TrackedJointType.JointSpineWaist)
                },
                OrientationSources =
                {
                    Source("a::dev", TrackedJointType.JointSpineWaist),
                    Source("b::dev", TrackedJointType.JointSpineWaist)
                }
            };

            var endpoint = new FakeServiceEndpoint();
            var engine = new TrackingEngine(endpoint);
            engine.ApplyConfig(new TrackingEngineConfig
            {
                Devices = [DeviceCfg("a::dev", deviceA), DeviceCfg("b::dev", deviceB)],
                Trackers = [Tracker(TrackerType.TrackerWaist, fusion)]
            });

            var dt = 1f / rate;
            await engine.ProcessFrameAsync(deltaSecondsOverride: dt);

            jointA.TrackingState = TrackedJointState.StateNotTracked;
            jointA.PositionConfidence = 0f;
            jointB.TrackingState = TrackedJointState.StateTracked;
            jointB.PositionConfidence = 1f;

            // The loop's first frame IS the switch frame, and the crossfade
            // clock counts it: step until exactly 0.1 s has elapsed since
            // the switch -> 60 Hz: 6 frames, 30 Hz: 3 frames
            var frames = (int)MathF.Round(0.1f * rate);
            for (var i = 0; i < frames; i++)
                await engine.ProcessFrameAsync(deltaSecondsOverride: dt);

            return endpoint.LastDispatch[0].Position.X;
        }

        // Same wall-clock crossfade position (0.1 s -> alpha = 2/3) at both rates
        var at60 = await BlendAtAsync(60f);
        var at30 = await BlendAtAsync(30f);
        AssertNear(2f / 3f, at60, 1e-3f);
        AssertNear(at60, at30, 1e-3f);
    }

    [Fact]
    public async Task WeightedBlend_WeightsByConfidenceAndTrackingState()
    {
        EnsureLoggerInitialized();

        async Task<float> BlendXAsync(
            (float Confidence, TrackedJointState State) a,
            (float Confidence, TrackedJointState State) b)
        {
            var deviceA = new FakeTrackingDevice();
            deviceA.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist,
                new Vector3(0, 1, 0), Quaternion.Identity,
                positionConfidence: a.Confidence, state: a.State));

            var deviceB = new FakeTrackingDevice();
            deviceB.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist,
                new Vector3(2, 1, 0), Quaternion.Identity,
                positionConfidence: b.Confidence, state: b.State));

            var endpoint = new FakeServiceEndpoint();
            var engine = new TrackingEngine(endpoint);
            engine.ApplyConfig(new TrackingEngineConfig
            {
                Devices = [DeviceCfg("a::dev", deviceA), DeviceCfg("b::dev", deviceB)],
                Trackers = [Tracker(TrackerType.TrackerWaist, new JointFusionConfig
                {
                    Model = FusionModelType.HostWeightedBlend,
                    PositionSources =
                    {
                        Source("a::dev", TrackedJointType.JointSpineWaist),
                        Source("b::dev", TrackedJointType.JointSpineWaist)
                    }
                })]
            });

            await engine.ProcessFrameAsync();
            return endpoint.LastDispatch[0].Position.X;
        }

        // Both fully tracked: w = conf, mean = (0 * 1 + 2 * 0.5) / 1.5
        var trackedBlend = await BlendXAsync(
            (1f, TrackedJointState.StateTracked), (0.5f, TrackedJointState.StateTracked));
        AssertNear(2f / 3f, trackedBlend, 1e-3f);

        // B inferred: its weight drops to 0.35 * 0.5 = 0.175
        var inferredBlend = await BlendXAsync(
            (1f, TrackedJointState.StateTracked), (0.5f, TrackedJointState.StateInferred));
        AssertNear(2f * 0.175f / 1.175f, inferredBlend, 1e-3f);
    }

    [Fact]
    public async Task WeightedBlend_HemisphereAlignsNegatedQuaternions()
    {
        EnsureLoggerInitialized();

        var deviceA = new FakeTrackingDevice();
        deviceA.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist,
            new Vector3(0, 1, 0), Quaternion.Identity));

        var deviceB = new FakeTrackingDevice();
        deviceB.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist,
            new Vector3(0, 1, 0), new Quaternion(0, 0, 0, -1))); // same rotation, negated

        var endpoint = new FakeServiceEndpoint();
        var engine = new TrackingEngine(endpoint);
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices = [DeviceCfg("a::dev", deviceA), DeviceCfg("b::dev", deviceB)],
            Trackers = [Tracker(TrackerType.TrackerWaist, new JointFusionConfig
            {
                Model = FusionModelType.HostWeightedBlend,
                PositionSources =
                {
                    Source("a::dev", TrackedJointType.JointSpineWaist),
                    Source("b::dev", TrackedJointType.JointSpineWaist)
                },
                OrientationSources =
                {
                    Source("a::dev", TrackedJointType.JointSpineWaist),
                    Source("b::dev", TrackedJointType.JointSpineWaist)
                }
            })]
        });

        await engine.ProcessFrameAsync();

        // -q == q as a rotation: the blend must not average them into garbage
        var blended = endpoint.LastDispatch[0].Orientation;
        Assert.True(Quaternion.Dot(blended, Quaternion.Identity) > 0.999f,
            $"Blended orientation degenerated: {blended}");
    }

    [Fact]
    public async Task WeightedBlend_AllBelowThreshold_FallsBackToMostConfident()
    {
        EnsureLoggerInitialized();

        var deviceA = new FakeTrackingDevice();
        deviceA.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist,
            new Vector3(0, 1, 0), Quaternion.Identity, positionConfidence: 0.1f));

        var deviceB = new FakeTrackingDevice();
        deviceB.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist,
            new Vector3(2, 1, 0), Quaternion.Identity, positionConfidence: 0.3f));

        var endpoint = new FakeServiceEndpoint();
        var engine = new TrackingEngine(endpoint);
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices = [DeviceCfg("a::dev", deviceA), DeviceCfg("b::dev", deviceB)],
            Trackers = [Tracker(TrackerType.TrackerWaist, new JointFusionConfig
            {
                Model = FusionModelType.HostWeightedBlend,
                ConfidenceThreshold = 0.5f,
                PositionSources =
                {
                    Source("a::dev", TrackedJointType.JointSpineWaist),
                    Source("b::dev", TrackedJointType.JointSpineWaist)
                }
            })]
        });

        await engine.ProcessFrameAsync();

        // Everyone below the threshold: keep the single most confident source
        AssertNear(2f, endpoint.LastDispatch[0].Position.X, 1e-3f);
    }

    [Fact]
    public async Task Complementary_CorrectsImuYawDrift_IsRateInvariant()
    {
        EnsureLoggerInitialized();

        async Task<float> DriftAfter(float rate, float seconds)
        {
            // Optical source: yaw 0; IMU source: yaw -30 deg (drifted)
            var optical = new FakeTrackingDevice();
            optical.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist,
                new Vector3(1, 1, 0), Quaternion.Identity));

            var imu = new FakeTrackingDevice();
            imu.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist,
                Vector3.Zero, Quaternion.CreateFromYawPitchRoll(Deg(-30), 0f, 0f)));

            var endpoint = new FakeServiceEndpoint();
            var engine = new TrackingEngine(endpoint);
            engine.ApplyConfig(new TrackingEngineConfig
            {
                Devices = [DeviceCfg("optical::dev", optical), DeviceCfg("imu::dev", imu)],
                Trackers = [Tracker(TrackerType.TrackerWaist, new JointFusionConfig
                {
                    Model = FusionModelType.HostComplementary,
                    ComplementaryYawCorrectionRate = 0.5f,
                    PositionSources = { Source("optical::dev", TrackedJointType.JointSpineWaist) },
                    OrientationSources = { Source("imu::dev", TrackedJointType.JointSpineWaist) }
                })]
            });

            var frames = (int)(rate * seconds);
            for (var i = 0; i < frames; i++)
                await engine.ProcessFrameAsync(deltaSecondsOverride: 1f / rate);

            return Support.QuaternionYaw(endpoint.LastDispatch[0].Orientation);
        }

        // The correction is capped at 10 deg/s: 30 deg of drift corrects in
        // exactly 3 s regardless of the frame rate
        var at60 = await DriftAfter(60f, 3f);
        var at30 = await DriftAfter(30f, 3f);

        AssertNear(0f, at60, Deg(0.5f));
        AssertNear(0f, at30, Deg(0.5f));
    }

    [Fact]
    public async Task Complementary_PositionFromOptical_OrientationGateHoldsImuYaw()
    {
        EnsureLoggerInitialized();

        var optical = new FakeTrackingDevice();
        optical.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist,
            new Vector3(1, 1, 0), Quaternion.Identity,
            positionConfidence: 0.9f, orientationConfidence: 0.5f));

        var imu = new FakeTrackingDevice();
        imu.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist,
            new Vector3(9, 9, 9), Quaternion.CreateFromYawPitchRoll(Deg(-30), 0f, 0f)));

        var endpoint = new FakeServiceEndpoint();
        var engine = new TrackingEngine(endpoint);
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices = [DeviceCfg("optical::dev", optical), DeviceCfg("imu::dev", imu)],
            Trackers = [Tracker(TrackerType.TrackerWaist, new JointFusionConfig
            {
                Model = FusionModelType.HostComplementary,
                ComplementaryYawCorrectionRate = 0.5f,
                PositionSources = { Source("optical::dev", TrackedJointType.JointSpineWaist) },
                OrientationSources = { Source("imu::dev", TrackedJointType.JointSpineWaist) }
            })]
        });

        await engine.ProcessFrameAsync();

        var dispatched = endpoint.LastDispatch[0];
        AssertNear(new Vector3(1, 1, 0), dispatched.Position);

        // Optical orientation confidence 0.5 < 0.7: the yaw-correction gate
        // stays closed, so the drifted IMU orientation passes through as-is
        AssertNear(Deg(-30), Support.QuaternionYaw(dispatched.Orientation), 1e-3f);
    }

    [Fact]
    public async Task PluginNative_PerJointHandlerEvaluatesTheTracker()
    {
        EnsureLoggerInitialized();

        var device = new FakeTrackingDevice();
        device.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, new Vector3(0, 1, 0), Quaternion.Identity));

        var handler = new FakeFusionHandler
        {
            Scope = FusionScope.PerJoint,
            EvaluateJoint = joint => new JointSample
            {
                JointRole = joint,
                Position = new Vector3(5, 1, 0),
                Orientation = Quaternion.CreateFromYawPitchRoll(1f, 0f, 0f),
                PositionConfidence = 1f,
                OrientationConfidence = 1f,
                TrackingState = TrackedJointState.StateTracked
            }
        };

        var endpoint = new FakeServiceEndpoint
        {
            HeadsetPose = (Vector3.One, Quaternion.Identity)
        };

        var engine = new TrackingEngine(endpoint);
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices = [DeviceCfg("dev::one", device)],
            Trackers = [Tracker(TrackerType.TrackerWaist, new JointFusionConfig
            {
                Model = FusionModelType.PluginNative,
                PositionSources = { Source("dev::one", TrackedJointType.JointSpineWaist) },
                OrientationSources = { Source("dev::one", TrackedJointType.JointSpineWaist) }
            }, nativeHandler: handler)]
        });

        await engine.ProcessFrameAsync();

        var dispatched = Assert.Single(endpoint.LastDispatch);
        AssertNear(new Vector3(5, 1, 0), dispatched.Position);
        AssertNear(1f, Support.QuaternionYaw(dispatched.Orientation), 1e-4f);

        // The handler must receive the tracker's mapped joint as the target
        Assert.Equal(TrackedJointType.JointSpineWaist, handler.LastArgs.TargetJoint);
        Assert.Equal(Quaternion.Identity, handler.LastArgs.HmdPose!.Value.Orientation);
    }

    [Fact]
    public async Task PluginNative_UnavailableJointFallsBackNotTracked()
    {
        EnsureLoggerInitialized();

        var device = new FakeTrackingDevice();
        device.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, new Vector3(0, 1, 0), Quaternion.Identity));

        var handler = new FakeFusionHandler { Scope = FusionScope.PerJoint }; // TryEvaluateJoint: false

        var endpoint = new FakeServiceEndpoint();
        var engine = new TrackingEngine(endpoint);
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices = [DeviceCfg("dev::one", device)],
            Trackers = [Tracker(TrackerType.TrackerWaist, new JointFusionConfig
            {
                Model = FusionModelType.PluginNative,
                PositionSources = { Source("dev::one", TrackedJointType.JointSpineWaist) },
                OrientationSources = { Source("dev::one", TrackedJointType.JointSpineWaist) }
            }, nativeHandler: handler)]
        });

        await engine.ProcessFrameAsync();

        Assert.Equal(TrackedJointState.StateNotTracked, endpoint.LastDispatch[0].TrackingState);
    }

    // =====================================================================
    // Stage 4: orientation modes and relative anchors
    // =====================================================================

    [Fact]
    public async Task FollowHmdRotation_UsesOnlyTheHmdYaw()
    {
        EnsureLoggerInitialized();

        var device = new FakeTrackingDevice();
        device.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, new Vector3(0, 1, 0),
            Quaternion.CreateFromYawPitchRoll(2f, 1f, 1f)));

        var hmdOrientation = Quaternion.CreateFromYawPitchRoll(0.5f, 0.3f, 0.2f);
        var endpoint = new FakeServiceEndpoint { HeadsetPose = (Vector3.Zero, hmdOrientation) };

        var engine = new TrackingEngine(endpoint);
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices = [DeviceCfg("dev::one", device)],
            Trackers = [Tracker(TrackerType.TrackerWaist,
                Single(Source("dev::one", TrackedJointType.JointSpineWaist)),
                orientationOption: JointRotationTrackingOption.FollowHmdRotation)]
        });

        await engine.ProcessFrameAsync();

        var expected = Quaternion.CreateFromYawPitchRoll(Support.QuaternionYaw(hmdOrientation), 0f, 0f);
        var dispatched = Assert.Single(endpoint.LastDispatch);
        AssertNear(expected, dispatched.Orientation, 1e-4f);
    }

    [Fact]
    public async Task SoftwareFootOrientationV2_UsesFootAndKneePlayspacePoses()
    {
        EnsureLoggerInitialized();

        var device = new FakeTrackingDevice();
        var foot = device.TrackedJoints.AddAndReturn(Joint(TrackedJointType.JointFootLeft,
            new Vector3(0, 1, 0), Quaternion.Identity));
        device.TrackedJoints.Add(Joint(TrackedJointType.JointKneeLeft, new Vector3(0, 2, 0), Quaternion.Identity));
        // Right-side joints exist too: the tracker must pick the left ones
        device.TrackedJoints.Add(Joint(TrackedJointType.JointFootRight, new Vector3(9, 1, 9), Quaternion.Identity));
        device.TrackedJoints.Add(Joint(TrackedJointType.JointKneeRight, new Vector3(9, 2, 9), Quaternion.Identity));

        var endpoint = new FakeServiceEndpoint();
        var engine = new TrackingEngine(endpoint);
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices = [DeviceCfg("dev::one", device)],
            Trackers = [Tracker(TrackerType.TrackerLeftFoot,
                Single(Source("dev::one", TrackedJointType.JointFootLeft)),
                orientationOption: JointRotationTrackingOption.SoftwareCalculatedRotationV2)]
        });

        await engine.ProcessFrameAsync();

        var expected = Support.FeetSoftwareOrientationV2(new Vector3(0, 1, 0), new Vector3(0, 2, 0));
        var dispatched = Assert.Single(endpoint.LastDispatch);
        AssertNear(expected, dispatched.Orientation, 1e-4f);
        Assert.Equal(foot.Position, dispatched.Position); // position channel untouched
    }

    [Fact]
    public async Task SoftwareFootOrientation_UsesFootFootTipAndKnee()
    {
        EnsureLoggerInitialized();

        var device = new FakeTrackingDevice();
        device.TrackedJoints.Add(Joint(TrackedJointType.JointFootRight, new Vector3(0, 1, 0), Quaternion.Identity));
        device.TrackedJoints.Add(Joint(TrackedJointType.JointFootTipRight, new Vector3(0, 0.9f, 0.1f), Quaternion.Identity));
        device.TrackedJoints.Add(Joint(TrackedJointType.JointKneeRight, new Vector3(0, 2, 0), Quaternion.Identity));

        var endpoint = new FakeServiceEndpoint();
        var engine = new TrackingEngine(endpoint);
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices = [DeviceCfg("dev::one", device)],
            Trackers = [Tracker(TrackerType.TrackerRightFoot,
                Single(Source("dev::one", TrackedJointType.JointFootRight)),
                orientationOption: JointRotationTrackingOption.SoftwareCalculatedRotation)]
        });

        await engine.ProcessFrameAsync();

        var expected = Support.FeetSoftwareOrientation(
            new Vector3(0, 1, 0), new Vector3(0, 0.9f, 0.1f), new Vector3(0, 2, 0));
        AssertNear(expected, endpoint.LastDispatch[0].Orientation, 1e-4f);
    }

    [Fact]
    public async Task Anchor_Hmd_YawOnly_ReplacesPosition()
    {
        EnsureLoggerInitialized();

        var device = new FakeTrackingDevice();
        device.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, new Vector3(5, 5, 5), Quaternion.Identity));

        var endpoint = new FakeServiceEndpoint
        {
            HeadsetPose = (new Vector3(1, 1, 1), Quaternion.CreateFromYawPitchRoll(MathF.PI / 2, 0.3f, 0f))
        };

        var engine = new TrackingEngine(endpoint);
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices = [DeviceCfg("dev::one", device)],
            Trackers = [Tracker(TrackerType.TrackerWaist,
                Single(Source("dev::one", TrackedJointType.JointSpineWaist)),
                anchor: new RelativeAnchorConfig
                {
                    TargetKind = AnchorTargetKind.Hmd,
                    FrameMode = AnchorFrameMode.YawOnly,
                    PositionBehavior = AnchorPositionBehavior.ReplacePosition,
                    LocalOffset = new Vector3(0, 0, 0.1f)
                })]
        });

        await engine.ProcessFrameAsync();

        // Yaw-only anchor frame: only the yaw (90 deg) rotates the offset
        var expected = new Vector3(1, 1, 1) +
                       Vector3.Transform(new Vector3(0, 0, 0.1f),
                           Quaternion.CreateFromYawPitchRoll(MathF.PI / 2, 0f, 0f));
        AssertNear(expected, endpoint.LastDispatch[0].Position);
    }

    [Fact]
    public async Task Anchor_TrackerRole_ParentIsEvaluatedInTheSameFrame()
    {
        EnsureLoggerInitialized();

        var device = new FakeTrackingDevice();
        device.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist,
            new Vector3(1, 1, 1), Quaternion.CreateFromYawPitchRoll(MathF.PI / 2, 0f, 0f)));
        device.TrackedJoints.Add(Joint(TrackedJointType.JointSpineMiddle,
            new Vector3(0.5f, 1f, 0.5f), Quaternion.Identity));

        var endpoint = new FakeServiceEndpoint();
        var engine = new TrackingEngine(endpoint);

        // Config order lists the anchored child FIRST: the engine's anchor
        // ordering must still evaluate the waist parent before the chest
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices = [DeviceCfg("dev::one", device)],
            Trackers =
            [
                Tracker(TrackerType.TrackerChest,
                    Single(Source("dev::one", TrackedJointType.JointSpineMiddle)),
                    anchor: new RelativeAnchorConfig
                    {
                        TargetKind = AnchorTargetKind.TrackerRole,
                        TargetTrackerRole = TrackerType.TrackerWaist,
                        FrameMode = AnchorFrameMode.FullTransform,
                        PositionBehavior = AnchorPositionBehavior.AddRelativeToAnchor,
                        LocalOffset = new Vector3(0, 0.3f, 0)
                    }),
                Tracker(TrackerType.TrackerWaist,
                    Single(Source("dev::one", TrackedJointType.JointSpineWaist)))
            ]
        });

        await engine.ProcessFrameAsync();

        // Chest = waist pose + yaw-rotated (source + local offset)
        var expected = new Vector3(1, 1, 1) + Vector3.Transform(
            new Vector3(0.5f, 1.3f, 0.5f), Quaternion.CreateFromYawPitchRoll(MathF.PI / 2, 0f, 0f));
        var chest = endpoint.LastDispatch.Single(tracker => tracker.Role == TrackerType.TrackerChest);
        AssertNear(expected, chest.Position);
    }

    [Fact]
    public void Anchor_Cycle_IsRejectedByApplyConfig()
    {
        EnsureLoggerInitialized();

        var engine = new TrackingEngine(new FakeServiceEndpoint());
        var anchorToChest = new RelativeAnchorConfig
        {
            TargetKind = AnchorTargetKind.TrackerRole,
            TargetTrackerRole = TrackerType.TrackerChest
        };
        var anchorToWaist = new RelativeAnchorConfig
        {
            TargetKind = AnchorTargetKind.TrackerRole,
            TargetTrackerRole = TrackerType.TrackerWaist
        };

        Assert.Throws<InvalidOperationException>(() => engine.ApplyConfig(new TrackingEngineConfig
        {
            Trackers =
            [
                Tracker(TrackerType.TrackerWaist, anchor: anchorToChest),
                Tracker(TrackerType.TrackerChest, anchor: anchorToWaist)
            ]
        }));
    }

    [Fact]
    public async Task Anchor_LeftController_UsesTheEndpointTrackerPose()
    {
        EnsureLoggerInitialized();

        var device = new FakeTrackingDevice();
        device.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, new Vector3(5, 5, 5), Quaternion.Identity));

        var controllerPose = new TrackerBase
        {
            Serial = "vive_controller_left",
            Role = TrackerType.TrackerLeftHand,
            Position = new Vector3(2, 2, 2),
            Orientation = Quaternion.Identity
        };

        var endpoint = new FakeServiceEndpoint();
        endpoint.TrackerPoses["vive_tracker_left_hand"] = controllerPose;

        var engine = new TrackingEngine(endpoint);
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices = [DeviceCfg("dev::one", device)],
            Trackers = [Tracker(TrackerType.TrackerWaist,
                Single(Source("dev::one", TrackedJointType.JointSpineWaist)),
                anchor: new RelativeAnchorConfig
                {
                    TargetKind = AnchorTargetKind.LeftController,
                    FrameMode = AnchorFrameMode.PositionOnly,
                    PositionBehavior = AnchorPositionBehavior.ReplacePosition
                })]
        });

        await engine.ProcessFrameAsync();

        AssertNear(new Vector3(2, 2, 2), endpoint.LastDispatch[0].Position);
    }

    // =====================================================================
    // Engine integration: dispatch, filters, physics, replay, handoffs
    // =====================================================================

    [Fact]
    public async Task ProcessFrame_DispatchesCalibratedTrackers_AndPublishesSnapshot()
    {
        EnsureLoggerInitialized();

        var device = new FakeTrackingDevice();
        var joint = device.TrackedJoints.AddAndReturn(Joint(TrackedJointType.JointSpineWaist,
            new Vector3(-1, -1, -3), Quaternion.CreateFromYawPitchRoll(0.25f, 0f, 0f)));

        var endpoint = new FakeServiceEndpoint();
        var engine = new TrackingEngine(endpoint);
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices = [DeviceCfg("dev::one", device)],
            Trackers = [Tracker(TrackerType.TrackerWaist,
                Single(Source("dev::one", TrackedJointType.JointSpineWaist)))],
            Calibrations = new Dictionary<string, CalibrationRecord>(StringComparer.OrdinalIgnoreCase)
            {
                ["dev::one"] = new()
                {
                    Rotation = Quaternion.CreateFromYawPitchRoll(MathF.PI / 2, 0f, 0f),
                    Translation = new Vector3(0.1f, 0.2f, 0.3f),
                    Origin = new Vector3(1, 2, 3)
                }
            }
        });

        // Frame 1
        await engine.ProcessFrameAsync();
        Assert.Equal(1, endpoint.Heartbeats);
        Assert.Equal(1, endpoint.DispatchCalls);

        var snapshot = engine.CurrentSnapshot;
        Assert.NotNull(snapshot);
        Assert.Equal("dev::one", snapshot!.Devices[0].DeviceKey);
        Assert.Equal(1, snapshot.Devices[0].JointCount);
        Assert.False(snapshot.Devices[0].IsFlipped);

        // Raw == output: filters are off for this tracker
        var pose = snapshot.Trackers[0];
        AssertNear(pose.RawPosition, pose.OutputPosition, 1e-6f);

        // Frame 2 (a fresh device update): the per-device FPS estimate kicks in
        joint.Position = new Vector3(-1, -1, -3.1f);
        await engine.ProcessFrameAsync();

        Assert.Equal(2, endpoint.Heartbeats);
        Assert.True(engine.CurrentSnapshot!.Devices[0].EstimatedFps > 0f,
            "FPS estimate should be positive after two device updates");
    }

    [Fact]
    public async Task PositionLerpFilter_ConvergesTowardTheTarget_IsRateInvariant()
    {
        EnsureLoggerInitialized();

        async Task<float> StepResponse(float rate)
        {
            var device = new FakeTrackingDevice();
            var joint = device.TrackedJoints.AddAndReturn(Joint(TrackedJointType.JointSpineWaist,
                new Vector3(0, 1, 0), Quaternion.Identity));

            var endpoint = new FakeServiceEndpoint();
            var engine = new TrackingEngine(endpoint);
            engine.ApplyConfig(new TrackingEngineConfig
            {
                Devices = [DeviceCfg("dev::one", device)],
                Trackers = [Tracker(TrackerType.TrackerWaist,
                    Single(Source("dev::one", TrackedJointType.JointSpineWaist)),
                    positionFilter: JointPositionTrackingOption.PositionTrackingFilterLerp)]
            });

            var dt = 1f / rate;

            // First frame: filter passthrough
            await engine.ProcessFrameAsync(deltaSecondsOverride: dt);

            // The source jumps to (1, 1, 0); blend exactly 1/60 s of wall time
            joint.Position = new Vector3(1, 1, 0);
            var frames = (int)MathF.Round(rate / 60f);
            for (var i = 0; i < frames; i++)
                await engine.ProcessFrameAsync(deltaSecondsOverride: dt);

            return endpoint.LastDispatch[0].Position.X;
        }

        // 1/60 s of LERP toward a step: 1 - e^(-(1/60) / tau) at any frame rate
        var at60 = await StepResponse(60f);
        var at120 = await StepResponse(120f);

        var expected = 1f - MathF.Exp(-(1f / 60f) / TrackingMath.LerpTauSeconds);
        AssertNear(expected, at60, 1e-4f);
        AssertNear(at60, at120, 1e-5f);
    }

    [Fact]
    public async Task PhysicsOverride_CopiesTheSourceJointDerivatives()
    {
        EnsureLoggerInitialized();

        var device = new FakeTrackingDevice { IsPhysicsOverrideEnabled = true };
        var joint = device.TrackedJoints.AddAndReturn(Joint(TrackedJointType.JointSpineWaist,
            new Vector3(0, 1, 0), Quaternion.Identity));
        joint.Velocity = new Vector3(1, 2, 3);
        joint.Acceleration = new Vector3(0.1f, 0.2f, 0.3f);
        joint.AngularVelocity = new Vector3(0.01f, 0.02f, 0.03f);
        joint.AngularAcceleration = new Vector3(0.001f, 0.002f, 0.003f);

        var endpoint = new FakeServiceEndpoint();
        var engine = new TrackingEngine(endpoint);
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices = [DeviceCfg("dev::one", device)],
            Trackers = [Tracker(TrackerType.TrackerWaist,
                Single(Source("dev::one", TrackedJointType.JointSpineWaist)))]
        });

        await engine.ProcessFrameAsync();

        var dispatched = Assert.Single(endpoint.LastDispatch);
        Assert.Equal(new Vector3(1, 2, 3), dispatched.Velocity);
        Assert.Equal(new Vector3(0.1f, 0.2f, 0.3f), dispatched.Acceleration);
        Assert.Equal(new Vector3(0.01f, 0.02f, 0.03f), dispatched.AngularVelocity);
        Assert.Equal(new Vector3(0.001f, 0.002f, 0.003f), dispatched.AngularAcceleration);
    }

    [Fact]
    public async Task ReplayOverride_ReplacesJointsAndDispatchedTrackers()
    {
        EnsureLoggerInitialized();

        var device = new FakeTrackingDevice();
        device.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, new Vector3(0, 1, 0), Quaternion.Identity));

        var replayJoints = new List<TrackedJoint>
        {
            Joint(TrackedJointType.JointSpineWaist, new Vector3(0, 9, 0), Quaternion.Identity)
        };

        var replay = new FakeReplayOverrideSource
        {
            JointOverride = (key, fallback) => key == "dev::one" ? replayJoints : fallback,
            TrackerOverride = trackers => trackers.Select(tracker => new TrackerBase
            {
                Serial = "AME-REPLAY",
                Role = tracker.Role,
                ConnectionState = tracker.ConnectionState,
                TrackingState = tracker.TrackingState,
                Position = tracker.Position,
                Orientation = tracker.Orientation,
                Velocity = tracker.Velocity,
                Acceleration = tracker.Acceleration,
                AngularVelocity = tracker.AngularVelocity,
                AngularAcceleration = tracker.AngularAcceleration
            }).ToList()
        };

        var endpoint = new FakeServiceEndpoint();
        var engine = new TrackingEngine(endpoint, replayOverride: replay);
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices = [DeviceCfg("dev::one", device)],
            Trackers = [Tracker(TrackerType.TrackerWaist,
                Single(Source("dev::one", TrackedJointType.JointSpineWaist)))]
        });

        await engine.ProcessFrameAsync();

        // The device's joint snapshot was replaced by the recording...
        Assert.Contains("dev::one", replay.JointKeys);
        AssertNear(new Vector3(0, 9, 0), endpoint.LastDispatch[0].Position);

        // ...and the dispatched tracker list was replaced too
        Assert.Equal("AME-REPLAY", endpoint.LastDispatch[0].Serial);
        Assert.Equal(1, replay.TrackerCalls);
    }

    [Fact]
    public async Task HandoffRule_InjectsOverrideCommandsThroughTheInterceptSink()
    {
        EnsureLoggerInitialized();

        var rawDevice = new FakeTrackingDevice();
        rawDevice.TrackedJoints.Add(Joint(TrackedJointType.JointManual,
            new Vector3(0, 1, 0), Quaternion.Identity, positionConfidence: 0.6f));

        var auxDevice = new FakeTrackingDevice();
        auxDevice.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist,
            new Vector3(0, 1, 0), Quaternion.Identity));

        var sink = new FakePoseInterceptSink();
        sink.RuntimeIds["openvr::role::LeftController"] = 7;

        var endpoint = new FakeServiceEndpoint();
        var engine = new TrackingEngine(endpoint, interceptSink: sink);
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices = [DeviceCfg("raw::dev", rawDevice), DeviceCfg("aux::dev", auxDevice)],
            HandoffRules =
            [
                new EngineHandoffRule
                {
                    TargetKey = "openvr::role::LeftController",
                    RawDeviceKey = "raw::dev",
                    AuxiliarySource = Source("aux::dev", TrackedJointType.JointSpineWaist),
                    RawStatusMapper = _ => (RawTrackingResult.FallbackRotationOnly, false)
                }
            ]
        });

        // Takeover frame: the command starts at blend 0 (passthrough)
        await engine.ProcessFrameAsync(deltaSecondsOverride: 1f / 60f);
        var first = Assert.Single(sink.WrittenCommands);
        Assert.Equal(7u, first.RuntimeDeviceId);
        Assert.Equal(0f, first.BlendAlpha);
        AssertNear(new Vector3(0, 1, 0), first.PositionRawWorld);

        // Second frame: the blend ramps in
        await engine.ProcessFrameAsync(deltaSecondsOverride: 1f / 60f);
        var second = sink.WrittenCommands[^1];
        Assert.True(second.BlendAlpha > 0f, $"Blend alpha should ramp, got {second.BlendAlpha}");
        Assert.True(second.ForceValid);
        AssertNear(new Vector3(0, 1, 0), second.PositionRawWorld);

        // The handoff diagnostics made it into the frame snapshot
        var diagnostics = engine.CurrentSnapshot!.Handoffs;
        Assert.Contains(diagnostics, pair => pair.TargetKey == "openvr::role::LeftController"
                                             && pair.State == HandoffState.ActiveHandoff);
    }

    [Fact]
    public async Task MissingSource_TrackerIsNotTracked_ButStillDispatched()
    {
        EnsureLoggerInitialized();

        var device = new FakeTrackingDevice();
        device.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, new Vector3(0, 1, 0), Quaternion.Identity));

        var endpoint = new FakeServiceEndpoint();
        var engine = new TrackingEngine(endpoint);
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices = [DeviceCfg("dev::one", device)],
            Trackers = [Tracker(TrackerType.TrackerWaist,
                Single(Source("ghost::dev", TrackedJointType.JointSpineWaist)))]
        });

        await engine.ProcessFrameAsync();

        var dispatched = Assert.Single(endpoint.LastDispatch);
        Assert.Equal(TrackedJointState.StateNotTracked, dispatched.TrackingState);
        Assert.Equal(Vector3.Zero, dispatched.Position);
        Assert.Equal(TrackerType.TrackerWaist, dispatched.Role);
    }

    // =====================================================================
    // Stage 3A: device-level native fusion (DeviceFullSkeleton)
    // =====================================================================

    [Fact]
    public async Task DeviceFusion_FusesIntoTheTargetSkeleton_BeforeCalibration()
    {
        EnsureLoggerInitialized();

        var source = new FakeTrackingDevice();
        source.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, new Vector3(4, 4, 4), Quaternion.Identity));

        var target = new FakeTrackingDevice();
        target.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, new Vector3(0, 0, 0), Quaternion.Identity));

        var handler = new FakeFusionHandler
        {
            Scope = FusionScope.DeviceFullSkeleton,
            OnUpdate = _ => target.TrackedJoints[0].Position = new Vector3(0, 2, 0)
        };

        var endpoint = new FakeServiceEndpoint
        {
            HeadsetPose = (Vector3.One, Quaternion.Identity)
        };

        var engine = new TrackingEngine(endpoint);
        engine.ApplyConfig(new TrackingEngineConfig
        {
            Devices =
            [
                DeviceCfg("target::dev", target, fusionHandler: handler, fusionSources: ["source::dev"]),
                DeviceCfg("source::dev", source)
            ],
            Trackers = [Tracker(TrackerType.TrackerWaist,
                Single(Source("target::dev", TrackedJointType.JointSpineWaist)))],
            Calibrations = new Dictionary<string, CalibrationRecord>(StringComparer.OrdinalIgnoreCase)
            {
                ["target::dev"] = new() { Translation = new Vector3(0, 5, 0) }
            }
        });

        await engine.ProcessFrameAsync();

        // The handler wrote (0, 2, 0) into the target's live skeleton; the
        // engine must refresh from it and apply the calibration on top
        Assert.Equal(1, handler.UpdateCalls);
        var dispatched = Assert.Single(endpoint.LastDispatch);
        AssertNear(new Vector3(0, 7, 0), dispatched.Position);

        // FusionUpdateArgs carried the frame timing and the HMD pose
        Assert.Null(handler.LastArgs.TargetJoint); // DeviceFullSkeleton scope
        Assert.Equal(Quaternion.Identity, handler.LastArgs.HmdPose!.Value.Orientation);
        Assert.True(handler.LastArgs.FrameTimestampUs > 0);
    }

    // =====================================================================
    // Stage 3C: the handoff state machine (direct, explicit frame deltas)
    // =====================================================================

    private static TrackingHandoffManager Manager(TrackingHandoffConfig timing = null)
    {
        var manager = new TrackingHandoffManager();
        manager.ApplyRules([new HandoffTargetRule(
            "target",
            PoseOverrideChannels.Position | PoseOverrideChannels.Velocity | PoseOverrideChannels.Validity,
            timing ?? new TrackingHandoffConfig())]);
        return manager;
    }

    private static PoseOverrideCommand? Evaluate(
        TrackingHandoffManager manager,
        JointSample raw, int result, bool poseValid,
        JointSample? auxiliary, float deltaSeconds,
        string targetKey = "target", uint runtimeDeviceId = 1) =>
        manager.Evaluate(targetKey, runtimeDeviceId, new HandoffFrameInput
        {
            RawSample = raw,
            RawTrackingResult = result,
            RawPoseValid = poseValid,
            AuxiliarySample = auxiliary,
            DeltaTimeSeconds = deltaSeconds
        });

    private static JointSample Sample(Vector3 position, Quaternion orientation,
        float positionConfidence = 1f, float orientationConfidence = 1f,
        TrackedJointState state = TrackedJointState.StateTracked) => new()
    {
        JointRole = TrackedJointType.JointManual,
        Position = position,
        Orientation = orientation,
        PositionConfidence = positionConfidence,
        OrientationConfidence = orientationConfidence,
        TrackingState = state
    };

    [Fact]
    public void Handoff_NativeState_PassesThroughWithoutCommands()
    {
        var manager = Manager();
        var raw = Sample(new Vector3(1, 1, 1), Quaternion.Identity, positionConfidence: 1f);
        var aux = Sample(new Vector3(0, 1, 0), Quaternion.Identity, positionConfidence: 0.9f);

        var command = Evaluate(manager, raw, RawTrackingResult.RunningOk, true, aux, 1f / 60f);
        Assert.Null(command);

        var diagnostics = manager.GetDiagnostics();
        Assert.Contains(diagnostics, pair => pair.TargetKey == "target" && pair.State == HandoffState.Native);
    }

    [Fact]
    public void Handoff_FallbackRotationOnly_TakesOverImmediately()
    {
        var manager = Manager();
        var raw = Sample(new Vector3(1, 1, 1), Quaternion.Identity, positionConfidence: 0.6f);
        var aux = Sample(new Vector3(0, 1, 0), Quaternion.Identity, positionConfidence: 0.9f);

        // 300 (rotation-only fallback) with a healthy auxiliary: takeover now,
        // starting from blend 0 - the ramp builds from the next frame
        var takeover = Evaluate(manager, raw, RawTrackingResult.FallbackRotationOnly, false, aux, 1f / 60f);
        Assert.NotNull(takeover);
        Assert.Equal(0f, takeover!.Value.BlendAlpha);
        AssertNear(new Vector3(0, 1, 0), takeover.Value.PositionRawWorld);

        // No hand offset was calibrated (raw confidence < 0.9), so the
        // composed position is exactly the auxiliary pose
        var next = Evaluate(manager, raw, RawTrackingResult.FallbackRotationOnly, false, aux, 1f / 60f);
        Assert.NotNull(next);
        AssertNear(1f / 60f / 0.12f, next!.Value.BlendAlpha, 1e-4f);
        AssertNear(new Vector3(0, 1, 0), next.Value.PositionRawWorld);
        Assert.True(next.Value.ForceValid);
    }

    [Fact]
    public void Handoff_HandOffsetEma_ComposesTheAuxiliaryPoseInRawLocalSpace()
    {
        var manager = Manager();

        // Frame 1: both poses confident -> the raw-local offset is calibrated
        // (raw - aux expressed in the raw orientation's local frame)
        var rawUpright = Sample(new Vector3(1, 1, 0), Quaternion.Identity, positionConfidence: 0.95f);
        var aux = Sample(new Vector3(0, 1, 0), Quaternion.Identity, positionConfidence: 0.8f);
        Assert.Null(Evaluate(manager, rawUpright, RawTrackingResult.RunningOk, true, aux, 1f / 60f));

        // Frame 2: the raw device rotated 90 deg and moved with it; the offset
        // (1, 0, 0) in its local frame composes to exactly the raw position.
        // The rotation-only fallback triggers the takeover in the same frame.
        var yaw90 = Quaternion.CreateFromYawPitchRoll(MathF.PI / 2, 0f, 0f);
        var rawRotated = Sample(
            new Vector3(0, 1, -1), yaw90, positionConfidence: 0.95f);

        var command = Evaluate(manager, rawRotated,
            RawTrackingResult.FallbackRotationOnly, false, aux, 1f / 60f);

        Assert.NotNull(command);
        AssertNear(new Vector3(0, 1, -1), command!.Value.PositionRawWorld, 1e-4f);
    }

    [Fact]
    public void Handoff_DropoutCounter_RequiresConsecutiveFrames()
    {
        var timing = new TrackingHandoffConfig { DropoutConsecutiveFrames = 2 };
        var manager = Manager(timing);

        var raw = Sample(Vector3.One, Quaternion.Identity, positionConfidence: 0.3f);
        var aux = Sample(Vector3.One, Quaternion.Identity, positionConfidence: 0.9f);

        // One low-confidence frame (result is OK, not the fallback code)
        Assert.Null(Evaluate(manager, raw, RawTrackingResult.RunningOk, true, aux, 1f / 60f));

        // The second consecutive one trips the takeover
        var command = Evaluate(manager, raw, RawTrackingResult.RunningOk, true, aux, 1f / 60f);
        Assert.NotNull(command);
    }

    [Fact]
    public void Handoff_DropoutCounter_ResetsOnAGoodFrame()
    {
        var timing = new TrackingHandoffConfig { DropoutConsecutiveFrames = 2 };
        var manager = Manager(timing);

        var bad = Sample(Vector3.One, Quaternion.Identity, positionConfidence: 0.3f);
        var good = Sample(Vector3.One, Quaternion.Identity, positionConfidence: 0.95f);
        var aux = Sample(Vector3.One, Quaternion.Identity, positionConfidence: 0.9f);

        Assert.Null(Evaluate(manager, bad, RawTrackingResult.RunningOk, true, aux, 1f / 60f)); // count 1
        Assert.Null(Evaluate(manager, good, RawTrackingResult.RunningOk, true, aux, 1f / 60f)); // reset
        Assert.Null(Evaluate(manager, bad, RawTrackingResult.RunningOk, true, aux, 1f / 60f)); // count 1
        Assert.Null(Evaluate(manager, good, RawTrackingResult.RunningOk, true, aux, 1f / 60f)); // reset
    }

    [Fact]
    public void Handoff_RecoveryHold_ThenBlendRampsBackToNative()
    {
        var timing = new TrackingHandoffConfig
        {
            CrossfadeInSeconds = 0.12f,
            CrossfadeOutSeconds = 0.20f,
            RecoveryHoldSeconds = 0.15f
        };
        var manager = Manager(timing);
        const float dt = 0.05f;

        var raw = Sample(Vector3.One, Quaternion.Identity, positionConfidence: 0.6f);
        var aux = Sample(Vector3.Zero, Quaternion.Identity, positionConfidence: 0.9f);

        // Takeover
        Assert.NotNull(Evaluate(manager, raw, RawTrackingResult.FallbackRotationOnly, false, aux, dt));

        // Three continuous OK frames reach the 0.15 s hold -> Recovering
        var recovered = Sample(Vector3.One, Quaternion.Identity, positionConfidence: 0.95f);
        for (var i = 0; i < 3; i++)
            Assert.NotNull(Evaluate(manager, recovered, RawTrackingResult.RunningOk, true, aux, dt));

        var state = manager.GetDiagnostics().Single(pair => pair.TargetKey == "target");
        Assert.Equal(HandoffState.Recovering, state.State);
        AssertNear(1f, state.BlendAlpha, 1e-4f); // ramped fully in first

        // The blend ramps back out at CrossfadeOutSeconds, then goes native
        for (var i = 0; i < 3; i++)
            Assert.NotNull(Evaluate(manager, recovered, RawTrackingResult.RunningOk, true, aux, dt));

        state = manager.GetDiagnostics().Single(pair => pair.TargetKey == "target");
        AssertNear(0.25f, state.BlendAlpha, 1e-4f); // 1.0 - 3 * (0.05 / 0.20)

        var native = Evaluate(manager, recovered, RawTrackingResult.RunningOk, true, aux, dt);
        Assert.Null(native); // alpha hit zero: back to passthrough
        Assert.Equal(HandoffState.Native,
            manager.GetDiagnostics().Single(pair => pair.TargetKey == "target").State);
    }

    [Fact]
    public void Handoff_RecoveryHold_ResetsOnABadFrame()
    {
        var timing = new TrackingHandoffConfig
        {
            CrossfadeInSeconds = 0.12f,
            CrossfadeOutSeconds = 0.20f,
            RecoveryHoldSeconds = 0.15f
        };
        var manager = Manager(timing);
        const float dt = 0.05f;

        var raw = Sample(Vector3.One, Quaternion.Identity, positionConfidence: 0.6f);
        var badRaw = Sample(Vector3.One, Quaternion.Identity, positionConfidence: 0.3f);
        var aux = Sample(Vector3.Zero, Quaternion.Identity, positionConfidence: 0.9f);

        Assert.NotNull(Evaluate(manager, raw, RawTrackingResult.FallbackRotationOnly, false, aux, dt));

        // 0.10 s of continuous OK, then a bad frame resets the hold timer
        for (var i = 0; i < 2; i++)
            Assert.NotNull(Evaluate(manager, raw, RawTrackingResult.RunningOk, true, aux, dt));
        Assert.NotNull(Evaluate(manager, badRaw, RawTrackingResult.RunningOk, true, aux, dt));

        // Another 0.10 s is NOT enough anymore: still in ActiveHandoff
        for (var i = 0; i < 2; i++)
            Assert.NotNull(Evaluate(manager, raw, RawTrackingResult.RunningOk, true, aux, dt));
        Assert.Equal(HandoffState.ActiveHandoff,
            manager.GetDiagnostics().Single(pair => pair.TargetKey == "target").State);

        // The full continuous 0.15 s finally releases
        Assert.NotNull(Evaluate(manager, raw, RawTrackingResult.RunningOk, true, aux, dt));
        Assert.Equal(HandoffState.Recovering,
            manager.GetDiagnostics().Single(pair => pair.TargetKey == "target").State);
    }

    [Fact]
    public void Handoff_DualLoss_RampsBackToTheNativePose()
    {
        var timing = new TrackingHandoffConfig
        {
            CrossfadeInSeconds = 0.12f,
            CrossfadeOutSeconds = 0.20f,
            OpticalLossGraceSeconds = 0.30f
        };
        var manager = Manager(timing);
        const float dt = 0.1f;

        var raw = Sample(Vector3.One, Quaternion.Identity, positionConfidence: 0.6f);
        var aux = Sample(Vector3.Zero, Quaternion.Identity, positionConfidence: 0.9f);
        var lostAux = Sample(Vector3.Zero, Quaternion.Identity, positionConfidence: 0f);

        // Takeover, then the auxiliary drops too
        Assert.NotNull(Evaluate(manager, raw, RawTrackingResult.FallbackRotationOnly, false, aux, dt));

        // 0.30 s of dual loss is still within the grace period
        for (var i = 0; i < 3; i++)
            Assert.NotNull(Evaluate(manager, raw, RawTrackingResult.FallbackRotationOnly, false, lostAux, dt));
        Assert.Equal(HandoffState.ActiveHandoff,
            manager.GetDiagnostics().Single(pair => pair.TargetKey == "target").State);

        // The 4th frame exceeds the grace: hand back to the controller's pose
        Assert.NotNull(Evaluate(manager, raw, RawTrackingResult.FallbackRotationOnly, false, lostAux, dt));
        var recovering = manager.GetDiagnostics().Single(pair => pair.TargetKey == "target");
        Assert.Equal(HandoffState.Recovering, recovering.State);
        AssertNear(1f, recovering.BlendAlpha, 1e-4f); // ramped fully in before the loss

        // The blend ramps back out even though the raw stays in fallback
        Assert.NotNull(Evaluate(manager, raw, RawTrackingResult.FallbackRotationOnly, false, lostAux, dt));
        Assert.Null(Evaluate(manager, raw, RawTrackingResult.FallbackRotationOnly, false, lostAux, dt));
        Assert.Equal(HandoffState.Native,
            manager.GetDiagnostics().Single(pair => pair.TargetKey == "target").State);
    }

    [Fact]
    public void Handoff_TransitionsAreRateInvariantInWallClockTime()
    {
        float TimeToRecovering(float rate)
        {
            var timing = new TrackingHandoffConfig
            {
                CrossfadeInSeconds = 0.12f,
                CrossfadeOutSeconds = 0.20f,
                RecoveryHoldSeconds = 0.15f
            };
            var manager = Manager(timing);
            var dt = 1f / rate;

            var raw = Sample(Vector3.One, Quaternion.Identity, positionConfidence: 0.6f);
            var recovered = Sample(Vector3.One, Quaternion.Identity, positionConfidence: 0.95f);
            var aux = Sample(Vector3.Zero, Quaternion.Identity, positionConfidence: 0.9f);

            Evaluate(manager, raw, RawTrackingResult.FallbackRotationOnly, false, aux, dt);

            var frames = 0;
            while (frames < 1000)
            {
                frames++;
                Evaluate(manager, recovered, RawTrackingResult.RunningOk, true, aux, dt);

                if (manager.GetDiagnostics().Single(pair => pair.TargetKey == "target").State
                    == HandoffState.Recovering)
                    return frames * dt;
            }

            return float.NaN; // never recovered
        }

        var at30 = TimeToRecovering(30f);
        var at60 = TimeToRecovering(60f);
        var at120 = TimeToRecovering(120f);

        Assert.False(float.IsNaN(at30) || float.IsNaN(at60) || float.IsNaN(at120),
            $"Recovery never happened: 30Hz={at30}, 60Hz={at60}, 120Hz={at120}");

        // The recovery hold is a wall-clock duration: the observed time may
        // overshoot by at most one frame period of the slower rate
        Assert.True(at60 >= 0.15f - 1e-4f, $"60 Hz recovered too early: {at60}");
        AssertNear(at60, at120, 1f / 60f);
        Assert.True(MathF.Abs(at30 - at60) <= 1f / 30f + 1e-4f,
            $"30 Hz ({at30}) vs 60 Hz ({at60}) differ by more than one 30 Hz frame");
    }

    // =====================================================================
    // Fakes
    // =====================================================================

    private sealed class FakeTrackingDevice : ITrackingDevice
    {
        public ObservableCollection<TrackedJoint> TrackedJoints { get; } = new();

        public bool IsInitialized { get; set; }
        public bool IsSkeletonTracked { get; set; }
        public bool IsPositionFilterBlockingEnabled { get; set; }
        public bool IsPhysicsOverrideEnabled { get; set; }
        public bool IsSelfUpdateEnabled => false;
        public bool IsFlipSupported => true;
        public bool IsAppOrientationSupported => false;
        public object SettingsInterfaceRoot => new();
        public int DeviceStatus => 0;
        public string DeviceStatusString => "OK";
        public Uri ErrorDocsUri => new("https://example.org/docs");
        public string Serial => "fake";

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

    private sealed class FakeServiceEndpoint : IServiceEndpoint
    {
        public int Heartbeats { get; private set; }
        public int DispatchCalls { get; private set; }
        public List<TrackerBase> LastDispatch { get; private set; } = new();

        public Dictionary<string, TrackerBase> TrackerPoses { get; } = new(StringComparer.OrdinalIgnoreCase);

        public (Vector3 Position, Quaternion Orientation)? HeadsetPose { get; set; }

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
            Heartbeats++;
        }

        public Task Initialize() => Task.CompletedTask;
        public Task Shutdown() => Task.CompletedTask;

        public void DisplayToast((string Title, string Text) message)
        {
        }

        public bool? RequestServiceRestart(string reason, bool wantReply = false) => null;

        public TrackerBase GetTrackerPose(string contains, bool canBeFromAmethyst = true)
            => TrackerPoses.TryGetValue(contains, out var pose) ? pose : null!;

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

        public Task<(int Status, string StatusMessage, long PingTime)> TestConnection()
            => Task.FromResult((0, "OK", 0L));

        public Task ProcessKeyInput(IKeyInputAction action, object data,
            TrackerType? receiver, CancellationToken? token = null) => Task.CompletedTask;
    }

    private sealed class FakePoseInterceptSink : IPoseInterceptSink
    {
        public bool IsInterceptAvailable { get; set; } = true;
        public Dictionary<string, uint> RuntimeIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<PoseOverrideCommand> WrittenCommands { get; } = new();
        public int WriteCalls { get; private set; }

        public IReadOnlyList<InterceptableDeviceInfo> GetInterceptableDevices() => [];

        public bool TryResolveRuntimeDeviceId(string targetKey, out uint runtimeDeviceId)
            => RuntimeIds.TryGetValue(targetKey, out runtimeDeviceId);

        public ITrackingDeviceProvider RawDevicesTap => null!;

        public Task<bool> SetInterceptEnabledAsync(uint runtimeDeviceId, bool enabled, CancellationToken ct = default)
            => Task.FromResult(true);

        public void WritePoseOverrides(ReadOnlySpan<PoseOverrideCommand> commands)
        {
            WriteCalls++;
            WrittenCommands.AddRange(commands.ToArray());
        }
    }

    private sealed class FakeReplayOverrideSource : IReplayOverrideSource
    {
        public Func<string, List<TrackedJoint>, List<TrackedJoint>> JointOverride { get; set; }
        public Func<List<TrackerBase>, List<TrackerBase>> TrackerOverride { get; set; }

        public List<string> JointKeys { get; } = new();
        public int TrackerCalls { get; private set; }

        public List<TrackedJoint> GetJointsOr(string deviceKey, List<TrackedJoint> fallback)
        {
            JointKeys.Add(deviceKey);
            return JointOverride?.Invoke(deviceKey, fallback) ?? fallback;
        }

        public List<TrackerBase> GetTrackersOr(List<TrackerBase> fallback)
        {
            TrackerCalls++;
            return TrackerOverride?.Invoke(fallback) ?? fallback;
        }

        public bool GetTrackingStateOr(string deviceKey, bool fallback) => fallback;
    }

    private sealed class FakeFusionHandler : IFusionHandler
    {
        public required FusionScope Scope { get; init; }
        public Func<TrackedJointType, JointSample> EvaluateJoint { get; set; }
        public Action<FusionUpdateArgs> OnUpdate { get; set; }

        public FusionUpdateArgs LastArgs { get; private set; }
        public int UpdateCalls { get; private set; }

        public string FusionId => "fake-fusion";
        public string DisplayName => "Fake fusion";
        public object SettingsInterfaceRoot => null;

        public FusionCompatibility CheckCompatibility(ITrackingDevice candidate, DeviceIdentity candidateIdentity)
            => new(FusionSupportLevel.Supported);

        public void AttachSource(ITrackingDevice sourceDevice, IFusionSourceContext sourceContext)
        {
        }

        public void DetachSource(ITrackingDevice sourceDevice)
        {
        }

        public void OnFusionUpdate(in FusionUpdateArgs args)
        {
            UpdateCalls++;
            LastArgs = args;
            OnUpdate?.Invoke(args);
        }

        public bool TryEvaluateJoint(TrackedJointType joint, out JointSample fusedSample)
        {
            if (EvaluateJoint is not null)
            {
                fusedSample = EvaluateJoint(joint);
                return true;
            }

            fusedSample = default;
            return false;
        }
    }

    // =====================================================================
    // Helpers
    // =====================================================================

    private static float Deg(float degrees) => degrees * MathF.PI / 180f;

    private static void AssertNear(float expected, float actual, float tolerance = 1e-4f, string message = null)
        => Assert.True(MathF.Abs(expected - actual) < tolerance,
            message ?? $"Expected {expected}, got {actual}");

    private static void AssertNear(Vector3 expected, Vector3 actual, float tolerance = 1e-4f, string message = null)
        => Assert.True((expected - actual).Length() < tolerance,
            message ?? $"Expected {expected}, got {actual}");

    private static void AssertNear(Quaternion expected, Quaternion actual, float tolerance = 1e-4f)
        => Assert.True(MathF.Abs(Quaternion.Dot(expected, actual)) > 1f - tolerance,
            $"Expected {expected}, got {actual}");

    private static TrackedJoint Joint(TrackedJointType role, Vector3 position, Quaternion orientation,
        float positionConfidence = 1f, float orientationConfidence = 1f,
        TrackedJointState state = TrackedJointState.StateTracked) => new()
    {
        Name = role.ToString(),
        Role = role,
        Position = position,
        Orientation = orientation,
        PositionConfidence = positionConfidence,
        OrientationConfidence = orientationConfidence,
        TrackingState = state
    };

    private static EngineDeviceConfig DeviceCfg(
        string key, ITrackingDevice device,
        bool flipEnabled = false, string externalFlipSource = null,
        IFusionHandler fusionHandler = null, params string[] fusionSources) => new()
    {
        DeviceKey = key,
        Device = device,
        FlipEnabled = flipEnabled,
        ExternalFlipEnabled = externalFlipSource is not null,
        ExternalFlipSourceDeviceKey = externalFlipSource,
        DeviceFusionHandler = fusionHandler,
        FusionSourceDeviceKeys = fusionSources
    };

    private static JointSourceRef Source(string deviceKey, TrackedJointType role, float weight = 1f)
    {
        var separator = deviceKey.IndexOf("::", StringComparison.Ordinal);
        return new JointSourceRef
        {
            PluginId = deviceKey[..separator],
            Serial = deviceKey[(separator + 2)..],
            JointRole = role,
            Weight = weight
        };
    }

    private static JointFusionConfig Single(params JointSourceRef[] sources) => new()
    {
        Model = FusionModelType.Single,
        PositionSources = sources.ToList(),
        OrientationSources = sources.ToList()
    };

    private static EngineTrackerConfig Tracker(
        TrackerType role, JointFusionConfig fusion = null,
        JointRotationTrackingOption orientationOption = JointRotationTrackingOption.DeviceInferredRotation,
        JointPositionTrackingOption positionFilter = JointPositionTrackingOption.NoPositionTrackingFilter,
        RotationTrackingFilterOption orientationFilter = RotationTrackingFilterOption.NoOrientationTrackingFilter,
        RelativeAnchorConfig anchor = null,
        IFusionHandler nativeHandler = null) => new()
    {
        Role = role,
        Serial = $"AME-{role}",
        IsActive = true,
        Fusion = fusion,
        OrientationTrackingOption = orientationOption,
        PositionFilterOption = positionFilter,
        OrientationFilterOption = orientationFilter,
        Anchor = anchor,
        NativeFusionHandler = nativeHandler
    };
}

internal static class ObservableCollectionTestExtensions
{
    /// <summary> Add and return the added item (test readability helper) </summary>
    public static T AddAndReturn<T>(this ObservableCollection<T> collection, T item)
    {
        collection.Add(item);
        return item;
    }
}
