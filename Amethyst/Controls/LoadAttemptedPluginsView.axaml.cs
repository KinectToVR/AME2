using Amethyst.Classes;
using Amethyst.Utils;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using FluentAvalonia.UI.Controls;
using LoadAttemptedPlugin = Amethyst.Models.LoadAttemptedPlugin;

namespace Amethyst.Controls;

public sealed partial class LoadAttemptedPluginsView : UserControl
{
    public static readonly StyledProperty<IEnumerable<LoadAttemptedPlugin>> DisplayedPluginsProperty =
        AvaloniaProperty.Register<LoadAttemptedPluginsView, IEnumerable<LoadAttemptedPlugin>>(nameof(DisplayedPlugins));

    private FAMenuFlyout FixesFlyout { get; set; }

    public LoadAttemptedPluginsView()
    {
        InitializeComponent();

        FixesFlyout = new FAMenuFlyout();
    }

    public IEnumerable<LoadAttemptedPlugin> DisplayedPlugins
    {
        get => GetValue(DisplayedPluginsProperty) ?? [];
        set => SetValue(DisplayedPluginsProperty, value);
    }

    private void Expander_Expanding(object o, CancelRoutedEventArgs cancelRoutedEventArgs)
    {
        if (o is not Expander { IsLoaded: true } exp) return;
        if (!exp.IsPointerOver && !exp.IsKeyboardFocusWithin) return;
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
    }

    private void ExpanderTitle_OnPointerPressed(object sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsRightButtonPressed) return;
        if (sender is not Grid { DataContext: LoadAttemptedPlugin { DependencyInstaller: not null } plugin } grid) return;
        if (plugin.InstallHandler?.InstallingDependencies ?? false) return;

        var source = new List<MenuFlyoutItemBase>();
        source.AddRange(plugin.DependencyInstaller.Dependencies.Select(x =>
        {
            var item = new MenuFlyoutItem { Text = $"{Interfacing.LocalizedJsonString("/PluginManager/Install")}{x.Name}" };
            item.Click += async (_, _) =>
            {
                await plugin.InstallPluginDependency(x);
                FixesFlyout.Hide();
            };
            return (MenuFlyoutItemBase)item;
        }));

        var fixes = plugin.DependencyInstaller.Fixes;
        if (source.Count > 0 && fixes.Count > 0)
            source.Add(new MenuFlyoutSeparator());

        source.AddRange(fixes.Select(x =>
        {
            var item = new MenuFlyoutItem { Text = $"{Interfacing.LocalizedJsonString("/PluginManager/Fix")}{x.Name}" };
            item.Click += async (_, _) =>
            {
                await plugin.ApplyPluginFix(x);
                FixesFlyout.Hide();
            };
            return (MenuFlyoutItemBase)item;
        }));

        FixesFlyout.ItemsSource = source;

        if (source.Count > 0)
        {
            e.Handled = true;
            FixesFlyout.ShowAt(grid, false);
        }
    }
}
