using System.ComponentModel;
using Amethyst.Classes;
using Amethyst.Utils;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using FluentAvalonia.Styling;
using FluentAvalonia.UI.Windowing;

namespace Amethyst.Popups;

/// <summary>
///     An empty window that can be used on its own or navigated to within a Frame.
/// </summary>
public sealed partial class Host : AppWindow
{
    private bool _single;

    public Host() : this(500, 500)
    {
    }

    public Host(int width, int height)
    {
        Logger.Info($"Constructing a new {GetType()}...");
        Logger.Info("Initializing shared XAML components...");
        InitializeComponent();

        Logger.Info("Making the app window available for children views... (XAML UI Window)");
        Shared.Main.Window = this;

        Logger.Info("Applying available window backdrops...");
        TransparencyLevelHint = [WindowTransparencyLevel.Mica, WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Transparent];

        if (OperatingSystem.IsWindows())
        {
            TitleBar.ExtendsContentIntoTitleBar = true;
            TitleBar.TitleBarHitTestType = TitleBarHitTestType.Complex;
        }
        else
        {
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.Default;
            ExtendClientAreaTitleBarHeightHint = -1;
        }

        if (Application.Current is not null)
        {
            Application.Current.ActualThemeVariantChanged += OnActualThemeVariantChanged;
            Closed += (_, _) => Application.Current.ActualThemeVariantChanged -= OnActualThemeVariantChanged;
        }

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) && IsWindows11 &&
            ActualThemeVariant != FluentAvaloniaTheme.HighContrastTheme)
        {
            TryEnableMicaEffect();
        }

        // Set up
        Logger.Info("Setting up the window decoration data...");
        Title = "Amethyst";
        Width = width;
        Height = height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        Show(); // Activate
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

    private void Host_Closed(object sender, CancelEventArgs eventArgs)
    {
        eventArgs.Cancel = true;
        if (Interfacing.IsExitPending) return;

        if (!Interfacing.IsExitHandled)
            Interfacing.IsExitPending = true;

        try
        {
            BeforeSingleClose?.Invoke();
        }
        catch (Exception ex)
        {
            Logger.Warn($"BeforeSingleClose callback failed: {ex.Message}");
        }

        try
        {
            Shared.Main.NotificationManager?.Dispose();
        }
        catch (Exception)
        {
            // ignored
        }

        eventArgs.Cancel = false;
        Environment.Exit(0);
    }

    /// <summary> Optional cleanup invoked before Single-host window termination </summary>
    public Action BeforeSingleClose { get; set; }

    public bool Result { get; set; } = false;

    public bool Single
    {
        get => _single;
        set
        {
            if (_single == value) return;
            _single = value;
            if (_single) Closing += Host_Closed;
            else Closing -= Host_Closed;
        }
    }

    public new void Activate()
    {
        base.Activate();
    }
}
