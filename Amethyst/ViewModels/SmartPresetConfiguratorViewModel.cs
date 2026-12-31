
using System.Numerics;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Models;
using Amethyst.Utils;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrackingDevice = Amethyst.Models.TrackingDevice;

namespace Amethyst.ViewModels;

/// <summary> Where a role's data currently comes from, on the silhouette </summary>
public enum SilhouetteSourceKind
{
    /// <summary> No tracker of this role, or the tracker is disabled </summary>
    None,

    /// <summary> The base device's automatic role-mapped binding </summary>
    Automatic,

    /// <summary> An explicit joint source on some device </summary>
    Explicit
}

/// <summary> Visual state of one half (position or orientation) of a silhouette node </summary>
public enum SilhouetteChannelState
{
    /// <summary> Disabled or outside the selected preset </summary>
    Off,

    /// <summary> Enabled / covered by preset, but has no valid source to pull from </summary>
    Unbound,

    /// <summary> Automatic binding from the primary device (white) </summary>
    Auto,

    /// <summary> Manual explicit override (accent) </summary>
    Manual,

    /// <summary> Multi-source fusion active for this channel (green) </summary>
    Fused
}

/// <summary>
///     One body node of the preset configurator's silhouette: the role, its
///     position on the 2D body, whether this device can feed it, what feeds
///     it now, and whether the selected preset would (re)assign it.
/// </summary>
public sealed record SilhouetteJointNode(
    TrackerType Role,
    string Name,
    double X,
    double Y,
    bool IsSupported,
    bool IsCoveredByPreset,
    SilhouetteSourceKind SourceKind,
    string SourceDeviceName,
    string Tooltip,
    bool HasPosition = false,
    bool HasOrientation = false,
    SilhouetteChannelState PositionState = SilhouetteChannelState.Off,
    SilhouetteChannelState OrientationState = SilhouetteChannelState.Off,
    bool HasSplitSources = false)
{
    /// <summary> The base device feeds this role automatically </summary>
    public bool IsAutomatic => SourceKind == SilhouetteSourceKind.Automatic;

    /// <summary> An explicit source feeds this role </summary>
    public bool IsExplicit => SourceKind == SilhouetteSourceKind.Explicit;

    /// <summary> The role is enabled and fed (auto, manual, or fused) </summary>
    public bool IsConfigured => HasPosition || HasOrientation;

    public bool IsPosAuto => PositionState == SilhouetteChannelState.Auto;
    public bool IsPosManual => PositionState == SilhouetteChannelState.Manual;
    public bool IsPosFused => PositionState == SilhouetteChannelState.Fused;
    public bool IsPosUnbound => PositionState == SilhouetteChannelState.Unbound;

    public bool IsOriAuto => OrientationState == SilhouetteChannelState.Auto;
    public bool IsOriManual => OrientationState == SilhouetteChannelState.Manual;
    public bool IsOriFused => OrientationState == SilhouetteChannelState.Fused;
    public bool IsOriUnbound => OrientationState == SilhouetteChannelState.Unbound;
}

/// <summary>
///     Static 2D layout of the body silhouette, shared by the view model
///     (joint nodes) and the control (the decorative bones). All values are
///     design pixels on the fixed 360x560 design panel.
/// </summary>
public static class PresetSilhouetteLayout
{
    public const double Width = 360;
    public const double Height = 560;

    /// <summary> Every body role the silhouette can show, in display order </summary>
    public static readonly TrackerType[] Roles =
    [
        TrackerType.TrackerHead,
        TrackerType.TrackerChest,
        TrackerType.TrackerLeftShoulder,
        TrackerType.TrackerRightShoulder,
        TrackerType.TrackerLeftElbow,
        TrackerType.TrackerRightElbow,
        TrackerType.TrackerLeftHand,
        TrackerType.TrackerRightHand,
        TrackerType.TrackerWaist,
        TrackerType.TrackerLeftKnee,
        TrackerType.TrackerRightKnee,
        TrackerType.TrackerLeftFoot,
        TrackerType.TrackerRightFoot
    ];

    /// <summary> Role positions on the design panel (node centers) </summary>
    public static readonly IReadOnlyDictionary<TrackerType, (double X, double Y)> Positions =
        new Dictionary<TrackerType, (double, double)>
        {
            { TrackerType.TrackerHead, (180, 42) },
            { TrackerType.TrackerChest, (180, 132) },
            { TrackerType.TrackerLeftShoulder, (112, 118) },
            { TrackerType.TrackerRightShoulder, (248, 118) },
            { TrackerType.TrackerLeftElbow, (88, 205) },
            { TrackerType.TrackerRightElbow, (272, 205) },
            { TrackerType.TrackerLeftHand, (72, 285) },
            { TrackerType.TrackerRightHand, (288, 285) },
            { TrackerType.TrackerWaist, (180, 235) },
            { TrackerType.TrackerLeftKnee, (146, 382) },
            { TrackerType.TrackerRightKnee, (214, 382) },
            { TrackerType.TrackerLeftFoot, (146, 492) },
            { TrackerType.TrackerRightFoot, (214, 492) }
        };

