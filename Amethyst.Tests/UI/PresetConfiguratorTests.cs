using System.Collections.ObjectModel;
using System.Numerics;
using System.Threading;
using Amethyst.Controls;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Models;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Amethyst.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Amethyst.Tests.UI;

/// <summary>
///     Headless coverage of the Smart Preset Configurator view model: preset
///     packages filtered by the device's and endpoint's supported roles,
///     applying a package (skeleton state update), the Keep / Replace /
///     Fuse conflict handling, and the WaistOnly HMD anchor.
/// </summary>
public class PresetConfiguratorTests
{
    private static int _loggerInitialized;

    static PresetConfiguratorTests()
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

    /// <summary> Register a device stub exposing the given joint roles </summary>
    private static (TrackingDevice Wrapper, StubDevice Stub) RegisterDevice(
        string guid, string name, params TrackedJointType[] jointRoles)
    {
        var stub = new StubDevice();
        foreach (var role in jointRoles.Length > 0
                     ? jointRoles
                     : [TrackedJointType.JointSpineWaist])
            stub.TrackedJoints.Add(Joint(role));

        var wrapper = new TrackingDevice(name, guid, "", new Version(1, 0), stub);
        AppPlugins.RegisterDeviceWrapper(guid, wrapper);
        return (wrapper, stub);
    }

    private static TrackedJoint Joint(TrackedJointType role) => new()
    {
        Name = role.ToString(),
        Role = role,
        Position = new Vector3(1f, 0f, 0f),
        Orientation = Quaternion.Identity,
        TrackingState = TrackedJointState.StateTracked
    };

    private static AppTracker AddTracker(TrackerType role, bool enabled = true) => new()
    {
        Role = role,
        Serial = TypeUtils.TrackerTypeRoleSerialDictionary.GetValueOrDefault(role) ?? string.Empty,
        IsActiveEnabled = enabled
    };

    private static AppTracker FindTracker(TrackerType role) =>
        AppData.Settings.Trackers.FirstOrDefault(tracker => tracker.Role == role);

    private static JointSourceRef SourceTo(TrackingDevice device,
        TrackedJointType jointRole = TrackedJointType.JointSpineWaist) => new()
    {
        PluginId = device.Guid,
        Serial = device.Serial,
        JointRole = jointRole
    };

    // ------------------------------------------------------------------
    // Package filtering + applying on the base device
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void BasePresetAppliesSkeletonState()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (baseWrapper, _) = RegisterDevice("TESTBASE", "Base device",
                TrackedJointType.JointSpineWaist,
                TrackedJointType.JointFootLeft, TrackedJointType.JointFootRight,
                TrackedJointType.JointSpineMiddle, TrackedJointType.JointElbowLeft);
            AppData.Settings.ConfigureDevice(baseWrapper);

            // Waist + feet on, one extra joint off; no explicit sources anywhere
            AppData.Settings.Trackers.Add(AddTracker(TrackerType.TrackerWaist));
            AppData.Settings.Trackers.Add(AddTracker(TrackerType.TrackerLeftFoot));
            AppData.Settings.Trackers.Add(AddTracker(TrackerType.TrackerRightFoot));
            AppData.Settings.Trackers.Add(AddTracker(TrackerType.TrackerLeftKnee));
            var knee = FindTracker(TrackerType.TrackerLeftKnee)!;

            var viewModel = new SmartPresetConfiguratorViewModel(baseWrapper);

            // With a placeholder (no-extra-roles) endpoint, only the mandatory
            // waist / feet roles are supported: packages needing anything else
            // are filtered out, AllSupported covers exactly the mandatory set
            var ids = viewModel.Presets.Select(preset => preset.Id).ToList();
            Assert.DoesNotContain(TrackerPresetId.FivePoint, ids);
            Assert.DoesNotContain(TrackerPresetId.SevenPoint, ids);
            Assert.DoesNotContain(TrackerPresetId.UpperBody, ids);
            Assert.Contains(TrackerPresetId.ThreePoint, ids);
            Assert.Contains(TrackerPresetId.AllSupported, ids);
            Assert.Contains(TrackerPresetId.WaistOnly, ids);
            Assert.Contains(TrackerPresetId.Custom, ids);

