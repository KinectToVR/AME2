using Amethyst.Classes;
using Amethyst.DesignTime;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using FluentAvalonia.UI.Media.Animation;

namespace Amethyst.Controls;

/// <summary>
///     Smart Preset Configurator built on <see cref="ManagerDialogShell" />.
///     Shared between Settings -> Tracker Configuration (primary entry),
///     Devices -> Active Bindings link, and GuidedSetupView Step 2.
/// </summary>
public partial class SmartPresetConfigurator : UserControl
{
    public static readonly StyledProperty<SmartPresetConfiguratorViewModel> ViewModelProperty =
        AvaloniaProperty.Register<SmartPresetConfigurator, SmartPresetConfiguratorViewModel>(
            nameof(ViewModel));

    public SmartPresetConfigurator()
    {
        InitializeComponent();

        if (Design.IsDesignMode && ViewModel is null)
            ViewModel = DesignData.SamplePresetConfigurator();
    }

    public SmartPresetConfiguratorViewModel ViewModel
    {
        get => GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    private void PresetList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || e.AddedItems.Count == 0) return;
        AppSounds.PlayAppSound(AppSounds.AppSoundType.MoveNext);
    }

    private void ManageDevicesButton_Click(object sender, RoutedEventArgs e)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        ViewModel?.RequestManageDevices();

        if (Shared.Main.MainNavigationView is not null)
        {
            Shared.Main.MainNavigationView.SelectedItem = Shared.Main.MainNavigationView.MenuItems[2];
            Shared.Main.NavigateToPage("devices", new EntranceNavigationTransitionInfo());
        }
    }
}
