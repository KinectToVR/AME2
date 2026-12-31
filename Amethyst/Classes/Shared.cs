using Amethyst.Utils;
using Amethyst.ViewModels;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DesktopNotifications;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Media.Animation;
using Markdown.Avalonia;
using FluentIcons.Common;
using Symbol = FluentIcons.Common.Symbol;
using SymbolIcon = FluentIcons.Avalonia.SymbolIcon;

namespace Amethyst.Classes;

public static class Shared
{
    public static IStorageProvider Storage
    {
        get => Main.Window?.StorageProvider;
    }

    public static class Events
    {
        public delegate void RaisedEvent(object sender, EventArgs e);

        public delegate Task RequestEvent(object sender, EventArgs e);

        public static ManualResetEvent
            ReloadMainWindowEvent,
            RefreshMainWindowEvent,
            ReloadGeneralPageEvent,
            ReloadSettingsPageEvent,
            ReloadInfoPageEvent,
            ReloadPluginsPageEvent,
            ReloadVendorPagesEvent = new(false);

        public static readonly ManualResetEvent
            StartMainLoopEvent = new(false);

        public static RaisedEvent RequestJointSettingsRefreshEvent;

        public static EventHandler<bool> OnAllowNavigationChanged;
        public static EventHandler ReloadInfoBarsEvent;

        public static void RequestInterfaceReload(bool all = true)
        {
            if (!General.GeneralTabSetupFinished)
                return; // Not ready yet oof

            if (all) ReloadMainWindowEvent?.Set();

            ReloadGeneralPageEvent?.Set();
            ReloadSettingsPageEvent?.Set();
            ReloadInfoPageEvent?.Set();
            ReloadPluginsPageEvent?.Set();
            ReloadVendorPagesEvent?.Set();

            Main.Dispatcher?.Post(async void () =>
            {
                // Reload other stuff, like statuses
                AppPlugins.UpdateTrackingDevicesInterface();
                await AppPlugins.HandleDeviceRefresh(false); // Refreshes the devices page view model
            });
        }
    }

    public static class Main
    {
        // Vector of std.pair holding the Navigation Tag and the relative Navigation Page.
        public static List<(string Tag, Type Page)> Pages;

        public static MainViewModel Context;

        // Info bars
        public static NoticeViewModel PluginsUpdateInfoBar => Context?.Notices[NoticeType.PluginsUpdate];
        public static NoticeViewModel PluginsUpdatePendingInfoBar => Context?.Notices[NoticeType.PluginsUpdatePending];
        public static NoticeViewModel PluginsInstallInfoBar => Context?.Notices[NoticeType.PluginsInstall];
        public static NoticeViewModel PluginsUninstallInfoBar => Context?.Notices[NoticeType.PluginsUninstall];
        public static NoticeViewModel NoticeInfoBar => Context?.Notices[NoticeType.NoticeInfo];
        public static NoticeViewModel ReloadInfoBar => Context?.Notices[NoticeType.Reload];
        public static NoticeViewModel UpdateDownloadingInfoBar => Context?.Notices[NoticeType.UpdateDownloading];
        public static NoticeViewModel UpdateInfoBar => Context?.Notices[NoticeType.Update];

        // Main Window
        public static Mutex ApplicationMultiInstanceMutex;
        public static bool MainWindowLoaded = false;

        public static Window Window;

        public static Grid
            InterfaceBlockerGrid, MainGrid;

        public static NavigationView MainNavigationView;
        public static Frame MainContentFrame;

        public static SolidColorBrush
            AttentionBrush,
            NeutralBrush,
            CriticalBrush,
            PrimaryBrush;

        public static Flyout EulaFlyout;
        public static TextBlock EulaHeader;
        public static MarkdownScrollViewer EulaText;

        public static bool EulaFlyoutResult;
        public static readonly SemaphoreSlim EulaFlyoutClosed = new(0);
        public static INotificationManager NotificationManager;

        public static TopLevel TopLevel
        {
            get => TopLevel.GetTopLevel(Window);
        }

        public static Dispatcher Dispatcher
        {
            get => Dispatcher.UIThread;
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
            {
                AppSounds.PlayAppSound(
                    Pages.IndexOf(Pages.First(p => p.Page == page)) >=
                    Pages.IndexOf(Pages.First(p => p.Page == preNavPageType)) ?
                        AppSounds.AppSoundType.MoveNext :
                        AppSounds.AppSoundType.MovePrevious);
            }

            Interfacing.CurrentPageTag = navItemTag; // Cache the current page tag
            Interfacing.CurrentPageClass = page.FullName; // Cache the current page tag

            ReloadNavigationIcons();

            MainContentFrame.Navigate(page, null, transitionInfo);
        }

