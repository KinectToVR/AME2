
using System.ComponentModel;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Models;
using Amethyst.Utils;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrackingDevice = Amethyst.Models.TrackingDevice;

namespace Amethyst.ViewModels;

/// <summary> Where the chosen fusion applies </summary>
public enum FusionScopeSelection
{
    /// <summary> The native handler fuses whole device skeletons (handler-defined) </summary>
    DeviceFullSkeleton,

    /// <summary> Apply to every tracker both the target and a source can feed </summary>
    AllSharedTrackers,

    /// <summary> Apply to a hand-picked set of trackers </summary>
    SpecificJoints
}

/// <summary> The kind of a fusion card: a plugin-provided handler or a host model </summary>
public enum FusionCardKind
{
    /// <summary> An <see cref="IFusionHandler" /> exposed by a configured device's plugin </summary>
    Native,

    /// <summary> One of the engine's built-in fusion models </summary>
    HostModel
}

/// <summary> One selectable fusion implementation card </summary>
public sealed partial class FusionCardItem : ObservableObject
{
    /// <summary> Stable card key: "native::{PluginGuid}::{FusionId}" or "host::{Model}" </summary>
    public required string Id { get; init; }

    public required string Title { get; init; }

    public required string Description { get; init; }

    public required FusionCardKind Kind { get; init; }

    /// <summary> Advertised support level; host models are always Supported </summary>
    public required FusionSupportLevel Level { get; init; }

    /// <summary> The handler's own scope (native cards); PerJoint for host models </summary>
    public required FusionScope HandlerScope { get; init; }

    public bool IsRecommended => Level == FusionSupportLevel.Recommended;

    public bool IsNative => Kind == FusionCardKind.Native;

    public bool IsHostModel => Kind == FusionCardKind.HostModel;

    /// <summary> The native handler (native cards only) </summary>
    public IFusionHandler Handler { get; init; }

    /// <summary> The plugin GUID of the device exposing the handler (native cards) </summary>
    public string HandlerDeviceGuid { get; init; } = string.Empty;

    /// <summary> The host fusion model (host cards only) </summary>
    public FusionModelType HostModel { get; init; } = FusionModelType.Single;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary> One device that can be fused into the target's skeleton </summary>
public sealed partial class FusionSourceItem : ObservableObject
{
    public required TrackingDevice Device { get; init; }

    public string DisplayName => Device.DisplayName;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary> One tracker the selected fusion could apply to </summary>
public sealed partial class FusionTrackerItem : ObservableObject
{
    public required AppTracker Tracker { get; init; }

    public string Name => Tracker.TrackerName;

    /// <summary> At least one selected source device can also feed this role </summary>
    public required bool IsShared { get; init; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary>
///     View model of the Fusion Configurator: the ordered fusion card list
///     (Recommended native handlers, host models, then Supported handlers),
///     the source-device selection, and the scope selection. Applying either
///     persists a DeviceFusionRecord (native whole-skeleton handlers) or a
///     per-tracker <see cref="JointFusionConfig" /> (host models and per-joint
///     handlers); it never duplicates the engine's fusion math.
/// </summary>
public sealed partial class FusionConfiguratorViewModel : ObservableObject
{
    private readonly TrackingDevice _device;

    public FusionConfiguratorViewModel(
        TrackingDevice device, IReadOnlyList<TrackingDevice> preselectedSources = null)
    {
        _device = device;

        // Sources: every configured device except the fusion target. Without
        // a preselection (the 'Fuse Devices' entry) everything is a candidate;
        // the preset conflict flow pre-selects the conflicting devices
        var sources = ConfiguredDevices()
            .Where(wrapper => !string.Equals(wrapper.DeviceKey, device.DeviceKey,
                StringComparison.OrdinalIgnoreCase))
            .ToList();

        var preselectedKeys = preselectedSources is null ? null : preselectedSources
            .Select(wrapper => wrapper.DeviceKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        SourceDevices = sources
            .Select(wrapper => new FusionSourceItem
            {
                Device = wrapper,
                IsSelected = preselectedKeys is null ||
                             preselectedKeys.Contains(wrapper.DeviceKey)
            })
            .ToList();

        foreach (var source in SourceDevices)
            source.PropertyChanged += OnChildItemChanged;

        Cards = BuildCards();
        SelectedCard = Cards.FirstOrDefault(card => card.IsRecommended)
                       ?? Cards.FirstOrDefault();

        // Default scope: trackers the target already feeds (host models)
        Scope = FusionScopeSelection.AllSharedTrackers;
    }

    /// <summary> The device whose skeleton the fused sources feed into </summary>
    public TrackingDevice Device => _device;

    public IReadOnlyList<FusionCardItem> Cards { get; }

    public IReadOnlyList<FusionSourceItem> SourceDevices { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(CanApply), nameof(IsScopeFixed), nameof(ShowScopeChooser),
        nameof(ShowTrackerList))]
    public partial FusionCardItem SelectedCard { get; set; }

    partial void OnSelectedCardChanged(FusionCardItem value)
    {
        foreach (var card in Cards)
            card.IsSelected = ReferenceEquals(card, value);

        RebuildTrackerItems();
        OnPropertyChanged(nameof(CanApply));
    }

    /// <summary> The chosen tracker coverage, for host-model and per-joint cards </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(CanApply), nameof(IsTrackerListReadOnly),
        nameof(IsScopeAllShared), nameof(IsScopeSpecificJoints))]
    public partial FusionScopeSelection Scope { get; set; }

