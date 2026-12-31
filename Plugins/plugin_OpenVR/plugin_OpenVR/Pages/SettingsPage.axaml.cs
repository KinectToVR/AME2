using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Amethyst.Contract;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using plugin_OpenVR.Utils;
using Valve.VR;

namespace plugin_OpenVR.Pages;

public sealed partial class SettingsPage : UserControl, INotifyPropertyChanged
{
    public SettingsPage()
    {
        InitializeComponent();
    }

    public IAmethystHost Host { get; set; }
    public SteamVR DataParent { get; set; }
    private ActionsManager Manager { get; set; }

    public bool PageLoaded { get; set; }

    public bool IsStandableSupportEnabled
    {
        get => Host?.PluginSettings.GetSetting("StandableSupport", false) ?? false;
        set
        {
            if (Host?.PluginSettings is null || !PageLoaded) return;
            Host?.PluginSettings.SetSetting("StandableSupport", value);

            if (DataParent is null) return;
            DataParent.IsStandableSupportEnabled = value;
        }
    }

    public void RefreshNullDriverMenuVisibility()
    {
        void Update()
        {
            if (EnableNullDriverButton is null || DisableNullDriverButton is null || DataParent is null)
                return;

            bool nullActive = DataParent.IsNullHmdActive;
            DisableNullDriverButton.IsVisible = nullActive;
            // Enable Null Driver is shown ONLY when SteamVR failed with missing-headset error and null isn't already enabled
            EnableNullDriverButton.IsVisible = !nullActive && DataParent.IsMissingHmdError;
        }

        if (Dispatcher.UIThread.CheckAccess())
            Update();
        else
            Dispatcher.UIThread.Post(Update);
    }

    private void ReRegisterDropdownFlyout_OnOpening(object sender, EventArgs e)
    {
        RefreshNullDriverMenuVisibility();
    }

    private async void EnableNullDriverButton_OnClick(object sender, RoutedEventArgs e)
    {
        ReRegisterButton?.Flyout?.Hide();
        Host?.PlayAppSound(SoundType.Invoke);

        if (DataParent is null) return;

        bool confirmed = await ConfirmationFlyout.HandleButtonConfirmationFlyout(
            ReRegisterButton,
            Host,
            Host?.RequestLocalizedString("/SettingsPage/NullDriver/Enable/Content"),
            Host?.RequestLocalizedString("/SettingsPage/NullDriver/Enable/PrimaryButton"),
            Host?.RequestLocalizedString("/SettingsPage/NullDriver/Enable/SecondaryButton"));

        if (!confirmed) return;

        if (DataParent.EnableNullDriverWithBackup())
        {
            RefreshNullDriverMenuVisibility();
            await ConfirmationFlyout.HandleButtonConfirmationFlyout(
                ReRegisterButton, Host,
                Host?.RequestLocalizedString("/CrashHandler/ReRegister/Finished"), "", "");
        }
    }

    private async void DisableNullDriverButton_OnClick(object sender, RoutedEventArgs e)
    {
        ReRegisterButton?.Flyout?.Hide();
        Host?.PlayAppSound(SoundType.Invoke);

        if (DataParent is null) return;

        bool confirmed = await ConfirmationFlyout.HandleButtonConfirmationFlyout(
            ReRegisterButton,
            Host,
            Host?.RequestLocalizedString("/SettingsPage/NullDriver/Disable/Content"),
            Host?.RequestLocalizedString("/SettingsPage/NullDriver/Disable/PrimaryButton"),
            Host?.RequestLocalizedString("/SettingsPage/NullDriver/Disable/SecondaryButton"));

        if (!confirmed) return;

        if (DataParent.DisableNullDriverAndRestore())
        {
            RefreshNullDriverMenuVisibility();
            await ConfirmationFlyout.HandleButtonConfirmationFlyout(
                ReRegisterButton, Host,
                Host?.RequestLocalizedString("/CrashHandler/ReRegister/Finished"), "", "");
        }
    }

