using Amethyst.Installer.ViewModels;
using Avalonia.Controls;

namespace Amethyst.Installer.Views;

/// <summary>
///     The review step's content: a read-only summary of the confirmed
///     device and service. All state lives in
///     <see cref="GuidedSetupReviewStepViewModel" />.
/// </summary>
public sealed partial class SetupReview : UserControl
{
    public SetupReview()
    {
        InitializeComponent();
    }
}
