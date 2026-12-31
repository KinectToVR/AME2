using System.ComponentModel;
using System.Numerics;
using Amethyst.Classes;
using Amethyst.Controls;
using Amethyst.Controls.Relay;
using Amethyst.Models;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Amethyst.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Media.Animation;

namespace Amethyst.Pages;

/// <summary>
///     The Devices page: configured devices in the sidebar, per-device
///     details on the right, and modal LargeDialog hosts for 'Add device',
///     variant switching, presets, fusion, quick profiles, and setup wizards.
///     All state lives in the shared <see cref="DevicesPageViewModel" />.
/// </summary>
public sealed partial class Devices : UserControl
{
    private LargeDialog _profilesDialog;
    private LargeDialog _setupWizardDialog;
    private LargeDialog _configuratorDialog;
    private LargeDialog _presetDialog;
    private LargeDialog _fusionDialog;
    private Control _lastMorphSource;
    private int _knownDeviceCount;

    // Two-step Disconnect -> Remove (X) state machine
    private bool _isRemoveArmed;
    private string _armedDeviceKey;
    private DateTimeOffset _armedAtUtc;
    private DispatcherTimer _removeRevertTimer;

    internal TimeSpan RemoveDebounceDuration { get; set; } = TimeSpan.FromMilliseconds(500);
    internal TimeSpan RemoveRevertDuration { get; set; } = TimeSpan.FromSeconds(3);
    internal Func<DateTimeOffset> NowProvider { get; set; } = () => DateTimeOffset.UtcNow;
    internal Func<TrackingDevice, Task<bool>> ConfirmRemoveDeviceAsync { get; set; }
    internal bool IsRemoveArmed => _isRemoveArmed;
    internal int PrimaryDeviceTipShownCount { get; private set; }

    public Devices()
    {
        InitializeComponent();

        Logger.Info($"Constructing page: '{GetType().FullName}'...");

        // Shared state: survives page re-creation, refreshed by
        // DevicesPageViewModel.NotifyExternalChange() from other components
        DataContext = DevicesPageViewModel.Instance;
        DevicesPageViewModel.Instance.Rebuild();
        _knownDeviceCount = ViewModel.FlatRows.Count;
        SyncSelectedSettingsHost();

        // Subscribe on AttachedToVisualTree and unsubscribe on DetachedFromVisualTree
        // so cached Frame page re-attachments always keep dialog handlers alive.
        SubscribeViewModel();
        AttachedToVisualTree += (_, _) =>
        {
            SubscribeViewModel();
            SyncSelectedSettingsHost();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            UnsubscribeViewModel();
            ResetDisconnectButtonState();
            DeviceSettingsHost.Content = null;
        };

        Shared.TeachingTips.DevicesPage.DeviceControlsTeachingTip = DeviceControlsTeachingTip;
        Shared.TeachingTips.DevicesPage.DevicesListTeachingTip = DevicesListTeachingTip;
    }

    private void SubscribeViewModel()
    {
        ViewModel.SetupWizardRequested -= OnSetupWizardRequested;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.SetupWizardRequested += OnSetupWizardRequested;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void UnsubscribeViewModel()
    {
        ViewModel.SetupWizardRequested -= OnSetupWizardRequested;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
    }

    /// <summary> Typed accessor for event handlers and external jumps </summary>
    public DevicesPageViewModel ViewModel => DevicesPageViewModel.Instance;

    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        Logger.Info($"Re/Loading page: '{GetType().FullName}'...");
        Interfacing.CurrentAppState = "devices";

        // Pick up any configuration change that happened while the
        // page was away (navigation re-creates page instances)
        DevicesPageViewModel.Instance.Rebuild();
        _knownDeviceCount = ViewModel.FlatRows.Count;
        SyncSelectedSettingsHost();
    }

    private void SyncSelectedSettingsHost()
    {
        if (ViewModel.SelectedSettingsRoot is Control control)
        {
            if (!ReferenceEquals(DeviceSettingsHost.Content, control))
            {
                if (control.Parent is ContentPresenter oldHost && !ReferenceEquals(oldHost, DeviceSettingsHost))
                    oldHost.Content = null;

                DeviceSettingsHost.Content = control;
            }
        }
        else
        {
            DeviceSettingsHost.Content = null;
        }
    }

