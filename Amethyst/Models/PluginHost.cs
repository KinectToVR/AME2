using System.ComponentModel;
using System.ComponentModel.Composition;
using System.ComponentModel.Composition.Hosting;
using System.ComponentModel.Composition.Primitives;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using System.Web;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Installer.ViewModels;
using Amethyst.Schedulers;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Amethyst.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RestSharp;
using static Amethyst.Classes.Interfacing;

// ReSharper disable ExplicitCallerInfoArgument

namespace Amethyst.Models;

[method: SetsRequiredMembers]
public class PluginHost(string guid) : IAmethystHost
{
    // Cache the guid and rebuild
    // Internal plugin guid
    private string Guid { get; } = guid;

    // Settings helper : read/write plugins settings
    private PluginSettingsHelper SettingsHelper { get; } = new(guid);

    public IPathHelper PathHelper { get; } = new PluginsPathsHelper();

    // Get the plugin settings helper
    public IPluginSettings PluginSettings
    {
        get => SettingsHelper;
    }

    public IStorageProvider StorageProvider => Shared.Storage;

    // Helper to get all joints' positions from the app, which are added in Amethyst.
    // Note: if joint's off, its trackingState will be ITrackedJointState::State_NotTracked
    public List<TrackedJoint> AppJointPoses
    {
        get => AppData.Settings.Trackers.Select(x => x.GetTrackedJoint()).ToList();
    }

    // Get the HMD Yaw (exclusively)
    public double HmdOrientationYaw
    {
        get => Support.QuaternionYaw(Plugins.GetHmdPose.Orientation);
    }

    // Get the raw OpenVRs HMD pose
    public (Vector3 Position, Quaternion Orientation) HmdPose
    {
        get => Plugins.GetHmdPose;
    }

    // Check if a tracker with the specified role is enabled and active
    public bool IsTrackerEnabled(TrackerType trackerType)
    {
        return AppData.Settings.Trackers
            .Any(x => x.Role == trackerType && x.IsActive);
    }

    // Lock the main update loop while in scope with [lock (UpdateThreadLock) { }]
    public object UpdateThreadLock
    {
        get => UpdateLock;
    }

    // Get the current pose of the joint with the selected role, provided by
    // the device identified with [deviceKey] ("PluginId::Serial"). The pose
    // is read from the update loop's lock-free joint snapshot cache.
    public (Vector3 Position, Quaternion Orientation)? GetJointPose(
        string deviceKey, TrackedJointType jointType, bool calibrated = false)
    {
        // Resolve the app-side device wrapper: either by its DeviceKey,
        // or by a raw plugin GUID (mapped to its first device)
        var device = AppPlugins.GetDeviceByKeyOrGuid(deviceKey);
        if (device is null) return null;

        // Read the latest cached joint pose snapshot of this device
        if (!Interfacing.DeviceJointPoses.TryGetValue(device.DeviceKey, out var joints) ||
            !joints.TryGetValue(jointType, out var pose)) return null;

        if (!calibrated) return pose;

        // Construct the calibrated pose
        var calibration = AppData.Settings.Calibrations.GetValueOrDefault(device.DeviceKey);
        var rotation = calibration?.Rotation ?? Quaternion.Identity;
        var translation = calibration?.Translation ?? Vector3.Zero;
        var origin = calibration?.Origin ?? Vector3.Zero;

        return (Vector3.Transform(pose.Position - origin, rotation) + translation + origin,
            rotation * pose.Orientation);
    }

    // Get the current calibration transform of the device
    // identified with [deviceKey] ("PluginId::Serial")
    public bool TryGetDeviceCalibration(string deviceKey, out DeviceCalibrationTransform transform)
    {
        // Resolve the app-side device wrapper: either by its DeviceKey,
        // or by a raw plugin GUID (mapped to its first device)
        var device = AppPlugins.GetDeviceByKeyOrGuid(deviceKey);
        transform = default;

        if (device is null) return false;

        // Mark the transform as calibrated when a record is present
        var calibration = AppData.Settings.Calibrations.GetValueOrDefault(device.DeviceKey);

        transform = new DeviceCalibrationTransform
        {
            Rotation = calibration?.Rotation ?? Quaternion.Identity,
            Translation = calibration?.Translation ?? Vector3.Zero,
            Origin = calibration?.Origin ?? Vector3.Zero,
            // Flip is a per-instance record setting now
            IsFlipped = AppData.Settings.GetConfiguredDevice(device.DeviceKey)?.FlipEnabled ?? false,
            IsCalibrated = calibration is not null
        };
        return true;
    }

    // Show or update (pass null to dismiss) the plugin info bar.
    // Note: severity styling is not applied yet.
    public void SetPluginInfoBar(InfoBarData data)
    {
        Shared.Main.Context.Notices[NoticeType.Plugin].IsOpen = data is not null;
        Shared.Main.Context.Notices[NoticeType.Plugin].Title = data?.Title;
        Shared.Main.Context.Notices[NoticeType.Plugin].Message = data?.Message;
        Shared.Main.Context.Notices[NoticeType.Plugin].ActionContent = data?.ButtonLabel;
        Shared.Main.Context.Notices[NoticeType.Plugin].Action = data?.ButtonClick;
        Shared.Main.Context.Notices[NoticeType.Plugin].Closable = data?.Closable ?? false;

        Shared.Events.RefreshMainWindowEvent?.Set();
    }

    // Run the requested commands with elevated (administrator) privileges
    public Task<ElevatedCommandResult> RunElevatedAsync(ElevatedCommandRequest request,
        IProgress<string> logOutput = null, CancellationToken ct = default)
    {
        Logger.Info($"[{Guid}] Requesting an elevated command run: " +
                    string.Join("; ", request.Steps.Select(step => step.Executable)));

        // The full elevation-worker protocol: authenticated transport,
        // one privilege prompt for the whole batch, streamed stdout/stderr,
        // pkexec 'sudo ...' fallback on Linux.
        return ElevationWorker.RunElevatedAsync(request, logOutput, ct);
    }

    // Get all devices currently added/loaded into Amethyst, with their identities
    public IReadOnlyList<(DeviceIdentity Identity, ITrackingDevice Device)> GetActiveDevices()
    {
        return AppPlugins.TrackingDevicesList.Values
            .Select(device => (device.Identity, device.Device))
            .ToList();
    }

    // Log a message to Amethyst logs : handler
    public void Log(string message, LogSeverity severity = LogSeverity.Info, [CallerLineNumber] int lineNumber = 0,
        [CallerFilePath] string filePath = "", [CallerMemberName] string memberName = "")
    {
        switch (severity)
        {
            case LogSeverity.Fatal:
                Logger.Fatal($"[{Guid}] " + message, lineNumber, filePath, memberName);
                Logger.Fatal(new AggregateException($"[{Guid}] " + message));
                break;

            case LogSeverity.Error:
                Logger.Error($"[{Guid}] " + message, lineNumber, filePath, memberName);
                Logger.Fatal(new AggregateException($"[{Guid}] " + message));
                break;

            case LogSeverity.Warning:
                Logger.Warn($"[{Guid}] " + message, lineNumber, filePath, memberName);
                break;

            case LogSeverity.Info:
            default:
                Logger.Info($"[{Guid}] " + message, lineNumber, filePath, memberName);
                break;
        }
    }

    // Log a message to Amethyst logs : handler
    public void Log(object message, LogSeverity severity = LogSeverity.Info, [CallerLineNumber] int lineNumber = 0,
        [CallerFilePath] string filePath = "", [CallerMemberName] string memberName = "")
    {
        switch (severity)
        {
            case LogSeverity.Fatal:
                Logger.Fatal($"[{Guid}] " + message, lineNumber, filePath, memberName);
                break;

            case LogSeverity.Error:
                Logger.Error($"[{Guid}] " + message, lineNumber, filePath, memberName);
                break;

            case LogSeverity.Warning:
                Logger.Warn($"[{Guid}] " + message, lineNumber, filePath, memberName);
                break;

            case LogSeverity.Info:
            default:
                Logger.Info($"[{Guid}] " + message, lineNumber, filePath, memberName);
                break;
        }
    }

    // Play a custom sound from app resources
    public void PlayAppSound(SoundType sound)
    {
        AppSounds.PlayAppSound((AppSounds.AppSoundType)sound);
    }

    // Request a refresh of the status/name/etc. interface
    public void RefreshStatusInterface()
    {
        Dispatcher.UIThread.Post(() =>
        {
            Logger.Info($"{Guid} requested an interface reload, reloading now!");
            Plugins.RefreshApplicationInterface();

            // ReSharper disable once InvertIf | Check if the request was from a device
            if (AppPlugins.TrackingDevicesList.TryGetValue(Guid, out var device) && device is not null)
                device.RefreshWatchHandlers(); // Re-register joint changes handlers

            // Check if used in any way: as a configured device or the endpoint
            if (!AppData.Settings.ConfiguredDevices.Any(record =>
                    string.Equals(record.PluginId, Guid, StringComparison.OrdinalIgnoreCase)) &&
                AppPlugins.CurrentServiceEndpoint.Guid != Guid &&
                Guid is not "K2VRTEAM-AME2-APII-DVCE-TRACKINGRELAY") return;

            Logger.Info($"{Guid} is currently being used, refreshing its config!");
            var locked = Monitor.TryEnter(UpdateLock); // Try entering the lock

            AppData.Settings.CheckSettings(); // Full check
            AppData.Settings.SaveSettings(); // Save it!
            if (locked) Monitor.Exit(UpdateLock); // Try entering the lock
        });
    }

