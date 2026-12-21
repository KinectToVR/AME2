using System.ComponentModel;
using Amethyst.Classes;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Amethyst.Views.General;

public partial class OffsetsView : UserControl, INotifyPropertyChanged
{
    private bool _offsetsPageNavigated;
    private int _previousOffsetPageIndex;
    private GeneralViewModel Context => DataContext as GeneralViewModel;

    public new event PropertyChangedEventHandler PropertyChanged;

    public IEnumerable<AppTracker> EnabledTrackers =>
        Design.IsDesignMode ?
            [
                new AppTracker(),
                new AppTracker(),
                new AppTracker()
            ] :
            AppData.Settings.TrackersVector.Where(x => x.IsActive).ToList();

    public OffsetsView()
    {
        InitializeComponent();
        AppData.Settings.PropertyChanged += (_, args) =>
        {
            if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName == nameof(AppSettings.TrackersVector))
                Refresh();
        };
    }

    public void Refresh()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(EnabledTrackers)));
    }

    private void OffsetsValueChanged(object sender, NumericUpDownValueChangedEventArgs e)
    {
        if (sender is not NumericUpDown { IsLoaded: true } box) return;
        if (e.NewValue is null)
        {
            box.Value = 0;
            return;
        }

        if (e.OldValue is not null && e.OldValue != e.NewValue)
            AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
    }

    private void OffsetsControlPivot_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not TabControl { IsLoaded: true } tab) return;

        if (_offsetsPageNavigated && tab.SelectedIndex >= 0)
        {
            if (tab.SelectedIndex == tab.ItemCount - 1)
                AppSounds.PlayAppSound(_previousOffsetPageIndex == 0 ? AppSounds.AppSoundType.MovePrevious : AppSounds.AppSoundType.MoveNext);
            else if (tab.SelectedIndex == 0)
                AppSounds.PlayAppSound(_previousOffsetPageIndex == tab.ItemCount - 1 ? AppSounds.AppSoundType.MoveNext : AppSounds.AppSoundType.MovePrevious);
            else
                AppSounds.PlayAppSound(tab.SelectedIndex > _previousOffsetPageIndex ? AppSounds.AppSoundType.MoveNext : AppSounds.AppSoundType.MovePrevious);
        }

        _previousOffsetPageIndex = tab.SelectedIndex;
        _offsetsPageNavigated = true;
    }

    private void DiscardOffsetsButton_Click(object sender, RoutedEventArgs e)
    {
        Context?.OnOffsetsClosing?.Invoke(this, false);
    }

    private void SaveOffsetsButton_Click(object sender, RoutedEventArgs e)
    {
        Context?.OnOffsetsClosing?.Invoke(this, true);
    }
}
