using System.Threading;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Controls;
using Amethyst.Utils;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Amethyst.Tests.UI;

/// <summary>
///     Headless coverage of role-driven joint expanders, including the exact
///     Settings-page item-template binding and recreation lifecycle.
/// </summary>
public class JointSettingsExpanderTests
{
    private static int _loggerInitialized;

    static JointSettingsExpanderTests()
    {
        AppSettings.DoNotSaveSettings = true;
    }

    private static void EnsureLoggerInitialized()
    {
        if (Interlocked.Exchange(ref _loggerInitialized, 1) == 1) return;
        Logger.Init(Path.Combine(AppContext.BaseDirectory,
            $"Amethyst.Tests_{DateTime.Now:yyyyMMdd-HHmmss.ffffff}.log"));
    }

    private static AppSettings Reset(bool useTrackerPairs)
    {
        var previous = AppData.Settings;
        AppData.Settings = AppSettings.CreateDefaults();
        AppData.Settings.Trackers.Clear();
        AppData.Settings.UseTrackerPairs = useTrackerPairs;
        return previous;
    }

    private static AppTracker Tracker(TrackerType role) => new()
    {
        Role = role,
        Serial = TypeUtils.TrackerTypeRoleSerialDictionary.GetValueOrDefault(role) ?? string.Empty
    };

    [AvaloniaFact]
    public void EmptyInitialFilterKeepsTheRequestedRoleAndRoleChangesRebuildBindings()
    {
        EnsureLoggerInitialized();
        var previous = Reset(useTrackerPairs: false);
        var window = new Window();
        try
        {
            var leftFoot = Tracker(TrackerType.TrackerLeftFoot);
            AppData.Settings.Trackers.Add(leftFoot);

            // There is deliberately no waist tracker at construction time.
            // The header must still be Waist, never the TrackerHanded default.
            var expander = new JointSettingsExpander { Role = TrackerType.TrackerWaist };
            Assert.Empty(expander.Trackers);
            var expectedWaist = Interfacing.LocalizedJsonString(
                $"/SharedStrings/Joints/Enum/{(int)TrackerType.TrackerWaist}");
            Assert.Equal(expectedWaist, expander.Header);

            window = new Window { Content = expander, Width = 700, Height = 400 };
            window.Show();
            FlushLayout(window);
            Assert.Equal(expectedWaist, expander.HeaderLabel.Text);

            expander.Role = TrackerType.TrackerLeftFoot;
            FlushLayout(window);

            Assert.Same(leftFoot, Assert.Single(expander.Trackers));
            Assert.Equal(leftFoot.TrackerName, expander.Header);
            Assert.Equal(leftFoot.TrackerName, expander.HeaderLabel.Text);
        }
        finally
        {
            window.Close();
            AppData.Settings = previous;
        }
    }

    [AvaloniaFact]
    public void RecreatedRoleItemTemplatesRenderTheirRealHeadersImmediately()
    {
        EnsureLoggerInitialized();
        var previous = Reset(useTrackerPairs: true);
        var window = new Window();
        try
        {
            AppData.Settings.Trackers.Add(Tracker(TrackerType.TrackerWaist));
            AppData.Settings.Trackers.Add(Tracker(TrackerType.TrackerLeftFoot));
            AppData.Settings.Trackers.Add(Tracker(TrackerType.TrackerRightFoot));

            window = new Window { Width = 700, Height = 500 };
            window.Show();
            window.Content = NewRoleItemsControl();
            FlushLayout(window);
            AssertRenderedRoles(window);

            // Recreate the item host just as navigating away/back recreates
            // the Settings page and all of its role expanders.
            window.Content = null;
            window.Content = NewRoleItemsControl();
            FlushLayout(window);
            AssertRenderedRoles(window);
        }
        finally
        {
            window.Close();
            AppData.Settings = previous;
        }
    }

    private static ItemsControl NewRoleItemsControl() => new()
    {
        ItemsSource = AppData.Settings.Trackers,
        ItemTemplate = new FuncDataTemplate<AppTracker>((tracker, _) =>
        {
            var expander = new JointSettingsExpander { DataContext = tracker };
            expander.Bind(JointSettingsExpander.RoleProperty,
                new Binding(nameof(AppTracker.Role)));
            return expander;
        })
    };

    private static void AssertRenderedRoles(Visual root)
    {
        var expanders = root.GetVisualDescendants()
            .OfType<JointSettingsExpander>().ToList();
        Assert.Equal(AppData.Settings.Trackers.Count, expanders.Count);

        foreach (var expander in expanders)
        {
            var tracker = Assert.IsType<AppTracker>(expander.DataContext);
            Assert.Equal(tracker.Role, expander.Role);
            Assert.NotEqual(Interfacing.LocalizedJsonString(
                $"/SharedStrings/Joints/Pairs/{(int)TrackerType.TrackerHanded}"), expander.Header);
            Assert.Equal(expander.Header, expander.HeaderLabel.Text);
            Assert.Contains(expander.Trackers, item => item.Role == tracker.Role);
        }
    }

    private static void FlushLayout(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }
}
