using System.Numerics;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Models;

namespace Amethyst.Utils;

/// <summary>
///     Sample-building support of the host-side <see cref="ICalibrationProvider" />
///     driver: raw (uncalibrated) device joint snapshots, playspace-transformed
///     reference device joints, and provider step-text resolution. The capture
///     state machine itself lives in the calibration view.
/// </summary>
public static class CalibrationSampling
{
    /// <summary>
    ///     Provider-supplied texts are either localized string keys ("/...") or
    ///     ready text: keys resolve through the translator (missing keys show as
    ///     the key itself), plain text passes through unchanged.
    /// </summary>
    public static string ResolveStepText(string keyOrText)
    {
        if (string.IsNullOrEmpty(keyOrText)) return string.Empty;
        return keyOrText.StartsWith('/') ? Interfacing.LocalizedJsonString(keyOrText) : keyOrText;
    }

    /// <summary>
    ///     RAW (uncalibrated) device-space joints of the calibrated device,
    ///     snapshot straight from the plugin's latest update.
    /// </summary>
    public static IReadOnlyList<JointSample> RawJointSamplesOf(TrackingDevice wrapper)
    {
        if (wrapper is null) return Array.Empty<JointSample>();

        var samples = new List<JointSample>();
        foreach (var joint in wrapper.TrackedJoints)
            samples.Add(new JointSample
            {
                JointRole = joint.Role,
                Position = joint.Position,
                Orientation = joint.Orientation,
                PositionConfidence = joint.PositionConfidence,
                OrientationConfidence = joint.OrientationConfidence,
                TrackingState = joint.TrackingState,
                TimestampUs = joint.PoseTimestampUs
            });

        return samples;
    }

    /// <summary>
    ///     Joints of the reference devices (the other active instances),
    ///     transformed into the playspace with each device's own stored
    ///     calibration. Mirrors <see cref="AppTracker.GetCalibratedVector" />
    ///     without tracker-level offsets.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<JointSample>> PlayspaceJointSamplesOf(
        IEnumerable<TrackingDevice> wrappers)
    {
        var result = new Dictionary<string, IReadOnlyList<JointSample>>();
        foreach (var wrapper in wrappers)
        {
            if (wrapper is null) continue;

            // The reference's own calibration transform
            var calibration = AppData.Settings.GetCalibration(wrapper.Guid);
            var rotation = calibration?.Rotation ?? Quaternion.Identity;
            var translation = calibration?.Translation ?? Vector3.Zero;
            var origin = calibration?.Origin ?? Vector3.Zero;

            var samples = new List<JointSample>();
            foreach (var joint in wrapper.TrackedJoints)
                samples.Add(new JointSample
                {
                    JointRole = joint.Role,
                    // Rotate around the origin, translate, then re-add the origin
                    Position = Vector3.Transform(joint.Position - origin, rotation) +
                               translation + origin,
                    Orientation = rotation * joint.Orientation,
                    PositionConfidence = joint.PositionConfidence,
                    OrientationConfidence = joint.OrientationConfidence,
                    TrackingState = joint.TrackingState,
                    TimestampUs = joint.PoseTimestampUs
                });

            result[wrapper.DeviceKey] = samples;
        }

        return result;
    }
}
