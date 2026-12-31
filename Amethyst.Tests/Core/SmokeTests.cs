using System.Numerics;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Pages;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Avalonia.Headless.XUnit;
using FluentAvalonia.UI.Controls;
using Xunit;

namespace Amethyst.Tests.Core;

/// <summary>
///     Construction, navigation, and contract baselines for the application.
///     These tests intentionally pin the app's current behavior so that any refactor
///     which breaks page construction, frame navigation, or the plugin-facing
///     data contract fails loudly before it can be built upon.
/// </summary>
public class SmokeTests
{
    private static int _loggerInitialized;

    private static void EnsureLoggerInitialized()
    {
        // Page constructors call Logger.Info, which throws unless a log file was configured.
        if (Interlocked.Exchange(ref _loggerInitialized, 1) == 1) return;

        Logger.Init(Path.Combine(AppContext.BaseDirectory,
            $"Amethyst.Tests_{DateTime.Now:yyyyMMdd-HHmmss.ffffff}.log"));
    }

    [Fact]
    public void TrackedJointPoseUpdateAdvancesTimestamp()
    {
        var joint = new TrackedJoint { Name = "head", Role = TrackedJointType.JointHead };

        joint.Position = new Vector3(1, 2, 3);

        Assert.Equal(new Vector3(1, 2, 3), joint.Position);
        Assert.Equal(Vector3.Zero, joint.PreviousPosition);
        Assert.True(joint.PoseTimestampUs > joint.PreviousPoseTimestampUs);

        joint.Position = new Vector3(4, 5, 6);

        Assert.Equal(new Vector3(1, 2, 3), joint.PreviousPosition);
        Assert.True(joint.PoseTimestampUs > joint.PreviousPoseTimestampUs);
    }

    [Fact]
    public void TrackerBaseDefaultsAreValid()
    {
        var tracker = new TrackerBase();

        Assert.Equal("INVALID", tracker.Serial);
        Assert.Equal(TrackerType.TrackerHanded, tracker.Role);
        Assert.Equal(TrackedJointState.StateNotTracked, tracker.TrackingState);
        Assert.False(tracker.ConnectionState);
    }

    [Fact]
    public void TrackerBaseKeepsStableDataMemberNames()
    {
        // The [DataMember] names below are the on-wire ABI shared with the OpenVR
        // driver and with saved recordings. They must not silently change.
        var memberNames = typeof(TrackerBase).GetProperties()
            .Select(property => (property.Name,
                Attribute: property.GetCustomAttribute<DataMemberAttribute>()))
            .Where(entry => entry.Attribute is not null)
            .ToDictionary(entry => entry.Name, entry => entry.Attribute!.Name);

        Assert.Equal("ConnectionState", memberNames[nameof(TrackerBase.ConnectionState)]);
        Assert.Equal("TrackingState", memberNames[nameof(TrackerBase.TrackingState)]);
        Assert.Equal("TrackerSerial", memberNames[nameof(TrackerBase.Serial)]);
        Assert.Equal("TrackerRole", memberNames[nameof(TrackerBase.Role)]);
        Assert.Equal("Position", memberNames[nameof(TrackerBase.Position)]);
        Assert.Equal("Orientation", memberNames[nameof(TrackerBase.Orientation)]);
    }

    [AvaloniaFact]
    public void MainWindowConstructsAndWiresMainContext()
    {
        EnsureLoggerInitialized();

        var window = new MainWindow();

        Assert.IsType<MainViewModel>(window.DataContext);
        Assert.Same(window.DataContext, Shared.Main.Context);
        Assert.NotNull(window.ContentFrame);
    }

    [AvaloniaFact]
    public void MainWindowNavigatesToMainPages()
    {
        EnsureLoggerInitialized();

        var window = new MainWindow();
        var frame = window.ContentFrame;
        Assert.NotNull(frame);

        // Info is skipped on purpose: its constructor spawns a never-ending
        // reload-wait thread that would keep the test host process alive.
        foreach (var pageType in new[] { typeof(General), typeof(Settings), typeof(Devices), typeof(Plugins) })
        {
            Assert.True(frame.Navigate(pageType), $"Navigation to {pageType.Name} failed.");
            Assert.IsType(pageType, frame.Content);
        }
    }
}
