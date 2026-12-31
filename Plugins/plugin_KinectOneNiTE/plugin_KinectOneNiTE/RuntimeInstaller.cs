using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Amethyst.Contract;
using Avalonia.Controls;
using Avalonia.Media;

namespace plugin_KinectOneNiTE;

internal class SetupData : ICoreSetupData
{
    public object PluginIcon => new PathIcon
    {
        Data = Geometry.Parse(
            "M45.26,18.3V15.93H69.51V1.1H0V16H24.25v2.37H0v5.25H69.51V18.3ZM9.36,13.19A4.63,4.63,0,0,1,4.65,8.45a4.61,4.61,0,0,1,4.6-4.67,4.71,4.71,0,1,1,.11,9.41Z")
    };

    public string GroupName => "kinect";
    public Type PluginType => typeof(ITrackingDevice);
    public IDeviceVariantMetadata Variant => new KinectOneNiTeVariantMetadata();
}

internal sealed class KinectOneNiTeVariantMetadata : IDeviceVariantMetadata
{
    public string DeviceFamilyId => "k2vr.kinectone";
    public string DeviceFamilyName => "Xbox One Kinect";
    public string VariantId => "nite";
    public string VariantName => "OpenNI2 / NiTE2";
    public string VariantSummary => "Choose this on Linux, or on Windows if you want to use your Xbox One Kinect without Microsoft's SDK.";
    public IReadOnlyList<string> VariantTags => ["Windows", "Linux", "OpenNI2 / NiTE2"];
    public int VariantPriority => OperatingSystem.IsLinux() ? 100 : 50;
    public string ExclusiveHardwareFamily => "usb.kinectone";
}

internal class UdevInstaller : IDependencyInstaller
{
    public IDependencyInstaller.ILocalizationHost Host { get; set; }

    public List<IDependency> Dependencies => OperatingSystem.IsLinux()
        ? [new KinectOneUdevRules { Host = Host }]
        : [];

    public List<IFix> Fixes => [];
}

internal class KinectOneUdevRules : IDependency
{
    private const string RulesFileName = "90-kinect2.rules";
    private const string TargetRulesPath = "/etc/udev/rules.d/" + RulesFileName;

    public IDependencyInstaller.ILocalizationHost Host { get; set; }
    public string Name => "Kinect One (v2) USB udev rules";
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
