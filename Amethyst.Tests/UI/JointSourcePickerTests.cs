using System.Collections.ObjectModel;
using System.Numerics;
using System.Threading;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Controls;
using Amethyst.Models;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Amethyst.Views;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;

namespace Amethyst.Tests.UI;

/// <summary>
///     Headless coverage of the joint source picker view model: the
///     configured-device panel and its sliding joint panel, immediate
///     assignment (single-joint devices skip the panel entirely),
///     per-channel application, the cycle-safe relative anchor options,
///     and the skeleton preview device selector.
/// </summary>
public class JointSourcePickerTests
{
    private static int _loggerInitialized;

    static JointSourcePickerTests()
    {
        AppSettings.DoNotSaveSettings = true;
    }

    private static void EnsureLoggerInitialized()
    {
        // View constructors and localized-string lookups log, which throws
        // unless a log file was configured
        if (Interlocked.Exchange(ref _loggerInitialized, 1) == 1) return;

        Logger.Init(Path.Combine(AppContext.BaseDirectory,
            $"Amethyst.Tests_{DateTime.Now:yyyyMMdd-HHmmss.ffffff}.log"));
    }

    /// <summary>
    ///     Swap in fresh settings and empty device registries. Returns the
    ///     previous state for the finally-restore.
    /// </summary>
    private static AppSettings Reset()
    {
        var previousSettings = AppData.Settings;

        AppPlugins.TrackingDevicesList.Clear();
        AppPlugins.TrackingDevicesByKeys.Clear();

        AppData.Settings = new AppSettings();
        return previousSettings;
    }

    private static void Restore(AppSettings previousSettings)
    {
        AppData.Settings = previousSettings;

        AppPlugins.TrackingDevicesList.Clear();
        AppPlugins.TrackingDevicesByKeys.Clear();
    }

    private static (TrackingDevice Wrapper, StubDevice Stub) RegisterDevice(
        string guid, string name = "Test device", bool singleJoint = false)
    {
        var stub = new StubDevice();
        stub.TrackedJoints.Add(Joint(TrackedJointType.JointSpineWaist, new Vector3(1f, 0f, 0f)));
        if (!singleJoint)
            stub.TrackedJoints.Add(Joint(TrackedJointType.JointManual, new Vector3(2f, 2f, 2f)));

        var wrapper = new TrackingDevice(name, guid, "", new Version(1, 0), stub);
        AppPlugins.RegisterDeviceWrapper(guid, wrapper);
        return (wrapper, stub);
    }

    private static TrackedJoint Joint(TrackedJointType role, Vector3 position) => new()
    {
        Name = role.ToString(),
        Role = role,
        Position = position,
        Orientation = Quaternion.Identity,
        TrackingState = TrackedJointState.StateTracked
    };

    private static JointSourceJointRow FindJointRow(
        JointSourcePickerViewModel picker, TrackedJointType role, int manualJointIndex = -1)
    {
        return picker.Joints.FirstOrDefault(row => row.Joint?.Role == role &&
                                                    (role != TrackedJointType.JointManual ||
                                                     row.JointIndex == manualJointIndex));
    }

    // ------------------------------------------------------------------
    // Per-channel assignment
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void SelectingDevicesAndJointsAppliesToSelectedChannels()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (wrapper, _) = RegisterDevice("TESTPICK", "Picker base");
            AppData.Settings.ConfigureDevice(wrapper);

            var tracker = new AppTracker
            {
                Role = TrackerType.TrackerWaist, Serial = "waist-serial", IsActiveEnabled = true
            };
            AppData.Settings.Trackers.Add(tracker);

            var picker = new JointSourcePickerViewModel(tracker);

            // Seeded with no explicit sources: both channels, no device
            // preselected, the joint panel closed
            Assert.Equal(SourceChannel.Both, picker.Channel);
            Assert.Single(picker.Devices);
            Assert.False(picker.Devices[0].IsSelected);
            Assert.False(picker.IsJointPanelOpen);
            Assert.Null(picker.SelectedJointRow);
            Assert.False(picker.HasPendingJoint);

            // A multi-joint device slides the joint panel out; nothing
            // applies until a joint is picked
            var applied = 0;
            picker.JointApplied += (_, _) => applied++;

            picker.SelectDeviceCommand.Execute(picker.Devices[0]);
            Assert.True(picker.Devices[0].IsSelected);
            Assert.True(picker.IsJointPanelOpen);
            Assert.Equal(2, picker.Joints.Count);
            Assert.Equal(0, applied);
            Assert.Null(tracker.PositionSource);