    // Get Amethyst UI language
    public string LanguageCode
    {
        get => AppData.Settings.AppLanguage;
    }

    // Get Amethyst Docs (web) language
    public string DocsLanguageCode
    {
        get => Interfacing.DocsLanguageCode;
    }

    public bool IsDarkMode
    {
        get => Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
    }

    // Request a string from AME resources, empty for no match
    // Warning: The primarily searched resource is the device-provided one!
    public string RequestLocalizedString(string key)
    {
        return Plugins.RequestLocalizedString(key, Guid);
    }

    // Request a folder to be set as device's AME resources,
    // you can access these resources with the lower function later (after onLoad)
    // Warning: Resources are containerized and can't be accessed in-between devices!
    // Warning: The default root is "[device_folder_path]/resources/Strings"!
    public bool SetLocalizationResourcesRoot(string path)
    {
        return Plugins.SetLocalizationResourcesRoot(path, Guid);
    }

    // Show a Windows toast notification
    public void DisplayToast((string Title, string Text) message)
    {
        ShowToast(message.Title, message.Text);
    }

    // Request an application exit, non-fatal by default
    // Mark fatal as true to show the crash handler with your message
    public void RequestExit(string message, bool fatal = false)
    {
        Logger.Info($"Exit (fatal: {fatal}) requested by {Guid} with message \"{message}\"!");
        Dispatcher.UIThread.Post(async () =>
        {
            // Launch the crash handler if fatal
            if (fatal) await $"amethyst-app:crash-message#{HttpUtility.UrlEncode(message)}".Launch();

            // Handle all the exit actions (if needed)
            if (!IsExitHandled) await HandleAppExit(1000);

            // Finally exit with code 0
            Environment.Exit(0);
        });
    }

    // Process a key input action called from a single joint
    // The handler will check whether the action is used anywhere,
    // and trigger the linked output action if applicable
    public void ReceiveKeyInput(IKeyInputAction action, object data)
    {
        try
        {
            // Invoke all linked input actions
            AppData.Settings.Trackers
                .SelectMany(x => x.InputActionsMap.Where(y => y.Value?.Guid == action.Guid)
                    .Select(y => (Tracker: x.Role, Action: y.Key.LinkedAction))).ToList()
                .ForEach(x => AppPlugins.CurrentServiceEndpoint.ProcessKeyInput(x.Action, data, x.Tracker));

            // Update testing input if available
            if (InputActionBindingEntry.TreeCurrentAction is not null &&
                InputActionBindingEntry.TreeCurrentAction.Device == Guid &&
                InputActionBindingEntry.TreeCurrentAction.Guid == action.Guid)
                InputActionBindingEntry.TreeCurrentAction.TestValue = data?.ToString();
        }
        catch (Exception e)
        {
            Logger.Warn(e);
        }
    }

    // Check whether a KeyInputAction is used for anything
    // Devices may use this to skip updating unused actions
    public bool CheckInputActionIsUsed(IKeyInputAction action)
    {
        return AppData.Settings.Trackers
            .Any(x => x.InputActionsMap.Any(y => y.Value?.Guid == action.Guid));
    }

    // INTERNAL: Available only via reflection, not defined in the Host interface
    // Return all devices added from plugins, INCLUDING forwarded ones
    public Dictionary<string, ITrackingDevice> TrackingDevices
    {
        get => AppPlugins.TrackingDevicesList.ToDictionary(pair => pair.Key, pair => pair.Value.Device);
    }

    // INTERNAL: Available only via reflection, not defined in the Host interface
    // Return the device's name, based on its GUID string
    public string GetDeviceName(string deviceGuid)
    {
        return AppPlugins.TrackingDevicesList.Values.FirstOrDefault(x => x.Guid == deviceGuid, null)?.Name;
    }

    // INTERNAL: Available only via reflection, not defined in the Host interface
    public void ShowDialog(Control content)
    {
        Dispatcher.UIThread.Post(() => new LargeDialog() { Child = content }.Show());
    }

    // INTERNAL: Available only via reflection, not defined in the Host interface
    public List<TrackedJointType> GetEnabledJoints()
    {
        try
        {
            var roles = new List<TrackedJointType>();

            foreach (var tracker in AppData.Settings.Trackers.Where(x => x.IsActive))
            {
                // Explicit sources: each channel enables its joint on its device
                if (tracker.PositionSource is { } position &&
                    AppPlugins.GetDeviceByKeyOrGuid(position.DeviceKey)?.Guid == Guid)
                    roles.Add(position.JointRole);

                if (tracker.OrientationSource is { } orientation &&
                    AppPlugins.GetDeviceByKeyOrGuid(orientation.DeviceKey)?.Guid == Guid)
                    roles.Add(orientation.JointRole);

                // Channels without an explicit source use the first active
                // device's (the automatic binding source's) role-mapped joint
                if (AppPlugins.PrimaryDevice.Guid == Guid &&
                    (tracker.PositionSource is null || tracker.OrientationSource is null) &&
                    TypeUtils.TrackerTypeJointDictionary.TryGetValue(
                        tracker.Role, out var mapped) &&
                    mapped != TrackedJointType.JointManual)
                    roles.Add(mapped);
            }

            return roles.Distinct().ToList();
        }
        catch (Exception)
        {
            return
            [
                TrackedJointType.JointHead,
                TrackedJointType.JointSpineWaist,
                TrackedJointType.JointFootLeft,
                TrackedJointType.JointFootRight,
                TrackedJointType.JointKneeLeft,
                TrackedJointType.JointKneeRight,
                TrackedJointType.JointElbowLeft,
                TrackedJointType.JointElbowRight
            ];
        }
    }

    public string Eval(string code)
    {
        // Play a recording
        if (code.ToLowerInvariant().StartsWith("play "))
        {
            var name = code["play ".Length..].Trim();
            Logger.Info($"Trying to play \"{name}\"...");

            try
            {
                var recording = Interfacing.ReplayManager.Recordings
                    .FirstOrDefault(x => x.Name == name || x.FolderName == name);

                if (recording is null) return $"Not found: {name}";

                _ = Task.Run(async () => await Interfacing.ReplayManager.Play(recording));
                return $"Started playback of: {name}";
            }
            catch (Exception ex)
            {
                return $"Evaluation error: '{ex}'";
            }
        }

        // Stop playback
        if (code is "stop")
        {
            if (!Interfacing.ReplayManager.IsPlaying)
                return "No recording to stop playback of";

            Interfacing.ReplayManager.Cancel();
            return $"Stopped playback of {Interfacing.ReplayManager.RecordingName}";
        }

        // Evaluate code using CSharpScript
        Logger.Info($"Trying to evaluate expression \"{code.Trim()}\"...");
        return CSharpScript.EvaluateAsync(code.Trim(), ScriptOptions.Default.WithImports("Amethyst.Classes")
            .WithReferences(typeof(Interfacing).Assembly).AddImports("System.Linq")).GetAwaiter().GetResult().ToString();
    }
}

[method: SetsRequiredMembers]
public class CoreHost(string guid) : IDependencyInstaller.ILocalizationHost
{
    // Cache the guid and rebuild
    // Internal plugin guid
    private string Guid { get; } = guid;

    public IStorageProvider StorageProvider => Shared.Storage;

    // Log a message to Amethyst logs : handler
    public void Log(string message, LogSeverity severity = LogSeverity.Info, [CallerLineNumber] int lineNumber = 0,
        [CallerFilePath] string filePath = "", [CallerMemberName] string memberName = "")
    {
        switch (severity)
        {
            case LogSeverity.Fatal:
                Logger.Fatal($"[{Guid}] " + message, lineNumber, filePath, memberName);
                Logger.Fatal(new AggregateException($"[{Guid}] " + message));
                break;

            case LogSeverity.Error:
                Logger.Error($"[{Guid}] " + message, lineNumber, filePath, memberName);
                Logger.Fatal(new AggregateException($"[{Guid}] " + message));
                break;

            case LogSeverity.Warning:
                Logger.Warn($"[{Guid}] " + message, lineNumber, filePath, memberName);
                break;

            case LogSeverity.Info:
            default:
                Logger.Info($"[{Guid}] " + message, lineNumber, filePath, memberName);
                break;
        }
    }

    // Log a message to Amethyst logs : handler
    public void Log(object message, LogSeverity severity = LogSeverity.Info, [CallerLineNumber] int lineNumber = 0,
        [CallerFilePath] string filePath = "", [CallerMemberName] string memberName = "")
    {
        switch (severity)
        {
            case LogSeverity.Fatal:
                Logger.Fatal($"[{Guid}] " + message, lineNumber, filePath, memberName);
                break;

            case LogSeverity.Error:
                Logger.Error($"[{Guid}] " + message, lineNumber, filePath, memberName);
                break;

            case LogSeverity.Warning:
                Logger.Warn($"[{Guid}] " + message, lineNumber, filePath, memberName);
                break;

            case LogSeverity.Info:
            default:
                Logger.Info($"[{Guid}] " + message, lineNumber, filePath, memberName);
                break;
        }
    }

    // Get Amethyst UI language
    public string LanguageCode
    {
        get => AppData.Settings.AppLanguage;
    }

    // Get Amethyst Docs (web) language
    public string DocsLanguageCode
    {
        get => Interfacing.DocsLanguageCode;
    }

    // Request a string from AME resources, empty for no match
    // Warning: The primarily searched resource is the device-provided one!
    public string RequestLocalizedString(string key)
    {
        return Plugins.RequestLocalizedString(key, Guid);
    }

