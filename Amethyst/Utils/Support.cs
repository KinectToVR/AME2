using System.Numerics;

namespace Amethyst.Utils;

public class Support
{
    /*
     float Support::QuaternionYaw(const Quaternion& q)
     {
         // Get current yaw angle
         Eigen::Vector3f projected_orientation_forward_vector =
             Eigen::Quaternionf(q.W, q.X, q.Y, q.Z) * Eigen::Vector3f(0, 0, 1);

         // Nullify [y] to ort-project the vector
         projected_orientation_forward_vector.y() = 0;

         // Get current yaw angle (.y)
         return Eigen::Quaternionf::FromTwoVectors(
             Eigen::Vector3f(0, 0, 1), // To-Front
             projected_orientation_forward_vector // To-Base
         ).toRotationMatrix().eulerAngles(0, 1, 2).y();
     }
     */

    public static float QuaternionYaw(Quaternion q)
    {
        // Rotate forward vector (0, 0, 1) by quaternion
        var forward = Vector3.Transform(Vector3.UnitZ, q);

        // Project onto XZ plane by nullifying Y
        forward.Y = 0;

        // If projected vector is too small, return 0
        if (forward.LengthSquared() < 1e-6f)
            return 0f;

        forward = Vector3.Normalize(forward);

        // Calculate angle between global forward and this vector in XZ plane
        return (float)Math.Atan2(forward.X, forward.Z);
    }

    private const float Pi = (float)Math.PI;

    public static Quaternion FeetSoftwareOrientation(Vector3 ankle, Vector3 foot, Vector3 knee)
    {
        Vector3 forward = new(0, 0, 1);
        Vector3 anklePose = new(ankle.X, ankle.Y, ankle.Z);
        Vector3 footPose = new(foot.X, foot.Y, foot.Z);
        Vector3 kneePose = new(knee.X, knee.Y, knee.Z);

        // Calculate yaw (XZ plane)
        var footDirection = new Vector3(footPose.X - anklePose.X, 0, footPose.Z - anklePose.Z);
        if (footDirection.LengthSquared() < 1e-6f)
            footDirection = forward;

        footDirection = Vector3.Normalize(footDirection);

        var yawAngle = (float)Math.Atan2(footDirection.X, footDirection.Z); // radians

        // Flip yaw around + PI
        yawAngle = -yawAngle + Pi;

        // Convert to degrees to modify
        var lsFixedYaw = yawAngle * 180f / Pi;

        if (lsFixedYaw > 180f && lsFixedYaw < 360f)
            lsFixedYaw = 360f - Math.Abs(lsFixedYaw - 360f) * 0.5f;
        else if (lsFixedYaw < 180f && lsFixedYaw > 0f)
            lsFixedYaw *= 0.5f;

        yawAngle = lsFixedYaw * Pi / 180f;

        // Create yaw quaternion (Euler: pitch, yaw, roll)
        Vector3 footEuler = new(0f, yawAngle, 0f);
        var footQuat = EulersToQuat(footEuler);

        // Tibia orientation: knee to ankle
        var tibiaDir = Vector3.Normalize(anklePose - kneePose);
        var kneeAnkleQuat = FromTwoVectors(forward, tibiaDir);

        // Apply +PI/5 pitch rotation
        kneeAnkleQuat = EulersToQuat(new Vector3(Pi / 5f, 0f, 0f)) * kneeAnkleQuat;

        // Fix mismatch between XYZ and XZY order
        var kneeEuler = QuatToEuler(kneeAnkleQuat);
        kneeAnkleQuat = EulersToQuat(new Vector3(
            kneeEuler.X - Pi / 1.6f, 0f, -kneeEuler.Y
        ));

        // Combine orientations
        var finalQuat = footQuat * kneeAnkleQuat;

        // Apply final rotation adjustment
        finalQuat = EulersToQuat(new Vector3(2.8623399733f, 0f, 0f)) * finalQuat;

        // Fix flipping artifacts
        var orientationEuler = QuatToEuler(finalQuat);
        if (orientationEuler.Y <= 0f && orientationEuler.Y >= -1f &&
            orientationEuler.Z <= -1f && orientationEuler.Z >= -Pi)
        {
            orientationEuler.Y += -Pi;
        }

        finalQuat = EulersToQuat(orientationEuler);

        return new Quaternion
        {
            X = finalQuat.X,
            Y = finalQuat.Y,
            Z = finalQuat.Z,
            W = finalQuat.W
        };
    }

    // Converts Euler angles to quaternion (in radians, XYZ order)
    private static Quaternion EulersToQuat(Vector3 euler)
    {
        var cx = MathF.Cos(euler.X / 2);
        var sx = MathF.Sin(euler.X / 2);
        var cy = MathF.Cos(euler.Y / 2);
        var sy = MathF.Sin(euler.Y / 2);
        var cz = MathF.Cos(euler.Z / 2);
        var sz = MathF.Sin(euler.Z / 2);

        return new Quaternion(
            sx * cy * cz + cx * sy * sz,
            cx * sy * cz - sx * cy * sz,
            cx * cy * sz + sx * sy * cz,
            cx * cy * cz - sx * sy * sz
        );
    }

