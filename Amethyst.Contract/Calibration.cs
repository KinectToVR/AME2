using System.Numerics;

namespace Amethyst.Contract;

// Calibration capture target,
// see CalibrationStepDescriptor
public enum CalibrationCaptureTarget
{
    /// <summary> Capture both position and orientation </summary>
    FullPose,

    /// <summary> Capture the position only </summary>
    PositionOnly,

    /// <summary> Capture the orientation only </summary>
    OrientationOnly
}

// Calibration capture mode,
// see CalibrationStepDescriptor
public enum CalibrationCaptureMode
{
    /// <summary> Capture while the pose is stable within the configured threshold </summary>
    Stability,

    /// <summary> Capture for a fixed duration </summary>
    Timed,

    /// <summary> Capture after an explicit user confirmation </summary>
    ManualConfirm,

    /// <summary> Let the user choose the capture mode during the step </summary>
    UserChoice
}

/// <summary>
///     Descriptor of a single calibration step, as rendered by the host's
///     calibration view. All text members are localized string keys or text.
/// </summary>
/// <param name="StepId"> Stable identifier of this step </param>
/// <param name="StatusText"> Localized status text shown while capturing </param>
/// <param name="InstructionText"> Localized instruction shown to the user </param>
/// <param name="CaptureTarget"> What part of the pose this step captures </param>
/// <param name="CaptureMode"> How this step is captured </param>
/// <param name="AllowUserModeOverride"> Whether the user may change the capture mode </param>
/// <param name="TimedDurationSeconds"> Capture duration for Timed steps </param>
/// <param name="StabilityThresholdMeters"> Movement threshold for Stability steps </param>
/// <param name="StabilityHoldSeconds"> How long the pose must stay stable </param>
/// <param name="PreviewMediaUri"> Optional preview media (image/video) to show </param>
/// <param name="CustomContentView">
///     Optional custom step content / MUST BE OF TYPE Avalonia.Controls.Control
/// </param>
public record CalibrationStepDescriptor(
    string StepId,
    string StatusText,
    string InstructionText,
    CalibrationCaptureTarget CaptureTarget,
    CalibrationCaptureMode CaptureMode,
    bool AllowUserModeOverride,
    double TimedDurationSeconds = 5.0,
    double StabilityThresholdMeters = 0.03,
    double StabilityHoldSeconds = 1.5,
    Uri PreviewMediaUri = null,
    object CustomContentView = null);

/// <summary>
///     A single calibration sample captured by the host for one step.
///     Device joints are raw (uncalibrated); reference device joints, if
///     provided, are already transformed into the playspace and keyed by
///     the reference device's DeviceKey.
/// </summary>
public record CalibrationSample(
    string StepId,
    (Vector3 Position, Quaternion Orientation)? HmdPose,
    (Vector3 Position, Quaternion Orientation)? LeftControllerPose,
    (Vector3 Position, Quaternion Orientation)? RightControllerPose,
    IReadOnlyList<JointSample> RawDeviceJoints,
    IReadOnlyDictionary<string, IReadOnlyList<JointSample>> ReferenceDevicesPlayspaceJoints = null);

/// <summary>
///     Result of a finished calibration sequence. If StandardTransform is
///     non-null, the host applies it to the device's calibration record
///     automatically.
/// </summary>
public record CalibrationResult(
    bool Succeeded,
    DeviceCalibrationTransform? StandardTransform = null,
    string ErrorMessage = null);

/// <summary>
///     Host-provided context of the device being calibrated, passed to
///     <see cref="ICalibrationProvider.GetSteps" /> before the capture starts.
/// </summary>
public sealed record CalibrationContext(
    ITrackingDevice Device,
    DeviceIdentity Identity,
    DeviceCalibrationTransform CurrentTransform);

/// <summary>
///     Custom, plugin-provided calibration sequence. The host drives the
///     capture state machine: it renders each step, collects samples, and
///     hands them over to this provider. Built-in routines (Automatic,
///     Manual, Rotation-only, Multi-Device Kabsch Alignment) use the same
///     contract as plugin routines (e.g. owoTrack Forward/Down).
/// </summary>
public interface ICalibrationProvider
{
    /// <summary> Steps of this calibration sequence, in capture order </summary>
    IReadOnlyList<CalibrationStepDescriptor> GetSteps(CalibrationContext context);

    /// <summary>
    ///     Called when the host captures a sample for the current step.
    ///     Return false to reject the sample and keep the step active.
    /// </summary>
    Task<bool> OnStepCapturedAsync(CalibrationSample sample, CancellationToken ct = default);

    /// <summary> Finalize the calibration and return the result </summary>
    Task<CalibrationResult> FinalizeAsync(CancellationToken ct = default);

    /// <summary> Cancel the calibration; the host discards any pending result </summary>
    Task CancelAsync();
}
