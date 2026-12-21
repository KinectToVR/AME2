using System.Diagnostics;
using System.Web;
using Amethyst.Classes;
using Amethyst.Utils;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Styling;

namespace Amethyst.Popups;

public sealed partial class CrashWindow : Window
{
    public enum HandlerMode
    {
        CrashWatchdog,
        None,
        AlreadyRunning,
        RunningElevated,
        CrashMessage,
        Notification
    }

    public CrashWindow() : this([])
    {
    }

    public CrashWindow(string[] args)
    {
        InitializeComponent();

        // Load theme config
        Logger.Info("Loading theme configurations...");
        RequestedThemeVariant = AppData.Settings.AppTheme switch
        {
            2 => ThemeVariant.Light,
            1 => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };

        // Prepare placeholder strings (recovery mode)
        Logger.Info("Setting up base application interface strings...");
        string handlerTitle = Interfacing.LocalizedJsonString("/CrashHandler/Title/Recovery"),
            handlerContent = Interfacing.LocalizedJsonString("/CrashHandler/Content/Recovery"),
            primaryButtonText = Interfacing.LocalizedJsonString("/CrashHandler/PrimaryButton/Recovery"),
            secondaryButtonText = Interfacing.LocalizedJsonString("/CrashHandler/SecondaryButton/Recovery"),
            logFileLocation = "0";

        // Prepare placeholder callbacks (recovery mode)
        EventHandler<RoutedEventArgs> primaryButtonHandler = Action_OpenCollective;
        EventHandler<RoutedEventArgs> secondaryButtonHandler = Action_Close;

        // Check if there's any launch arguments
        Logger.Info("Validating activation arguments...");
        var activationUri = args.Length > 1 && args[1].StartsWith("amethyst-app:") &&
                            Uri.TryCreate(args[1], UriKind.RelativeOrAbsolute, out var au) ?
            au :
            null;

        Logger.Info($"Activated via uri of: {activationUri}");
        if (activationUri is not null && activationUri.Segments.Length > 0)
        {
            CrashHandlerMode = activationUri.Segments.First() switch
            {
                "crash-already-running" => HandlerMode.AlreadyRunning,
                "crash-vr-elevated" => HandlerMode.RunningElevated,
                "crash-message" => HandlerMode.CrashMessage,
                "crash-watchdog" => HandlerMode.CrashWatchdog,
                "crash-notification" => HandlerMode.Notification,
                _ => CrashHandlerMode // In any other case
            };
        }

        // If we're OK then don't use recovery mode
        //    and wait + optionally parse the crash
        switch (CrashHandlerMode)
        {
            case HandlerMode.CrashWatchdog:
            {
                // Wait for the app to exit and grab the exit code
                try
                {
                    Logger.Info("Running in watchdog mode!");
                    var queryDictionary = HttpUtility
                        .ParseQueryString(activationUri!.Query.TrimStart('?'));

                    var pid = int.Parse(queryDictionary["pid"]!);
                    var process = Process.GetProcessById(pid);

                    logFileLocation = queryDictionary["log"];
                    var crashFileLocation = queryDictionary["crash"];

                    Logger.Info($"Waiting for {pid} to exit...");
                    process.EnableRaisingEvents = true;
                    process.Exited += ProcessEnded;

                    // Display the process statistics until
                    // the user closes the program.
                    do
                    {
                        // Refresh the current process property values
                        if (!process.HasExited) process.Refresh();
                    } while (!process.WaitForExit(3000));

                    try
                    {
                        // Overwrite the _latest.log log file
                        if (!string.IsNullOrEmpty(logFileLocation))
                        {
                            File.Copy(logFileLocation, Path.Combine(
                                Directory.GetParent(logFileLocation)?.ToString() ?? string.Empty,
                                "_latest.log"), true);
                        }
                    }
                    catch (Exception e)
                    {
                        Logger.Error(e);
                    }

                    Logger.Info($"Exit with code: {ProcessExitCode}!");

                    // Handle normal exit
                    if (ProcessExitCode == 0)
                    {
                        Environment.Exit(0); // Exit
                        return; // Don't care anymore
                    }

                    // Don't handle post-exit crashes
                    if (!File.Exists(crashFileLocation))
                    {
                        Environment.Exit(0); // Exit
                        return; // Don't care anymore
                    }

                    // Parse the exit code into strings
                    handlerTitle = Interfacing.LocalizedJsonString("/CrashHandler/Title/Crash");
                    primaryButtonText = Interfacing.LocalizedJsonString("/CrashHandler/PrimaryButton/Crash/Default");
                    switch (ProcessExitCode)
                    {
                        case -13:
                        {
                            // Panic exit
                            primaryButtonHandler = Action_ResetConfig;
                            handlerContent = Interfacing.LocalizedJsonString("/CrashHandler/Content/Crash/Panic");
                            primaryButtonText =
                                Interfacing.LocalizedJsonString("/CrashHandler/PrimaryButton/Crash/Panic");
                        }
                            break;
                        case -12:
                        {
                            // No devices
                            primaryButtonHandler = Action_VRDocs;
                            handlerContent = Interfacing.LocalizedJsonString("/CrashHandler/Content/Crash/NoDevices");
                        }
                            break;
                        case -11:
                        {
                            // OpenVR error
                            primaryButtonHandler = Action_DeviceDocs;
                            handlerContent = Interfacing.LocalizedJsonString("/CrashHandler/Content/Crash/OpenVR");
                        }
                            break;
                        case -1073740791:
                        {
                            // OpenVR Init timeout error
                            primaryButtonHandler = Action_DeviceDocs;
                            handlerContent = Interfacing.LocalizedJsonString("/CrashHandler/Content/Crash/OpenVR");
                        }
                            break;
                        case 0:
                        {
                            Environment.Exit(0); // Exit
                            return; // Don't care anymore
                        }
                        //case -1073741189:
                        //{
                        //    // owoTrack broke our dispatcher,
                        //    // just don't give a shit
                        //    Close();
                        //}
                        //    break;
                        case -532265403 or -1073741819:
                        {
                            // Just don't give a shit
                            Environment.Exit(0); // Exit
                            return; // Don't care anymore
                        }
                        case -1:
                        {
                            // Force closed from the debugger
                            // (Or by the crash handler)
                            Environment.Exit(0); // Exit
                            return; // Don't care anymore
                        }
                        case 1:
                        {
                            // Killed by system task manger
                            Environment.Exit(0); // Exit
                            return; // Don't care anymore
                        }
                        default:
                        {
                            // Unknown
                            primaryButtonHandler = Action_Discord;
                            handlerContent = Interfacing.LocalizedJsonString("/CrashHandler/Content/Crash/Unknown");
                            primaryButtonText =
                                Interfacing.LocalizedJsonString("/CrashHandler/PrimaryButton/Crash/Unknown");
                        }
                            break;
                    }
                }
                catch (Exception)
                {
                    Environment.Exit(0); // Exit
                    return; // Don't care anymore
                }

                break;
            }

            case HandlerMode.AlreadyRunning:
            {
                // Parse the strings
                primaryButtonHandler = Action_ForceQuit;

                handlerTitle = Interfacing.LocalizedJsonString("/CrashHandler/Title/AlreadyRunning");
                handlerContent = Interfacing.LocalizedJsonString("/CrashHandler/Content/AlreadyRunning");
                primaryButtonText = Interfacing.LocalizedJsonString("/CrashHandler/PrimaryButton/AlreadyRunning");
                break;
            }

            case HandlerMode.RunningElevated:
            {
                // Parse the strings
                primaryButtonHandler = Action_ForceQuit;

                handlerTitle = Interfacing.LocalizedJsonString("/CrashHandler/Title/Elevated");
                handlerContent = Interfacing.LocalizedJsonString("/CrashHandler/Content/Crash/Elevated");
                primaryButtonText = Interfacing.LocalizedJsonString("/CrashHandler/PrimaryButton/Crash/Unknown");
                break;
            }

            case HandlerMode.CrashMessage:
            {
                // Parse the strings
                primaryButtonHandler = Action_ForceQuit;

                handlerTitle = Interfacing.LocalizedJsonString("/CrashHandler/Title/Crash");
                primaryButtonText = Interfacing.LocalizedJsonString("/CrashHandler/PrimaryButton/Crash/Default");
                handlerContent = HttpUtility.UrlDecode(activationUri?.Fragment.TrimStart('#'));
                break;
            }

            case HandlerMode.Notification:
            {
                Interfacing.ShowToast(
                    HttpUtility.UrlDecode(activationUri?.Fragment.TrimStart('#').Split('+').FirstOrDefault()),
                    HttpUtility.UrlDecode(activationUri?.Fragment.TrimStart('#').Split('+').LastOrDefault()));

                Environment.Exit(0); // Exit
                return; // Don't care anymore
            }

            case HandlerMode.None:
            default:
            {
                // Defaults
                break;
            }
        }

        try
        {
            // Set window title, icon, centering, and size
            Title = handlerTitle;
            Width = 420;
            Height = 320;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://Amethyst/Assets/Visuals/crashhandler.ico")));
        }
        catch (Exception)
        {
            // ignored
        }

        // Construct the dialog
        DialogView = new CrashDialog
        (
            handlerTitle, handlerContent, primaryButtonText,
            secondaryButtonText, primaryButtonHandler, secondaryButtonHandler,
            CrashHandlerMode is not HandlerMode.None, logFileLocation
        );

        // And push it into the main grid
        RGrid.Children.Add(DialogView);

        Show();
        Activate();
    }

