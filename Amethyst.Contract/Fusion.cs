using System.Numerics;

namespace Amethyst.Contract;

// Native fusion scope,
// see IFusionHandler
public enum FusionScope
{
    /// <summary>
    ///     Configured once on the target device; the handler outputs fused
    ///     TrackedJoints into the target device's skeleton directly
    /// </summary>
    DeviceFullSkeleton,

    /// <summary>
    ///     Replaces the host blender on specific AppTracker joint slots
    /// </summary>
    PerJoint
}

// Native fusion support level,
// as reported by IFusionHandler.CheckCompatibility
public enum FusionSupportLevel
{
    Unsupported = 0,
    Supported = 1,
    Recommended = 2
}

/// <summary>
///     Compatibility verdict of a fusion candidate device, returned by
///     <see cref="IFusionHandler.CheckCompatibility" />. ReasonKey, if
///     provided, is a localized string key explaining the verdict.
/// </summary>
public record FusionCompatibility(
    FusionSupportLevel Level,
    string ReasonKey = null);

/// <summary>
///     Calibrated device transform: the rotation, translation, and flip
///     origin the host applies to raw device poses when transforming them
///     into the playspace.
/// </summary>
public readonly struct DeviceCalibrationTransform
{
    // Explicit parameterless constructor: required for the field initializers below
    public DeviceCalibrationTransform()
    {
    }

    /// <summary> Calibration rotation (applied around Origin) </summary>
    public Quaternion Rotation { get; init; } = Quaternion.Identity;

    /// <summary> Calibration translation (applied after the rotation) </summary>
    public Vector3 Translation { get; init; }

    /// <summary> Calibration transform origin (flip/rotation pivot) </summary>
    public Vector3 Origin { get; init; }

    /// <summary> Whether the device skeleton is currently flipped </summary>
    public bool IsFlipped { get; init; }

    /// <summary> Whether the device has been explicitly calibrated </summary>
    public bool IsCalibrated { get; init; }
}

/// <summary>
///     Immutable per-joint pose snapshot, in device space or playspace
///     depending on the context it was captured in. Used by fusion handlers,
///     calibration providers, and the tracking engine's frame cache.
/// </summary>
public readonly struct JointSample
{
    // Explicit parameterless constructor: required for the field initializers below
    public JointSample()
    {
    }

    /// <summary> Joint role this sample was captured from </summary>
    public TrackedJointType JointRole { get; init; } = TrackedJointType.JointManual;

    /// <summary> Joint position (in meters, left-handed) </summary>
    public Vector3 Position { get; init; }

    /// <summary> Joint orientation (quaternion, left-handed) </summary>
    public Quaternion Orientation { get; init; } = Quaternion.Identity;

    /// <summary> Position confidence, clamped to [0, 1] </summary>
    public float PositionConfidence { get; init; }

    /// <summary> Orientation confidence, clamped to [0, 1] </summary>
    public float OrientationConfidence { get; init; }

    /// <summary> Tracking state of the source joint at capture time </summary>
    public TrackedJointState TrackingState { get; init; } = TrackedJointState.StateNotTracked;

    /// <summary> Monotonic capture timestamp, in microseconds </summary>
    public long TimestampUs { get; init; }
}

/// <summary>
///     Read-only view of a fusion source device, provided by the host when
///     the source is attached to an <see cref="IFusionHandler" />.
/// </summary>
public interface IFusionSourceContext
{
    /// <summary> Identity of the source device </summary>
    DeviceIdentity Identity { get; }

    /// <summary> Calibration currently applied to the source device </summary>
    DeviceCalibrationTransform Calibration { get; }

    /// <summary>
    ///     Copy the latest joint snapshot into the destination span.
    ///     Returns the number of joints actually copied; never tears.
    /// </summary>
    int CopyLatestJoints(Span<JointSample> destination);

    /// <summary> Monotonic timestamp of the last device update, in microseconds </summary>
    long LastUpdateTimestampUs { get; }
}

/// <summary>
///     Per-frame fusion update arguments, passed by the host's tracking engine
///     to <see cref="IFusionHandler.OnFusionUpdate" />.
/// </summary>
public readonly struct FusionUpdateArgs
{
    /// <summary> Elapsed time since the previous fusion update, in seconds </summary>
    public double DeltaTimeSeconds { get; init; }

    /// <summary> Monotonic timestamp of the current frame, in microseconds </summary>
    public long FrameTimestampUs { get; init; }

    /// <summary> Target joint for PerJoint handlers; null for DeviceFullSkeleton scope </summary>
    public TrackedJointType? TargetJoint { get; init; }

    /// <summary> Absolute HMD pose, if available from the service endpoint </summary>
    public (Vector3 Position, Quaternion Orientation)? HmdPose { get; init; }
}

/// <summary>
///     Native fusion capability, exposed by devices that can fuse other
///     tracking sources into their own skeleton (DeviceFullSkeleton) or into
///     per-joint outputs (PerJoint).
/// </summary>
public interface IFusionHandler
{
    /// <summary> Stable identifier of this fusion implementation </summary>
    string FusionId { get; }

    /// <summary> Localized display name, shown in the fusion configurator </summary>
    string DisplayName { get; }

    /// <summary> Fusion scope this handler operates in </summary>
    FusionScope Scope { get; }

    /// <summary> Optional settings UI root / MUST BE OF TYPE Avalonia.Controls.Control </summary>
    object SettingsInterfaceRoot { get; }

    /// <summary>
    ///     Check whether this handler can fuse the candidate device.
    ///     Same-plugin instances share a ModuleAssemblyLoadContext and may be
    ///     cast directly; cross-plugin candidates are matched via
    ///     DeviceIdentity (PluginId / DeviceFamilyId).
    /// </summary>
    FusionCompatibility CheckCompatibility(ITrackingDevice candidate, DeviceIdentity candidateIdentity);

    /// <summary> Attach a source device to this fusion </summary>
    void AttachSource(ITrackingDevice sourceDevice, IFusionSourceContext sourceContext);

    /// <summary> Detach a source device from this fusion </summary>
    void DetachSource(ITrackingDevice sourceDevice);

    /// <summary> Called by the tracking engine every frame, in topological order </summary>
    void OnFusionUpdate(in FusionUpdateArgs args);

    /// <summary>
    ///     Evaluate a fused joint sample. Used only when Scope == PerJoint.
    ///     Returns false if the fused pose is unavailable this frame.
    /// </summary>
    bool TryEvaluateJoint(TrackedJointType joint, out JointSample fusedSample);
}