    /// <summary> The decorative skeleton lines between the roles </summary>
    public static readonly (TrackerType From, TrackerType To)[] Bones =
    [
        (TrackerType.TrackerHead, TrackerType.TrackerChest),
        (TrackerType.TrackerChest, TrackerType.TrackerWaist),
        (TrackerType.TrackerChest, TrackerType.TrackerLeftShoulder),
        (TrackerType.TrackerChest, TrackerType.TrackerRightShoulder),
        (TrackerType.TrackerLeftShoulder, TrackerType.TrackerLeftElbow),
        (TrackerType.TrackerLeftElbow, TrackerType.TrackerLeftHand),
        (TrackerType.TrackerRightShoulder, TrackerType.TrackerRightElbow),
        (TrackerType.TrackerRightElbow, TrackerType.TrackerRightHand),
        (TrackerType.TrackerWaist, TrackerType.TrackerLeftKnee),
        (TrackerType.TrackerWaist, TrackerType.TrackerRightKnee),
        (TrackerType.TrackerLeftKnee, TrackerType.TrackerLeftFoot),
        (TrackerType.TrackerRightKnee, TrackerType.TrackerRightFoot)
    ];
}

/// <summary> One preset package card of the configurator </summary>
public sealed partial class PresetPackageItem : ObservableObject
{
    public required TrackerPresetId Id { get; init; }

    public required string Name { get; init; }

    public required string Description { get; init; }

    /// <summary> The roles this package covers; empty for Custom </summary>
    public required IReadOnlyList<TrackerType> Roles { get; init; }

    /// <summary> Custom is not a package: the user manages joints manually </summary>
    public bool IsCustom => Id == TrackerPresetId.Custom;

    /// <summary> Match against the device's recommended preset </summary>
    public bool IsRecommended { get; init; }

    /// <summary> Optional companion device for auto-suggested multi-device combos </summary>
    public TrackingDevice CompanionDevice { get; init; }

    /// <summary> Optional waist fusion model to apply with CompanionDevice (e.g. Complementary IMU) </summary>
    public FusionModelType? CompanionWaistFusion { get; init; }

