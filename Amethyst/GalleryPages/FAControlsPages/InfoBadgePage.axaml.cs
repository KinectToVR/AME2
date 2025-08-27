using Amethyst.ViewModels;
using Avalonia.Markup.Xaml;
using FluentAvalonia.UI.Controls;

namespace Amethyst.Pages;

public partial class InfoBadgePage : ControlsPageBase
{
    public InfoBadgePage()
    {
        InitializeComponent();

        DataContext = new InfoBadgePageViewModel();
        TargetType = typeof(controls1:InfoBadge);
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
