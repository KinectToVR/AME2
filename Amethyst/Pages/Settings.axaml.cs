using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Controls;
using Amethyst.Installer.ViewModels;
using Amethyst.Models;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Amethyst.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Media.Animation;
using static Amethyst.Classes.Shared.TeachingTips;

namespace Amethyst.Pages;

public sealed partial class Settings : UserControl, INotifyPropertyChanged
{
    private readonly List<string> _languageList = [];
    private bool _settingsPageLoadedOnce;
    private LargeDialog _replayManagerDialog = null;
    private LargeDialog _handoffManagerDialog = null;
    private LargeDialog _presetsDialog = null;
    private HandoffManagerViewModel _handoffViewModel = null;
    private IReadOnlyList<FlipDeviceRow> _flipDeviceRows = [];

    /// <summary> Set before navigating to Settings to open the tracker configurator automatically </summary>
    public static bool PendingOpenTrackerConfigurator { get; set; }
    private Control _cachedServiceSettingsRoot;
    private Control[] _cachedServiceSettingsPage = [];
    private List<object> _cachedTrackerConfigItems;
    private bool? _cachedUseTrackerPairs;

    public Settings()
    {
        // Suppress ToggleSwitch/Expander change events while initial XAML bindings hydrate
        Shared.Settings.SettingsTabSetupFinished = false;
        InitializeComponent();
        DataContext = AppData.Settings;

        _handoffViewModel = new HandoffManagerViewModel();

        Logger.Info($"Constructing page: '{GetType().FullName}'...");

        Shared.Settings.RestartButton = RestartButton;
        Shared.Settings.PageMainScrollViewer = PageMainScrollViewer;

        SettingsPage.AutoStartTeachingTip = AutoStartTeachingTip;
        SettingsPage.ManageTrackersTeachingTip = ManageTrackersTeachingTip;
        SettingsPage.AddTrackersTeachingTip = AddTrackersTeachingTip;

        ResubscribeListeners(); // Register for any pending changes
        Interfacing.AppSettingsRead += (_, _) => ResubscribeListeners();

        Logger.Info($"Registering settings MVVM for page: '{GetType().FullName}'...");
        DataContext = AppData.Settings; // Set this settings instance as the context

        Logger.Info("Registering a detached binary semaphore " +
                    $"reload handler for '{GetType().FullName}'...");

        Task.Run(() =>
        {
            Shared.Events.ReloadSettingsPageEvent =
                new ManualResetEvent(false);

            while (true)
            {
                // Wait for a reload signal (blocking)
                Shared.Events.ReloadSettingsPageEvent.WaitOne();

                // Reload & restart the waiting loop
                if (_settingsPageLoadedOnce && Interfacing.CurrentPageTag == "settings")
                    Dispatcher.UIThread.Post(Page_LoadedHandler);

                // Reset the event
                Shared.Events.ReloadSettingsPageEvent.Reset();
            }
        });
    }

    // ReSharper disable once MemberCanBeMadeStatic.Global
    public ObservableCollection<AppTracker> Trackers
    {
        get => Design.IsDesignMode ? [new AppTracker()] : AppData.Settings.Trackers;
        set => AppData.Settings.Trackers = value;
    }

    public List<AppTrackerEntry> ToggleableTrackerEntries
    {
        get => Enum.GetValues<TrackerType>()
            // Pick all non-default (additional) trackers
            .Where(x => x is not TrackerType.TrackerWaist and not
                TrackerType.TrackerLeftFoot and not TrackerType.TrackerRightFoot and not
                TrackerType.TrackerLeftKnee and not TrackerType.TrackerRightKnee and not
                TrackerType.TrackerLeftElbow and not TrackerType.TrackerRightElbow)
            // Convert to an entry, passing the filtered tracker role
            .Select(x => new AppTrackerEntry { TrackerRole = x }).ToList();
    }

    public List<object> TrackerConfigItems
    {
        get
        {
            if (_cachedTrackerConfigItems is null || _cachedUseTrackerPairs != AppData.Settings.UseTrackerPairs)
            {
                _cachedUseTrackerPairs = AppData.Settings.UseTrackerPairs;
                _cachedTrackerConfigItems = ToggleableTrackerEntries
                    .Select(object (x) => x).Append(0).Append(AppData.Settings.UseTrackerPairs).ToList();
            }

            return _cachedTrackerConfigItems;
        }
    }

    public FlyoutTemplateSelector TemplateSelector => new()
    {
        Templates = new Dictionary<Type, IDataTemplate>()
        {
            { typeof(AppTrackerEntry), DataTemplates[0] }, { typeof(int), DataTemplates[1] }, { typeof(bool), DataTemplates[2] }
        }
    };

    // MVVM stuff: service settings and its status
    public IEnumerable<Control> ServiceSettingsPage
    {
        get
        {
            var root = AppPlugins.CurrentServiceEndpoint.SettingsInterfaceRoot as Control;
            if (!ReferenceEquals(_cachedServiceSettingsRoot, root))
            {
                _cachedServiceSettingsRoot = root;
                _cachedServiceSettingsPage = root is not null ? [root] : [];
            }

            return _cachedServiceSettingsPage;
        }
    }

    public IEnumerable<string> LoadedServiceNames
    {
        get => AppPlugins.ServiceEndpointsList.Values.Select(service => service.Name);
    }

