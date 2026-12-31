using System.Collections.ObjectModel;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Controls.Relay;
using Amethyst.Services.Relay;
using Amethyst.Utils;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Amethyst.ViewModels;

/// <summary>
///     Why a configurator entry cannot be chosen right now. Every value maps
///     to its own explanation text; an unsupported entry without a concrete
///     reason falls back to the generic "not available in this build" card.
/// </summary>
public enum DeviceUnsupportedReason
{
    /// <summary> The entry is supported and can be confirmed </summary>
    None = 0,

    /// <summary> A single-instance device whose only instance is already configured </summary>
    AlreadyConfigured = 1,

    /// <summary> A dynamically discovered device type with no instance detected </summary>
    NotDiscovered = 2,

    /// <summary> Mandatory dependencies are missing and can't be installed in this setup </summary>
    MissingDependencies = 3,
}

/// <summary>
///     One selectable device plugin of the configurator, normalized from
///     provider metadata. Hosts build these entries from their own plugin
///     sources (on-boarding setup lists or loaded plugins); the configurator
///     itself never learns how plugins were discovered or persisted.
/// </summary>
public sealed record DeviceConfiguratorEntry(
    string PluginId,
    string PluginName,
    string Publisher = "",
    string Version = "",
    string Website = "",
    string DependencyLink = "",
    string DependencySource = "",
    bool HasDependencyInstaller = false,
    bool IsSupported = true,
    ICoreSetupData CoreSetupData = null,
    DeviceUnsupportedReason UnsupportedReason = DeviceUnsupportedReason.None)
{
    /// <summary> Variant metadata of this plugin, if it exposes one </summary>
    public IDeviceVariantMetadata Variant => CoreSetupData?.Variant;

    /// <summary> Localized name of the concrete choice (variant, or plugin) </summary>
    public string DisplayName => Variant?.VariantName ?? PluginName;

    /// <summary> Localized summary of the concrete choice </summary>
    public string Summary => Variant?.VariantSummary ?? string.Empty;

    /// <summary> Tags of the concrete choice, e.g. ["Windows", "Official SDK"] </summary>
    public IReadOnlyList<string> Tags => Variant?.VariantTags ?? [];

    /// <summary> Setup icon of the concrete choice, from its setup data </summary>
    public Control Icon => CoreSetupData?.PluginIcon as Control;

    public bool HasSummary => !string.IsNullOrEmpty(Summary);
    public bool HasTags => Tags.Count > 0;
    public bool HasPublisher => !string.IsNullOrEmpty(Publisher);
    public bool HasVersion => !string.IsNullOrEmpty(Version);
    public bool HasWebsite => !string.IsNullOrEmpty(Website);
    public bool HasDependency => HasDependencyInstaller ||
                                 !string.IsNullOrEmpty(DependencyLink) ||
                                 !string.IsNullOrEmpty(DependencySource);
}

/// <summary>
///     One row of the left family selector: all variants of one physical
///     device, or a single plugin that does not expose variant metadata.
///     Variants never appear as duplicate top-level rows.
/// </summary>
public sealed class DeviceConfiguratorFamily
{
    public DeviceConfiguratorFamily(
        string familyId, string familyName,
        IReadOnlyList<DeviceConfiguratorEntry> variants)
    {
        FamilyId = familyId;
        FamilyName = familyName;
        Variants = variants;
    }

    public string FamilyId { get; }
    public string FamilyName { get; }
    public IReadOnlyList<DeviceConfiguratorEntry> Variants { get; }

    /// <summary> Does this family need the cascading variant column? </summary>
    public bool HasMultipleVariants => Variants.Count > 1;

    /// <summary> Setup icon of the family, from its leading variant </summary>
    public Control Icon => DefaultVariant.Icon;

    /// <summary> The variant suggested by default (highest priority first) </summary>
    public DeviceConfiguratorEntry DefaultVariant => Variants[0];
}

/// <summary>
///     The choice handed back to the host when a selection is confirmed:
///     the plugin to load, and its family / variant identity.
/// </summary>
public sealed record DeviceConfiguratorResult(
    DeviceConfiguratorEntry Entry,
    DeviceConfiguratorFamily Family)
{
    public string PluginId => Entry.PluginId;
    public string DeviceFamilyId => Entry.Variant?.DeviceFamilyId ?? string.Empty;
    public string VariantId => Entry.Variant?.VariantId ?? string.Empty;
}

