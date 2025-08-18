using Amethyst.ViewModels;
using Avalonia.Markup.Xaml;
using FluentAvalonia.UI.Controls;

namespace Amethyst.Pages;

public partial class MenuFlyoutPage : ControlsPageBase
{
    public MenuFlyoutPage()
    {
        InitializeComponent();

        TargetType = typeof(FAMenuFlyout);        
        DataContext = new MenuFlyoutPageViewModel();
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
