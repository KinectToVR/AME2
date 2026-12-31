using System.Collections.Specialized;
using System.ComponentModel;
using System.Numerics;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using FluentAvalonia.UI.Media.Animation;
using SkiaSharp;
using static Amethyst.Classes.Interfacing;

namespace Amethyst.Models;

public partial class TrackingDevice : INotifyPropertyChanged
{
    public TrackingDevice(string name, string guid, string path, Version version, ITrackingDevice device)
    {
        // Setup device data
        Guid = guid;
        Name = name;
        Location = path;
        Version = version;
        Device = device;
    }

    // Get GUID
    [DefaultValue("INVALID")] public string Guid { get; }

    // Get Name
    [DefaultValue("UNKNOWN")] public string Name { get; }

    // Get Path
    [DefaultValue("UNKNOWN")] public string Location { get; }

    // Get the plugin version using its host assembly
    [DefaultValue("0.0.0.0")] public Version Version { get; }

    // Get Docs
    [DefaultValue(null)] public Uri ErrorDocsUri => Device.ErrorDocsUri;

    // Underlying device handler
    public ITrackingDevice Device { get; }

    // Identity: stable per-instance serial, and the DeviceKey
    // ("PluginGuid::Serial") used for host lookups and settings records.
    // Legacy devices default their serial to "INVALID": fall back to the guid.
    public string Serial => Device.Serial is null or "INVALID" ? Guid : Device.Serial;

    // Optional physical (USB/sensor) serial of this device instance
    public string HardwareSerial => Device.HardwareSerial ?? Serial;

    // The lookup key of this device instance
    public string DeviceKey => $"{Guid}::{Serial}";

    // The identity record of this device instance, enriched with variant metadata when present
    public DeviceIdentity Identity
    {
        get
        {
            var variant = AppPlugins.DeviceSetupDataList.TryGetValue(Guid, out var setupData)
                ? setupData?.Variant
                : null;
            return new DeviceIdentity(Guid, Serial, Device.HardwareSerial,
                variant?.DeviceFamilyId, variant?.VariantId);
        }
    }

    // Mutable or default display name of this device, e.g. "Xbox 360 Kinect #2"
    public string DisplayName => Device.DisplayName is null or "INVALID" ? Name : Device.DisplayName;

    // Recommended tracking preset of this device, for the preset configurator
    public TrackerPresetId DefaultRecommendedPreset => Device.DefaultRecommendedPreset;

    // Diagnostic/tap sources cannot be calibrated as standalone FBT sensors
    public bool IsReadOnlySource => Device.IsReadOnlySource;

    // Joints' list / you need to (should) update at every update() call
    // Each must have its own role or _Manual to force user's manual set
    public List<TrackedJoint> TrackedJoints => Interfacing.ReplayManager.GetJointsOr(Guid, Device.TrackedJoints.ToList());

    public (LocalisationFileJson Root, string Directory) LocalizationResourcesRoot { get; set; }

    // Is the device connected/started?
    public bool IsInitialized => Device.IsInitialized;

    // This should be updated on every frame,
    // along with joint devices
    // -> will lead to global tracking loss notification
    //    if set to false at runtime some-when
    public bool IsSkeletonTracked => Interfacing.ReplayManager.GetTrackingStateOr(Guid, Device.IsSkeletonTracked);

    // Should be set up at construction
    // This will tell Amethyst to disable all position filters on joints managed by this plugin
    public bool IsPositionFilterBlockingEnabled => Device.IsPositionFilterBlockingEnabled;

    // Should be set up at construction
    // This will tell Amethyst not to auto-manage on joints managed by this plugin
    // Includes: velocity, acceleration, angular velocity, angular acceleration
    public bool IsPhysicsOverrideEnabled => Device.IsPhysicsOverrideEnabled;

    // Should be set up at construction
    // This will tell Amethyst not to auto-update this device
    // You should register some timer to update your device yourself
    public bool IsSelfUpdateEnabled => Device.IsSelfUpdateEnabled;