/// <summary>
///     Selection state of the unified device configurator: the family /
///     variant choice, the cascading variant column, and the confirmed
///     breadcrumb state. The host owns the Cancel / Confirm buttons,
///     persistence, and any follow-up wizard; this view model only
///     decides what is selected and what the panels should show.
/// </summary>
public sealed partial class DeviceConfiguratorViewModel : ObservableObject
{
    private DeviceConfiguratorFamily _confirmedFamily;
    private DeviceConfiguratorEntry _confirmedVariant;

    public DeviceConfiguratorViewModel(
        IEnumerable<DeviceConfiguratorEntry> entries,
        bool simplifiedMode = false)
    {
        SimplifiedMode = simplifiedMode;

        // Plugins with variant metadata group into one family per shared
        // DeviceFamilyId; every other plugin forms its own single family
        foreach (var familyGroup in entries.GroupBy(
                     entry => entry.Variant?.DeviceFamilyId ?? $"plugin:{entry.PluginId}"))
        {
            // The highest-priority variant leads the family
            var variants = familyGroup
                .OrderByDescending(entry => entry.Variant?.VariantPriority ?? 0)
                .ThenBy(entry => entry.PluginName)
                .ToList();

            var familyName = variants
                .Select(entry => entry.Variant?.DeviceFamilyName)
                .FirstOrDefault(name => !string.IsNullOrEmpty(name))
                               ?? variants[0].PluginName;

            Families.Add(new DeviceConfiguratorFamily(familyGroup.Key, familyName, variants));
        }
    }

    public ObservableCollection<DeviceConfiguratorFamily> Families { get; } = [];

    /// <summary> Raised after a valid selection was confirmed </summary>
    public event EventHandler<DeviceConfiguratorResult> SelectionConfirmed;

    /// <summary> Raised when the embedded Tracking Relay setup control commits a connection </summary>
    public event EventHandler<RelayConnectionCommittedEventArgs> RelayConnectionCommitted;

