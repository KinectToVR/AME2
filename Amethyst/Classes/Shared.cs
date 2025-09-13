using Amethyst.Utils;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DesktopNotifications;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Media.Animation;
using FluentAvalonia.UI.Windowing;
using Markdown.Avalonia;

namespace Amethyst.Classes;

public static class Shared
{
    public static IStorageProvider Storage => Main.Window?.StorageProvider;

    public static class Events
    {
        public delegate void RaisedEvent(object sender, EventArgs e);

        public delegate Task RequestEvent(object sender, EventArgs e);

        public static ManualResetEvent
            ReloadMainWindowEvent,
            RefreshMainWindowEvent,
            ReloadGeneralPageEvent,
            ReloadSettingsPageEvent,
            ReloadDevicesPageEvent,
            ReloadInfoPageEvent,
            ReloadPluginsPageEvent,
            ReloadVendorPagesEvent = new(false);

        public static readonly ManualResetEvent
            StartMainLoopEvent = new(false);

        public static RequestEvent RequestJointSelectorExpandersCollapseEvent;
        public static RequestEvent RequestOverrideExpandersCollapseEvent;
        public static RaisedEvent RequestJointSettingsRefreshEvent;
        public static RaisedEvent RequestReloadRemoteDevicesEvent;

        public static void RequestInterfaceReload(bool all = true)
        {
            if (!General.GeneralTabSetupFinished)
                return; // Not ready yet oof

            if (all) ReloadMainWindowEvent?.Set();

            ReloadGeneralPageEvent?.Set();
            ReloadSettingsPageEvent?.Set();
            ReloadDevicesPageEvent?.Set();
            ReloadInfoPageEvent?.Set();
            ReloadPluginsPageEvent?.Set();
            ReloadVendorPagesEvent?.Set();

            Main.Dispatcher?.Post(() =>
            {
                // Reload other stuff, like statuses
                AppPlugins.UpdateTrackingDevicesInterface();
                AppPlugins.HandleDeviceRefresh(false);
            });
        }
    }

    public static class Main
    {
        public static TopLevel TopLevel => TopLevel.GetTopLevel(Window);
        
        // Vector of std.pair holding the Navigation Tag and the relative Navigation Page.
        public static List<(string Tag, Type Page)> Pages;

        // Main Window
        public static Mutex ApplicationMultiInstanceMutex;
        public static bool MainWindowLoaded = false;

        public static Window Window;
        public static AppWindow AppWindow;
        public static IntPtr AppWindowId;

        public static Dispatcher Dispatcher => Dispatcher.UIThread; // TODO

        public static Grid
            InterfaceBlockerGrid, NavigationBlockerGrid, MainGrid;

        public static NavigationView MainNavigationView;
        public static Frame MainContentFrame;
        public static TextBlock AppTitleLabel;

        public static SolidColorBrush
            AttentionBrush, NeutralBrush;

        public static ProgressBar PluginsUpdatePendingProgressBar;

        public static InfoBar
            PluginsUpdatePendingInfoBar,
            PluginsInstallInfoBar,
            PluginsUninstallInfoBar,
            PluginsUpdateInfoBar;

        public static Flyout EulaFlyout;
        public static TextBlock EulaHeader;
        public static MarkdownScrollViewer EulaText;

        public static bool EulaFlyoutResult;
        public static SemaphoreSlim EulaFlyoutClosed = new(0);
        public static INotificationManager NotificationManager; // TODO

        public class DispatcherHelper
        {
            public void TryEnqueue(Action action, DispatcherPriority priority = default)
            {
                Dispatcher.UIThread.Post(action, priority);
            }
        }

