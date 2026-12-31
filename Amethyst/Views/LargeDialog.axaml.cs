using Amethyst.Classes;
using Amethyst.Utils;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Labs.Controls;
using Avalonia.Threading;

namespace Amethyst.Views;

/// <summary>
///     Top-level modal dialog host rendered in the window's OverlayLayer
///     (same layer as ContentDialog). Supports a managed dialog stack where
///     opening a child dialog automatically suspends/hides the underlying
///     dialog until the child closes, with clean fade-in/fade-out transitions.
/// </summary>
public partial class LargeDialog : UserControl
{
    public static readonly StyledProperty<Control> ChildProperty =
        AvaloniaProperty.Register<LargeDialog, Control>(nameof(Child));

    private static readonly List<LargeDialog> ActiveStack = [];

    private DialogHost _host;
    private CancellationTokenSource _hideCts;
    private TopLevel _targetTopLevel;
    private bool _isOpen;

    public LargeDialog()
    {
        InitializeComponent();
    }

    /// <summary> Currently open dialogs in stack order (bottom to top) </summary>
    public static IReadOnlyList<LargeDialog> OpenDialogs => ActiveStack;

    /// <summary> Raised once this dialog starts closing </summary>
    public event EventHandler Closed;

    /// <summary> True while a child dialog is open above this dialog </summary>
    public bool IsSuspended { get; private set; }

    /// <summary> True while this dialog is open on the stack </summary>
    public bool IsOpen => _isOpen;

    public Control Child
    {
        get => GetValue(ChildProperty);
        set => SetValue(ChildProperty, value);
    }

    private OverlayLayer ResolveOverlayLayer(Control sourceElement = null)
    {
        var topLevel = (sourceElement is not null ? TopLevel.GetTopLevel(sourceElement) : null)
                       ?? _targetTopLevel
                       ?? (Shared.Main.Window is not null ? TopLevel.GetTopLevel(Shared.Main.Window) : null);

        if (topLevel is null) return null;
        if (!ReferenceEquals(_targetTopLevel, topLevel))
        {
            if (_targetTopLevel is not null)
                _targetTopLevel.Unloaded -= TargetTopLevel_OnUnloaded;
            _targetTopLevel = topLevel;
            _targetTopLevel.Unloaded += TargetTopLevel_OnUnloaded;
        }

        return OverlayLayer.GetOverlayLayer(topLevel);
    }

    private void TargetTopLevel_OnUnloaded(object sender, RoutedEventArgs e)
    {
        _hideCts?.Cancel();
        _hideCts?.Dispose();
        _hideCts = null;
        _isOpen = false;
        ActiveStack.Remove(this);
        ContentBorder.Child = null;
    }

    private static Transitions CreateFadeTransitions() =>
    [
        new DoubleTransition
        {
            Property = Visual.OpacityProperty,
            Duration = TimeSpan.FromMilliseconds(180),
            Easing = new CubicEaseOut()
        }
    ];

    private void SetSuspended(bool suspended)
    {
        IsSuspended = suspended;
        IsHitTestVisible = !suspended;

        ContentBorder.Transitions ??= CreateFadeTransitions();
        Backdrop.Opacity = suspended ? 0.0 : 1.0;
        ContentBorder.Opacity = suspended ? 0.0 : 1.0;

        if (!suspended) Focus();
    }

    private void InputElement_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Hide();
        }
    }

    public void Show() => Show(null);

    /// <summary>
    ///     Open this dialog on top of the active window, suspending any
    ///     underlying dialog on the stack and fading in cleanly.
    /// </summary>
    public void Show(Control sourceElement)
    {
        Dispatcher.UIThread.Invoke(() =>
        {
            _hideCts?.Cancel();
            _hideCts?.Dispose();
            _hideCts = null;

            var overlay = ResolveOverlayLayer(sourceElement);
            if (overlay is null) return;

            // Suspend the currently visible dialog beneath us so nested
            // dialogs never stack visually on top of one another.
            if (ActiveStack.Count > 0 && !ReferenceEquals(ActiveStack[^1], this))
                ActiveStack[^1].SetSuspended(true);

            ActiveStack.Remove(this);
            ActiveStack.Add(this);
            _isOpen = true;
            IsSuspended = false;
            IsHitTestVisible = true;

            ContentBorder.Child = Child;
            ContentBorder.Transitions = CreateFadeTransitions();
            ContentBorder.Opacity = 0.0;
            Backdrop.Opacity = 0.0;

            _host ??= new DialogHost();
            _host.Content = this;

            if (!overlay.Children.Contains(_host))
                overlay.Children.Add(_host);

            Dispatcher.UIThread.Post(() =>
            {
                if (!_isOpen || IsSuspended || _targetTopLevel is null || !_targetTopLevel.IsLoaded)
                    return;

                Backdrop.Opacity = 1.0;
                ContentBorder.Opacity = 1.0;
                Focus();
            }, DispatcherPriority.Render);

            AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
        });
    }

    public void Hide()
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
        Dispatcher.UIThread.Invoke(async void () =>
        {
            if (!_isOpen) return;
            _isOpen = false;
            IsHitTestVisible = false;

            ActiveStack.Remove(this);

            if (ActiveStack.Count > 0)
                ActiveStack[^1].SetSuspended(false);

            Closed?.Invoke(this, EventArgs.Empty);

            _hideCts?.Cancel();
            _hideCts?.Dispose();
            var cts = _hideCts = new CancellationTokenSource();

            ContentBorder.Transitions ??= CreateFadeTransitions();
            Backdrop.Opacity = 0.0;
            ContentBorder.Opacity = 0.0;

            try
            {
                await Task.Delay(200, cts.Token);
            }
            catch (TaskCanceledException)
            {
                return;
            }

            if (cts.IsCancellationRequested || _isOpen) return;

            ContentBorder.Child = null;
            if (_host is not null && _targetTopLevel is { IsLoaded: true })
                OverlayLayer.GetOverlayLayer(_targetTopLevel)?.Children.Remove(_host);
        });
    }

    /// <summary> Immediately close without fade delay (useful for teardown/tests) </summary>
    public void HideImmediate()
    {
        _hideCts?.Cancel();
        _hideCts?.Dispose();
        _hideCts = null;

        if (!_isOpen) return;
        _isOpen = false;
        IsHitTestVisible = false;

        ActiveStack.Remove(this);
        if (ActiveStack.Count > 0)
            ActiveStack[^1].SetSuspended(false);

        Closed?.Invoke(this, EventArgs.Empty);

        ContentBorder.Child = null;
        if (_host is not null && _targetTopLevel is { IsLoaded: true })
            OverlayLayer.GetOverlayLayer(_targetTopLevel)?.Children.Remove(_host);
    }

    private void InputElement_OnTapped(object sender, TappedEventArgs e)
    {
        Hide();
    }

    private void Control_OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_isOpen && !IsSuspended)
            Focus();
    }
}
