using System.Numerics;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Controls;
using Amethyst.Models;
using Amethyst.Utils;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;

namespace Amethyst.Views.General;

// Plugin-provided calibration routines (ITrackingDevice.CalibrationProvider).
// The host drives the capture state machine: it renders each step, collects
// samples, and hands them over to the provider. Built-in routines (automatic,
// rotation-only, manual) live in the main partial of this view.

public partial class CalibrationView
{
    private VlcBitmapPlayer _pluginPreviewPlayer;
    private bool _pluginCaptureConfirmed;

    /// <summary> The calibrating device's plugin-provided routine, null if none </summary>
    private static ICalibrationProvider PluginCalibrationOf(string deviceGuid) =>
        AppPlugins.GetDeviceByKeyOrGuid(deviceGuid)?.Device.CalibrationProvider;

    private void PluginCalibrationButton_Click(object sender, RoutedEventArgs e)
    {
        ExecutePluginCalibration();
    }

    /// <summary> Open the plugin routine pane of the running view </summary>
    private void ExecutePluginCalibration()
    {
        if (PluginCalibrationOf(_calibratingDeviceGuid) is null) return;

        // Set up panels
        AutoCalibrationPane.IsVisible = false;
        ManualCalibrationPane.IsVisible = false;
        PluginCalibrationPane.IsVisible = true;

        CalibrationRunningView.DisplayMode = SplitViewDisplayMode.Inline;
        CalibrationRunningView.IsPaneOpen = true;

        Interfacing.CurrentAppState = "calibration_plugin";
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);

