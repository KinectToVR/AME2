using System.Diagnostics;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Models;
using Amethyst.Schedulers;
using Amethyst.Utils;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Media.Animation;
using Symbol = FluentIcons.Common.Symbol;
using SymbolIconSource = FluentIcons.Avalonia.Fluent.SymbolIconSource;

namespace Amethyst.ViewModels;

public partial class MainViewModel : ObservableObject
{
    public MainViewModel()
    {
        foreach (var notice in Notices.Values)
            notice.PropertyChanged += (_, _) => Refresh();

        foreach (var tracker in AppData.Settings.Trackers)
            tracker.PropertyChanged += (_, _) => Refresh();

        Interfacing.ReplayManager.PropertyChanged += (_, _) => Refresh();
        AppData.Settings.PropertyChanged += (_, _) => Refresh();
        Shared.Events.ReloadInfoBarsEvent += (_, _) => Refresh();
    }

    #region Auto-Properties

    // [ObservableProperty] public partial NoticeViewModel Notice { get; set; } // find by Show

    #endregion

    #region Get-only Properties

    public NoticeViewModel Notice => Notices.Values.FirstOrDefault(n => n.Show);
    public bool ShowNotice => Notice is not null;

    public string ActiveProfileBadgeText
    {
        get
        {
            var active = AppData.Settings.ActiveProfile;
            if (active is null ||
                string.Equals(active.Id, TrackingProfileManager.DefaultProfileId, StringComparison.OrdinalIgnoreCase))
                return string.Empty;

            if (active.IsRelaySender)
            {
                var localized = Translator.Get.String("/Relay/Title");
                return string.IsNullOrWhiteSpace(localized) || localized == "/Relay/Title"
                    ? "TRACKING RELAY"
                    : localized.Trim().ToUpperInvariant();
            }

            return (active.DisplayName ?? string.Empty).Trim().ToUpperInvariant();
        }
    }

    public bool ShowActiveProfileBadge => !string.IsNullOrEmpty(ActiveProfileBadgeText);

    #endregion

    #region Info Bars

