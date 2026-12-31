using System.Diagnostics;
using System.Numerics;
using Amethyst.Contract;

namespace plugin_Sample;

internal readonly struct SampleJointPose
{
    internal SampleJointPose(Vector3 position, Quaternion orientation, Vector3 velocity,
        Vector3 acceleration, Vector3 angularVelocity, Vector3 angularAcceleration)
    {
        Position = position;
        Orientation = orientation;
        Velocity = velocity;
        Acceleration = acceleration;
        AngularVelocity = angularVelocity;
        AngularAcceleration = angularAcceleration;
    }

    internal Vector3 Position { get; }
    internal Quaternion Orientation { get; }
    internal Vector3 Velocity { get; }
    internal Vector3 Acceleration { get; }
    internal Vector3 AngularVelocity { get; }
    internal Vector3 AngularAcceleration { get; }
}

internal static class SampleSimulation
{
    private static readonly Vector3 DeviceToPlayspace = new(0f, 1.1f, -2.4f);
    private static SampleDeviceSettings _deviceSettings = new();

    internal static SampleDeviceSettings DeviceSettings
    {
        get => Volatile.Read(ref _deviceSettings);
        set => Volatile.Write(ref _deviceSettings, value);
    }

    internal static double NowSeconds => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    internal static SampleJointPose EvaluateJoint(TrackedJointType role, double seconds,
        SampleDeviceSettings settings)
    {
        const double dt = 1.0 / 120.0;
        var position = EvaluatePosition(role, seconds, settings);
        var previous = EvaluatePosition(role, Math.Max(0, seconds - dt), settings);
        var next = EvaluatePosition(role, seconds + dt, settings);
        var velocity = (next - previous) / (float)(seconds >= dt ? 2 * dt : dt);
        var acceleration = (next + previous - 2 * position) / (float)(dt * dt);
        var orientation = EvaluateOrientation(role, seconds, settings);
        var previousOrientation = EvaluateOrientation(role, Math.Max(0, seconds - dt), settings);
        var nextOrientation = EvaluateOrientation(role, seconds + dt, settings);
        var angularVelocity = EstimateAngularVelocity(previousOrientation, nextOrientation,
            seconds >= dt ? 2 * dt : dt);
        var angularAcceleration = Vector3.Zero;

        return new SampleJointPose(position, orientation, velocity, acceleration,
            angularVelocity, angularAcceleration);
    }

    internal static (Vector3 Position, Quaternion Orientation) EvaluateHeadset(double seconds,
        SampleServiceSettings settings)
    {
        var deviceSettings = settings.SynchronizeReference
            ? DeviceSettings
            : new SampleDeviceSettings { MotionMode = SampleMotionMode.Stationary };
        var position = EvaluatePosition(TrackedJointType.JointHead, seconds, deviceSettings)
                       + DeviceToPlayspace;
        var orientation = Quaternion.CreateFromYawPitchRoll(
            (float)(settings.HeadsetYawDegrees * Math.PI / 180.0), 0f, 0f);
        return (position, orientation);
    }

    internal static TrackerBase EvaluateController(bool left, double seconds,
        SampleServiceSettings settings)
    {
        var deviceSettings = settings.SynchronizeReference
            ? DeviceSettings
            : new SampleDeviceSettings { MotionMode = SampleMotionMode.Stationary };
        var headset = EvaluateHeadset(seconds, settings);
        var side = left ? -1f : 1f;
        var phase = seconds * (settings.SynchronizeReference ? deviceSettings.MotionSpeed : 1.0);
        var animation = settings.AnimateControllers
            ? new Vector3(
                (float)Math.Sin(phase * 1.7 + (left ? 0 : Math.PI)) * 0.035f,
                (float)Math.Sin(phase * 2.1 + (left ? 0 : Math.PI)) * 0.025f,
                (float)Math.Cos(phase * 1.3 + (left ? 0 : Math.PI)) * 0.04f)
            : Vector3.Zero;
        var localOffset = new Vector3(side * 0.28f, -0.34f, 0.16f) + animation;
        var position = headset.Position + Vector3.Transform(localOffset, headset.Orientation);
        var orientation = Quaternion.Normalize(headset.Orientation *
            Quaternion.CreateFromYawPitchRoll(side * 0.08f, -0.22f, side * 0.12f));

        return new TrackerBase
        {
            Serial = left ? "sample_left_controller" : "sample_right_controller",
            Role = left ? TrackerType.TrackerLeftHand : TrackerType.TrackerRightHand,
            ConnectionState = true,
            TrackingState = TrackedJointState.StateTracked,
            Position = position,
            Orientation = orientation,
            Velocity = Vector3.Zero,
            Acceleration = Vector3.Zero,
            AngularVelocity = Vector3.Zero,
            AngularAcceleration = Vector3.Zero
        };
    }

