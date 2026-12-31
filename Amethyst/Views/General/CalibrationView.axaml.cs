using System.Numerics;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Controls;
using Amethyst.Models;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using CommunityToolkit.Mvvm.Input;
using FluentAvalonia.UI.Controls;
using TrackingDevice = Amethyst.Models.TrackingDevice;

namespace Amethyst.Views.General;

public partial class CalibrationView : UserControl
{
    private int _captureModeClicksCount;
    private bool _showSkeletonPrevious = true;
    private bool _isFixedHeightCalibration;
    private static string _calibratingDeviceGuid = "";
    private VlcBitmapPlayer _previewPlayer;

    private GeneralViewModel Context => DataContext as GeneralViewModel;

    // Read the calibrating device's cached joint pose: a lock-free snapshot
    // written by the update loop each frame. Preserves the legacy "or the
    // first joint, or default" fallback of the old hook/rto pose caches.
    private static (Vector3 Position, Quaternion Orientation) GetCachedJointPose(
        string deviceGuid, TrackedJointType role)
    {
        var deviceKey = AppPlugins.GetDeviceByKeyOrGuid(deviceGuid)?.DeviceKey ?? deviceGuid;
        if (!Interfacing.DeviceJointPoses.TryGetValue(deviceKey, out var joints))
            return default;

        return joints.TryGetValue(role, out var pose)
            ? pose
            : joints.Values.FirstOrDefault();
    }

    // Get (or create) the calibration record of the currently calibrated device
    private CalibrationRecord GetOrCreateCalibration()
    {
        var wrapper = AppPlugins.GetDeviceByKeyOrGuid(_calibratingDeviceGuid);
        var deviceKey = wrapper?.DeviceKey ?? _calibratingDeviceGuid;
        var calibration = AppData.Settings.Calibrations.GetValueOrDefault(deviceKey);

        if (calibration is not null)
        {
            if (wrapper is not null)
            {
                calibration.DeviceFamilyId ??= wrapper.Identity.DeviceFamilyId;
                calibration.HardwareSerial ??= wrapper.Device.HardwareSerial;
            }
            CalibrationInheritanceManager.MarkExplicitlyCalibrated(AppData.Settings, deviceKey);
            return calibration;
        }

        calibration = new CalibrationRecord
        {
            DeviceFamilyId = wrapper?.Identity.DeviceFamilyId,
            HardwareSerial = wrapper?.Device.HardwareSerial,
            LastCalibratedUtc = DateTimeOffset.UtcNow
        };
        AppData.Settings.Calibrations[deviceKey] = calibration;
        return calibration;
    }

    public CalibrationView()
    {
        InitializeComponent();
        Unloaded += (_, _) =>
        {
            StopAndDisposePreviewVideo();
            StopAndDisposePluginPreviewVideo();
        };
    }

    private void EnsurePreviewPlayer(bool autoPlay)
    {
        if (_previewPlayer is not null)
        {
            if (autoPlay) _previewPlayer.Play();
            else _previewPlayer.Stop();
            return;
        }

        _previewPlayer = new VlcBitmapPlayer(960, 540);
        _previewPlayer.Initialize(
            CalibrationPreviewMediaElement,
            "avares://Amethyst/Assets/Visuals/CalibrationDirections.mp4",
            "CalibrationDirections.mp4",
            autoPlay);
    }

    private void StopAndDisposePreviewVideo()
    {
        _previewPlayer?.Dispose();
        _previewPlayer = null;
    }

    [RelayCommand]
    public void OpenCalibrationPane()
    {
        CalibrationButton_Click(this, new RoutedEventArgs());
    }

    private async void TrackingDeviceTreeView_ItemInvoked(object o, SelectionChangedEventArgs args)
    {
        // Don't even care if we're not set up yet
        if (!Shared.General.GeneralTabSetupFinished) return;
        if (args.AddedItems.Count <= 0) return;

        var selectedItem = args.AddedItems[0];
        var selectedContainer = TrackingDeviceTreeView.ContainerFromItem(selectedItem);
        TrackingDeviceTreeView.SelectedItem = null; // Allow re-selecting the same item next time

        var node = selectedItem as TrackingDevice ?? (selectedItem as CalibrationDeviceItem)?.Device;

        // Block erred device selects
        if (node is null || node.StatusError)
        {
            // Set the correct target
            NoCalibrationTeachingTip.Target = selectedContainer;

            // Hide the tail and open the tip
            NoCalibrationTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
            NoCalibrationTeachingTip.PreferredPlacement = TeachingTipPlacementMode.Bottom;

            Shared.Main.InterfaceBlockerGrid.IsHitTestVisible = true;
            NoCalibrationTeachingTip.IsOpen = true;

            await Task.Delay(300);
            return; // Give up
        }

        // Offer the device's own routine when its plugin provides one
        var pluginCalibration = PluginCalibrationOf(node.Guid);
        var hasHeadOrWaist = node.TrackedJoints.Any(x =>
            x.Role is TrackedJointType.JointHead or TrackedJointType.JointSpineWaist);

        // If no actual calibration is supported:
        // Allow calibration when HeadsetPose == null if the device provides
        // JointHead / JointSpineWaist (1-point fixed-height) or has an ICalibrationProvider.
        if (AppPlugins.CurrentServiceEndpoint.ControllerInputActions == null &&
            !hasHeadOrWaist &&
            pluginCalibration is null)
        {
            // Set the correct target
            NoCalibrationTeachingTip.Target = selectedContainer;

            // Hide the tail and open the tip
            NoCalibrationTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
            NoCalibrationTeachingTip.PreferredPlacement = TeachingTipPlacementMode.Bottom;

            Shared.Main.InterfaceBlockerGrid.IsHitTestVisible = true;
            NoCalibrationTeachingTip.IsOpen = true;

            await Task.Delay(300);
            return; // Give up
        }

        // Show the calibration choose pane / calibration
        AutoCalibrationPane.IsVisible = false;
        ManualCalibrationPane.IsVisible = false;
        PluginCalibrationPane.IsVisible = false;

        CalibrationModeSelectView.DisplayMode = SplitViewDisplayMode.Inline;
        CalibrationModeSelectView.IsPaneOpen = true;

        CalibrationRunningView.DisplayMode = SplitViewDisplayMode.Overlay;
        CalibrationRunningView.IsPaneOpen = false;

        Context.IsNavigationAllowed = false;

        // Set the app state
        Interfacing.CurrentAppState = "calibration";

        // Set the calibration device
        _calibratingDeviceGuid = node.Guid;

        PluginCalibrationButton.IsVisible = pluginCalibration is not null;

        _showSkeletonPrevious = AppData.Settings.SkeletonPreviewEnabled; // Back up
        Context.IsSkeletonPreviewEnabled = true; // Change to show

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);

