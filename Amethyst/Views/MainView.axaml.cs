using Amethyst.MVVM;
using Amethyst.Pages;
using Amethyst.Services;
using Amethyst.Utils;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using FluentAvalonia.Core;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Navigation;
using FluentAvalonia.UI.Windowing;

namespace Amethyst.Views;

public partial class MainView : UserControl
{
    private bool _isDesktop;

    public MainView()
    {
        Logger.Info($"Constructing a new {GetType()}...");
        Logger.Info("Initializing shared XAML components...");

        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        ClipboardService.Owner = TopLevel.GetTopLevel(this);
        _isDesktop = TopLevel.GetTopLevel(this) is Window;

        var vm = new MainPageViewModelBase();
        FrameView.NavigationPageFactory = new NavigationFactory(vm);
        NavigationService.Instance.SetFrame(FrameView);
        // NavigationService.Instance.SetOverlayHost(OverlayHost);

        // On desktop, the window will call this during the splashscreen
        if (e.Root is AppWindow aw)
        {
            (aw.SplashScreen as MainAppSplashScreen).InitApp += () =>
            {
                InitializeNavigationPages();
            };
        }
        else
        {
            InitializeNavigationPages();
        }

        FrameView.Navigated += OnFrameViewNavigated;
        NavView.ItemInvoked += OnNavigationViewItemInvoked;
        NavView.BackRequested += OnNavigationViewBackRequested;
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);

