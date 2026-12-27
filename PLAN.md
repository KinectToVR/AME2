# AME2: Episode Three, Technical Specification & Implementation Plan

Target scope: clean-slate rewrite of `Amethyst.Contract` (v3), core tracking runtime (`Amethyst`), UI ViewModels/views, Managed SHM OpenVR driver (`plugin_OpenVR` / `driver_Amethyst` / `00Amethyst`), and bundled plugins. Backwards compatibility with v2 plugins is dropped. Legacy `AmethystSettings.json` files with `SchemaVersion < 3` are backed up (`AmethystSettings.v2.bak.json`) and reset to defaults.

---

## 1. `Amethyst.Contract` v3 Specification

All legacy concepts (`Base`/`Override`, `IsProxyDevice`, hardcoded `TRACKINGRELAY` reflection, `Host.SetRelayInfoBarOverride` reflection, global `GetHookJointPose()` without device key) are removed.

### 1.1 Plugin Discovery & Metadata (`IPluginMetadata`, `IDeviceVariantMetadata`, `ICoreSetupData`)

Setup metadata, icons, variant descriptions, `IDependencyInstaller`, and `ISetupWizardProvider` MUST live in lightweight types that do not trigger native DLL loads (`Kinect10.dll`, `Kinect20.dll`, `OpenNI2.dll`) so setup and variant pickers load before SDK installation.

```csharp
public interface IPluginMetadata
{
    string Name { get; }
    string Guid { get; }                     // Static plugin identifier (PluginId)
    string? Publisher { get; }
    string? Website { get; }
    string? UpdateEndpoint { get; }
    string Version { get; }
    string? DependencyLink { get; }
    string? DependencySource { get; }
    Type? DependencyInstaller { get; }       // Implements IDependencyInstaller
    Type? SetupWizardProvider { get; }       // Implements ISetupWizardProvider (optional)
    Type? CoreSetupData { get; }             // Implements ICoreSetupData (optional)
}

public interface IDeviceVariantMetadata
{
    string DeviceFamilyId { get; }           // e.g. "k2vr.kinect360", "k2vr.kinectone"
    string DeviceFamilyName { get; }         // e.g. "Xbox 360 Kinect"
    string VariantId { get; }                // e.g. "sdk", "nite", "mod120hz"
    string VariantName { get; }              // e.g. "Microsoft Kinect SDK 1.8"
    string VariantSummary { get; }           // Localized summary string key or text
    IReadOnlyList<string> VariantTags { get; } // e.g. ["Windows", "Official SDK"]
    int VariantPriority { get; }             // Highest priority is default variant per OS
    string? ExclusiveHardwareFamily { get; } // Contention group, e.g. "usb.kinect360"
}

public record SetupInfoDialogData(
    string TitleKey,
    string BodyKey,
    IReadOnlyList<string> BulletKeys,
    string? WarningKey = null,
    bool RequireExplicitConfirm = false      // Cancel / Ok gate (used by service endpoints)
);

public interface ICoreSetupData
{
    object PluginIcon { get; }               // Avalonia.Controls.Control
    string GroupName { get; }
    Type PluginType { get; }                 // typeof(ITrackingDeviceProvider) or typeof(IServiceEndpoint)
    IDeviceVariantMetadata? Variant { get; }
    SetupInfoDialogData? InfoDialog { get; }
}
```

### 1.2 Universal Device Provider (`ITrackingDeviceProvider` & `ITrackingDevice`)

Every tracking plugin exports `ITrackingDeviceProvider` via MEF (`[Export(typeof(ITrackingDeviceProvider))]`). Single-device plugins inherit from `SingleDeviceProvider<TDevice>`.

```csharp
public enum DeviceDiscoveryMode
{
    StaticOrManual, // Host persists (PluginId, Serial) and calls CreateDeviceAsync(savedSerial) on startup
    DynamicHub      // Provider manages Devices itself (e.g. Tracking Relay, hot-plug USB hub, OpenVR RawDevicesTap)
}

public record DeviceIdentity(
    string PluginId,
    string Serial,
    string? HardwareSerial,
    string? DeviceFamilyId,
    string? VariantId
)
{
    public string DeviceKey => $"{PluginId}::{Serial}";
}

public interface ITrackingDeviceProvider
{
    DeviceDiscoveryMode DiscoveryMode { get; }
    ObservableCollection<ITrackingDevice> Devices { get; } // Host marshals CollectionChanged to UIThread
    object? ProviderSettingsRoot { get; }                  // Optional Avalonia.Controls.Control
    bool SupportsMultipleDevices { get; }

    Task OnLoad();
    Task<ITrackingDevice?> CreateDeviceAsync(string? savedSerial = null, CancellationToken ct = default);
    Task RemoveDeviceAsync(ITrackingDevice device, CancellationToken ct = default);
    Task Shutdown();
}

public abstract class SingleDeviceProvider<TDevice> : ITrackingDeviceProvider
    where TDevice : class, ITrackingDevice
{
    protected TDevice? Instance { get; private set; }
    public DeviceDiscoveryMode DiscoveryMode => DeviceDiscoveryMode.StaticOrManual;
    public ObservableCollection<ITrackingDevice> Devices { get; } = [];
    public virtual object? ProviderSettingsRoot => null;
    public virtual bool SupportsMultipleDevices => false;

    protected abstract TDevice CreateInstance();
    public virtual async Task OnLoad()
    {
        Instance = CreateInstance();
        await Instance.OnLoad();
        Devices.Add(Instance);
    }
    public Task<ITrackingDevice?> CreateDeviceAsync(string? savedSerial = null, CancellationToken ct = default)
        => Task.FromResult<ITrackingDevice?>(Instance);
    public Task RemoveDeviceAsync(ITrackingDevice device, CancellationToken ct = default)
        => Task.CompletedTask;
    public virtual Task Shutdown() => Instance?.Shutdown() ?? Task.CompletedTask;
}
```

Additions/changes on `ITrackingDevice`:
- `string Serial { get; }` (stable per instance; defaults to `PluginId` for single-device plugins; e.g. USB serial, `kinect-0`, or Relay node ID for multi-instance).
- `string? HardwareSerial { get; }` (optional physical USB/sensor serial used for USB contention detection and calibration inheritance matching).
- `string DisplayName { get; }` (mutable or default plugin name, e.g. `"Xbox 360 Kinect #2"`).
- `TrackerPresetId DefaultRecommendedPreset { get; }` (default: `SevenPoint`, `WaistOnly` for IMUs, `Custom` otherwise).
- `bool IsReadOnlySource { get; }` (default `false`; `true` for diagnostic/tap sources such as `RawDevicesTap` that cannot be calibrated as standalone FBT sensors).
- `IFusionHandler? FusionHandler { get; }` (optional native fusion capability exposed by the device).
- `ICalibrationProvider? CalibrationProvider { get; }` (optional custom calibration steps).

Additions on `TrackedJoint`:
- `float PositionConfidence { get; set; } = 1.0f;` (clamped `[0, 1]`; `0` if `StateNotTracked`, `0.4` default if `StateInferred` when plugin does not provide granular values, `1.0` if `StateTracked`).
- `float OrientationConfidence { get; set; } = 1.0f;` (clamped `[0, 1]`; orientation-only IMUs set `PositionConfidence = 0f, OrientationConfidence = 1f`).
- `long PoseTimestampUs { get; private set; }` (monotonic microseconds via `Stopwatch.GetTimestamp()`, replacing wall-clock `DateTime.Now.Ticks` which jumps on NTP adjustments).

### 1.3 Host Interface (`IAmethystHost`) Changes

- Remove `GetHookJointPose(bool)` / `GetTransformJointPose(bool)` / `IsTrackedJointValid(TrackedJointType)` implicit-base overloads; replace with:
  - `(Vector3 Position, Quaternion Orientation)? GetJointPose(string deviceKey, TrackedJointType jointType, bool calibrated = false);`
  - `bool TryGetDeviceCalibration(string deviceKey, out DeviceCalibrationTransform transform);`
- Add first-class `void SetPluginInfoBar(InfoBarData? data);` (replaces `Host.GetType().GetMethod("SetRelayInfoBarOverride")` reflection hack in `plugin_OpenVR/OpenVR.cs:213`).
- Add `Task<ElevatedCommandResult> RunElevatedAsync(ElevatedCommandRequest request, IProgress<string>? logOutput = null, CancellationToken ct = default);` (also exposed on `IDependencyInstaller.ILocalizationHost` and `ISetupWizardHost`).
- Add `IReadOnlyList<(DeviceIdentity Identity, ITrackingDevice Device)> GetActiveDevices();` for plugin inspection if needed.

### 1.4 Native Fusion Contract (`IFusionHandler`)

No proxy camera interface is added. Plugins implementing native fusion receive the live `ITrackingDevice` instance plus `FusionSourceContext`. Same-plugin instances share a `ModuleAssemblyLoadContext` and support direct casts (`candidate is MyDevice`). Cross-plugin instances sit in separate ALCs and match via `DeviceIdentity` (`PluginId`/`DeviceFamilyId`) using contract members or `FusionSourceContext.ReadSnapshot()`.

```csharp
public enum FusionScope
{
    DeviceFullSkeleton, // Configured once on the target device; outputs fused TrackedJoints directly
    PerJoint            // Replaces host blender on specific AppTracker joint slots
}

public enum FusionSupportLevel
{
    Unsupported = 0,
    Supported   = 1,
    Recommended = 2
}

public record FusionCompatibility(FusionSupportLevel Level, string? ReasonKey = null);

public readonly struct DeviceCalibrationTransform
{
    public Quaternion Rotation { get; init; }
    public Vector3 Translation { get; init; }
    public Vector3 Origin { get; init; }
    public bool IsFlipped { get; init; }
    public bool IsCalibrated { get; init; }
}

public interface IFusionSourceContext
{
    DeviceIdentity Identity { get; }
    DeviceCalibrationTransform Calibration { get; }
    // Lock-free copy of latest joint snapshot so self-updating sources never tear
    int CopyLatestJoints(Span<JointSample> destination);
    long LastUpdateTimestampUs { get; }
}

public readonly struct FusionUpdateArgs
{
    public double DeltaTimeSeconds { get; init; }
    public long FrameTimestampUs { get; init; }
    public TrackedJointType? TargetJoint { get; init; } // Null for DeviceFullSkeleton scope
    public (Vector3 Position, Quaternion Orientation)? HmdPose { get; init; }
}

public interface IFusionHandler
{
    string FusionId { get; }
    string DisplayName { get; }
    FusionScope Scope { get; }
    object? SettingsInterfaceRoot { get; }

    FusionCompatibility CheckCompatibility(ITrackingDevice candidate, DeviceIdentity candidateIdentity);
    void AttachSource(ITrackingDevice sourceDevice, IFusionSourceContext sourceContext);
    void DetachSource(ITrackingDevice sourceDevice);
    void OnFusionUpdate(in FusionUpdateArgs args);

    // Used only when Scope == PerJoint; returns fused Playspace pose + confidences
    bool TryEvaluateJoint(TrackedJointType joint, out JointSample fusedSample);
}
```

