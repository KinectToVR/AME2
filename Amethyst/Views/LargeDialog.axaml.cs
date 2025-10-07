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

    public LargeDialog()
    {
        InitializeComponent();
    }

    private OverlayLayer OverlayLayer => OverlayLayer.GetOverlayLayer(TopLevel.GetTopLevel(Shared.Main.Window)!);

    public Control Child
    {
        get => GetValue(ChildProperty);
        set => SetValue(ChildProperty, value);
    }

    private void InputElement_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
            Hide();
    }

    public void Show()
    {
        ContentBorder.Child = Child;
        
        _host ??= new DialogHost();
        _host.Content = this;

        OverlayLayer.Children?.Add(_host);

        if (!IsLoaded) return; // Already shown once?
        Dispatcher.UIThread.Invoke(() => Opacity = 1.0);
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
    }

    public void Hide()
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
        Dispatcher.UIThread.Invoke(async void () =>
        {
            Opacity = 0.0;
            await Task.Delay(200);
            
            ContentBorder.Child = null;

            if (_host is null) return;
            OverlayLayer.Children?.Remove(_host);
        });
    }

    private void InputElement_OnTapped(object sender, TappedEventArgs e)
    {
        Hide();
    }

    private void Control_OnLoaded(object sender, RoutedEventArgs e)
    {
        Opacity = 1.0;
    }
}
