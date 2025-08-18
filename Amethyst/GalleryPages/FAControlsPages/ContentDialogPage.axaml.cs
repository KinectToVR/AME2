using Amethyst.ViewModels;
using Avalonia.Markup.Xaml;
using FluentAvalonia.UI.Controls;

namespace Amethyst.Pages;

public partial class ContentDialogPage : ControlsPageBase
{
    public ContentDialogPage()
    {
        InitializeComponent();

        DataContext = new ContentDialogPageViewModel();
        TargetType = typeof(ContentDialog);
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
