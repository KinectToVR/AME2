
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Models;
using Amethyst.Services.Relay;
using Amethyst.Utils;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Amethyst.ViewModels;

/// <summary>
///     One configured device row of the sidebar: the device wrapper, its
///     unique instance display name, and the precomputed visual state
///     (role badge, error marker, selection).
/// </summary>
public sealed record DeviceSidebarRow(
    TrackingDevice Device,
    string DisplayName,
    bool IsSelected,
    string BadgeText,
    bool HasBadge,
    bool IsError,
    string OriginSubtitle = "",
    bool CanRemove = true);

/// <summary>
///     One provider group of the sidebar, used in grouped mode: all
///     configured devices of one plugin under a collapsible expander.
/// </summary>
public sealed record DeviceProviderGroup(
    string ProviderGuid,
    string ProviderName,
    IReadOnlyList<DeviceSidebarRow> Rows,
    bool HasProviderSettings,
    object ProviderSettingsRoot);

/// <summary>
///     One tracker in a device's binding summary: which channels this device
///     feeds, and whether the binding is explicit (unbindable) or automatic
///     (the primary device's fallback for channels without a source).
/// </summary>
public sealed record DeviceBindingRow(
    AppTracker Tracker,
    string TrackerName,
    bool Position,
    bool Orientation,
    bool IsExplicitBinding,
    bool CanUnbind,
    bool IsAlternateRow = false);

/// <summary>
///     One active fusion involving the selected device (either a native
///     whole-skeleton DeviceFusionRecord or a grouped per-tracker JointFusionConfig).
/// </summary>
public sealed record DeviceFusionRow(
    string ModelName,
    string PartnerSummary,
    string CoverageSummary,
    IReadOnlyList<TrackingDevice> PartnerDevices,
    string NativeRecordId,
    bool IsNative,
    FusionModelType HostModel,
    bool IsAlternateRow = false);

/// <summary>
///     View model of the Devices page: the configured-device sidebar with
///     its flat and grouped modes, the per-device detail pane, the embedded
///     device configurator used by 'Add device' and variant switching, and
///     the read-only binding summary. The page binds to the shared
///     <see cref="Instance" /> so state survives page re-creation; other
///     components signal changes through <see cref="NotifyExternalChange" />
///     instead of the retired page reload event.
/// </summary>
public sealed partial class DevicesPageViewModel : ObservableObject
{
    private DevicesPageViewModel()
    {
        Rebuild();
    }

    /// <summary> The shared page view model, alive for the whole app </summary>
    public static DevicesPageViewModel Instance { get; } = new();

    // The configured devices snapshot the sidebar was built from, plus
    // their unique instance display names (collisions get " (n)" suffixes)
    private IReadOnlyList<TrackingDevice> _configuredDevices = [];
    private IReadOnlyDictionary<string, string> _displayNames =
        new Dictionary<string, string>();

    /// <summary>
    ///     Called by other components (plugin manager, settings flows) after
    ///     the configured-device set or tracker bindings changed; replaces
    ///     the retired Shared.Events.ReloadDevicesPageEvent wait loop.
    /// </summary>
    public static void NotifyExternalChange()
    {
        var instance = Instance;
        if (Dispatcher.UIThread.CheckAccess()) instance.Rebuild();
        else Dispatcher.UIThread.Post(instance.Rebuild);
    }

