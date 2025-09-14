using System.ComponentModel;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Services;
using Amethyst.Utils;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Avalonia.Controls;
using FluentAvalonia.UI.Controls;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Threading;
using FluentAvalonia.UI.Media.Animation;

namespace Amethyst.Pages;

public sealed partial class Info : UserControl, INotifyPropertyChanged
{
    private bool _commandConfirmLocked;
    private bool _infoPageLoadedOnce;

    public Info()
    {
        InitializeComponent();
        DataContext = this;

        Logger.Info($"Constructing page: '{GetType().FullName}'...");
        Shared.TeachingTips.InfoPage.HelpTeachingTip = HelpTeachingTip;

        Logger.Info("Registering a detached binary semaphore " +
                    $"reload handler for '{GetType().FullName}'...");

        Task.Run(() =>
        {
            Shared.Events.ReloadInfoPageEvent =
                new ManualResetEvent(false);

            while (true)
            {
                // Wait for a reload signal (blocking)
                Shared.Events.ReloadInfoPageEvent.WaitOne();

                // Reload & restart the waiting loop
                if (_infoPageLoadedOnce && Interfacing.CurrentPageTag == "info")
                    Dispatcher.UIThread.Post(Page_LoadedHandler);

                // Reset the event
                Shared.Events.ReloadInfoPageEvent.Reset();
            }
        });
    }

    // MVVM stuff
    public string Version => AppData.VersionString.Item2;

    public new event PropertyChangedEventHandler PropertyChanged;

    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        Logger.Info($"Re/Loading page: '{GetType().FullName}'...");
        Interfacing.CurrentAppState = "info";

        // Execute the handler
        Page_LoadedHandler();