    public int SelectedServiceIndex
    {
        get => AppPlugins.ServiceEndpointsList.Values.ToList().IndexOf(AppPlugins.CurrentServiceEndpoint);
    }

    public bool ServiceStatusError
    {
        get => AppPlugins.CurrentServiceEndpoint.StatusError;
    }

    public bool ServiceSupportsSettings
    {
        get => AppPlugins.CurrentServiceEndpoint.SettingsInterfaceRoot is Control;
    }

    public bool CanAutoStartAmethyst
    {
        get => AppPlugins.CurrentServiceEndpoint.CanAutoStartAmethyst && ServiceNotRelay;
    }

    public string[] ServiceStatusText
    {
        get
        {
            var message = StringUtils.SplitStatusString(AppPlugins.CurrentServiceEndpoint.ServiceStatusString);
            return message is null || message.Length < 3 ?
                ["The status message was broken!", "E_FIX_YOUR_SHIT", "AAAAA"] :
                message; // If everything is all right this time
        }
    }

    public bool ServiceNeedsRestart
    {
        get => AppPlugins.CurrentServiceEndpoint.IsRestartOnChangesNeeded;
    }

    // Dynamically switch between CardMiddleStyle and CardBottomStyle
    private CornerRadius ServiceControlsCornerRadius
    {
        get => ServiceSupportsSettings ? new CornerRadius(0) : new CornerRadius(0, 0, 4, 4);
    }

    // MVVM stuff: bound strings with placeholders
    public string RestartServiceText
    {
        get
        {
            var result = Interfacing.LocalizedJsonString(
                "/SettingsPage/Buttons/RestartService").Format(AppPlugins.CurrentServiceEndpoint.Name);
            return result.Length <= 20 ?
                result :
                Interfacing.LocalizedJsonString(
                    "/SettingsPage/Buttons/RestartService").Format("").Trim();
        }
    }

    public string RestartServiceNoteL1
    {
        get => Interfacing.LocalizedJsonString(
            "/SettingsPage/Captions/TrackersRestart/Line1").Format(AppPlugins.CurrentServiceEndpoint.Name);
    }

    public string RestartServiceNoteL2
    {
        get => Interfacing.LocalizedJsonString("/SettingsPage/Captions/TrackersRestart/Line2");
    }

    public string AutoStartLabelText
    {
        get => Interfacing.LocalizedJsonString(
            "/SettingsPage/Captions/AutoStart").Format(AppPlugins.CurrentServiceEndpoint.Name);
    }

    public string AutoStartTipText
    {
        get => Interfacing.LocalizedJsonString(
            "/NUX/Tip7/Title").Format(AppPlugins.CurrentServiceEndpoint.Name);
    }

    public string AutoStartTipContent
    {
        get => Interfacing.LocalizedJsonString(
            "/NUX/Tip7/Content").Format(AppPlugins.CurrentServiceEndpoint.Name);
    }

    public bool ServiceNotRelay
    {
        get => !Interfacing.IsRelaySenderMode;
    }

    public bool ServiceIsRelay
    {
        get => Interfacing.IsRelaySenderMode;
    }

    public string ManageTrackersText
    {
        get
        {
            if (AppPlugins.CurrentServiceEndpoint.IsRestartOnChangesNeeded)
            {
                return Interfacing.LocalizedJsonString("/SettingsLearn/Captions/ManageTrackers")
                    .Format(AppPlugins.CurrentServiceEndpoint.Name).Replace("[[", "").Replace("]]", "");
            }

            // If the service doesn't need restarting
            return StringUtils.RemoveBetween(Interfacing.LocalizedJsonString(
                    "/SettingsLearn/Captions/ManageTrackers")
                .Format(AppPlugins.CurrentServiceEndpoint.Name), "[[", "]]");
        }
    }

    // MVVM stuff
    public new event PropertyChangedEventHandler PropertyChanged;

    private void ResubscribeListeners()
    {
        AppData.Settings.Trackers.CollectionChanged += (_, _) =>
        {
            // Trackers' collection has changed, 
            Dispatcher.UIThread.Post(async () =>
            {
                // This 'ease in' transition will affect the added expander
                AppData.Settings.Trackers.ToList().ForEach(tracker =>
                {
                    tracker.OnPropertyChanged(); // Refresh the transition
                });

                // Wait for the transition to end
                await Task.Delay(200);

                // This 'move' transition will affect all tracker expanders
                AppData.Settings.Trackers.ToList().ForEach(tracker =>
                {
                    tracker.OnPropertyChanged(); // Refresh the transition
                });
            });
        };
    }


    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        Logger.Info($"Re/Loading page: '{GetType().FullName}'...");
        Interfacing.CurrentAppState = "settings";

        // Refresh the handoff manager's live devices & per-device flip table
        if (!Design.IsDesignMode)
        {
            _handoffViewModel?.Refresh();
            RebuildFlipDeviceRows();
            OnPropertyChanged(nameof(IsHandoffSinkAvailable));
            OnPropertyChanged(nameof(HandoffStatusSummary));
        }

        // Execute the handler
        Page_LoadedHandler();

        // Mark as loaded
        _settingsPageLoadedOnce = true;