            // Position-only: orientation keeps the automatic base binding
            picker.Channel = SourceChannel.Position;
            picker.SelectJointCommand.Execute(FindJointRow(picker, TrackedJointType.JointManual, 1));
            picker.UseSelectionCommand.Execute(null);
            Assert.Equal(1, applied);
            Assert.NotNull(tracker.PositionSource);
            Assert.Null(tracker.OrientationSource);
            Assert.Equal(TrackedJointType.JointManual, tracker.PositionSource!.JointRole);
            Assert.Equal(1, tracker.PositionSource.ManualJointIndex); // Manual joints resolve by index

            // Both channels
            picker.Channel = SourceChannel.Both;
            picker.SelectJointCommand.Execute(FindJointRow(picker, TrackedJointType.JointManual, 1));
            picker.UseSelectionCommand.Execute(null);
            Assert.Equal(2, applied);
            Assert.NotNull(tracker.OrientationSource);
            Assert.Equal(TrackedJointType.JointManual, tracker.OrientationSource!.JointRole);
            Assert.Equal(1, tracker.OrientationSource.ManualJointIndex);

            // Reopening restores the saved selection and channel seed, and
            // a multi-joint source slides the panel out on the current joint
            var reopened = new JointSourcePickerViewModel(tracker);
            Assert.True(reopened.Devices[0].IsSelected);
            Assert.True(reopened.IsJointPanelOpen);
            Assert.NotNull(reopened.SelectedJointRow);
            Assert.True(reopened.SelectedJointRow!.IsCurrent);
            Assert.Equal(TrackedJointType.JointManual, reopened.SelectedJointRow.Joint!.Role);
            Assert.Equal(1, reopened.SelectedJointRow.JointIndex);
            Assert.Equal(SourceChannel.Both, reopened.Channel);

            // Clearing one channel only touches that channel
            picker.Channel = SourceChannel.Orientation;
            picker.Clear();
            Assert.Null(tracker.OrientationSource);
            Assert.NotNull(tracker.PositionSource);

            // A full clear returns to the automatic base binding
            picker.Channel = SourceChannel.Both;
            picker.Clear();
            Assert.Null(tracker.PositionSource);
            Assert.Null(tracker.OrientationSource);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void SingleJointDevicesApplyImmediatelyWithoutTheJointPanel()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            // One joint, like OwoTrack: the second panel would have nothing
            // to choose from
            var (wrapper, _) = RegisterDevice("TESTOWO", "OwoTrack", singleJoint: true);
            AppData.Settings.ConfigureDevice(wrapper);

            var tracker = new AppTracker
            {
                Role = TrackerType.TrackerWaist, Serial = "waist-serial", IsActiveEnabled = true
            };
            AppData.Settings.Trackers.Add(tracker);

            var picker = new JointSourcePickerViewModel(tracker);
            Assert.Single(picker.Devices);

            // Clicking a single-joint device auto-selects its sole joint without
            // sliding the second panel open; clicking 'Use' commits it
            var applied = 0;
            picker.JointApplied += (_, _) => applied++;

            picker.SelectDeviceCommand.Execute(picker.Devices[0]);
            Assert.False(picker.IsJointPanelOpen);
            Assert.True(picker.HasPendingJoint);
            picker.UseSelectionCommand.Execute(null);
            Assert.Equal(1, applied);
            Assert.False(picker.IsJointPanelOpen);
            Assert.NotNull(tracker.PositionSource);
            Assert.NotNull(tracker.OrientationSource);
            Assert.Equal(TrackedJointType.JointSpineWaist, tracker.PositionSource!.JointRole);