    private static HandlerMode CrashHandlerMode { get; set; } = HandlerMode.None;
    private static int ProcessExitCode { get; set; }
    private static CrashDialog DialogView { get; set; }

    private async void Action_OpenCollective(object sender, RoutedEventArgs e)
    {
        await Launcher.LaunchUriAsync(new Uri("https://opencollective.com/k2vr/"));
    }

    private void Action_ResetConfig(object sender, RoutedEventArgs e)
    {
        try
        {
            File.Delete(Interfacing.GetAppDataFilePath("AmethystSettings.json"));
        }
        catch (Exception)
        {
            //ignored
        }
    }

    private async void Action_VRDocs(object sender, RoutedEventArgs e)
    {
        await Launcher.LaunchUriAsync(new Uri($"https://docs.k2vr.tech/{Interfacing.DocsLanguageCode}/"));
    }

    private async void Action_DeviceDocs(object sender, RoutedEventArgs e)
    {
        await Launcher.LaunchUriAsync(new Uri($"https://docs.k2vr.tech/{Interfacing.DocsLanguageCode}/"));
    }

    private async void Action_Discord(object sender, RoutedEventArgs e)
    {
        await Launcher.LaunchUriAsync(new Uri("https://discord.gg/YBQCRDG"));
    }

    private void Action_ForceQuit(object sender, RoutedEventArgs e)
    {
        foreach (var process in Process.GetProcessesByName("Amethyst"))
            process.Kill();
    }

    private void Action_Close(object sender, RoutedEventArgs e)
    {
        Close(); // Prior
        Environment.Exit(0);
    }

    private void ProcessEnded(object sender, EventArgs e)
    {
        var process = sender as Process;
        if (process != null) ProcessExitCode = process.ExitCode;
    }
}
