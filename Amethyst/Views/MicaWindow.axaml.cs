using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using FluentAvalonia.Styling;
using FluentAvalonia.UI.Windowing;

namespace Amethyst.Views;

public partial class MicaWindow : AppWindow
{
    public new Control Content
    {
        get => ContentInner.Content as Control;
        set => ContentInner.Content = value;
    }

    public MicaWindow()
    {
        InitializeComponent();

#if DEBUG
        this.AttachDevTools();
#endif

        if (OperatingSystem.IsWindows())
        {
            TitleBar.ExtendsContentIntoTitleBar = true;
            TitleBar.TitleBarHitTestType = TitleBarHitTestType.Complex;
        }
        else
        {
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.NoChrome;
            ExtendClientAreaTitleBarHeightHint = -1;
            SystemDecorations = SystemDecorations.BorderOnly;
        }

        if (Application.Current != null)
        {
            Application.Current.ActualThemeVariantChanged += OnActualThemeVariantChanged;
            Closed += (_, _) => Application.Current.ActualThemeVariantChanged -= OnActualThemeVariantChanged;
        }

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;

        var thm = ActualThemeVariant;
        if (IsWindows11 && thm != FluentAvaloniaTheme.HighContrastTheme)
        {
            TryEnableMicaEffect();
        }
    }

    private void OnActualThemeVariantChanged(object sender, EventArgs e)
    {
        if (!IsWindows11) return;
        if (ActualThemeVariant != FluentAvaloniaTheme.HighContrastTheme)
        {
            TryEnableMicaEffect();
        }
        else
        {
            ClearValue(BackgroundProperty);
            ClearValue(TransparencyBackgroundFallbackProperty);
        }
    }

    private void TryEnableMicaEffect()
    {
        if (OperatingSystem.IsWindows())
            Background = new SolidColorBrush(Colors.Transparent);
    }
}
