
using System.Numerics;

namespace Amethyst.Utils;

/// <summary>
///     Shared time-domain constants and helpers of the tracking pipeline.
///     All filters and blends here are driven by the
///     real elapsed time of the tracking loop, so their behavior is identical
///     at 30, 60, 90, and 120+ Hz.
/// </summary>
public static class TrackingMath
{
    /// <summary> Clamped frame delta lower bound [s]: guard against div-by-zero stalls </summary>
    public const float MinDeltaSeconds = 1e-4f;

    /// <summary> Clamped frame delta upper bound [s]: guard against pauses / debugger breaks </summary>
    public const float MaxDeltaSeconds = 0.1f;

    /// <summary>
    ///     Position LERP time constant [s]: matches the legacy fixed 0.31-per-tick
    ///     blend at ~90 Hz, now expressed as a real cutoff.
    /// </summary>
    public const float LerpTauSeconds = 0.025f;

    /// <summary> Orientation SLERP time constant [s] (legacy 0.25-per-tick at ~90 Hz) </summary>
    public const float SlerpTauSeconds = 1f / 30f;

    /// <summary> Slow orientation SLERP time constant [s] (legacy 0.15-per-tick at ~90 Hz) </summary>
    public const float SlerpSlowTauSeconds = 1f / 16f;

    /// <summary> Position low-pass cutoff [Hz], the legacy 6.9 Hz filter </summary>
    public const float LowPassCutoffHz = 6.9f;

    /// <summary> Clamp a measured frame delta into the sane filtering range </summary>
    public static float ClampDt(float deltaSeconds)
    {
        return Math.Clamp(deltaSeconds, MinDeltaSeconds, MaxDeltaSeconds);
    }

    /// <summary>
    ///     Exponential blend factor for a time constant:
    ///     alpha = 1 - exp(-dt / tau). Replaces fixed per-tick factors.
    /// </summary>
    public static float Alpha(float deltaSeconds, float tauSeconds)
    {
        return 1f - MathF.Exp(-ClampDt(deltaSeconds) / tauSeconds);
    }

    /// <summary> Exponential time-constant LERP of two positions </summary>
    public static Vector3 LerpExp(Vector3 from, Vector3 to, float deltaSeconds, float tauSeconds)
    {
        return Vector3.Lerp(from, to, Alpha(deltaSeconds, tauSeconds));
    }

    /// <summary> Exponential time-constant SLERP of two orientations </summary>
    public static Quaternion SlerpExp(Quaternion from, Quaternion to, float deltaSeconds, float tauSeconds)
    {
        return Quaternion.Slerp(Quaternion.Normalize(from), Quaternion.Normalize(to),
            Alpha(deltaSeconds, tauSeconds));
    }

    /// <summary> Wrap an angle into (-PI, PI] </summary>
    public static float WrapPi(float radians)
    {
        while (radians > MathF.PI) radians -= 2f * MathF.PI;
        while (radians <= -MathF.PI) radians += 2f * MathF.PI;
        return radians;
    }
}

/// <summary>
///     Real-dt 1€ filter for a scalar signal. The legacy
///     OneEuroFilter hardcoded a 120 Hz sample rate; this variant takes the
///     measured delta time of every sample, so the cutoff frequency is
///     rate-invariant. Math: alpha(cutoff, dt) = 1 / (1 + tau / dt) with
///     tau = 1 / (2 * PI * cutoff).
/// </summary>
public sealed class RealDtOneEuroFilter
{
    private readonly float _minCutoffHz;
    private readonly float _beta;
    private readonly float _dCutoffHz;

    private bool _hasLastRaw;
    private bool _hasFilteredDerivative;
    private bool _hasFiltered;
    private float _lastRaw;
    private float _filteredDerivative;
    private float _filtered;

    public RealDtOneEuroFilter(float minCutoffHz = 1.0f, float beta = 0.0f, float dCutoffHz = 1.0f)
    {
        _minCutoffHz = minCutoffHz;
        _beta = beta;
        _dCutoffHz = dCutoffHz;
    }

    public float Current => _filtered;

    public void Reset()
    {
        _hasLastRaw = false;
        _hasFilteredDerivative = false;
        _hasFiltered = false;
        _filteredDerivative = 0f;
        _filtered = 0f;
    }

    public float Filter(float value, float deltaSeconds)
    {
        var dt = TrackingMath.ClampDt(deltaSeconds);

        // Signal derivative per second
        var dValue = _hasLastRaw ? (value - _lastRaw) / dt : 0f;
        _lastRaw = value;
        _hasLastRaw = true;

        // Smooth the derivative, then adapt the cutoff to the signal speed
        if (!_hasFilteredDerivative)
        {
            _filteredDerivative = dValue;
            _hasFilteredDerivative = true;
        }
        else
        {
            _filteredDerivative = LowPass(dValue, _dCutoffHz, dt, _filteredDerivative);
        }

        var cutoff = _minCutoffHz + _beta * MathF.Abs(_filteredDerivative);

        // Filter the signal with the adapted cutoff
        if (!_hasFiltered)
        {
            _filtered = value;
            _hasFiltered = true;
        }
        else
        {
            _filtered = LowPass(value, cutoff, dt, _filtered);
        }

        return _filtered;
    }

    private static float LowPass(float value, float cutoffHz, float dt, float previous)
    {
        var tau = 1f / (2f * MathF.PI * cutoffHz);
        var alpha = 1f / (1f + tau / dt);
        return previous + (value - previous) * alpha;
    }
}

/// <summary> Per-component 1€ filtering of a Vector3 signal </summary>
public sealed class RealDtOneEuroFilterVector3
{
    private readonly RealDtOneEuroFilter _x;
    private readonly RealDtOneEuroFilter _y;
    private readonly RealDtOneEuroFilter _z;