    // Converts quaternion to Euler angles (radians, intrinsic XYZ order: Rx * Ry * Rz)
    private static Vector3 QuatToEuler(Quaternion q)
    {
        q = Quaternion.Normalize(q);

        var r00 = 1f - 2f * (q.Y * q.Y + q.Z * q.Z);
        var r01 = 2f * (q.X * q.Y - q.W * q.Z);
        var r02 = 2f * (q.X * q.Z + q.W * q.Y);
        var r10 = 2f * (q.X * q.Y + q.W * q.Z);
        var r11 = 1f - 2f * (q.X * q.X + q.Z * q.Z);
        var r12 = 2f * (q.Y * q.Z - q.W * q.X);
        var r22 = 1f - 2f * (q.X * q.X + q.Y * q.Y);

        if (MathF.Abs(r02) < 0.999999f)
        {
            var x = MathF.Atan2(-r12, r22);
            var y = MathF.Asin(Math.Clamp(r02, -1f, 1f));
            var z = MathF.Atan2(-r01, r00);
            return new Vector3(x, y, z);
        }

        return new Vector3(0f, MathF.CopySign(Pi / 2f, r02), MathF.Atan2(r10, r11));
    }

    // Quaternion from two vectors (like Eigen::FromTwoVectors)
    private static Quaternion FromTwoVectors(Vector3 u, Vector3 v)
    {
        u = Vector3.Normalize(u);
        v = Vector3.Normalize(v);

        var dot = Vector3.Dot(u, v);
        if (dot > 0.999999f)
            return Quaternion.Identity;

        if (dot < -0.999999f)
        {
            var orthogonal = Vector3.Cross(u, Vector3.UnitX);
            if (orthogonal.LengthSquared() < 1e-6)
                orthogonal = Vector3.Cross(u, Vector3.UnitY);
            orthogonal = Vector3.Normalize(orthogonal);
            return Quaternion.CreateFromAxisAngle(orthogonal, Pi);
        }

        var cross = Vector3.Cross(u, v);
        var s = MathF.Sqrt((1 + dot) * 2);
        var invs = 1 / s;

        return new Quaternion(
            cross.X * invs,
            cross.Y * invs,
            cross.Z * invs,
            s * 0.5f
        );
    }

    private const float SOFTWARE_CALCULATED_ROTATION_FOG_THRESHOLD = 0.4f;

    public static Quaternion FeetSoftwareOrientationV2(Vector3 ankle, Vector3 knee)
    {
        Vector3 anklePose = new(ankle.X, ankle.Y, ankle.Z);
        Vector3 kneePose = new(knee.X, knee.Y, knee.Z);

        var legsDir = Vector3.Normalize(kneePose - anklePose);

        // Fog pitch removal interpolation
        var y = legsDir.Y;

        var pitchSuppression = Lerp(
            y,
            Lerp(0f, y * y, Math.Clamp(y, 0f, SOFTWARE_CALCULATED_ROTATION_FOG_THRESHOLD) / SOFTWARE_CALCULATED_ROTATION_FOG_THRESHOLD),
            Math.Clamp(0.4f * SOFTWARE_CALCULATED_ROTATION_FOG_THRESHOLD * y - 0.8f * SOFTWARE_CALCULATED_ROTATION_FOG_THRESHOLD, 0f, 1f)
        );

        legsDir.Y = pitchSuppression;
        legsDir = Vector3.Normalize(legsDir);

        // Build quaternion from X-axis to "flattened" legsDir
        var orientation = FromTwoVectors(Vector3.UnitX, legsDir - Vector3.UnitX);

        return new Quaternion
        {
            X = orientation.X,
            Y = orientation.Y,
            Z = orientation.Z,
            W = orientation.W
        };
    }

    private static float Lerp(float a, float b, float t)
    {
        return a + (b - a) * t;
    }

    public static Quaternion FixFlippedOrientation(Quaternion baseQuat)
    {
        // Convert to System.Numerics.Quaternion
        Quaternion orientation = new(baseQuat.X, baseQuat.Y, baseQuat.Z, baseQuat.W);

        // Convert to Euler angles (XYZ)
        var euler = QuatToEuler(orientation);

        // Reconstruct quaternion with pitch and roll removed (inverted)
        orientation =
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, euler.X) *
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, -euler.Y) *
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -euler.Z);

        // Apply 180-degree flip around Y axis
        var flipY = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI);
        orientation = flipY * orientation;

        return new Quaternion
        {
            X = orientation.X,
            Y = orientation.Y,
            Z = orientation.Z,
            W = orientation.W
        };
    }
    
    public static float OrientationDot(Quaternion from, Quaternion to)
    {
        // Convert quaternions to forward direction vectors (Z+ axis)
        var fromVector = Vector3.Transform(Vector3.UnitZ, from);
        var toVector = Vector3.Transform(Vector3.UnitZ, to);

        // Cancel Y component (ignore pitch and roll)
        fromVector.Y = 0f;
        toVector.Y = 0f;

        if (fromVector.LengthSquared() < 1e-6f || toVector.LengthSquared() < 1e-6f)
            return 0f;

        // Normalize (since removing Y breaks unit length)
        fromVector = Vector3.Normalize(fromVector);
        toVector = Vector3.Normalize(toVector);

        // Compute dot product between the 2D-projected direction vectors
        return Vector3.Dot(fromVector, toVector);
    }
}
