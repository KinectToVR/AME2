using System.Numerics;

namespace Amethyst.Contract;

// Pose override channels,
// see IPoseInterceptSink and PoseOverrideCommand
[Flags]
public enum PoseOverrideChannels : uint
{
    None = 0,

    /// <summary> Override the device position </summary>
    Position = 1 << 0,

    /// <summary> Override the device orientation </summary>
    Orientation = 1 << 1,

    /// <summary> Override the device velocity </summary>
    Velocity = 1 << 2,

    /// <summary> Override TrackingResult / poseIsValid back to Running_OK </summary>
    Validity = 1 << 3
}

// Interceptable external device class,
// see InterceptableDeviceInfo
public enum InterceptDeviceClass
{
    Unknown = 0,
    Hmd = 1,
    LeftController = 2,
    RightController = 3,
    GenericTracker = 4
}

/// <summary>
///     An external (non-Amethyst) device exposed by the active service
///     endpoint for pose interception. TargetKey survives runtime device
///     index renumbering: "openvr::role::LeftController", "openvr::role::Hmd",
///     or "openvr::serial::&lt;Serial&gt;". RuntimeDeviceId is re-resolved on
///     SteamVR device events.
/// </summary>
public record InterceptableDeviceInfo(
    string TargetKey,
    uint RuntimeDeviceId,
    string Serial,
    string TrackingSystemName,
    string DisplayName,
    InterceptDeviceClass Class);

/// <summary>
///     A single pose override to inject into an external device. Pose
///     members are in OpenVR Raw World Space, the same frame as HeadsetPose
///     / BodyTracker poses.
/// </summary>
public readonly struct PoseOverrideCommand
{
    // Explicit parameterless constructor: required for the field initializers below
    public PoseOverrideCommand()
    {
    }

    /// <summary> Current runtime device index (OpenVR TrackedDeviceIndex_t, 0..63) </summary>
    public uint RuntimeDeviceId { get; init; }

    /// <summary> Channels this override applies to </summary>
    public PoseOverrideChannels Channels { get; init; }

    /// <summary> Raw world position (in meters, left-handed) </summary>
    public Vector3 PositionRawWorld { get; init; }

    /// <summary> Raw world orientation (quaternion, left-handed) </summary>
    public Quaternion OrientationRawWorld { get; init; } = Quaternion.Identity;

    /// <summary> Raw world velocity (in meters per second, left-handed) </summary>
    public Vector3 VelocityRawWorld { get; init; }

    /// <summary> 0.0 = raw passthrough, 1.0 = full override </summary>
    public float BlendAlpha { get; init; }

    /// <summary> Force TrackingResult_Running_OK / poseIsValid / deviceIsConnected </summary>
    public bool ForceValid { get; init; }
}

/// <summary>
///     Pose interception facet of a service endpoint. Implemented alongside
///     IServiceEndpoint when the endpoint's driver can hook external devices
///     (e.g. plugin_OpenVR with the 00Amethyst driver active).
/// </summary>
public interface IPoseInterceptSink
{
    /// <summary> Whether pose interception is currently available </summary>
    bool IsInterceptAvailable { get; }

    /// <summary> All external devices currently available for interception </summary>
    IReadOnlyList<InterceptableDeviceInfo> GetInterceptableDevices();

    /// <summary> Resolve a stable TargetKey to the current runtime device index </summary>
    bool TryResolveRuntimeDeviceId(string targetKey, out uint runtimeDeviceId);

    /// <summary>
    ///     Pre-hook unmodified external devices, exposed as a DynamicHub
    ///     ITrackingDeviceProvider. Read-only sources: they cannot be
    ///     calibrated as standalone FBT sensors.
    /// </summary>
    ITrackingDeviceProvider RawDevicesTap { get; }

    /// <summary> Enable or disable pose interception for a device </summary>
    Task<bool> SetInterceptEnabledAsync(uint runtimeDeviceId, bool enabled, CancellationToken ct = default);

    /// <summary> Queue pose overrides for injection; safe to call every frame </summary>
    void WritePoseOverrides(ReadOnlySpan<PoseOverrideCommand> commands);

    /// <summary>
    ///     Copy and register the unified 00Amethyst driver (cleaning up legacy entries)
    ///     and request a service restart so pose interception hooks activate.
    /// </summary>
    Task<bool> RegisterInterceptDriverAsync(CancellationToken ct = default) => Task.FromResult(false);
}