            var threePoint = viewModel.Presets.First(preset => preset.Id == TrackerPresetId.ThreePoint);
            viewModel.SelectedPreset = threePoint;

            // The silhouette previews the package before it is applied
            var previewWaist =
                viewModel.Joints.First(node => node.Role == TrackerType.TrackerWaist);
            var previewChest =
                viewModel.Joints.First(node => node.Role == TrackerType.TrackerChest);
            var previewKnee =
                viewModel.Joints.First(node => node.Role == TrackerType.TrackerLeftKnee);
            Assert.True(previewWaist.IsCoveredByPreset);
            Assert.False(previewChest.IsCoveredByPreset);
            Assert.True(previewWaist.IsSupported);
            Assert.False(previewChest.IsSupported); // Chest needs endpoint support
            Assert.False(previewKnee.IsSupported);
            Assert.Equal(SilhouetteSourceKind.Automatic, previewWaist.SourceKind);

            var applied = 0;
            viewModel.Applied += (_, _) => applied++;

            viewModel.Apply(); // No explicit sources: no conflicts
            Assert.Equal(1, applied);

            // Covered roles stay enabled and fall back to the base device's
            // automatic role-mapped binding; uncovered ones are turned off
            Assert.True(FindTracker(TrackerType.TrackerWaist)!.IsActiveEnabled);
            Assert.Null(FindTracker(TrackerType.TrackerWaist)!.PositionSource);
            Assert.Null(FindTracker(TrackerType.TrackerWaist)!.OrientationSource);
            Assert.True(FindTracker(TrackerType.TrackerLeftFoot)!.IsActiveEnabled);
            Assert.True(FindTracker(TrackerType.TrackerRightFoot)!.IsActiveEnabled);
            Assert.False(knee.IsActiveEnabled);
            Assert.False(viewModel.IsConflictPromptOpen);

            // The silhouette re-reads the applied skeleton state: the waist
            // node is still automatic (base binding) and still covered
            var waistNode = viewModel.Joints.First(node => node.Role == TrackerType.TrackerWaist);
            Assert.Equal(SilhouetteSourceKind.Automatic, waistNode.SourceKind);
            Assert.True(waistNode.IsCoveredByPreset);

            // Custom is not a package: applying stays manual
            viewModel.SelectedPreset = viewModel.Presets.First(preset => preset.IsCustom);
            Assert.False(viewModel.CanApply);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void RecommendedPresetIsPreselected()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            // A waist-only IMU-style device: its recommended preset is offered
            var (wrapper, _) = RegisterDevice("TESTIMU", "IMU device",
                TrackedJointType.JointSpineWaist);
            AppData.Settings.ConfigureDevice(wrapper);

            var viewModel = new SmartPresetConfiguratorViewModel(wrapper);

