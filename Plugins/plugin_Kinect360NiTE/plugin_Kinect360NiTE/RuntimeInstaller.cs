using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Amethyst.Contract;
using Avalonia.Controls;
using Avalonia.Media;

namespace plugin_Kinect360NiTE;

internal class SetupData : ICoreSetupData
{
    public object PluginIcon
    {
        get => new PathIcon
        {
            Data = Geometry.Parse(
                "M55.75,3.68a2.27,2.27,0,0,0-2.42-2.4c-8.5.05-17,0-25.5,0H2.38c-.22,0-.44,0-.66,0A1.84,1.84,0,0,0,0,3.12c0,2.4,0,4.81,0,7.21a2.06,2.06,0,0,0,.44,1.12,1.9,1.9,0,0,0,1.66.67H23.76c1.48,0,1.46,0,1.47,1.46,0,.38-.09.54-.52.61-2.79.46-5.57,1-8.35,1.43-.35.06-.47.21-.45.56,0,.64,0,1.28,0,1.92,0,.88.35,1.22,1.25,1.23H38.45c.9,0,1.24-.34,1.25-1.23,0-.64,0-1.28,0-1.92,0-.35-.1-.5-.45-.56L31.68,14.3c-1.28-.22-1.26-.22-1.3-1.51,0-.53.12-.7.68-.69,7.46,0,14.92,0,22.37,0a2.07,2.07,0,0,0,2.3-2.3C55.73,7.77,55.67,5.72,55.75,3.68ZM18.77,9a2.3,2.3,0,1,1,2.3-2.27A2.31,2.31,0,0,1,18.77,9ZM29.66,9a2.3,2.3,0,1,1,2.28-2.3A2.32,2.32,0,0,1,29.66,9ZM37.4,9a2.26,2.26,0,0,1-2.32-2.3,2.25,2.25,0,0,1,2.27-2.29,2.32,2.32,0,0,1,2.34,2.31A2.29,2.29,0,0,1,37.4,9Z")
        };
    }

    public string GroupName => "kinect";
    public Type PluginType => typeof(ITrackingDevice);
    public IDeviceVariantMetadata Variant => new Kinect360NiTeVariantMetadata();
}

internal sealed class Kinect360NiTeVariantMetadata : IDeviceVariantMetadata
{
    public string DeviceFamilyId => "k2vr.kinect360";
    public string DeviceFamilyName => "Xbox 360 Kinect";
    public string VariantId => "nite";
    public string VariantName => "OpenNI2 / NiTE2";
    public string VariantSummary => "Choose this on Linux, or on Windows if you prefer the OpenNI/NiTE tracking backend over Microsoft's SDK.";
    public IReadOnlyList<string> VariantTags => ["Windows", "Linux", "OpenNI2 / NiTE2"];
    public int VariantPriority => OperatingSystem.IsLinux() ? 100 : 50;
    public string ExclusiveHardwareFamily => "usb.kinect360";
}

internal class UdevInstaller : IDependencyInstaller
{
    public IDependencyInstaller.ILocalizationHost Host { get; set; }

    public List<IDependency> Dependencies => OperatingSystem.IsLinux()
        ? [new Kinect360UdevRules { Host = Host }]
        : [];

    public List<IFix> Fixes => [];
}

internal class Kinect360UdevRules : IDependency
{
    private const string RulesFileName = "51-kinect.rules";
    private const string TargetRulesPath = "/etc/udev/rules.d/" + RulesFileName;

    public IDependencyInstaller.ILocalizationHost Host { get; set; }
    public string Name => "Kinect 360 USB udev rules";
    public bool IsMandatory => true;
    public bool IsInstalled => !OperatingSystem.IsLinux() || File.Exists(TargetRulesPath);
    public string InstallerEula => string.Empty;

    public async Task<bool> Install(IProgress<InstallationProgress> progress, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux()) return true;

        var pluginDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? AppContext.BaseDirectory;
        var sourcePath = Path.Combine(pluginDir, RulesFileName);
        if (!File.Exists(sourcePath))
            sourcePath = Path.Combine(pluginDir, "Assets", "Runtime", RulesFileName);

        if (!File.Exists(sourcePath))
        {
            Host?.Log($"Missing udev rules file: {sourcePath}", LogSeverity.Error);
            progress.Report(new InstallationProgress { IsIndeterminate = true, StageTitle = $"Missing {RulesFileName}" });
            return false;
        }

        if (Host is null)
        {
            progress.Report(new InstallationProgress { IsIndeterminate = true, StageTitle = "Elevation host unavailable." });
            return false;
        }

        try
        {
            progress.Report(new InstallationProgress
            {
                IsIndeterminate = true,
                StageTitle = $"Installing {RulesFileName}..."
            });

            var fullSourcePath = Path.GetFullPath(sourcePath);
            var request = new ElevatedCommandRequest(
            [
                new ElevatedCommandStep(
                    Executable: "install",
                    Args: ["-m", "644", fullSourcePath, TargetRulesPath],
                    AbsoluteTargetPaths: [TargetRulesPath]),
                new ElevatedCommandStep(
                    Executable: "udevadm",
                    Args: ["control", "--reload-rules"]),
                new ElevatedCommandStep(
                    Executable: "udevadm",
                    Args: ["trigger", "--subsystem-match=usb", "--attr-match=idVendor=045e"])
            ]);

            var logProgress = new Progress<string>(line =>
            {
                if (!string.IsNullOrWhiteSpace(line))
                    Host.Log($"[udev] {line}");
            });

            var result = await Host.RunElevatedAsync(request, logProgress, cancellationToken);
            if (!result.Succeeded)
            {
                var detail = !string.IsNullOrWhiteSpace(result.FallbackShellCommand)
                    ? $"Manual command: {result.FallbackShellCommand}"
                    : result.ErrorMessage ?? $"Exit code {result.ExitCode}";
                Host.Log($"Failed to install {RulesFileName} (exit {result.ExitCode}): {detail}", LogSeverity.Error);
                progress.Report(new InstallationProgress
                {
                    IsIndeterminate = true,
                    StageTitle = $"Failed to install {RulesFileName}: {detail}"
                });
                return false;
            }

            return File.Exists(TargetRulesPath);
        }
        catch (Exception ex)
        {
            Host?.Log(ex);
            return false;
        }
    }
}
