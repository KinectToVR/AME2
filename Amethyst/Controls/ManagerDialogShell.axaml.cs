using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Styling;

namespace Amethyst.Controls;

/// <summary>
///     Shared Master-Detail shell used by Amethyst's pickers, configurators,
///     and manager dialogs (JointSourcePicker, SmartPresetConfigurator,
///     DeviceConfiguratorView, HandoffManagerView, etc.). Provides the
///     ReplayManager / InputActions visual grammar in one place: flush-left
///     primary list card, optional macOS-style sliding secondary column, and
///     a right-hand preview/action pane with a 26px header and empty state.
/// </summary>
public partial class ManagerDialogShell : UserControl
{
    public static readonly StyledProperty<bool> ShowPrimaryColumnProperty =
        AvaloniaProperty.Register<ManagerDialogShell, bool>(nameof(ShowPrimaryColumn), true);

    public static readonly StyledProperty<double> PrimaryWidthProperty =
        AvaloniaProperty.Register<ManagerDialogShell, double>(nameof(PrimaryWidth), 200);

    public static readonly StyledProperty<double> SecondaryWidthProperty =
        AvaloniaProperty.Register<ManagerDialogShell, double>(nameof(SecondaryWidth), 195);

    public static readonly StyledProperty<bool> IsSecondaryOpenProperty =
        AvaloniaProperty.Register<ManagerDialogShell, bool>(nameof(IsSecondaryOpen));

    public static readonly StyledProperty<object> PrimaryHeaderContentProperty =
        AvaloniaProperty.Register<ManagerDialogShell, object>(nameof(PrimaryHeaderContent));

    public static readonly StyledProperty<object> PrimaryListContentProperty =
        AvaloniaProperty.Register<ManagerDialogShell, object>(nameof(PrimaryListContent));

    public static readonly StyledProperty<object> PrimaryFooterContentProperty =
        AvaloniaProperty.Register<ManagerDialogShell, object>(nameof(PrimaryFooterContent));

    public static readonly StyledProperty<object> SecondaryHeaderContentProperty =
        AvaloniaProperty.Register<ManagerDialogShell, object>(nameof(SecondaryHeaderContent));

    public static readonly StyledProperty<object> SecondaryListContentProperty =
        AvaloniaProperty.Register<ManagerDialogShell, object>(nameof(SecondaryListContent));

    public static readonly StyledProperty<bool> ShowDetailHeaderProperty =
        AvaloniaProperty.Register<ManagerDialogShell, bool>(nameof(ShowDetailHeader), true);

    public static readonly StyledProperty<string> DetailTitleProperty =
        AvaloniaProperty.Register<ManagerDialogShell, string>(nameof(DetailTitle), string.Empty);

    public static readonly StyledProperty<string> DetailSubtitleProperty =
        AvaloniaProperty.Register<ManagerDialogShell, string>(nameof(DetailSubtitle), string.Empty);

    public static readonly StyledProperty<object> DetailHeaderContentProperty =
        AvaloniaProperty.Register<ManagerDialogShell, object>(nameof(DetailHeaderContent));

    public static readonly StyledProperty<object> DetailHeaderActionProperty =
        AvaloniaProperty.Register<ManagerDialogShell, object>(nameof(DetailHeaderAction));

    public static readonly StyledProperty<object> DetailSubHeaderContentProperty =
        AvaloniaProperty.Register<ManagerDialogShell, object>(nameof(DetailSubHeaderContent));

    public static readonly StyledProperty<object> DetailContentProperty =
        AvaloniaProperty.Register<ManagerDialogShell, object>(nameof(DetailContent));

    public static readonly StyledProperty<bool> HasSelectionProperty =
        AvaloniaProperty.Register<ManagerDialogShell, bool>(nameof(HasSelection), true);

    public static readonly StyledProperty<string> EmptyStateGlyphProperty =
        AvaloniaProperty.Register<ManagerDialogShell, string>(nameof(EmptyStateGlyph), "\uE707");

    public static readonly StyledProperty<string> EmptyStateTextProperty =
        AvaloniaProperty.Register<ManagerDialogShell, string>(nameof(EmptyStateText), string.Empty);

    private CancellationTokenSource _detailFadeCts;

    public ManagerDialogShell()
    {
        InitializeComponent();
        UpdateSecondaryHostWidth();
        Unloaded += OnUnloaded;
    }

    public bool ShowPrimaryColumn
    {
        get => GetValue(ShowPrimaryColumnProperty);
        set => SetValue(ShowPrimaryColumnProperty, value);
    }

    public double PrimaryWidth
    {
        get => GetValue(PrimaryWidthProperty);
        set => SetValue(PrimaryWidthProperty, value);
    }