    // Request a folder to be set as device's AME resources,
    // you can access these resources with the lower function later (after onLoad)
    // Warning: Resources are containerized and can't be accessed in-between devices!
    // Warning: The default root is "[device_folder_path]/resources/Strings"!
    public bool SetLocalizationResourcesRoot(string path)
    {
        return Plugins.SetLocalizationResourcesRoot(path, Guid);
    }

    // Run the requested commands with elevated (administrator) privileges
    public Task<ElevatedCommandResult> RunElevatedAsync(ElevatedCommandRequest request,
        IProgress<string> logOutput = null, CancellationToken ct = default)
    {
        Logger.Info($"[{Guid}] Requesting an elevated command run: " +
                    string.Join("; ", request.Steps.Select(step => step.Executable)));

        // The full elevation-worker protocol: authenticated transport,
        // one privilege prompt for the whole batch, streamed stdout/stderr,
        // pkexec 'sudo ...' fallback on Linux.
        return ElevationWorker.RunElevatedAsync(request, logOutput, ct);
    }
}

public partial class LoadAttemptedPlugin : INotifyPropertyChanged
{
    private RestClient _githubClient;
    private bool _updateEnqueued;

    private RestClient GithubClient => _githubClient ??= new RestClient(
        UpdateEndpoint ?? $"{Website?.TrimEnd('/')}/releases/download/latest/");

    public string Name { get; init; } = "[UNKNOWN]";
    public string Guid { get; init; } = "[INVALID]";
    public string Error { get; init; }

    public string Publisher { get; init; }
    public string Website { get; init; }
    public string UpdateEndpoint { get; init; }
    public string Folder { get; init; }

    public string DependencyLink { get; init; }
    public string DependencySource { get; init; }

    public IDependencyInstaller DependencyInstaller { get; init; }
    public DependencyInstallHandler InstallHandler { get; } = new();

    public (LocalisationFileJson Root, string Directory) LocalizationResourcesRoot { get; set; }

    public Uri DependencyLinkUri
    {
        get => !string.IsNullOrEmpty(DependencyLink) && Uri.TryCreate(DependencyLink, UriKind.RelativeOrAbsolute, out var uri) ? uri :
            Uri.TryCreate("https://k2vr.tech", UriKind.RelativeOrAbsolute, out var uri1) ? uri1 : null;
    }

    public Uri DependencySourceUri
    {
        get => !string.IsNullOrEmpty(DependencySource) && Uri.TryCreate(DependencySource, UriKind.RelativeOrAbsolute, out var uri) ? uri :
            Uri.TryCreate("https://k2vr.tech", UriKind.RelativeOrAbsolute, out var uri1) ? uri1 : null;
    }

    public Uri WebsiteUri
    {
        get => !string.IsNullOrEmpty(Website) && Uri.TryCreate(Website, UriKind.RelativeOrAbsolute, out var uri) ? uri :
            Uri.TryCreate("https://k2vr.tech", UriKind.RelativeOrAbsolute, out var uri1) ? uri1 : null;
    }

    public Version Version { get; init; } = new("0.0.0.0");

    public bool UpdateFound
    {
        get => UpdateData.Found && !Uninstalling;
    }

    public bool UpdateAvailable
    {
        get => UpdateFound && _updateEnqueued;
    }

    public (bool Found, string Download, Version Version, string Changelog)
        UpdateData { get; private set; } = (false, null, null, null);

    public AppPlugins.PluginType PluginType { get; init; } =
        AppPlugins.PluginType.Unknown;

    // MVVM stuff
    public AppPlugins.PluginLoadError Status { get; init; } =
        AppPlugins.PluginLoadError.Unknown;

    public bool LoadError
    {
        get => Status is not
            AppPlugins.PluginLoadError.NoError and not
            AppPlugins.PluginLoadError.LoadingSkipped;
    }

    public bool LoadSuccess
    {
        get => Status is
            AppPlugins.PluginLoadError.NoError or
            AppPlugins.PluginLoadError.LoadingSkipped;
    }

    public bool IsLoaded
    {
        get => LoadSuccess && !AppData.Settings.DisabledPluginIds.Contains(Guid);
        set
        {
            if (IsLoaded == value) return; // No changes
            if (CurrentAppState != "plugins")
            {
                OnPropertyChanged();
                return; // Sanity check
            }

            // Disable/Enable this plugin
            if (value) AppData.Settings.DisabledPluginIds.Remove(Guid);
            else AppData.Settings.DisabledPluginIds.Add(Guid);

            // Check if the change is valid : tracking provider
            if (AppPlugins.TrackingDevicesList.ContainsKey(Guid) &&
                AppData.Settings.DisabledPluginIds.Contains(Guid))
            {
                SortedSet<string> loadedDeviceSet = [];

                // Check which devices are loaded : device plugin
                if (AppPlugins.TrackingDevicesList.ContainsKey("K2VRTEAM-AME2-APII-DVCE-DVCEKINECTV1"))
                    loadedDeviceSet.Add("K2VRTEAM-AME2-APII-DVCE-DVCEKINECTV1");
                if (AppPlugins.TrackingDevicesList.ContainsKey("K2VRTEAM-AME2-APII-DVCE-DVCEKINECTV2"))
                    loadedDeviceSet.Add("K2VRTEAM-AME2-APII-DVCE-DVCEKINECTV2");
                if (AppPlugins.TrackingDevicesList.ContainsKey("K2VRTEAM-AME2-APII-DVCE-DVCEPSMOVEEX"))
                    loadedDeviceSet.Add("K2VRTEAM-AME2-APII-DVCE-DVCEPSMOVEEX");
                if (AppPlugins.TrackingDevicesList.ContainsKey("K2VRTEAM-AME2-APII-DVCE-DVCEOWOTRACK"))
                    loadedDeviceSet.Add("K2VRTEAM-AME2-APII-DVCE-DVCEOWOTRACK");

                // If we've just disabled the last loaded device, re-enable the first
                if (AppPlugins.TrackingDevicesList.Keys.All(
                        AppData.Settings.DisabledPluginIds.Contains) ||

                    // If this entry happens to be the last one of the official ones
                    (loadedDeviceSet.Contains(Guid) && loadedDeviceSet.All(
                        AppData.Settings.DisabledPluginIds.Contains)))

                    // Re-enable this device if upper conditions are met
                    AppData.Settings.DisabledPluginIds.Remove(Guid);
            }

            // Check if the change is valid : service endpoint
            else if (AppPlugins.ServiceEndpointsList.ContainsKey(Guid) &&
                     AppData.Settings.DisabledPluginIds.Contains(Guid))
            {
                SortedSet<string> loadedServiceSet = [];

                // Check which services are loaded
                if (AppPlugins.ServiceEndpointsList.ContainsKey("K2VRTEAM-AME2-APII-SNDP-SENDPTOPENVR"))
                    loadedServiceSet.Add("K2VRTEAM-AME2-APII-SNDP-SENDPTOPENVR");
                if (AppPlugins.ServiceEndpointsList.ContainsKey("K2VRTEAM-AME2-APII-SNDP-SENDPTVRCOSC"))
                    loadedServiceSet.Add("K2VRTEAM-AME2-APII-SNDP-SENDPTVRCOSC");

                // If we've just disabled the last loaded service, re-enable the first
                if (AppPlugins.ServiceEndpointsList.Keys.All(
                        AppData.Settings.DisabledPluginIds.Contains) ||

                    // If this entry happens to be the last one of the official ones
                    (loadedServiceSet.Contains(Guid) && loadedServiceSet.All(
                        AppData.Settings.DisabledPluginIds.Contains)))

                    // Re-enable this service if upper conditions are met
                    AppData.Settings.DisabledPluginIds.Remove(Guid);
            }

            // Show the reload tip on any valid changes
            // == cause the upper check would make it different
            // and it's already been assigned at the beginning
            if (CurrentAppState == "plugins" && IsLoaded == value)
            {
                Shared.Main.ReloadInfoBar.IsOpen = true;
                AppSounds.PlayAppSound(value ? AppSounds.AppSoundType.ToggleOn : AppSounds.AppSoundType.ToggleOff);
            }

            // Save settings
            AppData.Settings.SaveSettings();
            OnPropertyChanged("IsLoaded");
        }
    }

    public string ErrorText
    {
        get => LocalizedJsonString($"/DevicesPage/Devices/Manager/Labels/{Status}");
    }

    public string UpdateMessage
    {
        get => LocalizedJsonString("/DevicesPage/Devices/Manager/Labels/UpdateMessage")
            .Format(Name, (UpdateData.Version ?? Version).ToString());
    }

    public bool PublisherValid
    {
        get => !string.IsNullOrEmpty(Publisher);
    }

    public bool WebsiteValid
    {
        get => !string.IsNullOrEmpty(Website);
    }

    public bool LocationValid
    {
        get => !string.IsNullOrEmpty(Folder);
    }

    public bool GuidValid
    {
        get => !string.IsNullOrEmpty(Guid) && Guid is not "[INVALID]" and not "INVALID";
    }

    public bool ErrorValid
    {
        get => !string.IsNullOrEmpty(Error);
    }

    public bool Uninstalling { get; set; }

    public bool DependencyLinkValid
    {
        get => !string.IsNullOrEmpty(DependencyLink);
    }

    public bool DependencySourceValid
    {
        get => !string.IsNullOrEmpty(DependencySource);
    }

    public bool DependencyLinksValid
    {
        get => DependencyLinkValid && DependencySourceValid;
    }