### 1.5 Custom Calibration Contract (`ICalibrationProvider`)

Generalizes `_CalibrateAutomaticRotation` into a host-driven state machine shared by built-in routines (Automatic, Manual, Rotation-only, Multi-Device Kabsch Alignment) and plugin routines (`plugin_owoTrackVR` Forward/Down, 120+ Hz stereo extrinsics).

```csharp
public enum CalibrationCaptureTarget { FullPose, PositionOnly, OrientationOnly }
public enum CalibrationCaptureMode   { Stability, Timed, ManualConfirm, UserChoice }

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
    Uri? PreviewMediaUri = null,
    object? CustomContentView = null
);

public record CalibrationSample(
    string StepId,
    (Vector3 Position, Quaternion Orientation)? HmdPose,
    (Vector3 Position, Quaternion Orientation)? LeftControllerPose,
    (Vector3 Position, Quaternion Orientation)? RightControllerPose,
    IReadOnlyList<JointSample> RawDeviceJoints,
    IReadOnlyDictionary<string, IReadOnlyList<JointSample>>? ReferenceDevicesPlayspaceJoints
);

public record CalibrationResult(
    bool Succeeded,
    DeviceCalibrationTransform? StandardTransform = null, // Applied by host if non-null
    string? ErrorMessage = null
);

public interface ICalibrationProvider
{
    IReadOnlyList<CalibrationStepDescriptor> GetSteps(CalibrationContext context);
    Task<bool> OnStepCapturedAsync(CalibrationSample sample, CancellationToken ct = default);
    Task<CalibrationResult> FinalizeAsync(CancellationToken ct = default);
    Task CancelAsync();
}
```

### 1.6 Multi-Step Setup Wizard Contract (`ISetupWizardProvider`)

```csharp
public interface ISetupWizardStep
{
    string StepId { get; }
    string Title { get; }
    object ContentView { get; }              // Avalonia.Controls.Control
    bool CanProceed { get; }
    bool IsBusy { get; }
    event EventHandler? StateChanged;

    Task OnEnterAsync(ISetupWizardHost host, CancellationToken ct = default);
    Task<bool> OnNextAsync(ISetupWizardHost host, CancellationToken ct = default);
    Task OnLeaveAsync(CancellationToken ct = default);
}

public interface ISetupWizardHost
{
    void AppendLog(string line, LogSeverity severity = LogSeverity.Info);
    void ReportProgress(double? fraction01, string? statusText = null);
    Task<ElevatedCommandResult> RunElevatedAsync(ElevatedCommandRequest request, CancellationToken ct = default);
    string RequestLocalizedString(string key);
}

public interface ISetupWizardProvider
{
    string WizardTitle { get; }
    IReadOnlyList<ISetupWizardStep> CreateSteps();
}
```

### 1.7 Pose Interception Endpoint Facet (`IPoseInterceptSink`)

Optional interface implemented alongside `IServiceEndpoint` (e.g. `plugin_OpenVR` when `00Amethyst` is active).

```csharp
[Flags]
public enum PoseOverrideChannels : uint
{
    None        = 0,
    Position    = 1 << 0,
    Orientation = 1 << 1,
    Velocity    = 1 << 2,
    Validity    = 1 << 3 // Override TrackingResult/poseIsValid back to Running_OK
}

public enum InterceptDeviceClass
{
    Unknown         = 0,
    Hmd             = 1,
    LeftController  = 2,
    RightController = 3,
    GenericTracker  = 4
}

public record InterceptableDeviceInfo(
    string TargetKey,          // Stable key: "openvr::role::LeftController", "openvr::role::Hmd", or "openvr::serial::<Serial>"
    uint RuntimeDeviceId,      // Current OpenVR TrackedDeviceIndex_t (0..63), re-resolved on SteamVR events
    string Serial,             // Prop_SerialNumber_String
    string TrackingSystemName, // Prop_TrackingSystemName_String (e.g. "holographic", "oculus", "lighthouse")
    string DisplayName,        // Prop_ModelNumber_String + role
    InterceptDeviceClass Class
);

public readonly struct PoseOverrideCommand
{
    public uint RuntimeDeviceId { get; init; }
    public PoseOverrideChannels Channels { get; init; }
    public Vector3 PositionRawWorld { get; init; }    // OpenVR Raw World Space (same frame as HeadsetPose / BodyTracker)
    public Quaternion OrientationRawWorld { get; init; }
    public Vector3 VelocityRawWorld { get; init; }
    public float BlendAlpha { get; init; }            // 0.0 = raw passthrough, 1.0 = full override
    public bool ForceValid { get; init; }
}

public interface IPoseInterceptSink
{
    bool IsInterceptAvailable { get; }
    IReadOnlyList<InterceptableDeviceInfo> GetInterceptableDevices();
    bool TryResolveRuntimeDeviceId(string targetKey, out uint runtimeDeviceId);

    // Exposes pre-hook unmodified SteamVR devices as a DynamicHub ITrackingDeviceProvider
    ITrackingDeviceProvider RawDevicesTap { get; }

    Task<bool> SetInterceptEnabledAsync(uint runtimeDeviceId, bool enabled, CancellationToken ct = default);
    void WritePoseOverrides(ReadOnlySpan<PoseOverrideCommand> commands);
}
```

---

## 2. Core Engine Architecture (`Amethyst/Classes/`, `Amethyst/Models/`)

### 2.1 Configuration Schema (`AppSettings` v3)

Stored in `AppData/LocalState/AmethystSettings.json` with `SchemaVersion = 3`:

```csharp
public class AppSettingsV3
{
    public int SchemaVersion { get; set; } = 3;
    public string ActiveProfileId { get; set; } = "default";
    public List<TrackingProfile> Profiles { get; set; } = [];
    public string ServiceEndpointPluginId { get; set; } = "";
    public SortedSet<string> DisabledPluginIds { get; set; } = [];

    // Configured static/manual device instances + per-device settings
    public List<ConfiguredDeviceRecord> ConfiguredDevices { get; set; } = [];

    // Calibration stored separately per DeviceKey ("PluginId::Serial")
    public Dictionary<string, CalibrationRecord> Calibrations { get; set; } = [];

    // Device-level (Scope == DeviceFullSkeleton) native fusions
    public List<DeviceFusionRecord> DeviceFusions { get; set; } = [];

    // Virtual FBT trackers spawned by Amethyst (never mixed with external intercept overrides)
    public ObservableCollection<AppTracker> Trackers { get; set; } = [];

    // External SteamVR device Tracking Handoff rules (managed by TrackingHandoffManager)
    public ObservableCollection<HandoffRule> HandoffRules { get; set; } = [];
}

public class ConfiguredDeviceRecord
{
    public required string PluginId { get; set; }
    public required string Serial { get; set; }
    public string? HardwareSerial { get; set; }
    public string? CustomDisplayName { get; set; }
    public bool FlipEnabled { get; set; }
    public bool ExternalFlipEnabled { get; set; }
    public string? ExternalFlipSourceDeviceKey { get; set; }
}

public class CalibrationRecord
{
    public Vector3 Translation { get; set; } = Vector3.Zero;
    public Quaternion Rotation { get; set; } = Quaternion.Identity;
    public Vector3 Origin { get; set; } = Vector3.Zero;
    public string? DeviceFamilyId { get; set; }
    public string? HardwareSerial { get; set; }
    public string? InheritedFromVariantId { get; set; } // Non-null until user explicitly calibrates this variant
    public DateTimeOffset LastCalibratedUtc { get; set; }
}

public class JointSourceRef
{
    public required string PluginId { get; set; }
    public required string Serial { get; set; }
    public TrackedJointType JointRole { get; set; }
    public int? ManualJointIndex { get; set; } // Used only when JointRole == JointManual
    public float Weight { get; set; } = 1.0f;
    public string DeviceKey => $"{PluginId}::{Serial}";
}

public enum FusionModelType
{
    Single,
    HostPriorityFallback,
    HostWeightedBlend,
    HostComplementary,
    PluginNative
}

public class HandoffRule
{
    public required string TargetKey { get; set; }              // e.g. "openvr::role::LeftController", "openvr::serial::<Serial>"
    public bool Enabled { get; set; } = true;
    public PoseOverrideChannels OverrideChannels { get; set; } =
        PoseOverrideChannels.Position | PoseOverrideChannels.Velocity | PoseOverrideChannels.Validity;
    public JointSourceRef? AuxiliarySource { get; set; }        // e.g. Kinect HandLeft (or multi-source via AuxiliaryFusion)
    public JointFusionConfig? AuxiliaryFusion { get; set; }     // Optional native IFusionHandler or multi-sensor aux fusion
    public TrackingHandoffConfig Timing { get; set; } = new();
}

public class TrackingHandoffConfig
{
    public float CrossfadeInSeconds { get; set; } = 0.12f;      // Native -> optical takeover ramp
    public float CrossfadeOutSeconds { get; set; } = 0.20f;     // Optical -> native recovery ramp
    public float RecoveryHoldSeconds { get; set; } = 0.15f;     // Continuous Running_OK hold before releasing handoff
    public float OpticalLossGraceSeconds { get; set; } = 0.30f; // Return to native if optical source also drops
    public int DropoutConsecutiveFrames { get; set; } = 2;      // Non-Fallback_RotationOnly glitch filter
    public float HandOffsetEmaTauSeconds { get; set; } = 0.80f; // Live controller-to-hand offset EMA time constant
}

public class JointFusionConfig
{
    public FusionModelType Model { get; set; } = FusionModelType.Single;
    public List<JointSourceRef> PositionSources { get; set; } = [];
    public List<JointSourceRef> OrientationSources { get; set; } = [];
    public float ConfidenceThreshold { get; set; } = 0.5f;
    public float CrossfadeDurationSeconds { get; set; } = 0.15f;
    public float ComplementaryYawCorrectionRate { get; set; } = 0.05f;
    public string? NativeFusionPluginId { get; set; }
    public string? NativeFusionId { get; set; }
}

public enum AnchorTargetKind { None, Hmd, LeftController, RightController, TrackerRole }
public enum AnchorFrameMode  { PositionOnly, YawOnly, FullTransform }
public enum AnchorPositionBehavior { ReplacePosition, AddRelativeToAnchor }

public class RelativeAnchorConfig
{
    public AnchorTargetKind TargetKind { get; set; } = AnchorTargetKind.None;
    public TrackerType? TargetTrackerRole { get; set; }
    public AnchorFrameMode FrameMode { get; set; } = AnchorFrameMode.YawOnly;
    public AnchorPositionBehavior PositionBehavior { get; set; } = AnchorPositionBehavior.ReplacePosition;
    public Vector3 LocalOffset { get; set; } = Vector3.Zero;
    public Quaternion LocalRotationOffset { get; set; } = Quaternion.Identity;
}
```