    public void NotifyRelayConnectionCommitted(RelayConnectionCommittedEventArgs args)
    {
        if (args is null) return;
        RelayConnectionCommitted?.Invoke(this, args);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(ShowVariantColumn), nameof(ShowFamilyOverview), nameof(ShowVariantDetails),
        nameof(HasHiddenVariants), nameof(CanConfirm))]
    public partial bool SimplifiedMode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(ShowVariantColumn), nameof(ShowFamilyOverview), nameof(ShowVariantDetails),
        nameof(HasHiddenVariants), nameof(CanConfirm))]
    public partial bool ShowAdvancedVariants { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(ShowSelectors), nameof(ShowBreadcrumb), nameof(ShowVariantColumn),
        nameof(ShowEmptyState), nameof(ShowFamilyOverview), nameof(ShowVariantDetails),
        nameof(HasHiddenVariants), nameof(CanConfirm))]
    public partial DeviceConfiguratorFamily SelectedFamily { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(ShowVariantColumn), nameof(ShowFamilyOverview), nameof(ShowVariantDetails),
        nameof(CanConfirm), nameof(InfoDialog), nameof(HasWarning), nameof(WarningText),
        nameof(HasInstructions), nameof(InstructionBullets), nameof(InstructionsSummary),
        nameof(IsSelectedVariantSupported), nameof(IsSelectedVariantUnsupported),
        nameof(SelectedVariantUnsupportedText), nameof(IsRelayReceiverSelected))]
    public partial DeviceConfiguratorEntry SelectedVariant { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(ShowSelectors), nameof(ShowBreadcrumb), nameof(ShowVariantColumn),
        nameof(ShowEmptyState), nameof(ShowFamilyOverview), nameof(ShowVariantDetails),
        nameof(HasHiddenVariants), nameof(CanConfirm))]
    public partial bool IsSelectionConfirmed { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Breadcrumb))]
    public partial DeviceConfiguratorResult ConfirmedSelection { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AllowInteraction), nameof(CanConfirm))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError), nameof(CanConfirm))]
    public partial string ErrorText { get; set; } = string.Empty;

    /// <summary> The selector columns stay visible until a choice is confirmed </summary>
    public bool ShowSelectors => !IsSelectionConfirmed;

    /// <summary> The confirmed path replaces the selectors with a breadcrumb </summary>
    public bool ShowBreadcrumb => IsSelectionConfirmed;

    /// <summary> Multi-variant families open the cascading variant column unless simplified mode hides it </summary>
    public bool ShowVariantColumn =>
        !IsSelectionConfirmed &&
        SelectedFamily is { HasMultipleVariants: true } &&
        (!SimplifiedMode || ShowAdvancedVariants);

    /// <summary> True when simplified mode auto-picked a variant and hid alternative variants </summary>
    public bool HasHiddenVariants =>
        SimplifiedMode && !ShowAdvancedVariants && SelectedFamily is { HasMultipleVariants: true };

    public bool ShowEmptyState =>
        !IsSelectionConfirmed && SelectedFamily is null;

    /// <summary> Family chosen, variant still required ("Which one should I choose?") </summary>
    public bool ShowFamilyOverview =>
        !IsSelectionConfirmed && SelectedFamily is not null && SelectedVariant is null;

    public bool ShowVariantDetails =>
        !IsSelectionConfirmed && SelectedVariant is not null;

    public bool AllowInteraction => !IsBusy;
    public bool HasError => !string.IsNullOrEmpty(ErrorText);

    /// <summary> True when the built-in Tracking Relay receiver is selected </summary>
    public bool IsRelayReceiverSelected =>
        string.Equals(SelectedVariant?.PluginId, RelayReceiverProvider.PluginGuid, StringComparison.OrdinalIgnoreCase);

    /// <summary> Confirm needs a complete, valid, supported selection </summary>
    public bool CanConfirm =>
        SelectedVariant is { IsSupported: true } &&
        !IsRelayReceiverSelected &&
        !IsSelectionConfirmed && !IsBusy && !HasError;

    public bool IsSelectedVariantSupported => SelectedVariant?.IsSupported ?? false;
    public bool IsSelectedVariantUnsupported => SelectedVariant is { IsSupported: false };

    /// <summary>
    ///     Explanation of why the selected variant can't be confirmed: the
    ///     concrete unmet condition, or the generic card as a fallback.
    /// </summary>
    public string SelectedVariantUnsupportedText => SelectedVariant?.UnsupportedReason switch
    {
        DeviceUnsupportedReason.AlreadyConfigured => Translator.Get.String(
            "/DeviceConfigurator/Unsupported/AlreadyConfigured"),
        DeviceUnsupportedReason.NotDiscovered => Translator.Get.String(
            "/DeviceConfigurator/Unsupported/NotDiscovered"),
        DeviceUnsupportedReason.MissingDependencies => Translator.Get.String(
            "/DeviceConfigurator/Unsupported/Dependencies"),
        _ => Translator.Get.String("/DeviceConfigurator/Unsupported"),
    };

    /// <summary> Compact read-only path of the confirmed choice </summary>
    public string Breadcrumb => ConfirmedSelection is null
        ? string.Empty
        : ConfirmedSelection.Family.HasMultipleVariants
            ? $"{ConfirmedSelection.Family.FamilyName} > {ConfirmedSelection.Entry.DisplayName}"
            : ConfirmedSelection.Family.FamilyName;

    public SetupInfoDialogData InfoDialog => SelectedVariant?.CoreSetupData?.InfoDialog;

    /// <summary> Warning of the selected variant, resolved from its plugin or app string resources </summary>
    public bool HasWarning => InfoDialog?.WarningKey is not null;

    public string WarningText => InfoDialog?.WarningKey is null
        ? string.Empty
        : ResolveInfoString(InfoDialog.WarningKey);

    /// <summary> Setup instructions of the selected variant, resolved from its plugin or app string resources </summary>
    public bool HasInstructions => InfoDialog?.BulletKeys is { Count: > 0 };

    public IReadOnlyList<string> InstructionBullets =>
        InfoDialog?.BulletKeys?.Select(ResolveInfoString).ToList() ?? [];

    /// <summary> Inline arrow-joined summary of the setup instructions </summary>
    public string InstructionsSummary =>
        InstructionBullets.Count == 0 ? string.Empty : string.Join(" → ", InstructionBullets);

    private string ResolveInfoString(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return string.Empty;

        var guid = SelectedVariant?.PluginId;
        if (!string.IsNullOrEmpty(guid))
        {
            var pluginText = Interfacing.Plugins.RequestLocalizedString(key, guid);
            if (!string.IsNullOrEmpty(pluginText) && pluginText != key)
                return pluginText;

            var setupGuid = guid.EndsWith(":SETUP", StringComparison.Ordinal) ? guid : $"{guid}:SETUP";
            if (!string.Equals(setupGuid, guid, StringComparison.Ordinal))
            {
                var setupText = Interfacing.Plugins.RequestLocalizedString(key, setupGuid);
                if (!string.IsNullOrEmpty(setupText) && setupText != key)
                    return setupText;
            }
        }

        return Translator.Get.String(key);
    }

    /// <summary>
    ///     Choose a device family. Families without variants carry the
    ///     device choice themselves and skip the variant column; in
    ///     <see cref="SimplifiedMode" /> (when <see cref="ShowAdvancedVariants" />
    ///     is false), multi-variant families auto-select their highest-priority
    ///     OS-supported variant so beginners don't have to guess between variants.
    /// </summary>
    public void SelectFamily(DeviceConfiguratorFamily family)
    {
        if (IsSelectionConfirmed || family == SelectedFamily) return;

        SelectedFamily = family;
        if (family is null)
        {
            SelectedVariant = null;
        }
        else if (!family.HasMultipleVariants)
        {
            SelectedVariant = family.DefaultVariant;
        }
        else if (SimplifiedMode && !ShowAdvancedVariants)
        {
            SelectedVariant = PickPreferredVariant(family);
        }
        else
        {
            SelectedVariant = null;
        }
    }

    partial void OnSimplifiedModeChanged(bool value)
    {
        if (value && !ShowAdvancedVariants && !IsSelectionConfirmed &&
            SelectedFamily is { HasMultipleVariants: true } && SelectedVariant is null)
        {
            SelectedVariant = PickPreferredVariant(SelectedFamily);
        }
    }

    private static DeviceConfiguratorEntry PickPreferredVariant(DeviceConfiguratorFamily family)
    {
        if (family is null || family.Variants.Count == 0) return null;

        // Variants are already sorted by VariantPriority descending.
        var supported = family.Variants.Where(v => v.IsSupported).ToList();
        if (supported.Count == 0) return family.DefaultVariant;

        var isWindows = OperatingSystem.IsWindows();
        var isLinux = OperatingSystem.IsLinux();

        var osMatched = supported.FirstOrDefault(v =>
        {
            if (v.Tags is null || v.Tags.Count == 0) return true;
            var hasWin = v.Tags.Any(t => t.Contains("Windows", StringComparison.OrdinalIgnoreCase));
            var hasLinux = v.Tags.Any(t => t.Contains("Linux", StringComparison.OrdinalIgnoreCase));
            if (isWindows && hasLinux && !hasWin) return false;
            if (isLinux && hasWin && !hasLinux) return false;
            return true;
        });

        return osMatched ?? supported[0];
    }

    /// <summary> Choose a variant of the selected family </summary>
    public void SelectVariant(DeviceConfiguratorEntry variant)
    {
        if (IsSelectionConfirmed || variant == SelectedVariant) return;
        if (variant is not null && SelectedFamily?.Variants.Contains(variant) != true) return;

        SelectedVariant = variant;
    }

    /// <summary>
    ///     Confirm the current choice: the selectors flatten into the
    ///     breadcrumb, and the result is handed to the host. The previous
    ///     choice is remembered for <see cref="ChangeSelection" />.
    /// </summary>
    public DeviceConfiguratorResult ConfirmSelection()
    {
        if (!CanConfirm) return null;

        _confirmedFamily = SelectedFamily;
        _confirmedVariant = SelectedVariant;

        ConfirmedSelection = new DeviceConfiguratorResult(SelectedVariant, SelectedFamily);
        IsSelectionConfirmed = true;
        SelectionConfirmed?.Invoke(this, ConfirmedSelection);
        return ConfirmedSelection;
    }

    /// <summary>
    ///     Restore the selectors with the previous choice intact; the
    ///     confirmed selection is dropped until it is confirmed again.
    /// </summary>
    public void ChangeSelection()
    {
        if (!IsSelectionConfirmed || _confirmedFamily is null) return;

        IsSelectionConfirmed = false;
        SelectedFamily = _confirmedFamily;
        SelectedVariant = _confirmedVariant;
    }

    /// <summary> Drop everything and return to the initial empty state </summary>
    public void ResetSelection()
    {
        IsSelectionConfirmed = false;
        ShowAdvancedVariants = false;
        ConfirmedSelection = null;
        SelectedFamily = null;
        SelectedVariant = null;
        _confirmedFamily = null;
        _confirmedVariant = null;
        ErrorText = string.Empty;
        IsBusy = false;
    }
}