    public bool ShowDependencyInstaller
    {
        get => (DependencyInstaller is not null && !SetupData.LimitedHide) || InstallHandler.InstallingDependencies;
    }

    public bool ShowDependencyLinks
    {
        get => !ShowDependencyInstaller && (DependencyLinkValid || DependencySourceValid);
    }

    public bool LoadErrorDepMissing
    {
        get => Status is AppPlugins.PluginLoadError.NoPluginDll or AppPlugins.PluginLoadError.NoPluginDependencyDll;
    }

    public bool CanUninstall
    {
        get => !IsExitPending && !Uninstalling &&
               LocationValid && GuidValid && !Guid.IsProtectedGuid();
    }

    public CornerRadius ExpanderThickness
    {
        get => LoadError ? new CornerRadius(4, 4, 0, 0) : new CornerRadius(4);
    }

    public string DependencyAdditionalLinksText
    {
        get => DependencyLinkValid || DependencySourceValid ? LocalizedJsonString("/SharedStrings/Plugins/Dep/Contents/AdditionalLinks") : string.Empty;
    }

    public string DependencyDocsLinkText
    {
        get => DependencyLinkValid ? LocalizedJsonString("/SharedStrings/Plugins/Dep/Contents/PluginDocs") : string.Empty;
    }

    public string DependencySeparatorText
    {
        get => DependencyLinksValid ? LocalizedJsonString("/SharedStrings/Plugins/Dep/Contents/Separator") : string.Empty;
    }

    public string DependencyDownloadLinkText
    {
        get => DependencySourceValid ? LocalizedJsonString("/SharedStrings/Plugins/Dep/Contents/Download") : string.Empty;
    }

    public event PropertyChangedEventHandler PropertyChanged;

    public async Task CheckUpdates()
    {
        try
        {
            // Fetch manifest details and content
            var manifestResponse = await GithubClient.GetAsync(
                new RestRequest("manifest.json"));

            if (!manifestResponse.IsSuccessStatusCode || manifestResponse.Content is null)
                throw new Exception(manifestResponse.ErrorMessage);

            var manifestResult = manifestResponse.Content.TryParseJson(out var manifest);
            if (!manifestResult || manifest is null)
                throw new Exception("The manifest was invalid!");

            // Parse the received manifest (supports both AME2 artifacts[] and legacy flat schema)
            var currentPlatform = OperatingSystem.IsWindows() ? "windows"
                : OperatingSystem.IsLinux() ? "linux"
                : OperatingSystem.IsMacOS() ? "macos" : "any";
            var artifacts = manifest["artifacts"] as JArray;
            var artifact = artifacts?.OfType<JObject>().FirstOrDefault(a =>
                               string.Equals(a["platform"]?.ToString(), currentPlatform, StringComparison.OrdinalIgnoreCase))
                           ?? artifacts?.OfType<JObject>().FirstOrDefault(a =>
                               string.Equals(a["platform"]?.ToString(), "any", StringComparison.OrdinalIgnoreCase))
                           ?? artifacts?.OfType<JObject>().FirstOrDefault();

            var versionStr = artifact?["version"]?.ToString() ?? manifest["version"]?.ToString() ?? Version.ToString();
            var downloadStr = artifact?["download"]?.ToString() ?? manifest["download_"]?.ToString();
            var changelogStr = artifact?["changelog"]?.ToString() ?? manifest["changelog"]?.ToString();

            var remoteVersion = new Version(versionStr);
            UpdateData = (Version.CompareTo(remoteVersion) < 0, downloadStr, remoteVersion, changelogStr);

            // Try downloading the update if found
            if (UpdateFound)
            {
                Logger.Info($"Trying to update {Name} to {UpdateData.Version}! Trying to download it now...");
                _updateEnqueued = await ExecuteUpdates(); // Try to execute basic updates, mark as queued if succeeded
            }

            // Show the update notice
            Dispatcher.UIThread.Post(() =>
            {
                // Also show in MainWindow
                if (UpdateAvailable)
                {
                    Shared.Main.Context.Notices[NoticeType.PluginsUpdate].IsOpen = true;
                    Shared.Events.RefreshMainWindowEvent?.Set();
                }

                // Notify about updates
                OnPropertyChanged();
            });
        }
        catch (Exception e)
        {
            Logger.Info(e);
        }
    }

    [RelayCommand]
    internal async Task ExecuteAppRestart()
    {
        Logger.Info($"[{Name}->{UpdateData.Version}] Update invoked: trying to restart the app...");
        await Interfacing.ExecuteAppRestart(); // Try restarting ame
    }

    public async Task<bool> ExecuteUpdates()
    {
        // Logic:
        // - Download the zip to where out plugin is, unpack
        // - Rename the zipped plugin to $({Folder}.Name).next.zip
        // After restart:
        // - Search for plugin zips matching $({Folder}.Name).next.zip
        // - Delete the old plugin and unpack the new one to root

        try
        {
            if (string.IsNullOrEmpty(UpdateData.Download) || !LocationValid)
            {
                Logger.Error($"[{Name}->{UpdateData.Version}] No files to download, aborting!");
                return false; // That's all
            }

            // Try downloading the plugin archive from the manifest
            Logger.Info(
                $"[{Name}->{UpdateData.Version}] Downloading the next {Name} plugin assuming it's under {UpdateData.Download}");
            try
            {
                // Create a stream reader using the received Installer Uri
                Logger.Info($"[{Name}->{UpdateData.Version}] Preparing update streams...");
                await using var stream = await GithubClient.DownloadStreamAsync(new RestRequest(UpdateData.Download));

                // Replace or create our installer file
                Logger.Info($"[{Name}->{UpdateData.Version}] Creating the plugin archive...");
                var archivePath = Path.Join(Folder, UpdateData.Download);

                // Create an output stream and push all the available data to it
                Logger.Info($"[{Name}->{UpdateData.Version}] Opening the plugin archive now...");
                await using var fsPluginArchive = File.Create(archivePath);

                Logger.Info($"[{Name}->{UpdateData.Version}] Trying to copy the download-able data...");
                await stream!.CopyToAsync(fsPluginArchive); // The runtime will do the rest for us
            }
            catch (Exception e)
            {
                Logger.Error($"[{Name}->{UpdateData.Version}] Error downloading the plugin! Message: {e.Message}");
                return false; // That's all
            }

            // Rename the downloaded zip to $({Folder}.Name).next.zip
            Logger.Info($"[{Name}->{UpdateData.Version}] Renaming the plugin zip package...");
            var updateZip = Path.Join(Folder, $"{new DirectoryInfo(Folder).Name}.next.zip");
            File.Move(Path.Join(Folder, UpdateData.Download), updateZip, true);

            // Register the update in the Amethyst task scheduler
            Logger.Info($"[{Name}->{UpdateData.Version}] Scheduling a startup update task...");
            StartupController.Controller.StartupTasks.Add(new StartupUpdateTask
            {
                Name = $"Update {Name} to version {UpdateData.Version}", Priority = true, PluginFolder = Folder, UpdatePackage = updateZip
            });

            Logger.Info($"[{Name}->{UpdateData.Version}] Looks like that's all for now...");
            return true; // That's all
        }
        catch (Exception e)
        {
            Logger.Error(e);
            return false; // That's all
        }
    }

    [RelayCommand]
    public void EnqueuePluginUninstall()
    {
        // Enqueue a delete startup action to uninstall this plugin
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        Logger.Info($"Queueing a startup delete task for {Name} from {Folder}...");
        StartupController.Controller.StartupTasks.Add(
            new StartupDeleteTask { Name = $"Delete plugin {Name} v{Version}", Data = Folder + Guid + Version, PluginFolder = Folder });

        // Show a badge that this plugin will be uninstalled
        Uninstalling = true;

        // Show the update notice
        OnPropertyChanged(); // Refresh everything
        Dispatcher.UIThread.Post(() =>
        {
            // Search for any pending plugin install task
            var uninstallsPending = StartupController.Controller.StartupTasks
                .Any(x => x.Name.StartsWith("Delete"));

            // Also show in MainWindow
            Shared.Main.PluginsUninstallInfoBar.IsOpen = uninstallsPending;
            Shared.Events.RefreshMainWindowEvent?.Set();

            // Notify about updates
            OnPropertyChanged();
        });
    }

    [RelayCommand]
    public void CancelPluginUninstall()
    {
        // Delete the uninstall startup action
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        StartupController.Controller.StartupTasks.Remove(
            StartupController.Controller.StartupTasks
                .FirstOrDefault(x => x.Data == Folder + Guid + Version));

        // Hide the uninstall badge
        Uninstalling = false;

        // Show the update notice
        OnPropertyChanged(); // Refresh everything
        Dispatcher.UIThread.Post(() =>
        {
            // Search for any pending plugin install task
            var uninstallsPending = StartupController.Controller.StartupTasks
                .Any(x => x.Name.StartsWith("Delete"));

            // Also show in MainWindow
            Shared.Main.PluginsUninstallInfoBar.IsOpen = uninstallsPending;
            Shared.Events.RefreshMainWindowEvent?.Set();

            // Notify about updates
            OnPropertyChanged();
        });
    }