    partial void OnScopeChanged(FusionScopeSelection value)
    {
        // The shared trackers list applies as a whole; reflect it in the items
        if (value == FusionScopeSelection.AllSharedTrackers)
            foreach (var item in TrackerItems)
                item.IsSelected = item.IsShared;

        OnPropertyChanged(nameof(CanApply));
    }

    /// <summary> Native whole-skeleton cards define their own scope </summary>
    public bool IsScopeFixed => SelectedCard is { IsNative: true, HandlerScope: FusionScope.DeviceFullSkeleton };

    /// <summary> Host models and per-joint handlers choose their tracker coverage </summary>
    public bool ShowScopeChooser => !IsScopeFixed && SelectedCard is not null;

    /// <summary> The tracker checklist shows for host-model / per-joint cards </summary>
    public bool ShowTrackerList => SelectedCard is not null && !IsScopeFixed;

    /// <summary> All Shared Trackers applies as a whole: the list is read-only </summary>
    public bool IsTrackerListReadOnly => Scope == FusionScopeSelection.AllSharedTrackers;

    /// <summary> Radio binding: the All Shared Trackers scope </summary>
    public bool IsScopeAllShared
    {
        get => Scope == FusionScopeSelection.AllSharedTrackers;
        set
        {
            if (value) SetScope(FusionScopeSelection.AllSharedTrackers);
        }
    }

    /// <summary> Radio binding: the Specific Joints scope </summary>
    public bool IsScopeSpecificJoints
    {
        get => Scope == FusionScopeSelection.SpecificJoints;
        set
        {
            if (value) SetScope(FusionScopeSelection.SpecificJoints);
        }
    }

    private void SetScope(FusionScopeSelection value)
    {
        if (Scope == value) return;
        Scope = value;
    }

    public IReadOnlyList<FusionTrackerItem> TrackerItems { get; private set; } = [];

    /// <summary> Which trackers Apply() will touch: the whole shared set, or the picked ones </summary>
    private IEnumerable<FusionTrackerItem> EffectiveTrackers =>
        Scope == FusionScopeSelection.AllSharedTrackers
            ? TrackerItems.Where(item => item.IsShared)
            : TrackerItems.Where(item => item.IsSelected);

    public bool CanApply
    {
        get
        {
            if (SelectedCard is null) return false;
            if (!SourceDevices.Any(source => source.IsSelected)) return false;

            // Whole-skeleton native fusions don't map onto trackers
            if (IsScopeFixed) return true;

            return EffectiveTrackers.Any();
        }
    }

    /// <summary> Raised after a fusion was applied and the config refreshed </summary>
    public event EventHandler Applied;

