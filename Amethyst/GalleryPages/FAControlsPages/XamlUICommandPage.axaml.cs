using Amethyst.ViewModels;
using Avalonia.Controls;
using FluentAvalonia.UI.Input;

namespace Amethyst.Pages;

public partial class XamlUICommandPage : ControlsPageBase
{
    public XamlUICommandPage()
    {
        InitializeComponent();

        DataContext = new StandardUICommandPageViewModel();
        TargetType = typeof(XamlUICommand);
    }

    public void CustomXamlUICommand_ExecuteRequested(XamlUICommand command, ExecuteRequestedEventArgs args)
    {
        counter++;
        this.FindControl<TextBlock>("XamlUICommandOutput").Text = $"You fired the custom command {counter} times";
    }

    int counter = 0;
}
