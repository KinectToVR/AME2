using Avalonia.Controls;
using FluentAvalonia.UI.Controls;

namespace Amethyst.Pages;

public partial class RangeSliderPage : ControlsPageBase
{
    public RangeSliderPage()
    {
        InitializeComponent();

        TargetType = typeof(RangeSlider);
    }
}
