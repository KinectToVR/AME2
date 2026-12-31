
using System.Numerics;
using Amethyst.Contract;
using Amethyst.Utils;
using Newtonsoft.Json;

namespace Amethyst.Models;

// The persisted tracking configuration schema, referenced by AppSettings:
// configured devices, profiles, calibrations, joint source references, fusions, and handoff rules.

/// <summary>
///     One persisted device instance. Identity is the pair (PluginId, Serial), so
///     multiple devices from one provider keep independent settings and calibrations.
///     Profiles decide whether the configured instance participates in tracking.
/// </summary>
public class ConfiguredDeviceRecord
{
    public required string PluginId { get; set; }
    public required string Serial { get; set; }
    public string HardwareSerial { get; set; }
    public string CustomDisplayName { get; set; }
    public bool FlipEnabled { get; set; }
    public bool ExternalFlipEnabled { get; set; }
    public string ExternalFlipSourceDeviceKey { get; set; }

    [JsonIgnore] public string DeviceKey => $"{PluginId}::{Serial}";
}

/// <summary> Per-device calibration transform, stored under its DeviceKey ("PluginId::Serial") </summary>
public class CalibrationRecord
{
    public Vector3 Translation { get; set; }
    public Quaternion Rotation { get; set; } = Quaternion.Identity;

    /// <summary> Calibration transform origin (flip/rotation pivot) </summary>
    public Vector3 Origin { get; set; }

    public string DeviceFamilyId { get; set; }
    public string HardwareSerial { get; set; }

    /// <summary> Non-null until the user explicitly calibrates this variant </summary>
    public string InheritedFromVariantId { get; set; }

    public DateTimeOffset LastCalibratedUtc { get; set; }
}

/// <summary> A reference to a joint provided by a device ("PluginId::Serial") </summary>
public class JointSourceRef
{
    public required string PluginId { get; set; }
    public required string Serial { get; set; }
    public TrackedJointType JointRole { get; set; } = TrackedJointType.JointManual;

    /// <summary> Used only when JointRole == JointManual </summary>
    public int? ManualJointIndex { get; set; }

    public float Weight { get; set; } = 1.0f;

    /// <summary> Composite source key: "PluginId::Serial" </summary>
    [JsonIgnore] public string DeviceKey => $"{PluginId}::{Serial}";

    /// <summary> UI label for the referenced joint, e.g. "JointManual #2" </summary>
    [JsonIgnore]
    public string JointName => JointRole == TrackedJointType.JointManual
        ? $"JointManual #{ManualJointIndex}"
        : JointRole.ToString();

    /// <summary> True when both refs point at the same device joint </summary>
    public bool SameJointAs(JointSourceRef other) => other is not null &&
                                                       JointRole == other.JointRole &&
                                                       DeviceKey == other.DeviceKey &&
                                                       ManualJointIndex == other.ManualJointIndex;
}

public enum FusionModelType
{
    Single,
    HostPriorityFallback,
    HostWeightedBlend,
    HostComplementary,
    PluginNative
}

/// <summary> An external SteamVR device tracking handoff rule, managed by TrackingHandoffManager </summary>
public class HandoffRule
{
    /// <summary> e.g. "openvr::role::LeftController", "openvr::serial::&lt;Serial&gt;" </summary>
    public required string TargetKey { get; set; }

    public bool Enabled { get; set; } = true;

    public PoseOverrideChannels OverrideChannels { get; set; } =
        PoseOverrideChannels.Position | PoseOverrideChannels.Velocity | PoseOverrideChannels.Validity;

    /// <summary> e.g. Kinect HandLeft (or multi-source via AuxiliaryFusion) </summary>
    public JointSourceRef AuxiliarySource { get; set; }

    /// <summary> Optional native IFusionHandler or multi-sensor aux fusion </summary>
    public JointFusionConfig AuxiliaryFusion { get; set; }

    public TrackingHandoffConfig Timing { get; set; } = new();
}

/// <summary> Timing and glitch-filtering parameters of a handoff rule </summary>
public class TrackingHandoffConfig
{
    /// <summary> Native -> optical takeover ramp </summary>
    public float CrossfadeInSeconds { get; set; } = 0.12f;

    /// <summary> Optical -> native recovery ramp </summary>
    public float CrossfadeOutSeconds { get; set; } = 0.20f;

    /// <summary> Continuous Running_OK hold before releasing handoff </summary>
    public float RecoveryHoldSeconds { get; set; } = 0.15f;

    /// <summary> Return to native if the optical source also drops </summary>
    public float OpticalLossGraceSeconds { get; set; } = 0.30f;

    /// <summary> Non-Fallback_RotationOnly glitch filter </summary>
    public int DropoutConsecutiveFrames { get; set; } = 2;

    /// <summary> Live controller-to-hand offset EMA time constant </summary>
    public float HandOffsetEmaTauSeconds { get; set; } = 0.80f;
}

