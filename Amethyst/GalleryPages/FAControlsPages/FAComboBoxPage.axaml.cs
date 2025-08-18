using Amethyst.ViewModels;
using Avalonia.Controls;
using FluentAvalonia.UI.Controls;

namespace Amethyst.Pages;
public partial class FAComboBoxPage : ControlsPageBase
{
    public FAComboBoxPage()
    {
        InitializeComponent();

        DataContext = new FAComboBoxPageViewModel();
        TargetType = typeof(FAComboBox);
    }
}