### 2.2 Device Lifecycle, Soft Bindings, Calibration Carry-Over & USB Contention

1. **Startup**:
   - Load all enabled `ITrackingDeviceProvider` MEF exports and call `provider.OnLoad()`.
   - For `DiscoveryMode == StaticOrManual`: iterate `ConfiguredDevices` matching `PluginId` and call `provider.CreateDeviceAsync(record.Serial)`.
   - For `DiscoveryMode == DynamicHub`: do NOT call `CreateDeviceAsync`; subscribe to `provider.Devices.CollectionChanged` (marshaled to `Dispatcher.UIThread` for UI, atomic dictionary swap for tracking thread).
2. **Soft Binding Resolution**:
   - Every `JointSourceRef` binds by `(PluginId, Serial)`. If a device is disconnected or not yet discovered by a `DynamicHub`, resolution returns `null` (tracker reports `StateNotTracked` or falls back to secondary fusion source) without deleting the binding or calibration. When the device appears in `provider.Devices`, it reattaches on the next frame.
3. **4-Consumer Reference-Counted Auto-Init (`DeviceLifecycleManager`)**:
   - A concrete `ITrackingDevice` is active iff `RefCount(deviceKey) > 0`, where active consumers are:
     1. Any enabled `AppTracker` or enabled `HandoffRule` referencing `deviceKey`.
     2. Any active `DeviceFusionRecord` referencing `deviceKey` as target or attached source.
     3. Current `SkeletonView` preview selection (`PreviewDeviceKey`).
     4. Currently selected item on the `Devices` page (`InspectedDeviceKey`).
   - Transitions: `0 -> 1` immediately queues `device.Initialize()`. `1 -> 0` starts a **4-second debounce timer**; if still `0` on expiry, calls `device.Shutdown()`. Prevents USB power-cycling when switching tabs.
4. **Calibration Inheritance**:
   - When adding or switching to a device `D` whose `Calibrations[D.DeviceKey]` does not exist:
     1. Search `Calibrations.Values` with matching `DeviceFamilyId` and matching non-null `HardwareSerial`.
     2. Fallback: first entry with matching `DeviceFamilyId`.
     3. If found, copy `(Translation, Rotation, Origin)` into `Calibrations[D.DeviceKey]` with `InheritedFromVariantId = sourceVariantId`.
   - Any explicit calibration completion clears `InheritedFromVariantId = null`.
5. **USB Contention Guard**:
   - Before initializing a device with non-null `ExclusiveHardwareFamily`, scan initialized devices with the same `ExclusiveHardwareFamily` and different `VariantId`. If `HardwareSerial` matches (or either `HardwareSerial` is null), block init and emit a contention warning offering *"Switch variant"* (shut down conflicting variant and initialize target).

### 2.3 Six-Stage Lock-Free Tracking Pipeline (`TrackingEngine`)

Runs on a dedicated high-priority tracking thread (`~120 Hz` or paced to fastest active device/endpoint). UI never locks the tracking loop; instead, stage 6 publishes an immutable `TrackingFrameSnapshot` via `Volatile.Write` / double-buffered struct swap.

#### Stage 1: Device Snapshot & Topological Ordering
- Build DAG edges:
  - Device fusion edge: `SourceDeviceKey -> TargetDeviceKey`.
  - Relative anchor edge: `ParentTrackerRole -> ChildTrackerRole`.
- Validate acyclicity via Kahn's algorithm whenever config changes (cycles rejected at config mutation time and disabled in UI pickers).
- Poll each active device with `!device.IsSelfUpdateEnabled` via `device.Update()`, then copy all `TrackedJoint` structs into a per-frame `DeviceFrameCache[deviceKey]` (`JointSample[]`) under a lightweight snapshot copy. Self-updating devices write into a double buffer or copy atomically via `CopyLatestJoints`.

#### Stage 2: Per-Device Calibration & Per-Device Flip (Device -> Playspace)
For each joint `j` of device `d`:
- Read `cal = Calibrations[d.DeviceKey]`.
- If `d.IsFlipSupported && config.FlipEnabled`: compute flip state per device `d` (either internal facing-away heuristic against HMD yaw or external waist orientation from `ExternalFlipSourceDeviceKey`), applying `180 deg` yaw around `cal.Origin` and left/right joint swap on `d`'s snapshot.
- Transform to Playspace:
  - `p_play = Vector3.Transform(j.Position - cal.Origin, cal.Rotation) + cal.Origin + cal.Translation`
  - `q_play = Quaternion.Normalize(cal.Rotation * j.Orientation)`
- Keep raw device-space copy available for `IFusionHandler` / `ICalibrationProvider`.

#### Stage 3: Multi-Model Fusion
- **3A. Device-Level Native Fusion (`Scope == DeviceFullSkeleton`)**:
  - In topological order, invoke `handler.OnFusionUpdate(args)` after all attached source devices have completed Stages 1 and 2.
  - Refresh target device's Playspace snapshot from its updated `TrackedJoints`.
- **3B. Per-Joint Fusion (`AppTracker`)**:
  - `Single`: read `PositionSources[0]` and `OrientationSources[0]`.
  - `HostPriorityFallback`: iterate sources in priority order; pick first with `State == StateTracked && Confidence >= Threshold`. On active source index change, crossfade `(Position, Orientation)` over `CrossfadeDurationSeconds` using real `dt` (`alpha = Clamp(elapsed / duration, 0, 1)`, `Vector3.Lerp`, `Quaternion.Slerp`).
  - `HostWeightedBlend`:
    - Per-source effective weight: `w_i = baseWeight_i * stateFactor_i * confidence_i * stability_i`, where `stateFactor` is `1.0` (`Tracked`), `0.35` (`Inferred`), `0.0` (`NotTracked`), and `stability_i = 1 / (1 + k * jitterRms_i)`. Drop sources with `confidence_i < Threshold` unless all sources are below threshold (then keep highest).
    - Position: `p = sum(w_i * p_i) / sum(w_i)`.
    - Orientation (hemisphere-aligned Markley/weighted linear approximation): align every `q_i` to reference `q_0` (`if Quaternion.Dot(q_0, q_i) < 0: q_i = -q_i`), compute `q = Quaternion.Normalize(sum(w_i * q_i))`.
  - `HostComplementary`:
    - Position from `PositionSources` (optical); Orientation from `OrientationSources` (IMU).
    - Optional slow yaw correction when optical orientation confidence >= 0.7: decompose yaw error `dYaw = WrapPi(Yaw(q_opt) - Yaw(q_imu))`, integrate `yawOffset += Clamp(dYaw * rate * dt, -maxStep, maxStep)`, output `CreateFromYawPitchRoll(yawOffset, 0, 0) * q_imu`.
  - `PluginNative` (`Scope == PerJoint`): call `handler.OnFusionUpdate(args)` + `handler.TryEvaluateJoint(role, out sample)`.
- **3C. `TrackingHandoffManager` (Evaluates Enabled `HandoffRules` Against `DeviceFrameCache`)**:
  - Kept strictly separate from virtual FBT `AppTracker`s (no `TrackerType` enum hacks or `Connect Trackers` interference) while sharing the exact same `DeviceFrameCache`, `DeviceLifecycleManager` ref-counting, `IFusionHandler`, and calibrated Playspace poses.
  - For each enabled `HandoffRule` whose `TargetKey` resolves via `IPoseInterceptSink.TryResolveRuntimeDeviceId(TargetKey, out openVRID)`:
    - Primary input = `RawDevicesTap` external device `(p_raw, q_raw, conf_pos_raw, trackingResult_raw)`; Auxiliary input = `rule.AuxiliarySource` / `rule.AuxiliaryFusion` `(p_aux, q_aux, conf_aux)`.
    - **Offset calibration during native tracking**: while `conf_pos_raw >= 0.9` (`TrackingResult_Running_OK`) and `conf_aux >= 0.7`, update controller-local offset `delta_local = Transform(p_raw - p_aux, Inverse(q_raw))` via `emaDelta = Lerp(emaDelta, delta_local, 1 - exp(-dt / HandOffsetEmaTauSeconds))`.
    - **States** (tracked per `TargetKey` inside `TrackingHandoffManager`):
      1. `Native` (`blendAlpha = 0.0`): raw device passes through unmodified in `00Amethyst`. Transition to `ActiveHandoff` immediately on `TrackingResult_Fallback_RotationOnly (300)` or after `DropoutConsecutiveFrames` consecutive frames with `conf_pos_raw < 0.5`, provided `conf_aux >= 0.5`.
      2. `ActiveHandoff`: ramp `blendAlpha -> 1.0` over `CrossfadeInSeconds`; output `p_out = p_aux + Transform(emaDelta, q_raw)` (velocity from finite difference) on `rule.OverrideChannels` (default `Position | Velocity | Validity`, preserving native controller IMU orientation, buttons, triggers, and haptics).
      3. `Recovering`: entered when pre-hook raw status reports `TrackingResult_Running_OK (200)` with `PoseValid == true` continuously for `RecoveryHoldSeconds` (hysteresis prevents edge-of-FOV flicker). Ramp `blendAlpha -> 0.0` over `CrossfadeOutSeconds`, then return to `Native`.
      4. **Dual loss guard**: if `conf_aux < 0.5` for `> OpticalLossGraceSeconds` during `ActiveHandoff`, ramp `blendAlpha -> 0.0` back to the controller driver's own 3-DoF/arm-model pose rather than freezing mid-air.