    /// <summary> Entry points for the fusion / wizard hosts (later phases) </summary>
    public event EventHandler<TrackingDevice> FusionRequested;
    public event EventHandler<TrackingDevice> SetupWizardRequested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(ShowDeviceDetails), nameof(SelectedDisplayName), nameof(SelectedSubtitle),
        nameof(SelectedStatusText), nameof(ShowDeviceError), nameof(SelectedErrorTitle),
        nameof(SelectedErrorBody), nameof(ShowVariantSwitch), nameof(ShowPresetsEntry),
        nameof(ShowFuseEntry), nameof(ShowWizardEntry), nameof(ShowSelectedSettings),
        nameof(SelectedSettingsRoot), nameof(ShowFlipEntry), nameof(IsFlipEnabled),
        nameof(ShowExternalFlipEntry), nameof(IsExternalFlipEnabled),
        nameof(ShowExternalFlipStatus), nameof(ExternalFlipStatusText),
        nameof(CanRemoveSelectedDevice), nameof(ShowNoJointsWarning),
        nameof(ActiveBindings), nameof(HasActiveBindings),
        nameof(ActiveFusions), nameof(HasActiveFusions))]
    public partial TrackingDevice SelectedDevice { get; set; }

    partial void OnSelectedDeviceChanged(TrackingDevice value)
    {
        AppTrackingRuntime.App.SetDevicesInspectionConsumer(value?.DeviceKey);

        // The preset panel configures one device: a different selection closes it
        if (PresetConfigurator is not null && PresetConfigurator.Device != value)
            ClosePresetConfigurator();

        // The fusion panel targets one device skeleton: same rule
        if (FusionConfigurator is not null && FusionConfigurator.Device != value)
            CloseFusionConfigurator();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(ShowPresetPanel), nameof(ShowDeviceDetails), nameof(ShowEmptyState))]
    public partial SmartPresetConfiguratorViewModel PresetConfigurator { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(ShowFusionPanel), nameof(ShowDeviceDetails), nameof(ShowEmptyState),
        nameof(FusionHeaderText))]
    public partial FusionConfiguratorViewModel FusionConfigurator { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(ShowConfigurator), nameof(ShowDeviceDetails), nameof(CanConfirmConfigurator),
        nameof(ConfiguratorHeaderText))]
    public partial DeviceConfiguratorViewModel Configurator { get; set; }

    /// <summary> The device being replaced by a variant switch, if any </summary>
    [ObservableProperty]
    public partial TrackingDevice VariantSwitchTarget { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusyState))]
    public partial bool IsBusy { get; set; }

    public bool IsBusyState => IsBusy;

    // ------------------------------------------------------------------
    // Sidebar
    // ------------------------------------------------------------------

    /// <summary> Configured device rows, in flat (ungrouped) order </summary>
    public IReadOnlyList<DeviceSidebarRow> FlatRows { get; private set; } = [];

    /// <summary> Configured device rows grouped per provider expander </summary>
    public IReadOnlyList<DeviceProviderGroup> Groups { get; private set; } = [];

    /// <summary>
    ///     A single device of a provider without a provider-level settings
    ///     root renders flat; everything else groups under provider headers.
    /// </summary>
    public bool IsSingleFlatMode =>
        Groups.Count == 1 &&
        !Groups[0].HasProviderSettings &&
        Groups[0].Rows.Count == 1;

    /// <summary> The sidebar lists render only when something is configured </summary>
    public bool ShowFlatSidebar => !ShowEmptyState && IsSingleFlatMode;

    public bool ShowGroupedSidebar => !ShowEmptyState && !IsSingleFlatMode;

    public bool ShowEmptyState =>
        _configuredDevices.Count == 0 && Configurator is null &&
        PresetConfigurator is null && FusionConfigurator is null;

    public bool ShowDeviceDetails =>
        SelectedDevice is not null && Configurator is null &&
        PresetConfigurator is null && FusionConfigurator is null;

    public bool ShowConfigurator => Configurator is not null;

    public bool ShowPresetPanel => PresetConfigurator is not null;

    public bool ShowFusionPanel => FusionConfigurator is not null;

    // ------------------------------------------------------------------
    // Selected device details
    // ------------------------------------------------------------------

    public string SelectedDisplayName =>
        SelectedDevice is null ? string.Empty
            : DeviceNaming.DisplayNameOf(SelectedDevice, _displayNames);

    public string GetDisplayName(TrackingDevice device) =>
        device is null ? string.Empty : DeviceNaming.DisplayNameOf(device, _displayNames);

    /// <summary>
    ///     True when the device can serve as a tracking source: not a read-only
    ///     diagnostic tap, and exposes at least one real tracked joint
    ///     (excluding empty lists or single "INVALID" placeholder joints).
    /// </summary>
    public static bool HasUsableJoints(TrackingDevice device) =>
        device is not null &&
        !device.IsReadOnlySource &&
        device.TrackedJoints.Any(joint =>
            !string.Equals(joint.Name, "INVALID", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    ///     A configured device can only be removed if at least one other device
    ///     will remain AND removing it would not leave the app without any
    ///     usable tracking device (one with non-readonly tracked joints).
    /// </summary>
    public bool CanRemoveDevice(TrackingDevice device)
    {
        if (device is null || _configuredDevices.Count <= 1) return false;
        if (!_configuredDevices.Contains(device)) return false;

        if (!HasUsableJoints(device))
            return true;

        return _configuredDevices.Any(other =>
            !ReferenceEquals(other, device) && HasUsableJoints(other));
    }

    public bool CanRemoveSelectedDevice => CanRemoveDevice(SelectedDevice);

    /// <summary>
    ///     Warning shown when the selected device has no hardware error banner
    ///     yet exposes no usable tracked joints (e.g. disconnected PSMove / empty device).
    /// </summary>
    public bool ShowNoJointsWarning =>
        SelectedDevice is not null && !ShowDeviceError && !HasUsableJoints(SelectedDevice);

    /// <summary> Subtitle line: variant name and the hardware serial </summary>
    public string SelectedSubtitle
    {
        get
        {
            if (SelectedDevice is null) return string.Empty;

            if (SelectedDevice.Device is IDeviceOriginSubtitle origin &&
                !string.IsNullOrWhiteSpace(origin.DetailSubtitle))
                return origin.DetailSubtitle;

            var variantName = AppPlugins.DeviceSetupDataList
                .GetValueOrDefault(SelectedDevice.Guid)?.Variant?.VariantName;
            var serial = SelectedDevice.HardwareSerial;

            return string.IsNullOrEmpty(variantName)
                ? serial
                : $"{variantName}  ·  {serial}";
        }
    }

    /// <summary> Short status line of the selected device </summary>
    public string SelectedStatusText => SelectedDevice?.DeviceStatusSplit?[0] ?? string.Empty;

    public bool ShowDeviceError => SelectedDevice is { StatusError: true };

    public string SelectedErrorTitle => SelectedDevice?.DeviceStatusSplit?[1] ?? string.Empty;

    public string SelectedErrorBody => SelectedDevice?.DeviceStatusSplit?[2] ?? string.Empty;

    /// <summary> Variant switch makes sense only for families with other loaded variants </summary>
    public bool ShowVariantSwitch => SelectedDevice is not null &&
                                     FamilyVariantCount(SelectedDevice) > 1;

    public bool ShowPresetsEntry => !Interfacing.IsRelaySenderMode && SelectedDevice is { TrackedJoints.Count: > 0 };

    public bool ShowFuseEntry => !Interfacing.IsRelaySenderMode && _configuredDevices.Count >= 2;

    public bool ShowWizardEntry => SelectedDevice is not null && (
        AppPlugins.DeviceWizardProviders.Contains(SelectedDevice.Guid) ||
        AppPlugins.LoadAttemptedPluginsList.FirstOrDefault(
            plugin => plugin.IsLoaded && plugin.Guid == SelectedDevice.Guid)?.DependencyInstaller is not null);

    public object SelectedSettingsRoot => SelectedDevice?.SettingsInterfaceRoot;

    public bool ShowSelectedSettings => SelectedSettingsRoot is Avalonia.Controls.Control;

    /// <summary> Skeleton flip is independent for every configured device instance </summary>
    public bool ShowFlipEntry => !Interfacing.IsRelaySenderMode && SelectedDevice is not null && SelectedDevice.IsFlipSupported;

    /// <summary> The selected device instance's persisted skeleton-flip setting </summary>
    public bool IsFlipEnabled
    {
        get => SelectedDevice is not null &&
              AppData.Settings.GetConfiguredDevice(SelectedDevice.DeviceKey)?.FlipEnabled == true;
        set
        {
            if (SelectedDevice is null || IsFlipEnabled == value) return;
            var isActive = AppData.Settings.GetActiveDevices().Any(record =>
                record.DeviceKey == SelectedDevice.DeviceKey);
            AppData.Settings.ConfigureDevice(SelectedDevice, isActive, value);
            AppData.Settings.SaveSettings();
            OnPropertyChanged();
        }
    }

    // ------------------------------------------------------------------
    // External flip (per device instance)
    // ------------------------------------------------------------------

    /// <summary>
    ///     Can the selected device's flip be decided from an external waist
    ///     source? The waist orientation must come from another device (one
    ///     that can't flip itself), or the waist must be disabled while the
    ///     service endpoint provides its pose.
    /// </summary>
    public bool ShowExternalFlipEntry =>
        !Interfacing.IsRelaySenderMode &&
        SelectedDevice is not null && SelectedDevice.IsFlipSupported &&
        IsExternalFlipSupportable(SelectedDevice);

    /// <summary> The selected instance's persisted external-flip setting </summary>
    public bool IsExternalFlipEnabled
    {
        get => SelectedDevice is not null &&
              AppData.Settings.GetConfiguredDevice(SelectedDevice.DeviceKey)?.ExternalFlipEnabled == true;
        set
        {
            if (SelectedDevice is null || IsExternalFlipEnabled == value) return;
            var record = AppData.Settings.GetConfiguredDevice(SelectedDevice.DeviceKey);
            if (record is null) return;

            record.ExternalFlipEnabled = value;
            if (value && string.IsNullOrEmpty(record.ExternalFlipSourceDeviceKey))
                record.ExternalFlipSourceDeviceKey = AppData.Settings.Trackers
                    .FirstOrDefault(tracker => tracker.Role == TrackerType.TrackerWaist)
                    ?.OrientationSource?.DeviceKey;

            AppData.Settings.SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(ExternalFlipStatusText));
            OnPropertyChanged(nameof(ShowExternalFlipStatus));
        }
    }

    /// <summary> The external-flip status line: active, no tracker, or hidden </summary>
    public bool ShowExternalFlipStatus => IsExternalFlipEnabled;

    public string ExternalFlipStatusText => !IsExternalFlipEnabled ?
        Translator.Get.String("/SettingsPage/Captions/ExtFlipStatus/Disabled") :
        SelectedDevice is not null && IsExternalFlipSupportable(SelectedDevice) ?
            Translator.Get.String("/SettingsPage/Captions/ExtFlipStatus/Active") :
            Translator.Get.String("/SettingsPage/Captions/ExtFlipStatus/NoTracker");

    /// <summary> Capture the current waist orientation as the external-flip calibration </summary>
    [RelayCommand]
    public void CalibrateExternalFlip()
    {
        AppData.Settings.ExternalFlipCalibrationMatrix =
            AppData.Settings.Trackers[0].OrientationSource is not null ?
                AppData.Settings.Trackers[0].Orientation :
                Interfacing.GetVrTrackerPoseCalibrated("waist").Orientation;

        Logger.Info($"Captured orientation for external flip: " +
                    $"{AppData.Settings.ExternalFlipCalibrationMatrix}");
        AppData.Settings.SaveSettings();
    }

    // The old global 'IsExternalFlipSupportable' check, expressed per
    // device instance: the waist orientation comes from another device
    // that can't flip itself, or the waist is disabled and the service
    // endpoint provides its pose
    private static bool IsExternalFlipSupportable(TrackingDevice device)
    {
        if (AppData.Settings.Trackers.Count < 1) return false;

        if (AppData.Settings.Trackers[0] is { IsActive: true } waist &&
            waist.OrientationSource is { } orientationSource &&
            AppPlugins.GetDeviceByKeyOrGuid(orientationSource.DeviceKey) is { } sourceWrapper &&
            sourceWrapper.DeviceKey != device.DeviceKey)
            return !sourceWrapper.IsFlipSupported;

        return !AppData.Settings.Trackers[0].IsActive &&
               AppPlugins.CurrentServiceEndpoint.GetTrackerPose("waist", false) != null;
    }

    // ------------------------------------------------------------------
    // Binding summary
    // ------------------------------------------------------------------

    /// <summary>
    ///     Trackers fed by the selected device: channels with an explicit
    ///     source on it, plus (for the base device) every channel without a
    ///     source, which the base's role-mapped joint feeds automatically.
    /// </summary>
    public IReadOnlyList<DeviceBindingRow> ActiveBindings
    {
        get
        {
            if (SelectedDevice is null) return [];

            var device = SelectedDevice;
            var isAutomaticSource = IsAutomaticBindingSource(device);

            return AppData.Settings.Trackers
                .Where(tracker => tracker.IsActive)
                .Select(tracker => (Tracker: tracker,
                    Binding: ResolveBinding(tracker, device, isAutomaticSource)))
                .Where(entry => entry.Binding.Position || entry.Binding.Orientation)
                .Select((entry, index) => new DeviceBindingRow(
                    entry.Tracker, entry.Tracker.TrackerName,
                    entry.Binding.Position, entry.Binding.Orientation,
                    entry.Binding.IsExplicitBinding, entry.Binding.CanUnbind,
                    index % 2 == 1))
                .ToList();
        }
    }

    // Does this device feed the tracker's channels, explicitly or as the
    // automatic role-mapped fallback? Explicit bindings can be unbound;
    // the automatic fallback can't.
    private static (bool Position, bool Orientation, bool IsExplicitBinding, bool CanUnbind) ResolveBinding(
        AppTracker tracker, TrackingDevice device, bool isAutomaticSource)
    {
        var position = ChannelFrom(tracker.PositionSource, device, isAutomaticSource);
        var orientation = ChannelFrom(tracker.OrientationSource, device, isAutomaticSource);
        var anyExplicit = position.Explicit || orientation.Explicit;
        return (position.Fed, orientation.Fed, anyExplicit && !isAutomaticSource, anyExplicit);
    }

    private static (bool Fed, bool Explicit) ChannelFrom(
        JointSourceRef source, TrackingDevice device, bool isAutomaticSource)
    {
        if (source is null) return (isAutomaticSource, false); // The automatic fallback feeds this channel
        return (AppPlugins.GetDeviceByKeyOrGuid(source.DeviceKey)?.DeviceKey == device.DeviceKey, true);
    }

    public bool HasActiveBindings => !Interfacing.IsRelaySenderMode && ActiveBindings.Count > 0;

    /// <summary> Active fusions (native whole-skeleton or per-tracker) involving the selected device </summary>
    public IReadOnlyList<DeviceFusionRow> ActiveFusions
    {
        get
        {
            if (SelectedDevice is null) return [];

            var rows = new List<DeviceFusionRow>();
            var deviceKey = SelectedDevice.DeviceKey;

            // 1. Native whole-skeleton device fusions
            foreach (var record in AppData.Settings.DeviceFusions)
            {
                var involves = string.Equals(record.TargetDeviceKey, deviceKey, StringComparison.OrdinalIgnoreCase) ||
                               record.AttachedSourceDeviceKeys.Any(k => string.Equals(k, deviceKey, StringComparison.OrdinalIgnoreCase));
                if (!involves) continue;

                var partnerKeys = new List<string>();
                if (!string.Equals(record.TargetDeviceKey, deviceKey, StringComparison.OrdinalIgnoreCase))
                    partnerKeys.Add(record.TargetDeviceKey);
                partnerKeys.AddRange(record.AttachedSourceDeviceKeys.Where(k =>
                    !string.Equals(k, deviceKey, StringComparison.OrdinalIgnoreCase)));

                var partners = partnerKeys
                    .Select(AppPlugins.GetDeviceByKeyOrGuid)
                    .Where(d => d is not null)
                    .Distinct()
                    .ToList();

                var partnerText = partners.Count > 0
                    ? string.Join(", ", partners.Select(d => DeviceNaming.DisplayNameOf(d, _displayNames)))
                    : string.Join(", ", partnerKeys);

                rows.Add(new DeviceFusionRow(
                    record.NativeFusionId,
                    partnerText,
                    Translator.Get.String("/FusionConfigurator/Scope/DeviceFullSkeleton"),
                    partners,
                    record.Id,
                    IsNative: true,
                    FusionModelType.PluginNative,
                    rows.Count % 2 == 1));
            }

            // 2. Per-tracker host / per-joint fusions grouped by (Model, PartnerKeys)
            var trackerGroups = AppData.Settings.Trackers
                .Where(t => t.IsActive && t.Fusion is { Model: not FusionModelType.Single })
                .Select(t =>
                {
                    var allKeys = t.Fusion.PositionSources.Concat(t.Fusion.OrientationSources)
                        .Select(s => s.DeviceKey)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    return (Tracker: t, Keys: allKeys);
                })
                .Where(x => x.Keys.Any(k => string.Equals(k, deviceKey, StringComparison.OrdinalIgnoreCase)))
                .GroupBy(x => (
                    x.Tracker.Fusion.Model,
                    PartnerKeySig: string.Join("|", x.Keys
                        .Where(k => !string.Equals(k, deviceKey, StringComparison.OrdinalIgnoreCase))
                        .OrderBy(k => k, StringComparer.OrdinalIgnoreCase))));

            foreach (var group in trackerGroups)
            {
                var partnerKeys = group.Key.PartnerKeySig
                    .Split('|', StringSplitOptions.RemoveEmptyEntries);
                var partners = partnerKeys
                    .Select(AppPlugins.GetDeviceByKeyOrGuid)
                    .Where(d => d is not null)
                    .Distinct()
                    .ToList();

                var partnerText = partners.Count > 0
                    ? string.Join(", ", partners.Select(d => DeviceNaming.DisplayNameOf(d, _displayNames)))
                    : string.Empty;

                var modelName = group.Key.Model switch
                {
                    FusionModelType.HostPriorityFallback => Translator.Get.String("/FusionConfigurator/Cards/HostPriorityFallback/Name"),
                    FusionModelType.HostWeightedBlend => Translator.Get.String("/FusionConfigurator/Cards/HostWeightedBlend/Name"),
                    FusionModelType.HostComplementary => Translator.Get.String("/FusionConfigurator/Cards/HostComplementary/Name"),
                    _ => group.Key.Model.ToString()
                };

                var count = group.Count();
                rows.Add(new DeviceFusionRow(
                    modelName,
                    partnerText,
                    count == 1 ? group.First().Tracker.TrackerName : $"{count} trackers",
                    partners,
                    null,
                    IsNative: false,
                    group.Key.Model,
                    rows.Count % 2 == 1));
            }

            return rows;
        }
    }

    public bool HasActiveFusions => !Interfacing.IsRelaySenderMode && ActiveFusions.Count > 0;

    [RelayCommand]
    private void EditFusion(DeviceFusionRow row)
    {
        if (SelectedDevice is null || row is null) return;
        OpenFusionConfigurator(SelectedDevice, row.PartnerDevices);
    }

    [RelayCommand]
    private void RemoveFusion(DeviceFusionRow row)
    {
        if (SelectedDevice is null || row is null) return;

        if (row.IsNative && !string.IsNullOrEmpty(row.NativeRecordId))
        {
            AppData.Settings.DeviceFusions.RemoveAll(r => r.Id == row.NativeRecordId);
            AppData.Settings.ActiveProfile?.EnabledDeviceFusionIds.Remove(row.NativeRecordId);
        }
        else
        {
            var deviceKey = SelectedDevice.DeviceKey;
            foreach (var tracker in AppData.Settings.Trackers)
            {
                if (tracker.Fusion is not { Model: var m } || m != row.HostModel) continue;
                var keys = tracker.Fusion.PositionSources.Concat(tracker.Fusion.OrientationSources)
                    .Select(s => s.DeviceKey);
                if (keys.Any(k => string.Equals(k, deviceKey, StringComparison.OrdinalIgnoreCase)))
                    tracker.Fusion = null;
            }
        }

        ApplyConfigurationChange(SelectedDevice);
        Rebuild();
    }

    // ------------------------------------------------------------------
    // Embedded configurator
    // ------------------------------------------------------------------

    public bool CanConfirmConfigurator => Configurator?.CanConfirm ?? false;

    public string ConfiguratorHeaderText => IsVariantSwitch()
        ? Translator.Get.String("/DevicesPage/Titles/SwitchVariant")
        : Translator.Get.String("/DevicesPage/Titles/AddDevice");

    public string PresetHeaderText => Translator.Get.String("/PresetConfigurator/Title");

    /// <summary> The fusion panel header: the fused target device's name </summary>
    public string FusionHeaderText =>
        FusionConfigurator is null
            ? string.Empty
            : Translator.Get.String("/FusionConfigurator/Title").Format(
                FusionConfigurator.Device.DisplayName);

    private bool IsVariantSwitch() => VariantSwitchTarget is not null;

    [RelayCommand]
    private void AddDevice()
    {
        // Every loaded provider is a candidate; entries of providers that
        // cannot be added right now carry the concrete unmet condition.
        // In Relay Sender mode, exclude the Relay Receiver to prevent Relay -> Relay loops.
        var entries = AppPlugins.DeviceProvidersList
            .Where(pair => !(Interfacing.IsRelaySenderMode &&
                             string.Equals(pair.Key, RelayReceiverProvider.PluginGuid, StringComparison.OrdinalIgnoreCase)))
            .Select(pair =>
            {
                var (addable, reason) = EvaluateAddability(pair.Key, pair.Value);
                return BuildEntry(pair.Key, addable, reason);
            })
            .ToList();

        OpenConfigurator(new DeviceConfiguratorViewModel(entries), null);
    }

    [RelayCommand]
    private void SwitchVariant()
    {
        if (SelectedDevice is null) return;

        // Offer the other loaded variants of this device's family; switching
        // replaces this device in its current role instead of adding another
        var familyId = AppPlugins.DeviceSetupDataList
            .GetValueOrDefault(SelectedDevice.Guid)?.Variant?.DeviceFamilyId;
        if (string.IsNullOrEmpty(familyId)) return;

        var entries = AppPlugins.DeviceProvidersList
            .Where(pair => pair.Key != SelectedDevice.Guid &&
                           AppPlugins.DeviceSetupDataList.GetValueOrDefault(pair.Key)?.Variant?
                               .DeviceFamilyId == familyId)
            .Select(pair =>
            {
                var (addable, reason) = EvaluateAddability(pair.Key, pair.Value);
                return BuildEntry(pair.Key, addable, reason);
            })
            .ToList();

        if (entries.Count < 1) return;

        var configurator = new DeviceConfiguratorViewModel(entries);
        OpenConfigurator(configurator, SelectedDevice);

        // Preselect the family: single remaining variants are ready at once
        configurator.SelectFamily(configurator.Families.FirstOrDefault());
    }

    [RelayCommand]
    private void CancelConfigurator()
    {
        Configurator = null;
        VariantSwitchTarget = null;
    }

    [RelayCommand]
    private async Task ConfirmConfiguratorAsync()
    {
        if (Configurator?.SelectedVariant is not { IsSupported: true } choice) return;

        IsBusy = true;
        try
        {
            var device = await ObtainDeviceAsync(choice.PluginId);
            if (device is null || device.TrackedJoints.Count < 1)
            {
                // Devices without joints can't feed any tracker
                Configurator.ErrorText =
                    Translator.Get.String("/DevicesPage/Titles/DeviceHasNoJoints");
                return;
            }

            if (VariantSwitchTarget is { } target)
            {
                if (target.IsInitialized)
                    await target.Shutdown();
                AppData.Settings.ReplaceConfiguredDevice(target, device);
            }
            else
            {
                // Adding an instance enables it in the current profile. The
                // first configured instance remains the automatic role fallback.
                AppData.Settings.ConfigureDevice(device);
            }

            ApplyConfigurationChange(device);

            Configurator = null;
            VariantSwitchTarget = null;
            Rebuild();
            SelectDevice(device);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    ///     Complete adding a Tracking Relay connection committed from the embedded
    ///     <see cref="Amethyst.Controls.Relay.RelayConnectionSetupControl" />:
    ///     configure and activate every discovered (or pending) remote device,
    ///     close the configurator, rebuild, and select the first added device.
    /// </summary>
    public void CompleteRelayConnectionAdd(
        RelayConnectionRecord record,
        IReadOnlyList<RelayRemoteDevice> remoteDevices)
    {
        var addedWrappers = new List<TrackingDevice>();

        if (remoteDevices is not null)
        {
            foreach (var remote in remoteDevices)
            {
                if (remote is null) continue;

                var deviceKey = $"{RelayReceiverProvider.PluginGuid}::{remote.Serial}";
                var wrapper = AppPlugins.TrackingDevicesByKeys.Values
                    .FirstOrDefault(d => ReferenceEquals(d.Device, remote))
                    ?? AppPlugins.GetDeviceByKeyOrGuid(deviceKey);

                if (wrapper is null)
                {
                    var metadata = AppPlugins.LoadAttemptedPluginsList
                        .FirstOrDefault(p => string.Equals(p.Guid, RelayReceiverProvider.PluginGuid, StringComparison.OrdinalIgnoreCase));
                    wrapper = new TrackingDevice(
                        metadata?.Name ?? "Tracking Relay",
                        RelayReceiverProvider.PluginGuid,
                        metadata?.Folder ?? string.Empty,
                        metadata?.Version ?? new Version(2, 0, 0, 0),
                        remote);
                    AppPlugins.RegisterDeviceWrapper(deviceKey, wrapper);
                }

                AppData.Settings.ConfigureDevice(wrapper, activate: true);
                addedWrappers.Add(wrapper);
            }
        }

        if (addedWrappers.Count > 0)
            ApplyConfigurationChange(addedWrappers[0]);
        else
            AppData.Settings.SaveSettings();

        Configurator = null;
        VariantSwitchTarget = null;
        Rebuild();

        if (addedWrappers.Count > 0)
            SelectDevice(addedWrappers[0]);
    }

    private void OpenConfigurator(DeviceConfiguratorViewModel configurator, TrackingDevice target)
    {
        // The device configurator and the preset panel are exclusive panels
        ClosePresetConfigurator();

        VariantSwitchTarget = target;
        Configurator = configurator;

        // Selection changes drop a stale host error and re-evaluate Confirm;
        // the error text itself is revalidated on every confirm attempt
        configurator.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(DeviceConfiguratorViewModel.SelectedFamily) or
                nameof(DeviceConfiguratorViewModel.SelectedVariant))
                configurator.ErrorText = string.Empty;

            OnPropertyChanged(nameof(CanConfirmConfigurator));
        };
    }

    /// <summary>
    ///     Can the user add another device of this plugin, and if not, which
    ///     concrete condition failed. Static/manual providers are addable
    ///     before their first device exists: Confirm calls CreateDeviceAsync.
    ///     Dynamic hubs need a discovered instance.
    /// </summary>
    private static (bool IsAddable, DeviceUnsupportedReason Reason) EvaluateAddability(
        string pluginId, ITrackingDeviceProvider provider)
    {
        if (string.Equals(pluginId, RelayReceiverProvider.PluginGuid, StringComparison.OrdinalIgnoreCase))
            return Interfacing.IsRelaySenderMode
                ? (false, DeviceUnsupportedReason.None)
                : (true, DeviceUnsupportedReason.None);

        var discoveredDevices = AppPlugins.TrackingDevicesByKeys.Values
            .Where(device => device.Guid == pluginId)
            .Distinct()
            .ToList();
        var isConfigured = AppData.Settings.GetActiveDevices().Any(record =>
            string.Equals(record.PluginId, pluginId, StringComparison.OrdinalIgnoreCase) &&
            AppPlugins.GetDeviceByKeyOrGuid(record.DeviceKey) is not null);

        // A dynamic hub has nothing to add until a device shows up in it
        if (provider.DiscoveryMode != DeviceDiscoveryMode.StaticOrManual &&
            discoveredDevices.Count < 1)
            return (false, DeviceUnsupportedReason.NotDiscovered);

        // Single-instance providers are spent once their only device is configured
        return !isConfigured || provider.SupportsMultipleDevices
            ? (true, DeviceUnsupportedReason.None)
            : (false, DeviceUnsupportedReason.AlreadyConfigured);
    }

    private static DeviceConfiguratorEntry BuildEntry(
        string pluginId, bool isSupported,
        DeviceUnsupportedReason reason = DeviceUnsupportedReason.None)
    {
        var metadata = AppPlugins.LoadAttemptedPluginsList
            .FirstOrDefault(plugin => plugin.IsLoaded && plugin.Guid == pluginId);
        AppPlugins.TrackingDevicesList.TryGetValue(pluginId, out var registered);

        return new DeviceConfiguratorEntry(
            pluginId,
            metadata?.Name ?? registered?.Name ?? pluginId,
            Publisher: metadata?.Publisher ?? string.Empty,
            Version: metadata?.Version.ToString() ?? string.Empty,
            Website: metadata?.Website ?? string.Empty,
            HasDependencyInstaller: metadata?.DependencyInstaller is not null,
            IsSupported: isSupported,
            CoreSetupData: AppPlugins.DeviceSetupDataList.GetValueOrDefault(pluginId),
            UnsupportedReason: reason);
    }

    /// <summary>
    ///     Resolve the device of the chosen plugin: StaticOrManual providers
    ///     create devices on demand when the user adds one, DynamicHub
    ///     providers have already exposed theirs.
    /// </summary>
    private static async Task<TrackingDevice> ObtainDeviceAsync(string pluginId)
    {
        if (AppPlugins.DeviceProvidersList.TryGetValue(pluginId, out var provider) &&
            provider.DiscoveryMode == DeviceDiscoveryMode.StaticOrManual)
        {
            var created = await provider.CreateDeviceAsync();
            if (created is not null)
            {
                // Reuse the wrapper if this instance is already registered
                var existing = AppPlugins.TrackingDevicesByKeys.Values
                    .FirstOrDefault(device => ReferenceEquals(device.Device, created));
                if (existing is not null) return existing;

                var metadata = AppPlugins.LoadAttemptedPluginsList
                    .FirstOrDefault(plugin => plugin.Guid == pluginId);
                var wrapper = new TrackingDevice(
                    metadata?.Name ?? pluginId, pluginId,
                    metadata?.Folder ?? string.Empty,
                    metadata?.Version ?? new Version(1, 0), created);
                AppPlugins.RegisterDeviceWrapper($"{pluginId}::{wrapper.Serial}", wrapper);
                return wrapper;
            }
        }

        // Dynamic hubs may expose several instances: choose an instance that
        // is not configured yet instead of repeatedly returning the first one.
        var discovered = AppPlugins.TrackingDevicesByKeys.Values
            .Where(device => device.Guid == pluginId)
            .DistinctBy(device => device.DeviceKey)
            .ToList();
        var unconfigured = discovered.FirstOrDefault(device =>
            !AppData.Settings.GetActiveDevices().Any(r =>
                string.Equals(r.DeviceKey, device.DeviceKey, StringComparison.OrdinalIgnoreCase)));
        return unconfigured ?? discovered.FirstOrDefault() ??
               AppPlugins.TrackingDevicesList.GetValueOrDefault(pluginId);
    }

    /// <summary> How many loaded providers expose a variant of this device's family </summary>
    private static int FamilyVariantCount(TrackingDevice device)
    {
        var familyId = AppPlugins.DeviceSetupDataList
            .GetValueOrDefault(device.Guid)?.Variant?.DeviceFamilyId;
        if (string.IsNullOrEmpty(familyId)) return 0;

        return AppPlugins.DeviceProvidersList.Keys.Count(guid =>
            AppPlugins.DeviceSetupDataList.GetValueOrDefault(guid)?.Variant?
                .DeviceFamilyId == familyId);
    }

    // ------------------------------------------------------------------
    // Connection controls
    // ------------------------------------------------------------------

    [RelayCommand]
    private async Task ReconnectDeviceAsync(TrackingDevice device = null)
    {
        var target = device ?? SelectedDevice;
        if (target is null || IsBusy) return;

        IsBusy = true;
        try
        {
            await target.Initialize();

            AppData.Settings.CheckSettings();
            AppData.Settings.SaveSettings();
            AppPlugins.UpdateTrackingDevicesInterface();
            Rebuild();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DisconnectDeviceAsync(TrackingDevice device = null)
    {
        var target = device ?? SelectedDevice;
        if (target is null || IsBusy) return;

        IsBusy = true;
        try
        {
            await target.Shutdown();

            AppData.Settings.CheckSettings();
            AppData.Settings.SaveSettings();
            AppPlugins.UpdateTrackingDevicesInterface();
            Rebuild();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RemoveDeviceAsync(TrackingDevice device = null)
    {
        var target = device ?? SelectedDevice;
        if (target is null || IsBusy || !CanRemoveDevice(target)) return;

        IsBusy = true;
        try
        {
            await target.Shutdown();
            var removedGlobally = AppData.Settings.RemoveDeviceFromActiveProfile(target);

            if (target.Device is RelayRemoteDevice remote)
            {
                var hasRemainingForConnection = DeviceNaming.ConfiguredWrappers().Any(d =>
                    !ReferenceEquals(d, target) &&
                    d.Device is RelayRemoteDevice other &&
                    string.Equals(other.ConnectionId, remote.ConnectionId, StringComparison.OrdinalIgnoreCase));

                if (!hasRemainingForConnection)
                    await RelayManager.Instance.ReceiverProvider.RemoveConnectionAsync(remote.ConnectionId);
            }
            else if (removedGlobally &&
                AppPlugins.DeviceProvidersList.TryGetValue(target.Guid, out var provider) &&
                provider.DiscoveryMode == DeviceDiscoveryMode.StaticOrManual &&
                provider.SupportsMultipleDevices)
            {
                await provider.RemoveDeviceAsync(target.Device);
            }

            ApplyConfigurationChange(AppPlugins.ActiveDevices().FirstOrDefault());
            Rebuild();
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ------------------------------------------------------------------
    // Later-phase entry points (preset, fusion, wizard hosts)
    // ------------------------------------------------------------------

    [RelayCommand]
    private void RequestPresets()
    {
        if (SelectedDevice is null) return;
        if (PresetConfigurator?.Device == SelectedDevice) return; // Already open for it

        // The device configurator and the preset panel are exclusive panels
        Configurator = null;
        VariantSwitchTarget = null;
        ClosePresetConfigurator();

        var configurator = new SmartPresetConfiguratorViewModel(SelectedDevice);

        // Applying commits in the view model; the panel's job is done
        configurator.Applied += (_, _) => ClosePresetConfigurator();

        // 'Fuse...' hands over to the fusion configurator; the preset
        // state is abandoned and nothing was applied
        configurator.FusionRequested += (_, request) =>
        {
            ClosePresetConfigurator();
            OpenFusionConfigurator(request.Device, request.ConflictingDevices);
        };

        PresetConfigurator = configurator;
    }

    [RelayCommand]
    private void ClosePresetConfigurator()
    {
        // Release the configurator's static event subscriptions
        PresetConfigurator?.Close();
        PresetConfigurator = null;
    }

    /// <summary>
    ///     Open the Fusion Configurator for a target device, optionally
    ///     pre-selecting the sources to fuse in (the preset conflict flow).
    ///     The configurator and the preset panel are exclusive panels.
    /// </summary>
    public void OpenFusionConfigurator(
        TrackingDevice device, IReadOnlyList<TrackingDevice> preselectedSources)
    {
        if (FusionConfigurator?.Device == device) return; // Already open for it

        Configurator = null;
        VariantSwitchTarget = null;
        ClosePresetConfigurator();

        var configurator = new FusionConfiguratorViewModel(device, preselectedSources);

        // Applying commits in the view model; the panel's job is done
        configurator.Applied += (_, _) => CloseFusionConfigurator();

        FusionConfigurator = configurator;
    }

    [RelayCommand]
    private void CloseFusionConfigurator()
    {
        FusionConfigurator = null;
    }

    [RelayCommand]
    private void RequestFusion()
    {
        if (SelectedDevice is null) return;

        // Notify the hosts (e.g. a future guided flow), then open the panel
        FusionRequested?.Invoke(this, SelectedDevice);
        OpenFusionConfigurator(SelectedDevice, null);
    }

    [RelayCommand]
    private void RequestSetupWizard()
    {
        if (SelectedDevice is not null)
            SetupWizardRequested?.Invoke(this, SelectedDevice);
    }

    // ------------------------------------------------------------------
    // Binding summary actions
    // ------------------------------------------------------------------

    /// <summary>
    ///     Jump to the tracker's settings expander: open it and navigate to
    ///     the Settings page. No-op outside a running app window (tests).
    /// </summary>
    [RelayCommand]
    private void JumpToTracker(DeviceBindingRow row)
    {
        if (row?.Tracker is null) return;

        row.Tracker.IsTrackerExpanderOpen = true;

        if (Shared.Main.MainNavigationView is null) return;
        Shared.Main.MainNavigationView.SelectedItem =
            Shared.Main.MainNavigationView.MenuItems[1];
        Shared.Main.NavigateToPage("settings",
            new FluentAvalonia.UI.Media.Animation.EntranceNavigationTransitionInfo());
    }

    /// <summary>
    ///     Quick unbind: clears the tracker's explicit sources pointing at
    ///     the selected device. Automatic base fallbacks have nothing to
    ///     unbind (the base feeds source-less channels by definition).
    /// </summary>
    [RelayCommand]
    private void UnbindTracker(DeviceBindingRow row)
    {
        if (row is not { CanUnbind: true } || row.Tracker is null) return;

        // Clear the channels explicitly sourced from the selected device
        if (row.Position && row.Tracker.PositionSource is not null)
            row.Tracker.PositionSource = null;
        if (row.Orientation && row.Tracker.OrientationSource is not null)
            row.Tracker.OrientationSource = null;

        AppData.Settings.SaveSettings();
        AppData.Settings.Trackers.ToList().ForEach(tracker => tracker.OnPropertyChanged());
        AppPlugins.UpdateTrackingDevicesInterface();
        AppPlugins.TrackersConfigChanged();

        OnPropertyChanged(nameof(ActiveBindings));
        OnPropertyChanged(nameof(HasActiveBindings));
        OnPropertyChanged(nameof(ActiveFusions));
        OnPropertyChanged(nameof(HasActiveFusions));
    }

    // ------------------------------------------------------------------
    // Selection + rebuild
    // ------------------------------------------------------------------

    /// <summary>
    ///     Select a configured device, both for the detail pane and as the
    ///     source device of the Settings-side tracker binding picker.
    /// </summary>
    public void SelectDevice(TrackingDevice device)
    {
        if (device is null || !_configuredDevices.Contains(device)) return;
        if (ReferenceEquals(SelectedDevice, device)) return;

        SelectedDevice = device;

        // Refresh sidebar IsSelected flags so the highlight and accent pill follow selection
        FlatRows = FlatRows
            .Select(row => row with { IsSelected = ReferenceEquals(row.Device, device) })
            .ToList();
        OnPropertyChanged(nameof(FlatRows));
    }

    /// <summary>
    ///     Select a configured device by its plugin GUID; used by external
    ///     jump points (General page, plugin manager errors, device wrappers).
    /// </summary>
    public void RequestSelectDevice(string guid)
    {
        var device = _configuredDevices.FirstOrDefault(candidate => candidate.Guid == guid);
        if (device is not null) SelectDevice(device);
    }

    /// <summary>
    ///     Rebuild the sidebar and detail state from the current settings.
    ///     The selection is preserved while the device stays configured.
    /// </summary>
    public void Rebuild()
    {
        AppData.Settings.MigrateLegacyDeviceConfiguration();
        _configuredDevices = ConfiguredDevices();

        // Instance display names: colliding plugin names get " (n)" suffixes
        _displayNames = DeviceNaming.BuildUniqueNames(_configuredDevices);

        // Keep the selection when the device is still configured
        if (SelectedDevice is not null &&
            !_configuredDevices.Contains(SelectedDevice))
            SelectedDevice = _configuredDevices.FirstOrDefault();

        if (SelectedDevice is null && _configuredDevices.Count > 0)
            SelectedDevice = _configuredDevices[0];

        var selectedKey = SelectedDevice?.DeviceKey;

        FlatRows = _configuredDevices.Select(device => new DeviceSidebarRow(
                device,
                DeviceNaming.DisplayNameOf(device, _displayNames),
                device.DeviceKey == selectedKey,
                BadgeTextOf(device),
                !IsActiveDevice(device),
                device.StatusError,
                OriginSubtitleOf(device),
                CanRemoveDevice(device)))
            .ToList();

        Groups = _configuredDevices
            .GroupBy(device => device.Guid)
            .Select(group =>
            {
                var provider = AppPlugins.DeviceProvidersList.GetValueOrDefault(group.Key);
                var providerName = AppPlugins.LoadAttemptedPluginsList
                    .FirstOrDefault(plugin => plugin.IsLoaded && plugin.Guid == group.Key)?.Name
                    ?? group.First().Name;

                return new DeviceProviderGroup(
                    group.Key,
                    providerName,
                    group.Select(device => new DeviceSidebarRow(
                        device,
                        DeviceNaming.DisplayNameOf(device, _displayNames),
                        device.DeviceKey == selectedKey,
                        BadgeTextOf(device),
                        !IsActiveDevice(device),
                        device.StatusError,
                        OriginSubtitleOf(device),
                        CanRemoveDevice(device))).ToList(),
                    provider?.ProviderSettingsRoot is Avalonia.Controls.Control,
                    provider?.ProviderSettingsRoot);
            })
            .ToList();

        OnPropertyChanged(nameof(FlatRows));
        OnPropertyChanged(nameof(Groups));
        OnPropertyChanged(nameof(IsSingleFlatMode));
        OnPropertyChanged(nameof(ShowFlatSidebar));
        OnPropertyChanged(nameof(ShowGroupedSidebar));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowDeviceDetails));
        OnPropertyChanged(nameof(SelectedDisplayName));
        OnPropertyChanged(nameof(SelectedSubtitle));
        OnPropertyChanged(nameof(SelectedStatusText));
        OnPropertyChanged(nameof(ShowDeviceError));
        OnPropertyChanged(nameof(SelectedErrorTitle));
        OnPropertyChanged(nameof(SelectedErrorBody));
        OnPropertyChanged(nameof(ShowVariantSwitch));
        OnPropertyChanged(nameof(ShowPresetsEntry));
        OnPropertyChanged(nameof(ShowSelectedSettings));
        OnPropertyChanged(nameof(SelectedSettingsRoot));
        OnPropertyChanged(nameof(CanRemoveSelectedDevice));
        OnPropertyChanged(nameof(ShowNoJointsWarning));
        OnPropertyChanged(nameof(ShowFlipEntry));
        OnPropertyChanged(nameof(ShowFuseEntry));
        OnPropertyChanged(nameof(ShowWizardEntry));
        OnPropertyChanged(nameof(ActiveBindings));
        OnPropertyChanged(nameof(HasActiveBindings));
        OnPropertyChanged(nameof(ActiveFusions));
        OnPropertyChanged(nameof(HasActiveFusions));
        OnPropertyChanged(nameof(IsFlipEnabled));
        OnPropertyChanged(nameof(ShowExternalFlipEntry));
        OnPropertyChanged(nameof(IsExternalFlipEnabled));
        OnPropertyChanged(nameof(ShowExternalFlipStatus));
        OnPropertyChanged(nameof(ExternalFlipStatusText));
    }

    /// <summary>
    ///     The devices configured in settings, resolved against the
    ///     loaded device wrappers.
    /// </summary>
    private static List<TrackingDevice> ConfiguredDevices() =>
        DeviceNaming.ConfiguredWrappers();

    private static bool IsActiveDevice(TrackingDevice device) =>
        AppData.Settings.GetActiveDevices().Any(record => record.DeviceKey == device.DeviceKey);

    /// <summary>
    ///     The first active device: the automatic role-mapped source for
    ///     tracker channels without an explicit joint source.
    /// </summary>
    private static bool IsAutomaticBindingSource(TrackingDevice device) =>
        AppData.Settings.GetActiveDevices().FirstOrDefault()?.DeviceKey == device.DeviceKey;

    private static string BadgeTextOf(TrackingDevice device) =>
        IsActiveDevice(device) ?
            string.Empty :
            Translator.Get.String("/DevicesPage/Badges/Devices/Disabled");

    private static string OriginSubtitleOf(TrackingDevice device)
    {
        if (device is null) return string.Empty;
        if (device.Device is IDeviceOriginSubtitle origin &&
            !string.IsNullOrWhiteSpace(origin.OriginSubtitle))
            return origin.OriginSubtitle;

        if (AppPlugins.DeviceSetupDataList.TryGetValue(device.Guid, out var setupData) &&
            setupData?.Variant is { } variant &&
            !string.IsNullOrWhiteSpace(variant.VariantName))
            return variant.VariantName;

        return AppPlugins.LoadAttemptedPluginsList
                   .FirstOrDefault(p => p.IsLoaded && p.Guid == device.Guid)?.Name
               ?? device.Name;
    }

    /// <summary>
    ///     The shared post-mutation dance: re-check and save settings, refresh
    ///     trackers and device wrappers, update the general-page interface,
    ///     and tell the Settings-side joint expanders to re-read their data.
    /// </summary>
    private static void ApplyConfigurationChange(TrackingDevice focusDevice)
    {
        lock (Interfacing.UpdateLock)
        {
            AppData.Settings.CheckSettings(false, focusDevice);
            AppData.Settings.SaveSettings();
        }

        AppData.Settings.Trackers.ToList().ForEach(tracker => tracker.OnPropertyChanged());
        AppPlugins.TrackingDevicesList.ToList().ForEach(pair => pair.Value.OnPropertyChanged());
        AppPlugins.UpdateTrackingDevicesInterface();
        Shared.Events.RequestJointSettingsRefreshEvent?.Invoke(null, EventArgs.Empty);
    }
}
