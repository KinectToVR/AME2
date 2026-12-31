using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Amethyst.DesignTime;

/// <summary>
///     A design-mode-only switcher pinned into the page roots: one click
///     applies the next sample scenario from <see cref="DesignData" /> and
///     refreshes everything bound to the seeded stores. Runtime builds
///     hide it in the constructor, so embedding it into a page layout
///     costs nothing outside the designer.
/// </summary>
public partial class DesignSampleSwitcher : UserControl
{
    public DesignSampleSwitcher()
    {
        InitializeComponent();

        // Runtime must never see the design-sample switcher
        if (!Design.IsDesignMode)
        {
            IsVisible = false;
            return;
        }

        RefreshLabel();
    }

    private void CycleButton_OnClick(object sender, RoutedEventArgs e)
    {
        DesignData.CycleScenario();
        RefreshLabel();
    }

    private void RefreshLabel()
    {
        CycleButton.Content = $"Design sample: {DesignData.CurrentScenario}  —  click to switch";
    }
}
