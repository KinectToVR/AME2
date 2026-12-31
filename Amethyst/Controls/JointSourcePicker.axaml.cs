using Amethyst.Classes;
using Amethyst.DesignTime;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Media.Animation;

namespace Amethyst.Controls;

/// <summary>
///     Unified joint source picker built on <see cref="ManagerDialogShell" />.
///     Reused by Settings -> JointSettingsExpander, BodySilhouetteControl,
///     and HandoffManagerView (SingleJointOnly mode).
/// </summary>
public sealed partial class JointSourcePicker : UserControl
{
    private readonly DispatcherTimer _livePoseTimer;
    private JointSourcePickerViewModel _subscribedViewModel;
    private bool _syncingSelection;

    public JointSourcePicker()
    {
        InitializeComponent();

        _livePoseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _livePoseTimer.Tick += (_, _) => ViewModel?.UpdateLivePose();

        if (Design.IsDesignMode && DataContext is null)
            DataContext = DesignData.SampleJointSourcePicker();
    }

    private JointSourcePickerViewModel ViewModel => DataContext as JointSourcePickerViewModel;

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _livePoseTimer?.Start();
        SyncDeviceSelection();
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _livePoseTimer?.Stop();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (!ReferenceEquals(_subscribedViewModel, ViewModel))
        {
            if (_subscribedViewModel is not null)
                _subscribedViewModel.JointApplied -= OnJointApplied;

            _subscribedViewModel = ViewModel;

            if (_subscribedViewModel is not null)
                _subscribedViewModel.JointApplied += OnJointApplied;
        }

        SyncDeviceSelection();
    }

    private void SyncDeviceSelection()
    {
        if (ViewModel is null || DeviceListBox is null || _syncingSelection) return;
        _syncingSelection = true;
        try
        {
            var current = ViewModel.Devices.FirstOrDefault(d => d.IsSelected);
            if (current is not null && !Equals(DeviceListBox.SelectedItem, current))
                DeviceListBox.SelectedItem = current;
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    private void CloseHostDialog()
    {
        if (this.FindAncestorOfType<Views.LargeDialog>() is { } dialog)
        {
            dialog.Hide();
            return;
        }

        if (this.FindAncestorOfType<FlyoutPresenter>()?.Parent is Popup popup)
            popup.IsOpen = false;
    }

    private void OnJointApplied(object sender, EventArgs e)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        CloseHostDialog();
    }

    private void DeviceListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection) return;
        if (DeviceListBox.SelectedItem is not JointSourceDeviceRow row) return;
        if (!row.IsEnabled) return;

        _syncingSelection = true;
        try
        {
            AppSounds.PlayAppSound(AppSounds.AppSoundType.MoveNext);
            ViewModel?.SelectDeviceCommand.Execute(row);

            // Keep visual selection aligned with the updated Devices list
            var selected = ViewModel?.Devices.FirstOrDefault(d => d.IsSelected);
            if (selected is not null && !Equals(DeviceListBox.SelectedItem, selected))
                DeviceListBox.SelectedItem = selected;
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    private void JointListBox_DoubleTapped(object sender, TappedEventArgs e)
    {
        if (ViewModel is { HasPendingJoint: true })
            ViewModel.UseSelection();
    }

    private void UseButton_Click(object sender, RoutedEventArgs e)
    {
        ViewModel?.UseSelection();
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
        ViewModel.Clear();
    }

    private void ManageDevicesButton_Click(object sender, RoutedEventArgs e)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        CloseHostDialog();
        ViewModel?.RequestManageDevices();

        // Default navigation when no custom handler intercepted the request
        if (Shared.Main.MainNavigationView is not null)
        {
            Shared.Main.MainNavigationView.SelectedItem = Shared.Main.MainNavigationView.MenuItems[2];
            Shared.Main.NavigateToPage("devices", new EntranceNavigationTransitionInfo());
        }
    }
}
