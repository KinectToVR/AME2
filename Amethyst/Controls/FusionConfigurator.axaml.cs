using Amethyst.DesignTime;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Amethyst.Controls;

/// <summary>
///     The Fusion Configurator: the ordered fusion card list (Recommended
///     native handlers, host models, then Supported handlers), the source
///     device selection, and the scope selection. Applying commits in the
///     view model (a DeviceFusionRecord, or per-tracker JointFusionConfigs);
///     hosts own the Cancel button and close the panel on
///     <see cref="FusionConfiguratorViewModel.Applied" />.
/// </summary>
public partial class FusionConfigurator : UserControl
{
    public static readonly StyledProperty<FusionConfiguratorViewModel> ViewModelProperty =
        AvaloniaProperty.Register<FusionConfigurator, FusionConfiguratorViewModel>(
            nameof(ViewModel));

    public FusionConfigurator()
    {
        InitializeComponent();

        // Opened directly in the designer: fuse the sample controller
        // into the sample Kinect so the cards always have a target
        if (Design.IsDesignMode && ViewModel is null)
            ViewModel = DesignData.SampleFusionConfigurator();
    }

    /// <summary> The fusion selection state this view renders </summary>
    public FusionConfiguratorViewModel ViewModel
    {
        get => GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    private void FusionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || e.AddedItems.Count == 0) return;
        AppSounds.PlayAppSound(AppSounds.AppSoundType.MoveNext);
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        this.FindAncestorOfType<Views.LargeDialog>()?.Hide();
    }
}