        if (PendingOpenTrackerConfigurator)
        {
            PendingOpenTrackerConfigurator = false;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => OpenPresetsButton_Click(null, null));
        }
    }

    private void Page_LoadedHandler()
    {
        // Notify of the setup beginning
        Shared.Settings.SettingsTabSetupFinished = false;

        // Clear available languages' list
        LanguageOptionBox.Items.Clear();
        _languageList.Clear();

        // Push all the found languages
        if (!Design.IsDesignMode)
        {
            var availableLanguages = Interfacing.GetAvailableResourceLanguages();
            if (availableLanguages.Count <= 0) return;

            var selectedLangIndex = -1;
            foreach (var (code, displayName) in availableLanguages)
            {
                _languageList.Add(code);
                LanguageOptionBox.Items.Add(displayName);
                if (code == AppData.Settings.AppLanguage)
                    selectedLangIndex = LanguageOptionBox.Items.Count - 1;
            }

            if (selectedLangIndex >= 0)
                LanguageOptionBox.SelectedIndex = selectedLangIndex;

            // Clear available themes' list
            AppThemeOptionBox.Items.Clear();

            // Push all the available themes
            AppThemeOptionBox.Items.Add(Interfacing.LocalizedJsonString("/SettingsPage/Themes/System"));
            AppThemeOptionBox.Items.Add(Interfacing.LocalizedJsonString("/SettingsPage/Themes/Dark"));
            AppThemeOptionBox.Items.Add(Interfacing.LocalizedJsonString("/SettingsPage/Themes/White"));

            // Select the current theme
            AppThemeOptionBox.SelectedIndex = (int)AppData.Settings.AppTheme;

            // Check for autostart
            AutoStartCheckBox.IsChecked = AppPlugins.CurrentServiceEndpoint.AutoStartAmethyst;
            if (_settingsPageLoadedOnce)
                Shared.Events.RequestJointSettingsRefreshEvent?.Invoke(this, EventArgs.Empty);

            // Optionally show the foreign language grid
            if (!File.Exists(Path.Join(Interfacing.StringsDirectory,
                    CultureInfo.CurrentUICulture.TwoLetterISOLanguageName + ".json")))
                ForeignLangGrid.IsVisible = true;
        }

        // Notify of the setup's end
        OnPropertyChanged(); // Just everything
        Shared.Settings.SettingsTabSetupFinished = true;
    }

    private void LanguageOptionBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Don't react to pre-init signals
        if (!Shared.Settings.SettingsTabSetupFinished) return;

        if (LanguageOptionBox.SelectedIndex < 0)
        {
            if (e.RemovedItems.Count > 0) LanguageOptionBox.SelectedItem = e.RemovedItems[0];
            return;
        }

        // Overwrite the current language code
        AppData.Settings.AppLanguage = _languageList[LanguageOptionBox.SelectedIndex];

        // Save made changes
        AppData.Settings.SaveSettings();

        // Reload language resources
        Interfacing.LoadJsonStringResourcesEnglish();
        Interfacing.LoadJsonStringResources(AppData.Settings.AppLanguage);

        // Reload plugins' language resources
        foreach (var plugin in AppPlugins.TrackingDevicesList.Values)
            Interfacing.Plugins.SetLocalizationResourcesRoot(plugin.LocalizationResourcesRoot.Directory, plugin.Guid);
        foreach (var plugin in AppPlugins.ServiceEndpointsList.Values)
            Interfacing.Plugins.SetLocalizationResourcesRoot(plugin.LocalizationResourcesRoot.Directory, plugin.Guid);

        // Reload plugins' interfaces
        AppPlugins.TrackingDevicesList.ReloadAll();
        AppPlugins.ServiceEndpointsList.ReloadAll();

        // Request page reloads
        _cachedTrackerConfigItems = null;
        Translator.Get.OnPropertyChanged();
        Shared.Events.RequestInterfaceReload();

        // Request manager reloads
        AppData.Settings.OnPropertyChanged();
        AppData.Settings.Trackers.ToList()
            .ForEach(x => x.OnPropertyChanged());
    }

    private void OptionBox_DropDownOpened(object sender, EventArgs e)
    {
        // Don't react to pre-init signals
        if (!Shared.Settings.SettingsTabSetupFinished) return;

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
    }

    private void OptionBox_DropDownClosed(object sender, EventArgs e)
    {
        // Don't react to pre-init signals
        if (!Shared.Settings.SettingsTabSetupFinished) return;

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
    }

    private void AppThemeOptionBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Don't react to pre-init signals
        if (!Shared.Settings.SettingsTabSetupFinished) return;

        if (AppThemeOptionBox.SelectedIndex < 0)
        {
            if (e.RemovedItems.Count > 0) AppThemeOptionBox.SelectedItem = e.RemovedItems[0];
            return;
        }

        // Overwrite the current theme
        AppData.Settings.AppTheme = (uint)AppThemeOptionBox.SelectedIndex;

        if (Application.Current is not null)
        {
            Application.Current.RequestedThemeVariant = AppData.Settings.AppTheme switch
            {
                2 => ThemeVariant.Light,
                1 => ThemeVariant.Dark,
                _ => ThemeVariant.Default
            };
        }

        // Save made changes
        AppData.Settings.SaveSettings();
    }

    private void AutoStartCheckBox_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { IsLoaded: true } checkBox) return;

        // Don't react to pre-init signals
        if (!Shared.Settings.SettingsTabSetupFinished) return;
        AppPlugins.CurrentServiceEndpoint.AutoStartAmethyst = checkBox.IsChecked ?? false;

        // Play a sound
        AppSounds.PlayAppSound(checkBox.IsChecked ?? false ? AppSounds.AppSoundType.ToggleOn : AppSounds.AppSoundType.ToggleOff);
    }

    private void CheckBox_ToggledSound(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { IsLoaded: true } checkBox) return;

        // Don't react to pre-init signals
        if (!Shared.Settings.SettingsTabSetupFinished) return;

        // Play a sound
        AppSounds.PlayAppSound(checkBox.IsChecked ?? false ? AppSounds.AppSoundType.ToggleOn : AppSounds.AppSoundType.ToggleOff);
    }

    private async void AutoStartTeachingTip_ActionButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        // Close the current tip
        AutoStartTeachingTip.IsOpen = false;

        PageMainScrollViewer.UpdateLayout();
        PageMainScrollViewer.ScrollToElement(TrackerConfigButton);

        await Task.Delay(500);

        // Show the previous one
        AddTrackersTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        AddTrackersTeachingTip.IsOpen = true;
    }

    private async void AutoStartTeachingTip_CloseButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        await Task.Delay(200);

        // Navigate to the devices page
        Shared.Main.MainNavigationView.SelectedItem =
            Shared.Main.MainNavigationView.MenuItems[2];

        Shared.Main.NavigateToPage("devices",
            new EntranceNavigationTransitionInfo());

        await Task.Delay(500);

        // Reset the previous page layout
        PageMainScrollViewer.ScrollToHome();

        // Show the next tip
        DevicesPage.DevicesListTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        DevicesPage.DevicesListTeachingTip.IsOpen = true;
    }

    private void MenuFlyout_Opening(object sender, EventArgs e)
    {
        // Don't react to pre-init signals
        if (!Shared.Settings.SettingsTabSetupFinished) return;

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
    }

    private void MenuFlyout_Closing(object o,
        CancelEventArgs cancelEventArgs)
    {
        // Don't react to pre-init signals
        if (!Shared.Settings.SettingsTabSetupFinished) return;

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
    }

    private async void ManageTrackersTeachingTip_ActionButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        // Close the current tip
        ManageTrackersTeachingTip.IsOpen = false;

        await Task.Delay(400);

        // Navigate to the settings page
        Shared.Main.MainNavigationView.SelectedItem =
            Shared.Main.MainNavigationView.MenuItems[0];

        Shared.Main.NavigateToPage("general",
            new EntranceNavigationTransitionInfo());

        await Task.Delay(500);

        // Show the next tip
        GeneralPage.StatusTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        GeneralPage.StatusTeachingTip.IsOpen = true;
    }

    private async void ManageTrackersTeachingTip_CloseButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        PageMainScrollViewer.UpdateLayout();
        PageMainScrollViewer.ScrollToElement(TrackerConfigButton);

        await Task.Delay(500);

        AddTrackersTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        AddTrackersTeachingTip.IsOpen = true;
    }

    private void LearnAboutFiltersButton_Click(object sender, RoutedEventArgs e)
    {
        DimGrid.Opacity = 0.35;
        DimGrid.IsHitTestVisible = true;

        FlyoutBase.GetAttachedFlyout(LearnAboutFiltersButton)?.ShowAt(TopLevel.GetTopLevel(this) as Control ?? this);
    }

    private void LearnAboutFiltersFlyout_Closed(object sender, EventArgs e)
    {
        DimGrid.Opacity = 0.0;
        DimGrid.IsHitTestVisible = false;
    }

    private void TrackerConfigButton_Click(object sender, RoutedEventArgs e)
    {
        // ignored
    }

    private async void AddTrackersTeachingTip_ActionButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        // Close the current tip
        AddTrackersTeachingTip.IsOpen = false;

        PageMainScrollViewer.UpdateLayout();
        PageMainScrollViewer.ScrollToHome();

        await Task.Delay(500);

        // Show the previous one
        ManageTrackersTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        ManageTrackersTeachingTip.IsOpen = true;
    }

    private async void AddTrackersTeachingTip_CloseButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        // Check whether the next tip can be shown
        if (CanAutoStartAmethyst)
        {
            PageMainScrollViewer.UpdateLayout();
            PageMainScrollViewer.ScrollToHome();

            await Task.Delay(500);

            AutoStartTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
            AutoStartTeachingTip.IsOpen = true;
        }
        else
        {
            await Task.Delay(200);

            // Navigate to the devices page
            Shared.Main.MainNavigationView.SelectedItem =
                Shared.Main.MainNavigationView.MenuItems[2];

            Shared.Main.NavigateToPage("devices",
                new EntranceNavigationTransitionInfo());

            await Task.Delay(500);

            // Reset the previous page layout
            PageMainScrollViewer.ScrollToHome();

            // Show the next tip
            DevicesPage.DevicesListTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
            DevicesPage.DevicesListTeachingTip.IsOpen = true;
        }
    }

    private void RestartButton_Click(object sender, RoutedEventArgs e)
    {
        AppPlugins.CurrentServiceEndpoint.RequestServiceRestart(
            Interfacing.LocalizedJsonString("/SettingsPage/Captions/ServiceRestart")
                .Format(AppPlugins.CurrentServiceEndpoint.Name));

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
    }

    private async void ReNUXButton_Click(object sender, RoutedEventArgs e)
    {
        Logger.Info("Manual NUX relaunch invoked! Starting NUX...");

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        // Navigate to the general page
        Shared.Main.MainNavigationView.SelectedItem =
            Shared.Main.MainNavigationView.MenuItems[0];

        Shared.Main.NavigateToPage("general",
            new EntranceNavigationTransitionInfo());

        await Task.Delay(500);

        // Show the first tip
        Interfacing.IsNuxPending = true;
        Shared.Main.InterfaceBlockerGrid.Opacity = 0.35;
        Shared.Main.InterfaceBlockerGrid.IsHitTestVisible = true;
        MainPage.InitializerTeachingTip.IsOpen = true;
    }

    private async void ReRunSetupButton_Click(object sender, RoutedEventArgs e)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        var dialog = new ContentDialog
        {
            Title = Translator.Get.String("/Profiles/ReRunConfirm/Title"),
            Content = Translator.Get.String("/Profiles/ReRunConfirm/Body"),
            PrimaryButtonText = Translator.Get.String("/Profiles/ReRunConfirm/Confirm"),
            CloseButtonText = Translator.Get.String("/Profiles/ReRunConfirm/Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        // Re-run guided setup without wiping settings or calibrations
        DefaultSettings.PendingSetupProfileName = null;
        DefaultSettings.PendingSetupIsNewProfile = false;
        DefaultSettings.SetupFinished = false;
        PathsHandler.LocalSettings.SaveSettings();
        await Interfacing.ExecuteAppRestart();
    }

    private async void ResetButton_Click(object sender, RoutedEventArgs e)
    {
        Logger.Info("Reset has been invoked: turning trackers off...");

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        // Mark trackers as inactive
        Interfacing.AppTrackersInitialized = false;
        if (Shared.General.ToggleTrackersButton is not null)
            Shared.General.ToggleTrackersButton.IsChecked = false;

        Logger.Info("Reset has been invoked: clearing app settings...");

        // Mark exiting as true
        Interfacing.IsExitingNow = true;
        await Task.Delay(50);

        // Read settings after reset
        AppData.Settings = new AppSettings(); // Reset settings
        AppData.Settings.SaveSettings(); // Save empty settings

        // Also reset first-time setup flag so setup runs on restart
        DefaultSettings.SetupFinished = false;
        PathsHandler.LocalSettings.SaveSettings();

        /* Restart */

        Logger.Info("Reset invoked: trying to restart the app...");
        await Interfacing.ExecuteAppRestart(); // Try restarting ame
    }

    private void ViewLogsButton_Click(object sender, RoutedEventArgs e)
    {
        ISystemShell.Instance.OpenFolderAndSelectItem(Logger.LogFilePath);

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
    }

    private void DismissSetErrorButton_Click(object sender, RoutedEventArgs e)
    {
        FlyoutBase.GetAttachedFlyout(MainStackPanel)?.Hide();
    }

    public void OnPropertyChanged(string propName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
    }

    private async void TrackerToggleMenuFlyoutItem_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            // Don't react to pre-init signals
            if (!Shared.Settings.SettingsTabSetupFinished) return;
            if (sender is not ToggleMenuFlyoutItem { IsLoaded: true, DataContext: AppTrackerEntry entry }) return;

            // Notify of the setup end
            Shared.Settings.SettingsTabSetupFinished = false;

            // Find out who asked
            var role = entry.TrackerRole;

            // Create a new tracker
            if (AppData.Settings.Trackers.All(x => x.Role != role))
            {
                AppData.Settings.Trackers.Add(new AppTracker { Role = role, Serial = TypeUtils.TrackerTypeRoleSerialDictionary[role] });
                AppSounds.PlayAppSound(AppSounds.AppSoundType.ToggleOn);
            }

            // If the tracker was unchecked
            else
            {
                // Find the removed tracker
                var removedTracker = AppData.Settings.Trackers
                    .FirstOrDefault(x => x.Role == role, null);
                if (removedTracker is null) return; // False alarm?

                // Play a sound
                AppSounds.PlayAppSound(AppSounds.AppSoundType.ToggleOff);

                // Make actual changes
                if (removedTracker.IsActive && Interfacing.AppTrackersInitialized)
                {
                    var trackerBase = removedTracker.GetTrackerBase();
                    trackerBase.ConnectionState = false;

                    for (var i = 0; i < 3; i++) // Try 3 times to be extra sure
                        await AppPlugins.CurrentServiceEndpoint.SetTrackerStates([trackerBase]);
                }

                await Task.Delay(20);
                AppData.Settings.Trackers.Remove(removedTracker);

                // If the tracker was on and then removed
                if (removedTracker.IsActive)
                {
                    // Show the notifications and rebuild (boiler-ed)
                    Shared.Settings.SettingsTabSetupFinished = true;
                    AppPlugins.TrackersConfigChanged();
                    Shared.Settings.SettingsTabSetupFinished = false;
                }
            }

            // Notify of the setup end
            Shared.Settings.SettingsTabSetupFinished = true;

            AppData.Settings.CheckSettings();
            AppData.Settings.SaveSettings();
            AppData.Settings.OnPropertyChanged();

            // Reload pages for the new changes
            Shared.Events.RequestInterfaceReload();

            Logger.Info("Requesting a check for already-added trackers...");
            Interfacing.AlreadyAddedTrackersScanRequested = true;
            TrackerConfigButton.Flyout?.Hide(); // Hide the flyout

            await Task.Delay(10);
            AppData.Settings.OnPropertyChanged();
            OnPropertyChanged(); // Retry 1

            await Task.Delay(100);
            AppData.Settings.OnPropertyChanged();
            OnPropertyChanged(); // Retry 2
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }
    }

    private async void PairsToggleMenuFlyoutItem_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            // Second copy just in case
            AppData.Settings.UseTrackerPairs =
                !AppData.Settings.UseTrackerPairs;

            AppData.Settings.CheckSettings();
            AppData.Settings.SaveSettings();

            // Reload pages for the new changes
            AppData.Settings.OnPropertyChanged();
            TrackerConfigButton.Flyout?.Hide(); // Hide the flyout

            await Task.Delay(10);
            AppData.Settings.OnPropertyChanged();
            OnPropertyChanged(); // Retry 1

            await Task.Delay(100);
            AppData.Settings.OnPropertyChanged();
            OnPropertyChanged(); // Retry 2
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }
    }

    private async void RefreshServiceButton_Click(object o, RoutedEventArgs routedEventArgs)
    {
        Logger.Info($"Now reinitializing service endpoint {AppPlugins.CurrentServiceEndpoint.Guid}...");
        await AppPlugins.CurrentServiceEndpoint.Initialize();

        // Force refresh all the valid pages
        Shared.Events.RequestInterfaceReload(false);

        // Update other components (may be moved to MVVM)
        await AppPlugins.HandleDeviceRefresh(false);
        AppPlugins.UpdateTrackingDevicesInterface();
        AlternativeConnectionOptionsButton.Flyout?.Hide();

        // Set up the co/re/disconnect button
        Shared.General.ToggleTrackersButton.IsChecked = false;
        Shared.General.ToggleTrackersButtonText.Text =
            Interfacing.LocalizedJsonString(Interfacing.AppTrackersSpawned ?
                "/GeneralPage/Buttons/TrackersToggle/Reconnect" :
                "/GeneralPage/Buttons/TrackersToggle/Connect");

        // Mark the service as non-failed, clean
        Interfacing.ServiceEndpointFailure = false;
        Interfacing.AppTrackersSpawned = false;
        Interfacing.AppTrackersInitialized = false;
        Interfacing.ServiceEndpointSetup(); // Refresh

        // Request page reloads
        _cachedTrackerConfigItems = null;
        Translator.Get.OnPropertyChanged();
        Shared.Events.RequestInterfaceReload();

        // Request manager reloads
        AppData.Settings.OnPropertyChanged();
        AppData.Settings.Trackers.ToList()
            .ForEach(x => x.OnPropertyChanged());
    }

    private async void ShutdownServiceButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Logger.Info($"Now shutting down service endpoint {AppPlugins.CurrentServiceEndpoint.Guid}...");
            await AppPlugins.CurrentServiceEndpoint.Shutdown();
        }
        catch (Exception ex)
        {
            Logger.Info($"Shutting down service endpoint {AppPlugins.CurrentServiceEndpoint.Guid} failed! " +
                        $"Exception: {ex.GetType().Name} in {ex.Source}: {ex.Message}\n{ex.StackTrace}");
        }

        // Force refresh all the valid pages
        Shared.Events.RequestInterfaceReload(false);

        // Update other components (may be moved to MVVM)
        AppPlugins.HandleDeviceRefreshSync();
        AppPlugins.UpdateTrackingDevicesInterface();
        AlternativeConnectionOptionsButton.Flyout?.Hide();

        // Set up the co/re/disconnect button
        Shared.General.ToggleTrackersButton.IsChecked = false;
        Shared.General.ToggleTrackersButtonText.Text =
            Interfacing.LocalizedJsonString(Interfacing.AppTrackersSpawned ?
                "/GeneralPage/Buttons/TrackersToggle/Reconnect" :
                "/GeneralPage/Buttons/TrackersToggle/Connect");

        // Mark the service as non-failed, clean
        Interfacing.ServiceEndpointFailure = false;
        Interfacing.AppTrackersSpawned = false;
        Interfacing.AppTrackersInitialized = false;
        Interfacing.ServiceEndpointSetup(); // Refresh

        // Request page reloads
        _cachedTrackerConfigItems = null;
        Translator.Get.OnPropertyChanged();
        Shared.Events.RequestInterfaceReload();

        // Request manager reloads
        AppData.Settings.OnPropertyChanged();
        AppData.Settings.Trackers.ToList()
            .ForEach(x => x.OnPropertyChanged());
    }

    private async void OpenDocsButton_Click(object sender, RoutedEventArgs e)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        try
        {
            // Launch passed service docs
            await Launcher.LaunchUriAsync(
                AppPlugins.ServiceEndpointsList[AppData.Settings.ServiceEndpointPluginId].ErrorDocsUri ??
                new Uri($"https://docs.k2vr.tech/{Interfacing.DocsLanguageCode}/app/help/"));
        }
        catch (Exception ex)
        {
            Logger.Error(new InvalidDataException($"Couldn't launch service docs! Message: {ex.Message}"));
        }
    }

    private async void OpenDiscordButton_Click(object sender, RoutedEventArgs e)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        await Launcher.LaunchUriAsync(new Uri("https://discord.gg/YBQCRDG"));
    }

    private async void SelectedServiceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            if (sender is not ComboBox { IsLoaded: true } comboBox) return;

            if (comboBox.SelectedIndex < 0)
            {
                if (e.RemovedItems.Count > 0) comboBox.SelectedItem = e.RemovedItems[0];
                return;
            }

            // Get the selected device by its vector index
            var selectedService = AppPlugins.ServiceEndpointsList.Values
                .ElementAt(comboBox.SelectedIndex);

            // Check if not null
            if (selectedService is null)
            {
                Logger.Info("The newly selected service appears to be null, aborting!");
                return; // Abandon this one and don't care further
            }

            // Check if the selected service isn't already set
            if (selectedService == AppPlugins.CurrentServiceEndpoint) return;
            Logger.Info("The selected service endpoint was requested to be changed to " +
                        $"({selectedService.Guid}, {selectedService.Name})!");

            // Check and disable previous service's provided [freeze] action handlers
            if (AppPlugins.CurrentServiceEndpoint
                    .ControllerInputActions?.TrackingFreezeToggled is not null)
            {
                AppPlugins.CurrentServiceEndpoint
                    .ControllerInputActions.TrackingFreezeToggled -= Main.FreezeActionToggled;
            }

            // Check and disable previous service's provided [flip] action handlers
            if (AppPlugins.CurrentServiceEndpoint
                    .ControllerInputActions?.SkeletonFlipToggled is not null)
            {
                AppPlugins.CurrentServiceEndpoint
                    .ControllerInputActions.SkeletonFlipToggled -= Main.FlipActionToggled;
            }

            // Set up the co/re/disconnect button
            Shared.General.ToggleTrackersButton.IsChecked = false;
            Shared.General.ToggleTrackersButtonText.Text =
                Interfacing.LocalizedJsonString(Interfacing.AppTrackersSpawned ?
                    "/GeneralPage/Buttons/TrackersToggle/Reconnect" :
                    "/GeneralPage/Buttons/TrackersToggle/Connect");

            // Mark the service as non-failed, disable trackers
            Interfacing.ServiceEndpointFailure = false;
            Interfacing.AppTrackersInitialized = false;

            await Task.Delay(300); // Wait until disabled
            Interfacing.AppTrackersSpawned = false;

            try
            {
                // Try disabling the currently selected service endpoint
                Logger.Info("Shutting down the currently selected service " +
                            $"({AppPlugins.CurrentServiceEndpoint.Guid}, " +
                            $"{AppPlugins.CurrentServiceEndpoint.Name})...");

                await AppPlugins.CurrentServiceEndpoint.Shutdown();
            }
            catch (Exception ex)
            {
                Logger.Info($"Shutting down service endpoint {AppPlugins.CurrentServiceEndpoint.Guid} failed! " +
                            $"Exception: {ex.GetType().Name} in {ex.Source}: {ex.Message}\n{ex.StackTrace}");
            }

            // Update the selected service in application settings
            AppData.Settings.ServiceEndpointPluginId = selectedService.Guid;

            // Check and use service's provided [flip] action handlers
            if (AppPlugins.CurrentServiceEndpoint
                    .ControllerInputActions?.TrackingFreezeToggled is not null)
            {
                AppPlugins.CurrentServiceEndpoint
                    .ControllerInputActions.TrackingFreezeToggled += Main.FreezeActionToggled;
            }

            // Check and use service's provided [flip] action handlers
            if (AppPlugins.CurrentServiceEndpoint
                    .ControllerInputActions?.SkeletonFlipToggled is not null)
            {
                AppPlugins.CurrentServiceEndpoint
                    .ControllerInputActions.SkeletonFlipToggled += Main.FlipActionToggled;
            }

            // Re-initialize just in case
            Logger.Info("Now reinitializing service endpoint " +
                        $"{AppPlugins.CurrentServiceEndpoint.Guid}...");

            await AppPlugins.CurrentServiceEndpoint.Initialize();
            Interfacing.ServiceEndpointSetup(); // Refresh

            // Reload everything we can
            lock (Interfacing.UpdateLock)
            {
                // Request page reloads
                Translator.Get.OnPropertyChanged();
                Shared.Events.RequestInterfaceReload();

                // Request manager reloads
                AppData.Settings.OnPropertyChanged();
                AppData.Settings.Trackers.ToList()
                    .ForEach(x => x.OnPropertyChanged());

                // Check and save settings
                AppData.Settings.CheckSettings();
                AppData.Settings.SaveSettings();
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }
    }

    private void ServiceCombo_OnDropDownOpened(object sender, EventArgs e)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
    }

    private void ServiceCombo_OnDropDownClosed(object sender, EventArgs e)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
    }

    private void SwitchBackToVrProfileButton_Click(object sender, RoutedEventArgs e)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        TrackingProfileManager.SwitchProfile(TrackingProfileManager.DefaultProfileId);
    }

    private void Button_OnClick(object sender, RoutedEventArgs e)
    {
        _replayManagerDialog ??= new LargeDialog() { Child = new ReplayManagerControl() };
        _replayManagerDialog.Show(sender as Control);
    }

    // ------------------------------------------------------------------
    // Per-device Skeleton Flip table, Bulk Presets & Handoff launchers
    // ------------------------------------------------------------------

    public IReadOnlyList<FlipDeviceRow> FlipDeviceRows => _flipDeviceRows;

    public bool HasFlipCapableDevices => ServiceNotRelay && _flipDeviceRows.Count > 0;

    public string FlipDevicesSummary
    {
        get
        {
            var enabled = _flipDeviceRows.Count(r => r.IsFlipEnabled);
            return $"{enabled} / {_flipDeviceRows.Count}";
        }
    }

    public bool IsHandoffSinkAvailable => ServiceNotRelay && AppPlugins.CurrentServiceEndpoint?.PoseInterceptSink is not null;

    public string HandoffStatusSummary
    {
        get
        {
            var sink = AppPlugins.CurrentServiceEndpoint?.PoseInterceptSink;
            if (sink is null) return string.Empty;
            if (!sink.IsInterceptAvailable) return Translator.Get.String("/HandoffManager/DriverGate/Title");
            var activeCount = AppData.Settings.HandoffRules.Count(r => r.Enabled);
            return activeCount == 0
                ? Translator.Get.String("/HandoffManager/Rules/None")
                : $"{activeCount} active";
        }
    }

    private void RebuildFlipDeviceRows()
    {
        var configured = DeviceNaming.ConfiguredWrappers();
        var names = DeviceNaming.BuildUniqueNames(configured);
        var flipDevices = configured.Where(d => d.IsFlipSupported).ToList();

        Avalonia.Media.IBrush oddBrush = Avalonia.Media.Brushes.Transparent;
        if (this.TryFindResource("ControlAltFillColorTertiaryBrush", ActualThemeVariant, out var res) &&
            res is Avalonia.Media.IBrush b)
            oddBrush = b;

        _flipDeviceRows = flipDevices.Select((device, index) => new FlipDeviceRow(
            device,
            DeviceNaming.DisplayNameOf(device, names),
            index % 2 == 1 ? oddBrush : Avalonia.Media.Brushes.Transparent,
            () => OnPropertyChanged(nameof(FlipDevicesSummary)))).ToList();

        OnPropertyChanged(nameof(FlipDeviceRows));
        OnPropertyChanged(nameof(HasFlipCapableDevices));
        OnPropertyChanged(nameof(FlipDevicesSummary));
    }

    private void FlipDeviceLink_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: FlipDeviceRow row }) return;
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        DevicesPageViewModel.Instance.RequestSelectDevice(row.Device.DeviceKey);
        if (Shared.Main.MainNavigationView is not null)
        {
            Shared.Main.MainNavigationView.SelectedItem = Shared.Main.MainNavigationView.MenuItems[2];
            Shared.Main.NavigateToPage("devices", new EntranceNavigationTransitionInfo());
        }
    }

    private void OpenPresetsButton_Click(object sender, RoutedEventArgs e)
    {
        var primary = DeviceNaming.ConfiguredWrappers().FirstOrDefault();
        if (primary is null) return;

        var presetVm = new SmartPresetConfiguratorViewModel(primary);
        _presetsDialog = new LargeDialog { Child = new SmartPresetConfigurator { ViewModel = presetVm } };
        presetVm.Applied += (_, _) =>
        {
            presetVm.Close();
            _presetsDialog?.Hide();
            OnPropertyChanged();
        };
        presetVm.FusionRequested += (_, req) =>
        {
            presetVm.Close();
            _presetsDialog?.Hide();
            var fusionVm = new FusionConfiguratorViewModel(req.Device, req.ConflictingDevices);
            var fusionDialog = new LargeDialog { Child = new FusionConfigurator { ViewModel = fusionVm } };
            fusionVm.Applied += (_, _) => fusionDialog.Hide();
            fusionDialog.Show();
        };
        presetVm.ManageDevicesRequested += (_, _) =>
        {
            presetVm.Close();
            _presetsDialog?.Hide();
        };
        _presetsDialog.Show(sender as Control);
    }

    private void OpenHandoffManagerButton_Click(object sender, RoutedEventArgs e)
    {
        _handoffViewModel ??= new HandoffManagerViewModel();
        _handoffViewModel.Refresh();

        if (_handoffManagerDialog is null)
        {
            _handoffManagerDialog = new LargeDialog
            {
                Child = new HandoffManagerView { ViewModel = _handoffViewModel }
            };
            _handoffManagerDialog.Closed += (_, _) =>
            {
                OnPropertyChanged(nameof(HandoffStatusSummary));
                OnPropertyChanged(nameof(IsHandoffSinkAvailable));
            };
        }

        _handoffManagerDialog.Show(sender as Control);
    }
}

public sealed class FlipDeviceRow : INotifyPropertyChanged
{
    private readonly Action _onToggled;

    public FlipDeviceRow(TrackingDevice device, string displayName,
        Avalonia.Media.IBrush rowBackground, Action onToggled)
    {
        Device = device;
        DisplayName = displayName;
        RowBackground = rowBackground;
        _onToggled = onToggled;
    }

    public TrackingDevice Device { get; }
    public string DisplayName { get; }
    public Avalonia.Media.IBrush RowBackground { get; }

    public bool IsFlipEnabled
    {
        get => AppData.Settings.GetConfiguredDevice(Device.DeviceKey)?.FlipEnabled ?? false;
        set
        {
            var record = AppData.Settings.GetConfiguredDevice(Device.DeviceKey);
            if (record is null || record.FlipEnabled == value) return;

            record.FlipEnabled = value;
            AppData.Settings.SaveSettings();
            AppSounds.PlayAppSound(value ? AppSounds.AppSoundType.ToggleOn : AppSounds.AppSoundType.ToggleOff);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsFlipEnabled)));
            _onToggled?.Invoke();
        }
    }

    public event PropertyChangedEventHandler PropertyChanged;
}