    /// <summary> True when clicking Apply should jump straight into FusionConfigurator with CompanionDevice </summary>
    public bool LaunchFusionWithCompanion { get; init; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary> A tracker the selected preset covers that is already fed by another device </summary>
public sealed record PresetConflict(AppTracker Tracker, string TrackerName, string DeviceName,
    TrackingDevice Device);

/// <summary> How the user resolved the conflict prompt </summary>
public enum PresetConflictResolution
{
    /// <summary> Leave the conflicting trackers as they are; fill unbound roles only </summary>
    KeepExisting,

    /// <summary> Move the conflicting trackers to this device </summary>
    Replace,

    /// <summary> Don't apply: open the Fusion Configurator with both devices </summary>
    Fuse
}

/// <summary>
///     The payload handed to the fusion configurator host when the user picks
///     'Fuse...' in the conflict prompt: the device being configured plus the
///     devices its preset would conflict with.
/// </summary>
public sealed record PresetFusionRequest(
    TrackingDevice Device,
    IReadOnlyList<TrackingDevice> ConflictingDevices);

/// <summary>
///     View model of the Smart Preset Configurator: preset packages filtered
///     by what this device and the active service endpoint can feed, the 2D
///     body silhouette with current and previewed assignments, and the
///     Keep / Replace / Fuse conflict handling. Hosts own the Cancel button;
///     applying is committed here and announced through <see cref="Applied" />.
/// </summary>
public sealed partial class SmartPresetConfiguratorViewModel : ObservableObject
{
    private readonly TrackingDevice _device;
    private readonly Dictionary<TrackerType, AppTracker> _stagedCustomEdits = [];

    public SmartPresetConfiguratorViewModel(TrackingDevice device)
    {
        _device = device;

        Presets = BuildPresets();
        SelectedPreset = DetectInitialPreset();

        // Picker edits outside this configurator (e.g. Settings page) refresh the silhouette
        Shared.Events.RequestJointSettingsRefreshEvent += OnJointSettingsRefresh;
    }

    private PresetPackageItem DetectInitialPreset()
    {
        var activeBodyTrackers = AppData.Settings.Trackers
            .Where(t => t.IsActive && PresetSilhouetteLayout.Roles.Contains(t.Role))
            .ToList();

        if (activeBodyTrackers.Count == 0)
            return Presets.FirstOrDefault(p => p.IsRecommended)
                   ?? Presets.First(p => p.IsCustom);

        // If any active tracker has manual overrides or fusion, open directly on Custom
        if (activeBodyTrackers.Any(t =>
                t.PositionSource is not null || t.OrientationSource is not null ||
                t.Fusion is { Model: not FusionModelType.Single }))
            return Presets.First(p => p.IsCustom);

        var activeRoles = activeBodyTrackers.Select(t => t.Role).ToHashSet();
        var matchingFixed = Presets.FirstOrDefault(p =>
            !p.IsCustom && p.CompanionDevice is null &&
            p.Roles.Count == activeRoles.Count &&
            p.Roles.All(activeRoles.Contains));

        return matchingFixed ?? Presets.First(p => p.IsCustom);
    }

    public bool HasPendingCustomChanges => _stagedCustomEdits.Count > 0;

    /// <summary> Create a detached staging clone for a silhouette joint so edits only persist on Apply </summary>
    public AppTracker GetStagedTrackerForEdit(TrackerType role)
    {
        var existing = _stagedCustomEdits.TryGetValue(role, out var staged)
            ? staged
            : AppData.Settings.Trackers.FirstOrDefault(t => t.Role == role);

        return new AppTracker
        {
            IsDetached = true,
            Role = role,
            Serial = existing?.Serial ?? TypeUtils.TrackerTypeRoleSerialDictionary.GetValueOrDefault(role) ?? string.Empty,
            IsActiveEnabled = existing?.IsActiveEnabled ?? false,
            PositionSource = existing?.PositionSource,
            OrientationSource = existing?.OrientationSource,
            Anchor = existing?.Anchor,
            Fusion = existing?.Fusion
        };
    }

    /// <summary> Record a staged Custom joint edit and switch preview to Custom without saving yet </summary>
    public void StageCustomTrackerEdit(AppTracker edited)
    {
        if (edited is null) return;
        _stagedCustomEdits[edited.Role] = edited;

        if (SelectedPreset is { IsCustom: false } &&
            Presets.FirstOrDefault(p => p.IsCustom) is { } customPreset)
            SelectedPreset = customPreset;

        OnPropertyChanged(nameof(HasPendingCustomChanges));
        OnPropertyChanged(nameof(CanApply));
        RebuildJoints();
    }

    /// <summary> The device whose trackers are being configured </summary>
    public TrackingDevice Device => _device;

    /// <summary>
    ///     The automatic role-mapped binding: source-less channels are fed
    ///     by the first active device. Its presets don't set explicit sources.
    /// </summary>
    public bool IsAutomaticBindingSource =>
        AppPlugins.PrimaryDevice.DeviceKey == _device.DeviceKey;

    public IReadOnlyList<PresetPackageItem> Presets { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApply), nameof(ApplyButtonText), nameof(SelectedPresetTitle), nameof(SelectedPresetDescription))]
    public partial PresetPackageItem SelectedPreset { get; set; }

    public string SelectedPresetTitle => SelectedPreset?.Name ?? string.Empty;

    public string SelectedPresetDescription => SelectedPreset?.Description ?? string.Empty;

    /// <summary> Raised when the user clicks 'Manage Devices...' from the sidebar footer </summary>
    public event EventHandler ManageDevicesRequested;

    [RelayCommand]
    public void RequestManageDevices() => ManageDevicesRequested?.Invoke(this, EventArgs.Empty);

    partial void OnSelectedPresetChanged(PresetPackageItem value)
    {
        foreach (var preset in Presets)
            preset.IsSelected = ReferenceEquals(preset, value);

        // Switching the package abandons any pending conflict prompt
        Conflicts = [];
        RebuildJoints();
    }

    public IReadOnlyList<SilhouetteJointNode> Joints { get; private set; } = [];

    // ------------------------------------------------------------------
    // Conflict prompt
    // ------------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConflictPromptOpen), nameof(CanApply))]
    public partial IReadOnlyList<PresetConflict> Conflicts { get; set; } = [];

    public bool IsConflictPromptOpen => Conflicts.Count > 0;

    public bool CanApply =>
        (SelectedPreset is { IsCustom: false } or { LaunchFusionWithCompanion: true } || HasPendingCustomChanges)
        && !IsConflictPromptOpen;

    /// <summary> "Next" for Tracking fusion, "Apply" in Custom mode, "Apply preset" for fixed packages </summary>
    public string ApplyButtonText => SelectedPreset switch
    {
        { LaunchFusionWithCompanion: true } => "Next",
        { IsCustom: true } => "Apply",
        _ => Translator.Get.String("/PresetConfigurator/Buttons/Apply")
    };

    /// <summary> Raised after a preset was applied and the skeleton state refreshed </summary>
    public event EventHandler Applied;

    /// <summary>
    ///     Raised when the user resolves a conflict with 'Fuse...'; the host
    ///     closes this configurator and opens the Fusion Configurator (2.5)
    ///     pre-populated with the devices involved.
    /// </summary>
    public event EventHandler<PresetFusionRequest> FusionRequested;

    /// <summary> Unsubscribe from static events; called by the host when closing </summary>
    public void Close()
    {
        Shared.Events.RequestJointSettingsRefreshEvent -= OnJointSettingsRefresh;
    }