/// <summary> How a tracker's or handoff target's pose is fused from its sources </summary>
public class JointFusionConfig
{
    public FusionModelType Model { get; set; } = FusionModelType.Single;
    public List<JointSourceRef> PositionSources { get; set; } = [];
    public List<JointSourceRef> OrientationSources { get; set; } = [];
    public float ConfidenceThreshold { get; set; } = 0.5f;
    public float CrossfadeDurationSeconds { get; set; } = 0.15f;
    public float ComplementaryYawCorrectionRate { get; set; } = 0.05f;
    public string NativeFusionPluginId { get; set; }
    public string NativeFusionId { get; set; }
}

public enum AnchorTargetKind
{
    None,
    Hmd,
    LeftController,
    RightController,
    TrackerRole,
    DeviceJoint
}

public enum AnchorFrameMode
{
    PositionOnly,
    YawOnly,
    FullTransform
}

public enum AnchorPositionBehavior
{
    ReplacePosition,
    AddRelativeToAnchor
}

/// <summary> Anchoring a device's or tracker's pose to an HMD/controller-relative frame </summary>
public class RelativeAnchorConfig
{
    public AnchorTargetKind TargetKind { get; set; } = AnchorTargetKind.None;

    /// <summary> Only meaningful when TargetKind == TrackerRole; null otherwise </summary>
    public TrackerType? TargetTrackerRole { get; set; }

    /// <summary> Only meaningful when TargetKind == DeviceJoint; null otherwise </summary>
    public string TargetDeviceKey { get; set; }

    /// <summary> Only meaningful when TargetKind == DeviceJoint; null otherwise </summary>
    public TrackedJointType? TargetJointRole { get; set; }

    public AnchorFrameMode FrameMode { get; set; } = AnchorFrameMode.YawOnly;
    public AnchorPositionBehavior PositionBehavior { get; set; } = AnchorPositionBehavior.ReplacePosition;
    public Vector3 LocalOffset { get; set; }
    public Quaternion LocalRotationOffset { get; set; } = Quaternion.Identity;
}

public enum ProfileKind
{
    Standard = 0,
    RelaySender = 1
}

/// <summary>
///     A named tracking configuration. Profiles reference devices, trackers, device
///     fusions, and handoff rules by key; switching profiles never deletes stored
///     calibrations.
/// </summary>
public class TrackingProfile
{
    public required string Id { get; set; }
    public string DisplayName { get; set; } = "";
    public ProfileKind Kind { get; set; } = ProfileKind.Standard;

    [JsonIgnore] public bool IsRelaySender => Kind == ProfileKind.RelaySender;

    /// <summary> Devices (by DeviceKey) enabled in this profile </summary>
    public SortedSet<string> ActiveDeviceKeys { get; set; } = [];

    /// <summary> Virtual trackers (by Serial) enabled in this profile </summary>
    public SortedSet<string> EnabledTrackerSerials { get; set; } = [];

    /// <summary> Handoff rules (by TargetKey) enabled in this profile </summary>
    public SortedSet<string> EnabledHandoffTargetKeys { get; set; } = [];

    /// <summary> Device fusions (by record Id) enabled in this profile </summary>
    public SortedSet<string> EnabledDeviceFusionIds { get; set; } = [];

    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ModifiedUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
///     Persisted settings for the built-in Tracking Relay sender mode.
/// </summary>
public class RelaySenderSettings
{
    /// <summary> Stable sender instance GUID so Receiver DeviceKeys survive DHCP IP changes </summary>
    public string InstanceId { get; set; } = "";

    /// <summary> Friendly host name shown in LAN discovery and Receiver device cards </summary>
    public string DisplayName { get; set; } = "";

    /// <summary> Desired TCP/UDP port (probed upward automatically if busy) </summary>
    public int Port { get; set; } = 41769;

    /// <summary> Respond to on-demand LAN discovery probes on UDP 41768 </summary>
    public bool DiscoverableOnLan { get; set; } = true;

    /// <summary> Force TCP pose framing instead of UDP </summary>
    public bool ForceTcpOnly { get; set; } = false;
}

/// <summary>
///     Persisted connection to a remote Amethyst Tracking Relay sender host.
/// </summary>
public class RelayConnectionRecord
{
    public required string ConnectionId { get; set; }
    public string SenderInstanceId { get; set; } = "";
    public required string Host { get; set; }
    public int Port { get; set; } = 41769;
    public string DisplayName { get; set; } = "";
    public bool PreferTcpOnly { get; set; } = false;
}

/// <summary>
///     A device-level native fusion (FusionScope.DeviceFullSkeleton): the referenced
///     IFusionHandler fuses the attached sources into the target device's skeleton.
///     Per-joint fusions live inside JointFusionConfig (trackers / handoff rules).
/// </summary>
public class DeviceFusionRecord
{
    /// <summary> Stable record id, referenced by TrackingProfile.EnabledDeviceFusionIds </summary>
    public required string Id { get; set; }

    public required string TargetDeviceKey { get; set; }
    public bool Enabled { get; set; } = true;

    /// <summary> Plugin (GUID) owning the IFusionHandler implementation </summary>
    public string NativeFusionPluginId { get; set; }

    /// <summary> IFusionHandler.FusionId of the fusion implementation </summary>
    public string NativeFusionId { get; set; }

    public SortedSet<string> AttachedSourceDeviceKeys { get; set; } = [];
}
