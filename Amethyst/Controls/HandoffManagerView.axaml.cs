using Amethyst.DesignTime;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Amethyst.Controls;

/// <summary>
///     Tracking Handoff Manager hosted in <see cref="Amethyst.Views.LargeDialog" />
///     (launched from Settings -> Tracking Output). Reuses the unified
///     <see cref="JointSourcePicker" /> in SingleJointOnly mode for selecting
///     each rule's auxiliary optical/fused joint source.
/// </summary>
public partial class HandoffManagerView : UserControl
{
    public static readonly StyledProperty<HandoffManagerViewModel> ViewModelProperty =
        AvaloniaProperty.Register<HandoffManagerView, HandoffManagerViewModel>(
            nameof(ViewModel));

    public HandoffManagerView()
    {
        InitializeComponent();

        if (Design.IsDesignMode && ViewModel is null)
            ViewModel = DesignData.SampleHandoffManager();
        else if (!Design.IsDesignMode && ViewModel is null)
            ViewModel = new HandoffManagerViewModel();
    }

    public HandoffManagerViewModel ViewModel
    {
        get => GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    private void AuxiliarySourceButton_Click(object sender, RoutedEventArgs e)
    {
        var item = (sender as Control)?.DataContext as HandoffRuleItem ?? ViewModel?.SelectedRule;
        if (item is null || sender is not Control button) return;

        var picker = new JointSourcePicker
        {
            DataContext = new JointSourcePickerViewModel(
                item.Rule.AuxiliarySource, item.SetAuxiliarySource)
        };
        var dialog = new Views.LargeDialog { Child = picker };
        dialog.Show(button);
    }

    private void DeviceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count > 0 && e.RemovedItems.Count > 0)
            AppSounds.PlayAppSound(AppSounds.AppSoundType.MoveNext);
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        this.FindAncestorOfType<Views.LargeDialog>()?.Hide();
    }
}