    // object, not object?: the delegate is the legacy non-nullable RaisedEvent
    private void OnJointSettingsRefresh(object sender, EventArgs e)
    {
        // Manual joint edit from JointSourcePicker: switch to Custom so the
        // silhouette reflects the live custom configuration.
        if (sender is AppTracker && SelectedPreset is { IsCustom: false } &&
            Presets.FirstOrDefault(p => p.IsCustom) is { } customPreset)
            SelectedPreset = customPreset;

        RebuildJoints();
    }

    // ------------------------------------------------------------------
    // Applying
    // ------------------------------------------------------------------

    /// <summary> Apply the selected package (or commit staged Custom edits) </summary>
    [RelayCommand]
    public void Apply()
    {
        if (SelectedPreset is { LaunchFusionWithCompanion: true })
        {
            var others = DeviceNaming.ConfiguredWrappers()
                .Where(d => d.DeviceKey != _device.DeviceKey && !d.IsReadOnlySource)
                .ToList();
            FusionRequested?.Invoke(this, new PresetFusionRequest(_device, others));
            return;
        }

        if (SelectedPreset is { IsCustom: true })
        {
            if (!HasPendingCustomChanges) return;
            CommitStagedCustomEdits();
            return;
        }

        if (SelectedPreset is not { IsCustom: false } package) return;

        // Multi-device fusion suggestion: hand off directly to FusionConfigurator
        if (package.LaunchFusionWithCompanion && package.CompanionDevice is { } fusionCompanion)
        {
            FusionRequested?.Invoke(this, new PresetFusionRequest(_device, [fusionCompanion]));
            return;
        }

        var conflicts = ComputeConflicts(package);
        if (conflicts.Count > 0)
        {
            // Ask first: keep the existing assignments, replace them, or fuse
            Conflicts = conflicts;
            return;
        }

        ApplyRoles(package.Roles, []);
        ApplyCompanionWaistFusionIfNeeded(package);
    }

    private void ApplyCompanionWaistFusionIfNeeded(PresetPackageItem package)
    {
        if (package.CompanionDevice is not { } imu ||
            package.CompanionWaistFusion is not { } fusionModel) return;

        var waistTracker = AppData.Settings.Trackers.FirstOrDefault(t => t.Role == TrackerType.TrackerWaist);
        if (waistTracker is null) return;

        var opticalWaist = new JointSourceRef
        {
            PluginId = _device.Guid,
            Serial = _device.Serial,
            JointRole = TrackedJointType.JointSpineWaist
        };

        var imuJoint = imu.TrackedJoints.FirstOrDefault(j => j.Role == TrackedJointType.JointSpineWaist)
                       ?? imu.TrackedJoints.FirstOrDefault();
        if (imuJoint is null) return;

        var imuJointIdx = imu.TrackedJoints.IndexOf(imuJoint);
        var imuRef = new JointSourceRef
        {
            PluginId = imu.Guid,
            Serial = imu.Serial,
            JointRole = imuJoint.Role,
            ManualJointIndex = imuJoint.Role == TrackedJointType.JointManual ? imuJointIdx : null
        };

        waistTracker.Fusion = new JointFusionConfig
        {
            Model = fusionModel,
            PositionSources = [opticalWaist],
            OrientationSources = [imuRef]
        };
        AppData.Settings.SaveSettings();
    }

    [RelayCommand]
    public void KeepExisting() => ResolveConflict(PresetConflictResolution.KeepExisting);

    [RelayCommand]
    public void ReplaceAssignments() => ResolveConflict(PresetConflictResolution.Replace);

    [RelayCommand]
    public void FuseDevices() => ResolveConflict(PresetConflictResolution.Fuse);

    [RelayCommand]
    public void CancelConflictPrompt()
    {
        Conflicts = [];
    }

    private void ResolveConflict(PresetConflictResolution resolution)
    {
        if (SelectedPreset is not { IsCustom: false } package || Conflicts.Count == 0) return;

        if (resolution == PresetConflictResolution.Fuse)
        {
            // Hand over to the fusion configurator host; nothing is applied
            var conflictingDevices = Conflicts
                .Select(conflict => conflict.Device)
                .OfType<TrackingDevice>()
                .Distinct()
                .ToList();

            Conflicts = [];
            FusionRequested?.Invoke(this, new PresetFusionRequest(_device, conflictingDevices));
            return;
        }

        // Keep: the conflicting trackers keep their binding and state;
        // Replace: they are moved to this device with the rest
        var skipped = resolution == PresetConflictResolution.KeepExisting
            ? Conflicts.Select(conflict => conflict.Tracker.Role).ToHashSet()
            : [];

        Conflicts = [];
        ApplyRoles(package.Roles, skipped);
    }