    public readonly Dictionary<NoticeType, NoticeViewModel> Notices = new()
    {
        {
            NoticeType.PluginsUpdate, new NoticeViewModel()
            {
                Closable = false,
                Severity = InfoBarSeverity.Informational,
                TitleKey = "/SharedStrings/Updates/PluginUpdates/Title",
                MessageKey = "/SharedStrings/Updates/PluginUpdates/Message",
                ActionContentKey = "/SharedStrings/Buttons/PluginUpdates/Inspect",
                Action = async void () =>
                {
                    // Mark as handled
                    Interfacing.IsExitPending = true;

                    // Run shutdown tasks
                    await ShutdownController.ExecuteAllTasks();

                    // Restart Amethyst now
                    Logger.Info("Update invoked: trying to restart the app...");
                    await Interfacing.ExecuteAppRestart(); // Try restarting ame
                }
            }
        },
        {
            NoticeType.PluginsUpdatePending,
            new NoticeViewModel()
            {
                Closable = false,
                Severity = InfoBarSeverity.Informational,
                TitleKey = "/SharedStrings/Plugins/Updates/Headers/Downloading",
                MessageKey = "/SharedStrings/Plugins/Updates/Headers/Preparing",
                ShowProgress = true,
                ProgressValue = 0
            }
        },
        {
            NoticeType.Update, new NoticeViewModel()
            {
                Closable = false,
                Severity = InfoBarSeverity.Informational,
                TitleKey = "/SharedStrings/Updates/NewUpdateFound",
                MessageKey = "/SharedStrings/Updates/NewUpdateMessage",
                ActionContentKey = "/SharedStrings/Buttons/Updates/Install",
                Action = async void () =>
                {
                    await InstallUpdates(true);
                }
                // TODO: visibility via CanShowUpdateBar
            }
        },
        {
            NoticeType.UpdateDownloading,
            new NoticeViewModel()
            {
                Closable = false,
                Severity = InfoBarSeverity.Informational,
                TitleKey = "/SharedStrings/Updates/Headers/Downloading",
                MessageKey = "/SharedStrings/Updates/Statuses/Downloading",
                ShowProgress = true,
                ProgressValue = 0
            }
        },
        {
            NoticeType.PluginsInstall, new NoticeViewModel()
            {
                Closable = false,
                Severity = InfoBarSeverity.Informational,
                TitleKey = "/SharedStrings/Updates/PluginInstall/Title",
                MessageKey = "/SharedStrings/Updates/PluginInstall/Message",
                ActionContentKey = "/SharedStrings/Updates/PluginInstall/Action",
                Action = async void () =>
                {
                    // Mark as handled
                    Interfacing.IsExitPending = true;

                    // Run shutdown tasks
                    await ShutdownController.ExecuteAllTasks();

                    // Restart Amethyst now
                    Logger.Info("Update invoked: trying to restart the app...");
                    await Interfacing.ExecuteAppRestart(); // Try restarting ame
                }
            }
        },
        {
            NoticeType.PluginsUninstall, new NoticeViewModel()
            {
                Closable = false,
                Severity = InfoBarSeverity.Informational,
                TitleKey = "/SharedStrings/Updates/PluginUninstall/Title",
                MessageKey = "/SharedStrings/Updates/PluginUninstall/Message",
                ActionContentKey = "/SharedStrings/Updates/PluginUninstall/Action",
                Action = async void () =>
                {
                    // Mark as handled
                    Interfacing.IsExitPending = true;

                    // Run shutdown tasks
                    await ShutdownController.ExecuteAllTasks();

                    // Restart Amethyst now
                    Logger.Info("Update invoked: trying to restart the app...");
                    await Interfacing.ExecuteAppRestart(); // Try restarting ame
                }
            }
        },
        {
            NoticeType.Reload, new NoticeViewModel()
            {
                Closable = false,
                Severity = InfoBarSeverity.Warning,
                TitleKey = "/DevicesPage/Devices/Reload/Title",
                MessageKey = "/DevicesPage/Devices/Reload/Content",
                ActionContentKey = "/DevicesPage/Devices/Reload/Restart",
                Action = async void () =>
                {
                    Logger.Info("Reload has been invoked: turning trackers off...");

                    // Play a sound
                    AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

                    // Mark trackers as inactive
                    Interfacing.AppTrackersInitialized = false;
                    if (Shared.General.ToggleTrackersButton is not null)
                        Shared.General.ToggleTrackersButton.IsChecked = false;

                    Logger.Info("Reload has been invoked: setting up exit flags...");

                    // Mark exiting as true
                    Interfacing.IsExitingNow = true;
                    await Task.Delay(50);

                    /* Restart app */

                    // Literals
                    Logger.Info("Reload has been invoked: trying to restart the app...");

                    // Restart and exit with code 0
                    await Interfacing.ExecuteAppRestart();

                    // Still here?
                    Logger.Fatal(new InvalidDataException("App will not be restarted due to caller process identification error."));

                    Interfacing.ShowToast(
                        Interfacing.LocalizedJsonString("/SharedStrings/Toasts/RestartFailed/Title"),
                        Interfacing.LocalizedJsonString("/SharedStrings/Toasts/RestartFailed"));

                    Interfacing.ShowServiceToast(
                        Interfacing.LocalizedJsonString("/SharedStrings/Toasts/RestartFailed/Title"),
                        Interfacing.LocalizedJsonString("/SharedStrings/Toasts/RestartFailed"));
                }
            }
        },
        { NoticeType.NoticeInfo, new NoticeViewModel() },
        {
            NoticeType.Emulation, new NoticeViewModel()
            {
                Closable = false,
                Severity = InfoBarSeverity.Informational,
                TitleKey = "/Main/InfoBars/Emulation/Title",
                MessageKey = "/Main/InfoBars/Emulation/Message",
                GetShow = () => AppData.Settings.Trackers.Any(x => x.Role is TrackerType.TrackerHead && x.IsActive) &&
                                AppPlugins.CurrentServiceEndpoint?.HeadsetPoseInternal?.Orientation is not null
            }
        },
        {
            NoticeType.Playback, new NoticeViewModel()
            {
                Closable = false,
                Severity = InfoBarSeverity.Informational,
                MessageKey = "/Main/InfoBars/Playback/Message",
                ActionContentKey = "/Main/InfoBars/Playback/Stop",
                Action = () =>
                {
                    AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
                    Interfacing.ReplayManager.Cancel();
                },
                GetShow = () => Interfacing.ReplayManager.IsPlaying,
                GetTitle = () => "/Main/InfoBars/Playback/Title".Localized()
                    .Format(string.IsNullOrEmpty(Interfacing.ReplayManager.RecordingName) ? "" : Interfacing.ReplayManager.RecordingName)
            }
        },
        { NoticeType.Plugin, new NoticeViewModel() },
        {
            NoticeType.RelayActive, new NoticeViewModel()
            {
                Closable = false,
                Severity = InfoBarSeverity.Informational,
                TitleKey = "/Main/Info/Titles/Relay/Title",
                MessageKey = "/Main/Info/Titles/Relay/Message",
                ActionContentKey = "/Main/Info/Titles/Relay/Action",
                Action = () =>
                {
                    // Navigate to the settings page
                    Shared.Main.MainNavigationView.SelectedItem =
                        Shared.Main.MainNavigationView.MenuItems[1];

                    Shared.Main.NavigateToPage("settings",
                        new EntranceNavigationTransitionInfo());
                },
                GetShow = () => Interfacing.IsRelaySenderMode
            }
        },
        {
            NoticeType.Testing, new NoticeViewModel()
            {
                IsOpen = !Debugger.IsAttached,
                Closable = false,
                Severity = InfoBarSeverity.Error,
                IconSource = new SymbolIconSource() { Symbol = Symbol.Warning },
                Title = "This is a technical preview version of Amethyst.",
                Message = "Please report any bugs or inconsistencies you encounter." +
                          (AppData.VersionString.Internal.StartsWith("AZ") ? string.Empty : $" ID: {AppData.VersionString.Internal}"),
                ActionContent = "Discord",
                Action = () => TopLevel.GetTopLevel(Shared.Main.Window)?.Launcher.LaunchUriAsync("https://discord.gg/YBQCRDG".ToUri())
            }
        },
        {
            NoticeType.Debug, new NoticeViewModel()
            {
                IsOpen = Debugger.IsAttached,
                Closable = false,
                Severity = InfoBarSeverity.Warning,
                Title = "Debugger attached.",
                Message = "To evaluate application commands, double tap the large icon on the Info page." +
                          (AppData.VersionString.Internal.StartsWith("AZ") ? string.Empty : $" ID: {AppData.VersionString.Internal}")
            }
        },
    };