    internal static TrackedJointState EvaluateTrackingState(TrackedJointType role,
        double seconds, SampleDeviceSettings settings, out float positionConfidence,
        out float orientationConfidence)
    {
        switch (settings.TrackingMode)
        {
            case SampleTrackingMode.NotTracked:
                positionConfidence = 0f;
                orientationConfidence = 0f;
                return TrackedJointState.StateNotTracked;

            case SampleTrackingMode.Occlusions:
                var affected = role is TrackedJointType.JointHandLeft
                    or TrackedJointType.JointHandRight
                    or TrackedJointType.JointHandTipLeft
                    or TrackedJointType.JointHandTipRight
                    or TrackedJointType.JointFootLeft
                    or TrackedJointType.JointFootRight;
                if (affected && Math.Sin(seconds * 0.65) > 0.15)
                {
                    positionConfidence = 0.4f;
                    orientationConfidence = 0.65f;
                    return TrackedJointState.StateInferred;
                }

                break;
        }

        positionConfidence = 1f;
        orientationConfidence = 1f;
        return TrackedJointState.StateTracked;
    }

    internal static bool IsFinite(Vector3 value)
    {
        return float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
    }

    internal static bool IsValid(Quaternion value)
    {
        return float.IsFinite(value.X) && float.IsFinite(value.Y) &&
               float.IsFinite(value.Z) && float.IsFinite(value.W) && value.LengthSquared() > 0.000001f;
    }

    private static Vector3 EvaluatePosition(TrackedJointType role, double seconds,
        SampleDeviceSettings settings)
    {
        var speed = Math.Clamp(settings.MotionSpeed, 0.25, 2.0);
        var time = seconds * speed;
        var basePosition = BasePosition(role);
        var root = EvaluateRootOffset(time, settings.MotionMode);
        if (settings.MotionMode == SampleMotionMode.Stationary) return basePosition + root;

        var heightWeight = Math.Clamp((basePosition.Y + 1.06f) / 1.61f, 0f, 1f);
        var sway = settings.MotionMode == SampleMotionMode.Idle
            ? (float)Math.Sin(time * 1.2) * 0.018f * heightWeight
            : (float)Math.Sin(time * 1.2) * 0.007f * heightWeight;
        var breath = (float)Math.Sin(time * 2.0) * 0.006f * heightWeight;
        var offset = new Vector3(sway, breath, 0f);

        var walking = settings.MotionMode == SampleMotionMode.WalkInPlace ||
                      (settings.MotionMode == SampleMotionMode.GuidedRoute && IsRouteMoving(time));
        if (walking)
        {
            var phase = time * 4.4;
            var leftPhase = Math.Sin(phase);
            var rightPhase = Math.Sin(phase + Math.PI);
            var leftSwing = (float)Math.Cos(phase);
            var rightSwing = -leftSwing;

            switch (role)
            {
                case TrackedJointType.JointFootLeft:
                case TrackedJointType.JointFootTipLeft:
                    offset += new Vector3(0f, Math.Max(0, (float)leftPhase) * 0.09f, leftSwing * 0.12f);
                    break;
                case TrackedJointType.JointFootRight:
                case TrackedJointType.JointFootTipRight:
                    offset += new Vector3(0f, Math.Max(0, (float)rightPhase) * 0.09f, rightSwing * 0.12f);
                    break;
                case TrackedJointType.JointKneeLeft:
                    offset += new Vector3(0f, Math.Max(0, (float)leftPhase) * 0.045f, leftSwing * 0.05f);
                    break;
                case TrackedJointType.JointKneeRight:
                    offset += new Vector3(0f, Math.Max(0, (float)rightPhase) * 0.045f, rightSwing * 0.05f);
                    break;
                case TrackedJointType.JointWristLeft:
                case TrackedJointType.JointHandLeft:
                case TrackedJointType.JointHandTipLeft:
                case TrackedJointType.JointThumbLeft:
                    offset += new Vector3(0f, 0f, rightSwing * 0.055f);
                    break;
                case TrackedJointType.JointWristRight:
                case TrackedJointType.JointHandRight:
                case TrackedJointType.JointHandTipRight:
                case TrackedJointType.JointThumbRight:
                    offset += new Vector3(0f, 0f, leftSwing * 0.055f);
                    break;
            }
        }

        return basePosition + root + offset;
    }