    // Should be set up at construction
    // Mark this as false ALSO if your device supports 360 tracking by itself
    public bool IsFlipSupported => Device.IsFlipSupported;

    // Should be set up at construction
    // This will allow Amethyst to calculate rotations by itself, additionally
    public bool IsAppOrientationSupported =>
        Device.IsAppOrientationSupported && // The device must declare it actually consists
        Device.TrackedJoints.Any(x => x.Role == TrackedJointType.JointFootLeft) &&
        Device.TrackedJoints.Any(x => x.Role == TrackedJointType.JointFootRight) &&
        Device.TrackedJoints.Any(x => x.Role == TrackedJointType.JointFootTipLeft) &&
        Device.TrackedJoints.Any(x => x.Role == TrackedJointType.JointFootTipRight) &&
        Device.TrackedJoints.Any(x => x.Role == TrackedJointType.JointKneeLeft) &&
        Device.TrackedJoints.Any(x => x.Role == TrackedJointType.JointKneeRight);

    // Settings UI root / MUST BE OF TYPE Microsoft.UI.Xaml.Controls.Page
    // Return new() of your implemented Page, and that's basically it!
    public object SettingsInterfaceRoot => Device.SettingsInterfaceRoot;

    // These will indicate the device's status [OK is (int)0]
    // Both should be updated either on call or as frequent as possible
    public int DeviceStatus => Device.DeviceStatus;

    // Device status string: to get your resources, use RequestLocalizedString
    public string DeviceStatusString => Device.DeviceStatusString;

    // Is the status okay, quick check?
    public bool StatusOk => Device.DeviceStatus == 0;

    // Is the status NOT okay, quick check?
    public bool StatusError => Device.DeviceStatus != 0;

    // Is this specific device instance configured?
    public bool IsUsed => AppData.Settings.ConfiguredDevices.Any(record =>
        string.Equals(record.DeviceKey, DeviceKey, StringComparison.OrdinalIgnoreCase));

    // Hot reload handler
    public FileSystemWatcher AssetsWatcher { get; set; }

    public string[] DeviceStatusSplit => StringUtils.SplitStatusStringOrDefault(DeviceStatusString);

    public string DeviceJointsCount => $"Forwarded joints: {TrackedJoints.Count}";
    public string DeviceSettingsText => LocalizedJsonString("/GeneralPage/Buttons/DeviceSettings").Format(Name);
    public bool ServiceNotRelay => !Interfacing.IsRelaySenderMode;
    public bool IsFromRelay => Guid.StartsWith("TRACKINGRELAY:");
    public string RelayText => $"From {HostMachineName}";
    public string HostMachineName { get; set; } = "Amethyst Tracking Relay";

    // The camera preview reflection contract no longer exists: the Kinect
    // plugins' camera image delegates are gone. The vestigial preview UI
    // hides itself via IsCameraSupported, which is always false now.
    public SKBitmap CameraImage => null;

    public bool IsCameraSupported { get; init; }

    public bool IsCameraEnabled
    {
        get => false;
        set { }
    }

    // Property changed event
    public event PropertyChangedEventHandler PropertyChanged;

    // This is called after the app loads the plugin
    public Task OnLoad()
    {
        return Dispatcher.UIThread.CheckAccess()
            ? Device.OnLoad()
            : Dispatcher.UIThread.InvokeAsync(Device.OnLoad);
    }

    // This initializes/connects the device
    public async Task Initialize()
    {
        await Device.Initialize();

        // Re-register joint changes handlers
        Device.TrackedJoints.CollectionChanged -= TrackedJoints_CollectionChanged;
        Device.TrackedJoints.CollectionChanged += TrackedJoints_CollectionChanged;
    }

    // This is called when the device is closed
    public async Task Shutdown()
    {
        await Device.Shutdown();

        // Unregister joint changes handlers
        Device.TrackedJoints.CollectionChanged -= TrackedJoints_CollectionChanged;

        // Try to cleanup memory after the plugin
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
    }

    // This is called to update the device (each loop)
    public void Update()
    {
        Device.Update();
    }