        // Used as head position override -> calibrate
        var headOverride = AppData.Settings.Trackers.Any(x => x.Role is TrackerType.TrackerHead && x.IsActive &&
                                                              x.PositionManagingDeviceGuid == node.Guid);

        // If auto-calibration is supported:
        // - HeadsetPose == null (Null HMD / OSC): 1-point fixed-height supports JointHead or JointSpineWaist
        // - HeadsetPose != null: standard 3-point requires JointHead or headOverride
        var supportsAutoCalibration = AppPlugins.CurrentServiceEndpoint.HeadsetPose == null
            ? hasHeadOrWaist
            : node.TrackedJoints.Any(x => x.Role == TrackedJointType.JointHead) || headOverride;

        if (supportsAutoCalibration)
        {
            // If manual calibration is not supported (or HeadsetPose == null -> 1-point fixed-height),
            // proceed straight to automatic; with a plugin routine available, let the user choose
            if (pluginCalibration is null &&
                (AppPlugins.CurrentServiceEndpoint.HeadsetPose is null ||
                 AppPlugins.CurrentServiceEndpoint.ControllerInputActions is null ||
                 headOverride))
                ExecuteAutomaticCalibration();

            return; // Else open the selection pane
        }

        // A plugin routine also beats the manual fallback: open the selection pane
        if (pluginCalibration is not null) return;

        // Still here? the test must have failed then
        Logger.Info($"Device ({node.Name}, {node.Guid}) does not provide a {TrackedJointType.JointHead} " +
                    "and can't be calibrated with automatic calibration! Proceeding to manual now...");

