using Amethyst.ViewModels;
using FluentAvalonia.UI.Controls;

namespace Amethyst.Pages;

public partial class SettingsExpanderPage : ControlsPageBase
{
    public SettingsExpanderPage()
    {
        InitializeComponent();

        DataContext = new SettingsExpanderPageViewModel();
        TargetType = typeof(SettingsExpander);
    }
}