    private static Quaternion EvaluateOrientation(TrackedJointType role, double seconds,
        SampleDeviceSettings settings)
    {
        if (settings.MotionMode == SampleMotionMode.Stationary) return Quaternion.Identity;

        var time = seconds * Math.Clamp(settings.MotionSpeed, 0.25, 2.0);
        var yaw = (float)Math.Sin(time * 0.55) * 0.025f;
        var pitch = 0f;
        var roll = (float)Math.Sin(time * 1.2) * 0.012f;

        if (role is TrackedJointType.JointFootLeft or TrackedJointType.JointFootRight
            or TrackedJointType.JointFootTipLeft or TrackedJointType.JointFootTipRight)
            pitch = -0.08f;

        if (role is TrackedJointType.JointHandLeft or TrackedJointType.JointHandTipLeft)
            roll -= 0.12f;
        if (role is TrackedJointType.JointHandRight or TrackedJointType.JointHandTipRight)
            roll += 0.12f;

        return Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(yaw, pitch, roll));
    }

    private static Vector3 EvaluateRootOffset(double time, SampleMotionMode mode)
    {
        switch (mode)
        {
            case SampleMotionMode.Idle:
                return new Vector3((float)Math.Sin(time * 0.7) * 0.015f,
                    (float)Math.Sin(time * 1.4) * 0.004f, 0f);

            case SampleMotionMode.GuidedRoute:
                ReadOnlySpan<Vector3> points =
                [
                    new Vector3(-0.70f, 0f, 0f),
                    new Vector3(0.70f, 0f, 0.35f),
                    new Vector3(0f, 0f, -0.65f)
                ];
                const double segmentDuration = 10.0;
                const double holdDuration = 5.0;
                var routeTime = time % (segmentDuration * points.Length);
                if (routeTime < 0) routeTime += segmentDuration * points.Length;
                var segment = (int)(routeTime / segmentDuration);
                var localTime = routeTime - segment * segmentDuration;
                if (localTime <= holdDuration) return points[segment];

                var fraction = (float)((localTime - holdDuration) / (segmentDuration - holdDuration));
                fraction = fraction * fraction * (3f - 2f * fraction);
                return Vector3.Lerp(points[segment], points[(segment + 1) % points.Length], fraction);

            default:
                return Vector3.Zero;
        }
    }

    private static bool IsRouteMoving(double time)
    {
        var localTime = time % 10.0;
        return localTime > 5.0;
    }

    private static Vector3 EstimateAngularVelocity(Quaternion previous, Quaternion next, double dt)
    {
        if (dt <= 0) return Vector3.Zero;
        var delta = next * Quaternion.Inverse(previous);
        if (delta.W < 0) delta = Quaternion.Negate(delta);
        var angle = 2 * Math.Acos(Math.Clamp(delta.W, -1f, 1f));
        if (angle < 0.000001) return Vector3.Zero;
        var denominator = Math.Sqrt(Math.Max(0.000001, 1 - delta.W * delta.W));
        var axis = new Vector3(delta.X, delta.Y, delta.Z) / (float)denominator;
        return axis * (float)(angle / dt);
    }

    private static Vector3 BasePosition(TrackedJointType role)
    {
        return role switch
        {
            TrackedJointType.JointHead => new Vector3(0f, 0.55f, 2.4f),
            TrackedJointType.JointNeck => new Vector3(0f, 0.38f, 2.4f),
            TrackedJointType.JointSpineShoulder => new Vector3(0f, 0.32f, 2.4f),
            TrackedJointType.JointSpineMiddle => new Vector3(0f, 0.08f, 2.4f),
            TrackedJointType.JointSpineWaist => new Vector3(0f, -0.14f, 2.4f),
            TrackedJointType.JointShoulderLeft => new Vector3(-0.20f, 0.30f, 2.4f),
            TrackedJointType.JointElbowLeft => new Vector3(-0.34f, 0.04f, 2.4f),
            TrackedJointType.JointWristLeft => new Vector3(-0.42f, -0.20f, 2.35f),
            TrackedJointType.JointHandLeft => new Vector3(-0.45f, -0.26f, 2.34f),
            TrackedJointType.JointHandTipLeft => new Vector3(-0.47f, -0.32f, 2.32f),
            TrackedJointType.JointThumbLeft => new Vector3(-0.40f, -0.25f, 2.29f),
            TrackedJointType.JointShoulderRight => new Vector3(0.20f, 0.30f, 2.4f),
            TrackedJointType.JointElbowRight => new Vector3(0.34f, 0.04f, 2.4f),
            TrackedJointType.JointWristRight => new Vector3(0.42f, -0.20f, 2.35f),
            TrackedJointType.JointHandRight => new Vector3(0.45f, -0.26f, 2.34f),
            TrackedJointType.JointHandTipRight => new Vector3(0.47f, -0.32f, 2.32f),
            TrackedJointType.JointThumbRight => new Vector3(0.40f, -0.25f, 2.29f),
            TrackedJointType.JointHipLeft => new Vector3(-0.11f, -0.18f, 2.4f),
            TrackedJointType.JointKneeLeft => new Vector3(-0.12f, -0.60f, 2.4f),
            TrackedJointType.JointFootLeft => new Vector3(-0.13f, -1.02f, 2.4f),
            TrackedJointType.JointFootTipLeft => new Vector3(-0.13f, -1.06f, 2.28f),
            TrackedJointType.JointHipRight => new Vector3(0.11f, -0.18f, 2.4f),
            TrackedJointType.JointKneeRight => new Vector3(0.12f, -0.60f, 2.4f),
            TrackedJointType.JointFootRight => new Vector3(0.13f, -1.02f, 2.4f),
            TrackedJointType.JointFootTipRight => new Vector3(0.13f, -1.06f, 2.28f),
            _ => Vector3.Zero
        };
    }
}
