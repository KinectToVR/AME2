using System.Collections.ObjectModel;
using System.ComponentModel;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Controls.Relay;
using Amethyst.Services.Relay;
using Amethyst.Utils;
using Amethyst.ViewModels;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Amethyst.Installer.ViewModels;

/// <summary>
///     One tracking device added during Step 2 of the guided setup.
///     Lives independently of the modal configurator so navigating Back/Next
///     never loses added devices.
/// </summary>
public sealed class GuidedSetupSelectedDevice
{
    public GuidedSetupSelectedDevice(
        DeviceConfiguratorResult selection,
        SetupPlugin plugin,
        string displayName,
        string instanceId = null)
    {
        Selection = selection;
        Plugin = plugin;
        DisplayName = displayName;
        InstanceId = string.IsNullOrWhiteSpace(instanceId) ? selection.PluginId : instanceId;
    }

    public DeviceConfiguratorResult Selection { get; }
    public SetupPlugin Plugin { get; }

    public string PluginId => Selection.PluginId;
    public string InstanceId { get; }
    public string InstanceKey => $"{PluginId}::{InstanceId}";
    public string DeviceFamilyId => Selection.DeviceFamilyId;
    public string VariantId => Selection.VariantId;

    /// <summary> Unique display name for this device in the setup session </summary>
    public string DisplayName { get; }

    /// <summary> Variant name when the family has multiple variants </summary>
    public string VariantName => Selection.Family.HasMultipleVariants
        ? Selection.Entry.DisplayName
        : string.Empty;

    public bool HasVariantName => !string.IsNullOrEmpty(VariantName);

    public string Publisher => Selection.Entry.Publisher;
    public bool HasPublisher => !string.IsNullOrEmpty(Publisher);

    public IReadOnlyList<string> Tags => Selection.Entry.Tags;
    public bool HasTags => Selection.Entry.HasTags;

    /// <summary> Fresh setup icon control from plugin setup data </summary>
    public Avalonia.Controls.Control Icon => Selection.Entry.Icon;

    public bool HasIcon => Selection.Entry.CoreSetupData?.PluginIcon is Avalonia.Controls.Control;

    public bool HasMissingDependencies =>
        Plugin?.DependencyInstaller?.Dependencies
            .Any(d => d is { IsMandatory: true, IsInstalled: false }) ?? false;

    public string DependencyStatusText
    {
        get
        {
            if (Plugin?.DependencyInstaller is null)
                return Translator.Get.String("/GuidedSetup/Device/StatusReady");

            return HasMissingDependencies
                ? Translator.Get.String("/GuidedSetup/Device/StatusDependenciesRequired")
                : Translator.Get.String("/GuidedSetup/Device/StatusDependenciesInstalled");
        }
    }

    public string Breadcrumb => Selection.Family.HasMultipleVariants
        ? $"{Selection.Family.FamilyName} > {Selection.Entry.DisplayName}"
        : Selection.Family.FamilyName;
}

/// <summary>
///     Shared binding contract for modal EULA, installation progress, and
///     recoverable error UI reused by both Device and Service setup steps.
/// </summary>
public interface IDependencyInstallHost
{
    bool IsEulaPending { get; }
    string EulaTitle { get; }
    string EulaText { get; }
    IRelayCommand DeclineEulaCommand { get; }
    IAsyncRelayCommand AcceptEulaCommand { get; }
    bool HasProgress { get; }
    string ProgressText { get; }
    double? ProgressFraction { get; }
    bool ProgressIsIndeterminate { get; }
    bool HasModalError { get; }
    string ModalErrorText { get; }
    IAsyncRelayCommand RetryInstallCommand { get; }
}

/// <summary>
///     Step 2 of the guided setup: true multi-device management.
///     Maintains <see cref="SelectedDevices" /> independently of the modal
///     <see cref="DeviceConfiguratorViewModel" /> (hosted in a LargeDialog
///     with <see cref="DeviceConfiguratorViewModel.SimplifiedMode" /> enabled),
///     handling EULA gates and dependency installs cleanly inside the modal.
/// </summary>
public sealed partial class GuidedSetupDeviceStepViewModel : GuidedSetupStepViewModel, IDependencyInstallHost
{
    private readonly IReadOnlyList<SetupPlugin> _plugins;
    private readonly Dictionary<string, SetupPlugin> _pluginsById = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource _installCts;
    private DeviceConfiguratorResult _pendingResult;
    private bool _eulaAccepted;

