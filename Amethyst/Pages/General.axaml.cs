using System.ComponentModel;
using Amethyst.Classes;
using Amethyst.Utils;
using Avalonia.Controls;
using FluentAvalonia.UI.Controls;
using Avalonia.Interactivity;
using Amethyst.ViewModels;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using FluentAvalonia.UI.Media.Animation;
using static Amethyst.Classes.Shared.TeachingTips;

namespace Amethyst.Pages;

public sealed partial class General : UserControl, INotifyPropertyChanged
{
    private GeneralViewModel Context => DataContext as GeneralViewModel;
    
    private bool _generalPageLoadedOnce;
    private bool _isSpawningBlocked;
    
    public General()
    {
        InitializeComponent();

        Logger.Info($"Constructing page: '{GetType().FullName}'...");
        
        DataContext = new GeneralViewModel();
        Context.OnOffsetsClosing += (_, b) =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                // Close the pane now
                OffsetsView.DisplayMode = SplitViewDisplayMode.Overlay;
                OffsetsView.IsPaneOpen = false;
                Context.IsNavigationAllowed = true;
            });

            if (b)
            {
                // Play a sound
                AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
                Interfacing.CurrentAppState = "general";

                // Save backend offsets' values to settings/file
                AppData.Settings.SaveSettings();
            }
            else
            {
                // Discard backend offsets' values by re-reading them from settings
                lock (Interfacing.UpdateLock)
                {
                    AppData.Settings.ReadSettings();
                    AppData.Settings.CheckSettings();
                }

                Logger.Info($"Force refreshing offsets MVVM for page: '{GetType().FullName}'...");
                AppData.Settings.TrackersVector.ToList().ForEach(x => x.OnPropertyChanged());

                // Play a sound
                AppSounds.PlayAppSound(AppSounds.AppSoundType.GoBack);
                Interfacing.CurrentAppState = "general";
            }
        };

        Shared.General.ToggleTrackersButton = ToggleTrackersButton;
        Shared.General.OffsetsButton = OffsetsButton;
        Shared.General.CalibrationButton = CalibrationButton;
        Shared.General.DeviceNameLabel = SelectedDeviceNameLabel;
        Shared.General.DeviceStatusLabel = TrackingDeviceStatusLabel;
        Shared.General.ErrorWhatText = ErrorWhatText;
        Shared.General.TrackingDeviceErrorLabel = TrackingDeviceErrorLabel;
        Shared.General.ToggleTrackersButtonText = ToggleTrackersButtonText;
        Shared.General.ErrorButtonsGrid = ErrorButtonsGrid;
        Shared.General.ErrorWhatGrid = ErrorWhatGrid;
        Shared.General.ToggleFreezeButton = ToggleFreezeButton;
        Shared.General.AdditionalDeviceErrorsHyperlink = AdditionalDeviceErrorsHyperlink;

        GeneralPage.ToggleTrackersTeachingTip = ToggleTrackersTeachingTip;
        GeneralPage.StatusTeachingTip = StatusTeachingTip;
        
        Logger.Info("Registering a detached binary semaphore " +
                    $"reload handler for '{GetType().FullName}'...");

        Task.Run(() =>
        {
            Shared.Events.ReloadGeneralPageEvent =
                new ManualResetEvent(false);

            while (true)
            {
                // Wait for a reload signal (blocking)
                Shared.Events.ReloadGeneralPageEvent.WaitOne();

                // Reload & restart the waiting loop
                if (_generalPageLoadedOnce && Interfacing.CurrentPageTag == "general")
                    Dispatcher.UIThread.Post(Page_LoadedHandler);

                // Reset the event
                Shared.Events.ReloadGeneralPageEvent.Reset();
            }
        });
    }

    public new event PropertyChangedEventHandler PropertyChanged;

    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        Logger.Info($"Re/Loading page: '{GetType().FullName}'...");
        Interfacing.CurrentAppState = "general";

        // Execute the handler
        Page_LoadedHandler();

        AppPlugins.BaseTrackingDevice.IsCameraEnabled =
            AppData.Settings.CameraPreviewEnabled;

        // Mark as loaded
        _generalPageLoadedOnce = true;
    }

    private void Page_LoadedHandler()
    {
        // Start the main loop since we're done with basic setup
        if (!_generalPageLoadedOnce)
        {
            Logger.Info("Basic setup done! Starting the main loop now...");
            Shared.Events.StartMainLoopEvent.Set();
            TryAutoSpawnEnabledTrackers(5);
        }

        // Update the internal version
        VersionLabel.Text = $"v{AppData.VersionString.Display}";

        // Update things
        Interfacing.UpdateServerStatus();
        AppPlugins.UpdateTrackingDevicesInterface();

        // Reload offset values
        Logger.Info($"Force refreshing offsets MVVM for page: '{GetType().FullName}'...");
        AppData.Settings.TrackersVector.ToList().ForEach(x => x.OnPropertyChanged());

        // Reload tracking devices
        Logger.Info($"Force refreshing devices MVVM for page: '{GetType().FullName}'...");
        AppPlugins.TrackingDevicesList.Values.ToList().ForEach(x => x.OnPropertyChanged());

        // Notify of the setup's end
        OnPropertyChanged(); // Just everything
        Shared.General.GeneralTabSetupFinished = true;
    }

    private void TryAutoSpawnEnabledTrackers(int retries = 0)
    {
        if (!TryAutoSpawnEnabledTrackersInternal() && retries >= 0)
            Dispatcher.UIThread.Post(async void () =>
            {
                await Task.Delay(2000); // Wait for the service to load everything
                Logger.Info($"Checking the selected service endpoint again... ({retries})");
                Interfacing.ServiceEndpointSetup(); // Reload
                TryAutoSpawnEnabledTrackers(retries - 1); // Again?
            });
    }

    private bool TryAutoSpawnEnabledTrackersInternal()
    {
        if (!AppData.Settings.AutoSpawnEnabledJoints) return true;
        if (!Interfacing.IsServiceEndpointPresent || // If the driver's ok
            !AppPlugins.CurrentServiceEndpoint.StatusOk || // Service ok?
            !AppData.Settings.AutoSpawnEnabledJoints) // If autospawn
            return Interfacing.IsServiceEndpointPresent &&
                   AppPlugins.CurrentServiceEndpoint.StatusOk;

        Dispatcher.UIThread.Post(async void () =>
        {
            // Disable manual spawn controls (NOT console)
            ToggleTrackersButton.Opacity = 0.5;
            ToggleTrackersButtonBlocked.Opacity = 1.0;
            _isSpawningBlocked = true;

            // Wait a bit not to interfere with other stuff
            await Task.Delay(500); // Just a moment...

            // Check for the service endpoint again
            if (!Interfacing.IsServiceEndpointPresent ||
                AppPlugins.CurrentServiceEndpoint.StatusError)
            {
                // Make sure to revert our changes
                ToggleTrackersButton.Opacity = 1.0;
                ToggleTrackersButtonBlocked.Opacity = 0.0;
                _isSpawningBlocked = false;
            }

            // Wait a bit not to interfere with other stuff
            await Task.Delay(1500); // 2s should be fine...

            // Try auto-spawning trackers if stated so
            try
            {
                if (await Interfacing.SpawnEnabledTrackers())
                {
                    // Make sure to revert our changes
                    ToggleTrackersButton.Opacity = 1.0;
                    ToggleTrackersButtonBlocked.Opacity = 0.0;
                    _isSpawningBlocked = false;

                    // Reflect our changes on the control
                    ToggleTrackersButton.IsChecked = true;
                }
                else
                {
                    // Make sure to revert our changes
                    ToggleTrackersButton.Opacity = 1.0;
                    ToggleTrackersButtonBlocked.Opacity = 0.0;
                    _isSpawningBlocked = false;

                    // The absolute, overwhelming misery
                    Interfacing.ServiceEndpointFailure = true;
                    Interfacing.ServiceEndpointSetup(); // Refresh
                    Interfacing.ShowToast(
                        Interfacing.LocalizedJsonString("/SharedStrings/Toasts/AutoSpawnFailed/Title"),
                        Interfacing.LocalizedJsonString("/SharedStrings/Toasts/AutoSpawnFailed"),
                        true); // High priority - it's probably a server failure

                    Interfacing.ShowServiceToast(
                        Interfacing.LocalizedJsonString("/SharedStrings/Toasts/AutoSpawnFailed/Title"),
                        Interfacing.LocalizedJsonString("/SharedStrings/Toasts/AutoSpawnFailed"));
                }
            }
            catch (Exception e)
            {
                Logger.Error(e); // Wah
            }

            // Make sure to revert our changes
            ToggleTrackersButton.Opacity = 1.0;
            ToggleTrackersButtonBlocked.Opacity = 0.0;
            _isSpawningBlocked = false;
        });
        return true;
    }

    private void CalibrationTeachingTip_ActionButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        // Close the current tip
        CalibrationTeachingTip.IsOpen = false;

        // Show the previous one
        ToggleTrackersTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        ToggleTrackersTeachingTip.IsOpen = true;
    }

    private void CalibrationTeachingTip_CloseButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        StatusTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        StatusTeachingTip.IsOpen = true;
    }

    private void ToggleFreezeButton_Click(object sender, RoutedEventArgs e)
    {
        Interfacing.IsTrackingFrozen = !Interfacing.IsTrackingFrozen;

        ToggleFreezeButton.IsChecked = Interfacing.IsTrackingFrozen;
        ToggleFreezeButton.Content = Interfacing.LocalizedJsonString(
            Interfacing.IsTrackingFrozen ? "/GeneralPage/Buttons/Skeleton/Unfreeze" : "/GeneralPage/Buttons/Skeleton/Freeze");

        // Play a sound
        AppSounds.PlayAppSound(Interfacing.IsTrackingFrozen ? AppSounds.AppSoundType.ToggleOff : AppSounds.AppSoundType.ToggleOn);

        // Optionally show the binding teaching tip
        if (AppData.Settings.TeachingTipShownFreeze || Interfacing.CurrentPageTag != "general" ||
            string.IsNullOrEmpty(AppPlugins.CurrentServiceEndpoint
                .ControllerInputActions?.TrackingFreezeActionTitleString) ||
            string.IsNullOrEmpty(AppPlugins.CurrentServiceEndpoint
                .ControllerInputActions?.TrackingFreezeActionContentString)) return;

        FreezeTrackingTeachingTip.Title =
            AppPlugins.CurrentServiceEndpoint.ControllerInputActions?.TrackingFreezeActionTitleString;
        FreezeTrackingTeachingTip.Subtitle =
            AppPlugins.CurrentServiceEndpoint.ControllerInputActions?.TrackingFreezeActionContentString;
        FreezeTrackingTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;

        Shared.Main.InterfaceBlockerGrid.IsHitTestVisible = true;
        FreezeTrackingTeachingTip.IsOpen = true;

        AppData.Settings.TeachingTipShownFreeze = true;
        AppData.Settings.SaveSettings();
    }

    private void FreezeTrackingTeachingTip_Closed(TeachingTip sender, TeachingTipClosedEventArgs args)
    {
        Shared.Main.InterfaceBlockerGrid.IsHitTestVisible = false;
    }

    private void OffsetsButton_Click(object sender, RoutedEventArgs e)
    {
        // Push saved offsets' by reading them from settings
        lock (Interfacing.UpdateLock)
        {
            AppData.Settings.SaveSettings();
            AppData.Settings.ReadSettings();
            AppData.Settings.CheckSettings();
        }

        // Reload offset values
        Logger.Info($"Force refreshing offsets MVVM for page: '{GetType().FullName}'...");
        AppData.Settings.TrackersVector.ToList().ForEach(x => x.OnPropertyChanged());
        OffsetsViewControl.Refresh();

        // Open the pane now
        OffsetsView.DisplayMode = SplitViewDisplayMode.Inline;
        OffsetsView.IsPaneOpen = true;
        Context.IsNavigationAllowed = false;

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
        Interfacing.CurrentAppState = "offsets";
    }

    private void FreezeOnlyLowerToggle_Click(object sender, RoutedEventArgs e)
    {
        AppData.Settings.FreezeLowerBodyOnly = FreezeOnlyLowerToggle.IsChecked;
        AppData.Settings.SaveSettings();

        // Play a sound
        AppSounds.PlayAppSound(FreezeOnlyLowerToggle.IsChecked ? AppSounds.AppSoundType.ToggleOn : AppSounds.AppSoundType.ToggleOff);
    }

    [RelayCommand]
    public async Task ToggleTrackersButtonToggled(bool e)
    {
        if (e)
            await ToggleTrackersButton_Checked();
        else
            ToggleTrackersButton_Unchecked();
    }
    
    private async Task ToggleTrackersButton_Checked()
    {
        Logger.Info("Trackers initialization requested!");
        if (_isSpawningBlocked)
        {
            Logger.Warn("Aborting! Temporary halt requested by other thread...");
            ToggleTrackersButton.IsChecked = false; // Set to the opposite
            return; // Don't do anything else or trigger any other signals
        }

        // Don't check if setup's finished since we're gonna emulate a click rather than change the state only
        ToggleTrackersButtonText.Text = Interfacing.LocalizedJsonString(
            "/GeneralPage/Buttons/TrackersToggle/Disconnect");

        // Optionally spawn trackers
        if (!Interfacing.AppTrackersSpawned)
            if (!await Interfacing.SpawnEnabledTrackers()) // Mark as spawned
            {
                Interfacing.ServiceEndpointFailure = true; // WAAAAAAA
                Interfacing.ServiceEndpointSetup(); // Refresh
                Interfacing.ShowToast(
                    Interfacing.LocalizedJsonString("/SharedStrings/Toasts/AutoSpawnFailed/Title"),
                    Interfacing.LocalizedJsonString("/SharedStrings/Toasts/AutoSpawnFailed"),
                    true); // High priority - it's probably a server failure

                Interfacing.ShowServiceToast(
                    Interfacing.LocalizedJsonString("/SharedStrings/Toasts/AutoSpawnFailed/Title"),
                    Interfacing.LocalizedJsonString("/SharedStrings/Toasts/AutoSpawnFailed"));
            }

        // Give up if failed
        if (!Interfacing.ServiceEndpointFailure)
        {
            Logger.Info("Trying to initialize app trackers within the selected service...");

            // Mark trackers as active
            Interfacing.AppTrackersInitialized = true;

            // Request a check for already-added trackers
            Interfacing.AlreadyAddedTrackersScanRequested = true;

            // Play a sound
            AppSounds.PlayAppSound(AppSounds.AppSoundType.TrackersConnected);
        }

        OnPropertyChanged(); // Refresh the UI
        Interfacing.UpdateServerStatus();
        AppPlugins.UpdateTrackingDevicesInterface();
        OnPropertyChanged(); // Refresh the UI
    }

    private void ToggleTrackersButton_Unchecked()
    {
        Logger.Info("Trackers removal requested!");
        if (_isSpawningBlocked)
        {
            Logger.Warn("Aborting! Temporary halt requested by other thread...");
            return; // Don't do anything else or trigger any other signals
        }

        // Don't check if setup's finished since we're gonna emulate a click rather than change the state only
        ToggleTrackersButtonText.Text = Interfacing.LocalizedJsonString(
            "/GeneralPage/Buttons/TrackersToggle/Reconnect");

        Logger.Info("Trying to shut app trackers within the selected service...");

        // Mark trackers as inactive
        Interfacing.AppTrackersInitialized = false;

        // Request a check for already-added trackers
        Interfacing.AlreadyAddedTrackersScanRequested = true;

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.TrackersDisconnected);

        OnPropertyChanged(); // Refresh the UI
        Interfacing.UpdateServerStatus();
        AppPlugins.UpdateTrackingDevicesInterface();
        OnPropertyChanged(); // Refresh the UI
    }

    private void ToggleTrackersTeachingTip_ActionButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        // Close the current tip
        ToggleTrackersTeachingTip.IsOpen = false;

        // Show the previous one
        MainPage.InitializerTeachingTip.IsOpen = true;
    }

    private void ToggleTrackersTeachingTip_CloseButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        CalibrationTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        CalibrationTeachingTip.IsOpen = true;
    }

    [RelayCommand]
    private void StatusTeachingTipAction()
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        // Close the current tip
        StatusTeachingTip.IsOpen = false;

        // Show the previous one
        CalibrationTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        CalibrationTeachingTip.IsOpen = true;
    }

    [RelayCommand]
    private async Task StatusTeachingTipClosed()
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        await Task.Delay(200);

        // Reset the next page layout (if ever changed)
        Shared.Settings.PageMainScrollViewer?.ScrollToHome();

        // Navigate to the settings page
        Shared.Main.MainNavigationView.SelectedItem =
            Shared.Main.MainNavigationView.MenuItems[1];

        Shared.Main.NavigateToPage("settings",
            new EntranceNavigationTransitionInfo());

        await Task.Delay(500);

        // Show the next tip
        SettingsPage.ManageTrackersTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        SettingsPage.ManageTrackersTeachingTip.IsOpen = true;
    }

    private void AdditionalDeviceErrorsHyperlink_Tapped(object sender, RoutedEventArgs routedEventArgs)
    {
        if (Shared.General.AdditionalDeviceErrorsHyperlinkTappedEvent.Status
            is not TaskStatus.Running and not TaskStatus.WaitingToRun // If not running
            and not TaskStatus.WaitingForActivation // If not already scheduled by ame
            and not TaskStatus.WaitingForChildrenToComplete) // If not finishing the run
            Shared.General.AdditionalDeviceErrorsHyperlinkTappedEvent.Start();
    }

    [RelayCommand]
    private async Task ServiceSettingsButtonClicked()
    {
        // Go to the bottom of the settings page to view service endpoint settings

        // Navigate to the settings page
        Shared.Main.MainNavigationView.SelectedItem =
            Shared.Main.MainNavigationView.MenuItems[1];

        Shared.Main.NavigateToPage("settings",
            new EntranceNavigationTransitionInfo());

        await Task.Delay(750);

        Shared.Settings.PageMainScrollViewer?.UpdateLayout();
        Shared.Settings.PageMainScrollViewer?.ScrollToEnd();
    }

    [RelayCommand]
    private async Task DeviceSettingsButtonClicked()
    {
        // Go to the devices page to view device settings

        // Navigate to the settings page
        Shared.Main.MainNavigationView.SelectedItem =
            Shared.Main.MainNavigationView.MenuItems[2];

        Shared.Main.NavigateToPage("devices",
            new EntranceNavigationTransitionInfo());

        await Task.Delay(500);

        // Should already be init-ed after 500ms, but check anyway
        if (Shared.Devices.DevicesTreeView is null) return;
        var devicesListIndex = AppPlugins.TrackingDevicesList.Keys
            .Where(x => x is not "K2VRTEAM-AME2-APII-DVCE-TRACKINGRELAY")
            .ToList()
            .IndexOf(AppData.Settings.TrackingDeviceGuid);
        if (devicesListIndex < 0 || devicesListIndex >= Shared.Devices.DevicesTreeView.ItemCount) return;
        var devicesListNode = Shared.Devices.DevicesTreeView.Items[devicesListIndex];

        var skipAnimation = Shared.Devices.DevicesTreeView.SelectedItem == devicesListNode;
        Shared.Devices.DevicesTreeView.SelectedItem = devicesListNode;

        AppData.Settings.PreviousSelectedTrackingDeviceGuid = AppData.Settings.TrackingDeviceGuid;
        AppData.Settings.SelectedTrackingDeviceGuid = AppData.Settings.TrackingDeviceGuid;

        await Shared.Devices.ReloadSelectedDevice(skipAnimation);
        Shared.Events.ReloadDevicesPageEvent?.Set(); // Full reload
    }

    private void Button_ClickSound(object sender, RoutedEventArgs e)
    {
        // Don't even care if we're not set up yet
        if (!Shared.General.GeneralTabSetupFinished) return;

        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
    }

    public void OnPropertyChanged(string propName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
        Context?.Refresh();

        // Setup boiler
        Shared.General.GeneralTabSetupFinished = false;

        // Setup the freeze button
        ToggleFreezeButton.IsChecked = Interfacing.IsTrackingFrozen;
        FreezeOnlyLowerToggle.IsChecked = AppData.Settings.FreezeLowerBodyOnly;
        ToggleFreezeButton.Content = Interfacing.LocalizedJsonString(
            Interfacing.IsTrackingFrozen ? "/GeneralPage/Buttons/Skeleton/Unfreeze" : "/GeneralPage/Buttons/Skeleton/Freeze");

        // Set up the co/re/disconnect button
        if (!Interfacing.AppTrackersSpawned)
        {
            ToggleTrackersButton.IsChecked = false;
            ToggleTrackersButtonText.Text =
                Interfacing.LocalizedJsonString("/GeneralPage/Buttons/TrackersToggle/Connect");
        }
        else
        {
            ToggleTrackersButton.IsChecked = Interfacing.AppTrackersInitialized;
            ToggleTrackersButtonText.Text = Interfacing.LocalizedJsonString(
                Interfacing.AppTrackersInitialized ? "/GeneralPage/Buttons/TrackersToggle/Disconnect" : "/GeneralPage/Buttons/TrackersToggle/Reconnect");
        }

        // Setup end
        Shared.General.GeneralTabSetupFinished = true;
    }

    private void Page_OnUnloaded(object sender, RoutedEventArgs e)
    {
        AppPlugins.BaseTrackingDevice.IsCameraEnabled = false;
    }
}

public static class AttachedString
{
    public static readonly AttachedProperty<string> AttachedStringProperty =
        AvaloniaProperty.RegisterAttached<Control, string>(
            "AttachedString",
            typeof(AttachedString),
            defaultValue: ""
        );

    public static void SetAttachedString(AvaloniaObject element, string value)
    {
        element.SetValue(AttachedStringProperty, value);
    }

    public static string GetAttachedString(AvaloniaObject element)
    {
        return element.GetValue(AttachedStringProperty);
    }

    public static Point AsPoint(this ValueTuple<double, double> t)
    {
        return new Point(t.Item1, t.Item2);
    }
}