    public double SecondaryWidth
    {
        get => GetValue(SecondaryWidthProperty);
        set => SetValue(SecondaryWidthProperty, value);
    }

    public bool IsSecondaryOpen
    {
        get => GetValue(IsSecondaryOpenProperty);
        set => SetValue(IsSecondaryOpenProperty, value);
    }

    public object PrimaryHeaderContent
    {
        get => GetValue(PrimaryHeaderContentProperty);
        set => SetValue(PrimaryHeaderContentProperty, value);
    }

    public object PrimaryListContent
    {
        get => GetValue(PrimaryListContentProperty);
        set => SetValue(PrimaryListContentProperty, value);
    }

    public object PrimaryFooterContent
    {
        get => GetValue(PrimaryFooterContentProperty);
        set => SetValue(PrimaryFooterContentProperty, value);
    }

    public object SecondaryHeaderContent
    {
        get => GetValue(SecondaryHeaderContentProperty);
        set => SetValue(SecondaryHeaderContentProperty, value);
    }

    public object SecondaryListContent
    {
        get => GetValue(SecondaryListContentProperty);
        set => SetValue(SecondaryListContentProperty, value);
    }

    public bool ShowDetailHeader
    {
        get => GetValue(ShowDetailHeaderProperty);
        set => SetValue(ShowDetailHeaderProperty, value);
    }

    public string DetailTitle
    {
        get => GetValue(DetailTitleProperty);
        set => SetValue(DetailTitleProperty, value);
    }

    public string DetailSubtitle
    {
        get => GetValue(DetailSubtitleProperty);
        set => SetValue(DetailSubtitleProperty, value);
    }

    public object DetailHeaderContent
    {
        get => GetValue(DetailHeaderContentProperty);
        set => SetValue(DetailHeaderContentProperty, value);
    }

    public object DetailHeaderAction
    {
        get => GetValue(DetailHeaderActionProperty);
        set => SetValue(DetailHeaderActionProperty, value);
    }

    public object DetailSubHeaderContent
    {
        get => GetValue(DetailSubHeaderContentProperty);
        set => SetValue(DetailSubHeaderContentProperty, value);
    }

    public object DetailContent
    {
        get => GetValue(DetailContentProperty);
        set => SetValue(DetailContentProperty, value);
    }

    public bool HasSelection
    {
        get => GetValue(HasSelectionProperty);
        set => SetValue(HasSelectionProperty, value);
    }

    public string EmptyStateGlyph
    {
        get => GetValue(EmptyStateGlyphProperty);
        set => SetValue(EmptyStateGlyphProperty, value);
    }

    public string EmptyStateText
    {
        get => GetValue(EmptyStateTextProperty);
        set => SetValue(EmptyStateTextProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsSecondaryOpenProperty || change.Property == SecondaryWidthProperty)
            UpdateSecondaryHostWidth();
        else if (change.Property == DetailContentProperty ||
                 change.Property == DetailTitleProperty ||
                 (change.Property == HasSelectionProperty && HasSelection))
            _ = AnimateDetailFadeAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        CancelDetailFade();
        if (DetailContentHost is not null)
            DetailContentHost.Opacity = 1.0;
    }

    private void CancelDetailFade()
    {
        var cts = _detailFadeCts;
        _detailFadeCts = null;
        if (cts is null) return;

        try { cts.Cancel(); } catch { /* ignore */ }
        cts.Dispose();
    }

    private async Task AnimateDetailFadeAsync()
    {
        if (!IsLoaded || !HasSelection || DetailContentHost is null) return;

        CancelDetailFade();
        var cts = new CancellationTokenSource();
        _detailFadeCts = cts;

        var host = DetailContentHost;
        var animation = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(150),
            Easing = new CubicEaseOut(),
            FillMode = FillMode.Forward,
            Children =
            {
                new KeyFrame
                {
                    Cue = new Cue(0.0),
                    Setters = { new Setter(OpacityProperty, 0.0) }
                },
                new KeyFrame
                {
                    Cue = new Cue(1.0),
                    Setters = { new Setter(OpacityProperty, 1.0) }
                }
            }
        };

        try
        {
            await animation.RunAsync(host, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Superseded or unloaded
        }
        catch (Exception)
        {
            // Headless-safe fallback
        }
        finally
        {
            if (!cts.IsCancellationRequested)
                host.Opacity = 1.0;
        }
    }

    private void UpdateSecondaryHostWidth()
    {
        if (SecondaryHost is null) return;
        SecondaryHost.Width = IsSecondaryOpen ? SecondaryWidth : 0;
    }
}