    private void OnFlatRowsChanged()
    {
        var count = ViewModel.FlatRows.Count;
        var addedSecondDevice = _knownDeviceCount == 1 && count >= 2;
        _knownDeviceCount = count;

        if (!addedSecondDevice) return;

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (ViewModel.FlatRows.Count < 2) return;
            if (FlatSidebarList.ContainerFromIndex(0) is not Control firstCard) return;

            var primaryName = ViewModel.FlatRows[0].DisplayName;
            PrimaryDeviceTeachingTip.Title = "Default automatic source";
            PrimaryDeviceTeachingTip.Subtitle =
                $"{primaryName} is set as the default device. Trackers in Automatic mode pull their joints from it.";
            PrimaryDeviceTeachingTip.Target = firstCard;
            PrimaryDeviceTipShownCount++;
            PrimaryDeviceTeachingTip.IsOpen = true;
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    // ------------------------------------------------------------------
    // Quick Profiles & setup wizard hosting
    // ------------------------------------------------------------------

    private void ProfilesButton_Click(object sender, RoutedEventArgs e)
    {
        _profilesDialog ??= CreateProfilesDialog();
        if (_profilesDialog.Child is ProfilesView view)
            view.ViewModel?.Refresh();
        _profilesDialog.Show(sender as Control);
    }

    private LargeDialog CreateProfilesDialog()
    {
        var profiles = new ProfilesViewModel();

        // Switching a profile refreshes the whole devices interface
        profiles.ProfileSwitched += (_, _) =>
        {
            DevicesPageViewModel.Instance.Rebuild();
            Interfacing.ShowToast(
                Translator.Get.String("/Profiles/Title"),
                Translator.Get.String("/Profiles/SwitchedToast"));
        };

        // Creating a new profile walks through guided setup
        profiles.NewProfileSetupRequested += (_, suggestedName) => LaunchGuidedSetupAsync(suggestedName, isNewProfile: true);

        // Re-running the guided setup never wipes the stored settings
        profiles.ReRunSetupRequested += (_, _) => LaunchGuidedSetupAsync(null, isNewProfile: false);

        return new LargeDialog { Child = new ProfilesView { ViewModel = profiles } };
    }

    private async void LaunchGuidedSetupAsync(string profileName, bool isNewProfile)
    {
        _profilesDialog?.Hide();

        var dialog = new ContentDialog
        {
            Title = Translator.Get.String(isNewProfile
                ? "/Profiles/NewProfileConfirm/Title"
                : "/Profiles/ReRunConfirm/Title"),
            Content = Translator.Get.String(isNewProfile
                ? "/Profiles/NewProfileConfirm/Body"
                : "/Profiles/ReRunConfirm/Body"),
            PrimaryButtonText = Translator.Get.String("/Profiles/ReRunConfirm/Confirm"),
            CloseButtonText = Translator.Get.String("/Profiles/ReRunConfirm/Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        // Same path as re-running setup: the guided setup preserves stored settings/calibrations
        DefaultSettings.PendingSetupProfileName = isNewProfile ? profileName : null;
        DefaultSettings.PendingSetupIsNewProfile = isNewProfile;
        DefaultSettings.SetupFinished = false;
        PathsHandler.LocalSettings.SaveSettings();
        await Interfacing.ExecuteAppRestart();
    }

    private void OnSetupWizardRequested(object sender, TrackingDevice device)
    {
        if (!AppPlugins.DeviceWizardProviderInstances.TryGetValue(device.Guid, out var provider))
            return;

        if (_setupWizardDialog is not null)
        {
            // Re-show the already-hosted wizard
            _setupWizardDialog.Show();
            return;
        }

        var wizard = new SetupWizardViewModel(provider);
        wizard.Finished += (_, _) =>
        {
            _setupWizardDialog?.Hide();
            Interfacing.ShowToast(
                Translator.Get.String("/SetupWizard/Title"),
                Translator.Get.String("/SetupWizard/FinishedToast"));
        };
        wizard.CloseRequested += (_, _) => _setupWizardDialog?.Hide();

        _setupWizardDialog = new LargeDialog { Child = new SetupWizardView { ViewModel = wizard } };
        _setupWizardDialog.Show(WizardButton);
    }

    private void OnViewModelPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(DevicesPageViewModel.Configurator):
                SyncConfiguratorDialog();
                break;
            case nameof(DevicesPageViewModel.PresetConfigurator):
                SyncPresetDialog();
                break;
            case nameof(DevicesPageViewModel.FusionConfigurator):
                SyncFusionDialog();
                break;
            case nameof(DevicesPageViewModel.FlatRows):
                OnFlatRowsChanged();
                break;
            case nameof(DevicesPageViewModel.SelectedDevice):
                if (_isRemoveArmed &&
                    !string.Equals(_armedDeviceKey, ViewModel.SelectedDevice?.DeviceKey, StringComparison.OrdinalIgnoreCase))
                    ResetDisconnectButtonState();

                SyncSelectedSettingsHost();

                if (DetailsPanel.IsVisible)
                {
                    DetailsPanel.Opacity = 0.0;
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => DetailsPanel.Opacity = 1.0,
                        Avalonia.Threading.DispatcherPriority.Render);
                }
                break;
            case nameof(DevicesPageViewModel.SelectedSettingsRoot):
                SyncSelectedSettingsHost();
                break;
        }
    }

