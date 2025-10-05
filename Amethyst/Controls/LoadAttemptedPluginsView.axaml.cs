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
    public static readonly StyledProperty<IList<LoadAttemptedPlugin>> DisplayedPluginsProperty =
        AvaloniaProperty.Register<LoadAttemptedPluginsView, IList<LoadAttemptedPlugin>>(nameof(DisplayedPlugins));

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
        if (!((o as Expander)?.IsLoaded ?? false)) return;
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
    }

    private void ExpanderTitle_OnRightTapped(object sender, TappedEventArgs tappedEventArgs)
    {
        if (sender is not Grid { DataContext: LoadAttemptedPlugin { DependencyInstaller: not null } plugin } grid) return;
        if (plugin.InstallHandler?.InstallingDependencies ?? false) return;

        FixesFlyout.Items.Clear();
        var source = plugin.DependencyInstaller.Dependencies
            .Select(x =>
            {
                var item = new MenuFlyoutItem { Text = $"{Interfacing.LocalizedJsonString("/PluginManager/Install")}{x.Name}" };

                item.Click += async (_, _) =>
                {
                    await plugin.InstallPluginDependency(x);
                    FixesFlyout.Hide();
                };

                return item;
            }).ToList();

        var fixes = plugin.DependencyInstaller.Fixes;

        if (FixesFlyout.Items.Count > 0 && fixes.Count > 0)
            FixesFlyout.Items.Add(new Separator());

        source.AddRange(fixes.Select(x =>
        {
            var item = new MenuFlyoutItem { Text = $"{Interfacing.LocalizedJsonString("/PluginManager/Fix")}{x.Name}" };

            item.Click += async (_, _) =>
            {
                await plugin.ApplyPluginFix(x);
                FixesFlyout.Hide();
            };

            return item;
        }));

        FixesFlyout.ItemsSource = source;

        if (source.Any())
            FixesFlyout.ShowAt(grid, false);
    }
}