    private void OnChildItemChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FusionSourceItem.IsSelected) ||
            e.PropertyName == nameof(FusionTrackerItem.IsSelected))
        {
            // Shared flags depend on the source selection
            if (sender is FusionSourceItem) RebuildTrackerItems();
            OnPropertyChanged(nameof(CanApply));
        }
    }

    // ------------------------------------------------------------------
    // Applying
    // ------------------------------------------------------------------

    [RelayCommand]
    public void Apply()
    {
        if (SelectedCard is not { } card || !CanApply) return;

        if (card.IsNative && card.HandlerScope == FusionScope.DeviceFullSkeleton)
            ApplyDeviceFusion(card);
        else
            ApplyTrackerFusion(card);

        // The shared post-mutation dance: save, refresh trackers and devices,
        // and tell the Settings-side joint expanders to re-read their data
        AppData.Settings.SaveSettings();
        AppData.Settings.Trackers.ToList().ForEach(tracker => tracker.OnPropertyChanged());
        AppPlugins.UpdateTrackingDevicesInterface();
        AppPlugins.TrackersConfigChanged();
        Shared.Events.RequestJointSettingsRefreshEvent?.Invoke(this, EventArgs.Empty);

        Applied?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    ///     A native whole-skeleton handler: persist a
    ///     <see cref="DeviceFusionRecord" /> referencing the handler's plugin
    ///     and the attached source devices. The engine-side attach (sources
    ///     fed into the handler) lands with the plugin ports.
    /// </summary>
    private void ApplyDeviceFusion(FusionCardItem card)
    {
        var recordId = $"{_device.DeviceKey}->{card.HandlerDeviceGuid}:{card.Handler!.FusionId}";

        var sourceKeys = new SortedSet<string>(
            SourceDevices.Where(source => source.IsSelected)
                .Select(source => source.Device.DeviceKey),
            StringComparer.OrdinalIgnoreCase);

        // One fusion per target device: replace any existing record
        AppData.Settings.DeviceFusions.RemoveAll(record =>
            string.Equals(record.TargetDeviceKey, _device.DeviceKey, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(record.Id, recordId, StringComparison.OrdinalIgnoreCase));

        AppData.Settings.DeviceFusions.Add(new DeviceFusionRecord
        {
            Id = recordId,
            TargetDeviceKey = _device.DeviceKey,
            Enabled = true,
            NativeFusionPluginId = card.HandlerDeviceGuid,
            NativeFusionId = card.Handler!.FusionId,
            AttachedSourceDeviceKeys = sourceKeys
        });
    }

    /// <summary>
    ///     Host models and per-joint native handlers: store a
    ///     <see cref="JointFusionConfig" /> on every effective tracker. The
    ///     primary source stays the tracker's current binding (explicit
    ///     source or the target's role-mapped joint); each selected source
    ///     device contributes its own role-mapped joint.
    /// </summary>
    private void ApplyTrackerFusion(FusionCardItem card)
    {
        foreach (var item in EffectiveTrackers)
        {
            var tracker = item.Tracker;

            tracker.Fusion = new JointFusionConfig
            {
                Model = card.IsHostModel ? card.HostModel : FusionModelType.PluginNative,
                PositionSources = BuildSourceRefs(tracker, tracker.PositionSource),
                OrientationSources = BuildSourceRefs(tracker, tracker.OrientationSource),
                NativeFusionPluginId = card.IsNative ? card.HandlerDeviceGuid : null,
                NativeFusionId = card.IsNative ? card.Handler!.FusionId : null
            };
        }
    }

    private List<JointSourceRef> BuildSourceRefs(AppTracker tracker, JointSourceRef explicitPrimary)
    {
        var result = new List<JointSourceRef>();

        // Primary: the tracker's explicit source, else the target's
        // role-mapped joint (the same binding the engine falls back to)
        var primary = explicitPrimary ?? RoleSourceRef(_device, tracker.Role);
        if (primary is not null) result.Add(primary);

        // One role-mapped joint from every selected source device
        foreach (var source in SourceDevices.Where(source => source.IsSelected))
        {
            var sourceRef = RoleSourceRef(source.Device, tracker.Role);
            if (sourceRef is null) continue;
            if (result.Any(reference => string.Equals(
                    reference.DeviceKey, sourceRef.DeviceKey, StringComparison.OrdinalIgnoreCase)))
                continue; // The primary already covers this device

            result.Add(sourceRef);
        }

        return result;
    }

    /// <summary> The device's joint the tracker role maps onto, if it provides it </summary>
    private static JointSourceRef RoleSourceRef(TrackingDevice wrapper, TrackerType trackerRole)
    {
        var jointRole = TypeUtils.TrackerTypeJointDictionary.GetValueOrDefault(
            trackerRole, TrackedJointType.JointManual);
        if (jointRole == TrackedJointType.JointManual) return null;
        if (!wrapper.TrackedJoints.Any(joint => joint.Role == jointRole)) return null;

        return new JointSourceRef
        {
            PluginId = wrapper.Guid,
            Serial = wrapper.Serial,
            JointRole = jointRole
        };
    }

    // ------------------------------------------------------------------
    // The tracker list
    // ------------------------------------------------------------------

    /// <summary>
    ///     Rebuild the checklist: every tracker the target device feeds,
    ///     flagged shared when a selected source can feed it too.
    /// </summary>
    private void RebuildTrackerItems()
    {
        if (SelectedCard is null || IsScopeFixed)
        {
            TrackerItems = [];
            OnPropertyChanged(nameof(TrackerItems));
            return;
        }

        var items = new List<FusionTrackerItem>();
        foreach (var tracker in AppData.Settings.Trackers)
        {
            // The target feeds this role: an explicit source of ours, or its
            // role-mapped joint (the base's automatic binding)
            var targetFeeds =
                string.Equals(tracker.PositionSource?.DeviceKey, _device.DeviceKey,
                    StringComparison.OrdinalIgnoreCase) ||
                string.Equals(tracker.OrientationSource?.DeviceKey, _device.DeviceKey,
                    StringComparison.OrdinalIgnoreCase) ||
                RoleSourceRef(_device, tracker.Role) is not null;
            if (!targetFeeds) continue;

            var sourceFeeds = SourceDevices.Any(source => source.IsSelected &&
                                                           RoleSourceRef(source.Device, tracker.Role) is not null);

            var item = new FusionTrackerItem
            {
                Tracker = tracker,
                IsShared = sourceFeeds,
                IsSelected = sourceFeeds
            };

            item.PropertyChanged += OnChildItemChanged;
            items.Add(item);
        }

        TrackerItems = items;
        OnPropertyChanged(nameof(TrackerItems));
    }

    // ------------------------------------------------------------------
    // Cards
    // ------------------------------------------------------------------

    private List<FusionCardItem> BuildCards()
    {
        var natives = new List<FusionCardItem>();

        // Native handlers exposed by any configured device (usually the
        // target's plugin). The card advertises the best verdict any source
        // device gets from CheckCompatibility; all-Unsupported cards hide.
        foreach (var wrapper in ConfiguredDevices())
        {
            var handler = wrapper.Device.FusionHandler ?? wrapper.Device as IFusionHandler;
            if (handler is null) continue;
            if (string.IsNullOrEmpty(handler.FusionId)) continue;

            var best = FusionSupportLevel.Unsupported;
            var reasonKey = string.Empty;
            foreach (var source in SourceDevices)
            {
                var verdict = handler.CheckCompatibility(source.Device.Device, source.Device.Identity);
                if (verdict.Level > best)
                {
                    best = verdict.Level;
                    reasonKey = verdict.ReasonKey ?? string.Empty;
                }
            }

            if (best == FusionSupportLevel.Unsupported) continue;

            natives.Add(new FusionCardItem
            {
                Id = $"native::{wrapper.Guid}::{handler.FusionId}",
                Title = string.IsNullOrEmpty(handler.DisplayName)
                    ? wrapper.DisplayName
                    : handler.DisplayName,
                Description = NativeCardDescription(reasonKey, wrapper.DisplayName),
                Kind = FusionCardKind.Native,
                Level = best,
                HandlerScope = handler.Scope,
                Handler = handler,
                HandlerDeviceGuid = wrapper.Guid
            });
        }

        // Host models: the engine's built-in fusions, always available
        var hostModels = new[]
        {
            FusionModelType.HostPriorityFallback,
            FusionModelType.HostWeightedBlend,
            FusionModelType.HostComplementary
        };

        var hostCards = hostModels.Select(model => new FusionCardItem
        {
            Id = $"host::{model}",
            Title = Translator.Get.String($"/FusionConfigurator/Cards/{model}/Name"),
            Description = Translator.Get.String($"/FusionConfigurator/Cards/{model}/Description"),
            Kind = FusionCardKind.HostModel,
            Level = FusionSupportLevel.Supported,
            HandlerScope = FusionScope.PerJoint,
            HostModel = model
        }).ToList();

        // Plan order: Recommended handlers, host models, then Supported
        // handlers. Deduplicate native cards by Id (same-plugin devices)
        return natives.Where(card => card.IsRecommended)
            .Concat(hostCards)
            .Concat(natives.Where(card => !card.IsRecommended))
            .GroupBy(card => card.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
    }

    private static string NativeCardDescription(string reasonKey, string handlerDeviceName)
    {
        // Prefer the handler's own verdict reason, when localized
        if (!string.IsNullOrEmpty(reasonKey))
        {
            var localized = Translator.Get.String(reasonKey);
            if (!string.IsNullOrEmpty(localized) && localized != reasonKey)
                return localized;
        }

        return Translator.Get.String("/FusionConfigurator/Cards/Native/Description")
            .Format(handlerDeviceName);
    }

    // ------------------------------------------------------------------
    // Device discovery
    // ------------------------------------------------------------------

    /// <summary>
    ///     The devices configured in settings, resolved against the
    ///     loaded device wrappers.
    /// </summary>
    private static List<TrackingDevice> ConfiguredDevices()
    {
        return AppData.Settings.ConfiguredDevices
            .Select(record => AppPlugins.GetDeviceByKeyOrGuid(record.DeviceKey))
            .Where(device => device is not null)
            .DistinctBy(device => device.DeviceKey)
            .ToList();
    }
}