    /// <summary>
    ///     Trackers of the selected package's roles that are already fed by
    ///     another device: any explicit source not pointing at this device.
    ///     Unresolvable (stale) refs are ignored; applying overwrites them.
    /// </summary>
    private List<PresetConflict> ComputeConflicts(PresetPackageItem package)
    {
        var result = new List<PresetConflict>();

        // Instance display names, so multi-instance devices read apart
        var names = DeviceNaming.BuildUniqueNames(DeviceNaming.ConfiguredWrappers());

        foreach (var tracker in AppData.Settings.Trackers)
        {
            if (!package.Roles.Contains(tracker.Role)) continue;

            var source = tracker.PositionSource ?? tracker.OrientationSource;
            if (source is null) continue;

            var wrapper = AppPlugins.GetDeviceByKeyOrGuid(source.DeviceKey);
            if (wrapper is null) continue; // Stale ref: not a real conflict

            if (wrapper.DeviceKey == _device.DeviceKey) continue; // Already ours

            result.Add(new PresetConflict(
                tracker, tracker.TrackerName,
                DeviceNaming.DisplayNameOf(wrapper, names), wrapper));
        }

        return result;
    }

    private void CommitStagedCustomEdits()
    {
        foreach (var (role, staged) in _stagedCustomEdits)
        {
            var tracker = AppData.Settings.Trackers.FirstOrDefault(t => t.Role == role);
            if (tracker is null)
            {
                tracker = new AppTracker
                {
                    Role = role,
                    Serial = staged.Serial,
                    IsActiveEnabled = staged.IsActiveEnabled
                };
                AppData.Settings.Trackers.Add(tracker);
            }
            else
            {
                tracker.IsActiveEnabled = staged.IsActiveEnabled;
            }

            tracker.PositionSource = staged.PositionSource;
            tracker.OrientationSource = staged.OrientationSource;
            tracker.Anchor = staged.Anchor;
            tracker.Fusion = staged.Fusion;
        }

        _stagedCustomEdits.Clear();
        OnPropertyChanged(nameof(HasPendingCustomChanges));
        OnPropertyChanged(nameof(CanApply));

        AppData.Settings.SaveSettings();
        AppData.Settings.Trackers.ToList().ForEach(tracker => tracker.OnPropertyChanged());
        AppPlugins.UpdateTrackingDevicesInterface();
        AppPlugins.TrackersConfigChanged();
        Shared.Events.RequestJointSettingsRefreshEvent?.Invoke(null, EventArgs.Empty);

        RebuildJoints();
        Applied?.Invoke(this, EventArgs.Empty);
    }

    private void ApplyRoles(IReadOnlyList<TrackerType> roles, HashSet<TrackerType> skipped)
    {
        // Preset packages only manage body roles shown on the silhouette;
        // special trackers (TrackerHanded, TrackerKeyboard, etc.) are untouched.
        // Disabled preset-managed trackers are removed from AppData.Settings.Trackers
        // so the Settings page hides them cleanly.
        foreach (var tracker in AppData.Settings.Trackers.ToList())
        {
            if (skipped.Contains(tracker.Role)) continue;
            if (!PresetSilhouetteLayout.Roles.Contains(tracker.Role)) continue;

            if (roles.Contains(tracker.Role))
            {
                tracker.IsActiveEnabled = true;
            }
            else
            {
                tracker.IsActiveEnabled = false;
                AppData.Settings.Trackers.Remove(tracker);
            }
        }

        foreach (var role in roles)
        {
            if (skipped.Contains(role)) continue;

            // Covered roles always have a tracker
            var tracker = AppData.Settings.Trackers.FirstOrDefault(candidate => candidate.Role == role);
            if (tracker is null)
            {
                tracker = new AppTracker
                {
                    Role = role,
                    Serial = TypeUtils.TrackerTypeRoleSerialDictionary
                        .GetValueOrDefault(role) ?? string.Empty,
                    IsActiveEnabled = true
                };
                AppData.Settings.Trackers.Add(tracker);
            }

            if (IsAutomaticBindingSource)
            {
                // Automatic-binding presets use the role-mapped binding:
                // the covered trackers drop any explicit sources
                tracker.PositionSource = null;
                tracker.OrientationSource = null;
            }
            else
            {
                var source = SourceRefFor(role);
                tracker.PositionSource = source;
                tracker.OrientationSource = source;
            }

            // WaistOnly: the single-IMU waist preset anchors the waist to
            // the HMD, matching how waist IMUs are typically worn
            if (SelectedPreset?.Id == TrackerPresetId.WaistOnly &&
                role == TrackerType.TrackerWaist)
                tracker.Anchor = new RelativeAnchorConfig
                {
                    TargetKind = AnchorTargetKind.Hmd,
                    FrameMode = AnchorFrameMode.YawOnly,
                    PositionBehavior = AnchorPositionBehavior.ReplacePosition,

                    // Offsets are user trims, preserved across applications
                    LocalOffset = tracker.Anchor?.LocalOffset ?? Vector3.Zero,
                    LocalRotationOffset = tracker.Anchor?.LocalRotationOffset ?? Quaternion.Identity
                };
        }

        // The shared post-mutation dance: save, refresh trackers and devices,
        // and tell the Settings-side joint expanders to re-read their data
        AppData.Settings.SaveSettings();
        AppData.Settings.Trackers.ToList().ForEach(tracker => tracker.OnPropertyChanged());
        AppPlugins.UpdateTrackingDevicesInterface();
        AppPlugins.TrackersConfigChanged();
        Shared.Events.RequestJointSettingsRefreshEvent?.Invoke(null, EventArgs.Empty);

        RebuildJoints();
        Applied?.Invoke(this, EventArgs.Empty);
    }