#### Stage 4: Relative Joint Offsets DAG & Special Rotation Modes
Evaluate `AppTracker`s in topological anchor order:
- Resolve `OrientationTrackingOption`:
  - `DeviceInferredRotation`: use Stage 3 fused Playspace orientation.
  - `SoftwareCalculatedRotation` / `V2`: compute foot orientation from resolved Playspace `Knee`, `Foot`, `FootTip` joints of the primary position source (not global base device).
  - `FollowHmdRotation`: use raw `ServiceEndpoint.HmdPose.Orientation` (never apply device calibration rotation).
  - `DisableJointRotation`: `Quaternion.Identity`.
- Apply `RelativeAnchorConfig` if `TargetKind != None`:
  - Fetch anchor pose `(p_a, q_a)` from HMD, Left/Right Controller (`IServiceEndpoint`), or already-evaluated parent `AppTracker`.
  - Compute anchor frame rotation `q_frame`:
    - `PositionOnly`: `Quaternion.Identity`
    - `YawOnly`: extract yaw around `+Y` (`yaw = atan2(2*(w*y + x*z), 1 - 2*(y*y + z*z))`), `q_frame = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw)`
    - `FullTransform`: `q_a`
  - Position:
    - `ReplacePosition` (IMU mode): `p_out = p_a + Vector3.Transform(anchor.LocalOffset, q_frame)`
    - `AddRelativeToAnchor`: `p_out = p_a + Vector3.Transform(p_stage3 + anchor.LocalOffset, q_frame)`
  - Apply user manual `PositionOffset` and `OrientationOffset`.

#### Stage 5: Real `dt`-Aware Filters
Replace hardcoded `OneEuroFilter(120.0f)` and `LowPassFilter(6.9f, 0.005f)` in `AppTracker.cs:13-15` with real `dt` computed from monotonic `Stopwatch.GetTimestamp()` (clamped `dt in [1e-4, 0.1]` s):
- `OneEuroFilter`: pass actual `rate = 1.0f / dt` (or `dt` directly) into derivative and signal smoothing factors `alpha(cutoff, dt) = 1 / (1 + tau / dt)` where `tau = 1 / (2 * pi * cutoff)`.
- `LowPassFilter`: `alpha = dt / (rc + dt)` where `rc = 1 / (2 * pi * cutoffHz)`.
- `Lerp` / `Slerp` / `SlerpSlow`: exponential time-constant form `alpha = 1 - exp(-dt / tau)` instead of constant per-tick blend factors, guaranteeing identical cutoff frequency at 30 Hz, 60 Hz, 90 Hz, and 120+ Hz.
- Bypass position filter if `sourceDevice.IsPositionFilterBlockingEnabled`.

#### Stage 6: Physics, Replay, Endpoint Dispatch & UI Snapshot
- Compute finite-difference `Velocity`, `Acceleration`, `AngularVelocity`, `AngularAcceleration` using real `dt` unless `sourceDevice.IsPhysicsOverrideEnabled`.
- Apply `ReplayManager` playback override if active.
- Dispatch outputs:
  - Virtual FBT `AppTracker`s -> `IServiceEndpoint.UpdateTrackerPoses(...)`.
  - `TrackingHandoffManager` active `PoseOverrideCommand`s -> `IPoseInterceptSink.WritePoseOverrides(...)`.
- Publish `TrackingFrameSnapshot` (per-device FPS, latency ms, joint confidences, active fusion weights, raw vs fused poses, per-target Handoff state & `blendAlpha`) for `SkeletonView` and Diagnostics UI.

---

## 3. OpenVR Driver Transport, SHM ABI, RPC & Existing Bug Fixes

### 3.1 Existing Bugs in `Plugins/plugin_OpenVR/driver_Amethyst/` (Confirmed by Code Inspection)

These concrete defects MUST be fixed during Stage 3:

1. **`DriverService.cpp:139` ignores `id` parameter**:
   `DriverService::SetDriverPose(unsigned int id, DriverPose::Reader tracker)` always calls `return SetDriverPose(0, std::move(pose));`, overwriting HMD (index 0) regardless of target device ID.
2. **`ServerProvider.cpp:264-284` missing `qWorldFromDriver` transform & channel mask**:
   `HandleDevicePoseUpdated` copies Playspace `vecPosition` and `qRotation` verbatim into `vr::DriverPose_t`, ignoring `pose.qWorldFromDriverRotation` and `pose.vecWorldFromDriverTranslation`. For WMR (`holographic`) and Oculus drivers where driver space != SteamVR Playspace, this teleports the controller. It also fails to update `vecVelocity` / `result` (`TrackingResult_Running_OK`) and only skips rotation when `openVRID == 0` instead of honoring a channel mask.
3. **`ServerProvider.cpp:264-298` unsynchronized `std::map` data race**:
   `pose_overrides_` is read from concurrent SteamVR driver threads inside `DetourTrackedDevicePoseUpdated` while inserted/erased from the Cap'n Proto RPC thread (`SetPoseOverride`/`UpdateDriverPose`) with no mutex or atomics (UB/crash).
4. **`BodyTracker.cpp:103-199` unsynchronized `_pose` / `_active` / `_valid`**:
   Mutated by the Cap'n Proto thread in `set_pose`/`set_state` while read simultaneously by `ServerProvider::RunFrame()` -> `BodyTracker::update()`, causing torn poses.
5. **`ServerProvider.cpp:104` binds `0.0.0.0:1234` + cross-thread `TrackedDeviceAdded`**:
   `capnp::EzRpcServer(..., "*", 1234)` listens on all network interfaces on hardcoded port 1234 (port conflicts, Windows Firewall prompt, LAN exposure) and invokes `vr::VRServerDriverHost()->TrackedDeviceAdded(...)` from the RPC thread instead of SteamVR's `RunFrame()` thread.
6. **`InterfaceHookInjector.cpp` / `CMakeLists.txt` Windows-only hooks**:
   `USE_HOOKS=1` links MinHook only under `WIN32`, leaving Linux `00Amethyst` without vtable detour support.

### 3.2 IPC Architecture: Pure SHM (Data Planes + SPSC Command/Response Ring)

Current `plugin_OpenVR` <-> `driver_Amethyst` ALREADY replaced COM with Cap'n Proto (`driver.capnp`, `TcpRpcClient` + `RpcDispatcher.cs`). Inspecting all 9 methods in `driver.capnp` and every call site in `OpenVR.cs` shows that once SHM carries hot state, only **4 fixed-size cold commands** remain:

| Legacy `driver.capnp` Method | v3 Transport | Mechanism |
|---|---|---|
| `getVersion()` | SHM Header | `Header.AbiVersion` + `Header.DriverCapabilities` |
| `pingDriverService()` | SHM Header | `Header.DriverHeartbeatUs` / `Header.HostHeartbeatUs` |
| `updateTracker(TrackerBase)` | SHM Data Plane | `VirtualTrackers[16]` (per-slot seqlock) |
| `setDriverPose(id, DriverPose)` | SHM Data Plane | `PoseOverrides[64]` (per-slot seqlock) |
| `enableOverride(id, bool)` | SHM Data Plane + Cmd | `PoseOverrides[id].Flags` + `OpCode = 3` (`SetInterceptEnabled`) |
| `updateInputBoolean` / `Scalar` | SHM Data Plane | `ControllerInputs[2]` (`uint32 BoolMask` + `float[4] Scalars`) |
| `setTrackerState(TrackerBase)` | SHM SPSC Cmd Ring | `OpCode = 1` (`SetTrackerState`) drained on `ServerProvider::RunFrame()` |
| `requestVrRestart(message)` | SHM SPSC Cmd Ring | `OpCode = 2` (`RequestVrRestart`) drained on `ServerProvider::RunFrame()` |
| *(New)* `GetInterceptableDevices` | `OpenVR.System` + SHM | `RawExternalDevices[64]` + `OpCode = 4` (`RefreshDeviceMeta`) |

**Decision: Use Pure SHM (Data Planes + SPSC Command/Response Ring) and remove Cap'n Proto, KJ, `Capnp.Net.Runtime`, `RpcDispatcher.cs`, and TCP port 1234 completely.**
- **Why not keep Cap'n Proto alongside SHM?** Every remaining command fits in <= 256 bytes, is strictly single-producer/single-consumer (Amethyst <-> `vrserver`), and needs to execute on SteamVR's `RunFrame()` thread anyway. Dropping Cap'n Proto removes the heaviest C++/vcpkg dependency in the repo, eliminates TCP firewall prompts on Windows, and eliminates socket/port isolation issues inside Linux SteamVR Pressure Vessel.
- **Escape hatch**: If arbitrary variable-length RPC schemas are ever needed later, `Header.ControlPort` is reserved in the header so a loopback/UDS Cap'n Proto sidecar could be reattached without changing the hot SHM layout.

### 3.3 Exact `AmethystShmRegion` Memory Layout (C++20 / C# Blittable ABI)

Shared header (`driver_Amethyst/include/ShmProtocol.h` mirrored 1:1 in `plugin_OpenVR/Utils/ShmProtocol.cs`, verified by `sizeof` and `Marshal.OffsetOf` unit tests). All structs use explicit 8-byte alignment (`alignas(8)` / `[StructLayout(LayoutKind.Explicit)]`), little-endian x64/arm64.