        if (VisualRoot is AppWindow aw)
        {
            TitleBarHost.ColumnDefinitions[3].Width = new GridLength(aw.TitleBar.RightInset, GridUnitType.Pixel);
        }
    }

    public void InitializeNavigationPages()
    {
        var mainPages = new List<string> { "Home", "Settings", "Devices", "Info" }
            .Select(x => new MainPageViewModelBase { Tag = x, NavHeader = x, IconKey = $"{x}Icon" });
        var footerPages = new List<string> { "Plugins" }
            .Select(x => new MainPageViewModelBase { Tag = x, NavHeader = x, IconKey = $"{x}Icon", ShowsInFooter = true });

        var pages = mainPages.Concat(footerPages).ToList();

        var menuItems = new List<NavigationViewItemBase>(4);
        var footerItems = new List<NavigationViewItemBase>(2);

        Dispatcher.UIThread.Post(() =>
        {
            foreach (var pg in pages)
            {
                var nvi = new NavigationViewItem { Content = pg.NavHeader, Tag = pg, IconSource = (IconSource)this.FindResource(pg.IconKey) };

                //ToolTip.SetTip(nvi, pg.NavHeader);

                if (_isDesktop || OperatingSystem.IsBrowser())
                {
                    nvi.Classes.Add("SampleAppNav");
                }

                if (pg.ShowsInFooter)
                    footerItems.Add(nvi);
                else
                    menuItems.Add(nvi);
            }

            NavView.MenuItemsSource = menuItems;
            NavView.FooterMenuItemsSource = footerItems;

            if (_isDesktop || OperatingSystem.IsBrowser())
            {
                NavView.Classes.Add("SampleAppNav");
            }
            else
            {
                NavView.PaneDisplayMode = NavigationViewPaneDisplayMode.LeftMinimal;
            }

            var tag = (NavView.MenuItemsSource.ElementAt(0) as Control)?.Tag;
            FrameView.NavigateFromObject(tag);
        });
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        var pt = e.GetCurrentPoint(this);

        // Frame handles X1 -> BackRequested automatically, we can handle X2
        // here to enable forward navigation
        if (pt.Properties.PointerUpdateKind == PointerUpdateKind.XButton2Released)
        {
            if (FrameView.CanGoForward)
            {
                FrameView.GoForward();
                e.Handled = true;
            }
        }

        base.OnPointerReleased(e);
    }

    private void OnNavigationViewBackRequested(object sender, NavigationViewBackRequestedEventArgs e)
    {
        FrameView.GoBack();
    }

    private void OnNavigationViewItemInvoked(object sender, NavigationViewItemInvokedEventArgs e)
    {
        // Change the current selected item back to normal
        // SetNVIIcon(sender as NavigationViewItem, false);

        if (e.InvokedItemContainer is NavigationViewItem nvi)
        {
            // NavigationTransitionInfo info;

            // Keep the frame navigation when not using connected animation but suppress it
            // if we have a connected animation binding two pages
            // if (FrameView.Content is ControlsPageBase cpb &&
            //     ((cpb.TargetType == null && nvi.Tag is CoreControlsPageViewModel) ||
            //      (cpb.TargetType != null && nvi.Tag is FAControlsOverviewPageViewModel)))
            // {
            // var info = new SuppressNavigationTransitionInfo();
            // }
            // else
            // {
            var info = e.RecommendedNavigationTransitionInfo;
            // }

            NavigationService.Instance.NavigateFromContext(nvi.Tag, info);
        }
    }

    private void OnFrameViewNavigated(object sender, NavigationEventArgs e)
    {
        var page = e.Content as Control;
        var dc = page.DataContext;

        MainPageViewModelBase mainPage = null;

        if (dc is MainPageViewModelBase mpvmb)
        {
            mainPage = mpvmb;
        }

        foreach (NavigationViewItem nvi in NavView.MenuItemsSource)
        {
            if (nvi.Tag == mainPage)
            {
                NavView.SelectedItem = nvi;
                SetNVIIcon(nvi, true);
            }
            else
            {
                SetNVIIcon(nvi, false);
            }
        }

        foreach (NavigationViewItem nvi in NavView.FooterMenuItemsSource)
        {
            if (nvi.Tag == mainPage)
            {
                NavView.SelectedItem = nvi;
                SetNVIIcon(nvi, true);
            }
            else
            {
                SetNVIIcon(nvi, false);
            }
        }

        if (FrameView.BackStackDepth > 0 && !NavView.IsBackButtonVisible)
        {
            AnimateContentForBackButton(true);
        }
        else if (FrameView.BackStackDepth == 0 && NavView.IsBackButtonVisible)
        {
            AnimateContentForBackButton(false);
        }
    }

    private void SetNVIIcon(NavigationViewItem item, bool selected)
    {
        // Technically, yes you could set up binding and converters and whatnot to let the icon change
        // between filled and unfilled based on selection, but this is so much simpler 

        var t = item?.Tag;

        if (t is MainPageViewModelBase model)
            item.IconSource = this.TryFindResource(selected ? model.IconFilledKey : model.IconKey, out var value) ? (IconSource)value : null;
    }

    private async void AnimateContentForBackButton(bool show)
    {
        if (!MainWindowIcon.IsVisible)
            return;

        if (show)
        {
            var ani = new Animation
            {
                Duration = TimeSpan.FromMilliseconds(250),
                FillMode = FillMode.Forward,
                Children =
                {
                    new KeyFrame { Cue = new Cue(0d), Setters = { new Setter(MarginProperty, new Thickness(12, 4, 12, 4)) } },
                    new KeyFrame
                    {
                        Cue = new Cue(1d),
                        KeySpline = new KeySpline(0, 0, 0, 1),
                        Setters = { new Setter(MarginProperty, new Thickness(48, 4, 12, 4)) }
                    }
                }
            };

            await ani.RunAsync(MainWindowIcon);

            NavView.IsBackButtonVisible = true;
        }
        else
        {
            NavView.IsBackButtonVisible = false;

            var ani = new Animation
            {
                Duration = TimeSpan.FromMilliseconds(250),
                FillMode = FillMode.Forward,
                Children =
                {
                    new KeyFrame { Cue = new Cue(0d), Setters = { new Setter(MarginProperty, new Thickness(48, 4, 12, 4)) } },
                    new KeyFrame
                    {
                        Cue = new Cue(1d),
                        KeySpline = new KeySpline(0, 0, 0, 1),
                        Setters = { new Setter(MarginProperty, new Thickness(12, 4, 12, 4)) }
                    }
                }
            };

            await ani.RunAsync(MainWindowIcon);
        }
    }
}

public class NavigationFactory : INavigationPageFactory
{
    public NavigationFactory(MainPageViewModelBase owner)
    {
        Owner = owner;
    }

    public MainPageViewModelBase Owner { get; }

    public Control GetPage(Type srcType)
    {
        return null;
    }

    public Control GetPageFromObject(object target)
    {
        if (target is MainPageViewModelBase vm)
        {
            return vm.Tag switch
            {
                "Home" => new General(),
                "Settings" => new Settings(),
                "Devices" => new Devices(),
                "Info" => new Info(),
                "Plugins" => new Plugins(),
                _ => new UserControl { Content = new TextBlock { Text = "Not found." } }
            };
        }

        return new UserControl { Content = new TextBlock { Text = "Unknown type." } };
    }
}