        // Navigate the main view (w/ animations)
        public static void NavigateToPage(string navItemTag,
            NavigationTransitionInfo transitionInfo)
        {
            Logger.Info($"Navigation requested! Page tag: {navItemTag}");

            var page = Pages.FirstOrDefault(p => p.Tag.Equals(navItemTag)).Page;
            var preNavPageType = MainContentFrame.CurrentSourcePageType;

            // Navigate only if the selected page isn't currently loaded
            if (page is null || preNavPageType == page) return;

            if (Pages.Any(p => p.Page == preNavPageType))
                AppSounds.PlayAppSound(
                    Pages.IndexOf(Pages.First(p => p.Page == page)) >=
                    Pages.IndexOf(Pages.First(p => p.Page == preNavPageType))
                        ? AppSounds.AppSoundType.MoveNext
                        : AppSounds.AppSoundType.MovePrevious);

            // Switch bring back the current item to the base state
            if (!string.IsNullOrEmpty(preNavPageType?.Name))
                switch (preNavPageType.FullName)
                {
                    case "Amethyst.Pages.General":
                        NavigationItems.NavViewGeneralButtonLabel.Opacity = 1.0;

                        NavigationItems.NavViewGeneralButtonIcon.Foreground = NeutralBrush;
                        NavigationItems.NavViewGeneralButtonIcon.Symbol = FluentIcons.Common.Symbol.Home;
                        break;
                    case "Amethyst.Pages.Settings":
                        NavigationItems.NavViewSettingsButtonLabel.Opacity = 1.0;

                        NavigationItems.NavViewSettingsButtonIcon.Foreground = NeutralBrush;
                        NavigationItems.NavViewSettingsButtonIcon.Symbol = FluentIcons.Common.Symbol.Settings;
                        break;
                    case "Amethyst.Pages.Devices":
                        NavigationItems.NavViewDevicesButtonLabel.Opacity = 1.0;

                        NavigationItems.NavViewDevicesButtonIcon.Foreground = NeutralBrush;
                        NavigationItems.NavViewDevicesButtonIcon.Symbol = FluentIcons.Common.Symbol.PlugDisconnected;
                        break;
                    case "Amethyst.Pages.Info":
                        NavigationItems.NavViewInfoButtonLabel.Opacity = 1.0;

                        NavigationItems.NavViewInfoButtonIcon.Foreground = NeutralBrush;
                        NavigationItems.NavViewInfoButtonIcon.Symbol = FluentIcons.Common.Symbol.Info;
                        break;
                    case "Amethyst.Pages.Plugins":
                        NavigationItems.NavViewPluginsButtonLabel.Opacity = 1.0;

                        NavigationItems.NavViewPluginsButtonIcon.Foreground = NeutralBrush;
                        NavigationItems.NavViewPluginsButtonIcon.Symbol = FluentIcons.Common.Symbol.PuzzlePiece;
                        break;
                }

            // Switch the next navview item to the active state
            if (!string.IsNullOrEmpty(page.Name))
                switch (page.FullName)
                {
                    case "Amethyst.Pages.General":
                        NavigationItems.NavViewGeneralButtonIcon.Symbol = FluentIcons.Common.Symbol.Home;
                        NavigationItems.NavViewGeneralButtonIcon.Foreground = AttentionBrush;

                        NavigationItems.NavViewGeneralButtonLabel.Opacity = 0.0;
                        break;
                    case "Amethyst.Pages.Settings":
                        NavigationItems.NavViewSettingsButtonIcon.Symbol = FluentIcons.Common.Symbol.Settings;
                        NavigationItems.NavViewSettingsButtonIcon.Foreground = AttentionBrush;

                        NavigationItems.NavViewSettingsButtonLabel.Opacity = 0.0;
                        break;
                    case "Amethyst.Pages.Devices":
                        NavigationItems.NavViewDevicesButtonLabel.Opacity = 0.0;

                        NavigationItems.NavViewDevicesButtonIcon.Foreground = AttentionBrush;
                        NavigationItems.NavViewDevicesButtonIcon.Symbol = FluentIcons.Common.Symbol.PlugConnected;
                        break;
                    case "Amethyst.Pages.Info":
                        NavigationItems.NavViewInfoButtonIcon.Symbol = FluentIcons.Common.Symbol.Info;
                        NavigationItems.NavViewInfoButtonIcon.Foreground = AttentionBrush;

                        NavigationItems.NavViewInfoButtonLabel.Opacity = 0.0;
                        break;
                    case "Amethyst.Pages.Plugins":
                        NavigationItems.NavViewPluginsButtonLabel.Opacity = 0.0;

                        NavigationItems.NavViewPluginsButtonIcon.Foreground = AttentionBrush;
                        NavigationItems.NavViewPluginsButtonIcon.Symbol = FluentIcons.Common.Symbol.PuzzlePiece; // TODO filled ones
                        break;
                }

            Interfacing.CurrentPageTag = navItemTag; // Cache the current page tag
            Interfacing.CurrentPageClass = page.FullName; // Cache the current page tag

            MainContentFrame.Navigate(page, null, transitionInfo);
        }

        public static class NavigationItems
        {
            public static FluentIcons.Avalonia.SymbolIcon
                NavViewGeneralButtonIcon,
                NavViewSettingsButtonIcon,
                NavViewDevicesButtonIcon,
                NavViewInfoButtonIcon,
                NavViewPluginsButtonIcon;

            public static TextBlock
                NavViewGeneralButtonLabel,
                NavViewSettingsButtonLabel,
                NavViewDevicesButtonLabel,
                NavViewInfoButtonLabel,
                NavViewPluginsButtonLabel;
        }
    }

    public static class General
    {
        // General Page
        public static bool GeneralTabSetupFinished = false;
        public static ToggleButton ToggleTrackersButton;
        public static ToggleSplitButton SkeletonToggleButton;
        public static CheckBox ForceRenderCheckBox;
        public static MenuFlyoutItem OffsetsButton;

        public static Button
            CalibrationButton, ServiceSettingsButton;

        public static TextBlock
            DeviceNameLabel,
            DeviceStatusLabel,
            ErrorWhatText,
            TrackingDeviceErrorLabel,
            ServerStatusLabel,
            ServerErrorLabel,
            ServerErrorWhatText,
            ForceRenderText,
            ToggleTrackersButtonText;