```cpp
constexpr uint32_t kShmMagic      = 0x33454D41u; // "AME3"
constexpr uint32_t kShmAbiVersion = 1u;
constexpr uint32_t kMaxVirtualTrackers = 16;
constexpr uint32_t kMaxOpenVrDevices   = 64;
constexpr uint32_t kCmdRingCapacity    = 32;     // Power of two

struct alignas(64) ShmHeader {
    uint32_t magic;                 // 0x33454D41
    uint32_t abiVersion;            // 1
    uint32_t driverCapabilities;    // bit0: HooksActive, bit1: InputEmulation, bit2: LinuxVtableHook
    uint32_t hostPid;
    uint32_t driverPid;
    uint32_t reserved0;
    int64_t  hostHeartbeatUs;       // Monotonic microseconds, written by Amethyst every frame
    int64_t  driverHeartbeatUs;     // Monotonic microseconds, written by driver in RunFrame()
    uint64_t activeOverrideMask;    // Bitmask for openVRID 0..63
    uint32_t activeTrackerMask;     // Bitmask for TrackerType 0..15
    uint32_t controlPortReserved;   // 0 (reserved)
    uint32_t pad[2];                // Explicit tail padding to 64 bytes
}; // 64 bytes

struct alignas(8) ShmVirtualTrackerSlot {
    uint32_t seqLock;               // Even = stable, Odd = writer in progress (atomic release/acquire)
    uint32_t flags;                 // bit0: Connected, bit1: PoseValid, bit2..5: HasVel/Acc/AngVel/AngAcc, bit6: Standable
    float    pos[3];
    float    rot[4];                // (x, y, z, w)
    float    vel[3];
    float    acc[3];
    float    angVel[3];
    float    angAcc[3];
    uint32_t reserved0;             // Explicit padding for 8-byte alignment of timestampUs
    int64_t  timestampUs;
}; // 96 bytes x 16 = 1,536 bytes

struct alignas(8) ShmControllerInputSlot {
    uint32_t seqLock;
    uint32_t boolMask;              // 9 boolean components per hand (system, x/a click/touch, y/b click/touch, trig/grip/joy)
    float    scalars[4];            // [0]=grip, [1]=trigger, [2]=joyX, [3]=joyY
    uint64_t epoch;                 // Incremented on any input change
}; // 32 bytes x 2 = 64 bytes

struct alignas(8) ShmPoseOverrideSlot {
    uint32_t seqLock;
    uint32_t channelMask;           // PoseOverrideChannels bitmask
    uint32_t flags;                 // bit0: Enabled, bit1: ForceValid
    float    blendAlpha;            // [0.0 .. 1.0]
    float    posRawWorld[3];        // OpenVR Raw World Space (same frame as HeadsetPose / BodyTracker)
    float    rotRawWorld[4];        // (x, y, z, w)
    float    velRawWorld[3];
    int64_t  timestampUs;
}; // 64 bytes x 64 = 4,096 bytes

struct alignas(8) ShmRawExternalDeviceSlot {
    uint32_t seqLock;
    uint32_t flags;                 // bit0: Present, bit1: Connected, bit2: PoseValid, bit3: IsAmethystOwned
    uint32_t deviceClass;           // vr::ETrackedDeviceClass (populated lazily on RunFrame via VRProperties)
    int32_t  trackingResult;        // Raw pre-hook vr::ETrackingResult (200=OK, 201=OutOfRange, 300=Fallback_RotationOnly)
    float    posRawWorld[3];        // Pre-hook pose converted via qWorldFromDriver + qDriverFromHead
    float    rotRawWorld[4];        // (x, y, z, w)
    float    velRawWorld[3];
    int64_t  timestampUs;           // Monotonic us when DetourTrackedDevicePoseUpdated last fired
    char     serial[64];            // Null-terminated UTF-8 from VRProperties (diagnostic / fallback)
}; // 128 bytes x 64 = 8,192 bytes

struct alignas(8) ShmCommand {
    uint32_t requestId;
    uint16_t opCode;                // 1=SetTrackerState, 2=RequestVrRestart, 3=SetInterceptEnabled, 4=RefreshDeviceMeta
    uint16_t flags;
    uint32_t arg0;                  // role or deviceIndex
    uint32_t arg1;                  // enabled/standable bitflags
    uint8_t  payload[256];          // UTF-8 serial or restart reason
}; // 272 bytes

struct alignas(8) ShmResponse {
    uint32_t requestId;
    int32_t  statusCode;            // 0 = OK, non-zero = error code
    uint32_t result0;
    uint32_t result1;
    uint8_t  payload[128];
}; // 144 bytes

struct alignas(64) ShmControlRings {
    uint32_t cmdWriteIdx;           // Written by Host (release), read by Driver (acquire)
    uint32_t cmdReadIdx;            // Written by Driver (release), read by Host (acquire)
    uint32_t respWriteIdx;          // Written by Driver (release), read by Host (acquire)
    uint32_t respReadIdx;           // Written by Host (release), read by Driver (acquire)
    uint8_t  pad[48];
    ShmCommand  commands[kCmdRingCapacity];   // 8,704 bytes
    ShmResponse responses[kCmdRingCapacity];  // 4,608 bytes
}; // 13,376 bytes

// Total AmethystShmRegion size: 27,328 bytes (zero implicit padding; allocated as 64 KB mapped region).
```

