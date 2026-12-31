using System.Collections.ObjectModel;
using Amethyst.Contract;
using Amethyst.Utils;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Amethyst.Installer.ViewModels;

/// <summary>
///     One selectable service endpoint card of the setup's service step.
///     Selecting a card with setup info opens its
///     <see cref="SetupInfoDialogData" /> with a Cancel / Ok gate.
/// </summary>
public sealed partial class GuidedSetupServiceCardViewModel : ObservableObject
{
    public GuidedSetupServiceCardViewModel(SetupPlugin plugin)
    {
        Plugin = plugin;
        PluginId = plugin.Guid.Replace(":SETUP", string.Empty);
        Name = plugin.Name;
        Publisher = plugin.Publisher ?? string.Empty;
        Website = plugin.Website ?? string.Empty;
        InfoDialog = plugin.CoreSetupData?.InfoDialog;
    }

    public SetupPlugin Plugin { get; }

    /// <summary> The service endpoint plugin's real GUID </summary>
    public string PluginId { get; }

    public string Name { get; }

    public string Publisher { get; }

    public string Website { get; }

    public Control Icon => Plugin.CoreSetupData?.PluginIcon as Control;

    public SetupInfoDialogData InfoDialog { get; }

    public bool HasPublisher => !string.IsNullOrEmpty(Publisher);

    public bool HasIcon => Plugin.CoreSetupData?.PluginIcon is Control;

    public bool HasInfoDialog => InfoDialog is not null;

    /// <summary> Short description shown on the service card </summary>
    public string Description
    {
        get
        {
            if (InfoDialog is not null && !string.IsNullOrEmpty(InfoDialog.BodyKey))
            {
                var body = Plugin.ResolveString(InfoDialog.BodyKey);
                if (!string.IsNullOrWhiteSpace(body) && !body.StartsWith('/'))
                    return body;
            }

            return Publisher;
        }
    }

    public bool HasDescription => !string.IsNullOrEmpty(Description);

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary> Resolved title of the card's info dialog </summary>
    public string DialogTitle => InfoDialog is null
        ? string.Empty
        : Plugin.ResolveString(InfoDialog.TitleKey);

    /// <summary> Resolved body of the card's info dialog </summary>
    public string DialogBody => InfoDialog is null
        ? string.Empty
        : Plugin.ResolveString(InfoDialog.BodyKey);

    /// <summary> Resolved instruction bullets of the card's info dialog </summary>
    public IReadOnlyList<string> DialogBullets =>
        InfoDialog?.BulletKeys.Select(key => Plugin.ResolveString(key)).ToList() ?? [];

    public bool HasDialogBullets => DialogBullets.Count > 0;

    /// <summary> Resolved warning of the card's info dialog </summary>
    public string DialogWarning => InfoDialog?.WarningKey is null
        ? string.Empty
        : Plugin.ResolveString(InfoDialog.WarningKey);

    public bool HasDialogWarning => InfoDialog?.WarningKey is not null;

    public bool HasPendingMandatoryDependencies =>
        Plugin.DependencyInstaller?.Dependencies
            .Any(dependency => dependency is { IsMandatory: true, IsInstalled: false }) ?? false;

    public void RefreshLocalization() => OnPropertyChanged(string.Empty);
}

/// <summary>
///     Step 3 of the guided setup: single-select service endpoint cards.
///     Selecting a card with <see cref="SetupInfoDialogData" /> opens a
///     Cancel / Ok confirmation; only the explicit Ok selects the service.
/// </summary>
public sealed partial class GuidedSetupServiceStepViewModel : GuidedSetupStepViewModel, IDependencyInstallHost
{
    public GuidedSetupServiceStepViewModel(
        IReadOnlyList<SetupPlugin> services, string initialServicePluginId)
        : base(GuidedSetupStepKind.Service, "/GuidedSetup/Steps/Service")
    {
        Services =
        [
            .. services
                .Select(service => new GuidedSetupServiceCardViewModel(service))
                .OrderBy(card => card.Name)
        ];

        // Re-run preselection: the current service is already configured
        if (!string.IsNullOrEmpty(initialServicePluginId) &&
            Services.FirstOrDefault(card =>
                string.Equals(card.PluginId, initialServicePluginId, StringComparison.OrdinalIgnoreCase)) is { } initial)
            ApplySelection(initial);
    }

