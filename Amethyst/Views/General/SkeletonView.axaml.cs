using System.ComponentModel;
using Amethyst.Classes;
using Amethyst.Models;
using Amethyst.Utils;
using Avalonia;
using Avalonia.Controls;
using Amethyst.Contract;
using Avalonia.Interactivity;
using Amethyst.Pages;
using Amethyst.ViewModels;
using Avalonia.Controls.Shapes;
using Avalonia.Labs.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using SkiaSharp;

namespace Amethyst.Views.General;

public partial class SkeletonView : UserControl
{
    private bool _skeletonDrawingCanvassLoadedOnce;
    private bool _allowCameraPreviewHandling;
    private DispatcherTimer _drawTimer;

    // Per-frame gate: camera image mapping is only valid while the preview
    // shows the camera-owning base device's skeleton
    private bool _cameraMappingAllowed;

    private GeneralViewModel Context => DataContext as GeneralViewModel;

    private List<Line> BoneLines { get; } = new(24);
    private List<Ellipse> JointPoints { get; } = new(60);

    /// <summary>
    ///     Bones of the fused-output skeleton: adjacent tracker roles
    ///     connected so the output resembles a full-body skeleton once
    ///     the trackers are enabled. A bone is only drawn when both of
    ///     its roles have a pose this frame.
    /// </summary>
    private static readonly (TrackerType From, TrackerType To)[] FusedBones =
    {
        (TrackerType.TrackerChest, TrackerType.TrackerHead),
        (TrackerType.TrackerWaist, TrackerType.TrackerChest),
        (TrackerType.TrackerChest, TrackerType.TrackerLeftShoulder),
        (TrackerType.TrackerChest, TrackerType.TrackerRightShoulder),
        (TrackerType.TrackerLeftShoulder, TrackerType.TrackerLeftElbow),
        (TrackerType.TrackerRightShoulder, TrackerType.TrackerRightElbow),
        (TrackerType.TrackerLeftElbow, TrackerType.TrackerLeftHand),
        (TrackerType.TrackerRightElbow, TrackerType.TrackerRightHand),
        (TrackerType.TrackerWaist, TrackerType.TrackerLeftKnee),
        (TrackerType.TrackerWaist, TrackerType.TrackerRightKnee),
        (TrackerType.TrackerLeftKnee, TrackerType.TrackerLeftFoot),
        (TrackerType.TrackerRightKnee, TrackerType.TrackerRightFoot)
    };