#### Seqlock Protocol (Zero Locks, Zero Allocations)
- **Writer**: `seq = atomic_load(relaxed); atomic_store(seq + 1, release); [write payload]; atomic_store(seq + 2, release);`
- **Reader**: loop up to 4 retries: `s1 = atomic_load(acquire); if (s1 & 1) continue; [copy payload]; atomic_thread_fence(acquire); s2 = atomic_load(relaxed); if (s1 == s2) break;` (if all retries contend, keep previous frame's local copy).
- **Driver-side `RunFrame()`**:
  1. Update `Header.driverHeartbeatUs`.
  2. Drain `CmdRing` (`cmdReadIdx != cmdWriteIdx`) on the SteamVR server thread, execute `BodyTracker::spawn()` / `set_state()` / `RequestRestart()` / `VRProperties` serial lookup, and push `ShmResponse`.
  3. Read `VirtualTrackers[0..15]` and `ControllerInputs[0..1]` via seqlock; push updates via `TrackedDevicePoseUpdated` and `VRDriverInput()->UpdateBooleanComponent`/`UpdateScalarComponent`.
  4. If `nowUs - Header.hostHeartbeatUs > 250_000`, mark virtual trackers `poseIsValid = false` (or freeze/disconnect per config) and bypass all pose overrides.

#### Cross-Platform SHM Backing
- **Windows**: `CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, 65536, L"Local\\Amethyst_OpenVR_SHM_v3")` <-> C# `MemoryMappedFile.CreateOrOpen("Local\\Amethyst_OpenVR_SHM_v3", 65536)`.
- **Linux**: `.NET` throws `PlatformNotSupportedException` for named `MemoryMappedFile`, and SteamVR runs inside the Pressure Vessel container where `/dev/shm` may not match host `/dev/shm`. Both driver (`driver_Amethyst.so` / `driver_00Amethyst.so`) and `plugin_OpenVR` open the **same regular file** `<driver_root>/amethyst_openvr_v3.shm` (always mounted read-write inside Pressure Vessel because SteamVR loads the driver from that folder): C++ `open(O_RDWR | O_CREAT, 0600)` + `ftruncate(65536)` + `mmap(MAP_SHARED)`; C# `MemoryMappedFile.CreateFromFile(fs, null, 65536, ...)`.

### 3.4 Tracking Handoff: SteamVR Device Discovery, Pre-Hook Status Tap & Closed-Loop Injection

Tracking Handoff splits **device topology/metadata discovery** from **live pre-hook pose & status readback** so SteamVR events keep device identities accurate while the feedback loop never reads its own overwritten output.

#### 1. Device & Role Discovery (`OpenVR.System` in `plugin_OpenVR` + `00Amethyst` Cross-Check)
`IVRServerDriverHost::TrackedDevicePoseUpdated(unWhichDevice, newPose, size)` only carries the numeric index (`0..63`) and `DriverPose_t`, not serials, controller handedness, or tracking system names. Therefore:
- On `SteamVR.Initialize()`, on `OpenVR.System.PollNextEvent` (`VREvent_TrackedDeviceActivated`, `VREvent_TrackedDeviceDeactivated`, `VREvent_TrackedDeviceRoleChanged`, `VREvent_PropertyChanged`), and whenever `RawExternalDevices[idx].flags` shows `Present` for an unindexed slot, `plugin_OpenVR` scans `idx = 0..63`:
  1. `cls = OpenVR.System.GetTrackedDeviceClass(idx)` (accept `HMD`, `Controller`, `GenericTracker`; skip `Invalid`, `TrackingReference`, `DisplayRedirect`).
  2. `trackingSystem = GetStringTrackedDeviceProperty(idx, Prop_TrackingSystemName_String)` (e.g. `"holographic"` for WMR, `"oculus"`, `"lighthouse"`, `"amethyst"`).
  3. Skip any device where `trackingSystem == "amethyst"` or `(RawExternalDevices[idx].flags & IsAmethystOwned) != 0`.
  4. Read `serial = Prop_SerialNumber_String` and `model = Prop_ModelNumber_String`.
  5. For `Controller`, resolve handedness via `OpenVR.System.GetControllerRoleForTrackedDeviceIndex(idx)` (fallback: `Prop_ControllerRoleHint_Int32`).
  6. Map to a persistent `TargetKey` that survives SteamVR index renumbering across restarts:
     - `HMD` -> `"openvr::role::Hmd"`
     - `LeftHand` / `RightHand` controller -> `"openvr::role::LeftController"` / `"openvr::role::RightController"`
     - `GenericTracker` / unroled device -> `"openvr::serial::{serial}"`
  7. Update `plugin_OpenVR`'s `TargetKey <-> openVRID (0..63)` lookup table and sync `RawDevicesTap.Devices` (read-only `ITrackingDevice` instances whose `Serial = TargetKey`, `HardwareSerial = serial`, `DisplayName = "{model} ({role})"`).
- As a driver-side backup, `ServerProvider::RunFrame()` also populates `RawExternalDevices[idx].deviceClass` (`Prop_DeviceClass_Int32`) and `serial` (`Prop_SerialNumber_String`) lazily from `vr::VRProperties()` for any newly seen `unWhichDevice` flagged by a `uint64_t dirtyMetaMask`.

#### 2. Pre-Hook Raw Status & Pose Readback (`00Amethyst` -> SHM -> `RawDevicesTap`)
**Never read Handoff feedback status or poses from `OpenVR.System.GetDeviceToAbsoluteTrackingPose(...)`**: once `00Amethyst` sets `pose.result = TrackingResult_Running_OK` and injects an optical pose, `OpenVR.System` only returns the post-hook overwritten pose, which would hide WMR recovery and cause feedback oscillation.
- Inside `DetourTrackedDevicePoseUpdated005/006(unWhichDevice, newPose, size)`, BEFORE inspecting overrides:
  - Skip if `unWhichDevice >= 64`; if owned by `driver_00Amethyst`'s own `BodyTracker`, set `IsAmethystOwned` bit and return to `originalFunc`.
  - Note coordinate frame: `plugin_OpenVR` already converts `HeadsetPose` and `BodyTracker` poses into **OpenVR Raw World Space** (`OpenVR.cs:564-566` inverts `GetRawZeroPoseToStandingAbsoluteTrackingPose()`, and `BodyTracker.cpp:17-22` sets `qWorldFromDriverRotation = Identity`). Therefore converting `DriverPose_t` via `qWorldFromDriver` + `qDriverFromHead` puts raw external poses directly in Amethyst's calibrated frame with zero extra Standing-space conversion:
    - `qWFD = newPose.qWorldFromDriverRotation`, `tWFD = newPose.vecWorldFromDriverTranslation`
    - `qDFH = newPose.qDriverFromHeadRotation`, `tDFH = newPose.vecDriverFromHeadTranslation`
    - `p_rawWorld = Rotate(qWFD, newPose.vecPosition + Rotate(newPose.qRotation, tDFH)) + tWFD`
    - `q_rawWorld = Normalize(qWFD * newPose.qRotation * qDFH)`
    - `v_rawWorld = Rotate(qWFD, newPose.vecVelocity)`
  - Seqlock-write `(flags, trackingResult = newPose.result, p_rawWorld, q_rawWorld, v_rawWorld, nowUs)` to `RawExternalDevices[unWhichDevice]`.
- On each tick, `RawDevicesTap` seqlock-reads `RawExternalDevices[openVRID]` and maps raw `(Connected, PoseValid, trackingResult, sampleAgeUs)` to `TrackedJoint`:
  - `!Connected || sampleAgeUs > 150_000` -> `StateNotTracked`, `PosConf = 0.0f, OriConf = 0.0f`
  - `TrackingResult_Running_OK (200) && PoseValid` -> `StateTracked`, `PosConf = 1.0f, OriConf = 1.0f`
  - `TrackingResult_Running_OutOfRange (201) && PoseValid` -> `StateInferred`, `PosConf = 0.25f, OriConf = 1.0f`
  - `TrackingResult_Fallback_RotationOnly (300)` (WMR optical loss, IMU valid) -> `StateInferred`, `PosConf = 0.0f, OriConf = 1.0f`
  - `Calibrating_InProgress (100)` / `Calibrating_OutOfRange (101)` / `Uninitialized (1)` / `!PoseValid` -> `StateNotTracked`, `PosConf = 0.0f, OriConf = 0.0f`

#### 3. Post-Hook Injection (OpenVR Raw World Space -> Driver Space) & Crash Fail-Safe
- Check `(Header.activeOverrideMask & (1ULL << unWhichDevice)) != 0` and `(nowUs - Header.hostHeartbeatUs) <= 250_000`.
- Seqlock-read `ov = PoseOverrides[unWhichDevice]`. If `!Enabled || ov.blendAlpha <= 0.0f`, forward original `newPose` unmodified.
- Invert `qWFD` and `qDFH` using the live `newPose` transforms (`qWFD_inv = Conjugate(qWFD)`, `qDFH_inv = Conjugate(qDFH)`):
  - `q_drv_target = Normalize(qWFD_inv * ov.rotRawWorld * qDFH_inv)`
  - `q_for_dfh = (ov.channelMask & Orientation) ? Slerp(newPose.qRotation, q_drv_target, a) : newPose.qRotation`
  - `p_drv_target = Rotate(qWFD_inv, ov.posRawWorld - tWFD) - Rotate(q_for_dfh, tDFH)`
  - `v_drv_target = Rotate(qWFD_inv, ov.velRawWorld)`
- Apply masked channels blended by `a = clamp(ov.blendAlpha, 0.0f, 1.0f)`:
  - `Position`: `pose.vecPosition = Lerp(pose.vecPosition, p_drv_target, a)`
  - `Orientation`: `pose.qRotation = q_for_dfh` (hemisphere-aligned SLERP)
  - `Velocity`: `pose.vecVelocity = Lerp(pose.vecVelocity, v_drv_target, a)`
  - `Validity`: if `ov.ForceValid`, set `pose.poseIsValid = true; pose.deviceIsConnected = true; pose.result = vr::TrackingResult_Running_OK;`
- Call `originalFunc(_this, unWhichDevice, pose, unPoseStructSize)`.
- **Driver selection**: `Amethyst` (hookless) stays default. `00Amethyst` (prefixed `00` to load before `holographic`/`oculus`/`lighthouse`/`alvr`) is enabled only when HMD emulation or Tracking Handoff is active.

### 3.5 Cross-Platform Hooking (`Hooking.h` / `InterfaceHookInjector.cpp`: Windows + Linux)

`IVRDriverContext` (`openvr_driver.h:3101`) and `IVRServerDriverHost` (`openvr_driver.h:3794`) are pure-virtual COM-style interfaces with **no virtual destructors**. Consequently:
- Vtable slot indices are identical under both MSVC ABI (Windows x64) and Itanium C++ ABI (Linux x86_64/arm64):
  - `IVRDriverContext[0]` = `GetGenericInterface(const char*, EVRInitError*)`
  - `IVRServerDriverHost_005[1]` / `IVRServerDriverHost_006[1]` = `TrackedDevicePoseUpdated(uint32_t, const DriverPose_t&, uint32_t)`
- Calling conventions match free functions taking `this` as the first parameter (`rcx/rdx/r8/r9` on Win64; `rdi/rsi/rdx/rcx` on SysV x86_64; `x0/x1/x2/x3` on ARM64).
- External OpenVR drivers are separate `.so`/`.dll` modules compiled against pure-virtual headers, so every call to `IVRDriverContext` and `IVRServerDriverHost` goes through the vtable (cannot be devirtualized).

#### Backend Split (`#ifdef _WIN32` vs `#ifdef __linux__`)
- **Windows (`_WIN32`)**: Keep MinHook (`MH_CreateHook` / `MH_EnableHook`) on `vtable[slot]` target functions (or switch to `VirtualProtect` vtable swap if preferred; MinHook already works and hooks inline even if multiple subclasses share an implementation).
- **Linux (`__linux__`)**: Patch the **shared vtable slot directly in `vrserver`'s `.data.rel.ro`** (zero external disassembler/hook dependencies, works on both x86_64 and arm64):
  1. **Patch the vtable table entry, NOT the object's `vptr`**: Each driver receives its own `CServerDriverContext*` object, so swapping `pDriverContext->vptr` would only hook `00Amethyst` itself. Patching `(*reinterpret_cast<void***>(object))[slot]` intercepts all drivers sharing `vrserver`'s vtable.
  2. **Preserve original page flags**: Read the page containing `&vtable[slot]` from `/proc/self/maps` (typically `r--p` in `.data.rel.ro`), compute page-aligned range `[pageStart, pageLen)` covering `sizeof(void*)` even across a page boundary, call `mprotect(pageStart, pageLen, PROT_READ | PROT_WRITE)`.
  3. **Atomic pointer swap**: Swap `vtable[slot]` using `__atomic_exchange_n(&vtable[slot], detour, __ATOMIC_ACQ_REL)` so concurrent driver threads never observe a torn function pointer, storing the returned original pointer in `originalFunc`, then restore original page protection via `mprotect(pageStart, pageLen, origProt)`.
  4. **Proactive host hooking + per-vtable dedup**: During `InjectHooks(driver, pDriverContext)` (on both OSes), proactively call `pDriverContext->GetGenericInterface("IVRServerDriverHost_005", &err)` and `"IVRServerDriverHost_006"` and hook their `vtable[1]` immediately (catching built-in drivers loaded *before* `00Amethyst`), while keeping the `DetourGetGenericInterface` hook keyed by `(vtablePtr, slot)` (instead of a single global hook name) to catch any distinct host vtables returned to later drivers.
  5. **Safe unload (`Cleanup`)**: Maintain an atomic `g_inFlightDetourCalls` counter incremented on detour entry and decremented on exit. In `DisableHooks()`, restore every patched `vtable[slot]` via `mprotect` + atomic store, then spin-wait briefly until `g_inFlightDetourCalls == 0` before `00Amethyst.so` can be `dlclose()`d.
- **Build & CI**: Guard `#include <MinHook.h>` under `#ifdef _WIN32` in `Hooking.h` and add a Linux `USE_HOOKS=ON` build target (`driver_00Amethyst.so`) to `CMakeLists.txt`, `CMakePresets.json`, and `.github/workflows/release.yml` (note: native Linux SteamVR drivers like `lighthouse`, `alvr`, `vrlink`, and HMD emulation use `00Amethyst.so` identically; WMR itself on Linux runs via Monado rather than `driver_holographic`).

---

## 4. Out-of-Process Privilege Elevation (`amethyst-app:elevated-worker`)

`Amethyst.Desktop` MUST NEVER run as Administrator (`app.manifest` stays `asInvoker`) or `root`/`sudo` (startup warns and blocks root on Linux because `sudo` breaks `$HOME`, `openvrpaths.vrpath`, Wayland/X11/DBus/PipeWire sockets, and creates root-owned config files).

### Protocol
- Mode argument: `Amethyst.Desktop amethyst-app:elevated-worker --ipc <pipeOrUnixSocket> --token <32ByteHex>`
- Framing: newline-delimited UTF-8 JSON over Named Pipe (Windows, DACL restricted to current user SID + Administrators) or `chmod 600` Unix Domain Socket in user runtime dir (Linux):
  - First message from worker: `{"type":"auth","token":"<hex>"}` (parent closes immediately on mismatch).
  - Parent sends batch of whitelisted step descriptors (`Executable`, `Args`, `WorkingDirectory`, `AbsoluteTargetPaths`).
  - Worker streams `{"type":"stdout"|"stderr"|"progress","data":"..."}` and finishes with `{"type":"exit","code":0}`.
- **Windows launch**: Single `ProcessStartInfo { FileName = currentExe, Arguments = "amethyst-app:elevated-worker ...", UseShellExecute = true, Verb = "runas" }` batches multiple MSIs / `pnputil` / firmware flashes under **one UAC prompt** while still streaming logs back over the Named Pipe.
- **Linux launch**: `pkexec <absPathToAmethyst> amethyst-app:elevated-worker ...` passing explicit absolute source/destination paths (never `$HOME` or `~`). If `pkexec` exits `126` (auth dismissed) or `127` (not found / no Polkit agent), host returns `ElevatedCommandResult { FallbackShellCommand = "sudo ..." }` so the wizard displays the exact command with Copy + Re-check buttons.

---

## 5. UI Data-Flow & Page Responsibilities

Functional ownership only (exact XAML styling/layout deferred to implementation):

1. **Single Source of Truth for Joint Bindings (`Settings` -> `JointSettingsExpander`)**:
   - Joint source assignment lives exclusively on the Tracker side.
   - Clicking a tracker's source button opens a Flyout using the existing `InputActions` picker structure: left `TreeView` (`Provider -> Device -> Joint`), right detail pane (live pose/confidence, `SignalJoint`, channel toggles `Position` / `Orientation` / `Both`, `RelativeAnchorConfig` with DAG cycle targets disabled, `Use`).
2. **`Devices` Page (Hardware & Device-Level Configuration)**:
   - Left `ScrollViewer`: configured devices only, flattened when `IsSingleFlatMode = (ProviderSettingsRoot == null && Devices.Count == 1)`, grouped under collapsible provider expander otherwise, with a `+ Add Device` item at the bottom of the list.
   - Right pane: device identity (`DisplayName`, `VariantName`, `HardwareSerial`, variant switch trigger if family has >1 variant), connection status + `Reconnect`/`Disconnect`, `Configure / Presets` trigger, `Combine / Fuse Devices` trigger (visible when >= 2 devices), `Setup / Firmware Wizard` trigger (when provider has wizard/installer), error panel, per-device `SettingsInterfaceRoot`, per-device Flip toggle, and a **read-only summary list** of trackers/fusions referencing this device (each item clickable to jump to that tracker's picker in `Settings`, plus quick unbind button).
3. **Unified Device Configurator (`DeviceConfiguratorView`, Shared Modal / Embeddable Control)**:
   - Implement one reusable device-selection and instruction surface, not separate UI implementations for each entry point. Embed it in first-time Guided Setup, `Devices` -> `+ Add Device` and variant switching, and the post-setup quick configurator / Quick Profiles. The host owns Cancel/Confirm, persistence, and transition into an optional `ISetupWizardProvider`; the configurator returns the selected `(PluginId, DeviceFamilyId, VariantId)` and never silently creates a second device during variant switching.
   - **Replay Manager layout pattern**: use a grey `cardSingle` selector sidebar on the left and a large details pane on the right. The left sidebar lists all available device families, grouped/deduplicated by `DeviceFamilyId` (variants MUST NOT appear as duplicate top-level devices). Before selection, the right pane shows a centered icon and localized **"Select a device to begin"** empty state, equivalent to Replay Manager's **"Select to preview"** state.
   - **macOS-style cascading variant column (chosen design)**: selecting a family with multiple variants opens a second grey selector immediately to the right of the device list and to the left of the details pane. The device list remains visible so changing families does not lose context; the second column lists variants such as Official SDK, NiTE/OpenNI2, or a firmware mod. Families without variants skip/collapse this column. Changing the family resets only the variant selection. On widths too narrow for two selectors, an adaptive single-column paged presentation MAY be used with an explicit Back action and preserved selection, but the desktop default is cascading columns rather than replacing the device list.
   - The large right pane is contextual: after family selection it shows the family overview and **"Which one should I choose?"** guidance; after variant selection it shows that variant's icon, summary, tags, supported OS/hardware, SDK/dependency requirements, warnings, and setup instructions. Populate these views from lightweight `ICoreSetupData`, `IDeviceVariantMetadata`, and `SetupInfoDialogData` without loading native SDK/NiTE DLLs.
   - Confirming the selection hides/collapses the selector columns and **flattens them into a compact read-only breadcrumb/path header**, e.g. `Xbox 360 Kinect > NiTE / OpenNI2`, so the active choice remains visible throughout installation/setup. A `Change selection` action restores the selectors with the previous choice intact. Instructions, setup status, wizard pages, logs, and progress then use the freed content area; the confirmed path stays visible instead of repeating large device/variant cards.
   - Model explicit empty, family-selected, variant-required, ready, busy, unsupported, and error states. Confirm remains disabled until all required choices are valid; Back/Cancel and changing selection never discard an existing configured device or its calibration before the host successfully commits the replacement.
4. **Smart Preset Configurator (Shared Modal / Embeddable Control)**:
   - Replaces legacy `Set as Base` / `Set as Override`.
   - Preset packages (filtered by intersection of device joints and `IServiceEndpoint.AdditionalSupportedTrackerTypes`): `3-Point` (`Waist, LeftFoot, RightFoot`), `5-Point` (`+ Knees`), `7-Point` (`+ Elbows`), `UpperBody` (`Waist, Chest, Elbows`), `AllSupported`, `WaistOnly` (auto-sets `RelativeAnchorConfig` to `Hmd` + `YawOnly` + `ReplacePosition`), `Custom`.
   - Includes a 2D vector skeleton `Canvas`/`Path` bound to current + preview tracker assignments (color-coded per `DeviceKey`, unsupported roles disabled; clicking any joint node opens that joint's `TreeView` source picker directly).
   - Conflict check: if any target role in the selected preset is already bound to another device, prompt `Keep Existing` (fill unbound only), `Replace`, or `Fuse...` (opens Fusion Configurator pre-populated with both devices).
5. **Fusion Configurator (Top-Level Modal)**:
   - Entry points: `Combine / Fuse Devices` on `Devices`, inline banner when a newly added device triggers `IFusionHandler.CheckCompatibility == Recommended`, or conflict prompt in Preset Configurator.
   - Horizontal selection list (same layout pattern as Setup cards): places `IFusionHandler` entries with `Level == Recommended` first, followed by `HostPriorityFallback`, `HostWeightedBlend`, `HostComplementary`, and `Level == Supported` plugin handlers.
   - Scope selection: `DeviceFullSkeleton` (if supported by chosen native handler), `All Shared Trackers`, or `Specific Joints`.
6. **Tracking Handoff Manager (`HandoffManagerView`, Modal / Panel under `Settings` -> `Tracking Output` & `Fusion Configurator`)**:
   - Visible whenever the active `IServiceEndpoint` implements `IPoseInterceptSink`.
   - Driver gate: if hookless `Amethyst` is active instead of `00Amethyst` (`!IsInterceptAvailable`), displays a 1-click **"Enable Hooked Driver (`00Amethyst`) & Restart SteamVR"** action instead of silent failure.
   - Lists all discovered external SteamVR devices from `GetInterceptableDevices()` with `TrackingSystemName` tag (e.g. `holographic / WMR`, `oculus`, `lighthouse`), live pre-hook `ETrackingResult` status, and live Handoff state (`Native` / `ActiveHandoff` / `Recovering`, `blendAlpha`).
   - One-click **"WMR / Controller Handoff"** quick-bind: automatically creates/enables `HandoffRule`s pairing `openvr::role::LeftController <- HandLeft` and `openvr::role::RightController <- HandRight` (`Position | Velocity | Validity`).
   - Per-rule controls: Enable toggle, auxiliary source picker (reuses the exact `TreeView` source picker or `IFusionHandler`), `PoseOverrideChannels` checkboxes, and collapsible timing sliders (`CrossfadeIn`, `CrossfadeOut`, `RecoveryHold`, `OpticalLossGrace`, `HandOffsetEmaTau`).
   - Persisted per `TrackingProfile` (`AppSettingsV3.HandoffRules`), and toggling a rule updates `SetInterceptEnabledAsync(openVRID, enabled)` and `DeviceLifecycleManager` ref-counts immediately.
7. **Embeddable `GuidedSetupView`, General Setup Rework & Profiles**:
   - **Rebuild the first-time setup flow generally**, rather than only reskinning the existing `SetupDevices` cards: use one shared step/navigation shell with clear Back/Next/Cancel behavior, device and service selection, dependency/setup wizard hosting, final review, and recoverable error/progress states. Preserve completed steps when navigating back and never wipe existing configuration merely by reopening setup.
   - The device step embeds `DeviceConfiguratorView`; the post-setup quick configurator / Quick Profiles uses the same configurator and wizard host. There MUST NOT be a separate family-card + variant-dialog implementation specific to initial setup.
   - Service cards open `SetupInfoDialogData` with `Cancel / Ok` confirmation (`SteamVR` notes driver/emulation; `VRChat OSC` notes standalone target, no automatic HMD calibration, no SteamVR input bindings, no Standable).
   - `ISetupWizardProvider` renders inside a modal host with step index, Back/Next/Busy state, and live `AppendLog` output pane.
   - Named `TrackingProfile` entries switch configured devices, trackers, fusions, and handoff rules without deleting stored calibrations.
8. **`SkeletonView` & Diagnostics**:
   - `SkeletonView` adds a `PreviewDeviceKey` selector (all active non-readonly devices + fused output).
   - Collapsible Diagnostics view reads `TrackingFrameSnapshot` (per-device Hz, sample age ms, per-joint `PositionConfidence`/`OrientationConfidence`, active fusion weights, SHM heartbeat age, active intercept overrides).
9. **Final Visual Design & VR/Controller Sizing Pass (Deferred)**:
   - A broader application visual redesign is intentionally deferred and MUST NOT block the functional v3 rewrite.
   - After the new flows are functional, enlarge buttons, selector rows, icons, text, spacing, and hit targets in the new layouts to match the more generous scale of the Home and Settings pages. Provide logical controller focus order, prominent focus visuals, and no hover-only or precision-pointer-only actions so the setup, Devices page, quick configurator, and other new dialogs remain usable with a VR controller.

---

## 6. Automated Test Matrix (`Amethyst.Tests`)

Target: fast deterministic test suite (`dotnet test` in CI on Windows and Linux, < 10 s runtime, zero physical USB/VR hardware).

### 6.1 `Amethyst.Tests/Core/` (xUnit)
- **Providers & Lifecycle**: `SingleDeviceProvider<T>` flattening; `StaticOrManual` persistence + `CreateDeviceAsync(savedSerial)`; `DynamicHub` soft binding reattach without duplicates; 4-consumer ref-count init + 4 s debounce shutdown; `ExclusiveHardwareFamily` + `HardwareSerial` contention detection; cross-variant calibration carry-over (`HardwareSerial` match -> family match -> non-empty preserved).
- **Pipeline DAG & Math**: Kahn topological sort + cycle rejection for device fusion and anchor graphs; `RelativeAnchorConfig` (`PositionOnly`, `YawOnly` pitch/roll invariance, `FullTransform`, `ReplacePosition` vs `AddRelativeToAnchor`); `HostPriorityFallback` crossfade; `HostWeightedBlend` quaternion antipodal (`q` vs `-q`) continuity; `HostComplementary` split + yaw drift clamp; `IFusionHandler.CheckCompatibility` + same-ALC cast + `DetachSource` fallback; `dt`-aware filter rate-invariance across synthetic 30 Hz, 60 Hz, and 120 Hz signals.
- **SHM ABI & Pose Interception**:
  - `Marshal.SizeOf` / `Marshal.OffsetOf` assertions on every struct in `ShmProtocol.cs` matching `ShmProtocol.h` (`static_assert` on C++ side too).
  - Multi-threaded seqlock stress test (1 writer + 4 concurrent readers, 100k iterations, 0 torn reads).
  - SPSC `CmdRing` / `RespRing` wrap-around, full-ring backpressure, and `RequestId` correlation tests.
  - Stale `hostHeartbeatUs` (> 250 ms) fail-safe passthrough test.
  - `qWorldFromDriver` + `qDriverFromHead` forward + inverse round-trip test with non-identity WMR driver transforms, partial channel mask preservation (`Orientation` untouched), and Tracking Handoff state machine + EMA offset continuity across `Running_OK (200) -> Fallback_RotationOnly (300) -> Running_OK (200)` with hysteresis and dual-loss fallback.

### 6.2 `Amethyst.Tests/UI/` (`Avalonia.Headless.XUnit`)
- `DeviceConfiguratorView`: 3 stub variants under one `DeviceFamilyId` collapse into 1 left-sidebar family row; initial `Select a device to begin` state; a multi-variant family opens the cascading variant column without replacing the device list; a no-variant family collapses it; right-pane family vs variant instructions; Confirm flattens selectors into the selected path and `Change selection` restores them; invalid/unsupported selections gate Confirm.
- Guided Setup, `Devices -> + Add Device` / variant switching, and quick configurator / Quick Profiles all host the same `DeviceConfiguratorView` component and selection contract; setup Back/Next navigation preserves completed steps; `Cancel / Ok` service dialog on OSC; `ISetupWizardProvider` step transitions and `CanProceed`/`IsBusy` gating.
- `Devices` page: `IsSingleFlatMode` true vs false rendering; `+ Add Device` card; read-only active bindings summary + unbind; launching Smart Preset Configurator and Fusion Configurator.
- Preset, Fusion & Handoff flows: 1-click preset updates 2D skeleton joint state; conflict dialog (`Keep / Replace / Fuse`); horizontal fusion cards ordering `Recommended` native handlers first; `HandoffManagerView` driver gate (`00Amethyst` prompt when inactive), 1-click WMR Controller Handoff binding, and rule channel toggles.
- `Settings` expanders: `TreeView` source picker selection; cycle-forming anchor targets disabled; clickable jump from Devices/Silhouette.
- `CalibrationView`: `ICalibrationProvider` executing `Timed`, `Stability`, and `ManualConfirm` steps with synthetic poses through `FinalizeAsync` and `CancelAsync`.
- Smoke test: construct `MainWindow` with Debug Stub Device + Stub Service and navigate across `General`, `Settings`, `Devices`, `Info`, `Plugins` with zero exceptions.

---

## 7. Implementation Stages

### Stage 1: `Amethyst.Contract` v3, Core Runtime & Core Unit Tests
- **Delete / Replace**:
  - Rewrite `Amethyst.Contract/{Contract.cs, Classes.cs, Enums.cs, Actions.cs}` to Section 1 specs; add `Fusion.cs`, `Calibration.cs`, `SetupWizard.cs`, `Elevation.cs`, `Intercept.cs`.
  - Rewrite `Amethyst/Classes/{AppSettings.cs, AppPlugins.cs, AppTracker.cs, Main.cs}`, `Amethyst/Models/{TrackingDevice.cs, ServiceEndpoint.cs, PluginHost.cs}`:
    - Remove `TrackingDeviceGuid`, `OverrideDevicesGuidMap`, `IsBase`, `IsOverride`, `BaseFlip`, and `TRACKINGRELAY` / `SetRelayInfoBarOverride` reflection hacks.
    - Implement `DeviceLifecycleManager`, `CalibrationInheritanceManager`, `TrackingHandoffManager`, `TrackingEngine` (6-stage pipeline + `TrackingFrameSnapshot`), `dt`-aware filters in `Amethyst/Utils/TrackingFilters.cs`, and `amethyst-app:elevated-worker` in `Amethyst/App.axaml.cs` + `Amethyst/Utils/ElevationWorker.cs`.
- **Tests**: Add `Amethyst.Tests/Amethyst.Tests.csproj` and `Amethyst.Tests/Core/*`; pass `dotnet test`.

### Stage 2: UI Rewrite, Configurators, Calibration Host & Headless UI Tests
- Rebuild `Amethyst/Pages/Devices.axaml(.cs)` (`IsSingleFlatMode` sidebar, `+ Add Device`, read-only binding summary, variant switcher, flip toggle, wizard/preset/fusion entry points).
- Rebuild `Amethyst/Controls/JointSettingsExpander.axaml(.cs)` (`TreeView` source picker Flyout + `RelativeAnchorConfig` cycle guard) and `Amethyst/Controls/SkeletonView.axaml(.cs)` (`PreviewDeviceKey`).
- Implement shared `DeviceConfiguratorView` (Replay Manager-style grey device sidebar, macOS-style cascading variant column, contextual details/empty states, and confirmed-selection breadcrumb) and reuse it in first-time setup, `Devices -> + Add Device` / variant switching, and quick configurator / Quick Profiles.
- Generally rebuild `GuidedSetupView` / `SetupDevices` step navigation, final review, and error recovery around the shared configurators; implement `SmartPresetConfigurator`, `BodySilhouetteControl` (2D vector `Canvas`/`Path`), `FusionConfigurator` (horizontal cards), `HandoffManagerView` (Tracking Handoff Manager under `Settings` -> `Tracking Output` & `FusionConfigurator`), `DiagnosticsDrawer`, and embeddable `GuidedSetupView` + `SetupWizardModal` + `ProfileManager` in `Amethyst/Installer/` and `Amethyst/Popups/`.
- Perform the deferred final visual/controller pass after the functional layouts settle: larger Home/Settings-scale controls and hit targets, clear focus, and complete controller navigation for VR use.
- Rebuild `Amethyst/Popups/CalibrationView.axaml(.cs)` as `ICalibrationHost` (built-in Auto/Manual/Rotation + Kabsch sensor-to-sensor + plugin `ICalibrationProvider`).
- Add `Amethyst.Tests/UI/*` (`Avalonia.Headless.XUnit`) and wire `dotnet test` into `.github/workflows/release.yml` and `build.yml`.

### Stage 3: Pure-SHM OpenVR Driver, `IPoseInterceptSink` & Plugin Upgrades
- **`Plugins/plugin_OpenVR/driver_Amethyst/`**:
  - Add `include/ShmProtocol.h` with C++ `static_assert` size/offset checks matching Section 3.3.
  - Implement cross-platform SHM mapping (`CreateFileMappingW` on Windows; file-backed `mmap` on Linux) + SPSC `CmdRing`/`RespRing` drain in `ServerProvider::RunFrame()`.
  - Remove Cap'n Proto / KJ dependencies from `CMakeLists.txt`, `ServerProvider.cpp`, `DriverService.cpp`, and `generated_files/driver.capnp*`.
  - Fix all 6 driver bugs from Section 3.1 (`BodyTracker` seqlock reads, `RawExternalDevices[64]` pre-hook capture, `PoseOverrides[64]` lock-free injection with `qWorldFromDriver` forward/inverse conversion, 250 ms heartbeat fail-safe, `RunFrame()` main-thread spawning, Linux `mprotect` vtable hooks for `USE_HOOKS=1`).
- **`Plugins/plugin_OpenVR/plugin_OpenVR/`**:
  - Replace `TcpRpcClient` + `Capnp.Net.Runtime` + `RpcDispatcher.cs` with `ShmTransport.cs` + `ShmRpcClient.cs`.
  - Implement `IPoseInterceptSink` + `RawDevicesTap` (`DynamicHub` `ITrackingDeviceProvider`) + **Tracking Handoff** preset + remove `SetRelayInfoBarOverride` reflection in favor of `Host.SetPluginInfoBar`.
- **Bundled Device & Service Plugins (v3 Port)**:
  - `plugin_Kinect360`, `plugin_Kinect360NiTE`, `plugin_KinectOne`, `plugin_KinectOneNiTE`: export `ITrackingDeviceProvider`, `IDeviceVariantMetadata` (`k2vr.kinect360` / `k2vr.kinectone`, `ExclusiveHardwareFamily`), granular confidence from NiTE, multi-device OpenNI2 provider support, and `RunElevatedAsync` in `UdevInstaller` / SDK installers.
  - `plugin_owoTrackVR`: `ITrackingDeviceProvider` (`SupportsMultipleDevices = true`), `ICalibrationProvider` (Forward/Down steps), `DefaultRecommendedPreset = WaistOnly` (`YawOnly` HMD anchor).
  - `plugin_PSMoveService`, `plugin_OSC`: port to v3 `ITrackingDeviceProvider` / `IServiceEndpoint` + `SetupInfoDialogData` (`RequireExplicitConfirm = true` for OSC).
- **Tests & CI**: Add SHM/intercept unit tests to `Amethyst.Tests/Core/`, update CI CMake steps (drop vcpkg CapnProto from Windows/Linux builds, build Linux `00Amethyst` with `USE_HOOKS=1`), verify full Windows + Linux build and release zip packaging.

### Post-v3 Backlog
- Multi-device raw Record/Replay testbench in `ReplayManager`.
- Optional kinematic post-processing (floor-height clamping, bone-length clamping, HMD+controller flip disambiguation).
- OpenXR / VMC service endpoints and native AppImage/Flatpak/MSI packaging.