    public GuidedSetupDeviceStepViewModel(
        IReadOnlyList<SetupPlugin> plugins,
        string initialDevicePluginId)
        : base(GuidedSetupStepKind.Device, "/GuidedSetup/Steps/Device")
    {
        _plugins = plugins ?? [];
        foreach (var plugin in _plugins)
            _pluginsById[PluginGuidOf(plugin)] = plugin;

        // Re-run preselection: populate SelectedDevices with the existing base device
        if (!string.IsNullOrEmpty(initialDevicePluginId))
        {
            var bootstrapConfigurator = new DeviceConfiguratorViewModel(BuildEntries(), simplifiedMode: true);
            foreach (var family in bootstrapConfigurator.Families)
            {
                var match = family.Variants.FirstOrDefault(v =>
                    string.Equals(v.PluginId, initialDevicePluginId, StringComparison.OrdinalIgnoreCase));
                if (match is null) continue;

                AddSelectedDeviceInternal(new DeviceConfiguratorResult(match, family));
                break;
            }
        }
    }

    /// <summary> All devices added to this setup session (supports 1..N devices for mixing) </summary>
    public ObservableCollection<GuidedSetupSelectedDevice> SelectedDevices { get; } = [];

    public bool HasSelectedDevices => SelectedDevices.Count > 0;
    public bool IsEmpty => SelectedDevices.Count == 0;

    /// <summary>
    ///     Active modal configurator when the user clicks "+ Add device",
    ///     null while the LargeDialog is closed.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsModalOpen), nameof(CanConfirmModal), nameof(CanProceed))]
    public partial DeviceConfiguratorViewModel ActiveConfigurator { get; private set; }

    public bool IsModalOpen => ActiveConfigurator is not null;

    public bool CanConfirmModal =>
        ActiveConfigurator is { CanConfirm: true } &&
        !IsInstallingDependencies &&
        !IsEulaPending;

    /// <summary> The primary confirmed selection, null until at least one device is added </summary>
    public DeviceConfiguratorResult ConfirmedSelection => SelectedDevices.FirstOrDefault()?.Selection;

    /// <summary> The primary confirmed setup plugin, null until at least one device is added </summary>
    public SetupPlugin ConfirmedPlugin => SelectedDevices.FirstOrDefault()?.Plugin;

    /// <summary> Plugin GUID of the primary confirmed device ('' until added) </summary>
    public string ConfirmedPluginId => SelectedDevices.FirstOrDefault()?.PluginId ?? string.Empty;

    public override bool CanProceed => HasSelectedDevices && !IsModalOpen && !IsBusy;