        // Open the pane and start the calibration
        await ExecuteManualCalibration();
    }


    private void NoCalibrationTeachingTip_Closed(TeachingTip sender, TeachingTipClosedEventArgs args)
    {
        Shared.Main.InterfaceBlockerGrid.IsHitTestVisible = false;
    }

    private void CaptureModeTeachingTip_Closed(TeachingTip sender, TeachingTipClosedEventArgs args)
    {
        Shared.Main.InterfaceBlockerGrid.IsHitTestVisible = false;
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
    }

    private void AutoCalibrationButton_Click(object sender, RoutedEventArgs e)
    {
        ExecuteAutomaticCalibration();
    }

    private async void ManualCalibrationButton_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteManualCalibration();
    }

    private async void StartAutoCalibrationButton_Click(object sender, RoutedEventArgs e)
    {
        // Set up the calibration image : start
        EnsurePreviewPlayer(autoPlay: true);

        // Set the [calibration pending] bool
        Context.IsCalibrating = true;
        Context.AutoCalibrationStillPending = true;

        // Play a nice sound - starting
        AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationStart);
        CalibrationCaptureModeToggleButton.IsEnabled = false;
        CalibrationCaptureModeToggleButton.BorderThickness = new Thickness(0);

        // Disable the start button and change [cancel]'s text
        CalibrationPointsNumberBox.IsEnabled = false;
        StandingHeightNumberBox.IsEnabled = false;

        DiscardAutoCalibrationButton.Content =
            Interfacing.LocalizedJsonString("/GeneralPage/Buttons/Abort");

        if (_isFixedHeightCalibration)
            // 1-point center & fixed-height calibration (Null HMD / VRChat OSC)
            await _CalibrateFixedHeight();
        else if (Context.CalibrationRotationOnly)
            // Rotation-only calibration
            await _CalibrateAutomaticRotation();
        else
            // Actual automatic calibration
            await _CalibrateAutomatic();

        // Reset by re-reading the settings if aborted
        if (!Context.IsCalibrating)
        {
            lock (Interfacing.UpdateLock)
            {
                AppData.Settings.ReadSettings();
                AppData.Settings.CheckSettings();
            }

            AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationAborted);
        }
        // Else save I guess
        else
        {
            AppData.Settings.SaveSettings();
            AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationComplete);
        }

        // Notify that we're finished
        CalibrationCountdownLabel.Text = "~";
        CalibrationInstructionsLabel.Text =
            Interfacing.LocalizedJsonString(Context.IsCalibrating ? "/GeneralPage/Calibration/Captions/Done" : "/GeneralPage/Calibration/Captions/Aborted");

        await Task.Delay(2200);

        // Exit the pane
        CalibrationDeviceSelectView.DisplayMode = SplitViewDisplayMode.Overlay;
        CalibrationDeviceSelectView.IsPaneOpen = false;

        CalibrationModeSelectView.DisplayMode = SplitViewDisplayMode.Overlay;
        CalibrationModeSelectView.IsPaneOpen = false;

        CalibrationRunningView.DisplayMode = SplitViewDisplayMode.Overlay;
        CalibrationRunningView.IsPaneOpen = false;

        Context.IsNavigationAllowed = true;
        Interfacing.CurrentAppState = "general";

        Context.IsCalibrating = false; // We're finished
        Context.AutoCalibrationStillPending = false;

        Context.IsSkeletonPreviewEnabled = _showSkeletonPrevious; // Change to whatever
    }

    private async Task _CalibrateAutomaticRotation()
    {
        // Head joint position with HMD orientation
        (Vector3 Position, Quaternion Orientation) headHmdPose = (Vector3.Zero, Quaternion.Identity);

        // Reset the origin
        GetOrCreateCalibration().Origin = Vector3.Zero;

        // Setup helper variables
        await Task.Delay(1000);

        // Wait for the user to move
        CalibrationInstructionsLabel.Text =
            Interfacing.LocalizedJsonString("/GeneralPage/Calibration/Captions/Orientation/Stand");

        if (AppData.Settings.PoseCaptureAutomatic)
        {
            // Stability capture mode - wait until stable enough
            var signaledStabilityOnce = false;
            var moveController = new JointStabilityDetector();

            while (Context.IsCalibrating)
            {
                var stability = moveController.Update(GetCachedJointPose(
                    _calibratingDeviceGuid, TrackedJointType.JointHead).Position);

                PointCaptureStabilityBorder.BorderThickness = new Thickness(
                    stability.Map(0.0, 0.9, 4.0, 20.0));
                PointCaptureStabilityBorder.BorderBrush = Shared.Main.NeutralBrush
                    .Blend(Shared.Main.AttentionBrush, stability);

                switch (stability)
                {
                    case > 0.9 when !signaledStabilityOnce:
                        AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationTick);
                        signaledStabilityOnce = true;
                        break;
                    case < 0.3 when signaledStabilityOnce:
                        signaledStabilityOnce = false;
                        break;
                }

                if (stability > 0.95)
                    break; // End the loop

                await Task.Delay(100);
            }
        }
        else
        {
            // Standard capture mode - wait 3 seconds
            for (var i = 3; i >= 0; i--)
            {
                if (!Context.IsCalibrating) break; // Check for exiting

                // Update the countdown label
                CalibrationCountdownLabel.Text = i.ToString();

                // Exit if aborted
                if (!Context.IsCalibrating) break;

                // Play a nice sound - tick / move
                if (i > 0) // Don't play the last one!
                    AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationTick);

                await Task.Delay(1000);
                if (!Context.IsCalibrating) break; // Check for exiting
            }
        }

        CalibrationInstructionsLabel.Text = Interfacing.LocalizedJsonString(
            $"/GeneralPage/Calibration/Captions/Orientation/" +
            $"LookAt/{(_calibratingDeviceGuid.Contains("KINECT") ? "Kinect" : "Other")}");

        if (AppData.Settings.PoseCaptureAutomatic)
        {
            // Stability capture mode - wait until moved at least 0.5m
            var signaledStabilityOnce = false;
            var moveController = new JointStabilityDetector();

            while (Context.IsCalibrating)
            {
                var stability = moveController.Update(Interfacing
                    .Plugins.GetHmdPose.Orientation.EulerAngles());

                PointCaptureStabilityBorder.BorderThickness = new Thickness(
                    stability.Map(0.0, 0.9, 4.0, 20.0));
                PointCaptureStabilityBorder.BorderBrush = Shared.Main.NeutralBrush
                    .Blend(Shared.Main.AttentionBrush, stability);

                switch (stability)
                {
                    case > 0.9 when !signaledStabilityOnce:
                        AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationTick);
                        signaledStabilityOnce = true;
                        break;
                    case < 0.3 when signaledStabilityOnce:
                        signaledStabilityOnce = false;
                        break;
                }

                if (stability > 0.95)
                {
                    // Add the position and break the loop
                    headHmdPose = (AppData.Settings.Trackers.FirstOrDefault(
                                       x => x.Role is TrackerType.TrackerHead && x.IsActive, null)?.Position ??
                                   Vector3.Zero, Interfacing.Plugins.GetHmdPose.Orientation);

                    CalibrationInstructionsLabel.Text = Interfacing.LocalizedJsonString(
                        "/GeneralPage/Calibration/Captions/Captured");

                    break;
                }

                await Task.Delay(100);
            }
        }
        else
        {
            // Standard capture mode - wait 3 seconds
            for (var i = 3; i >= 0; i--)
            {
                if (!Context.IsCalibrating) break; // Check for exiting

                // Update the countdown label
                CalibrationCountdownLabel.Text = i.ToString();

                switch (i)
                {
                    // Play a nice sound - tick / stand (w/o the last one!)
                    case > 0:
                        AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationTick);
                        break;

                    // Capture user's position at t_end-1, update the label text
                    case 0:
                        headHmdPose = (AppData.Settings.Trackers.FirstOrDefault(
                                           x => x.Role is TrackerType.TrackerHead && x.IsActive, null)?.Position ??
                                       Vector3.Zero, Interfacing.Plugins.GetHmdPose.Orientation);

                        CalibrationInstructionsLabel.Text = Interfacing.LocalizedJsonString(
                            "/GeneralPage/Calibration/Captions/Captured");
                        break;
                }

                await Task.Delay(1000);
                if (!Context.IsCalibrating) break; // Check for exiting
            }
        }

        // Exit if aborted
        if (Context.IsCalibrating)
        {
            // Play a nice sound - tick / captured
            AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationPointCaptured);

            await Task.Delay(1000);
        }

        // Bring back the standard stability border (optional)
        PointCaptureStabilityBorder.BorderThickness = new Thickness(Context.IsCalibrating ? 20 : 4);
        PointCaptureStabilityBorder.BorderBrush = Context.IsCalibrating ?
            Shared.Main.AttentionBrush :
            Shared.Main.CriticalBrush;

        // Do the actual calibration after capturing points
        if (Context.IsCalibrating)
        {
            // Calibrate (AmethystSupport/CLI)
            var (translation, rotation) = (
                new Vector3(0f, 1.7f, 0f) - headHmdPose.Position,
                Quaternion.CreateFromYawPitchRoll(Support.QuaternionYaw(headHmdPose.Orientation), 0, 0));

            Logger.Info("Automatic orientation calibration concluded!\n" +
                        $"Head position: {headHmdPose.Position}\n" +
                        $"HMD orientation: {headHmdPose.Orientation}\n" +
                        $"Recovered t: {translation}\n" +
                        $"Recovered R: {rotation}");

            var calibration = GetOrCreateCalibration();
            calibration.Rotation = rotation;
            calibration.Translation = translation;
            calibration.Origin = Vector3.Zero;
        }
    }

    private async Task _CalibrateAutomatic()
    {
        // Reset the origin
        GetOrCreateCalibration().Origin = Vector3.Zero;

        // Setup helper variables
        List<Vector3> hmdPositions = [], headPositions = [];
        await Task.Delay(1000);

        // Loop over total 3 points (by default)
        for (var point = 0; point < AppData.Settings.CalibrationPointsNumber; point++)
        {
            // Wait for the user to move
            CalibrationInstructionsLabel.Text =
                Interfacing.LocalizedJsonString("/GeneralPage/Calibration/Captions/Move")
                    .Format(point + 1, AppData.Settings.CalibrationPointsNumber);

            if (AppData.Settings.PoseCaptureAutomatic)
            {
                // Stability capture mode - wait until moved at least 0.5m
                var signaledStabilityOnce = false;
                var moveController = new JointStabilityDetector { Target = GetCachedJointPose(_calibratingDeviceGuid, TrackedJointType.JointHead).Position };

                while (Context.IsCalibrating)
                {
                    var stability = moveController.Update(GetCachedJointPose(
                        _calibratingDeviceGuid, TrackedJointType.JointHead).Position);

                    PointCaptureStabilityBorder.BorderThickness = new Thickness(
                        stability.Map(0.0, 0.9, 4.0, 20.0));
                    PointCaptureStabilityBorder.BorderBrush = Shared.Main.NeutralBrush
                        .Blend(Shared.Main.AttentionBrush, stability);

                    switch (stability)
                    {
                        case > 0.9 when !signaledStabilityOnce:
                            AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationTick);
                            signaledStabilityOnce = true;
                            break;
                        case < 0.3 when signaledStabilityOnce:
                            signaledStabilityOnce = false;
                            break;
                    }

                    if (stability > 0.95)
                        break; // End the loop

                    await Task.Delay(100);
                }
            }
            else
            {
                // Standard capture mode - wait 3 seconds
                for (var i = 3; i >= 0; i--)
                {
                    if (!Context.IsCalibrating) break; // Check for exiting

                    // Update the countdown label
                    CalibrationCountdownLabel.Text = i.ToString();

                    // Exit if aborted
                    if (!Context.IsCalibrating) break;

                    // Play a nice sound - tick / move
                    if (i > 0) // Don't play the last one!
                        AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationTick);

                    await Task.Delay(1000);
                    if (!Context.IsCalibrating) break; // Check for exiting
                }
            }

            CalibrationInstructionsLabel.Text =
                Interfacing.LocalizedJsonString("/GeneralPage/Calibration/Captions/Stand")
                    .Format(point + 1, AppData.Settings.CalibrationPointsNumber);

            if (AppData.Settings.PoseCaptureAutomatic)
            {
                // Stability capture mode - wait until moved at least 0.5m
                var signaledStabilityOnce = false;
                var moveController = new JointStabilityDetector();

                while (Context.IsCalibrating)
                {
                    var stability = moveController.Update(GetCachedJointPose(
                        _calibratingDeviceGuid, TrackedJointType.JointHead).Position);

                    PointCaptureStabilityBorder.BorderThickness = new Thickness(
                        stability.Map(0.0, 0.9, 4.0, 20.0));
                    PointCaptureStabilityBorder.BorderBrush = Shared.Main.NeutralBrush
                        .Blend(Shared.Main.AttentionBrush, stability);

                    switch (stability)
                    {
                        case > 0.9 when !signaledStabilityOnce:
                            AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationTick);
                            signaledStabilityOnce = true;
                            break;
                        case < 0.3 when signaledStabilityOnce:
                            signaledStabilityOnce = false;
                            break;
                    }

                    if (stability > 0.95)
                    {
                        // Add the position and break the loop
                        hmdPositions.Add(Interfacing.Plugins.GetHmdPose.Position);
                        headPositions.Add(GetCachedJointPose(_calibratingDeviceGuid, TrackedJointType.JointHead).Position);

                        CalibrationInstructionsLabel.Text = Interfacing.LocalizedJsonString(
                            "/GeneralPage/Calibration/Captions/Captured");

                        break;
                    }

                    await Task.Delay(100);
                }
            }
            else
            {
                // Standard capture mode - wait 3 seconds
                for (var i = 3; i >= 0; i--)
                {
                    if (!Context.IsCalibrating) break; // Check for exiting

                    // Update the countdown label
                    CalibrationCountdownLabel.Text = i.ToString();

                    switch (i)
                    {
                        // Play a nice sound - tick / stand (w/o the last one!)
                        case > 0:
                            AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationTick);
                            break;

                        // Capture user's position at t_end-1, update the label text
                        case 0:
                            hmdPositions.Add(Interfacing.Plugins.GetHmdPose.Position);
                            headPositions.Add(GetCachedJointPose(_calibratingDeviceGuid, TrackedJointType.JointHead).Position);

                            CalibrationInstructionsLabel.Text = Interfacing.LocalizedJsonString(
                                "/GeneralPage/Calibration/Captions/Captured");
                            break;
                    }

                    await Task.Delay(1000);
                    if (!Context.IsCalibrating) break; // Check for exiting
                }
            }

            // Exit if aborted
            if (!Context.IsCalibrating) break;

            // Play a nice sound - tick / captured
            AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationPointCaptured);

            await Task.Delay(1000);
            if (!Context.IsCalibrating) break; // Check for exiting
        }

        // Bring back the standard stability border (optional)
        PointCaptureStabilityBorder.BorderThickness = new Thickness(Context.IsCalibrating ? 20 : 4);
        PointCaptureStabilityBorder.BorderBrush = Context.IsCalibrating ?
            Shared.Main.AttentionBrush :
            Shared.Main.CriticalBrush;

        // Do the actual calibration after capturing points
        if (Context.IsCalibrating)
        {
            // Calibrate (AmethystSupport/CLI)
            var (translation, rotation) = JacobiSvd.RecoverTransformation(
                headPositions.ToArray(), hmdPositions.ToArray());

            Logger.Info("Automatic calibration concluded!\n" +
                        $"Head positions: {headPositions.ToArray()}\n" +
                        $"HMD positions: {hmdPositions.ToArray()}\n" +
                        $"Recovered t: {translation}\n" +
                        $"Recovered R: {rotation}");

            var calibration = GetOrCreateCalibration();
            calibration.Rotation = rotation;
            calibration.Translation = translation;
            calibration.Origin = Vector3.Zero;
        }
    }

    /// <summary>
    ///     Computes a 1-point center &amp; fixed-height calibration transform
    ///     aligning the user's horizontal forward direction to -Z (OpenVR/VRChat
    ///     forward), centering XZ on the user's standing position, and placing
    ///     <paramref name="sensorHeadPos" /> at Y = <paramref name="standingHeightMeters" />
    ///     (putting the floor at Y = 0).
    /// </summary>
    internal static (Vector3 Origin, Quaternion Rotation) ComputeFixedHeightCalibration(
        Vector3 sensorHeadPos,
        Vector3? leftShoulderPos,
        Vector3? rightShoulderPos,
        float standingHeightMeters)
    {
        if (!float.IsFinite(standingHeightMeters) || standingHeightMeters <= 0f)
            standingHeightMeters = 1.70f;

        var rotation = Quaternion.Identity;
        if (leftShoulderPos.HasValue && rightShoulderPos.HasValue)
        {
            var shoulderRight = rightShoulderPos.Value - leftShoulderPos.Value;
            shoulderRight.Y = 0f;
            if (shoulderRight.LengthSquared() > 1e-6f)
            {
                // Right-handed Y-up: up (+Y) x right = forward; target forward = -Z
                var forward = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, shoulderRight));
                var yaw = MathF.Atan2(forward.X, -forward.Z);
                rotation = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw));
            }
        }

        var rotatedHead = Vector3.Transform(sensorHeadPos, rotation);
        var origin = new Vector3(-rotatedHead.X, standingHeightMeters - rotatedHead.Y, -rotatedHead.Z);
        return (origin, rotation);
    }

    private async Task _CalibrateFixedHeight()
    {
        // Reset the origin pivot
        GetOrCreateCalibration().Origin = Vector3.Zero;

        var device = AppPlugins.GetDeviceByKeyOrGuid(_calibratingDeviceGuid);
        var hasHead = device?.TrackedJoints.Any(j => j.Role == TrackedJointType.JointHead) ?? true;
        var hasShoulders = device is not null &&
                           device.TrackedJoints.Any(j => j.Role == TrackedJointType.JointShoulderLeft) &&
                           device.TrackedJoints.Any(j => j.Role == TrackedJointType.JointShoulderRight);
        var anchorJointRole = hasHead ? TrackedJointType.JointHead : TrackedJointType.JointSpineWaist;

        await Task.Delay(1000);
        if (!Context.IsCalibrating) return;

        CalibrationInstructionsLabel.Text =
            Interfacing.LocalizedJsonString("/GeneralPage/Calibration/Captions/FixedHeight/Stand");

        Vector3 capturedPos = Vector3.Zero;
        Vector3? capturedLeftShoulder = null;
        Vector3? capturedRightShoulder = null;

        void CaptureStandingPose()
        {
            capturedPos = GetCachedJointPose(_calibratingDeviceGuid, anchorJointRole).Position;
            if (hasShoulders)
            {
                capturedLeftShoulder = GetCachedJointPose(_calibratingDeviceGuid, TrackedJointType.JointShoulderLeft).Position;
                capturedRightShoulder = GetCachedJointPose(_calibratingDeviceGuid, TrackedJointType.JointShoulderRight).Position;
            }
        }

        if (AppData.Settings.PoseCaptureAutomatic)
        {
            var signaledStabilityOnce = false;
            var moveController = new JointStabilityDetector();

            while (Context.IsCalibrating)
            {
                var stability = moveController.Update(
                    GetCachedJointPose(_calibratingDeviceGuid, anchorJointRole).Position);

                PointCaptureStabilityBorder.BorderThickness = new Thickness(
                    stability.Map(0.0, 0.9, 4.0, 20.0));
                PointCaptureStabilityBorder.BorderBrush = Shared.Main.NeutralBrush
                    .Blend(Shared.Main.AttentionBrush, stability);

                switch (stability)
                {
                    case > 0.9 when !signaledStabilityOnce:
                        AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationTick);
                        signaledStabilityOnce = true;
                        break;
                    case < 0.3 when signaledStabilityOnce:
                        signaledStabilityOnce = false;
                        break;
                }

                if (stability > 0.95)
                {
                    CaptureStandingPose();
                    CalibrationInstructionsLabel.Text =
                        Interfacing.LocalizedJsonString("/GeneralPage/Calibration/Captions/Captured");
                    break;
                }

                await Task.Delay(100);
            }
        }
        else
        {
            for (var i = 3; i >= 0; i--)
            {
                if (!Context.IsCalibrating) break;

                CalibrationCountdownLabel.Text = i.ToString();

                switch (i)
                {
                    case > 0:
                        AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationTick);
                        break;
                    case 0:
                        CaptureStandingPose();
                        CalibrationInstructionsLabel.Text =
                            Interfacing.LocalizedJsonString("/GeneralPage/Calibration/Captions/Captured");
                        break;
                }

                await Task.Delay(1000);
                if (!Context.IsCalibrating) break;
            }
        }

        if (Context.IsCalibrating)
        {
            AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationPointCaptured);
            await Task.Delay(1000);
        }

        PointCaptureStabilityBorder.BorderThickness = new Thickness(Context.IsCalibrating ? 20 : 4);
        PointCaptureStabilityBorder.BorderBrush = Context.IsCalibrating
            ? Shared.Main.AttentionBrush
            : Shared.Main.CriticalBrush;

        if (Context.IsCalibrating)
        {
            var standingHeightMeters = (float)(StandingHeightNumberBox.Value ?? 1.70m);
            var targetHeight = hasHead ? standingHeightMeters : standingHeightMeters * 0.53f;

            var (translation, rotation) = ComputeFixedHeightCalibration(
                capturedPos, capturedLeftShoulder, capturedRightShoulder, targetHeight);

            Logger.Info("1-point fixed-height calibration concluded!\n" +
                        $"Anchor joint: {anchorJointRole} at {capturedPos}\n" +
                        $"Standing height: {standingHeightMeters:F2} m (target joint height: {targetHeight:F2} m)\n" +
                        $"Recovered t: {translation}\n" +
                        $"Recovered R: {rotation}");

            var calibration = GetOrCreateCalibration();
            calibration.Rotation = rotation;
            calibration.Translation = translation;
            calibration.Origin = Vector3.Zero;
            calibration.LastCalibratedUtc = DateTimeOffset.UtcNow;
        }
    }

    private void CalibrationPointsNumberBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        // Don't even care if we're not set up yet
        if (!Shared.General.GeneralTabSetupFinished) return;

        // Attempt automatic fixes
        if (double.IsNaN(CalibrationPointsNumberBox.Value))
            CalibrationPointsNumberBox.Value = AppData.Settings.CalibrationPointsNumber;

        AppData.Settings.CalibrationPointsNumber = (uint)CalibrationPointsNumberBox.Value;
        AppData.Settings.SaveSettings(); // Save it

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
    }

    private void DiscardCalibrationButton_Click(object sender, RoutedEventArgs e)
    {
        _previewPlayer?.Stop();

        // Just exit
        if (!Context.IsCalibrating && !Context.AutoCalibrationStillPending)
        {
            CalibrationDeviceSelectView.DisplayMode = SplitViewDisplayMode.Overlay;
            CalibrationDeviceSelectView.IsPaneOpen = false;

            CalibrationModeSelectView.DisplayMode = SplitViewDisplayMode.Overlay;
            CalibrationModeSelectView.IsPaneOpen = false;

            CalibrationRunningView.DisplayMode = SplitViewDisplayMode.Overlay;
            CalibrationRunningView.IsPaneOpen = false;

            Context.IsNavigationAllowed = true;

            // Play a sound
            AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
            Interfacing.CurrentAppState = "general";

            Context.IsSkeletonPreviewEnabled = _showSkeletonPrevious; // Change to whatever
        }
        // Begin abort
        else
        {
            Context.IsCalibrating = false;
        }
    }


    private async void CalibrationButton_Click(object sender, RoutedEventArgs e)
    {
        var activeDevices = AppPlugins.ActiveDevices();

        // With a single active device: calibrate it directly
        if (activeDevices.Count < 2)
        {
            // Get our current device
            var trackingDevice = activeDevices.FirstOrDefault() ?? AppPlugins.PrimaryDevice;

            // If the status isn't OK, cry about it
            if (trackingDevice.StatusError)
            {
                // Reset target and open the tip
                NoCalibrationTeachingTip.Target = null;
                NoCalibrationTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
                NoCalibrationTeachingTip.PreferredPlacement = TeachingTipPlacementMode.BottomLeft;

                Shared.Main.InterfaceBlockerGrid.IsHitTestVisible = true;
                NoCalibrationTeachingTip.IsOpen = true;

                await Task.Delay(300);
                return; // Give up
            }

            // Show the calibration choose pane / calibration
            AutoCalibrationPane.IsVisible = false;
            ManualCalibrationPane.IsVisible = false;
            PluginCalibrationPane.IsVisible = false;

            CalibrationDeviceSelectView.DisplayMode = SplitViewDisplayMode.Overlay;
            CalibrationDeviceSelectView.IsPaneOpen = false;

            CalibrationModeSelectView.DisplayMode = SplitViewDisplayMode.Inline;
            CalibrationModeSelectView.IsPaneOpen = true;

            CalibrationRunningView.DisplayMode = SplitViewDisplayMode.Overlay;
            CalibrationRunningView.IsPaneOpen = false;

            Context.IsNavigationAllowed = false;

            // Set the app state
            Interfacing.CurrentAppState = "calibration";

            // Set the calibration device
            _calibratingDeviceGuid = trackingDevice.Guid;

            // Offer the device's own routine when its plugin provides one
            var pluginCalibration = PluginCalibrationOf(_calibratingDeviceGuid);
            PluginCalibrationButton.IsVisible = pluginCalibration is not null;

            _showSkeletonPrevious = AppData.Settings.SkeletonPreviewEnabled; // Back up
            Context.IsSkeletonPreviewEnabled = true; // Change to show

            // Play a sound
            AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);

            // If auto-calibration is supported:
            // - HeadsetPose == null (Null HMD / OSC): 1-point fixed-height supports JointHead or JointSpineWaist
            // - HeadsetPose != null: standard 3-point requires JointHead
            var hasHeadOrWaist = trackingDevice.TrackedJoints.Any(
                x => x.Role is TrackedJointType.JointHead or TrackedJointType.JointSpineWaist);
            var supportsAutoCalibration = AppPlugins.CurrentServiceEndpoint.HeadsetPose == null
                ? hasHeadOrWaist
                : trackingDevice.TrackedJoints.Any(x => x.Role == TrackedJointType.JointHead);

            if (supportsAutoCalibration)
            {
                // If manual calibration is not supported (or HeadsetPose == null -> 1-point fixed-height),
                // proceed straight to automatic; with a plugin routine available, let the user choose
                if (pluginCalibration is null &&
                    (AppPlugins.CurrentServiceEndpoint.HeadsetPose is null ||
                     AppPlugins.CurrentServiceEndpoint.ControllerInputActions is null ||
                     AppData.Settings.Trackers.Any( // The device is managing JointHead -> calibrate
                         x => x.Role is TrackerType.TrackerHead && x.IsActive &&
                              x.PositionManagingDeviceGuid == _calibratingDeviceGuid)))
                    ExecuteAutomaticCalibration();

                return; // Else open the selection pane
            }

            // A plugin routine also beats the manual fallback: open the selection pane
            if (pluginCalibration is not null) return;

            // Still here? the test must have failed then
            Logger.Info($"Device ({trackingDevice.Name}, {trackingDevice.Guid}) " +
                        $"does not provide a {TrackedJointType.JointHead} " +
                        "and can't be calibrated with automatic calibration! Proceeding to manual now...");

            // Open the pane and start the calibration
            await ExecuteManualCalibration();
        }
        else
        {
            // Show the device selector pane
            AutoCalibrationPane.IsVisible = false;
            ManualCalibrationPane.IsVisible = false;
            PluginCalibrationPane.IsVisible = false;


            // If all active devices are erred: cry about it
            if (activeDevices.All(device => device.StatusError))
            {
                // Reset target and open the tip
                NoCalibrationTeachingTip.Target = null;
                NoCalibrationTeachingTip.PreferredPlacement = TeachingTipPlacementMode.BottomLeft;

                // Hide the tail and open the tip
                NoCalibrationTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;

                Shared.Main.InterfaceBlockerGrid.IsHitTestVisible = true;
                NoCalibrationTeachingTip.IsOpen = true;

                await Task.Delay(300);
                return; // Give up
            }

            // Else proceed to calibration device pick
            TrackingDeviceTreeView.SelectedItem = null;
            CalibrationDeviceSelectView.DisplayMode = SplitViewDisplayMode.Inline;
            CalibrationDeviceSelectView.IsPaneOpen = true;

            CalibrationModeSelectView.DisplayMode = SplitViewDisplayMode.Overlay;
            CalibrationModeSelectView.IsPaneOpen = false;

            CalibrationRunningView.DisplayMode = SplitViewDisplayMode.Overlay;
            CalibrationRunningView.IsPaneOpen = false;

            Context.IsNavigationAllowed = false;
            Interfacing.CurrentAppState = "calibration";

            _showSkeletonPrevious = AppData.Settings.SkeletonPreviewEnabled; // Back up
            Context.IsSkeletonPreviewEnabled = true; // Change to show

            // Play a sound
            AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
        }
    }


    private void ExecuteAutomaticCalibration()
    {
        _isFixedHeightCalibration = AppPlugins.CurrentServiceEndpoint.HeadsetPose is null;

        Context.CalibrationRotationOnly = // Set up automatic calibration mode
            !_isFixedHeightCalibration &&
            AppPlugins.CurrentServiceEndpoint.HeadsetPose is not null &&
            AppPlugins.CurrentServiceEndpoint.HeadsetPose.Value.Position == Vector3.Zero &&
            AppPlugins.CurrentServiceEndpoint.HeadsetPose.Value.Orientation != Quaternion.Zero &&
            AppData.Settings.Trackers.Any(x =>
                x.Role is TrackerType.TrackerHead && x.IsActive &&
                x.PositionManagingDeviceGuid == _calibratingDeviceGuid);

        // Configure 1-point fixed-height vs multi-point controls
        CalibrationPointsRow.IsVisible = !_isFixedHeightCalibration && !Context.CalibrationRotationOnly;
        CalibrationPointsCaptionRow.IsVisible = !_isFixedHeightCalibration && !Context.CalibrationRotationOnly;
        FixedHeightRow.IsVisible = _isFixedHeightCalibration;
        FixedHeightCaptionRow.IsVisible = _isFixedHeightCalibration;

        if (_isFixedHeightCalibration)
        {
            StandingHeightNumberBox.IsEnabled = true;
            var isOsc = string.Equals(
                            AppPlugins.CurrentServiceEndpoint?.TrackingSystemName,
                            "OSC", StringComparison.OrdinalIgnoreCase) ||
                        (AppPlugins.CurrentServiceEndpoint?.Name?.Contains(
                            "OSC", StringComparison.OrdinalIgnoreCase) ?? false);
            FixedHeightCaptionLabel.Text = Interfacing.LocalizedJsonString(
                isOsc
                    ? "/GeneralPage/Calibration/Captions/FixedHeight/Osc"
                    : "/GeneralPage/Calibration/Captions/FixedHeight");
        }

        // Set up the calibration image : reset and stop
        // Start the preview video immediately when entering Automatic Calibration
        EnsurePreviewPlayer(autoPlay: true);

        AutoCalibrationPane.IsVisible = true;
        ManualCalibrationPane.IsVisible = false;
        PluginCalibrationPane.IsVisible = false;

        CalibrationRunningView.DisplayMode = SplitViewDisplayMode.Inline;
        CalibrationRunningView.IsPaneOpen = true;
        CalibrationCaptureModeToggleButton.IsEnabled = true;
        CalibrationCaptureModeToggleButton.BorderThickness = new Thickness(1);

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
        Interfacing.CurrentAppState = "calibration_auto";

        CalibrationPointsNumberBox.IsEnabled = true;
        CalibrationPointsNumberBox.Value = AppData.Settings.CalibrationPointsNumber;

        CalibrationInstructionsLabel.Text = Interfacing.LocalizedJsonString(
            "/GeneralPage/Calibration/Captions/Start");
        DiscardAutoCalibrationButton.Content = Interfacing.LocalizedJsonString(
            "/GeneralPage/Buttons/Cancel");

        CalibrationCountdownLabel.Text = "~";
        _captureModeClicksCount = 0; // Reset the counter

        PointCaptureStabilityBorder.BorderThickness = new Thickness(4);
        PointCaptureStabilityBorder.BorderBrush = Shared.Main.PrimaryBrush;

        if (AppData.Settings.PoseCaptureTipShown) return;
        Shared.Main.Dispatcher.Invoke(async () =>
        {
            await Task.Delay(500);

            // Show the 'calibration capture mode' teaching tip
            AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);

            //CaptureModeTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;

            Shared.Main.InterfaceBlockerGrid.IsHitTestVisible = true;
            CaptureModeTeachingTip.IsOpen = true;
            AppData.Settings.PoseCaptureTipShown = true;

            AppData.Settings.SaveSettings();
        });
    }

    private async Task ExecuteManualCalibration()
    {
        // Set up as default (just in case)
        LabelFineTuneVive.IsVisible = false;
        LabelFineTuneNormal.IsVisible = true;

        // Swap (optionally)
        if (AppPlugins.CurrentServiceEndpoint.TrackingSystemName.Contains("knuckles",
                StringComparison.OrdinalIgnoreCase) ||
            AppPlugins.CurrentServiceEndpoint.TrackingSystemName.Contains("index",
                StringComparison.OrdinalIgnoreCase) ||
            AppPlugins.CurrentServiceEndpoint.TrackingSystemName.Contains("vive",
                StringComparison.OrdinalIgnoreCase))
        {
            LabelFineTuneVive.IsVisible = true;
            LabelFineTuneNormal.IsVisible = false;
        }

        // Set up panels
        AutoCalibrationPane.IsVisible = false;
        ManualCalibrationPane.IsVisible = true;
        PluginCalibrationPane.IsVisible = false;

        CalibrationRunningView.DisplayMode = SplitViewDisplayMode.Inline;
        CalibrationRunningView.IsPaneOpen = true;

        Interfacing.CurrentAppState = "calibration_manual";

        // Set the [calibration pending] bool
        Context.IsCalibrating = true;

        // Play a nice sound - starting
        AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationStart);

        // Set up (a lot of) helper variables
        var calibrationFirstTime = true;
        float tempYaw = 0, tempPitch = 0;

        // pitch, yaw, roll
        var anglesVector3 = Vector3.Zero;
        var rotationQuaternion = Quaternion.CreateFromYawPitchRoll(
            anglesVector3.Y, anglesVector3.X, anglesVector3.Z);

        // Copy the empty matrices to settings
        var calibration = GetOrCreateCalibration();
        calibration.Rotation = rotationQuaternion;
        calibration.Translation = Vector3.Zero;

        bool calibrationConfirm = false, calibrationModeSwap = false;

        void OnCalibrationConfirmed(object o, EventArgs eventArgs)
        {
            calibrationConfirm = true;
        }

        void OnCalibrationModeChanged(object o, EventArgs eventArgs)
        {
            calibrationModeSwap = true;
        }

        if (AppPlugins.CurrentServiceEndpoint.ControllerInputActions?.CalibrationConfirmed is not null)
            AppPlugins.CurrentServiceEndpoint
                .ControllerInputActions.CalibrationConfirmed += OnCalibrationConfirmed;
        if (AppPlugins.CurrentServiceEndpoint.ControllerInputActions?.CalibrationModeChanged is not null)
            AppPlugins.CurrentServiceEndpoint
                .ControllerInputActions.CalibrationModeChanged += OnCalibrationModeChanged;

        // Loop over until finished
        while (!calibrationConfirm)
        {
            // Wait for a mode switch
            while (!calibrationModeSwap && !calibrationConfirm)
            {
                // Apply to the global base
                GetOrCreateCalibration().Translation +=
                    AppPlugins.CurrentServiceEndpoint.ControllerInputActions?.MovePositionValues ?? Vector3.Zero;

                await Task.Delay(7);

                // Exit if aborted
                if (!Context.IsCalibrating) break;
            }

            // Play mode swap sound
            if (Context.IsCalibrating && !calibrationConfirm)
                AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationPointCaptured);

            // Set up the calibration origin
            if (calibrationFirstTime)
                GetOrCreateCalibration().Origin =
                    GetCachedJointPose(_calibratingDeviceGuid, TrackedJointType.JointSpineWaist).Position;

            // Cache the calibration first_time
            calibrationFirstTime = false;
            await Task.Delay(1000);

            // Reset the swap event
            calibrationModeSwap = false;

            // Wait for a mode switch
            while (!calibrationModeSwap && !calibrationConfirm)
            {
                tempYaw += AppPlugins.CurrentServiceEndpoint.ControllerInputActions?.AdjustRotationValues
                    .Y ?? 0f; // Left X
                tempPitch += AppPlugins.CurrentServiceEndpoint.ControllerInputActions?.AdjustRotationValues
                    .X ?? 0f; // Right Y

                anglesVector3 = new Vector3(tempPitch, tempYaw, 0f);
                rotationQuaternion = Quaternion.CreateFromYawPitchRoll(
                    anglesVector3.Y, anglesVector3.X, anglesVector3.Z);

                // Copy the empty matrices to settings
                GetOrCreateCalibration().Rotation = rotationQuaternion;

                await Task.Delay(7);

                // Exit if aborted
                if (!Context.IsCalibrating) break;
            }

            // Wait a bit for the switch
            await Task.Delay(1000);

            // Reset the swap event
            calibrationModeSwap = false;

            // Play mode swap sound
            if (Context.IsCalibrating && !calibrationConfirm)
                AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationPointCaptured);

            // Exit if aborted
            if (!Context.IsCalibrating) break;
        }

        if (AppPlugins.CurrentServiceEndpoint.ControllerInputActions?.CalibrationConfirmed is not null)
            AppPlugins.CurrentServiceEndpoint
                .ControllerInputActions.CalibrationConfirmed -= OnCalibrationConfirmed;
        if (AppPlugins.CurrentServiceEndpoint.ControllerInputActions?.CalibrationModeChanged is not null)
            AppPlugins.CurrentServiceEndpoint
                .ControllerInputActions.CalibrationModeChanged -= OnCalibrationModeChanged;

        // Reset by re-reading the settings if aborted
        if (!Context.IsCalibrating)
        {
            lock (Interfacing.UpdateLock)
            {
                AppData.Settings.ReadSettings();
                AppData.Settings.CheckSettings();
            }

            AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationAborted);
        }
        // Else save I guess
        else
        {
            AppData.Settings.SaveSettings();
            AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationComplete);
            await Task.Delay(1000);
        }

        // Exit the pane and reset
        CalibrationDeviceSelectView.DisplayMode = SplitViewDisplayMode.Overlay;
        CalibrationDeviceSelectView.IsPaneOpen = false;

        CalibrationModeSelectView.DisplayMode = SplitViewDisplayMode.Overlay;
        CalibrationModeSelectView.IsPaneOpen = false;

        CalibrationRunningView.DisplayMode = SplitViewDisplayMode.Overlay;
        CalibrationRunningView.IsPaneOpen = false;

        Context.IsNavigationAllowed = true;
        Interfacing.CurrentAppState = "general";

        Context.IsCalibrating = false; // We're finished
        Context.IsSkeletonPreviewEnabled = _showSkeletonPrevious;
    }

    private void CalibrationCaptureModeToggleButton_Toggled(object sender, RoutedEventArgs e)
    {
        // Don't even care if we're not set up yet
        if (sender is not ToggleButton { IsLoaded: true } button) return;
        AppSounds.PlayAppSound((button.IsChecked ?? false) ? AppSounds.AppSoundType.ToggleOn : AppSounds.AppSoundType.ToggleOff);

        // Show the 'calibration capture mode' teaching tip
        if (_captureModeClicksCount++ < 5) return;
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);

        //CaptureModeTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        _captureModeClicksCount = 2; // Reset the counter (a bit...)

        Shared.Main.InterfaceBlockerGrid.IsHitTestVisible = true;
        CaptureModeTeachingTip.IsOpen = true;
        AppData.Settings.PoseCaptureTipShown = true;
    }
}