        public static Grid
            ErrorButtonsGrid;

        public static Border
            ErrorWhatGrid;

        public static Border
            ServerErrorWhatGrid;

        public static ToggleButton
            ToggleFreezeButton;

        public static TextBlock
            AdditionalDeviceErrorsHyperlink;

        public static Task AdditionalDeviceErrorsHyperlinkTappedEvent =
            new(() =>
            {
                // Placeholder event // async
            });
    }

    public static class Settings
    {
        // Settings Page
        public static bool SettingsTabSetupFinished = false;

        public static Button RestartButton;
        public static Grid FlipDropDownGrid;
        public static ScrollViewer PageMainScrollViewer;
        public static ToggleSwitch FlipToggle;
        public static Expander FlipDropDown;

        public static CheckBox
            ExternalFlipCheckBox,
            CheckOverlapsCheckBox;

        public static TextBlock
            SetErrorFlyoutText,
            ExternalFlipStatusLabel;

        public static StackPanel
            ExternalFlipStatusStackPanel,
            FlipDropDownContainer;
    }

    public static class Devices
    {
        // Devices Page
        public static bool DevicesTabSetupFinished = false, // On-load setup
            DevicesJointsValid = true; // Optionally no signal

        public static TextBlock
            DeviceNameLabel,
            DeviceStatusLabel,
            ErrorWhatText,
            TrackingDeviceErrorLabel;

        public static Grid
            DeviceErrorGrid,
            TrackingDeviceChangePanel,
            DevicesMainContentGridOuter,
            DevicesMainContentGridInner;

        public static Button
            SetAsOverrideButton,
            SetAsBaseButton,
            DeselectDeviceButton;

        public static TreeView DevicesTreeView;
        public static StackPanel SelectedDeviceSettingsRootLayoutPanel;

        public static void ReloadSelectedDeviceSync(bool manual, bool reconnect = false)
        {
            // Update the status here
            AppPlugins.HandleDeviceRefresh(reconnect);

            // Update GeneralPage status
            AppPlugins.UpdateTrackingDevicesInterface();

            // Overwrite the selected device if still null for some reason
            AppData.Settings.SelectedTrackingDeviceGuid ??= AppData.Settings.TrackingDeviceGuid;
            AppData.Settings.PreviousSelectedTrackingDeviceGuid ??= AppData.Settings.TrackingDeviceGuid;

            // Refresh the device MVVM
            AppPlugins.TrackingDevicesList[AppData.Settings.SelectedTrackingDeviceGuid].OnPropertyChanged();

            if (AppPlugins.IsBase(AppData.Settings.SelectedTrackingDeviceGuid))
            {
                Logger.Info($"Selected a base ({AppData.Settings.SelectedTrackingDeviceGuid})");
                SetAsOverrideButton.IsEnabled = false;
                SetAsBaseButton.IsEnabled = false;

                DeselectDeviceButton.IsVisible = false;
            }
            else if (AppPlugins.IsOverride(AppData.Settings.SelectedTrackingDeviceGuid))
            {
                Logger.Info($"Selected an override ({AppData.Settings.SelectedTrackingDeviceGuid})");
                SetAsOverrideButton.IsEnabled = false;
                SetAsBaseButton.IsEnabled = true;

                DeselectDeviceButton.IsVisible = true;
                if (!DeviceErrorGrid.IsVisible)
                    Interfacing.CurrentAppState = "overrides";
            }
            else
            {
                Logger.Info($"Selected a [none] ({AppData.Settings.SelectedTrackingDeviceGuid})");
                SetAsOverrideButton.IsEnabled = true;
                SetAsBaseButton.IsEnabled = true;

                DeselectDeviceButton.IsVisible = false;
            }
        }

        public static async Task ReloadSelectedDevice(bool manual, bool reconnect = false)
        {
            // Reload the device
            ReloadSelectedDeviceSync(manual, reconnect);
        }
    }

    public static class TeachingTips
    {
        public static class MainPage
        {
            public static TeachingTip
                InitializerTeachingTip, EndingTeachingTip;

            public static InfoBar ReloadInfoBar;
        }

        public static class GeneralPage
        {
            public static TeachingTip
                ToggleTrackersTeachingTip, StatusTeachingTip;
        }

        public static class SettingsPage
        {
            public static TeachingTip
                ManageTrackersTeachingTip,
                AutoStartTeachingTip,
                AddTrackersTeachingTip;
        }

        public static class DevicesPage
        {
            public static TeachingTip
                DevicesListTeachingTip, DeviceControlsTeachingTip;
        }

        public static class InfoPage
        {
            public static TeachingTip
                HelpTeachingTip;
        }

        public static class PluginsPage
        {
            public static TeachingTip
                ManagerTeachingTip, StoreTeachingTip;
        }
    }
}