    private void SyncConfiguratorDialog()
    {
        if (ViewModel.Configurator is null)
        {
            var existing = _configuratorDialog;
            _configuratorDialog = null;
            existing?.Hide();
            return;
        }

        var cancelButton = new Button
        {
            Classes = { "vr" },
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Content = Translator.Get.String("/DevicesPage/Buttons/Cancel"),
            Command = ViewModel.CancelConfiguratorCommand
        };

        var sidebarFooter = new StackPanel { Orientation = Orientation.Vertical, Spacing = 4 };
        sidebarFooter.Children.Add(new Separator { Margin = new Thickness(2, 2, 2, 4) });
        sidebarFooter.Children.Add(cancelButton);

        var confirmButton = new Button
        {
            Classes = { "accent", "vr" },
            MinWidth = 130,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Right,
            Content = Translator.Get.String("/DevicesPage/Buttons/Confirm"),
            Command = ViewModel.ConfirmConfiguratorCommand,
            DataContext = ViewModel
        };
        confirmButton.Bind(IsEnabledProperty, new Binding(nameof(DevicesPageViewModel.CanConfirmConfigurator)));

        var configurator = ViewModel.Configurator;
        var configuratorView = new DeviceConfiguratorView
        {
            Width = 940,
            MaxWidth = 960,
            Height = 600,
            MaxHeight = 620,
            ViewModel = configurator,
            SidebarHeaderContent = new TextBlock
            {
                FontSize = 20,
                FontWeight = FontWeight.SemiBold,
                Text = ViewModel.ConfiguratorHeaderText
            },
            SidebarFooterContent = sidebarFooter,
            DetailFooterContent = confirmButton
        };

        var dialog = new LargeDialog { Child = configuratorView };

        void OnRelayConnectionCommitted(object sender, RelayConnectionCommittedEventArgs args)
        {
            configurator.RelayConnectionCommitted -= OnRelayConnectionCommitted;
            AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
            DevicesPageViewModel.Instance.CompleteRelayConnectionAdd(args.Connection, args.Devices);
            if (ReferenceEquals(_configuratorDialog, dialog))
            {
                _configuratorDialog = null;
                dialog.Hide();
            }
        }

        configurator.RelayConnectionCommitted += OnRelayConnectionCommitted;

        dialog.Closed += (_, _) =>
        {
            configurator.RelayConnectionCommitted -= OnRelayConnectionCommitted;
            if (ReferenceEquals(_configuratorDialog, dialog))
            {
                _configuratorDialog = null;
                if (ViewModel.Configurator is not null)
                    ViewModel.CancelConfiguratorCommand.Execute(null);
            }
        };
        _configuratorDialog = dialog;
        dialog.Show(_lastMorphSource ?? AddDeviceCard);
    }

