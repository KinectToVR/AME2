using Amethyst.DesignTime;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Amethyst.Controls;

/// <summary>
///     The profile management dialog built on <see cref="ManagerDialogShell" />:
///     browse stored profiles, rename custom profiles inline, switch, delete,
///     duplicate the current setup, or launch the guided setup for a new profile.
///     Hosts open this inside a <see cref="Amethyst.Views.LargeDialog" />; all
///     state lives in <see cref="ProfilesViewModel" />.
/// </summary>
public partial class ProfilesView : UserControl
{
    private ProfilesViewModel _viewModel;
    private bool _suppressSelectionSound;
    private bool _syncingSelection;

    public ProfilesView()
    {
        InitializeComponent();

        // Opened directly in the designer: list the seeded
        // sample profiles instead of nothing
        if (Design.IsDesignMode && ViewModel is null)
            ViewModel = DesignData.SampleProfiles();
    }

    /// <summary> The profile management state this view renders </summary>
    public ProfilesViewModel ViewModel
    {
        get => _viewModel;
        set
        {
            if (_viewModel is not null)
                _viewModel.PropertyChanged -= ViewModel_PropertyChanged;

            _suppressSelectionSound = true;
            _viewModel = value;
            DataContext = value;

            if (_viewModel is not null)
                _viewModel.PropertyChanged += ViewModel_PropertyChanged;

            SyncListBoxSelectionFromViewModel();
            _suppressSelectionSound = false;
        }
    }

    private void ViewModel_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or nameof(ProfilesViewModel.SelectedProfile))
            SyncListBoxSelectionFromViewModel();
    }

    private void SyncListBoxSelectionFromViewModel()
    {
        if (_syncingSelection) return;
        _syncingSelection = true;
        try
        {
            var selected = _viewModel?.SelectedProfile;
            if (selected is null)
            {
                ProfilesListBox.SelectedItem = null;
                RelayProfileListBox.SelectedItem = null;
            }
            else if (selected.IsRelaySender)
            {
                ProfilesListBox.SelectedItem = null;
                RelayProfileListBox.SelectedItem = selected;
            }
            else
            {
                RelayProfileListBox.SelectedItem = null;
                ProfilesListBox.SelectedItem = selected;
            }
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    private void ProfilesListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection) return;
        if (ProfilesListBox.SelectedItem is ProfileCardViewModel card)
        {
            _syncingSelection = true;
            try
            {
                RelayProfileListBox.SelectedItem = null;
                if (_viewModel is not null)
                    _viewModel.SelectedProfile = card;
            }
            finally
            {
                _syncingSelection = false;
            }

            if (!_suppressSelectionSound && IsLoaded && e.AddedItems.Count > 0)
                AppSounds.PlayAppSound(AppSounds.AppSoundType.MoveNext);
        }
    }

    private void RelayProfileListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection) return;
        if (RelayProfileListBox.SelectedItem is ProfileCardViewModel card)
        {
            _syncingSelection = true;
            try
            {
                ProfilesListBox.SelectedItem = null;
                if (_viewModel is not null)
                    _viewModel.SelectedProfile = card;
            }
            finally
            {
                _syncingSelection = false;
            }

            if (!_suppressSelectionSound && IsLoaded && e.AddedItems.Count > 0)
                AppSounds.PlayAppSound(AppSounds.AppSoundType.MoveNext);
        }
    }

    private void ProfileNameTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        _viewModel?.CommitRename();
    }

    private void ProfileNameTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _viewModel?.CommitRename();
            TopLevel.GetTopLevel(this)?.FocusManager?.ClearFocus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _viewModel?.RevertRename();
            TopLevel.GetTopLevel(this)?.FocusManager?.ClearFocus();
            e.Handled = true;
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        this.FindAncestorOfType<Views.LargeDialog>()?.Hide();
    }
}