    private JointSourceRef SourceRefFor(TrackerType role) => new()
    {
        PluginId = _device.Guid,
        Serial = _device.Serial,
        JointRole = TypeUtils.TrackerTypeJointDictionary.GetValueOrDefault(
            role, TrackedJointType.JointManual)
    };

    // ------------------------------------------------------------------
    // Packages
    // ------------------------------------------------------------------

    private static readonly TrackerType[] ThreePointRoles =
        [TrackerType.TrackerWaist, TrackerType.TrackerLeftFoot, TrackerType.TrackerRightFoot];

    private static readonly TrackerType[] FivePointRoles =
    [
        ..ThreePointRoles, TrackerType.TrackerLeftKnee, TrackerType.TrackerRightKnee
    ];

    private static readonly TrackerType[] SevenPointRoles =
    [
        ..FivePointRoles, TrackerType.TrackerLeftElbow, TrackerType.TrackerRightElbow
    ];

    private static readonly TrackerType[] UpperBodyRoles =
    [
        TrackerType.TrackerWaist, TrackerType.TrackerChest,
        TrackerType.TrackerLeftElbow, TrackerType.TrackerRightElbow
    ];

    private List<PresetPackageItem> BuildPresets()
    {
        var supported = PresetSilhouetteLayout.Roles
            .Where(IsRoleSupported)
            .ToList();

        (TrackerPresetId Id, TrackerType[] Roles)[] fixedPackages =
        [
            (TrackerPresetId.ThreePoint, ThreePointRoles),
            (TrackerPresetId.FivePoint, FivePointRoles),
            (TrackerPresetId.SevenPoint, SevenPointRoles),
            (TrackerPresetId.UpperBody, UpperBodyRoles),
            (TrackerPresetId.WaistOnly, [TrackerType.TrackerWaist])
        ];

        var recommended = _device.DefaultRecommendedPreset;

        var result = new List<PresetPackageItem>();

        foreach (var package in fixedPackages)
            if (package.Roles.All(supported.Contains))
                result.Add(Package(package.Id, package.Roles,
                    package.Id == recommended && result.All(p => !p.IsRecommended), supported.Count));

        // AllSupported: every role this device and the endpoint can feed
        if (supported.Count > 0)
            result.Add(Package(TrackerPresetId.AllSupported, supported,
                TrackerPresetId.AllSupported == recommended && result.All(p => !p.IsRecommended), supported.Count));

        // Custom is always available: the user assigns joints manually
        result.Add(Package(TrackerPresetId.Custom, [],
            TrackerPresetId.Custom == recommended && result.All(p => !p.IsRecommended), supported.Count));

        // Tracking fusion: single clean entry below Custom when >= 2 devices are configured
        var configured = DeviceNaming.ConfiguredWrappers();
        if (configured.Count >= 2)
        {
            result.Add(new PresetPackageItem
            {
                Id = TrackerPresetId.Custom,
                Name = "Tracking fusion",
                Description = "Combine multiple tracking devices into a single fused output.",
                Roles = [],
                IsRecommended = false,
                LaunchFusionWithCompanion = true
            });
        }

        return result;
    }

