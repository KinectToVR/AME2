using System.ComponentModel;
using Amethyst.Classes;
using Amethyst.Utils;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using CommunityToolkit.Mvvm.Input;
using System.ComponentModel;
using System.Numerics;
using Amethyst.Classes;
using Amethyst.MVVM;
using Amethyst.Contract;
using Amethyst.Utils;
using Avalonia.Controls;
using FluentAvalonia.UI.Controls;
using Avalonia.Interactivity;
using static Amethyst.Classes.Shared.TeachingTips;
using Path = System.IO.Path;
using Amethyst.Controls;
using Amethyst.Installer.ViewModels;
using Amethyst.Pages;
using Amethyst.ViewModels;
using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Labs.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using FluentAvalonia.UI.Media.Animation;
using SkiaSharp;

namespace Amethyst.Views.General;

public partial class SkeletonView : UserControl
{
    private bool _skeletonDrawingCanvassLoadedOnce;
    
    private GeneralViewModel Context => DataContext as GeneralViewModel;

    private List<Line> BoneLines { get; } = new(24);
    private List<Ellipse> JointPoints { get; } = new(60);

    public SkeletonView()
    {
        InitializeComponent();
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
        if (AppPlugins.BaseTrackingDevice.CameraImage is not null)
        {
            var actualHeight = Math.Max(AppPlugins.BaseTrackingDevice.CameraImage?.Height ?? 0.0, 480.0);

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
            ellipse.Stroke = new SolidColorBrush(Colors.White);
            ellipse.Fill = new SolidColorBrush(Colors.White);
        }

        // Change the stroke based on overrides
        ellipse.Stroke = overrideStatus.Position switch
        {
            // Both
            true when overrideStatus.Orientation => new SolidColorBrush(Colors.BlueViolet),
            // Position
            true => new SolidColorBrush(Colors.DarkOliveGreen),
            // Orientation
            false when overrideStatus.Orientation => new SolidColorBrush(Colors.IndianRed),
            // None
            _ => null
        };

        // Select the smaller scale to preserve somewhat uniform skeleton scaling
        double sScaleW = matWidth / matWidthDefault,
            sScaleH = matHeight / matHeightDefault;

        // Move the ellipse to the appropriate point
        if (AppPlugins.BaseTrackingDevice.CameraImage is not null &&
            AppPlugins.BaseTrackingDevice.MapCoordinate(joint.Position, out var mapped))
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
        if (AppPlugins.BaseTrackingDevice.CameraImage is not null)
            normalLineStrokeSize *= Math.Max(AppPlugins.BaseTrackingDevice.CameraImage?.Height ?? 0.0, 480.0) / 480.0;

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
            line.Stroke = new SolidColorBrush(Colors.White);

        // Select the smaller scale to preserve somewhat uniform skeleton scaling
        double sScaleW = matWidth / matWidthDefault,
            sScaleH = matHeight / matHeightDefault;

        // Move the line to the appropriate point
        if (AppPlugins.BaseTrackingDevice.CameraImage is not null &&
            AppPlugins.BaseTrackingDevice.MapCoordinate(fromJoint.Position, out var fromMapped) &&
            AppPlugins.BaseTrackingDevice.MapCoordinate(toJoint.Position, out var toMapped))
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


    private void CameraImage_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Don't handle preloads
        if (!_skeletonDrawingCanvassLoadedOnce) return;
        if (AppPlugins.BaseTrackingDevice.CameraImage is not { } imageSource ||
            !AppData.Settings.CameraPreviewEnabled)
        {
            // If no image, keep the Canvas at its default size
            if (AppPlugins.BaseTrackingDevice.Guid is "K2VRTEAM-AME2-APII-DVCE-DVCEKINECTV2")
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
            return;
        }

        var sourceAspectRatio = imageSource.Width / imageSource.Height;
        var containerAspectRatio = DrawingContainerGrid.Bounds.Width / DrawingContainerGrid.Bounds.Height;

        double newCanvasWidth, newCanvasHeight;
        if (sourceAspectRatio > containerAspectRatio)
        {
            // The image is wider than the container
            newCanvasWidth = DrawingContainerGrid.Bounds.Width;
            newCanvasHeight = newCanvasWidth / sourceAspectRatio;
        }
        else
        {
            // The image is taller than the container
            newCanvasHeight = DrawingContainerGrid.Bounds.Height;
            newCanvasWidth = newCanvasHeight * sourceAspectRatio;
        }

        // Center the canvas to match the visible part of the image
        SkeletonDrawingCanvas.Width = newCanvasWidth;
        SkeletonDrawingCanvas.Height = newCanvasHeight;

        Canvas.SetLeft(SkeletonDrawingCanvas, (DrawingContainerGrid.Bounds.Width - newCanvasWidth) / 2);
        Canvas.SetTop(SkeletonDrawingCanvas, (DrawingContainerGrid.Bounds.Height - newCanvasHeight) / 2);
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
        timer.Tick += (_, _) =>
        {
            if (Interfacing.IsExitingNow) return;

            if (AppPlugins.BaseTrackingDevice.CameraImage is not null &&
                AppData.Settings.CameraPreviewEnabled)
            {
                CanvasView.InvalidateSurface();
                SkeletonViewbox_OnSizeChanged(SkeletonViewbox, null);
            }

            var windowActive = Interfacing.IsCurrentWindowActive();

            if (AppPlugins.BaseTrackingDevice.CameraImage is null ||
                !AppData.Settings.CameraPreviewEnabled)
            {
                // If no image, keep the Canvas at its default size
                if (AppPlugins.BaseTrackingDevice.Guid is "K2VRTEAM-AME2-APII-DVCE-DVCEKINECTV2")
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
                    (CanvasGrid.Opacity, AppPlugins.BaseTrackingDevice.IsCameraEnabled) =
                        (AppData.Settings.CameraPreviewEnabled ? 1 : 0, AppData.Settings.CameraPreviewEnabled);
                    AppPlugins.BaseTrackingDevice.IsCameraEnabled = AppData.Settings.CameraPreviewEnabled;
                }
                else
                {
                    (CanvasGrid.Opacity, AppPlugins.BaseTrackingDevice.IsCameraEnabled) = (0, false);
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
                    (CanvasGrid.Opacity, AppPlugins.BaseTrackingDevice.IsCameraEnabled) = (0, false);
                    return; // Nothing more to do anyway
                }

                // If we're out of focus (skip if we're gonna do a VROverlay)
                if (!windowActive)
                {
                    // Hide the UI, only show that viewing is disabled
                    (SkeletonDrawingCanvas.Opacity, TrackingStateLabelsPanel.Opacity) = (0, 0);
                    (NoSkeletonNotice.Opacity, OutOfFocusNotice.Opacity) = (0, 1);
                    (DashboardClosedNotice.Opacity, PreviewDisabledNotice.Opacity) = (0, 0);
                    (CanvasGrid.Opacity, AppPlugins.BaseTrackingDevice.IsCameraEnabled) = (0, false);
                    return; // Nothing more to do anyway
                }
            }

            // Finally handle everything
            AppPlugins.BaseTrackingDevice.IsCameraEnabled = AppData.Settings.CameraPreviewEnabled;

            // Else hide the notices
            (DashboardClosedNotice.Opacity, PreviewDisabledNotice.Opacity,
                OutOfFocusNotice.Opacity) = (0, 0, 0); // Only these for now
            CanvasGrid.Opacity = AppData.Settings.CameraPreviewEnabled ? 1 : 0;

            // Detect mismatch
            if (AppPlugins.BaseTrackingDevice.CameraImage is { } bmp)
                if ((int)CanvasView.Width != bmp.Width ||
                    (int)CanvasView.Height != bmp.Height)
                {
                    CanvasView.Width = bmp.Width;
                    CanvasView.Height = bmp.Height;
                }

            var trackingDevice = AppPlugins.BaseTrackingDevice;
            var joints = trackingDevice.TrackedJoints
                .Where(x => AppData.Settings.TrackingDeviceGuid is not
                                "K2VRTEAM-AME2-APII-DVCE-CARAMLAMTHST" ||
                            x.TrackingState is not TrackedJointState.StateNotTracked).ToList();

            //if (AppData.Settings.TrackingDeviceGuid is "K2VRTEAM-AME2-APII-DVCE-CARAMLAMTHST" &&
            //    joints.Any(x => x.Role is TrackedJointType.JointSpineShoulder))
            //{
            //    var waistPose = joints.First(x => x.Role is TrackedJointType.JointSpineShoulder).Position;
            //    joints.ForEach(x => x.Position = (x.Position - waistPose) with { Z = 3.0f });
            //}

            if (!trackingDevice.IsSkeletonTracked)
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

            // Waist
            SkPoint(JointPoints[24], joints.FirstOrDefault(x =>
                    x.Role == TrackedJointType.JointSpineWaist, null),
                AppData.Settings.TrackersVector[0].IsOverriddenPair);

            // Left Foot
            SkPoint(JointPoints[25], joints.FirstOrDefault(x =>
                    x.Role == TrackedJointType.JointFootLeft, null),
                AppData.Settings.TrackersVector[1].IsOverriddenPair);

            // Right Foot
            SkPoint(JointPoints[26], joints.FirstOrDefault(x =>
                    x.Role == TrackedJointType.JointFootRight, null),
                AppData.Settings.TrackersVector[2].IsOverriddenPair);

            // Left Elbow
            SkPoint(JointPoints[27], joints.FirstOrDefault(x =>
                    x.Role == TrackedJointType.JointElbowLeft, null),
                AppData.Settings.TrackersVector[3].IsOverriddenPair);

            // Right Elbow
            SkPoint(JointPoints[28], joints.FirstOrDefault(x =>
                    x.Role == TrackedJointType.JointElbowRight, null),
                AppData.Settings.TrackersVector[4].IsOverriddenPair);

            // Left Knee
            SkPoint(JointPoints[29], joints.FirstOrDefault(x =>
                    x.Role == TrackedJointType.JointKneeLeft, null),
                AppData.Settings.TrackersVector[5].IsOverriddenPair);

            // Right Knee
            SkPoint(JointPoints[30], joints.FirstOrDefault(x =>
                    x.Role == TrackedJointType.JointKneeRight, null),
                AppData.Settings.TrackersVector[6].IsOverriddenPair);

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

        AppPlugins.BaseTrackingDevice.IsCameraEnabled = CameraToggleButton.IsChecked ?? false;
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

        if (AppPlugins.BaseTrackingDevice.CameraImage is null ||
            AppPlugins.BaseTrackingDevice.CameraImage.Width == 0 ||
            AppPlugins.BaseTrackingDevice.CameraImage.Height == 0 ||
            !AppData.Settings.CameraPreviewEnabled)
            return;

        try
        {
            canvas.DrawBitmap(AppPlugins.BaseTrackingDevice.CameraImage, 0, 0, new SKPaint());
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

        // Compute offset to center the scaled child
        double offsetX = (vbWidth - childWidth * scale) / 2.0;
        double offsetY = (vbHeight - childHeight * scale) / 2.0;

        // Apply RenderTransform: scale is already handled by Viewbox, so we just translate
        child.RenderTransform = new TranslateTransform(offsetX, offsetY);
    }
}