            Assert.Equal(TrackerPresetId.WaistOnly, viewModel.SelectedPreset!.Id);
            Assert.True(viewModel.SelectedPreset.IsRecommended);
            Assert.True(viewModel.SelectedPreset.IsSelected);
        }
        finally
        {
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // Conflict prompt: keep / replace / fuse
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void ConflictKeepExistingFillsUnboundRolesOnly()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (baseWrapper, _) = RegisterDevice("BASEA", "Base device",
                TrackedJointType.JointSpineWaist,
                TrackedJointType.JointFootLeft, TrackedJointType.JointFootRight);
            var (overrideWrapper, _) = RegisterDevice("OVERB", "Override device",
                TrackedJointType.JointSpineWaist,
                TrackedJointType.JointFootLeft, TrackedJointType.JointFootRight);
            AppData.Settings.ConfigureDevice(baseWrapper);
            AppData.Settings.ConfigureDevice(overrideWrapper);

            // The waist is explicitly fed by the base device
            var waist = AddTracker(TrackerType.TrackerWaist);
            waist.PositionSource = SourceTo(baseWrapper);
            AppData.Settings.Trackers.Add(waist);
            AppData.Settings.Trackers.Add(AddTracker(TrackerType.TrackerLeftFoot));
            AppData.Settings.Trackers.Add(AddTracker(TrackerType.TrackerRightFoot));

            var viewModel = new SmartPresetConfiguratorViewModel(overrideWrapper);
            viewModel.SelectedPreset = viewModel.Presets
                .First(preset => preset.Id == TrackerPresetId.ThreePoint);

            viewModel.Apply();

            // The waist is a conflict: the prompt opens, applying is blocked
            Assert.True(viewModel.IsConflictPromptOpen);
            Assert.False(viewModel.CanApply);
            Assert.Single(viewModel.Conflicts);
            Assert.Equal(TrackerType.TrackerWaist, viewModel.Conflicts[0].Tracker.Role);

            viewModel.KeepExisting();

            // Unbound roles are filled with explicit override sources; the
            // conflicting waist keeps its base binding and enabled state
            Assert.False(viewModel.IsConflictPromptOpen);
            var feet = FindTracker(TrackerType.TrackerLeftFoot)!;
            Assert.True(feet.IsActiveEnabled);
            Assert.Equal(overrideWrapper.DeviceKey, feet.PositionSource!.DeviceKey);
            Assert.Equal(overrideWrapper.DeviceKey, feet.OrientationSource!.DeviceKey);
            Assert.Equal(baseWrapper.DeviceKey, waist.PositionSource!.DeviceKey);
            Assert.True(waist.IsActiveEnabled);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void ConflictReplaceMovesConflictingTrackers()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (baseWrapper, _) = RegisterDevice("BASEA", "Base device",
                TrackedJointType.JointSpineWaist,
                TrackedJointType.JointFootLeft, TrackedJointType.JointFootRight);
            var (overrideWrapper, _) = RegisterDevice("OVERB", "Override device",
                TrackedJointType.JointSpineWaist,
                TrackedJointType.JointFootLeft, TrackedJointType.JointFootRight);
            AppData.Settings.ConfigureDevice(baseWrapper);
            AppData.Settings.ConfigureDevice(overrideWrapper);

            var waist = AddTracker(TrackerType.TrackerWaist);
            waist.PositionSource = SourceTo(baseWrapper);
            AppData.Settings.Trackers.Add(waist);

            var viewModel = new SmartPresetConfiguratorViewModel(overrideWrapper);
            viewModel.SelectedPreset = viewModel.Presets
                .First(preset => preset.Id == TrackerPresetId.ThreePoint);

            viewModel.Apply();
            Assert.True(viewModel.IsConflictPromptOpen);

            viewModel.ReplaceAssignments();

            // The whole package moved to the override device
            Assert.False(viewModel.IsConflictPromptOpen);
            Assert.Equal(overrideWrapper.DeviceKey, waist.PositionSource!.DeviceKey);
            Assert.Equal(overrideWrapper.DeviceKey, waist.OrientationSource!.DeviceKey);
            Assert.True(waist.IsActiveEnabled);
        }
        finally
        {
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void ConflictFuseLaunchesFusionHandoff()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (baseWrapper, _) = RegisterDevice("BASEA", "Base device",
                TrackedJointType.JointSpineWaist,
                TrackedJointType.JointFootLeft, TrackedJointType.JointFootRight);
            var (overrideWrapper, _) = RegisterDevice("OVERB", "Override device",
                TrackedJointType.JointSpineWaist,
                TrackedJointType.JointFootLeft, TrackedJointType.JointFootRight);
            AppData.Settings.ConfigureDevice(baseWrapper);
            AppData.Settings.ConfigureDevice(overrideWrapper);

            var waist = AddTracker(TrackerType.TrackerWaist);
            waist.PositionSource = SourceTo(baseWrapper);
            AppData.Settings.Trackers.Add(waist);

            var viewModel = new SmartPresetConfiguratorViewModel(overrideWrapper);
            viewModel.SelectedPreset = viewModel.Presets
                .First(preset => preset.Id == TrackerPresetId.ThreePoint);

            PresetFusionRequest request = null;
            viewModel.FusionRequested += (_, payload) => request = payload;

            viewModel.Apply();
            Assert.True(viewModel.IsConflictPromptOpen);

            viewModel.FuseDevices();

            // The fusion handoff carries both devices and nothing was applied
            Assert.False(viewModel.IsConflictPromptOpen);
            Assert.NotNull(request);
            Assert.Equal(overrideWrapper, request!.Device);
            Assert.Equal(baseWrapper, Assert.Single(request.ConflictingDevices));
            Assert.Equal(baseWrapper.DeviceKey, waist.PositionSource!.DeviceKey);
            Assert.True(waist.IsActiveEnabled);
        }
        finally
        {
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // WaistOnly: the single-IMU package anchors the waist to the HMD
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void WaistOnlyPresetAnchorsWaistToHmd()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        try
        {
            var (wrapper, _) = RegisterDevice("TESTIMU", "IMU device",
                TrackedJointType.JointSpineWaist);
            AppData.Settings.ConfigureDevice(wrapper);

            var viewModel = new SmartPresetConfiguratorViewModel(wrapper);
            Assert.Equal(TrackerPresetId.WaistOnly, viewModel.SelectedPreset!.Id);

            viewModel.Apply();

            var waist = FindTracker(TrackerType.TrackerWaist)!;
            Assert.True(waist.IsActiveEnabled);
            Assert.Null(waist.PositionSource); // Base device: automatic binding
            Assert.NotNull(waist.Anchor);
            Assert.Equal(AnchorTargetKind.Hmd, waist.Anchor!.TargetKind);
            Assert.Equal(AnchorFrameMode.YawOnly, waist.Anchor.FrameMode);
            Assert.Equal(AnchorPositionBehavior.ReplacePosition, waist.Anchor.PositionBehavior);
        }
        finally
        {
            Restore(previous);
        }
    }

    // ------------------------------------------------------------------
    // Rendered view: package-card styling, layout, silhouette interaction
    // ------------------------------------------------------------------

    [AvaloniaFact]
    public void RenderedPresetCardsStretchAndMoveSelectedStyleOnClick()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        var window = new Window();
        SmartPresetConfiguratorViewModel viewModel = null;
        try
        {
            var (wrapper, _) = RegisterDevice("TESTBASE", "Base device",
                TrackedJointType.JointSpineWaist,
                TrackedJointType.JointFootLeft, TrackedJointType.JointFootRight);
            AppData.Settings.TeachingTipShownSilhouetteOverride = true;
            AppData.Settings.ConfigureDevice(wrapper);
            viewModel = new SmartPresetConfiguratorViewModel(wrapper);

            // Deliberately mimic the Devices-page host: the configurator's
            // inherited DataContext is not its preset VM.
            var configurator = new SmartPresetConfigurator
            {
                DataContext = new object(),
                ViewModel = viewModel
            };
            window = new Window { Content = configurator, Width = 1100, Height = 760 };
            window.Show();
            FlushLayout(window);

            var selected = PackageItem(configurator, viewModel.SelectedPreset);
            var threePoint = viewModel.Presets.First(preset => preset.Id == TrackerPresetId.ThreePoint);
            var unselected = PackageItem(configurator, threePoint);
            Assert.NotSame(selected, unselected);

            Assert.True(selected.IsSelected);
            Assert.False(unselected.IsSelected);

            Click(window, unselected);
            FlushLayout(window);

            Assert.Same(threePoint, viewModel.SelectedPreset);
            Assert.False(selected.IsSelected);
            Assert.True(unselected.IsSelected);
        }
        finally
        {
            window.Close();
            viewModel?.Close();
            Restore(previous);
        }
    }

    [AvaloniaFact]
    public void SilhouetteUsesExplicitVmAndJointClickOpensItsSourcePicker()
    {
        EnsureLoggerInitialized();
        var previous = Reset();
        var window = new Window();
        SmartPresetConfiguratorViewModel viewModel = null;
        try
        {
            var (wrapper, _) = RegisterDevice("TESTBASE", "Base device",
                TrackedJointType.JointSpineWaist,
                TrackedJointType.JointFootLeft, TrackedJointType.JointFootRight);
            AppData.Settings.TeachingTipShownSilhouetteOverride = true;
            AppData.Settings.ConfigureDevice(wrapper);
            var waist = AddTracker(TrackerType.TrackerWaist);
            AppData.Settings.Trackers.Add(waist);
            viewModel = new SmartPresetConfiguratorViewModel(wrapper);

            var configurator = new SmartPresetConfigurator
            {
                DataContext = new object(),
                ViewModel = viewModel
            };
            window = new Window { Content = configurator, Width = 1100, Height = 760 };
            window.Show();
            FlushLayout(window);

            var silhouette = Assert.Single(GetAll<BodySilhouetteControl>(configurator));
            Assert.Same(viewModel, silhouette.ViewModel);
            Assert.NotSame(viewModel, silhouette.DataContext);

            var jointButtons = GetAll<Button>(silhouette)
                .Where(button => button.DataContext is SilhouetteJointNode).ToList();
            Assert.Equal(PresetSilhouetteLayout.Roles.Length, jointButtons.Count);
            var waistButton = jointButtons.Single(button =>
                ((SilhouetteJointNode)button.DataContext).Role == TrackerType.TrackerWaist);
            Assert.True(waistButton.IsEnabled);

            Click(window, waistButton);
            FlushLayout(window);

            var openedDialog = Assert.Single(LargeDialog.OpenDialogs);
            Assert.True(openedDialog.IsOpen);
            var picker = Assert.IsType<JointSourcePicker>(openedDialog.Child);
            var pickerViewModel = Assert.IsType<JointSourcePickerViewModel>(picker.DataContext);
            Assert.Equal(TrackerType.TrackerWaist, pickerViewModel.Tracker.Role);
            Assert.True(pickerViewModel.Tracker.IsDetached);
            Assert.NotSame(waist, pickerViewModel.Tracker);

            openedDialog.HideImmediate();
        }
        finally
        {
            foreach (var d in LargeDialog.OpenDialogs.ToList())
                d.HideImmediate();
            window.Close();
            viewModel?.Close();
            Restore(previous);
        }
    }

    private static ListBoxItem PackageItem(SmartPresetConfigurator configurator,
        PresetPackageItem package) => GetAll<ListBoxItem>(configurator)
        .Single(item => ReferenceEquals(item.DataContext, package));

    private static IEnumerable<T> GetAll<T>(Visual root) where T : Visual
        => root.GetVisualDescendants().OfType<T>();

    private static void Click(Window window, Control control)
    {
        var center = new Point(control.Bounds.Width / 2, control.Bounds.Height / 2);
        var inWindow = control.TranslatePoint(center, window);
        Assert.True(inWindow.HasValue,
            $"{control.Name ?? control.GetType().Name} is not inside the window");
        window.MouseDown(inWindow.Value, MouseButton.Left);
        window.MouseUp(inWindow.Value, MouseButton.Left);
    }

    private static void FlushLayout(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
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

        // Overrides the interface default (SevenPoint) for package seeding
        public TrackerPresetId DefaultRecommendedPreset { get; set; } =
            TrackerPresetId.WaistOnly;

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