    public SkeletonView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _allowCameraPreviewHandling = true;
            _drawTimer?.Start();
        };
        Unloaded += (_, _) =>
        {
            _allowCameraPreviewHandling = false;
            _drawTimer?.Stop();
            AppPlugins.CameraDevice.IsCameraEnabled = false;
        };
    }

    private void ToggleButtonFlyout_Opening(object sender, EventArgs e)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
    }

    private void ToggleButtonFlyout_Closing(object o, CancelEventArgs cancelEventArgs)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
    }

    private void SkPoint(Ellipse ellipse, TrackedJoint joint,
        (bool Position, bool Orientation) overrideStatus)
    {
        // Give up, no such joint
        if (joint is null) return;

        const double matWidthDefault = 700, matHeightDefault = 600;
        double matWidth = SkeletonDrawingCanvas.Bounds.Width,
            matHeight = SkeletonDrawingCanvas.Bounds.Height;

        // Eventually fix sizes
        if (matWidth < 1) matWidth = matWidthDefault;
        if (matHeight < 1) matHeight = matHeightDefault;

        // Where to scale by 1.0 in perspective
        const double normalDistance = 3;

        double normalEllipseStrokeSize = 2, normalEllipseSize = 8;
        if (AppPlugins.CameraDevice.CameraImage is not null)
        {
            var actualHeight = Math.Max(AppPlugins.CameraDevice.CameraImage?.Height ?? 0.0, 480.0);

            normalEllipseStrokeSize *= actualHeight / 480.0;
            normalEllipseSize *= actualHeight / 480.0;
        }

        // Compose perspective constants, make it 70%
        var multiply = .7 * (normalDistance /
                             (joint.Position.Z > 0.0 ? joint.Position.Z : 3.0));

        var a = Shared.Main.AttentionBrush;

        ellipse.StrokeThickness = normalEllipseStrokeSize;
        ellipse.Width = normalEllipseSize;
        ellipse.Height = normalEllipseSize;

        if (joint.TrackingState != TrackedJointState.StateTracked)
        {
            ellipse.Stroke = a;
            ellipse.Fill = a;
        }
        else
        {
            ellipse.Stroke = Brushes.White;
            ellipse.Fill = Brushes.White;
        }

        // Change the stroke based on overrides
        ellipse.Stroke = overrideStatus.Position switch
        {
            // Both
            true when overrideStatus.Orientation => Brushes.BlueViolet,
            // Position
            true => Brushes.DarkOliveGreen,
            // Orientation
            false when overrideStatus.Orientation => Brushes.IndianRed,
            // None
            _ => null
        };

        // Select the smaller scale to preserve somewhat uniform skeleton scaling
        double sScaleW = matWidth / matWidthDefault,
            sScaleH = matHeight / matHeightDefault;

        // Move the ellipse to the appropriate point
        if (_cameraMappingAllowed &&
            AppPlugins.CameraDevice.CameraImage is not null &&
            AppData.Settings.CameraPreviewEnabled &&
            AppPlugins.CameraDevice.MapCoordinate(joint.Position, out var mapped))
            ellipse.Margin = new Thickness(
                mapped.Left - (normalEllipseSize + normalEllipseStrokeSize) / 2.0,
                mapped.Top - (normalEllipseSize + normalEllipseStrokeSize) / 2.0,
                0, 0
            );
        else
            ellipse.Margin = new Thickness(
                // Left
                joint.Position.X * 300.0 *
                Math.Min(sScaleW, sScaleH) * multiply +
                matWidth / 2.0 - (normalEllipseSize + normalEllipseStrokeSize) / 2.0,
                // Top
                joint.Position.Y * -300.0 *
                Math.Min(sScaleW, sScaleH) * multiply +
                matHeight / 3.0 - (normalEllipseSize + normalEllipseStrokeSize) / 2.0,
                // Not used
                0, 0
            );

        ellipse.IsVisible = true;
    }

    private bool SkLine(Line line, TrackedJoint fromJoint, TrackedJoint toJoint)
    {
        // Give up, no such bone/joints
        if (fromJoint is null || toJoint is null)
        {
            line.IsVisible = false;
            return false;
        }

        const double matWidthDefault = 700, matHeightDefault = 600;
        double matWidth = SkeletonDrawingCanvas.Bounds.Width,
            matHeight = SkeletonDrawingCanvas.Bounds.Height;

        // Eventually fix sizes
        if (matWidth < 1) matWidth = matWidthDefault;
        if (matHeight < 1) matHeight = matHeightDefault;

        // Where to scale by 1.0 in perspective
        const double normalDistance = 3;

        double normalLineStrokeSize = 4;
        if (AppPlugins.CameraDevice.CameraImage is not null)
            normalLineStrokeSize *= Math.Max(AppPlugins.CameraDevice.CameraImage?.Height ?? 0.0, 480.0) / 480.0;

        // Compose perspective constants, make it 70%
        var fromMultiply = .7 * (normalDistance /
                                 (fromJoint.Position.Z > 0.0 ? fromJoint.Position.Z : 3.0));
        var toMultiply = .7 * (normalDistance /
                               (toJoint.Position.Z > 0.0 ? toJoint.Position.Z : 3.0));

        line.StrokeThickness = normalLineStrokeSize;
        if (fromJoint.TrackingState != TrackedJointState.StateTracked ||
            toJoint.TrackingState != TrackedJointState.StateTracked)
            line.Stroke = Shared.Main.AttentionBrush;
        else
            line.Stroke = Brushes.White;

        // Select the smaller scale to preserve somewhat uniform skeleton scaling
        double sScaleW = matWidth / matWidthDefault,
            sScaleH = matHeight / matHeightDefault;

        // Move the line to the appropriate point
        if (_cameraMappingAllowed &&
            AppPlugins.CameraDevice.CameraImage is not null &&
            AppData.Settings.CameraPreviewEnabled &&
            AppPlugins.CameraDevice.MapCoordinate(fromJoint.Position, out var fromMapped) &&
            AppPlugins.CameraDevice.MapCoordinate(toJoint.Position, out var toMapped))
        {
            line.StartPoint = (fromMapped.Left, fromMapped.Top).AsPoint();
            line.EndPoint = (toMapped.Left, toMapped.Top).AsPoint();
        }
        else
        {
            line.StartPoint = (fromJoint.Position.X * 300.0 *
                Math.Min(sScaleW, sScaleH) * fromMultiply + matWidth / 2.0,
                fromJoint.Position.Y * -300.0 *
                Math.Min(sScaleW, sScaleH) * fromMultiply + matHeight / 3.0).AsPoint();

            line.EndPoint = (toJoint.Position.X * 300.0 *
                Math.Min(sScaleW, sScaleH) * toMultiply + matWidth / 2.0,
                toJoint.Position.Y * -300.0 *
                Math.Min(sScaleW, sScaleH) * toMultiply + matHeight / 3.0).AsPoint();
        }

        line.IsVisible = true;
        return true; // All good
    }

    /// <summary>
    ///     Look up a VR controller pose from the service endpoint, the same
    ///     way the tracking engine resolves controller anchors. Returns null
    ///     when the endpoint doesn't expose the pose.
    /// </summary>
    private static TrackedJoint TryGetControllerJoint(TrackerType handRole)
    {
        var serial = TypeUtils.TrackerTypeSerialDictionary.GetValueOrDefault(handRole, "");
        if (string.IsNullOrEmpty(serial)) return null;

        try
        {
            var pose = AppPlugins.CurrentServiceEndpoint.GetTrackerPose(serial, false);
            if (pose is null) return null;

            return new TrackedJoint
            {
                Name = pose.Serial,
                Role = TypeUtils.TrackerTypeJointDictionary[handRole],
                Position = pose.Position,
                Orientation = pose.Orientation,
                TrackingState = pose.TrackingState
            };
        }
        catch (Exception)
        {
            return null; // The endpoint may not support pose lookups at all
        }
    }

    private void SkBone(Line line, Ellipse point,
        ref List<TrackedJoint> joints,
        TrackedJointType jointTypeStart,
        TrackedJointType jointTypeEnd)
    {
        // Search for the desired joints
        var fromJoint = joints.FirstOrDefault(
            x => x.Role == jointTypeStart, null);
        var toJoint = joints.FirstOrDefault(
            x => x.Role == jointTypeEnd, null);

        // Try drawing a full bone line
        // Redirect to points if failed
        if (SkLine(line, fromJoint, toJoint)) return;

        // Auto-handles (hides) if null
        SkPoint(point, fromJoint, (false, false));
        SkPoint(point, toJoint, (false, false));
    }

    private void SkeletonDrawingCanvas_Loaded(object sender, RoutedEventArgs e)
    {
        // Don't handle reloads
        if (_skeletonDrawingCanvassLoadedOnce) return;
        SkeletonDrawingCanvas.Children.Clear();

        // Manual init is necessary (XAML something something)
        for (var i = 0; i < BoneLines.Capacity; i++)
        {
            BoneLines.Add(new Line());
            SkeletonDrawingCanvas.Children.Add(BoneLines[i]);
        }

        // Manual init is necessary (XAML something something)
        for (var i = 0; i < JointPoints.Capacity; i++)
        {
            JointPoints.Add(new Ellipse());
            SkeletonDrawingCanvas.Children.Add(JointPoints[i]);
        }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _drawTimer = timer;
        timer.Tick += (_, _) =>
        {
            if (Interfacing.IsExitingNow || !_allowCameraPreviewHandling || !IsLoaded) return;

            if (AppPlugins.CameraDevice.CameraImage is not null &&
                AppData.Settings.CameraPreviewEnabled)
            {
                CanvasView.InvalidateSurface();
                SkeletonViewbox_OnSizeChanged(SkeletonViewbox, null);
            }

            var windowActive = Interfacing.IsCurrentWindowActive();
            var previewWrapper = GeneralViewModel.GetPreviewDevice();
            var isFusedPreview = GeneralViewModel.IsFusedOutputPreview;

            // Update subtle bottom-left refresh rate readout for the currently previewed device/output
            var snapshot = AppTrackingRuntime.App.Engine.CurrentSnapshot;
            if (snapshot is not null)
            {
                var hz = isFusedPreview
                    ? (snapshot.DeltaTimeSeconds > 0 ? 1.0 / snapshot.DeltaTimeSeconds : 0.0)
                    : snapshot.Devices.FirstOrDefault(d => d.DeviceKey == previewWrapper.DeviceKey)?.EstimatedFps ?? 0.0;
                PreviewRefreshRateLabel.Text = hz > 0.5 ? $"{hz:0} Hz" : string.Empty;
            }
            else
            {
                PreviewRefreshRateLabel.Text = string.Empty;
            }

            // Keep the selector in sync when the preview source was changed
            // from elsewhere (e.g. the diagnostics drawer's per-device button).
            // Compare by key: the selector entries are rebuilt records, so
            // reference equality would reassign on every tick.
            if (DataContext is GeneralViewModel selectorViewModel &&
                (PreviewDeviceSelector.SelectedItem as SkeletonPreviewDevice)?.Key
                != GeneralViewModel.GetEffectivePreviewDeviceKey())
                PreviewDeviceSelector.SelectedItem = selectorViewModel.SelectedPreviewDevice;

            // The camera image (and its coordinate mapping) belongs to the
            // camera-capable device: it's only shown while previewing that
            // device's skeleton
            var cameraAllowed = !isFusedPreview && previewWrapper == AppPlugins.CameraDevice &&
                                AppPlugins.CameraDevice.CameraImage is not null &&
                                AppData.Settings.CameraPreviewEnabled;

            if (!cameraAllowed)
            {
                // If no image, keep the Canvas at its default size
                if (previewWrapper.Guid is "K2VRTEAM-AME2-APII-DVCE-DVCEKINECTV2")
                {
                    SkeletonDrawingCanvas.Width = 1920;
                    SkeletonDrawingCanvas.Height = 1080;
                }
                else
                {
                    SkeletonDrawingCanvas.Width = 640;
                    SkeletonDrawingCanvas.Height = 480;
                }

                Canvas.SetLeft(SkeletonDrawingCanvas, 0);
                Canvas.SetTop(SkeletonDrawingCanvas, 0);
            }

            // If we've disabled the preview
            if (!AppData.Settings.SkeletonPreviewEnabled)
            {
                // Hide the UI, only show that viewing is disabled
                (SkeletonDrawingCanvas.Opacity, TrackingStateLabelsPanel.Opacity) = (0, 0);
                (NoSkeletonNotice.Opacity, OutOfFocusNotice.Opacity) = (0, 0);
                (DashboardClosedNotice.Opacity, PreviewDisabledNotice.Opacity) = (0, 1);

                // Show/hide the camera preview if it's the only thing active
                if (AppPlugins.CurrentServiceEndpoint.IsAmethystVisible && windowActive)
                {
                    (CanvasGrid.Opacity, AppPlugins.CameraDevice.IsCameraEnabled) =
                        (AppData.Settings.CameraPreviewEnabled ? 1 : 0, AppData.Settings.CameraPreviewEnabled);
                    AppPlugins.CameraDevice.IsCameraEnabled = AppData.Settings.CameraPreviewEnabled;
                }
                else
                {
                    (CanvasGrid.Opacity, AppPlugins.CameraDevice.IsCameraEnabled) = (0, false);
                }

                return; // Nothing more to do anyway
            }

            // If the preview isn't forced
            if (!AppData.Settings.ForceSkeletonPreview)
            {
                // If the dashboard's closed
                if (!AppPlugins.CurrentServiceEndpoint.IsAmethystVisible)
                {
                    // Hide the UI, only show that viewing is disabled
                    (SkeletonDrawingCanvas.Opacity, TrackingStateLabelsPanel.Opacity) = (0, 0);
                    (NoSkeletonNotice.Opacity, OutOfFocusNotice.Opacity) = (0, 0);
                    (DashboardClosedNotice.Opacity, PreviewDisabledNotice.Opacity) = (1, 0);
                    (CanvasGrid.Opacity, AppPlugins.CameraDevice.IsCameraEnabled) = (0, false);
                    return; // Nothing more to do anyway
                }

                // If we're out of focus (skip if we're gonna do a VROverlay)
                if (!windowActive)
                {
                    // Hide the UI, only show that viewing is disabled
                    (SkeletonDrawingCanvas.Opacity, TrackingStateLabelsPanel.Opacity) = (0, 0);
                    (NoSkeletonNotice.Opacity, OutOfFocusNotice.Opacity) = (0, 1);
                    (DashboardClosedNotice.Opacity, PreviewDisabledNotice.Opacity) = (0, 0);
                    (CanvasGrid.Opacity, AppPlugins.CameraDevice.IsCameraEnabled) = (0, false);
                    return; // Nothing more to do anyway
                }
            }

            // Finally handle everything. The preview draws either one
            // device's raw skeleton, or the fused output (the trackers'
            // engine-side poses). Camera mapping is only valid for the
            // camera device's skeleton; the camera image itself stays on.
            _cameraMappingAllowed = !isFusedPreview && previewWrapper == AppPlugins.CameraDevice;

            AppPlugins.CameraDevice.IsCameraEnabled = AppData.Settings.CameraPreviewEnabled;

            // Else hide the notices
            (DashboardClosedNotice.Opacity, PreviewDisabledNotice.Opacity,
                OutOfFocusNotice.Opacity) = (0, 0, 0); // Only these for now
            CanvasGrid.Opacity = AppData.Settings.CameraPreviewEnabled ? 1 : 0;

            // Detect mismatch
            if (AppPlugins.CameraDevice.CameraImage is { } bmp)
                if ((int)CanvasView.Width != bmp.Width ||
                    (int)CanvasView.Height != bmp.Height)
                {
                    CanvasView.Width = bmp.Width;
                    CanvasView.Height = bmp.Height;
                }

            // Amethyst (output): always draw every active tracker's output pose
            // (live engine pose when initialized, or direct source joint preview before connecting).
            if (isFusedPreview)
            {
                // Clear visibilities
                BoneLines.ForEach(x => x.IsVisible = false);
                JointPoints.ForEach(x => x.IsVisible = false);

                // This frame's output joints, by tracker role
                var outputJoints = new Dictionary<TrackerType, TrackedJoint>();
                var fusedJointIndex = 0;
                foreach (var tracker in AppData.Settings.Trackers.Where(x => x.IsActive))
                {
                    TrackedJoint outputJoint = null;
                    if (Interfacing.AppTrackersInitialized)
                    {
                        outputJoint = tracker.GetTrackedJoint();
                    }
                    else
                    {
                        var src = tracker.PositionSource ?? tracker.OrientationSource;
                        var srcDevice = src is not null
                            ? AppPlugins.GetDeviceByKeyOrGuid(src.DeviceKey)
                            : AppPlugins.PrimaryDevice;
                        if (srcDevice is { TrackedJoints.Count: > 0 })
                        {
                            var targetRole = src?.JointRole ??
                                             TypeUtils.TrackerTypeJointDictionary.GetValueOrDefault(
                                                 tracker.Role, TrackedJointType.JointManual);
                            outputJoint = src?.ManualJointIndex is { } idx && idx >= 0 && idx < srcDevice.TrackedJoints.Count
                                ? srcDevice.TrackedJoints[idx]
                                : srcDevice.TrackedJoints.FirstOrDefault(j => j.Role == targetRole);
                        }
                    }

                    if (outputJoint is null) continue;
                    outputJoints[tracker.Role] = outputJoint;

                    if (JointPoints.Count <= fusedJointIndex) break;
                    SkPoint(JointPoints[fusedJointIndex++], outputJoint,
                        tracker.ExplicitSourcePair);
                }

                if (outputJoints.Count == 0)
                {
                    (SkeletonDrawingCanvas.Opacity, TrackingStateLabelsPanel.Opacity) = (0, 0);
                    NoSkeletonNotice.Opacity = 1.0;
                    return;
                }

                // Show the UI
                (SkeletonDrawingCanvas.Opacity, TrackingStateLabelsPanel.Opacity) = (1, 1);
                NoSkeletonNotice.Opacity = 0;

                // Extra, non-tracker joints: the HMD when known, and the
                // controllers when known and not already covered by an
                // active hand tracker of the same side
                var extraJoints = new List<TrackedJoint>();

                if (!outputJoints.ContainsKey(TrackerType.TrackerHead) &&
                    AppPlugins.CurrentServiceEndpoint.HeadsetPose is { } hmdPose)
                {
                    var hmdJoint = new TrackedJoint
                    {
                        Name = "HMD",
                        Role = TrackedJointType.JointHead,
                        Position = hmdPose.Position,
                        Orientation = hmdPose.Orientation,
                        TrackingState = TrackedJointState.StateTracked
                    };
                    outputJoints[TrackerType.TrackerHead] = hmdJoint;
                    extraJoints.Add(hmdJoint);
                }

                foreach (var handRole in new[]
                             { TrackerType.TrackerLeftHand, TrackerType.TrackerRightHand })
                {
                    if (outputJoints.ContainsKey(handRole)) continue; // Tracker covers it

                    var controllerJoint = TryGetControllerJoint(handRole);
                    if (controllerJoint is null) continue;

                    outputJoints[handRole] = controllerJoint;
                    extraJoints.Add(controllerJoint);
                }

                // Draw the HMD / controller points
                foreach (var extraJoint in extraJoints)
                {
                    if (JointPoints.Count <= fusedJointIndex) break; // Too much, oof!
                    SkPoint(JointPoints[fusedJointIndex++], extraJoint, (false, false));
                }

                // Connect the output into a skeleton: each bone is drawn
                // only when both of its roles have a pose this frame
                var fusedBoneIndex = 0;
                foreach (var (fromRole, toRole) in FusedBones)
                {
                    if (BoneLines.Count <= fusedBoneIndex) break; // Too much, oof!
                    outputJoints.TryGetValue(fromRole, out var fromJoint);
                    outputJoints.TryGetValue(toRole, out var toJoint);
                    SkLine(BoneLines[fusedBoneIndex++], fromJoint, toJoint);
                }
                return; // Nothing more to do anyway
            }

            var joints = previewWrapper.TrackedJoints
                .Where(x => previewWrapper.Guid is not
                                "K2VRTEAM-AME2-APII-DVCE-CARAMLAMTHST" ||
                            x.TrackingState is not TrackedJointState.StateNotTracked).ToList();

            if (!previewWrapper.IsSkeletonTracked)
            {
                // Hide the UI, only show that viewing is disabled
                (SkeletonDrawingCanvas.Opacity, TrackingStateLabelsPanel.Opacity) = (0, 0);
                NoSkeletonNotice.Opacity = 1.0; // Say it
                return; // Nothing more to do anyway
            }

            // Show the UI
            (SkeletonDrawingCanvas.Opacity, TrackingStateLabelsPanel.Opacity) = (1, 1);
            NoSkeletonNotice.Opacity = 0;

            // Clear visibilities
            BoneLines.ForEach(x => x.IsVisible = false);
            JointPoints.ForEach(x => x.IsVisible = false);

            // Draw the skeleton with from-to lines
            // Head
            if (joints.Any(x => x.Role == TrackedJointType.JointNeck))
            {
                // If extended (like kinect v2)
                SkBone(BoneLines[0], JointPoints[0], ref joints,
                    TrackedJointType.JointHead, TrackedJointType.JointNeck);
                SkBone(BoneLines[1], JointPoints[1], ref joints,
                    TrackedJointType.JointNeck, TrackedJointType.JointSpineShoulder);
            }
            else
            {
                // Else skip neck and try with spine-shoulder
                SkBone(BoneLines[0], JointPoints[0], ref joints,
                    TrackedJointType.JointHead, TrackedJointType.JointSpineShoulder);
            }

            // Upper left limb
            SkBone(BoneLines[2], JointPoints[2], ref joints,
                TrackedJointType.JointSpineShoulder, TrackedJointType.JointShoulderLeft);
            SkBone(BoneLines[3], JointPoints[3], ref joints,
                TrackedJointType.JointShoulderLeft, TrackedJointType.JointElbowLeft);
            SkBone(BoneLines[4], JointPoints[4], ref joints,
                TrackedJointType.JointElbowLeft, TrackedJointType.JointWristLeft);
            SkBone(BoneLines[5], JointPoints[5], ref joints,
                TrackedJointType.JointWristLeft, TrackedJointType.JointHandLeft);
            SkBone(BoneLines[6], JointPoints[6], ref joints,
                TrackedJointType.JointHandLeft, TrackedJointType.JointHandTipLeft);
            SkBone(BoneLines[7], JointPoints[7], ref joints,
                TrackedJointType.JointHandLeft, TrackedJointType.JointThumbLeft);

            // Upper right limb
            SkBone(BoneLines[8], JointPoints[8], ref joints,
                TrackedJointType.JointSpineShoulder, TrackedJointType.JointShoulderRight);
            SkBone(BoneLines[9], JointPoints[9], ref joints,
                TrackedJointType.JointShoulderRight, TrackedJointType.JointElbowRight);
            SkBone(BoneLines[10], JointPoints[10], ref joints,
                TrackedJointType.JointElbowRight, TrackedJointType.JointWristRight);
            SkBone(BoneLines[11], JointPoints[11], ref joints,
                TrackedJointType.JointWristRight, TrackedJointType.JointHandRight);
            SkBone(BoneLines[12], JointPoints[12], ref joints,
                TrackedJointType.JointHandRight, TrackedJointType.JointHandTipRight);
            SkBone(BoneLines[13], JointPoints[13], ref joints,
                TrackedJointType.JointHandRight, TrackedJointType.JointThumbRight);

            // Spine
            SkBone(BoneLines[14], JointPoints[14], ref joints,
                TrackedJointType.JointSpineShoulder, TrackedJointType.JointSpineMiddle);
            SkBone(BoneLines[15], JointPoints[15], ref joints,
                TrackedJointType.JointSpineMiddle, TrackedJointType.JointSpineWaist);

            // Lower left limb
            SkBone(BoneLines[16], JointPoints[16], ref joints,
                TrackedJointType.JointSpineWaist, TrackedJointType.JointHipLeft);
            SkBone(BoneLines[17], JointPoints[17], ref joints,
                TrackedJointType.JointHipLeft, TrackedJointType.JointKneeLeft);
            SkBone(BoneLines[18], JointPoints[18], ref joints,
                TrackedJointType.JointKneeLeft, TrackedJointType.JointFootLeft);
            SkBone(BoneLines[19], JointPoints[19], ref joints,
                TrackedJointType.JointFootLeft, TrackedJointType.JointFootTipLeft);

            // Lower right limb
            SkBone(BoneLines[20], JointPoints[20], ref joints,
                TrackedJointType.JointSpineWaist, TrackedJointType.JointHipRight);
            SkBone(BoneLines[21], JointPoints[21], ref joints,
                TrackedJointType.JointHipRight, TrackedJointType.JointKneeRight);
            SkBone(BoneLines[22], JointPoints[22], ref joints,
                TrackedJointType.JointKneeRight, TrackedJointType.JointFootRight);
            SkBone(BoneLines[23], JointPoints[23], ref joints,
                TrackedJointType.JointFootRight, TrackedJointType.JointFootTipRight);

            // Tracker-managed joints, marked by their explicit sources
            // Waist
            SkPoint(JointPoints[24], joints.FirstOrDefault(x =>
                    x.Role == TrackedJointType.JointSpineWaist, null),
                AppData.Settings.Trackers[0].ExplicitSourcePair);

            // Left Foot
            SkPoint(JointPoints[25], joints.FirstOrDefault(x =>
                    x.Role == TrackedJointType.JointFootLeft, null),
                AppData.Settings.Trackers[1].ExplicitSourcePair);

            // Right Foot
            SkPoint(JointPoints[26], joints.FirstOrDefault(x =>
                    x.Role == TrackedJointType.JointFootRight, null),
                AppData.Settings.Trackers[2].ExplicitSourcePair);

            // Left Elbow
            SkPoint(JointPoints[27], joints.FirstOrDefault(x =>
                    x.Role == TrackedJointType.JointElbowLeft, null),
                AppData.Settings.Trackers[3].ExplicitSourcePair);

            // Right Elbow
            SkPoint(JointPoints[28], joints.FirstOrDefault(x =>
                    x.Role == TrackedJointType.JointElbowRight, null),
                AppData.Settings.Trackers[4].ExplicitSourcePair);

            // Left Knee
            SkPoint(JointPoints[29], joints.FirstOrDefault(x =>
                    x.Role == TrackedJointType.JointKneeLeft, null),
                AppData.Settings.Trackers[5].ExplicitSourcePair);

            // Right Knee
            SkPoint(JointPoints[30], joints.FirstOrDefault(x =>
                    x.Role == TrackedJointType.JointKneeRight, null),
                AppData.Settings.Trackers[6].ExplicitSourcePair);

            // The rest
            var jointPointIndex = 31;
            foreach (var trackedJoint in joints.Where(x => x.Role == TrackedJointType.JointManual))
            {
                if (JointPoints.Count <= jointPointIndex) return; // Too much, oof!
                SkPoint(JointPoints[jointPointIndex++], trackedJoint, (false, false));
            }
        };

        timer.Start();
        _skeletonDrawingCanvassLoadedOnce = true;
    }

    private void CameraToggleButton_Click(object sender, RoutedEventArgs args)
    {
        // Don't even care if we're not set up yet
        if (!Shared.General.GeneralTabSetupFinished) return;

        AppPlugins.CameraDevice.IsCameraEnabled = CameraToggleButton.IsChecked ?? false;
        AppData.Settings.CameraPreviewEnabled = CameraToggleButton.IsChecked ?? false;
        AppData.Settings.SaveSettings();

        // Play a sound
        AppSounds.PlayAppSound(AppData.Settings.CameraPreviewEnabled ? AppSounds.AppSoundType.ToggleOn : AppSounds.AppSoundType.ToggleOff);
    }
    
    private void OnPaintSurface(object sender, SKPaintSurfaceEventArgs e)
    {
        if (sender is not SKCanvasView { IsLoaded: true }) return;

        var canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.Black);

        if (AppPlugins.CameraDevice.CameraImage is null ||
            AppPlugins.CameraDevice.CameraImage.Width == 0 ||
            AppPlugins.CameraDevice.CameraImage.Height == 0 ||
            !AppData.Settings.CameraPreviewEnabled)
            return;

        try
        {
            canvas.DrawBitmap(AppPlugins.CameraDevice.CameraImage, 0, 0, new SKPaint());
        }
        catch (Exception)
        {
            // ignored
        }
    }

    private void SkeletonViewbox_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Viewbox { IsLoaded: true } viewbox) return;

        var child = DrawingContainerGrid;
        
        // Get the original size of the child (desired size)
        var childWidth = child.Bounds.Width;
        var childHeight = child.Bounds.Height;

        if (childWidth <= 0 || childHeight <= 0)
            return;

        // Get the current Viewbox size
        var vbWidth = viewbox.Bounds.Width;
        var vbHeight = viewbox.Bounds.Height;

        if (vbWidth <= 0 || vbHeight <= 0)
            return;

        // Compute UniformToFill scale
        double scale = Math.Max(vbWidth / childWidth, vbHeight / childHeight);
        if (scale <= 0) return;

        // Compute offset in pre-scale child coordinates (RenderTransform runs before Viewbox scaling)
        double offsetX = (vbWidth - childWidth * scale) / (2.0 * scale);
        double offsetY = (vbHeight - childHeight * scale) / (2.0 * scale);

        child.RenderTransform = new TranslateTransform(offsetX, offsetY);
    }
}