        // Mark as loaded
        _infoPageLoadedOnce = true;
    }

    private void Page_LoadedHandler()
    {
        OnPropertyChanged(); // Just everything
    }

    private async void HelpTeachingTip_ActionButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        // Dismiss the current tip
        HelpTeachingTip.IsOpen = false;
        await Task.Delay(400);

        // Navigate to the devices page
        Shared.Main.MainNavigationView.SelectedItem =
            Shared.Main.MainNavigationView.MenuItems[2];
        Shared.Main.NavigateToPage("devices",
            new EntranceNavigationTransitionInfo());

        // Wait a bit
        await Task.Delay(500);

        // Show the next tip
        Shared.TeachingTips.DevicesPage.DeviceControlsTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        Shared.TeachingTips.DevicesPage.DeviceControlsTeachingTip.IsOpen = true;
    }

    private async void HelpTeachingTip_CloseButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        // Navigate to the plugin page
        Shared.Main.MainNavigationView.SelectedItem =
            Shared.Main.MainNavigationView.FooterMenuItems[0];
        Shared.Main.NavigateToPage("plugins",
            new EntranceNavigationTransitionInfo());

        // Wait a bit
        await Task.Delay(500);

        // Show the next tip
        Shared.TeachingTips.PluginsPage.ManagerTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        Shared.TeachingTips.PluginsPage.ManagerTeachingTip.IsOpen = true;
    }

    private void K2DoubleTapped(object sender, TappedEventArgs tappedEventArgs)
    {
        // Show a console-text-box popup
        (HelpButtonDummyGrid.Resources["CommandFlyout"] as Flyout)?.ShowAt(TargetGrid);
    }

    public void OnPropertyChanged(string propName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
    }

    private async void CommandTextBox_KeyDown(object sender, KeyEventArgs keyEventArgs)
    {
        if (sender is not TextBox { Text: not null } textBox) return;
        if (keyEventArgs.Key == Key.Enter && !string.IsNullOrEmpty(textBox.Text))
        {
            if (_commandConfirmLocked) return;
            _commandConfirmLocked = true; // Don't re-accept now!
            AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

            // Check starts-with first : toast?
            if (textBox.Text.ToLowerInvariant().StartsWith("toast "))
            {
                Interfacing.ShowToast(
                    (textBox.Text.Contains('/') // Check if there's any description content preset
                        ?
                        textBox.Text[
                            "toast ".Length..textBox.Text.IndexOf("/", StringComparison.Ordinal)] :
                        textBox.Text["toast ".Length..])?.Trim(), // Don't show toast text if invalid
                    textBox.Text.Contains('/') // Check if there's any description content preset
                        ?
                        textBox.Text[(textBox.Text.IndexOf("/", StringComparison.Ordinal) + 1)..] :
                        "No toast description provided."); // Don't show toast description if invalid

                SetCommandText($"Toast with payload \"{textBox.Text["toast ".Length..]}\" sent!");
                return; // Nothing else to do!
            }

            // Check starts-with first : crash/exit/fail?
            if (textBox.Text.ToLowerInvariant().StartsWith("exit ") ||
                textBox.Text.ToLowerInvariant().StartsWith("fail "))
            {
                if (int.TryParse(textBox.Text["exit ".Length..].Trim(), out var code))
                {
                    // Exit with a code to be parsed by the crash handler
                    Logger.Info($"Exit with code \"{textBox.Text["exit ".Length..].Trim()}\" requested!");
                    Interfacing.IsExitHandled = true;
                    Environment.Exit(code); // Prepare and exit
                }
                else
                {
                    // Exit with a custom message to be shown by the crash handler
                    Logger.Info($"Exit with payload \"{textBox.Text["exit ".Length..].Trim()}\" requested!");
                    Interfacing.Fail(textBox.Text["exit ".Length..].Trim());
                }

                SetCommandText("Sending a crash signal failed for some reason!");
                return; // Nothing else to do!
            }

            // Check starts-with first : crash/exit/fail?
            if (textBox.Text.ToLowerInvariant().StartsWith("eval "))
            {
                // Exit with a custom message to be shown by the crash handler
                Logger.Info($"Trying to evaluate expression \"{textBox.Text["eval ".Length..].Trim()}\"...");

                try
                {
                    var text = (await CSharpScript.EvaluateAsync(textBox.Text["eval ".Length..].Trim(),
                        ScriptOptions.Default.WithImports("Amethyst.Classes")
                            .WithReferences(typeof(Interfacing).Assembly).AddImports("System.Linq"))).ToString();

                    SetCommandText(text);

                    try
                    {
                        await ClipboardService.SetTextAsync(text);
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(ex);
                    }
                }
                catch (Exception ex)
                {
                    SetCommandText($"Evaluation error: '{ex}'");
                }

                return; // Nothing else to do!
            }

            if (textBox.Text.ToLowerInvariant().StartsWith("play "))
            {
                var name = textBox.Text["play ".Length..].Trim();
                Logger.Info($"Trying to play \"{name}\"...");

                try
                {
                    var recording = Interfacing.ReplayManager.Recordings.FirstOrDefault(x => x.Name == name || x.FolderName == name);
                    if (recording is null)
                    {
                        SetCommandText($"Not found: {name}");
                        return;
                    }

                    _ = Task.Run(async () => await Interfacing.ReplayManager.Play(recording));
                    SetCommandText($"Started playback of: {name}");
                }
                catch (Exception ex)
                {
                    SetCommandText($"Evaluation error: '{ex}'");
                }

                return; // Nothing else to do!
            }

            // Parse the passed command now
            switch (textBox.Text.ToLowerInvariant())
            {
                case "stop":
                {
                    if (Interfacing.ReplayManager.IsPlaying)
                    {
                        SetCommandText($"Stopped playback of {Interfacing.ReplayManager.RecordingName}");
                        Interfacing.ReplayManager.Cancel();
                    }
                    else
                    {
                        SetCommandText("No recording to stop playback of");
                    }

                    break;
                }
                case "alltrackers" or "all trackers" or "all":
                {
                    // De-spawn all supported-enabled trackers
                    Interfacing.AppTrackersInitialized = false;
                    await Task.Delay(200); // Sleep a bit

                    lock (Interfacing.UpdateLock)
                    {
                        // Add all create-able trackers
                        Enum.GetValues<TrackerType>().ToList().ForEach(role =>
                            AppData.Settings.TrackersVector.Add(new AppTracker
                            {
                                Role = role, IsActive = true, Serial = TypeUtils.TrackerTypeRoleSerialDictionary[role]
                            }));

                        // Remove duplicates and save
                        ConfigCheck(); // Check all
                    }

                    SetCommandText("Trackers added, type 'respawn' to spawn them!");
                    break;
                }
                case "resettrackers" or "reset trackers" or "default":
                {
                    // De-spawn all supported-enabled trackers
                    Interfacing.AppTrackersInitialized = false;
                    await Task.Delay(200); // Sleep a bit

                    lock (Interfacing.UpdateLock)
                    {
                        // Add all create-able trackers
                        AppData.Settings.TrackersVector.Clear();
                        ConfigCheck(); // Check all
                    }

                    SetCommandText("Trackers reset, type 'spawn' to enable them!");
                    break;
                }
                case "respawn" or "spawn" or "on":
                {
                    // Try spawning all supported-enabled trackers
                    var success = await Interfacing.SpawnEnabledTrackers();

                    // Set up the co/re/disconnect button
                    Shared.General.ToggleTrackersButton.IsChecked = success;
                    Shared.General.ToggleTrackersButtonText.Text =
                        Interfacing.LocalizedJsonString(success ?
                            "/GeneralPage/Buttons/TrackersToggle/Disconnect" :
                            "/GeneralPage/Buttons/TrackersToggle/Reconnect");

                    SetCommandText("Trackers spawned, type 'despawn' to disable them!");
                    break;
                }
                case "despawn" or "off":
                {
                    // De-spawn all supported-enabled trackers
                    Interfacing.AppTrackersInitialized = false;
                    await Task.Delay(200); // Sleep a bit

                    // Set up the co/re/disconnect button
                    Shared.General.ToggleTrackersButton.IsChecked = false;
                    Shared.General.ToggleTrackersButtonText.Text =
                        Interfacing.LocalizedJsonString(Interfacing.AppTrackersSpawned ?
                            "/GeneralPage/Buttons/TrackersToggle/Reconnect" :
                            "/GeneralPage/Buttons/TrackersToggle/Connect");

                    SetCommandText("Trackers despawned, type 'spawn' to enable them!");
                    break; // That's all for now!
                }
                case "reset":
                {
                    // De-spawn all already-added trackers
                    Interfacing.AppTrackersInitialized = false;
                    await Task.Delay(200); // Sleep a bit

                    // Set up the co/re/disconnect button
                    Shared.General.ToggleTrackersButton.IsChecked = false;
                    Shared.General.ToggleTrackersButtonText.Text =
                        Interfacing.LocalizedJsonString(Interfacing.AppTrackersSpawned ?
                            "/GeneralPage/Buttons/TrackersToggle/Reconnect" :
                            "/GeneralPage/Buttons/TrackersToggle/Connect");

                    // Reset application settings
                    Logger.Info("Reset has been invoked: turning trackers off...");

                    // Play a sound
                    AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

                    // Mark trackers as inactive
                    Interfacing.AppTrackersInitialized = false;
                    Shared.General.ToggleTrackersButton.IsChecked = false;

                    Logger.Info("Reset has been invoked: clearing app settings...");

                    // Mark exiting as true
                    Interfacing.IsExitingNow = true;
                    await Task.Delay(50);

                    // Read settings after reset
                    AppData.Settings = new AppSettings(); // Reset settings
                    AppData.Settings.SaveSettings(); // Save empty settings

                    /* Restart */

                    Logger.Info("Reset invoked: trying to restart the app...");

                    // Restart and exit with code 0
                    await Interfacing.ExecuteAppRestart();

                    // Still here?
                    Logger.Fatal(new InvalidDataException(
                        "App will not be restarted due to caller process identification error."));

                    Interfacing.ShowToast(
                        Interfacing.LocalizedJsonString("/SharedStrings/Toasts/RestartFailed/Title"),
                        Interfacing.LocalizedJsonString("/SharedStrings/Toasts/RestartFailed"));
                    Interfacing.ShowServiceToast(
                        Interfacing.LocalizedJsonString("/SharedStrings/Toasts/RestartFailed/Title"),
                        Interfacing.LocalizedJsonString("/SharedStrings/Toasts/RestartFailed"));

                    SetCommandText("Settings reset, type 'spawn' to enable trackers!");
                    break; // That's all for now!
                }
                case "restartnotice" or "restartbar":
                {
                    Shared.TeachingTips.MainPage.ReloadInfoBar.IsOpen =
                        !Shared.TeachingTips.MainPage.ReloadInfoBar.IsOpen;
                    Shared.TeachingTips.MainPage.ReloadInfoBar.Opacity =
                        Shared.TeachingTips.MainPage.ReloadInfoBar.IsOpen ? 1 : 0;
                    break; // That's all for now!
                }
                case "uwu" or "owo" or "omo" or "umu":
                {
                    Interfacing.ShowToast(textBox.Text
                        .ToUpperInvariant(), null, true);
                    SetCommandText("Ugh, what else...?"); // Uh, okay I guess?
                    break;
                }
                case "hello" or "hi" or "yo":
                {
                    SetCommandText("Hello!");
                    break; // Why does this exist...
                }
                default:
                {
                    SetCommandText($"Invalid command: '{textBox.Text}'!");
                    break; // The command was invalid, give up on it for now
                }
            }

            return; // Nothing else to do!
        }

        // Reset the confirmation flag
        if (_commandConfirmLocked)
            _commandConfirmLocked = false;
    }

    private void ConfigCheck()
    {
        // Reload everything we can
        Shared.Devices.DevicesJointsValid = false;

        // Check app settings and save
        AppData.Settings.CheckSettings();
        AppData.Settings.SaveSettings();

        // Request page reloads
        Translator.Get.OnPropertyChanged();
        Shared.Events.RequestInterfaceReload();

        // Request manager reloads
        AppData.Settings.OnPropertyChanged();
        AppData.Settings.TrackersVector.ToList()
            .ForEach(x => x.OnPropertyChanged());

        // We're done with our changes now!
        Shared.Devices.DevicesJointsValid = true;
    }

    private void SetCommandText(string text)
    {
        if (CommandTextBox is null) return;
        CommandTextBox.Watermark = text;
        CommandTextBox.Text = null; // Reset
    }

    private void CommandFlyout_Opening(object sender, EventArgs e)
    {
        SetCommandText("Type command:");
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
    }

    private async void TelemetryToggleSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_infoPageLoadedOnce) return;
        AppData.Settings.IsTelemetryEnabled = (sender as ToggleSwitch)?.IsChecked ?? true;
        AppData.Settings.SaveSettings(); // Save our made changes

        AppSounds.PlayAppSound(AppData.Settings.IsTelemetryEnabled ? AppSounds.AppSoundType.ToggleOn : AppSounds.AppSoundType.ToggleOff);
    }

    private void TelemetryTextBlock_Tapped(object sender, TappedEventArgs tappedEventArgs)
    {
        if (sender is not TextBlock textBlock) return;
        (Resources["TelemetryFlyout"] as Flyout)?.ShowAt(textBlock);
    }

    private void TelemetryFlyout_Opening(object sender, EventArgs e)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
    }

    private void TelemetryFlyout_Closing(object o, CancelEventArgs cancelEventArgs)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
    }

    private void CommandFlyout_Closing(object o, CancelEventArgs cancelEventArgs)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
    }
}