    private void AddMultiDeviceSuggestions(List<PresetPackageItem> result, List<TrackerType> supported)
    {
        var configured = DeviceNaming.ConfiguredWrappers();
        if (configured.Count < 2) return;

        var names = DeviceNaming.BuildUniqueNames(configured);
        var thisName = DeviceNaming.DisplayNameOf(_device, names);
        var isFullBody = ThreePointRoles.All(supported.Contains);

        foreach (var other in configured)
        {
            if (other.DeviceKey == _device.DeviceKey || other.IsReadOnlySource) continue;
            var otherName = DeviceNaming.DisplayNameOf(other, names);

            // Optical full-body + waist/single-joint IMU (e.g. Kinect + owoTrack)
            var otherIsImu = other.DefaultRecommendedPreset == TrackerPresetId.WaistOnly ||
                             other.TrackedJoints.Count == 1;
            if (isFullBody && otherIsImu)
            {
                var baseRoles = SevenPointRoles.All(supported.Contains) ? SevenPointRoles : ThreePointRoles;
                var baseId = baseRoles == SevenPointRoles ? TrackerPresetId.SevenPoint : TrackerPresetId.ThreePoint;
                result.Add(new PresetPackageItem
                {
                    Id = baseId,
                    Name = $"{thisName} + {otherName}",
                    Description = $"Full-body tracking from {thisName} with waist orientation from {otherName} (Complementary fusion).",
                    Roles = baseRoles,
                    IsRecommended = true,
                    CompanionDevice = other,
                    CompanionWaistFusion = FusionModelType.HostComplementary
                });
                continue;
            }

            // Native recommended fusion or two full-body sensors
            var handler = _device.Device.FusionHandler ?? _device.Device as IFusionHandler;
            var nativeRecommended = handler is not null &&
                                    handler.CheckCompatibility(other.Device, other.Identity).Level ==
                                    FusionSupportLevel.Recommended;
            if (nativeRecommended || (isFullBody && other.TrackedJoints.Count >= 3))
            {
                result.Add(new PresetPackageItem
                {
                    Id = TrackerPresetId.SevenPoint,
                    Name = $"Fuse {thisName} + {otherName}",
                    Description = nativeRecommended
                        ? $"Recommended native fusion combining {thisName} and {otherName}."
                        : $"Combine {thisName} and {otherName} in the Fusion Configurator.",
                    Roles = SevenPointRoles.All(supported.Contains) ? SevenPointRoles : ThreePointRoles,
                    IsRecommended = nativeRecommended,
                    CompanionDevice = other,
                    LaunchFusionWithCompanion = true
                });
            }
        }
    }

    private static PresetPackageItem Package(TrackerPresetId id, IReadOnlyList<TrackerType> roles,
        bool isRecommended, int supportedRoleCount)
    {
        var description = id == TrackerPresetId.AllSupported
            ? Interfacing.LocalizedJsonString($"/PresetConfigurator/Presets/{id}/Description")
                .Format(supportedRoleCount.ToString())
            : Translator.Get.String($"/PresetConfigurator/Presets/{id}/Description");

        return new PresetPackageItem
        {
            Id = id,
            Name = Translator.Get.String($"/PresetConfigurator/Presets/{id}/Name"),
            Description = description,
            Roles = roles,
            IsRecommended = isRecommended
        };
    }

    /// <summary>
    ///     Can this device and the active service endpoint feed the role?
    ///     The device must provide the role-mapped joint; waist and feet are
    ///     mandatory, every other role must be additionally supported by the
    ///     endpoint.
    /// </summary>
    public bool IsRoleSupported(TrackerType role)
    {
        if (!TypeUtils.TrackerTypeJointDictionary.TryGetValue(role, out var jointRole))
            return false;

        // If the device has populated joints, require the mapped joint; if it is
        // not initialized yet (0 joints), fall back to endpoint capability so
        // 3-Point / 5-Point / 7-Point don't vanish from the list.
        if (_device.TrackedJoints.Count > 0 &&
            !_device.TrackedJoints.Any(joint => joint.Role == jointRole))
            return false;

        return role is TrackerType.TrackerWaist or TrackerType.TrackerLeftFoot
                   or TrackerType.TrackerRightFoot
               || AppPlugins.CurrentServiceEndpoint.AdditionalSupportedTrackerTypes.Contains(role);
    }

    // ------------------------------------------------------------------
    // Silhouette state
    // ------------------------------------------------------------------