        public static void ReloadNavigationIcons()
        {
            if (Interfacing.CurrentPageClass == "Amethyst.Pages.General")
            {
                NavigationItems.NavViewGeneralButtonIcon.Symbol = Symbol.Home;
                NavigationItems.NavViewGeneralButtonIcon.IconVariant = IconVariant.Filled;
                NavigationItems.NavViewGeneralButtonIcon.Foreground = AttentionBrush;

                NavigationItems.NavViewGeneralButtonLabel.Opacity = 0.0;
                NavigationItems.NavViewGeneralButtonIcon.SetTranslateTransform();
            }
            else
            {
                NavigationItems.NavViewGeneralButtonIcon.SetTranslateTransform(0, -8);
                NavigationItems.NavViewGeneralButtonLabel.Opacity = 1.0;

                NavigationItems.NavViewGeneralButtonIcon.Foreground = NeutralBrush;
                NavigationItems.NavViewGeneralButtonIcon.Symbol = Symbol.Home;
                NavigationItems.NavViewGeneralButtonIcon.IconVariant = IconVariant.Regular;
            }

            if (Interfacing.CurrentPageClass == "Amethyst.Pages.Settings")
            {
                NavigationItems.NavViewSettingsButtonIcon.Symbol = Symbol.Settings;
                NavigationItems.NavViewSettingsButtonIcon.IconVariant = IconVariant.Filled;
                NavigationItems.NavViewSettingsButtonIcon.Foreground = AttentionBrush;

                NavigationItems.NavViewSettingsButtonLabel.Opacity = 0.0;
                NavigationItems.NavViewSettingsButtonIcon.SetTranslateTransform();
            }
            else
            {
                NavigationItems.NavViewSettingsButtonIcon.SetTranslateTransform(0, -8);
                NavigationItems.NavViewSettingsButtonLabel.Opacity = 1.0;

                NavigationItems.NavViewSettingsButtonIcon.Foreground = NeutralBrush;
                NavigationItems.NavViewSettingsButtonIcon.Symbol = Symbol.Settings;
                NavigationItems.NavViewSettingsButtonIcon.IconVariant = IconVariant.Regular;
            }

            if (Interfacing.CurrentPageClass == "Amethyst.Pages.Devices")
            {
                NavigationItems.NavViewDevicesButtonLabel.Opacity = 0.0;
                NavigationItems.NavViewDevicesButtonIcon.SetTranslateTransform();

                NavigationItems.NavViewDevicesButtonIcon.Foreground = AttentionBrush;
                NavigationItems.NavViewDevicesButtonIcon.Symbol = Symbol.PlugConnected;
                NavigationItems.NavViewDevicesButtonIcon.IconVariant = IconVariant.Filled;
            }
            else
            {
                NavigationItems.NavViewDevicesButtonIcon.SetTranslateTransform(0, -8);
                NavigationItems.NavViewDevicesButtonLabel.Opacity = 1.0;

                NavigationItems.NavViewDevicesButtonIcon.Foreground = NeutralBrush;
                NavigationItems.NavViewDevicesButtonIcon.Symbol = Symbol.PlugDisconnected;
                NavigationItems.NavViewDevicesButtonIcon.IconVariant = IconVariant.Regular;
            }

            if (Interfacing.CurrentPageClass == "Amethyst.Pages.Info")
            {
                NavigationItems.NavViewInfoButtonIcon.Symbol = Symbol.Info;
                NavigationItems.NavViewInfoButtonIcon.IconVariant = IconVariant.Filled;
                NavigationItems.NavViewInfoButtonIcon.Foreground = AttentionBrush;

                NavigationItems.NavViewInfoButtonLabel.Opacity = 0.0;
                NavigationItems.NavViewInfoButtonIcon.SetTranslateTransform();
            }
            else
            {
                NavigationItems.NavViewInfoButtonIcon.SetTranslateTransform(0, -8);
                NavigationItems.NavViewInfoButtonLabel.Opacity = 1.0;

                NavigationItems.NavViewInfoButtonIcon.Foreground = NeutralBrush;
                NavigationItems.NavViewInfoButtonIcon.Symbol = Symbol.Info;
                NavigationItems.NavViewInfoButtonIcon.IconVariant = IconVariant.Regular;
            }

            if (Interfacing.CurrentPageClass == "Amethyst.Pages.Plugins")
            {
                NavigationItems.NavViewPluginsButtonLabel.Opacity = 0.0;
                NavigationItems.NavViewPluginsButtonIcon.SetTranslateTransform();

                NavigationItems.NavViewPluginsButtonIcon.Foreground = AttentionBrush;
                NavigationItems.NavViewPluginsButtonIcon.Symbol = Symbol.PuzzlePiece;
                NavigationItems.NavViewPluginsButtonIcon.IconVariant = IconVariant.Filled;
            }
            else
            {
                NavigationItems.NavViewPluginsButtonIcon.SetTranslateTransform(0, -8);
                NavigationItems.NavViewPluginsButtonLabel.Opacity = 1.0;

                NavigationItems.NavViewPluginsButtonIcon.Foreground = NeutralBrush;
                NavigationItems.NavViewPluginsButtonIcon.Symbol = Symbol.PuzzlePiece;
                NavigationItems.NavViewPluginsButtonIcon.IconVariant = IconVariant.Regular;
            }
        }

        public class DispatcherHelper
        {
            public void TryEnqueue(Action action, DispatcherPriority priority = default)
            {
                Dispatcher.UIThread.Post(action, priority);
            }
        }

        public static class NavigationItems
        {
            public static SymbolIcon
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
        public static Button OffsetsButton;
        public static Button CalibrationButton;

        public static TextBlock
            DeviceNameLabel,
            DeviceStatusLabel,
            ErrorWhatText,
            TrackingDeviceErrorLabel,
            ToggleTrackersButtonText;

        public static Grid
            ErrorButtonsGrid;

        public static Border
            ErrorWhatGrid;

        public static ToggleButton
            ToggleFreezeButton;

        public static HyperlinkButton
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
        public static ScrollViewer PageMainScrollViewer;
    }

    public static class TeachingTips
    {
        public static class MainPage
        {
            public static TeachingTip
                InitializerTeachingTip, EndingTeachingTip;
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
