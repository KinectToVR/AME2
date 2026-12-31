using Amethyst.Contract;
using FluentIcons.Avalonia;
using FluentIcons.Common;

namespace plugin_Sample;

// On-boarding setup data of the sample device plugin: the icon shown during
// the first-run setup, the radio-button group it belongs to, and which
// plugin type this assembly exports. The host instantiates this class via
// the "CoreSetupData" export metadata, without composing MEF parts - keep it
// free of any external dependencies.
internal class DeviceSetupData : ICoreSetupData
{
    public object PluginIcon => new SymbolIcon { Symbol = Symbol.Bug };
    public string GroupName => string.Empty;
    public Type PluginType => typeof(ITrackingDevice);
    public SetupInfoDialogData InfoDialog => new(
        "SetupDeviceTitle",
        "SetupDeviceBody",
        ["SetupDeviceJoints", "SetupDeviceMotion", "SetupDeviceFlip"],
        "SetupDebugOnly");
}

// On-boarding setup data of the sample service plugin
internal class ServiceSetupData : ICoreSetupData
{
    public object PluginIcon => new SymbolIcon { Symbol = Symbol.DeveloperBoard };
    public string GroupName => string.Empty;
    public Type PluginType => typeof(IServiceEndpoint);
    public SetupInfoDialogData InfoDialog => new(
        "SetupServiceTitle",
        "SetupServiceBody",
        ["SetupServiceReferences", "SetupServiceStorage", "SetupServiceInput"],
        "SetupDebugOnly");
}

/// <summary>
///     Simulated dependency installer for Sample Device: previews the Kinect SDK
///     EULA gate and multi-stage installation progress animation without touching
///     files, drivers, or the registry.
/// </summary>
internal sealed class SampleDeviceSetupInstaller : IDependencyInstaller
{
    internal static TimeSpan StepDelay { get; set; } = TimeSpan.FromMilliseconds(550);

    private readonly SampleKinectSdkDependency _sdkDependency = new();

    public IDependencyInstaller.ILocalizationHost Host { get; set; }

    public List<IDependency> Dependencies => [_sdkDependency];

    public List<IFix> Fixes => [];

    private sealed class SampleKinectSdkDependency : IDependency
    {
        private bool _installed;

        public string Name => "Kinect for Xbox 360 SDK (Preview)";
        public bool IsMandatory => true;
        public bool IsInstalled => _installed;

        public string InstallerEula =>
            """
            ### Kinect for Windows SDK v1.8 (Simulated Preview)

            > **Preview only:** Accepting this notice runs a simulated installation animation to preview how the Kinect SDK setup flow looks. No files, drivers, or system settings will be modified.

            **What the real Kinect SDK setup does:**

            1. Installs Microsoft Kinect for Windows Drivers (v1.8).
            2. Installs Microsoft Kinect for Windows Runtime (v1.8).
            3. Installs Microsoft Kinect for Windows SDK (v1.8).

            Click **I accept** to watch the simulated installation progress.
            """;

        public async Task<bool> Install(IProgress<InstallationProgress> progress, CancellationToken cancellationToken)
        {
            (float Progress, string Stage)[] stages =
            [
                (0.12f, "Preparing Kinect SDK v1.8 packages (preview)..."),
                (0.38f, "Installing KinectDrivers-v1.8-x64.WHQL.msi (preview)..."),
                (0.66f, "Installing KinectRuntime-v1.8-x64.msi (preview)..."),
                (0.90f, "Installing KinectSDK-v1.8-x64.msi (preview)..."),
                (1.00f, "Kinect SDK setup complete (preview)")
            ];

            foreach (var (value, stage) in stages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new InstallationProgress
                {
                    OverallProgress = value,
                    IsIndeterminate = false,
                    StageTitle = stage
                });

                if (StepDelay > TimeSpan.Zero)
                    await Task.Delay(StepDelay, cancellationToken);
            }

            _installed = true;
            return true;
        }
    }
}

/// <summary>
///     Simulated dependency installer for Sample Service: previews the SteamVR
///     driver registration animation without modifying SteamVR or any files.
/// </summary>
internal sealed class SampleServiceSetupInstaller : IDependencyInstaller
{
    internal static TimeSpan StepDelay { get; set; } = TimeSpan.FromMilliseconds(450);

    private readonly SampleOpenVrDriverDependency _driverDependency = new();

    public IDependencyInstaller.ILocalizationHost Host { get; set; }

    public List<IDependency> Dependencies => [_driverDependency];

    public List<IFix> Fixes => [];

    private sealed class SampleOpenVrDriverDependency : IDependency
    {
        private bool _installed;

        public string Name => "SteamVR Driver Registration (Preview)";
        public bool IsMandatory => true;
        public bool IsInstalled => _installed;
        public string InstallerEula =>
            """
            ### SteamVR Driver Registration (Simulated Preview)

            > **Preview only:** Accepting this notice runs a simulated SteamVR driver registration animation. No SteamVR files or settings will be modified.

            **What the real SteamVR setup does:**

            1. Checks your SteamVR installation and configuration paths.
            2. Copies the Amethyst SteamVR driver files to Amethyst's data folder.
            3. Registers the driver in SteamVR so full-body trackers and overrides work automatically.

            Click **I accept** to watch the simulated registration progress.
            """;

        public async Task<bool> Install(IProgress<InstallationProgress> progress, CancellationToken cancellationToken)
        {
            (float Progress, string Stage)[] stages =
            [
                (0.15f, "Checking SteamVR installation (preview)..."),
                (0.40f, "Copying Amethyst driver files (preview)..."),
                (0.68f, "Registering Amethyst driver in SteamVR (preview)..."),
                (0.90f, "Verifying driver registration (preview)..."),
                (1.00f, "You're good to go! (preview)")
            ];

            foreach (var (value, stage) in stages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new InstallationProgress
                {
                    OverallProgress = value,
                    IsIndeterminate = false,
                    StageTitle = stage
                });

                if (StepDelay > TimeSpan.Zero)
                    await Task.Delay(StepDelay, cancellationToken);
            }

            _installed = true;
            return true;
        }
    }
}
