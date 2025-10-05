using Amethyst.Classes;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;

namespace Amethyst.Views.General;

public partial class OffsetsView : UserControl
{
    private GeneralViewModel Context => DataContext as GeneralViewModel;
    
    public IEnumerable<AppTracker> EnabledTrackers =>
        Design.IsDesignMode ?
            [
                new AppTracker(),
                new AppTracker(),
                new AppTracker()
            ] :
            AppData.Settings.TrackersVector.Where(x => x.IsActive);

    public OffsetsView()
    {
        InitializeComponent();
    }
    
    private void OffsetsControlPivot_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // // Don't even care if we're not set up yet
        // if (!((sender as Pivot)?.IsLoaded ?? false)) return;
        //
        // if (_offsetsPageNavigated)
        // {
        //     // The last item
        //     if (((Pivot)sender).SelectedIndex == ((Pivot)sender).Items.Count - 1)
        //         AppSounds.PlayAppSound(_previousOffsetPageIndex == 0 ? AppSounds.AppSoundType.MovePrevious : AppSounds.AppSoundType.MoveNext);
        //
        //     // The first item
        //     else if (((Pivot)sender).SelectedIndex == 0)
        //         AppSounds.PlayAppSound(_previousOffsetPageIndex == ((Pivot)sender).Items.Count - 1 ?
        //             AppSounds.AppSoundType.MoveNext :
        //             AppSounds.AppSoundType.MovePrevious);
        //
        //     // Default
        //     else
        //         AppSounds.PlayAppSound(((Pivot)sender).SelectedIndex > _previousOffsetPageIndex ?
        //             AppSounds.AppSoundType.MoveNext :
        //             AppSounds.AppSoundType.MovePrevious);
        // }
        //
        // // Cache
        // _previousOffsetPageIndex = ((Pivot)sender).SelectedIndex;
        // _offsetsPageNavigated = true;
    }
    
    private void DiscardOffsetsButton_Click(object sender, RoutedEventArgs e)
    {
        Context.OnOffsetsClosing?.Invoke(this, false);
    }

    private void SaveOffsetsButton_Click(object sender, RoutedEventArgs e)
    {
        Context.OnOffsetsClosing?.Invoke(this, true);
    }
}