    public RealDtOneEuroFilterVector3(float minCutoffHz = 1.0f, float beta = 0.0f, float dCutoffHz = 1.0f)
    {
        _x = new RealDtOneEuroFilter(minCutoffHz, beta, dCutoffHz);
        _y = new RealDtOneEuroFilter(minCutoffHz, beta, dCutoffHz);
        _z = new RealDtOneEuroFilter(minCutoffHz, beta, dCutoffHz);
    }

    public Vector3 Current => new(_x.Current, _y.Current, _z.Current);

    public void Reset()
    {
        _x.Reset();
        _y.Reset();
        _z.Reset();
    }

    public Vector3 Filter(Vector3 value, float deltaSeconds)
    {
        return new Vector3(
            _x.Filter(value.X, deltaSeconds),
            _y.Filter(value.Y, deltaSeconds),
            _z.Filter(value.Z, deltaSeconds));
    }
}

/// <summary>
///     Real-dt low-pass filter for a Vector3 signal: alpha = dt / (rc + dt)
///     with rc = 1 / (2 * PI * cutoffHz). Replaces the legacy LowPassFilter
///     that baked a fixed 5 ms step into its blend factor.
/// </summary>
public sealed class RealDtLowPassFilter
{
    private readonly float _cutoffHz;
    private Vector3 _output;
    private bool _initialized;

    public RealDtLowPassFilter(float cutoffHz = TrackingMath.LowPassCutoffHz)
    {
        _cutoffHz = cutoffHz;
    }

    public Vector3 Current => _output;

    public void Reset()
    {
        _output = Vector3.Zero;
        _initialized = false;
    }

    public Vector3 Filter(Vector3 input, float deltaSeconds)
    {
        if (!_initialized)
        {
            _output = input;
            _initialized = true;
            return _output;
        }

        var dt = TrackingMath.ClampDt(deltaSeconds);
        var rc = 1f / (2f * MathF.PI * _cutoffHz);
        var alpha = dt / (rc + dt);
        _output += (input - _output) * alpha;
        return _output;
    }
}

/// <summary>
///     Finite-difference motion derivatives over a pose stream, computed with
///     the real measured delta time. Angular rates are
///     expressed as intrinsic XYZ euler radians per second, matching the
///     TrackerBase physics fields consumed by service endpoints.
/// </summary>
public sealed class MotionIntegrator
{
    private Vector3 _lastPosition;
    private Quaternion _lastOrientation = Quaternion.Identity;
    private Vector3 _lastVelocity;
    private Vector3 _lastAngularVelocity;
    private bool _hasLastPose;

    public Vector3 Velocity { get; private set; }
    public Vector3 Acceleration { get; private set; }
    public Vector3 AngularVelocity { get; private set; }
    public Vector3 AngularAcceleration { get; private set; }

    public void Reset()
    {
        _hasLastPose = false;
        Velocity = Acceleration = AngularVelocity = AngularAcceleration = Vector3.Zero;
        _lastVelocity = _lastAngularVelocity = Vector3.Zero;
    }

    /// <param name="position"> Current playspace position </param>
    /// <param name="orientation"> Current playspace orientation </param>
    /// <param name="deltaSeconds"> Real measured frame delta [s] </param>
    public void Update(Vector3 position, Quaternion orientation, float deltaSeconds)
    {
        if (!_hasLastPose)
        {
            _lastPosition = position;
            _lastOrientation = Quaternion.Normalize(orientation);
            _hasLastPose = true;
            Velocity = Acceleration = AngularVelocity = AngularAcceleration = Vector3.Zero;
            return;
        }

        var dt = TrackingMath.ClampDt(deltaSeconds);

        // Translational derivatives
        var velocity = (position - _lastPosition) / dt;
        Acceleration = (velocity - _lastVelocity) / dt;
        _lastVelocity = velocity;
        Velocity = velocity;

        // Rotational derivatives: euler of the per-frame delta rotation
        var delta = Quaternion.Normalize(orientation) * Quaternion.Inverse(_lastOrientation);
        var euler = QuaternionToEulerXyz(delta);
        var angularVelocity = euler / dt;
        AngularAcceleration = (angularVelocity - _lastAngularVelocity) / dt;
        _lastAngularVelocity = angularVelocity;
        AngularVelocity = angularVelocity;

        _lastPosition = position;
        _lastOrientation = Quaternion.Normalize(orientation);
    }

    /// <summary> Quaternion to intrinsic XYZ euler angles, in radians </summary>
    private static Vector3 QuaternionToEulerXyz(Quaternion q)
    {
        var r02 = 2f * (q.X * q.Z + q.W * q.Y);

        if (MathF.Abs(r02) < 0.999999f)
        {
            var r12 = 2f * (q.Y * q.Z - q.W * q.X);
            var r22 = 1f - 2f * (q.X * q.X + q.Y * q.Y);
            var r01 = 2f * (q.X * q.Y - q.W * q.Z);
            var r00 = 1f - 2f * (q.Y * q.Y + q.Z * q.Z);

            return new Vector3(
                MathF.Atan2(-r12, r22),
                MathF.Asin(Math.Clamp(r02, -1f, 1f)),
                MathF.Atan2(-r01, r00));
        }

        // Gimbal lock: fold the remaining freedom into X
        var r10 = 2f * (q.X * q.Y + q.W * q.Z);
        var r11 = 1f - 2f * (q.X * q.X + q.Z * q.Z);
        return new Vector3(0f, MathF.CopySign(MathF.PI / 2f, r02), MathF.Atan2(r10, r11));
    }
}