    [RelayCommand]
    public async Task InstallPluginDependencies()
    {
        // Show the EULA, if provided by the installer
        foreach (var dependency in DependencyInstaller?.Dependencies
                     .Where(x => x is { IsInstalled: false, IsMandatory: true } &&
                                 !string.IsNullOrEmpty(x.InstallerEula)) ?? [])
        {
            Shared.Main.EulaHeader.Text = $"{dependency.Name} EULA";
            Shared.Main.EulaText.Markdown = dependency.InstallerEula;

            Shared.Main.EulaFlyout.ShowAt(Shared.Main.MainGrid);
            await Shared.Main.EulaFlyoutClosed.WaitAsync();

            // Validate the result and continue/exit
            if (!Shared.Main.EulaFlyoutResult) return;
        }

        try
        {
            // Install plugin dep using the installer
            await PerformDependencyInstallation();
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }
    }

    [RelayCommand]
    public void CancelDependencyInstallation()
    {
        try
        {
            InstallHandler?.TokenSource?.Cancel();
        }
        catch (Exception e)
        {
            Logger.Error(e);
        }
    }

    [RelayCommand]
    private async Task PerformDependencyInstallation()
    {
        /*
         * Logic
         * - Validate the DependencyInstaller
         * - Show the installation grid
         * - Disable all user input
         *
         * Success
         * - Show the last message, progress 100%S
         * - Change to 'success', wait 6s
         *
         * Failure
         * - Show the last message, progress 100%F
         * - Wait 6s, change to 'failure', wait 5s
         */

        /* Show the installer part */

        // Prepare a list of our dependencies
        var dependenciesToInstall = DependencyInstaller?.Dependencies
            .Where(x => x is { IsInstalled: false, IsMandatory: true }).ToList();

        // Theoretically not possible, but check anyway
        if (dependenciesToInstall is null || dependenciesToInstall.Count is 0) return;
        InstallHandler.TokenSource = new CancellationTokenSource();
        InstallHandler.DependencyName = dependenciesToInstall.First().Name;

        // Block temporarily
        InstallHandler.AllowUserInput = false;
        InstallHandler.OnPropertyChanged();
        await Task.Delay(500, InstallHandler.TokenSource.Token);

        // Show the installer grid
        InstallHandler.InstallationWorker = null;
        InstallHandler.InstallingDependencies = true;
        InstallHandler.ProgressError = false;
        InstallHandler.ProgressIndeterminate = true;
        InstallHandler.ProgressValue = 0.0;
        InstallHandler.StageName = string.Empty;
        InstallHandler.HideProgress = false;
        InstallHandler.OnPropertyChanged();

        // Unblock user input now
        await Task.Delay(500, InstallHandler.TokenSource.Token);
        InstallHandler.AllowUserInput = true;
        InstallHandler.OnPropertyChanged();

        // Loop over all dependencies and install them, give up on failures
        foreach (var dependency in dependenciesToInstall)
        {
            try
            {
                /* Setup and start the installation */

                // Prepare the progress update handler
                var progress = new Progress<InstallationProgress>();
                InstallHandler.DependencyName = dependency.Name;
                InstallHandler.OnPropertyChanged(); // The name

                progress.ProgressChanged += (_, installationProgress) =>
                    Dispatcher.UIThread.Post(() =>
                    {
                        // Update our progress here
                        InstallHandler.StageName = installationProgress.StageTitle;
                        InstallHandler.ProgressIndeterminate = installationProgress.IsIndeterminate;
                        InstallHandler.ProgressValue = installationProgress.OverallProgress * 100 ?? 0;

                        // Trigger a partial interface reload
                        InstallHandler.OnPropertyChanged();
                    });

                // Capture the installation thread
                InstallHandler.InstallationWorker = dependency.Install(progress, InstallHandler.TokenSource.Token);

                // Actually start the installation now
                var result = await InstallHandler.InstallationWorker;

                /* Parse the result and present it */

                // Show the progress indicator [and the last message if failed]
                InstallHandler.ProgressError = !result;
                InstallHandler.ProgressIndeterminate = false;
                InstallHandler.ProgressValue = 100;
                InstallHandler.HideProgress = true;

                if (result)
                {
                    InstallHandler.StageName =
                        LocalizedJsonString("/SharedStrings/Plugins/Dep/Contents/Success")
                            .Format(InstallHandler.DependencyName);
                }

                InstallHandler.OnPropertyChanged();
                await Task.Delay(6000, InstallHandler.TokenSource.Token);

                if (!result)
                {
                    InstallHandler.StageName =
                        LocalizedJsonString("/SharedStrings/Plugins/Dep/Contents/Failure")
                            .Format(InstallHandler.DependencyName);

                    InstallHandler.OnPropertyChanged();
                    await Task.Delay(5000, InstallHandler.TokenSource.Token);
                }

                // Block temporarily
                InstallHandler.AllowUserInput = false;
                InstallHandler.OnPropertyChanged();
                await Task.Delay(500, InstallHandler.TokenSource.Token);

                // Hide the installer grid
                InstallHandler.InstallingDependencies = false;
                InstallHandler.OnPropertyChanged();
                await Task.Delay(500, InstallHandler.TokenSource.Token);

                // Unblock user input now
                InstallHandler.AllowUserInput = true;
                InstallHandler.OnPropertyChanged();

                /* Show the restart notice */
                if (!result)
                {
                    InstallHandler.TokenSource.Dispose();
                    return; // Exit the whole handler
                }

                if (dependenciesToInstall.Last() == dependency)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        Shared.Main.ReloadInfoBar.IsOpen = true;
                    });
                }
            }
            catch (OperationCanceledException e)
            {
                // Show the fail information
                InstallHandler.StageName = LocalizedJsonString(
                    "/SharedStrings/Plugins/Dep/Contents/Cancelled").Format(e.Message);

                InstallHandler.ProgressError = true;
                InstallHandler.HideProgress = true;
                InstallHandler.ProgressValue = 100;

                InstallHandler.OnPropertyChanged();
                await Task.Delay(5000);

                // Hide the installer grid and 'install'
                InstallHandler.InstallingDependencies = false;
                InstallHandler.OnPropertyChanged();
                await Task.Delay(500);

                // Unblock user input now
                InstallHandler.AllowUserInput = true;
                InstallHandler.OnPropertyChanged();
            }
            catch (Exception ex)
            {
                // Show the fail information
                InstallHandler.StageName = LocalizedJsonString(
                    "/SharedStrings/Plugins/Dep/Contents/InternalException").Format(ex.Message);

                InstallHandler.ProgressError = true;
                InstallHandler.HideProgress = true;
                InstallHandler.ProgressValue = 100;

                InstallHandler.OnPropertyChanged();
                await Task.Delay(5000);

                // Hide the installer grid and 'install'
                InstallHandler.InstallingDependencies = false;
                InstallHandler.OnPropertyChanged();
                await Task.Delay(500);

                // Unblock user input now
                InstallHandler.AllowUserInput = true;
                InstallHandler.OnPropertyChanged();
            }
        }

        // Clean up after installation
        InstallHandler.TokenSource.Dispose();
    }

    public async Task InstallPluginDependency(IDependency dependency)
    {
        if (dependency is null) return;

        // Show the EULA, if provided by the installer
        if (!string.IsNullOrEmpty(dependency.InstallerEula))
        {
            Shared.Main.EulaHeader.Text = $"{dependency.Name} EULA";
            Shared.Main.EulaText.Markdown = dependency.InstallerEula;

            Shared.Main.EulaFlyout.ShowAt(Shared.Main.MainGrid);
            await Shared.Main.EulaFlyoutClosed.WaitAsync();

            // Validate the result and continue/exit
            if (!Shared.Main.EulaFlyoutResult) return;
        }

        try
        {
            /*
             * Logic
             * - Validate the DependencyInstaller
             * - Show the installation grid
             * - Disable all user input
             *
             * Success
             * - Show the last message, progress 100%S
             * - Change to 'success', wait 6s
             *
             * Failure
             * - Show the last message, progress 100%F
             * - Wait 6s, change to 'failure', wait 5s
             */

            /* Show the installer part */

            InstallHandler.TokenSource = new CancellationTokenSource();
            InstallHandler.DependencyName = dependency.Name;

            // Block temporarily
            InstallHandler.AllowUserInput = false;
            InstallHandler.OnPropertyChanged();
            await Task.Delay(500, InstallHandler.TokenSource.Token);

            // Show the installer grid
            InstallHandler.InstallationWorker = null;
            InstallHandler.InstallingDependencies = true;
            InstallHandler.ProgressError = false;
            InstallHandler.ProgressIndeterminate = true;
            InstallHandler.ProgressValue = 0.0;
            InstallHandler.StageName = string.Empty;
            InstallHandler.HideProgress = false;
            InstallHandler.OnPropertyChanged();

            // Unblock user input now
            await Task.Delay(500, InstallHandler.TokenSource.Token);
            InstallHandler.AllowUserInput = true;
            InstallHandler.OnPropertyChanged();

            try
            {
                /* Setup and start the installation */

                // Prepare the progress update handler
                var progress = new Progress<InstallationProgress>();
                InstallHandler.DependencyName = dependency.Name;
                InstallHandler.OnPropertyChanged(); // The name

                progress.ProgressChanged += (_, installationProgress) =>
                    Dispatcher.UIThread.Post(() =>
                    {
                        // Update our progress here
                        InstallHandler.StageName = installationProgress.StageTitle;
                        InstallHandler.ProgressIndeterminate = installationProgress.IsIndeterminate;
                        InstallHandler.ProgressValue = installationProgress.OverallProgress * 100 ?? 0;

                        // Trigger a partial interface reload
                        InstallHandler.OnPropertyChanged();
                    });

                // Capture the installation thread
                InstallHandler.InstallationWorker = dependency.Install(progress, InstallHandler.TokenSource.Token);

                // Actually start the installation now
                var result = await InstallHandler.InstallationWorker;

                /* Parse the result and present it */

                // Show the progress indicator [and the last message if failed]
                InstallHandler.ProgressError = !result;
                InstallHandler.ProgressIndeterminate = false;
                InstallHandler.ProgressValue = 100;
                InstallHandler.HideProgress = true;

                if (result)
                {
                    InstallHandler.StageName =
                        LocalizedJsonString("/SharedStrings/Plugins/Dep/Contents/SuccessReload")
                            .Format(InstallHandler.DependencyName);
                }

                InstallHandler.OnPropertyChanged();
                await Task.Delay(6000, InstallHandler.TokenSource.Token);

                if (!result)
                {
                    InstallHandler.StageName =
                        LocalizedJsonString("/SharedStrings/Plugins/Dep/Contents/Failure")
                            .Format(InstallHandler.DependencyName);

                    InstallHandler.OnPropertyChanged();
                    await Task.Delay(5000, InstallHandler.TokenSource.Token);
                }

                // Block temporarily
                InstallHandler.AllowUserInput = false;
                InstallHandler.OnPropertyChanged();
                await Task.Delay(500, InstallHandler.TokenSource.Token);

                // Hide the installer grid
                InstallHandler.InstallingDependencies = false;
                InstallHandler.OnPropertyChanged();
                await Task.Delay(500, InstallHandler.TokenSource.Token);

                // Unblock user input now
                InstallHandler.AllowUserInput = true;
                InstallHandler.OnPropertyChanged();

                /* Show the restart notice */
                if (!result)
                {
                    InstallHandler.TokenSource.Dispose();
                    return; // Exit the whole handler
                }

                Dispatcher.UIThread.Post(() =>
                {
                    Shared.Main.ReloadInfoBar.IsOpen = true;
                });
            }
            catch (OperationCanceledException e)
            {
                // Show the fail information
                InstallHandler.StageName = LocalizedJsonString(
                    "/SharedStrings/Plugins/Dep/Contents/Cancelled").Format(e.Message);

                InstallHandler.ProgressError = true;
                InstallHandler.HideProgress = true;
                InstallHandler.ProgressValue = 100;

                InstallHandler.OnPropertyChanged();
                await Task.Delay(5000);

                // Hide the installer grid and 'install'
                InstallHandler.InstallingDependencies = false;
                InstallHandler.OnPropertyChanged();
                await Task.Delay(500);

                // Unblock user input now
                InstallHandler.AllowUserInput = true;
                InstallHandler.OnPropertyChanged();
            }
            catch (Exception ex)
            {
                // Show the fail information
                InstallHandler.StageName = LocalizedJsonString(
                    "/SharedStrings/Plugins/Dep/Contents/InternalException").Format(ex.Message);

                InstallHandler.ProgressError = true;
                InstallHandler.HideProgress = true;
                InstallHandler.ProgressValue = 100;

                InstallHandler.OnPropertyChanged();
                await Task.Delay(5000);

                // Hide the installer grid and 'install'
                InstallHandler.InstallingDependencies = false;
                InstallHandler.OnPropertyChanged();
                await Task.Delay(500);

                // Unblock user input now
                InstallHandler.AllowUserInput = true;
                InstallHandler.OnPropertyChanged();
            }

            // Clean up after installation
            InstallHandler.TokenSource.Dispose();
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }
    }

    public async Task ApplyPluginFix(IFix dependency)
    {
        if (dependency is null) return;

        // Show the EULA, if provided by the installer
        if (!string.IsNullOrEmpty(dependency.InstallerEula))
        {
            Shared.Main.EulaHeader.Text = $"{dependency.Name} EULA";
            Shared.Main.EulaText.Markdown = dependency.InstallerEula;

            Shared.Main.EulaFlyout.ShowAt(Shared.Main.MainGrid);
            await Shared.Main.EulaFlyoutClosed.WaitAsync();

            // Validate the result and continue/exit
            if (!Shared.Main.EulaFlyoutResult) return;
        }

        try
        {
            /*
             * Logic
             * - Validate the DependencyInstaller
             * - Show the installation grid
             * - Disable all user input
             *
             * Success
             * - Show the last message, progress 100%S
             * - Change to 'success', wait 6s
             *
             * Failure
             * - Show the last message, progress 100%F
             * - Wait 6s, change to 'failure', wait 5s
             */

            /* Show the installer part */

            InstallHandler.TokenSource = new CancellationTokenSource();
            InstallHandler.DependencyName = dependency.Name;

            // Block temporarily
            InstallHandler.AllowUserInput = false;
            InstallHandler.OnPropertyChanged();
            await Task.Delay(500, InstallHandler.TokenSource.Token);

            // Show the installer grid
            InstallHandler.InstallationWorker = null;
            InstallHandler.InstallingDependencies = true;
            InstallHandler.ProgressError = false;
            InstallHandler.ProgressIndeterminate = true;
            InstallHandler.ProgressValue = 0.0;
            InstallHandler.HideProgress = false;

            InstallHandler.StageName = LocalizedJsonString(
                "/SharedStrings/Plugins/Fix/Contents/FixingPlaceholder").Format(dependency.Name);

            InstallHandler.OnPropertyChanged();

            // Unblock user input now
            await Task.Delay(500, InstallHandler.TokenSource.Token);
            InstallHandler.AllowUserInput = true;
            InstallHandler.OnPropertyChanged();

            try
            {
                /* Setup and start the installation */

                // Prepare the progress update handler
                var progress = new Progress<InstallationProgress>();
                InstallHandler.DependencyName = dependency.Name;
                InstallHandler.OnPropertyChanged(); // The name

                progress.ProgressChanged += (_, installationProgress) =>
                    Dispatcher.UIThread.Post(() =>
                    {
                        // Update our progress here
                        InstallHandler.StageName = installationProgress.StageTitle;
                        InstallHandler.ProgressIndeterminate = installationProgress.IsIndeterminate;
                        InstallHandler.ProgressValue = installationProgress.OverallProgress * 100 ?? 0;

                        // Trigger a partial interface reload
                        InstallHandler.OnPropertyChanged();
                    });

                // Capture the installation thread
                InstallHandler.InstallationWorker = dependency.Apply(progress, InstallHandler.TokenSource.Token);

                // Actually start the installation now
                var result = await InstallHandler.InstallationWorker;

                /* Parse the result and present it */

                // Show the progress indicator [and the last message if failed]
                InstallHandler.ProgressError = !result;
                InstallHandler.ProgressIndeterminate = false;
                InstallHandler.ProgressValue = 100;
                InstallHandler.HideProgress = true;

                if (result)
                {
                    InstallHandler.StageName =
                        LocalizedJsonString("/Installer/Fix/Contents/Success")
                            .Format(InstallHandler.DependencyName);
                }

                InstallHandler.OnPropertyChanged();
                await Task.Delay(6000, InstallHandler.TokenSource.Token);

                if (!result)
                {
                    InstallHandler.StageName =
                        LocalizedJsonString("/SharedStrings/Plugins/Fix/Contents/Failure")
                            .Format(InstallHandler.DependencyName);

                    InstallHandler.OnPropertyChanged();
                    await Task.Delay(5000, InstallHandler.TokenSource.Token);
                }

                // Block temporarily
                InstallHandler.AllowUserInput = false;
                InstallHandler.OnPropertyChanged();
                await Task.Delay(500, InstallHandler.TokenSource.Token);

                // Hide the installer grid
                InstallHandler.InstallingDependencies = false;
                InstallHandler.OnPropertyChanged();
                await Task.Delay(500, InstallHandler.TokenSource.Token);

                // Unblock user input now
                InstallHandler.AllowUserInput = true;
                InstallHandler.OnPropertyChanged();

                /* Show the restart notice */
                if (!result)
                {
                    InstallHandler.TokenSource.Dispose();
                    return; // Exit the whole handler
                }

                Dispatcher.UIThread.Post(() =>
                {
                    Shared.Main.ReloadInfoBar.IsOpen = true;
                });
            }
            catch (OperationCanceledException e)
            {
                // Show the fail information
                InstallHandler.StageName = LocalizedJsonString(
                    "/SharedStrings/Plugins/Dep/Contents/Cancelled").Format(e.Message);

                InstallHandler.ProgressError = true;
                InstallHandler.HideProgress = true;
                InstallHandler.ProgressValue = 100;

                InstallHandler.OnPropertyChanged();
                await Task.Delay(5000);

                // Hide the installer grid and 'install'
                InstallHandler.InstallingDependencies = false;
                InstallHandler.OnPropertyChanged();
                await Task.Delay(500);

                // Unblock user input now
                InstallHandler.AllowUserInput = true;
                InstallHandler.OnPropertyChanged();
            }
            catch (Exception ex)
            {
                // Show the fail information
                InstallHandler.StageName = LocalizedJsonString(
                    "/SharedStrings/Plugins/Fix/Contents/InternalException").Format(ex.Message);

                InstallHandler.ProgressError = true;
                InstallHandler.HideProgress = true;
                InstallHandler.ProgressValue = 100;

                InstallHandler.OnPropertyChanged();
                await Task.Delay(5000);

                // Hide the installer grid and 'install'
                InstallHandler.InstallingDependencies = false;
                InstallHandler.OnPropertyChanged();
                await Task.Delay(500);

                // Unblock user input now
                InstallHandler.AllowUserInput = true;
                InstallHandler.OnPropertyChanged();
            }

            // Clean up after installation
            InstallHandler.TokenSource.Dispose();
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }
    }

    public string TrimString(string s, int l)
    {
        return s?[..Math.Min(s.Length, l)] +
               (s?.Length > l ? "..." : "");
    }

    [RelayCommand]
    public void ShowDeviceFolder()
    {
        if (OperatingSystem.IsWindows())
        {
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"/select,\"{Folder}\"", UseShellExecute = true });
        }
        else if (OperatingSystem.IsMacOS())
        {
            Process.Start("open", $"-R \"{Folder}\"");
        }
        else if (OperatingSystem.IsLinux())
        {
            Process.Start("xdg-open", $"\"{Folder}\"");
            // or "nautilus --select" if available
        }
    }

    public double BoolToOpacity(bool value)
    {
        return value ? 1.0 : 0.0;
    }

    public string FormatResourceString(string resourceName)
    {
        return LocalizedJsonString(resourceName).Format(Name);
    }

    public void OnPropertyChanged(string propName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
    }

    [RelayCommand]
    public void PlayExpandingSound()
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
    }

    [RelayCommand]
    public void PlayCollapsingSound()
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
    }

    public class DependencyInstallHandler : INotifyPropertyChanged
    {
        private double _progressValue;
        public CancellationTokenSource TokenSource { get; set; } = new();
        public Task<bool> InstallationWorker { get; set; }

        public bool InstallingDependencies { get; set; }

        public bool DependenciesReadyToInstall
        {
            get => !InstallingDependencies;
        }

        public bool AllowUserInput { get; set; } = true;

        public bool ProgressError { get; set; }
        public bool ProgressIndeterminate { get; set; }
        public bool HideProgress { get; set; }
        public bool NoProgress { get; set; }

        public double ProgressValue
        {
            get => Math.Clamp(_progressValue, 0, 100);
            set => _progressValue = value;
        }

        public string StageName { get; set; }
        public string DependencyName { get; set; }

        public string MessageString
        {
            get => string.IsNullOrEmpty(StageName) ?
                LocalizedJsonString("/SharedStrings/Plugins/Dep/Contents/InstallingPlaceholder").Format(DependencyName) :
                StageName;
        }

        public string ProgressString
        {
            get => ProgressIndeterminate || _progressValue < 0 || HideProgress ?
                string.Empty :
                LocalizedJsonString("/SharedStrings/Plugins/Dep/Contents/ProgressPlaceholder")
                    .Format((int)ProgressValue);
        }

        public bool ShowProgressString
        {
            get => !string.IsNullOrEmpty(ProgressString);
        }

        public bool CirclePending { get; set; } = true;

        public HorizontalAlignment MessageAlignment
        {
            get => NoProgress ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public void OnPropertyChanged(string propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}

public class AppTrackerEntry
{
    public TrackerType TrackerRole { get; set; } = TrackerType.TrackerHanded;

    public string Name
    {
        get => LocalizedJsonString($"/SharedStrings/Joints/Enum/{(int)TrackerRole}");
    }

    public bool IsEnabled
    {
        get => AppData.Settings.Trackers.Any(x => x.Role == TrackerRole);
    }
}

public class InputActionEntry
{
    public InputActionEndpoint Action { get; set; }
    public bool IsEnabled { get; set; }

    public string Name
    {
        get => Action?.LinkedAction?.Name ?? "INVALID";
    }
}

public class InputActionBindingEntry : INotifyPropertyChanged
{
    private InputActionSource _treeSelectedAction;
    public InputActionEndpoint Action { get; set; }
    public InputActionSource Source { get; set; }

    public string ActionName
    {
        get => Action?.LinkedAction?.Name ?? "INVALID";
    }

    public string SourceName
    {
        get => Source?.LinkedAction?.Name ?? Source?.Name ?? LocalizedJsonString("/InputActions/Picker/Options/Disabled");
    }

    public string ActionNameFormatted
    {
        get => $"{ActionName}:";
    }

    public string ActionDescription
    {
        get => Action?.LinkedAction?.Description;
    }

    public string SourceDescription
    {
        get => Source?.LinkedAction?.Description;
    }

    public string SourceTracker
    {
        get => AppPlugins.GetDevice(Source?.Device, out var device) ?
            device.TrackedJoints.FirstOrDefault(x => x.Role == Source?.Tracker, null)?
                .Role.ToString() ?? (Source?.Tracker.ToString() ?? string.Empty) :
            Source?.Tracker.ToString() ?? string.Empty;
    }

    public string SourceDevice
    {
        get => AppPlugins.GetDevice(Source?.Device, out var device) ? device.Name : string.Empty;
    }

    public string SourcePath
    {
        get => (string.IsNullOrEmpty(SourceDevice) ? "" : $"{SourceDevice} > ") +
               (string.IsNullOrEmpty(SourceTracker) ? "" : $"{SourceTracker} > ") + SourceName;
    }

    public bool IsEnabled
    {
        get => Source is not null;
    }

    public bool IsValid
    {
        get => !IsEnabled || Source?.LinkedAction is not null;
    }

    public bool IsInvalid
    {
        get => !IsValid;
    }

    public InputActionSource TreeSelectedAction
    {
        get => _treeSelectedAction;
        set
        {
            if (Equals(value, _treeSelectedAction)) return;
            _treeSelectedAction = value;
            OnPropertyChanged();
        }
    }

    public string SelectedActionName
    {
        get => TreeSelectedAction?.Name ?? LocalizedJsonString("/InputActions/Picker/NoSelectionHeader");
    }

    public string SelectedActionDescription
    {
        get => TreeSelectedAction?.LinkedAction?.Description;
    }

    public bool SelectedActionValid
    {
        get => TreeSelectedAction is not null;
    }

    public bool SelectedActionInvalid
    {
        get => TreeSelectedAction is null;
    }

    public Visual SelectedActionImage
    {
        get => TreeSelectedAction?.LinkedAction?.Image as Visual;
    }

    public bool SelectedActionImageValid
    {
        get => TreeSelectedAction?.LinkedAction?.Image is Visual;
    }

    public bool SelectedActionImageInvalid
    {
        get => TreeSelectedAction?.LinkedAction?.Image is not Visual;
    }

    public event PropertyChangedEventHandler PropertyChanged;

    protected virtual void OnPropertyChanged(string propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    public string TestingValue
    {
        get => string.IsNullOrEmpty(TreeCurrentAction?.TestValue) ? "No data" : TreeCurrentAction.TestValue; // TODO
    }

    public static InputActionSource TreeCurrentAction { get; set; }
}

public static partial class CollectionExtensions
{
    internal static bool IsSupportedPluginCatalog(AssemblyCatalog assemblyCatalog) =>
        assemblyCatalog.Parts.Any(part => part.ExportDefinitions.Any(export =>
            export.ContractName == typeof(ITrackingDevice).FullName ||
            export.ContractName == typeof(ITrackingDeviceProvider).FullName ||
            export.ContractName == typeof(IServiceEndpoint).FullName));

    public static bool AddPlugin<T>(this ICollection<T> collection, DirectoryInfo item) where T : ComposablePartCatalog
    {
        // Give up if the plugin directory is invalid
        if (item is null) return false;

        // Test if the directory is valid
        try
        {
            // This will fail if e.g.
            // - the "directory" is an invalid junction
            // - the "directory" is an invalid symlink
            // - the "directory" is an unknown object
            item.GetFiles();
        }
        catch (Exception e)
        {
            // Add the plugin to the 'attempted' list
            AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
            {
                Name = item.FullName, Error = e.Message, Folder = item.FullName, Status = AppPlugins.PluginLoadError.NoPluginFolder
            });

            return false; // Don't do anything stupid
        }

        //try
        //{
        //    // Delete the vendor plugin contract, just in case
        //    item.GetFiles("Amethyst.Contract.dll").FirstOrDefault()?.Delete();
        //    item.GetFiles("Microsoft.Windows.SDK.NET.dll").FirstOrDefault()?.Delete();
        //    item.GetFiles("Microsoft.WinUI.dll").FirstOrDefault()?.Delete();
        //    item.GetFiles("WinRT.Runtime.dll").FirstOrDefault()?.Delete();
        //}
        //catch (Exception e)
        //{
        //    Logger.Warn(e);
        //}

        // Zero possible plugin files to be loaded
        if (item.GetFiles("plugin*.dll").Length <= 0)
        {
            // Add the plugin to the 'attempted' list
            AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
            {
                Name = item.Name, Folder = item.FullName, Status = AppPlugins.PluginLoadError.NoPluginDll
            });

            Logger.Error(new FileNotFoundException(
                $"Plugin hint directory \"{item.FullName}\" doesn't contain " +
                "any loadable plugin library files (must start with 'plugin')!"));

            return false; // Nah, not this time
        }

        // Loop over all the files, load into a separate appdomain/context
        foreach (var fileInfo in item.GetFiles("plugin*.dll"))
        {
            try
            {
                var loadContext = new ModuleAssemblyLoadContext(fileInfo.FullName);
                var assemblyFile = loadContext.LoadFromAssemblyPath(fileInfo.FullName);
                var assemblyCatalog = new AssemblyCatalog(assemblyFile);

                // Check if it's the plugin we're searching for
                if (!IsSupportedPluginCatalog(assemblyCatalog)) continue;

                collection.Add((T)(object)assemblyCatalog);
                return true; // This plugin is probably supported, yay!
            }
            catch (CompositionException e)
            {
                if (fileInfo.Name.StartsWith("plugin"))
                {
                    Logger.Error($"Loading {fileInfo} failed with a composition exception: " +
                                 $"Message: {e.Message}\nErrors occurred: {e.Errors}\nPossible causes: {e.RootCauses}");
                }
                else
                {
                    Logger.Warn($"[Non-critical] Loading {fileInfo} failed with a composition exception: " +
                                $"Message: {e.Message}\nErrors occurred: {e.Errors}\nPossible causes: {e.RootCauses}");
                }

                // Add the plugin to the 'attempted' list
                AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
                {
                    Name = $"{item.Name}/{fileInfo.Name}",
                    Error = $"{e.Message}\n\n{e.StackTrace}",
                    Folder = item.FullName,
                    Status = AppPlugins.PluginLoadError.NoPluginDll
                });

                return false; // Nah, not this time
            }
            catch (Exception e)
            {
                if (fileInfo.Name.StartsWith("plugin"))
                {
                    List<string> dependencies = [];
                    Logger.Error($"Loading {fileInfo} failed with an exception: Message: {e.Message} " +
                                 "Probably some assembly referenced by this plugin is missing.");

                    try
                    {
                        var failedDependency = ((e as ReflectionTypeLoadException)?.LoaderExceptions
                            .FirstOrDefault()?.InnerException as FileNotFoundException)?.FileName;

                        if (!string.IsNullOrEmpty(failedDependency) && File.Exists(failedDependency))
                        {
                            var walkerPath = Path.Join(ProgramLocation.DirectoryName,
                                "Assets", "Utils", "Dependencies", "Dependencies.exe");

                            Logger.Info($"One of {failedDependency}'s (which itself was attempted to be " +
                                        $"loaded by {fileInfo}) unmanaged dependencies was not found! " +
                                        $"Trying to find out what caused that, using dependencies.exe...");

                            // Don't care any longer if it's not found in our files
                            if (!File.Exists(walkerPath))
                            {
                                Logger.Warn("The dependency walker was not found!");
                                throw new FileNotFoundException(walkerPath);
                            }

                            var process = new Process
                            {
                                StartInfo = new ProcessStartInfo
                                {
                                    FileName = walkerPath,
                                    Arguments = $"-chain {failedDependency} -depth 1",
                                    UseShellExecute = false,
                                    RedirectStandardOutput = true,
                                    RedirectStandardError = true,
                                    CreateNoWindow = true
                                }
                            };

                            Logger.Info($"Trying to start {walkerPath} for {failedDependency}...");
                            process.Start();

                            Logger.Info("Waiting for the process to exit... (<500ms)");
                            var output = process.StandardOutput.ReadToEnd().Replace("Ã", "―");
                            process.WaitForExit(500);

                            Logger.Info($"Received dependency graph (depth=1):\n{output}");
                            dependencies = output.Split('\n').SelectMany(x =>
                                MissingDllRegex().Matches(x).Select(y => y.Value)).ToList();
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(e);
                        Logger.Error(ex);
                    }

                    try
                    {
                        using var mlc = ModuleAssemblyLoadContext.CreateMetadataLoadContext(fileInfo.FullName);
                        var metadataContext = mlc.LoadFromAssemblyPath(fileInfo.FullName);

                        // Prepare a null context for instantiation
                        IDependencyInstaller installerContext = null;

                        // Find the plugin export, if exists
                        var placeholderGuid = Guid.NewGuid().ToString().ToUpper();
                        var result = metadataContext.ExportedTypes.FirstOrDefault(x => x.CustomAttributes
                            .Any(export => export.ConstructorArguments.FirstOrDefault().Value?.ToString() is "Guid"));

                        // Check whether the plugin defines a dependency installer
                        if (result?.GetMetadata<Type>("DependencyInstaller") is not null)
                        {
                            try
                            {
                                var contextResult = new ModuleAssemblyLoadContext(fileInfo.FullName)
                                    .LoadFromAssemblyPath(fileInfo.FullName)
                                    .GetType(result.GetMetadata<Type>(
                                        "DependencyInstaller")?.FullName ?? string.Empty, true);

                                // Instantiate the installer and capture it for the outer scope
                                installerContext = contextResult.Instantiate<IDependencyInstaller>();
                            }
                            catch (Exception ex)
                            {
                                Logger.Error(ex);
                            }
                        }

                        // Add the plugin to the 'attempted' list
                        AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
                        {
                            Name = result?.GetMetadata("Name", $"{item.Name}/{fileInfo.Name}"),
                            Guid = $"{result.GetMetadata("Guid", $"{placeholderGuid}")}:INSTALLER",
                            Error = $"{(dependencies.Any() ? $"{LocalizedJsonString("/DevicesPage/Devices/Manager/Messages/MissingLibrary")
                                .Format(fileInfo.Name, string.Join(", ", dependencies))}\n\n" : "")}{e.Message}\n\n{e.StackTrace}",
                            Folder = item.FullName,
                            Status = dependencies.Any() ? AppPlugins.PluginLoadError.NoPluginDependencyDll
                                : e.Message.Contains("get_SupportedInputActions") ? AppPlugins.PluginLoadError.Contract
                                : AppPlugins.PluginLoadError.NoPluginDll,
                            DependencyLink = result?.GetMetadata("DependencyLink", string.Empty)
                                ?.Format(DocsLanguageCode),
                            DependencySource = result?.GetMetadata("DependencySource", string.Empty),
                            DependencyInstaller = installerContext
                        });

                        // Check whether the plugin defines a dependency installer
                        // ReSharper disable once InvertIf | Metadata already checked
                        if (installerContext is not null)
                        {
                            try
                            {
                                // Set the device's string resources root to its provided folder
                                // (If it wants to change it, it's gonna need to do that after OnLoad anyway)
                                Logger.Info($"Registering (" +
                                            $"{result.GetMetadata("Name", $"{item.Name}/{fileInfo.Name}")}, " +
                                            $"{result.GetMetadata("Guid", $"{item.Name}/{fileInfo.Name}")}:INSTALLER) " +
                                            "default root language resource context (AppPlugins)...");

                                Plugins.SetLocalizationResourcesRoot(
                                    Path.Join(fileInfo.DirectoryName, "Strings"),
                                    $"{result.GetMetadata("Guid", $"{placeholderGuid}")}:INSTALLER");

                                Logger.Info($"Overwriting (" +
                                            $"{result.GetMetadata("Name", $"{item.Name}/{fileInfo.Name}")}, " +
                                            $"{result.GetMetadata("Guid", $"{item.Name}/{fileInfo.Name}")}:INSTALLER) " +
                                            "'s localization host (IAmethystHost)...");

                                // Allow the installer to use Amethyst APIs
                                installerContext.Host = new CoreHost(
                                    $"{result.GetMetadata("Guid", $"{placeholderGuid}")}:INSTALLER");
                            }
                            catch (Exception ex)
                            {
                                Logger.Error(ex);
                            }
                        }

                        return false; // Nah, not this time
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(e);
                        Logger.Error(ex);
                    }
                }

                // For any other errors
                Logger.Warn($"[Non-critical] Loading {fileInfo} failed with an exception: {e.Message}");

                // Add the plugin to the 'attempted' list
                AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
                {
                    Name = $"{item.Name}/{fileInfo.Name}",
                    Error = $"{e.Message}\n\n{e.StackTrace}",
                    Folder = item.FullName,
                    Status = AppPlugins.PluginLoadError.NoPluginDll
                });

                return false; // Nah, not this time
            }
        }

        return false; // Nah, not this time
    }

    [GeneratedRegex(@"(?<=\|  ― ).*?(?= \(NOT_FOUND\) :)", RegexOptions.IgnoreCase)]
    private static partial Regex MissingDllRegex();
}