    private void SyncPresetDialog()
    {
        if (ViewModel.PresetConfigurator is null)
        {
            var existing = _presetDialog;
            _presetDialog = null;
            existing?.Hide();
            return;
        }

        var dialog = new LargeDialog
        {
            Child = new SmartPresetConfigurator { ViewModel = ViewModel.PresetConfigurator }
        };
        dialog.Closed += (_, _) =>
        {
            if (ReferenceEquals(_presetDialog, dialog))
            {
                _presetDialog = null;
                if (ViewModel.PresetConfigurator is not null)
                    ViewModel.ClosePresetConfiguratorCommand.Execute(null);
            }
        };
        _presetDialog = dialog;
        dialog.Show(_lastMorphSource ?? PresetButton);
    }

    private void SyncFusionDialog()
    {
        if (ViewModel.FusionConfigurator is null)
        {
            var existing = _fusionDialog;
            _fusionDialog = null;
            existing?.Hide();
            return;
        }

        var dialog = new LargeDialog
        {
            Child = new FusionConfigurator { ViewModel = ViewModel.FusionConfigurator }
        };
        dialog.Closed += (_, _) =>
        {
            if (ReferenceEquals(_fusionDialog, dialog))
            {
                _fusionDialog = null;
                if (ViewModel.FusionConfigurator is not null)
                    ViewModel.CloseFusionConfiguratorCommand.Execute(null);
            }
        };
        _fusionDialog = dialog;
        dialog.Show(_lastMorphSource ?? FuseButton);
    }