    private CancellationTokenSource _installCts;
    private bool _eulaAccepted;

    public ObservableCollection<GuidedSetupServiceCardViewModel> Services { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanProceed))]
    public partial GuidedSetupServiceCardViewModel SelectedService { get; private set; }

    /// <summary> The service card whose confirmation dialog or installer overlay is open </summary>
    [ObservableProperty]
    public partial GuidedSetupServiceCardViewModel PendingService { get; set; }

    /// <summary> Whether the info dialog overlay is shown </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOverlayOpen), nameof(IsInfoDialogContentVisible))]
    public partial bool IsInfoDialogOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOverlayOpen), nameof(IsInfoDialogContentVisible), nameof(CanProceed))]
    public partial bool IsEulaPending { get; set; }

    [ObservableProperty]
    public partial string EulaTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string EulaText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsOverlayOpen), nameof(IsInfoDialogContentVisible),
        nameof(CanProceed), nameof(HasProgress))]
    public partial bool IsInstallingDependencies { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProgress))]
    public partial double? ProgressFraction { get; set; }

    [ObservableProperty]
    public partial bool ProgressIsIndeterminate { get; set; }

    [ObservableProperty]
    public partial string ProgressText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(HasInstallError), nameof(HasModalError), nameof(ModalErrorText),
        nameof(IsOverlayOpen), nameof(IsInfoDialogContentVisible))]
    public partial string InstallErrorText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsSetupCommitted { get; private set; }

    /// <summary> Raised when mandatory service dependencies finish installing </summary>
    public event EventHandler SetupCommitted;

    public bool HasProgress => IsInstallingDependencies;

    public bool HasInstallError => !string.IsNullOrEmpty(InstallErrorText);

    public bool HasModalError => HasInstallError;

    public string ModalErrorText => InstallErrorText;

    public bool IsOverlayOpen =>
        IsInfoDialogOpen || IsEulaPending || IsInstallingDependencies || HasInstallError;

    public bool IsInfoDialogContentVisible =>
        IsInfoDialogOpen && !IsEulaPending && !IsInstallingDependencies && !HasInstallError;

    public override bool CanProceed =>
        SelectedService is not null && !IsInstallingDependencies && !IsEulaPending;

    public override async Task<bool> OnProceedAsync(CancellationToken ct = default)
    {
        if (SelectedService is null) return false;
        if (!SelectedService.HasPendingMandatoryDependencies) return true;

        return await InstallDependenciesAndSelectAsync(SelectedService, ct);
    }

    /// <summary>
    ///     Select a service: cards with setup info open their dialog with a
    ///     Cancel / Ok gate; cards without info run any mandatory installer
    ///     and then select immediately.
    /// </summary>
    [RelayCommand]
    public async Task SelectServiceAsync(GuidedSetupServiceCardViewModel card)
    {
        if (IsBusy || IsInstallingDependencies || IsSetupCommitted || card is null) return;
        if (card == SelectedService && !card.HasPendingMandatoryDependencies) return;

        _eulaAccepted = false;
        IsEulaPending = false;
        EulaTitle = string.Empty;
        EulaText = string.Empty;
        InstallErrorText = string.Empty;

        if (card.InfoDialog is not null)
        {
            AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
            PendingService = card;
            IsInfoDialogOpen = true;
            return;
        }

        await InstallDependenciesAndSelectAsync(card);
    }

    /// <summary> Synchronous convenience wrapper for callers/tests without async installers </summary>
    public void SelectService(GuidedSetupServiceCardViewModel card) => _ = SelectServiceAsync(card);

    /// <summary> The dialog's Ok: run mandatory service dependencies (if any), then select </summary>
    [RelayCommand]
    public async Task ConfirmInfoDialogAsync()
    {
        if (!IsInfoDialogOpen || IsInstallingDependencies) return;

        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        var card = PendingService;
        if (card is null)
        {
            CloseInfoDialog();
            return;
        }

        await InstallDependenciesAndSelectAsync(card);
    }

    /// <summary> Synchronous convenience wrapper for callers/tests without async installers </summary>
    public void ConfirmInfoDialog() => _ = ConfirmInfoDialogAsync();

    /// <summary> Accept the service dependency EULA and proceed with installation </summary>
    [RelayCommand]
    public async Task AcceptEulaAsync()
    {
        if (!IsEulaPending || PendingService is null) return;

        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        _eulaAccepted = true;
        IsEulaPending = false;
        await InstallDependenciesAndSelectAsync(PendingService);
    }

    /// <summary> Decline the service dependency EULA and close the modal </summary>
    [RelayCommand]
    public void DeclineEula()
    {
        CancelInfoDialog();
    }

    /// <summary> Retry a failed service dependency installation </summary>
    [RelayCommand]
    public async Task RetryInstallAsync()
    {
        if (PendingService is null || IsInstallingDependencies) return;
        InstallErrorText = string.Empty;
        await InstallDependenciesAndSelectAsync(PendingService);
    }

    /// <summary> The dialog's Cancel: abort any in-flight install and close </summary>
    [RelayCommand]
    public void CancelInfoDialog()
    {
        _installCts?.Cancel();
        _installCts?.Dispose();
        _installCts = null;

        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
        CloseInfoDialog();
    }

    private async Task<bool> InstallDependenciesAndSelectAsync(
        GuidedSetupServiceCardViewModel card, CancellationToken externalCt = default)
    {
        var missing = card.Plugin.DependencyInstaller?.Dependencies
            .Where(dependency => dependency is { IsMandatory: true, IsInstalled: false })
            .ToList() ?? [];

        if (missing.Count == 0)
        {
            ApplySelection(card);
            IsSetupCommitted = true;
            CloseInfoDialog();
            SetupCommitted?.Invoke(this, EventArgs.Empty);
            return true;
        }

        if (!_eulaAccepted &&
            missing.FirstOrDefault(x => !string.IsNullOrEmpty(x.InstallerEula)) is { } eulaDependency)
        {
            PendingService = card;
            IsInfoDialogOpen = true;
            EulaTitle = eulaDependency.Name;
            EulaText = eulaDependency.InstallerEula;
            IsEulaPending = true;
            return false;
        }

        _installCts?.Cancel();
        _installCts?.Dispose();
        _installCts = externalCt.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(externalCt)
            : new CancellationTokenSource();
        var ct = _installCts.Token;

        PendingService = card;
        IsInfoDialogOpen = true;
        InstallErrorText = string.Empty;
        IsInstallingDependencies = true;
        IsBusy = true;

        try
        {
            foreach (var dependency in missing)
            {
                ProgressText = Translator.Get.String("/GuidedSetup/Device/Installing")
                    .Format(dependency.Name);
                ProgressFraction = 0.0;
                ProgressIsIndeterminate = false;

                var progress = new Progress<InstallationProgress>(installationProgress =>
                {
                    ProgressIsIndeterminate = installationProgress.IsIndeterminate;
                    ProgressFraction = installationProgress.OverallProgress;
                    ProgressText = installationProgress.StageTitle;
                });

                var success = await dependency.Install(progress, ct);
                if (!success)
                {
                    InstallErrorText = Translator.Get.String("/GuidedSetup/Device/InstallFailed")
                        .Format(dependency.Name);
                    return false;
                }
            }

            ApplySelection(card);
            IsSetupCommitted = true;
            CloseInfoDialog();
            SetupCommitted?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (OperationCanceledException)
        {
            // Cancelled by user
            return false;
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
            InstallErrorText = ex.Message;
            return false;
        }
        finally
        {
            IsInstallingDependencies = false;
            IsBusy = false;
            ProgressIsIndeterminate = false;
            ProgressFraction = null;
            ProgressText = string.Empty;
        }
    }

    private void CloseInfoDialog()
    {
        _eulaAccepted = false;
        IsInfoDialogOpen = false;
        IsEulaPending = false;
        EulaTitle = string.Empty;
        EulaText = string.Empty;
        IsInstallingDependencies = false;
        InstallErrorText = string.Empty;
        ProgressText = string.Empty;
        ProgressFraction = null;
        ProgressIsIndeterminate = false;
        PendingService = null;
    }

    private void ApplySelection(GuidedSetupServiceCardViewModel card)
    {
        foreach (var service in Services)
            service.IsSelected = service == card;

        SelectedService = card;
    }
}