    /// <summary>
    ///     Rebuild the silhouette nodes from the current tracker state and
    ///     the selected package: what feeds each role now, and which roles
    ///     the package would (re)assign to this device.
    /// </summary>
    public void RebuildJoints()
    {
        var roles = SelectedPreset is { IsCustom: false } package ? package.Roles : [];

        // Instance display names, so multi-instance devices read apart
        var names = DeviceNaming.BuildUniqueNames(DeviceNaming.ConfiguredWrappers());

        var nodes = new List<SilhouetteJointNode>();
        foreach (var role in PresetSilhouetteLayout.Roles)
        {
            var position = PresetSilhouetteLayout.Positions[role];
            var tracker = _stagedCustomEdits.TryGetValue(role, out var stagedTracker)
                ? stagedTracker
                : AppData.Settings.Trackers.FirstOrDefault(candidate => candidate.Role == role);

            var kind = SilhouetteSourceKind.None;
            var sourceDeviceName = string.Empty;
            var hasPosition = false;
            var hasOrientation = false;
            var isCovered = roles.Contains(role);
            var isSupported = IsRoleSupported(role);

            var primaryHasJoint = TypeUtils.TrackerTypeJointDictionary.TryGetValue(role, out var mappedJoint) &&
                                  (AppPlugins.PrimaryDevice?.TrackedJoints.Any(j => j.Role == mappedJoint) ?? false);

            var posState = SilhouetteChannelState.Off;
            var oriState = SilhouetteChannelState.Off;
            var hasSplitSources = false;

            var isCustom = SelectedPreset is null or { IsCustom: true };
            var isIncluded = isCustom ? tracker is { IsActive: true } : isCovered;

            if (tracker is { IsActive: true })
            {
                var source = tracker.PositionSource ?? tracker.OrientationSource;
                if (source is null)
                {
                    kind = SilhouetteSourceKind.Automatic;
                    sourceDeviceName = DeviceNaming.DisplayNameOf(AppPlugins.PrimaryDevice, names);
                    hasPosition = primaryHasJoint;
                    hasOrientation = primaryHasJoint;
                }
                else
                {
                    var wrapper = AppPlugins.GetDeviceByKeyOrGuid(source.DeviceKey);
                    kind = SilhouetteSourceKind.Explicit;
                    sourceDeviceName = wrapper is not null
                        ? DeviceNaming.DisplayNameOf(wrapper, names)
                        : source.DeviceKey;
                    hasPosition = tracker.PositionSource is not null;
                    hasOrientation = tracker.OrientationSource is not null;
                }
            }

            if (isIncluded)
            {
                if (!isCustom)
                {
                    // Fixed preset preview: show what applying this preset will set
                    // (Automatic white when this device provides the joint, gray Unbound otherwise).
                    var deviceHasJoint = TypeUtils.TrackerTypeJointDictionary.TryGetValue(role, out var presetJoint) &&
                                         (_device.TrackedJoints.Count == 0 ||
                                          _device.TrackedJoints.Any(j => j.Role == presetJoint));
                    posState = deviceHasJoint ? SilhouetteChannelState.Auto : SilhouetteChannelState.Unbound;
                    oriState = deviceHasJoint ? SilhouetteChannelState.Auto : SilhouetteChannelState.Unbound;
                    hasPosition = deviceHasJoint;
                    hasOrientation = deviceHasJoint;
                }
                else
                {
                    var hasFusion = tracker?.Fusion is { Model: not FusionModelType.Single };
                    var posFused = hasFusion && tracker.Fusion.PositionSources.Count > 0;
                    var oriFused = hasFusion && tracker.Fusion.OrientationSources.Count > 0;

                    if (posFused)
                    {
                        posState = SilhouetteChannelState.Fused;
                        hasPosition = true;
                    }
                    else if (tracker?.PositionSource is not null)
                    {
                        posState = SilhouetteChannelState.Manual;
                        hasPosition = true;
                    }
                    else if (primaryHasJoint)
                    {
                        posState = SilhouetteChannelState.Auto;
                        hasPosition = true;
                    }
                    else
                    {
                        posState = SilhouetteChannelState.Unbound;
                    }

                    if (oriFused)
                    {
                        oriState = SilhouetteChannelState.Fused;
                        hasOrientation = true;
                    }
                    else if (tracker?.OrientationSource is not null)
                    {
                        oriState = SilhouetteChannelState.Manual;
                        hasOrientation = true;
                    }
                    else if (primaryHasJoint)
                    {
                        oriState = SilhouetteChannelState.Auto;
                        hasOrientation = true;
                    }
                    else
                    {
                        oriState = SilhouetteChannelState.Unbound;
                    }

                    hasSplitSources = posState != oriState ||
                        (posState == SilhouetteChannelState.Manual &&
                         (!string.Equals(tracker?.PositionSource?.DeviceKey, tracker?.OrientationSource?.DeviceKey,
                              StringComparison.OrdinalIgnoreCase) ||
                          tracker?.PositionSource?.JointRole != tracker?.OrientationSource?.JointRole ||
                          !string.Equals(tracker?.PositionSource?.JointName, tracker?.OrientationSource?.JointName,
                              StringComparison.OrdinalIgnoreCase))) ||
                        (posState == SilhouetteChannelState.Fused &&
                         !(tracker?.Fusion.PositionSources.Count == tracker?.Fusion.OrientationSources.Count &&
                           tracker.Fusion.PositionSources.Zip(tracker.Fusion.OrientationSources).All(pair =>
                               string.Equals(pair.First.DeviceKey, pair.Second.DeviceKey, StringComparison.OrdinalIgnoreCase) &&
                               pair.First.JointRole == pair.Second.JointRole)));
                }
            }

            var name = Interfacing.LocalizedJsonString($"/SharedStrings/Joints/Enum/{(int)role}");
            var tooltip = kind switch
            {
                SilhouetteSourceKind.None => name,
                SilhouetteSourceKind.Automatic => Interfacing.LocalizedJsonString(
                    "/PresetConfigurator/Silhouette/Automatic").Format(sourceDeviceName),
                _ => Interfacing.LocalizedJsonString(
                    "/PresetConfigurator/Silhouette/AssignedTo").Format(sourceDeviceName)
            };

            nodes.Add(new SilhouetteJointNode(
                role, name, position.X, position.Y,
                isSupported, isCovered,
                kind, sourceDeviceName, tooltip,
                hasPosition, hasOrientation,
                posState, oriState, hasSplitSources));
        }

        Joints = nodes;
        OnPropertyChanged(nameof(Joints));
    }
}