    // Signal the joint eg psm_id0 that it's been selected
    public void SignalJoint(int jointId)
    {
        Device.SignalJoint(jointId);
    }

    public void OnPropertyChanged(string propName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
    }

    // MVVM stuff
    public double BoolToOpacity(bool value)
    {
        return value ? 1.0 : 0.0;
    }

    public double BoolToOpacityHalf(bool value)
    {
        return value ? 1.0 : 0.5;
    }

    public double BoolToOpacityMultiple(bool v1, bool v2)
    {
        return v1 && v2 ? 1.0 : 0.0;
    }

    public double BoolToOpacityMultipleValue => BoolToOpacityMultiple(StatusError, IsUsed);

    private void TrackedJoints_CollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
    {
        if (Guid.Contains("KINECT") && Device.TrackedJoints.Count > 0) return;
        Dispatcher.UIThread.Post(async void () =>
        {
            Logger.Info($"Joints changed in {Guid}! Old: {e.OldItems?.Count} New: {e.NewItems?.Count}");

            // Stop the pose composer for now
            lock (UpdateLock)
            {
                AppPlugins.HandleDeviceRefreshSync();
                AppData.Settings.CheckSettings(); // Refresh
            }

            // Make all the devices refresh their props
            AppPlugins.TrackingDevicesList.ToList()
                .ForEach(x => x.Value.OnPropertyChanged());

            // Update other statuses
            AppPlugins.UpdateTrackingDevicesInterface();
            Shared.Events.RequestInterfaceReload(false);

            // Save the application config
            AppData.Settings.SaveSettings();
        });
    }

    public void RefreshWatchHandlers()
    {
        // Re-register joint changes handlers
        Device.TrackedJoints.CollectionChanged -= TrackedJoints_CollectionChanged;
        Device.TrackedJoints.CollectionChanged += TrackedJoints_CollectionChanged;
    }

    public void AssetsChanged(object o, FileSystemEventArgs fileSystemEventArgs)
    {
        Dispatcher.UIThread.Post(async void () =>
        {
            // Hot reload device string resources
            Logger.Info($"Device ({Guid}, {Name}) assets have changed, reloading!");
            Logger.Info($"What happened: {fileSystemEventArgs.ChangeType}");
            Logger.Info($"Where: {fileSystemEventArgs.FullPath} ({fileSystemEventArgs.Name})");

            // Sanity check
            if (!Shared.Main.MainWindowLoaded) return;

            // Reload plugins' language resources
            Interfacing.Plugins.SetLocalizationResourcesRoot(
                LocalizationResourcesRoot.Directory, Guid);

            // Reload everything we can
            await Device.OnLoad(); // Reload settings

            // Force refresh all the valid pages
            Shared.Events.RequestInterfaceReload(false);
        });
    }

    [RelayCommand]
    public async Task ViewDeviceSettings()
    {
        // Go to the devices page to view device settings

        // No window to navigate in (tests, headless): nothing to do
        if (Shared.Main.MainNavigationView is null) return;

        // Navigate to the devices page
        Shared.Main.MainNavigationView.SelectedItem =
            Shared.Main.MainNavigationView.MenuItems[2];

        Shared.Main.NavigateToPage("devices",
            new EntranceNavigationTransitionInfo());

        await Task.Delay(500);

        // Select this device; the page renders its settings from the
        // shared view model state
        DevicesPageViewModel.Instance.RequestSelectDevice(Guid);
    }

    public (double Left, double Top) MapCoordinate(Vector3 position)
    {
        return (Left: -1.0, Top: -1.0); // no camera coordinate mapping anymore
    }

    public bool MapCoordinate(Vector3 position, out (double Left, double Top) value)
    {
        value = (Left: -1.0, Top: -1.0); // no camera coordinate mapping anymore
        return value.IsValid();
    }
}

public static class MapperExtensions
{
    public static bool IsValid(this (double Left, double Top) values)
    {
        return double.IsNormal(values.Left) && double.IsNormal(values.Top) &&
               values is not { Left: -1.0, Top: -1.0 };
    }
}
