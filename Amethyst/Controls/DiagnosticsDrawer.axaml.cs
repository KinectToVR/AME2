using System.ComponentModel;
using System.Numerics;
using Amethyst.DesignTime;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Amethyst.Controls;

/// <summary>
///     The bottom overlay of pipeline diagnostics on the General page:
///     live per-device rates, per-tracker tracking states, and active
///     handoff overrides, all read from the engine snapshot. A 500 ms
///     DispatcherTimer refreshes the view-model only while the drawer is
///     expanded and attached; nothing runs while collapsed or detached.
/// </summary>
public partial class DiagnosticsDrawer : UserControl
{
    private const int RefreshMilliseconds = 500;

    private readonly DispatcherTimer _refreshTimer;
    private bool _isAttached;
    private int _entranceVersion;

    public DiagnosticsDrawer()
    {
        InitializeComponent();

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(RefreshMilliseconds) };
        _refreshTimer.Tick += OnRefreshTimerTick;

        // Default: the app runtime's engine. Tests replace this with a
        // stub-engine VM before attaching the control to a tree. The
        // designer gets a static sample snapshot instead; live refresh
        // and the engine are strictly runtime-only.
        ViewModel = Design.IsDesignMode
            ? DesignData.SampleDiagnostics()
            : new DiagnosticsViewModel();
    }

    /// <summary>
    ///     The diagnostics state this view renders. A styled property on
    ///     purpose: XAML bindings through it (the launcher's IsChecked,
    ///     template commands) must follow a view-model swap instead of
    ///     pinning whatever instance was current at binding activation.
    /// </summary>
    public static readonly StyledProperty<DiagnosticsViewModel> ViewModelProperty =
        AvaloniaProperty.Register<DiagnosticsDrawer, DiagnosticsViewModel>(nameof(ViewModel));

    /// <summary> The diagnostics state this view renders </summary>
    public DiagnosticsViewModel ViewModel
    {
        get => GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property != ViewModelProperty) return;

        var oldViewModel = change.GetOldValue<DiagnosticsViewModel>();
        var newViewModel = change.GetNewValue<DiagnosticsViewModel>();
        if (oldViewModel is not null) oldViewModel.PropertyChanged -= OnViewModelPropertyChanged;

        DataContext = newViewModel;
        if (newViewModel is not null)
            newViewModel.PropertyChanged += OnViewModelPropertyChanged;

        RefreshForOpening();
        UpdateRefreshTimer();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        RefreshForOpening();
        UpdateRefreshTimer();

        if (ViewModel is { IsExpanded: true })
            PlayEntranceAnimation();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;
        _entranceVersion++;
        _refreshTimer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnViewModelPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DiagnosticsViewModel.IsExpanded))
        {
            RefreshForOpening();
            UpdateRefreshTimer();

            if (ViewModel is { IsExpanded: true })
                PlayEntranceAnimation();
            else
                _entranceVersion++;
        }
        else if (e.PropertyName == nameof(DiagnosticsViewModel.AutoRefresh))
        {
            UpdateRefreshTimer();
        }
    }

    // Refresh immediately on expand/attach so the first paint is not stale.
    // Never in the designer: the sample rows are static there.
    private void RefreshForOpening()
    {
        if (Design.IsDesignMode) return;
        if (_isAttached && ViewModel is { IsExpanded: true })
            ViewModel.Refresh();
    }

    private void UpdateRefreshTimer()
    {
        if (Design.IsDesignMode) return;
        if (_isAttached && ViewModel is { IsExpanded: true, AutoRefresh: true })
            _refreshTimer.Start();
        else
            _refreshTimer.Stop();
    }

    private void PlayEntranceAnimation()
    {
        if (!_isAttached || Design.IsDesignMode) return;

        var version = ++_entranceVersion;
        Dispatcher.UIThread.Post(async () =>
        {
            if (version != _entranceVersion || !_isAttached ||
                ViewModel is not { IsExpanded: true } || !DrawerRoot.IsVisible) return;

            await DrawerRoot.EntranceAsync(0.18, new Vector2(0, 16));
        });
    }

    private void OnRefreshTimerTick(object sender, EventArgs e)
    {
        if (_isAttached && ViewModel is { IsExpanded: true, AutoRefresh: true })
            ViewModel.Refresh();
    }

    private void DismissButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
            ViewModel.IsExpanded = false;
        e.Handled = true;
    }
}
