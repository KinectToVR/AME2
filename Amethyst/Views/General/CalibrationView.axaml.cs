using System.Numerics;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Controls;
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
    private static string _calibratingDeviceGuid = "";
    private VlcBitmapPlayer _previewPlayer;

    private GeneralViewModel Context => DataContext as GeneralViewModel;

    public CalibrationView()
    {
        InitializeComponent();
        Unloaded += (_, _) => StopAndDisposePreviewVideo();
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

        // Block erred device selects
        if (selectedItem is not TrackingDevice node || node.StatusError)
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

        // If no actual calibration is supported
        if (AppPlugins.CurrentServiceEndpoint.ControllerInputActions == null &&
            (node.TrackedJoints.All(x => x.Role != TrackedJointType.JointHead) ||
             AppPlugins.CurrentServiceEndpoint.HeadsetPose == null))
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

        CalibrationModeSelectView.DisplayMode = SplitViewDisplayMode.Inline;
        CalibrationModeSelectView.IsPaneOpen = true;

        CalibrationRunningView.DisplayMode = SplitViewDisplayMode.Overlay;
        CalibrationRunningView.IsPaneOpen = false;

        Context.IsNavigationAllowed = false;

        // Set the app state
        Interfacing.CurrentAppState = "calibration";

        // Set the calibration device
        _calibratingDeviceGuid = node.Guid;

        _showSkeletonPrevious = AppData.Settings.SkeletonPreviewEnabled; // Back up
        Context.IsSkeletonPreviewEnabled = true; // Change to show

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);

        // Used as head position override -> calibrate
        var headOverride = AppData.Settings.TrackersVector.Any(x => x.Role is TrackerType.TrackerHead && x.IsActive &&
                                                                    ((x.IsOverridden && x.IsPositionOverridden && x.ManagingDeviceGuid == node.Guid) ||
                                                                     (!x.IsPositionOverridden && AppData.Settings.TrackingDeviceGuid == node.Guid)));

        // If auto-calibration is not supported, proceed straight to manual
        // Test: supports if the device provides a head joint / otherwise not
        if (node.TrackedJoints.Any(x => x.Role == TrackedJointType.JointHead) || headOverride)
        {
            // If manual calibration is not supported, proceed straight to automatic
            if ((AppPlugins.CurrentServiceEndpoint.HeadsetPose != null &&
                 AppPlugins.CurrentServiceEndpoint.ControllerInputActions is null) ||
                headOverride) ExecuteAutomaticCalibration();

            return; // Else open the selection pane
        }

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

        DiscardAutoCalibrationButton.Content =
            Interfacing.LocalizedJsonString("/GeneralPage/Buttons/Abort");

        if (Context.CalibrationRotationOnly)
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
        AppData.Settings.DeviceCalibrationOrigins[_calibratingDeviceGuid] = Vector3.Zero;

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
                var stability = moveController.Update(Interfacing
                    .DeviceHookJointPosition.ValueOr(_calibratingDeviceGuid).Position);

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
                    headHmdPose = (AppData.Settings.TrackersVector.FirstOrDefault(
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
                        headHmdPose = (AppData.Settings.TrackersVector.FirstOrDefault(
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

            AppData.Settings.DeviceCalibrationRotationMatrices[_calibratingDeviceGuid] = rotation;
            AppData.Settings.DeviceCalibrationTranslationVectors[_calibratingDeviceGuid] = translation;
            AppData.Settings.DeviceCalibrationOrigins[_calibratingDeviceGuid] = Vector3.Zero;
        }
    }

    private async Task _CalibrateAutomatic()
    {
        // Reset the origin
        AppData.Settings.DeviceCalibrationOrigins[_calibratingDeviceGuid] = Vector3.Zero;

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
                var moveController = new JointStabilityDetector { Target = Interfacing.DeviceHookJointPosition.ValueOr(_calibratingDeviceGuid).Position };

                while (Context.IsCalibrating)
                {
                    var stability = moveController.Update(Interfacing
                        .DeviceHookJointPosition.ValueOr(_calibratingDeviceGuid).Position);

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
                    var stability = moveController.Update(Interfacing
                        .DeviceHookJointPosition.ValueOr(_calibratingDeviceGuid).Position);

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
                        headPositions.Add(Interfacing.DeviceHookJointPosition.ValueOr(_calibratingDeviceGuid).Position);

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
                            headPositions.Add(Interfacing.DeviceHookJointPosition.ValueOr(_calibratingDeviceGuid).Position);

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

            AppData.Settings.DeviceCalibrationRotationMatrices[_calibratingDeviceGuid] = rotation;
            AppData.Settings.DeviceCalibrationTranslationVectors[_calibratingDeviceGuid] = translation;
            AppData.Settings.DeviceCalibrationOrigins[_calibratingDeviceGuid] = Vector3.Zero;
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
        // If no overrides
        if (AppData.Settings.OverrideDevicesGuidMap.Count < 1)
        {
            // Get our current device
            var trackingDevice = AppPlugins.BaseTrackingDevice;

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
            _calibratingDeviceGuid = AppData.Settings.TrackingDeviceGuid;

            _showSkeletonPrevious = AppData.Settings.SkeletonPreviewEnabled; // Back up
            Context.IsSkeletonPreviewEnabled = true; // Change to show

            // Play a sound
            AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);

            // If auto-calibration is not supported, proceed straight to manual
            // Test: supports if the device provides a head joint / otherwise not
            if (trackingDevice.TrackedJoints.Any(x => x.Role == TrackedJointType.JointHead) &&
                AppPlugins.CurrentServiceEndpoint.HeadsetPose != null)
            {
                // If manual calibration is not supported, proceed straight to automatic
                if (AppPlugins.CurrentServiceEndpoint.ControllerInputActions is null ||
                    AppData.Settings.TrackersVector.Any( // The device is managing JointHead -> calibrate
                        x => x.Role is TrackerType.TrackerHead && x.IsActive && !x.IsOverridden &&
                             x.ManagingDeviceGuid == _calibratingDeviceGuid))
                    ExecuteAutomaticCalibration();

                return; // Else open the selection pane
            }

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


            // If all used devices are erred: cry about it
            if (AppPlugins.TrackingDevicesList.Values
                .Where(plugin => plugin.IsBase || plugin.IsOverride)
                .All(device => device.StatusError))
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
        Context.CalibrationRotationOnly = // Set up automatic calibration mode
            AppPlugins.CurrentServiceEndpoint.HeadsetPose is not null &&
            AppPlugins.CurrentServiceEndpoint.HeadsetPose.Value.Position == Vector3.Zero &&
            AppPlugins.CurrentServiceEndpoint.HeadsetPose.Value.Orientation != Quaternion.Zero &&
            AppData.Settings.TrackersVector.Any(x =>
                x.Role is TrackerType.TrackerHead && x.IsActive &&
                ((x.IsOverridden && x.IsPositionOverridden && x.ManagingDeviceGuid == _calibratingDeviceGuid) ||
                 (!x.IsPositionOverridden && AppData.Settings.TrackingDeviceGuid == _calibratingDeviceGuid)));

        // Set up the calibration image : reset and stop
        EnsurePreviewPlayer(autoPlay: false);

        AutoCalibrationPane.IsVisible = true;
        ManualCalibrationPane.IsVisible = false;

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
        AppData.Settings.DeviceCalibrationRotationMatrices[_calibratingDeviceGuid] = rotationQuaternion;
        AppData.Settings.DeviceCalibrationTranslationVectors[_calibratingDeviceGuid] = Vector3.Zero;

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
                AppData.Settings.DeviceCalibrationTranslationVectors[_calibratingDeviceGuid] +=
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
                AppData.Settings.DeviceCalibrationOrigins[_calibratingDeviceGuid] =
                    Interfacing.DeviceRelativeTransformOrigin.ValueOr(_calibratingDeviceGuid).Position;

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
                AppData.Settings.DeviceCalibrationRotationMatrices[_calibratingDeviceGuid] = rotationQuaternion;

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