    // --- Modal dependency installation & EULA state ---

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConfirmModal))]
    public partial bool IsEulaPending { get; set; }

    [ObservableProperty]
    public partial string EulaTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string EulaText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProgress), nameof(CanConfirmModal))]
    public partial bool IsInstallingDependencies { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProgress))]
    public partial string ProgressText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProgress))]
    public partial double? ProgressFraction { get; set; }

    [ObservableProperty]
    public partial bool ProgressIsIndeterminate { get; set; }

    public bool HasProgress => IsInstallingDependencies || ProgressFraction is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasModalError))]
    public partial string ModalErrorText { get; set; } = string.Empty;

    public bool HasModalError => !string.IsNullOrEmpty(ModalErrorText);

    /// <summary> Open the LargeDialog device configurator in SimplifiedMode </summary>
    [RelayCommand]
    public void OpenAddDeviceModal()
    {
        if (IsModalOpen) return;

        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        ResetModalWorkflowState();

        var configurator = new DeviceConfiguratorViewModel(BuildEntries(), simplifiedMode: true);
        configurator.PropertyChanged += ActiveConfiguratorOnPropertyChanged;
        ActiveConfigurator = configurator;
    }

    /// <summary> Close the LargeDialog device configurator without adding a device </summary>
    [RelayCommand]
    public void CancelAddDeviceModal()
    {
        if (!IsModalOpen) return;

        _installCts?.Cancel();
        _installCts?.Dispose();
        _installCts = null;

        if (ActiveConfigurator is not null)
            ActiveConfigurator.PropertyChanged -= ActiveConfiguratorOnPropertyChanged;

        ResetModalWorkflowState();
        ActiveConfigurator = null;
    }

    /// <summary>
    ///     Confirm the highlighted device in the modal configurator:
    ///     runs any required EULA / dependency installation cleanly, adds the
    ///     device to <see cref="SelectedDevices" />, and closes the modal.
    /// </summary>
    [RelayCommand]
    public async Task ConfirmAddDeviceAsync()
    {
        if (ActiveConfigurator is null || !CanConfirmModal) return;

        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        var result = ActiveConfigurator.ConfirmSelection();
        if (result is null) return;

        _pendingResult = result;
        _eulaAccepted = false;
        ModalErrorText = string.Empty;

        await RunDependencyInstallAndAddAsync(result);
    }

    /// <summary> Accept the pending EULA inside the modal and continue installing </summary>
    [RelayCommand]
    public async Task AcceptEulaAsync()
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        if (!IsEulaPending || _pendingResult is null) return;

        _eulaAccepted = true;
        IsEulaPending = false;
        await RunDependencyInstallAndAddAsync(_pendingResult);
    }

    /// <summary> Decline the pending EULA and return to the device picker inside the modal </summary>
    [RelayCommand]
    public void DeclineEula()
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        IsEulaPending = false;
        EulaTitle = string.Empty;
        EulaText = string.Empty;
        ModalErrorText = string.Empty;
        _pendingResult = null;
        ActiveConfigurator?.ChangeSelection();
    }

    /// <summary> Retry a failed dependency install inside the modal </summary>
    [RelayCommand]
    public async Task RetryInstallAsync()
    {
        if (_pendingResult is null || IsInstallingDependencies) return;

        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        ModalErrorText = string.Empty;
        await RunDependencyInstallAndAddAsync(_pendingResult);
    }

    /// <summary> Remove an already-added device from this profile setup </summary>
    [RelayCommand]
    public void RemoveSelectedDevice(GuidedSetupSelectedDevice item)
    {
        if (item is null) return;

        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        SelectedDevices.Remove(item);
        NotifySelectedDevicesChanged();
    }

    /// <summary>
    ///     Commit a Tracking Relay receiver connection configured inside the Add Device modal:
    ///     persists the <see cref="RelayConnectionRecord" /> to <see cref="AppData.Settings" />,
    ///     adds selected device card(s) to <see cref="SelectedDevices" />, and closes the modal.
    /// </summary>
    public void CompleteRelayConnectionAdd(RelayConnectionCommittedEventArgs args)
    {
        if (args?.Connection is null) return;

        var connections = AppData.Settings.RelayConnections;
        if (!connections.Any(c => string.Equals(
                c.ConnectionId, args.Connection.ConnectionId, StringComparison.OrdinalIgnoreCase)))
        {
            connections.Add(args.Connection);
        }

        AppData.Settings.SaveSettings();

        var entry = ActiveConfigurator?.SelectedVariant is { } selected &&
                    string.Equals(selected.PluginId, RelayReceiverProvider.PluginGuid, StringComparison.OrdinalIgnoreCase)
            ? selected
            : BuildRelayEntry();
        var family = ActiveConfigurator?.SelectedFamily is { } selectedFamily &&
                     selectedFamily.Variants.Any(v =>
                         string.Equals(v.PluginId, RelayReceiverProvider.PluginGuid, StringComparison.OrdinalIgnoreCase))
            ? selectedFamily
            : new DeviceConfiguratorFamily($"plugin:{RelayReceiverProvider.PluginGuid}", "Tracking Relay", [entry]);
        var selection = new DeviceConfiguratorResult(entry, family);

        var hostLabel = !string.IsNullOrWhiteSpace(args.Connection.DisplayName)
            ? args.Connection.DisplayName
            : $"{args.Connection.Host}:{args.Connection.Port}";

        if (args.Devices is { Count: > 0 })
        {
            foreach (var remote in args.Devices)
            {
                if (remote is null) continue;
                var instanceId = remote.Serial;
                if (SelectedDevices.Any(d =>
                        string.Equals(d.PluginId, RelayReceiverProvider.PluginGuid, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(d.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase)))
                    continue;

                var cardName = remote.IsPendingPlaceholder
                    ? $"Tracking Relay ({hostLabel})"
                    : $"{remote.DisplayName} ({hostLabel})";
                SelectedDevices.Add(new GuidedSetupSelectedDevice(selection, null, cardName, instanceId));
            }
        }
        else
        {
            var instanceId = $"pending::{args.Connection.ConnectionId}";
            if (!SelectedDevices.Any(d =>
                    string.Equals(d.PluginId, RelayReceiverProvider.PluginGuid, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(d.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase)))
            {
                SelectedDevices.Add(new GuidedSetupSelectedDevice(
                    selection, null, $"Tracking Relay ({hostLabel})", instanceId));
            }
        }

        ErrorText = string.Empty;
        NotifySelectedDevicesChanged();
        CancelAddDeviceModal();
    }

    private async Task RunDependencyInstallAndAddAsync(DeviceConfiguratorResult result)
    {
        var plugin = _pluginsById.GetValueOrDefault(result.PluginId);
        var missing = plugin?.DependencyInstaller?.Dependencies
            .Where(dependency => dependency is { IsMandatory: true, IsInstalled: false })
            .ToList() ?? [];

        if (missing.Count > 0)
        {
            if (!_eulaAccepted &&
                missing.FirstOrDefault(x => !string.IsNullOrEmpty(x.InstallerEula)) is { } eulaDependency)
            {
                EulaTitle = eulaDependency.Name;
                EulaText = eulaDependency.InstallerEula;
                IsEulaPending = true;
                return;
            }

            _installCts?.Cancel();
            _installCts?.Dispose();
            _installCts = new CancellationTokenSource();
            var ct = _installCts.Token;

            IsInstallingDependencies = true;
            if (ActiveConfigurator is not null) ActiveConfigurator.IsBusy = true;

            try
            {
                foreach (var dependency in missing)
                {
                    ProgressText = Translator.Get.String("/GuidedSetup/Device/Installing")
                        .Format(dependency.Name);
                    ProgressFraction = 0.0;

                    var progress = new Progress<InstallationProgress>(installationProgress =>
                    {
                        ProgressIsIndeterminate = installationProgress.IsIndeterminate;
                        ProgressFraction = installationProgress.OverallProgress;
                        ProgressText = installationProgress.StageTitle;
                    });

                    var success = await dependency.Install(progress, ct);
                    if (!success)
                    {
                        ModalErrorText = Translator.Get.String("/GuidedSetup/Device/InstallFailed")
                            .Format(dependency.Name);
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Logger.Error(ex);
                ModalErrorText = ex.Message;
                return;
            }
            finally
            {
                IsInstallingDependencies = false;
                ProgressIsIndeterminate = false;
                ProgressFraction = null;
                ProgressText = string.Empty;
                if (ActiveConfigurator is not null) ActiveConfigurator.IsBusy = false;
            }
        }

        // All dependencies satisfied (or none required): add device and close modal
        AddSelectedDeviceInternal(result);
        CancelAddDeviceModal();
    }

    private void AddSelectedDeviceInternal(DeviceConfiguratorResult result)
    {
        var plugin = _pluginsById.GetValueOrDefault(result.PluginId);
        var supportsMultiple = plugin?.SupportsMultipleDevices ?? false;

        if (!supportsMultiple && SelectedDevices.Any(d =>
                string.Equals(d.PluginId, result.PluginId, StringComparison.OrdinalIgnoreCase)))
            return;

        var displayName = BuildUniqueDisplayName(result);
        var instanceId = BuildUniqueInstanceId(result.PluginId, supportsMultiple);
        SelectedDevices.Add(new GuidedSetupSelectedDevice(result, plugin, displayName, instanceId));
        ErrorText = string.Empty;
        NotifySelectedDevicesChanged();
    }

    private string BuildUniqueInstanceId(string pluginId, bool supportsMultiple)
    {
        if (!supportsMultiple || !SelectedDevices.Any(d =>
                string.Equals(d.PluginId, pluginId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(d.InstanceId, pluginId, StringComparison.OrdinalIgnoreCase)))
            return pluginId;

        var index = 1;
        while (SelectedDevices.Any(d =>
                   string.Equals(d.PluginId, pluginId, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(d.InstanceId, $"{pluginId}#{index}", StringComparison.OrdinalIgnoreCase)))
            index++;

        return $"{pluginId}#{index}";
    }

    private string BuildUniqueDisplayName(DeviceConfiguratorResult result)
    {
        var baseName = result.Family.FamilyName;
        if (!SelectedDevices.Any(d =>
                string.Equals(d.DisplayName, baseName, StringComparison.OrdinalIgnoreCase)))
            return baseName;

        if (result.Family.HasMultipleVariants &&
            !string.Equals(result.Entry.DisplayName, baseName, StringComparison.OrdinalIgnoreCase))
        {
            var withVariant = $"{baseName} ({result.Entry.DisplayName})";
            if (!SelectedDevices.Any(d =>
                    string.Equals(d.DisplayName, withVariant, StringComparison.OrdinalIgnoreCase)))
                return withVariant;
        }

        var suffix = 1;
        while (SelectedDevices.Any(d =>
                   string.Equals(d.DisplayName, $"{baseName} ({suffix})", StringComparison.OrdinalIgnoreCase)))
            suffix++;

        return $"{baseName} ({suffix})";
    }

    private void NotifySelectedDevicesChanged()
    {
        OnPropertyChanged(nameof(HasSelectedDevices));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CanProceed));
        OnPropertyChanged(nameof(ConfirmedSelection));
        OnPropertyChanged(nameof(ConfirmedPlugin));
        OnPropertyChanged(nameof(ConfirmedPluginId));
    }

    private void ResetModalWorkflowState()
    {
        _pendingResult = null;
        _eulaAccepted = false;
        IsEulaPending = false;
        EulaTitle = string.Empty;
        EulaText = string.Empty;
        IsInstallingDependencies = false;
        ProgressIsIndeterminate = false;
        ProgressFraction = null;
        ProgressText = string.Empty;
        ModalErrorText = string.Empty;
    }

    private void ActiveConfiguratorOnPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DeviceConfiguratorViewModel.CanConfirm)
            or nameof(DeviceConfiguratorViewModel.IsSelectionConfirmed)
            or nameof(DeviceConfiguratorViewModel.IsBusy))
        {
            if (ActiveConfigurator is { IsSelectionConfirmed: false })
            {
                // User clicked "Change selection" in the breadcrumb header
                IsEulaPending = false;
                ModalErrorText = string.Empty;
                _pendingResult = null;
            }

            OnPropertyChanged(nameof(CanConfirmModal));
        }
    }

    private List<DeviceConfiguratorEntry> BuildEntries()
    {
        var addedIds = SelectedDevices
            .Select(d => d.PluginId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var entries = new List<DeviceConfiguratorEntry>(_plugins.Count);
        foreach (var plugin in _plugins)
        {
            var pluginId = PluginGuidOf(plugin);
            var alreadyAdded = !plugin.SupportsMultipleDevices && addedIds.Contains(pluginId);
            var isLimited = plugin.IsLimited;

            var unsupportedReason = alreadyAdded
                ? DeviceUnsupportedReason.AlreadyConfigured
                : isLimited
                    ? DeviceUnsupportedReason.MissingDependencies
                    : DeviceUnsupportedReason.None;

            entries.Add(new DeviceConfiguratorEntry(
                pluginId,
                plugin.Name,
                plugin.Publisher ?? string.Empty,
                string.Empty,
                plugin.Website ?? string.Empty,
                plugin.DependencyLink ?? string.Empty,
                plugin.DependencySource ?? string.Empty,
                plugin.DependencyInstaller is not null,
                IsSupported: !alreadyAdded && !isLimited,
                CoreSetupData: plugin.CoreSetupData,
                UnsupportedReason: unsupportedReason));
        }

        // Built-in Tracking Relay (Receiver) entry
        if (!entries.Any(e => string.Equals(e.PluginId, RelayReceiverProvider.PluginGuid, StringComparison.OrdinalIgnoreCase)))
            entries.Add(BuildRelayEntry());

        return entries;
    }

    private static DeviceConfiguratorEntry BuildRelayEntry() =>
        new(
            RelayReceiverProvider.PluginGuid,
            "Tracking Relay",
            Publisher: "K2VR Team",
            Version: "2.0.0.0",
            Website: "https://k2vr.tech",
            HasDependencyInstaller: false,
            IsSupported: true,
            CoreSetupData: new RelayCoreSetupData(),
            UnsupportedReason: DeviceUnsupportedReason.None);

    private static string PluginGuidOf(SetupPlugin plugin) =>
        plugin.Guid.Replace(":SETUP", string.Empty);
}
