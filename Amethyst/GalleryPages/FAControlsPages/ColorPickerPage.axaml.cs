using Amethyst.ViewModels;
using Avalonia.Markup.Xaml;
using FluentAvalonia.UI.Controls;

namespace Amethyst.Pages;

public partial class ColorPickerPage : ControlsPageBase
{
    public ColorPickerPage()
    {
        InitializeComponent();

        DataContext = new ColorPickerPageViewModel();
        TargetType = typeof(FAColorPicker);
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
