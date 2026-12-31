using Amethyst.Models;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Avalonia.Threading;

namespace Amethyst.Classes;

public static class Main
{
    public static void FreezeActionToggled(object o, EventArgs eventArgs)
    {
        Logger.Info("[Input Actions] Input: Tracking freeze toggled");
        Interfacing.IsTrackingFrozen = !Interfacing.IsTrackingFrozen;

        // Play a Sound and Update UI
        AppSounds.PlayAppSound(
            Interfacing.IsTrackingFrozen ? AppSounds.AppSoundType.ToggleOff : AppSounds.AppSoundType.ToggleOn);

        if (Shared.General.ToggleFreezeButton is not null)
            Dispatcher.UIThread.Post(() =>
            {
                Shared.General.GeneralTabSetupFinished = false; // Boiler
                Shared.General.ToggleFreezeButton.IsChecked = Interfacing.IsTrackingFrozen;
                Shared.General.ToggleFreezeButton.Content = Interfacing.IsTrackingFrozen ?
                    Interfacing.LocalizedJsonString("/GeneralPage/Buttons/Skeleton/Unfreeze") :
                    Interfacing.LocalizedJsonString("/GeneralPage/Buttons/Skeleton/Freeze");

                Shared.General.GeneralTabSetupFinished = true; // Boiler end
            });
    }

    public static void FlipActionToggled(object o, EventArgs eventArgs)
    {
        Logger.Info("[Input Actions] Input: Flip toggled");

        // Toggle the primary device's persisted flip setting; the flip
        // is a per-instance record field now
        var primary = AppPlugins.PrimaryDevice;
        var record = AppData.Settings.GetConfiguredDevice(primary.DeviceKey);
        if (primary.IsFlipSupported && record is not null)
            record.FlipEnabled = !record.FlipEnabled;

        // Save settings
        AppData.Settings.SaveSettings();

        // Play a Sound and Update UI
        AppSounds.PlayAppSound(
            record is { FlipEnabled: true } ? AppSounds.AppSoundType.ToggleOff : AppSounds.AppSoundType.ToggleOn);

        // The Devices page re-renders its per-device flip toggle from this
        DevicesPageViewModel.NotifyExternalChange();
    }

    // The main program loop: now just a starter for the tracking runtime,
    // which owns the frame loop, engine dispatch, and crash supervision
    // (Models/TrackingRuntime.cs; the pose pipeline itself lives in
    // Models/TrackingEngine.cs). The start semaphore is kept so startup
    // order (settings load, plugin init) stays unchanged.
    public static void MainLoop()
    {
        // Warning: this is meant to work as fire-and-forget
        Logger.Info("[Main] Waiting for the start sem to open..");
        Shared.Events.StartMainLoopEvent.WaitOne();

        Logger.Info("[Main] Starting the main app loop now...");
        AppTrackingRuntime.App.Start();
    }
}