            // Reopening a single-joint source keeps the panel closed but
            // still shows where the data comes from
            var reopened = new JointSourcePickerViewModel(tracker);
            Assert.True(reopened.Devices[0].IsSelected);
            Assert.False(reopened.IsJointPanelOpen);
            Assert.True(reopened.SelectedJointRow!.IsCurrent);
            Assert.Equal("OwoTrack", reopened.SelectedDeviceName);
            Assert.Equal("OwoTrack / JointSpineWaist", reopened.SelectedJointSummary);
        }
        finally
        {
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // Instance naming
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void DeviceRowsCarryUniqueInstanceDisplayNames()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            // Two configured instances sharing their plugin name
            var (first, _) = RegisterDevice("TESTU1", "OwoTrack");
            var (second, _) = RegisterDevice("TESTU2", "OwoTrack");
            AppData.Settings.ConfigureDevice(first);
            AppData.Settings.ConfigureDevice(second);

            var tracker = new AppTracker
            {
                Role = TrackerType.TrackerWaist, Serial = "waist-serial", IsActiveEnabled = true
            };
            AppData.Settings.Trackers.Add(tracker);

            var picker = new JointSourcePickerViewModel(tracker);

            // Explorer-style: the first keeps the name, the next gets "(1)"
            Assert.Equal(2, picker.Devices.Count);
            Assert.Equal("OwoTrack", picker.Devices[0].DisplayName);
            Assert.Equal("OwoTrack (1)", picker.Devices[1].DisplayName);
        }
        finally
        {
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // Cycle-safe anchor targets
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void AnchorRoleOptionsDisableCycleTargets()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (wrapper, _) = RegisterDevice("TESTCYC", "Cycle base");
            AppData.Settings.ConfigureDevice(wrapper);

            var waist = new AppTracker
            {
                Role = TrackerType.TrackerWaist, Serial = "waist-serial", IsActiveEnabled = true
            };
            var chest = new AppTracker
            {
                Role = TrackerType.TrackerChest, Serial = "chest-serial", IsActiveEnabled = true
            };
            var foot = new AppTracker
            {
                Role = TrackerType.TrackerLeftFoot, Serial = "foot-serial", IsActiveEnabled = true
            };
            AppData.Settings.Trackers.Add(waist);
            AppData.Settings.Trackers.Add(chest);
            AppData.Settings.Trackers.Add(foot);

            // The chest already anchors to the waist
            chest.Anchor = new RelativeAnchorConfig
            {
                TargetKind = AnchorTargetKind.TrackerRole,
                TargetTrackerRole = TrackerType.TrackerWaist
            };

            var picker = new JointSourcePickerViewModel(waist);

            // Anchoring to itself is always refused
            Assert.False(picker.IsRoleTargetAllowed(TrackerType.TrackerWaist));

            // Waist -> chest would close a cycle through chest -> waist
            Assert.False(picker.IsRoleTargetAllowed(TrackerType.TrackerChest));

            // The foot anchors nowhere: a safe target
            Assert.True(picker.IsRoleTargetAllowed(TrackerType.TrackerLeftFoot));

            var options = picker.AnchorRoleOptions;
            Assert.Contains(options, option => option.Role == TrackerType.TrackerChest && !option.IsAllowed);
            Assert.Contains(options, option => option.Role == TrackerType.TrackerLeftFoot && option.IsAllowed);

            // The ComboBox index binding refuses cycle-unsafe targets too
            var chestIndex = options.TakeWhile(option => option.Role != TrackerType.TrackerChest).Count();
            var footIndex = options.TakeWhile(option => option.Role != TrackerType.TrackerLeftFoot).Count();

            picker.AnchorRoleIndex = chestIndex;
            Assert.Null(picker.AnchorRole);
            Assert.Equal(-1, picker.AnchorRoleIndex);

            picker.AnchorRoleIndex = footIndex;
            Assert.Equal(TrackerType.TrackerLeftFoot, picker.AnchorRole);

            // Applying a joint via 'Use' applies the tracker-role anchor with it
            picker.AnchorTarget = AnchorTargetKind.TrackerRole;
            picker.SelectDeviceCommand.Execute(picker.Devices[0]);
            picker.SelectJointCommand.Execute(FindJointRow(picker, TrackedJointType.JointSpineWaist));
            picker.UseSelectionCommand.Execute(null);
            Assert.NotNull(waist.Anchor);
            Assert.Equal(AnchorTargetKind.TrackerRole, waist.Anchor!.TargetKind);
            Assert.Equal(TrackerType.TrackerLeftFoot, waist.Anchor.TargetTrackerRole);
        }
        finally
        {
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // Skeleton preview selection
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void PreviewDeviceSelectorSwitchesSkeletonSource()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (baseWrapper, _) = RegisterDevice("TESTPV1", "Preview base");
            var (overrideWrapper, _) = RegisterDevice("TESTPV2", "Preview override");
            AppData.Settings.ConfigureDevice(baseWrapper);
            AppData.Settings.ConfigureDevice(overrideWrapper);

            var viewModel = new GeneralViewModel();

            // Reset the static selection left by any earlier test
            viewModel.SelectedPreviewDevice = new SkeletonPreviewDevice(string.Empty, string.Empty);

            // Active devices, base first, plus the fused output
            var devices = GeneralViewModel.PreviewDevices;
            Assert.Equal(3, devices.Count);
            Assert.Equal(baseWrapper.DeviceKey, devices[0].Key);
            Assert.Equal(overrideWrapper.DeviceKey, devices[1].Key);
            Assert.Equal(GeneralViewModel.FusedOutputKey, devices[2].Key);

            // Defaults to the base device
            Assert.Equal(baseWrapper, GeneralViewModel.GetPreviewDevice());
            Assert.False(GeneralViewModel.IsFusedOutputPreview);
            Assert.Equal(devices[0], viewModel.SelectedPreviewDevice);

            // Switching the selection drives the preview source
            viewModel.SelectedPreviewDevice = devices[1];
            Assert.Equal(overrideWrapper, GeneralViewModel.GetPreviewDevice());
            Assert.False(GeneralViewModel.IsFusedOutputPreview);

            // The fused output sentinel: the engine's tracker poses
            viewModel.SelectedPreviewDevice = devices[2];
            Assert.True(GeneralViewModel.IsFusedOutputPreview);
        }
        finally
        {
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // Rendered control & stacked LargeDialog regression tests
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void SelectingDevicesAndJointsInRenderedControlDoesNotStackOverflow()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (wrapper, _) = RegisterDevice("TESTUI1", "Rendered device");
            AppData.Settings.ConfigureDevice(wrapper);

            var tracker = new AppTracker
            {
                Role = TrackerType.TrackerWaist,
                Serial = "waist-ui",
                IsActiveEnabled = true,
                PositionSource = new JointSourceRef
                {
                    PluginId = "TESTUI1",
                    Serial = "TESTUI1",
                    JointRole = TrackedJointType.JointSpineWaist
                },
                OrientationSource = new JointSourceRef
                {
                    PluginId = "TESTUI1",
                    Serial = "TESTUI1",
                    JointRole = TrackedJointType.JointSpineWaist
                }
            };
            AppData.Settings.Trackers.Add(tracker);

            var vm = new JointSourcePickerViewModel(tracker);
            var picker = new JointSourcePicker { DataContext = vm };
            var window = new Window { Content = picker, Width = 1000, Height = 700 };
            try
            {
                window.Show();

                // Re-selecting the already-selected device and clicking joints must not recurse
                picker.DeviceListBox.SelectedItem = vm.Devices[0];
                picker.JointListBox.SelectedItem = vm.Joints[1];
                Assert.Equal(vm.Joints[1], vm.SelectedJointRow);

                picker.JointListBox.SelectedItem = vm.Joints[0];
                Assert.Equal(vm.Joints[0], vm.SelectedJointRow);

                vm.UseSelectionCommand.Execute(null);
                Assert.Equal(TrackedJointType.JointSpineWaist, tracker.PositionSource!.JointRole);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void StackedLargeDialogsSuspendAndRestoreParent()
    {
        EnsureLoggerInitialized();

        var hostButton = new Button { Content = "Open", Width = 120, Height = 44 };
        var window = new Window { Content = hostButton, Width = 1000, Height = 700 };
        try
        {
            window.Show();

            var parent = new LargeDialog { Child = new TextBlock { Text = "Parent" } };
            var child = new LargeDialog { Child = new TextBlock { Text = "Child" } };

            parent.Show(hostButton);
            Assert.True(parent.IsOpen);
            Assert.False(parent.IsSuspended);

            child.Show(hostButton);
            Assert.True(child.IsOpen);
            Assert.False(child.IsSuspended);
            Assert.True(parent.IsSuspended);
            Assert.False(parent.IsHitTestVisible);

            child.HideImmediate();
            Assert.False(child.IsOpen);
            Assert.False(parent.IsSuspended);
            Assert.True(parent.IsHitTestVisible);

            parent.HideImmediate();
            Assert.False(parent.IsOpen);
        }
        finally
        {
            foreach (var d in LargeDialog.OpenDialogs.ToList())
                d.HideImmediate();
            window.Close();
        }
    }

    private sealed class StubDevice : ITrackingDevice
    {
        public ObservableCollection<TrackedJoint> TrackedJoints { get; } = [];

        public bool IsInitialized { get; set; }
        public bool IsSkeletonTracked => true;
        public bool IsPositionFilterBlockingEnabled => false;
        public bool IsPhysicsOverrideEnabled => false;
        public bool IsSelfUpdateEnabled => false;
        public bool IsFlipSupported => false;
        public bool IsAppOrientationSupported => false;

        public object SettingsInterfaceRoot => new();

        public int DeviceStatus => 0;
        public string DeviceStatusString => "OK";
        public Uri ErrorDocsUri => new("https://example.org/docs");

        public Task OnLoad() => Task.CompletedTask;

        public Task Initialize()
        {
            IsInitialized = true;
            return Task.CompletedTask;
        }

        public Task Shutdown()
        {
            IsInitialized = false;
            return Task.CompletedTask;
        }

        public void Update()
        {
        }

        public void SignalJoint(int jointId)
        {
        }
    }
}