        PluginStepCounterLabel.Text = "";
        PluginStepCounterLabel.IsVisible = false;
        PluginInstructionsLabel.Text = Interfacing.LocalizedJsonString(
            "/GeneralPage/Calibration/Captions/Plugin/Start");
        PluginStatusLabel.Text = "";
        PluginStatusCard.IsVisible = false;
        PluginCountdownLabel.IsVisible = false;
        PluginStabilityBorder.IsVisible = false;
        PluginCaptureButton.IsVisible = false;
        PluginStartCalibrationButton.IsEnabled = true;
        PluginDiscardCalibrationButton.Content = Interfacing.LocalizedJsonString(
            "/GeneralPage/Buttons/Cancel");
        ClearPluginStepContent();
    }

    private async void PluginStartCalibrationButton_Click(object sender, RoutedEventArgs e)
    {
        await RunPluginCalibrationAsync();
    }

    /// <summary> Confirm a ManualConfirm step's capture </summary>
    private void PluginCaptureButton_Click(object sender, RoutedEventArgs e)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        _pluginCaptureConfirmed = true;
    }

    /// <summary>
    ///     Drive the provider's steps: render each one, wait for the capture
    ///     conditions, collect a sample, and hand it over. Finalizing applies
    ///     the provider's standard transform; aborting cancels the provider.
    /// </summary>
    private async Task RunPluginCalibrationAsync()
    {
        var wrapper = AppPlugins.GetDeviceByKeyOrGuid(_calibratingDeviceGuid);
        var provider = wrapper?.Device.CalibrationProvider;
        if (wrapper is null || provider is null) return;

        // Set the [calibration pending] bool
        Context.IsCalibrating = true;
        PluginStepCounterLabel.IsVisible = true;
        PluginStatusCard.IsVisible = true;
        PluginStartCalibrationButton.IsEnabled = false;
        PluginCaptureButton.IsVisible = false;
        PluginDiscardCalibrationButton.Content = Interfacing.LocalizedJsonString(
            "/GeneralPage/Buttons/Abort");

        // Play a nice sound - starting
        AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationStart);

        var succeeded = false;
        var failureText = "";
        var finalizeAttempted = false;

        try
        {
            // Ask the provider for its steps, against the current transform
            var calibration = GetOrCreateCalibration();
            var context = new CalibrationContext(
                wrapper.Device, wrapper.Identity, new DeviceCalibrationTransform
                {
                    Rotation = calibration.Rotation,
                    Translation = calibration.Translation,
                    Origin = calibration.Origin,
                    IsCalibrated = calibration.LastCalibratedUtc != default
                });

            var steps = provider.GetSteps(context) ?? Array.Empty<CalibrationStepDescriptor>();

            // Drive the capture state machine, step by step
            for (var index = 0; index < steps.Count && Context.IsCalibrating; index++)
            {
                var step = steps[index];
                while (Context.IsCalibrating)
                {
                    ShowPluginStep(step, index, steps.Count);
                    await AwaitPluginStepCaptureAsync(step);

                    // Exit if aborted
                    if (!Context.IsCalibrating) break;

                    // Hand the sample over; a rejection re-captures this step
                    var accepted = false;
                    try
                    {
                        accepted = await provider.OnStepCapturedAsync(BuildPluginSample(step));
                    }
                    catch (Exception ex)
                    {
                        Logger.Error($"Plugin calibration step capture has failed: {ex.Message}\n" +
                                     $"Provider: {wrapper.Guid}, step: {step.StepId}");
                        failureText = ex.Message;
                    }

                    if (accepted)
                    {
                        // Play a nice sound - tick / captured
                        AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationPointCaptured);
                        break;
                    }
                    if (failureText.Length > 0) break;

                    PluginStatusLabel.Text = Interfacing.LocalizedJsonString(
                        "/GeneralPage/Calibration/Captions/Plugin/Rejected");
                    AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
                    await Task.Delay(1200);
                }

                if (failureText.Length > 0) break;
            }

            // Finalize: the provider composes the resulting transform
            if (Context.IsCalibrating && failureText.Length == 0)
            {
                finalizeAttempted = true;
                CalibrationResult result = null;
                try
                {
                    result = await provider.FinalizeAsync();
                }
                catch (Exception ex)
                {
                    Logger.Error($"Plugin calibration finalization has failed: {ex.Message}\n" +
                                 $"Provider: {wrapper.Guid}");
                    result = new CalibrationResult(false, null, ex.Message);
                }

                if (result is { Succeeded: true })
                {
                    // A standard transform is applied to the calibration record
                    if (result.StandardTransform is { } transform)
                    {
                        var finalCalibration = GetOrCreateCalibration();
                        finalCalibration.Rotation = transform.Rotation;
                        finalCalibration.Translation = transform.Translation;
                        finalCalibration.Origin = transform.Origin;
                        CalibrationInheritanceManager.MarkExplicitlyCalibrated(AppData.Settings, wrapper.DeviceKey);
                    }

                    succeeded = true;
                }
                else
                {
                    failureText = CalibrationSampling.ResolveStepText(result?.ErrorMessage);
                }
            }
        }
        finally
        {
            // Aborted anywhere, or a step threw: let the provider discard its
            // pending state. A failed Finalize is already final: no cancel.
            // Nothing was written to the settings, so no re-read is needed.
            if (!Context.IsCalibrating || !finalizeAttempted && failureText.Length > 0)
            {
                succeeded = false;
                try
                {
                    await provider.CancelAsync();
                }
                catch (Exception ex)
                {
                    Logger.Error($"Plugin calibration cancel has failed: {ex.Message}\n" +
                                 $"Provider: {wrapper.Guid}");
                }
            }

            if (succeeded)
            {
                AppData.Settings.SaveSettings();
                AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationComplete);
                PluginInstructionsLabel.Text = Interfacing.LocalizedJsonString(
                    "/GeneralPage/Calibration/Captions/Done");
                PluginStepCounterLabel.Text = "~";
                PluginStatusLabel.Text = "";
            }
            else
            {
                AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationAborted);
                PluginInstructionsLabel.Text = Interfacing.LocalizedJsonString(
                    "/GeneralPage/Calibration/Captions/Aborted");
                if (failureText.Length > 0)
                    PluginStatusLabel.Text = Interfacing.LocalizedJsonString(
                            "/GeneralPage/Calibration/Captions/Plugin/Failed")
                        .Format(failureText);
            }

            // Reset the pane controls
            PluginCaptureButton.IsVisible = false;
            PluginCountdownLabel.IsVisible = false;
            PluginStabilityBorder.IsVisible = false;
            PluginStabilityBorder.BorderThickness = new Thickness(4);
            PluginStabilityBorder.BorderBrush = Shared.Main.PrimaryBrush;
            PluginStartCalibrationButton.IsEnabled = true;
            PluginDiscardCalibrationButton.Content = Interfacing.LocalizedJsonString(
                "/GeneralPage/Buttons/Cancel");
            _pluginPreviewPlayer?.Stop();
            _pluginCaptureConfirmed = false;

            await Task.Delay(2200);

            // Exit the panes and reset, like the built-in flows
            CalibrationDeviceSelectView.DisplayMode = SplitViewDisplayMode.Overlay;
            CalibrationDeviceSelectView.IsPaneOpen = false;

            CalibrationModeSelectView.DisplayMode = SplitViewDisplayMode.Overlay;
            CalibrationModeSelectView.IsPaneOpen = false;

            CalibrationRunningView.DisplayMode = SplitViewDisplayMode.Overlay;
            CalibrationRunningView.IsPaneOpen = false;

            Context.IsNavigationAllowed = true;
            Interfacing.CurrentAppState = "general";

            Context.IsCalibrating = false; // We're finished
            Context.IsSkeletonPreviewEnabled = _showSkeletonPrevious; // Change to whatever
        }
    }

    /// <summary> Render one provider step: texts, counter, and step content </summary>
    private void ShowPluginStep(CalibrationStepDescriptor step, int index, int count)
    {
        PluginStepCounterLabel.Text = Interfacing.LocalizedJsonString(
                "/GeneralPage/Calibration/Captions/Plugin/Step")
            .Format(index + 1, count);
        PluginInstructionsLabel.Text = CalibrationSampling.ResolveStepText(step.InstructionText);
        PluginStatusLabel.Text = CalibrationSampling.ResolveStepText(step.StatusText);

        // Custom step content wins; packaged preview media plays under it
        ClearPluginStepContent();
        if (step.CustomContentView is Control customContent)
        {
            PluginCustomContentHost.Content = customContent;
            PluginCustomContentHost.IsVisible = true;
        }
        else if (step.PreviewMediaUri is { } previewUri && previewUri.IsAbsoluteUri &&
                 previewUri.Scheme.Equals("avares", StringComparison.OrdinalIgnoreCase))
        {
            EnsurePluginPreviewPlayer(previewUri);
            PluginPreviewMediaElement.IsVisible = true;
        }
        else if (step.PreviewMediaUri is not null)
        {
            // Web / file locations are not rendered (yet): the provider can
            // always pass its own control through CustomContentView instead
            Logger.Info($"Plugin calibration preview media was not rendered " +
                        $"(unsupported location): {step.PreviewMediaUri}");
        }
    }

    /// <summary> Host a packaged (avares) preview video of the current step </summary>
    private void EnsurePluginPreviewPlayer(Uri previewUri)
    {
        _pluginPreviewPlayer?.Dispose();
        _pluginPreviewPlayer = new VlcBitmapPlayer(960, 540);
        _pluginPreviewPlayer.Initialize(
            PluginPreviewMediaElement,
            previewUri.AbsoluteUri,
            $"PluginCalibration-{Path.GetFileNameWithoutExtension(previewUri.AbsolutePath)}.mp4",
            autoPlay: true);
    }

    private void ClearPluginStepContent()
    {
        PluginCustomContentHost.Content = null;
        PluginCustomContentHost.IsVisible = false;
        PluginPreviewMediaElement.IsVisible = false;
        _pluginPreviewPlayer?.Stop();
    }

    /// <summary> Release the preview player when the page is left </summary>
    private void StopAndDisposePluginPreviewVideo()
    {
        _pluginPreviewPlayer?.Dispose();
        _pluginPreviewPlayer = null;
    }

    /// <summary>
    ///     Wait for this step's capture conditions: a stable pose, a timed
    ///     countdown, or an explicit user confirmation.
    /// </summary>
    private async Task AwaitPluginStepCaptureAsync(CalibrationStepDescriptor step)
    {
        // UserChoice steps (and overridable Stability / Timed ones) follow
        // the pane's capture-mode toggle, like the built-in routines
        var mode = step.CaptureMode switch
        {
            CalibrationCaptureMode.UserChoice => Context.CaptureModeAutomatic
                ? CalibrationCaptureMode.Stability
                : CalibrationCaptureMode.Timed,
            _ when step.AllowUserModeOverride &&
                   step.CaptureMode is not CalibrationCaptureMode.ManualConfirm
                => Context.CaptureModeAutomatic
                    ? CalibrationCaptureMode.Stability
                    : CalibrationCaptureMode.Timed,
            _ => step.CaptureMode
        };

        PluginCountdownLabel.IsVisible = mode == CalibrationCaptureMode.Timed;
        PluginStabilityBorder.IsVisible = mode == CalibrationCaptureMode.Stability;
        PluginCaptureButton.IsVisible = mode == CalibrationCaptureMode.ManualConfirm;
        if (mode == CalibrationCaptureMode.Timed) PluginCountdownLabel.Text = "~";
        if (mode == CalibrationCaptureMode.Stability)
        {
            PluginStabilityBorder.BorderThickness = new Thickness(4);
            PluginStabilityBorder.BorderBrush = Shared.Main.PrimaryBrush;
        }

        switch (mode)
        {
            case CalibrationCaptureMode.ManualConfirm:
                _pluginCaptureConfirmed = false;
                while (Context.IsCalibrating && !_pluginCaptureConfirmed)
                    await Task.Delay(50);
                _pluginCaptureConfirmed = false;
                PluginCaptureButton.IsVisible = false;
                break;

            case CalibrationCaptureMode.Timed:
                await AwaitPluginTimedCaptureAsync(step.TimedDurationSeconds);
                PluginCountdownLabel.Text = "~";
                break;

            default: // Stability
                await AwaitPluginStableCaptureAsync(step);
                break;
        }
    }

    /// <summary> Timed capture: countdown from the step's duration, abortable </summary>
    private async Task AwaitPluginTimedCaptureAsync(double seconds)
    {
        var remaining = Math.Max(1.0, seconds);
        var lastWhole = (int)Math.Ceiling(remaining);
        PluginCountdownLabel.Text = lastWhole.ToString();

        while (remaining > 0 && Context.IsCalibrating)
        {
            await Task.Delay(100);
            remaining -= 0.1;

            var whole = Math.Max(0, (int)Math.Ceiling(remaining));
            if (whole == lastWhole) continue;

            lastWhole = whole;
            PluginCountdownLabel.Text = whole.ToString();

            // Play a nice sound - tick (w/o the last one!)
            if (whole > 0) AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationTick);
        }
    }

    /// <summary>
    ///     Stability capture: the probed pose must stay within the step's
    ///     movement threshold for its hold duration. The stability ring grows
    ///     with the hold progress, like the built-in routines.
    /// </summary>
    private async Task AwaitPluginStableCaptureAsync(CalibrationStepDescriptor step)
    {
        var probe = PluginStabilityProbe(step);
        var previous = probe;
        var first = true;
        DateTimeOffset? stableSince = null;
        var signaledStabilityOnce = false;

        while (Context.IsCalibrating)
        {
            probe = PluginStabilityProbe(step);
            var moved = first ? float.MaxValue : (probe - previous).Length();
            first = false;
            previous = probe;

            if (moved <= step.StabilityThresholdMeters)
            {
                stableSince ??= DateTimeOffset.Now;
                var held = (DateTimeOffset.Now - stableSince.Value).TotalSeconds;
                var stability = Math.Clamp(held / Math.Max(step.StabilityHoldSeconds, 0.1), 0.0, 1.0);

                PluginStabilityBorder.BorderThickness = new Thickness(
                    stability.Map(0.0, 0.9, 4.0, 20.0));
                PluginStabilityBorder.BorderBrush = Shared.Main.NeutralBrush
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

                if (held >= step.StabilityHoldSeconds) break;
            }
            else
            {
                // The pose moved: restart the hold
                stableSince = null;
                PluginStabilityBorder.BorderThickness = new Thickness(4);
                PluginStabilityBorder.BorderBrush = Shared.Main.NeutralBrush;
            }

            await Task.Delay(100);
        }
    }

    /// <summary> The pose element this step's stability is measured over </summary>
    private Vector3 PluginStabilityProbe(CalibrationStepDescriptor step)
    {
        // The calibrating device's head joint, or its first joint as a fallback
        var pose = GetCachedJointPose(_calibratingDeviceGuid, TrackedJointType.JointHead);
        return step.CaptureTarget == CalibrationCaptureTarget.OrientationOnly
            ? pose.Orientation.EulerAngles()
            : pose.Position;
    }

    /// <summary> Snapshot everything the provider may need for this step </summary>
    private CalibrationSample BuildPluginSample(CalibrationStepDescriptor step)
    {
        var wrapper = AppPlugins.GetDeviceByKeyOrGuid(_calibratingDeviceGuid);

        // The service's HMD pose: needed for everything but orientation-only
        (Vector3 Position, Quaternion Orientation)? hmdPose =
            step.CaptureTarget == CalibrationCaptureTarget.OrientationOnly
                ? null
                : AppPlugins.CurrentServiceEndpoint.HeadsetPose;

        // Reference devices: the other active instances, playspace-transformed
        var references = CalibrationSampling.PlayspaceJointSamplesOf(
            AppData.Settings.GetActiveDevices()
                .Select(record => AppPlugins.GetDeviceByKeyOrGuid(record.DeviceKey))
                .Where(device => device is not null && !string.Equals(
                    device.DeviceKey, wrapper?.DeviceKey, StringComparison.OrdinalIgnoreCase))
                .ToList());

        return new CalibrationSample(
            step.StepId, hmdPose, null, null,
            CalibrationSampling.RawJointSamplesOf(wrapper), references);
    }
}