[Serializable]
public class InputActionEndpoint
{
    // Action's container tracker
    [JsonProperty] public TrackerType Tracker { get; set; }

    // Action that should be called
    [JsonProperty] public string Guid { get; set; }

    // MVVM Stuff
    [JsonIgnore]
    [IgnoreDataMember]
    public IKeyInputAction LinkedAction
    {
        get
        {
            try
            {
                return AppPlugins.CurrentServiceEndpoint?.SupportedInputActions?
                    .TryGetValue(Tracker, out var actions) ?? false ?
                    actions?.First(x => x.Guid == Guid) // Find the action
                    :
                    null; // If there's no corresponding tracker - give up now
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    [JsonIgnore]
    [IgnoreDataMember]
    public bool IsValid
    {
        get => LinkedAction is not null;
    }
}

[Serializable]
public class InputActionSource
{
    // The provider device's Guid
    [JsonProperty] public string Device { get; set; }

    // The action's friendly name (cached)
    [JsonProperty] public string Name { get; set; }

    // Action's container tracker
    [JsonProperty] public TrackedJointType Tracker { get; set; }

    // Action that should be called
    [JsonProperty] public string Guid { get; set; }

    // MVVM Stuff
    [JsonIgnore]
    [IgnoreDataMember]
    public IKeyInputAction LinkedAction
    {
        get
        {
            try
            {
                return AppPlugins.TrackingDevicesList.TryGetValue(Device, out var device) ?
                    device?.TrackedJoints?.Where(x => x.Role == Tracker)
                        .Select(x => x.SupportedInputActions.FirstOrDefault(y => y.Guid == Guid, null))
                        .FirstOrDefault(x => x is not null, null) // Return the first valid action
                    :
                    null;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    [JsonIgnore]
    [IgnoreDataMember]
    public bool IsValid
    {
        get => LinkedAction is not null;
    }

    [JsonIgnore] [IgnoreDataMember] public string TestValue = string.Empty;
}