    private void DeviceRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not DeviceSidebarRow row) return;
        if (!ReferenceEquals(ViewModel.SelectedDevice, row.Device))
            AppSounds.PlayAppSound(AppSounds.AppSoundType.MoveNext);
        ViewModel.SelectDevice(row.Device);
    }

    private void AddDeviceCard_Click(object sender, RoutedEventArgs e)
    {
        _lastMorphSource = sender as Control;
        ViewModel.AddDeviceCommand.Execute(null);
    }

    private void VariantSwitchButton_Click(object sender, RoutedEventArgs e)
    {
        _lastMorphSource = sender as Control;
        ViewModel.SwitchVariantCommand.Execute(null);
    }

    private void FuseButton_Click(object sender, RoutedEventArgs e)
    {
        _lastMorphSource = sender as Control;
        ViewModel.RequestFusionCommand.Execute(null);
    }

    private void PresetButton_Click(object sender, RoutedEventArgs e)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        // Navigate to Settings and open the tracker configurator there
        if (Shared.Main.MainNavigationView is not null)
        {
            Settings.PendingOpenTrackerConfigurator = true;
            Shared.Main.MainNavigationView.SelectedItem = Shared.Main.MainNavigationView.MenuItems[1];
            Shared.Main.NavigateToPage("settings", new EntranceNavigationTransitionInfo());
            return;
        }

        _lastMorphSource = sender as Control;
        ViewModel.RequestPresetsCommand.Execute(null);
    }

    private async void ReconnectDeviceButton_Click(object sender, RoutedEventArgs e)
    {
        ResetDisconnectButtonState();
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        await ViewModel.ReconnectDeviceCommand.ExecuteAsync(null);
    }

    private async void DisconnectDeviceButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedDevice is not { } target || ViewModel.IsBusyState) return;

        if (_isRemoveArmed)
        {
            if (string.Equals(_armedDeviceKey, target.DeviceKey, StringComparison.OrdinalIgnoreCase))
            {
                if (NowProvider() - _armedAtUtc < RemoveDebounceDuration)
                    return;

                await RequestRemoveDeviceAsync(target);
                return;
            }

            ResetDisconnectButtonState();
        }

        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        await ViewModel.DisconnectDeviceCommand.ExecuteAsync(target);

        if (ReferenceEquals(ViewModel.SelectedDevice, target) &&
            this.IsAttachedToVisualTree() &&
            ViewModel.CanRemoveDevice(target))
            ArmDisconnectAsRemove(target);
    }

    private async Task RequestRemoveDeviceAsync(TrackingDevice target)
    {
        if (target is null || ViewModel.IsBusyState || !ViewModel.CanRemoveDevice(target))
            return;

        if (_isRemoveArmed && string.Equals(_armedDeviceKey, target.DeviceKey, StringComparison.OrdinalIgnoreCase))
            ResetDisconnectButtonState();

        var confirmed = ConfirmRemoveDeviceAsync is not null
            ? await ConfirmRemoveDeviceAsync(target)
            : await ShowRemoveConfirmDialogAsync(target);

        if (!confirmed || !ViewModel.CanRemoveDevice(target))
            return;

        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
        await ViewModel.RemoveDeviceCommand.ExecuteAsync(target);
    }

    private async Task<bool> ShowRemoveConfirmDialogAsync(TrackingDevice target)
    {
        var displayName = ViewModel.GetDisplayName(target);
        var dialog = new ContentDialog
        {
            Title = Translator.Get.String("/DevicesPage/RemoveConfirm/Title").Format(displayName),
            Content = Translator.Get.String("/DevicesPage/RemoveConfirm/Body"),
            PrimaryButtonText = Translator.Get.String("/DevicesPage/RemoveConfirm/Confirm"),
            CloseButtonText = Translator.Get.String("/DevicesPage/RemoveConfirm/Cancel"),
            DefaultButton = ContentDialogButton.Close
        };

        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private void ArmDisconnectAsRemove(TrackingDevice device)
    {
        StopRemoveRevertTimer();

        _isRemoveArmed = true;
        _armedDeviceKey = device.DeviceKey;
        _armedAtUtc = NowProvider();

        DisconnectDeviceIcon.Symbol = FluentIcons.Common.Symbol.Dismiss;
        DisconnectDeviceButton.Classes.Set("removeArmed", true);
        ToolTip.SetTip(DisconnectDeviceButton, Translator.Get.String("/DevicesPage/Buttons/Remove/ToolTip"));

        _removeRevertTimer = new DispatcherTimer { Interval = RemoveRevertDuration };
        _removeRevertTimer.Tick += OnRemoveRevertTimerTick;
        _removeRevertTimer.Start();
    }

    private void OnRemoveRevertTimerTick(object sender, EventArgs e)
    {
        ResetDisconnectButtonState();
    }

    private void StopRemoveRevertTimer()
    {
        if (_removeRevertTimer is null) return;
        _removeRevertTimer.Stop();
        _removeRevertTimer.Tick -= OnRemoveRevertTimerTick;
        _removeRevertTimer = null;
    }

    private void ResetDisconnectButtonState()
    {
        StopRemoveRevertTimer();
        _isRemoveArmed = false;
        _armedDeviceKey = null;

        DisconnectDeviceIcon.Symbol = FluentIcons.Common.Symbol.PlugDisconnected;
        DisconnectDeviceButton.Classes.Set("removeArmed", false);
        ToolTip.SetTip(DisconnectDeviceButton, Translator.Get.String("/DevicesPage/Buttons/Disconnect"));
    }

    private async void DeviceRowReconnect_Click(object sender, RoutedEventArgs e)
    {
        var row = (sender as Control)?.Tag as DeviceSidebarRow ?? (sender as Control)?.DataContext as DeviceSidebarRow;
        if (row?.Device is null) return;

        if (_isRemoveArmed && string.Equals(_armedDeviceKey, row.Device.DeviceKey, StringComparison.OrdinalIgnoreCase))
            ResetDisconnectButtonState();

        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        await ViewModel.ReconnectDeviceCommand.ExecuteAsync(row.Device);
    }

    private async void DeviceRowDisconnect_Click(object sender, RoutedEventArgs e)
    {
        var row = (sender as Control)?.Tag as DeviceSidebarRow ?? (sender as Control)?.DataContext as DeviceSidebarRow;
        if (row?.Device is null) return;

        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        await ViewModel.DisconnectDeviceCommand.ExecuteAsync(row.Device);
    }

    private async void DeviceRowRemove_Click(object sender, RoutedEventArgs e)
    {
        var row = (sender as Control)?.Tag as DeviceSidebarRow ?? (sender as Control)?.DataContext as DeviceSidebarRow;
        if (row?.Device is null) return;

        await RequestRemoveDeviceAsync(row.Device);
    }

    private void JumpToTrackerButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not DeviceBindingRow row) return;
        ViewModel.JumpToTrackerCommand.Execute(row);
    }

    private void UnbindTrackerButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not DeviceBindingRow row) return;
        ViewModel.UnbindTrackerCommand.Execute(row);
    }

    private void EditFusionButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not DeviceFusionRow row) return;
        _lastMorphSource = sender as Control;
        ViewModel.EditFusionCommand.Execute(row);
    }

    private void RemoveFusionButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not DeviceFusionRow row) return;
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
        ViewModel.RemoveFusionCommand.Execute(row);
    }

    private async void OpenDocsButton_Click(object sender, RoutedEventArgs e)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        try
        {
            // Launch the selected device's docs
            if (ViewModel.SelectedDevice is { } device)
                await Launcher.LaunchUriAsync(
                    device.ErrorDocsUri ??
                    new Uri($"https://docs.k2vr.tech/{Interfacing.DocsLanguageCode}/app/help/"));
        }
        catch (Exception ex)
        {
            Logger.Error(new InvalidOperationException($"Couldn't launch device docs! Message: {ex.Message}"));
        }
    }

    private async void OpenDiscordButton_Click(object sender, RoutedEventArgs e)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        await Launcher.LaunchUriAsync(new Uri("https://discord.gg/YBQCRDG"));
    }

    // ------------------------------------------------------------------
    // First-launch tour tips
    // ------------------------------------------------------------------

    private async void DevicesListTeachingTip_ActionButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        // Close the current tip
        DevicesListTeachingTip.IsOpen = false;
        await Task.Delay(400);

        // Reset the next page layout (if ever changed)
        Shared.Settings.PageMainScrollViewer?.ScrollToHome();

        // Navigate to the settings page
        Shared.Main.MainNavigationView.SelectedItem =
            Shared.Main.MainNavigationView.MenuItems[1];

        Shared.Main.NavigateToPage("settings",
            new EntranceNavigationTransitionInfo());

        await Task.Delay(500);

        // Check whether the previous tip can be shown
        if (AppPlugins.CurrentServiceEndpoint.CanAutoStartAmethyst)
        {
            // Show the previous tip: auto-start
            Shared.TeachingTips.SettingsPage.AutoStartTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
            Shared.TeachingTips.SettingsPage.AutoStartTeachingTip.IsOpen = true;
        }
        else
        {
            // Show the previous tip: managing trackers
            Shared.Settings.PageMainScrollViewer?.UpdateLayout();
            Shared.Settings.PageMainScrollViewer?.ScrollToEnd();

            await Task.Delay(500);

            Shared.TeachingTips.SettingsPage.AddTrackersTeachingTip.TailVisibility =
                TeachingTipTailVisibility.Collapsed;
            Shared.TeachingTips.SettingsPage.AddTrackersTeachingTip.IsOpen = true;
        }
    }

    private void DevicesListTeachingTip_CloseButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        DeviceStatusTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        DeviceStatusTeachingTip.IsOpen = true;
    }

    private void DeviceStatusTeachingTip_ActionButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        // Close the current tip
        DeviceStatusTeachingTip.IsOpen = false;

        // Show the previous one
        DevicesListTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        DevicesListTeachingTip.IsOpen = true;
    }

    private void DeviceStatusTeachingTip_CloseButtonClick(TeachingTip sender, EventArgs args)
    {
        DeviceControlsTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        DeviceControlsTeachingTip.IsOpen = true;
    }

    private void DeviceControlsTeachingTip_ActionButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        // Close the current tip
        DeviceControlsTeachingTip.IsOpen = false;

        // Show the previous one
        DeviceStatusTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        DeviceStatusTeachingTip.IsOpen = true;
    }

    private async void DeviceControlsTeachingTip_CloseButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        await Task.Delay(200);

        // Navigate to the info page
        Shared.Main.MainNavigationView.SelectedItem =
            Shared.Main.MainNavigationView.MenuItems[3];

        Shared.Main.NavigateToPage("info",
            new EntranceNavigationTransitionInfo());

        await Task.Delay(500);

        // Show the next tip
        Shared.TeachingTips.InfoPage.HelpTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        Shared.TeachingTips.InfoPage.HelpTeachingTip.IsOpen = true;
    }
}