    #endregion

    #region Methods

    private static Task<bool> InstallUpdates(bool reopen = false, bool force = false)
    {
        try
        {
            if (reopen && OperatingSystem.IsWindows())
            {
                // Register the active instance of the application for restart in the update method
                var result = RelaunchHelper.RegisterApplicationRestart(null, RelaunchHelper.RestartFlags.NONE);
                if (result is not 0) Logger.Error($"RegisterApplicationRestart error! Result: {result}");
            }

            // Mark exit actions as handled
            Interfacing.IsExitHandled = true;
            Shared.Main.UpdateInfoBar.IsOpen = false;

            Shared.Main.UpdateDownloadingInfoBar.IsIndeterminate = true;
            Shared.Main.UpdateDownloadingInfoBar.Message =
                Interfacing.LocalizedJsonString("/SharedStrings/Updates/Headers/Preparing");

            Shared.Main.UpdateDownloadingInfoBar.IsOpen = true;

            // Mark as working
            // ISystemShell.Instance.SetTaskBarState(TaskbarProgressBarState.Indeterminate);

            // TODO
        }
        catch (Exception ex)
        {
            Logger.Error(new Exception($"Update failed, an exception occurred. Message: {ex.Message}"));
            Interfacing.ShowToast(
                Interfacing.LocalizedJsonString("/SharedStrings/Updates/Statuses/Error"), ex.Message);

            Shared.Main.UpdateInfoBar.IsOpen = false;
        }

        // ISystemShell.Instance.FlashTaskBarState(TaskbarProgressBarState.Error);

        // TODO

        Interfacing.IsExitHandled = false;
        return Task.FromResult(false); // Should exit before
    }

    public void Refresh()
    {
        if (Dispatcher.UIThread.CheckAccess())
            OnPropertyChanged(propertyName: null);
        else
            Dispatcher.UIThread.Post(() => OnPropertyChanged(propertyName: null));
    }

    #endregion
}

public partial class NoticeViewModel : ObservableObject
{
    #region Auto-Properties

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Show))]
    public partial bool IsOpen { get; set; }

    [ObservableProperty] public partial InfoBarSeverity Severity { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    public partial string TitleKey { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Message))]
    public partial string MessageKey { get; set; }

    [ObservableProperty] public partial bool Closable { get; set; }
    [ObservableProperty] public partial bool ShowProgress { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressValid))]
    [NotifyPropertyChangedFor(nameof(IsIndeterminate))]
    public partial int ProgressValue { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionContent))]
    [NotifyPropertyChangedFor(nameof(ActionValid))]
    public partial string ActionContentKey { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionValid))]
    public partial Action Action { get; set; }

    [ObservableProperty] public partial IconSource IconSource { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Show))]
    public partial Func<bool> GetShow { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    public partial Func<string> GetTitle { get; set; }

    #endregion

    #region Get-only Properties

    public bool ProgressValid => ProgressValue is >= 0 and <= 100;
    public bool ActionValid => Action is not null && !string.IsNullOrEmpty(ActionContent);

    #endregion

    #region Computed Properties

    public bool IsIndeterminate
    {
        get => !ProgressValid;
        set => ProgressValue = value ? -1 : 0;
    }

    public string Title
    {
        get => GetTitle?.Invoke() ?? (string.IsNullOrEmpty(field) ? TitleKey.Localized() : field);
        set
        {
            field = value;
            OnPropertyChanged();
        }
    }

    public string Message
    {
        get => string.IsNullOrEmpty(field) ? MessageKey.Localized() : field;
        set
        {
            field = value;
            OnPropertyChanged();
        }
    }

    public string ActionContent
    {
        get => string.IsNullOrEmpty(field) ? ActionContentKey.Localized() : field;
        set
        {
            field = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ActionValid));
        }
    }

    public bool Show => IsOpen || (GetShow?.Invoke() ?? false);

    #endregion

    #region Commands

    [RelayCommand]
    private void RunAction()
    {
        Action?.Invoke();
    }

    #endregion
}

public enum NoticeType
{
    PluginsUpdate,
    PluginsUpdatePending,
    Update,
    UpdateDownloading,
    PluginsInstall,
    PluginsUninstall,
    Reload,
    NoticeInfo,
    Emulation,
    Playback,
    Plugin,
    RelayActive,
    Testing,
    Debug
}