    private void ReManifestButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (ReManifestButton.Resources["ActionFailedFlyout"] is not Flyout actionFailedFlyout) return;
        switch (InstallVrApplicationManifest())
        {
            case -2:
            {
                actionFailedFlyout.Content = new TextBlock
                {
                    FontWeight = FontWeight.SemiBold, Text = Host.RequestLocalizedString("/SettingsPage/ReManifest/Error/NotFound")
                };

                actionFailedFlyout.ShowAt(ReManifestButton);
                break;
            }
            case -1:
            case 1:
            {
                actionFailedFlyout.Content = new TextBlock
                {
                    FontWeight = FontWeight.SemiBold, Text = Host.RequestLocalizedString("/SettingsPage/ReManifest/Error/Other")
                };

                actionFailedFlyout.ShowAt(ReManifestButton);
                break;
            }
        }

        Host?.PlayAppSound(SoundType.Invoke);
    }

    public int InstallVrApplicationManifest()
    {
        if (!SteamVR.Initialized || OpenVR.Applications is null) return 0;

        try
        {
            Directory.CreateDirectory(Path.Join(Host.PathHelper.LocalFolder.FullName, DataParent.DriverFolderName));

            new FileInfo(Path.Join(
                    Directory.GetParent(Assembly.GetExecutingAssembly().Location)!.FullName, "Amethyst.vrmanifest"))
                .CopyTo(Path.Join(Host.PathHelper.LocalFolder.FullName, DataParent.DriverFolderName, "Amethyst.vrmanifest"), true);

            var copiedIconPath = Path.Join(Host.PathHelper.LocalFolder.FullName, DataParent.DriverFolderName, "ktvr.png");
            var hostDir = !string.IsNullOrEmpty(Environment.ProcessPath)
                ? Directory.GetParent(Environment.ProcessPath)?.FullName
                : null;
            if (!string.IsNullOrEmpty(hostDir))
            {
                var icon = new FileInfo(Path.Join(hostDir, "Assets", "Visuals", "ktvr.png"));
                if (icon.Exists)
                    icon.CopyTo(copiedIconPath, true);
            }

            var copiedManifestPath =
                Path.Join(Host.PathHelper.LocalFolder.FullName, DataParent.DriverFolderName, "Amethyst.vrmanifest");

            if (string.IsNullOrEmpty(copiedManifestPath) || !File.Exists(copiedManifestPath))
            {
                ReRegisterButtonBar.Opacity = 0.0;
                Host?.Log($"Amethyst vr manifest ({copiedManifestPath}) not found!", LogSeverity.Warning);
                return -2;
            }

            if (OpenVR.Applications.IsApplicationInstalled("K2VR.Amethyst"))
            {
                Host.Log("Amethyst manifest is already installed, removing...");
                OpenVR.Applications.RemoveApplicationManifest(
                    "C:/Program Files/ModifiableWindowsApps/K2VRTeam.Amethyst.App/Plugins/plugin_OpenVR/Amethyst.vrmanifest");
                OpenVR.Applications.RemoveApplicationManifest("../../Plugins/plugin_OpenVR/Amethyst.vrmanifest");
            }

            if (File.Exists(copiedManifestPath))
            {
                var manifestJson = JsonConvert.DeserializeObject<VRManifest>(File.ReadAllText(copiedManifestPath));
                if (manifestJson?.applications?.FirstOrDefault() is null)
                {
                    Host.Log($"Amethyst vr manifest ({copiedManifestPath}) was invalid!", LogSeverity.Warning);
                    return -2;
                }

                var app = manifestJson.applications.FirstOrDefault()!;
                app.launch_type = "binary";
                if (!string.IsNullOrEmpty(Environment.ProcessPath))
                {
                    if (OperatingSystem.IsWindows())
                        app.binary_path_windows = Environment.ProcessPath;
                    else if (OperatingSystem.IsLinux())
                        app.binary_path_linux = Environment.ProcessPath;
                }

                if (!File.Exists(copiedIconPath))
                    app.image_path = null;

                File.WriteAllText(copiedManifestPath, JsonConvert.SerializeObject(manifestJson, Formatting.Indented));

                var appError = OpenVR.Applications.AddApplicationManifest(copiedManifestPath, false);
                if (appError != EVRApplicationError.None)
                {
                    Host?.Log($"Amethyst manifest not installed! Error: {appError}", LogSeverity.Warning);
                    return -1;
                }

                Host?.Log($"Amethyst manifest installed at: {copiedManifestPath}");
                return 0;
            }
        }
        catch (Exception e)
        {
            Host?.Log(e, LogSeverity.Error);
        }

        Host?.Log("Amethyst vr manifest not found!", LogSeverity.Warning);
        return -2;
    }

    public async void ReRegisterButton_OnClick(object o, RoutedEventArgs routedEventArgs)
    {
        Host?.PlayAppSound(SoundType.Invoke);

        VrHelper helper = new();
        OpenVrPaths openVrPaths;
        var resultPaths = helper.UpdateSteamPaths();

        if (!resultPaths.Exists.SteamExists)
        {
            await ConfirmationFlyout.HandleButtonConfirmationFlyout(ReRegisterButton, Host,
                Host?.RequestLocalizedString("/CrashHandler/ReRegister/SteamVRNotFound"), "", "");
            return;
        }

        try
        {
            openVrPaths = OpenVrPaths.Read();
        }
        catch (Exception)
        {
            await ConfirmationFlyout.HandleButtonConfirmationFlyout(ReRegisterButton, Host,
                Host?.RequestLocalizedString("/CrashHandler/ReRegister/OpenVRPathsError"), "", "");
            return;
        }

        ReRegisterButtonBar.Opacity = 1.0;

        // Close SteamVR if running
        if (Process.GetProcesses().FirstOrDefault(proc => proc.ProcessName is "vrserver" or "vrmonitor") != null)
        {
            if (VrHelper.IsOpenVrElevated() && !VrHelper.IsCurrentProcessElevated())
            {
                ReRegisterButtonBar.Opacity = 0.0;
                await ConfirmationFlyout.HandleButtonConfirmationFlyout(ReRegisterButton, Host,
                    Host?.RequestLocalizedString("/CrashHandler/ReRegister/Elevation"), "", "");
                return;
            }

            if (await ConfirmationFlyout.HandleButtonConfirmationFlyout(ReRegisterButton, Host,
                    Host?.RequestLocalizedString("/CrashHandler/ReRegister/KillSteamVR/Content"),
                    Host?.RequestLocalizedString("/CrashHandler/ReRegister/KillSteamVR/PrimaryButton"),
                    Host?.RequestLocalizedString("/CrashHandler/ReRegister/KillSteamVR/SecondaryButton")))
            {
                await Task.Factory.StartNew(() =>
                {
                    DataParent?.Shutdown();
                    Host.RefreshStatusInterface();
                    return helper.CloseSteamVr();
                });
            }
            else
            {
                ReRegisterButtonBar.Opacity = 0.0;
                return;
            }
        }

        // Copy packaged unified 00Amethyst driver
        var local00AmethystPath = Path.Join(Host.PathHelper.LocalFolder.FullName, "00Amethyst");
        var packagedDriverDir = new DirectoryInfo(Path.Join(Directory.GetParent(
            Assembly.GetExecutingAssembly().Location)!.FullName, "Driver", "00Amethyst"));
        if (VrHelper.IsValidUnifiedDriverDirectory(packagedDriverDir.FullName))
        {
            Directory.CreateDirectory(local00AmethystPath);
            packagedDriverDir.CopyToFolder(local00AmethystPath);
        }

        if (!VrHelper.IsValidUnifiedDriverDirectory(local00AmethystPath))
        {
            ReRegisterButtonBar.Opacity = 0.0;
            Host?.Log($"Copied driver not present or incomplete at expected path: {local00AmethystPath} (packaged: {packagedDriverDir.FullName})");
            await ConfirmationFlyout.HandleButtonConfirmationFlyout(ReRegisterButton, Host,
                Host?.RequestLocalizedString("/CrashHandler/ReRegister/DriverNotFound"), "", "");
            return;
        }

        // Clean up any K2EX instances
        var driverK2PathsList = openVrPaths.external_drivers
            .Where(d => d.Contains("KinectToVR", StringComparison.OrdinalIgnoreCase)).ToList();
        var isDriverK2Present = resultPaths.Exists.CopiedDriverExists || driverK2PathsList.Count > 0;

        if (isDriverK2Present && !await ConfirmationFlyout.HandleButtonConfirmationFlyout(ReRegisterButton, Host,
                Host?.RequestLocalizedString("/CrashHandler/ReRegister/ExistingDrivers/Content_K2EX"),
                Host?.RequestLocalizedString("/CrashHandler/ReRegister/ExistingDrivers/PrimaryButton_K2EX"),
                Host?.RequestLocalizedString("/CrashHandler/ReRegister/ExistingDrivers/SecondaryButton_K2EX")))
        {
            ReRegisterButtonBar.Opacity = 0.0;
            return;
        }

        try
        {
            if (isDriverK2Present)
            {
                if (resultPaths.Exists.CopiedDriverExists)
                    Directory.Delete(resultPaths.Path.CopiedDriverPath, true);

                if (driverK2PathsList.Count > 0)
                {
                    foreach (var p in driverK2PathsList)
                        openVrPaths.external_drivers.Remove(p);
                    openVrPaths.Write();
                }
            }
        }
        catch (Exception)
        {
            ReRegisterButtonBar.Opacity = 0.0;
            await ConfirmationFlyout.HandleButtonConfirmationFlyout(ReRegisterButton, Host,
                Host?.RequestLocalizedString("/CrashHandler/ReRegister/FatalRemoveException_K2EX"), "", "");
            return;
        }

        // Automatically clean up any legacy "Amethyst" or stale "00Amethyst" registrations and register 00Amethyst
        try
        {
            openVrPaths.RegisterUnified00Amethyst(local00AmethystPath);

            var openVrPathsCheck = OpenVrPaths.Read();
            if (!openVrPathsCheck.external_drivers.Contains(local00AmethystPath) &&
                !openVrPathsCheck.external_drivers.Contains(local00AmethystPath.ShortPath()))
            {
                ReRegisterButtonBar.Opacity = 0.0;
                await ConfirmationFlyout.HandleButtonConfirmationFlyout(ReRegisterButton, Host,
                    Host?.RequestLocalizedString("/CrashHandler/ReRegister/OpenVRPathsWriteError"), "", "");
                return;
            }
        }
        catch (Exception)
        {
            ReRegisterButtonBar.Opacity = 0.0;
            await ConfirmationFlyout.HandleButtonConfirmationFlyout(ReRegisterButton, Host,
                Host?.RequestLocalizedString("/CrashHandler/ReRegister/FatalRegisterException"), "", "");
            return;
        }

        // Enable & unblock driver_00Amethyst and remove legacy driver_Amethyst in steamvr.vrsettings
        try
        {
            var steamVrSettings = JObject.Parse(await File.ReadAllTextAsync(resultPaths.Path.VrSettingsPath));
            steamVrSettings.Remove("driver_Amethyst");
            steamVrSettings.Remove("driver_00Amethyst");
            steamVrSettings.Add("driver_00Amethyst", JObject.FromObject(
                new { enable = true, blocked_by_safe_mode = false }));

            await File.WriteAllTextAsync(resultPaths.Path.VrSettingsPath, steamVrSettings.ToString());
        }
        catch (Exception)
        {
            // Not critical
        }

        ReRegisterButtonBar.Opacity = 0.0;

        await ConfirmationFlyout.HandleButtonConfirmationFlyout(ReRegisterButton, Host,
            Host?.RequestLocalizedString("/CrashHandler/ReRegister/Finished"), "", "");
    }

    private void SettingsPage_OnLoaded(object sender, RoutedEventArgs routedEventArgs)
    {
        PageLoaded = true;

        if (StandableToggleSwitch is not null)
            StandableToggleSwitch.IsChecked = IsStandableSupportEnabled;

        RefreshNullDriverMenuVisibility();
    }

    private void ManagerButton_OnClick(object sender, RoutedEventArgs e)
    {
        Manager ??= new ActionsManager
        {
            Host = Host,
            DataParent = DataParent
        };

        Host?.ShowDialog(Manager);
    }
}
