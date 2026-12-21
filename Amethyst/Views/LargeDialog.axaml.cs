using Amethyst.Classes;
using Amethyst.Utils;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Labs.Controls;
using Avalonia.Threading;

namespace Amethyst.Views;

public partial class LargeDialog : UserControl
{
    public static readonly StyledProperty<Control> ChildProperty =
        AvaloniaProperty.Register<LargeDialog, Control>(nameof(Child));

    private DialogHost _host;
    private CancellationTokenSource _hideCts;

    public LargeDialog()
    {
        InitializeComponent();
    }

    private OverlayLayer OverlayLayer =>
        Shared.Main.Window is not null && TopLevel.GetTopLevel(Shared.Main.Window) is { } topLevel
            ? OverlayLayer.GetOverlayLayer(topLevel)
            : null;

    public Control Child
    {
        get => GetValue(ChildProperty);
        set => SetValue(ChildProperty, value);
    }

    private void InputElement_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Hide();
        }
    }

    public void Show()
    {
        Dispatcher.UIThread.Invoke(() =>
        {
            _hideCts?.Cancel();
            _hideCts?.Dispose();
            _hideCts = null;

            var overlay = OverlayLayer;
            if (overlay is null) return;

            ContentBorder.Child = Child;

            _host ??= new DialogHost();
            _host.Content = this;

            if (!overlay.Children.Contains(_host))
                overlay.Children.Add(_host);

            Opacity = 1.0;
            Focus();
            AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
        });
    }

    public void Hide()
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
        Dispatcher.UIThread.Invoke(async void () =>
        {
            _hideCts?.Cancel();
            _hideCts?.Dispose();
            var cts = _hideCts = new CancellationTokenSource();

            Opacity = 0.0;
            try
            {
                await Task.Delay(200, cts.Token);
            }
            catch (TaskCanceledException)
            {
                return;
            }

            if (cts.IsCancellationRequested) return;

            ContentBorder.Child = null;
            if (_host is not null)
                OverlayLayer?.Children.Remove(_host);
        });
    }

    private void InputElement_OnTapped(object sender, TappedEventArgs e)
    {
        Hide();
    }

    private void Control_OnLoaded(object sender, RoutedEventArgs e)
    {
        Opacity = 1.0;
        Focus();
    }
}
