using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Reflection;
using Amethyst.Contract;
using Amethyst.Installer.ViewModels;
using Amethyst.Models;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Avalonia.Controls;
using Avalonia.Threading;
using FluentAvalonia.UI.Media.Animation;
using static Amethyst.Classes.Shared;
using LoadAttemptedPlugin = Amethyst.Models.LoadAttemptedPlugin;
using TrackingDevice = Amethyst.Models.TrackingDevice;

namespace Amethyst.Classes;

public static class AppPlugins
{
    public enum PluginLoadError
    {
        Unknown, // We literally don't know what's happened
        NoError, // Everything's fine, celebration time!
        LoadingSkipped, // This device's been disabled by the user
        NoPluginFolder, // No device folder w/ files found
        NoPluginDll, // Device dll not found at a proper path
        NoPluginDependencyDll, // Dep dll/s not found or invalid
        PluginDllLinkError, // Could not link for some reason
        BadOrDuplicateGuid, // Empty/Bad/Duplicate device GUID
        InvalidFactory, // Device factory just gave up, now cry
        Other, // Check logs, MEF probably gave us up again...
        Contract // Known errors due to too old plugin contract
    }

    public enum PluginType
    {
        Unknown, // We literally don't know what
        TrackingDevice, // Provides tracking data
        ServiceEndpoint // Receives tracking data
    }

    // Device plugins / tracking providers
    public static readonly SortedDictionary<string, TrackingDevice> TrackingDevicesList =
        Design.IsDesignMode ? new SortedDictionary<string, TrackingDevice>
        {
            { "STUB", PluginPlaceholders.Device("STUB", "STUB") },
            { "STUB2", PluginPlaceholders.Device("STUB2", "STUB2") }
        } : [];

    // Endpoint plugins / tracking receivers
    public static readonly SortedDictionary<string, ServiceEndpoint> ServiceEndpointsList =
        Design.IsDesignMode ? new SortedDictionary<string, ServiceEndpoint>
        {
            { "STUB", PluginPlaceholders.Service("STUB", "STUB") },
            { "STUB2", PluginPlaceholders.Service("STUB2", "STUB2") }
        } : [];

    // Device providers, keyed by plugin GUID
    public static readonly SortedDictionary<string, ITrackingDeviceProvider> DeviceProvidersList =
        Design.IsDesignMode ? new SortedDictionary<string, ITrackingDeviceProvider>() : [];

    // Device keys ("PluginGuid::Serial") to app device wrappers
    public static readonly SortedDictionary<string, TrackingDevice> TrackingDevicesByKeys =
        Design.IsDesignMode ? new SortedDictionary<string, TrackingDevice>() : [];

    // Written to at the first plugin load
    public static readonly ObservableCollection<LoadAttemptedPlugin> LoadAttemptedPluginsList =
        Design.IsDesignMode ? [new LoadAttemptedPlugin()] : [];

    // Used by the installer module - device plugins
    public static readonly ObservableCollection<SetupPlugin> InstallerPluginsList = [];

    // Core setup data (variant metadata, family grouping, icons) of loaded
    // device plugins, keyed by plugin GUID. Written at plugin load time by
    // instantiating each plugin's exported ICoreSetupData type.
    public static readonly SortedDictionary<string, ICoreSetupData> DeviceSetupDataList = [];

    // Plugins that export a setup / firmware wizard provider, keyed by GUID
    public static readonly SortedSet<string> DeviceWizardProviders = [];

    // Instantiated ISetupWizardProvider exports, keyed by plugin GUID:
    // the wizard modal host (Devices page / guided setup) reads these
    public static readonly SortedDictionary<string, ISetupWizardProvider>
        DeviceWizardProviderInstances = [];

    public static IEnumerable<LoadAttemptedPlugin> LoadedPluginsList => LoadAttemptedPluginsList.Where(x => x.IsLoaded);
    public static IEnumerable<LoadAttemptedPlugin> ErrorPluginsList => LoadAttemptedPluginsList.Where(x => !x.IsLoaded);

    // Plugin settings (Note: GUIDs must not overlap)
    public static AppPluginSettings PluginSettings { get; set; } = new();

    // Plugins the application loads only in debug builds: the sample plugin
    // (Plugins/plugin_Sample) doubles as the plugin development sample and
    // as a fake device + service for debugging. Release builds skip plugins
    // with these GUIDs and warn, even if their files are present. The sample
    // plugin's source documents the same rule above its GUID constants.
    public static readonly string[] DebugOnlyPluginGuids =
    [
        "K2VRTEAM-AME2-APII-DVCE-STUBDEVICE",
        "K2VRTEAM-AME2-APII-SNDP-STUBSERVICE"
    ];

    // Whether a plugin with this GUID is blocked in the current build:
    // debug builds load the sample plugin normally, release builds reject it.
    public static bool IsPluginBlockedInThisBuild(string guid)
    {
#if DEBUG
        return false;
#else
        return DebugOnlyPluginGuids.Contains(guid);
#endif
    }

    // The first device instance enabled by the active profile: the
    // automatic role-mapped source for trackers without an explicit
    // joint source. A placeholder wrapper is returned when no configured
    // device is currently loaded.
    public static TrackingDevice PrimaryDevice
    {
        get
        {
            foreach (var record in AppData.Settings.GetActiveDevices())
                if (TrackingDevicesByKeys.TryGetValue(record.DeviceKey, out var device))
                    return device;

            return PluginPlaceholders.Device("No device", "UNLOADED");
        }
    }

    // The device instance providing the camera preview: the first active
    // device with camera support, else the primary device (a non-camera
    // device simply never produces an image)
    public static TrackingDevice CameraDevice
    {
        get
        {
            foreach (var record in AppData.Settings.GetActiveDevices())
                if (TrackingDevicesByKeys.TryGetValue(record.DeviceKey, out var device) &&
                    device.IsCameraSupported)
                    return device;

            return PrimaryDevice;
        }
    }

    // The device instances enabled by the active profile, resolved against
    // the loaded wrappers; unresolvable records are skipped
    public static List<TrackingDevice> ActiveDevices()
    {
        return AppData.Settings.GetActiveDevices()
            .Select(record => TrackingDevicesByKeys.TryGetValue(record.DeviceKey, out var device)
                ? device : null)
            .Where(device => device is not null)
            .ToList();
    }

    // Get the currently in-operation tracking service; a placeholder wrapper
    // is returned when the selected service plugin is not loaded
    public static ServiceEndpoint CurrentServiceEndpoint =>
        ServiceEndpointsList.TryGetValue(AppData.Settings.ServiceEndpointPluginId, out var result) ? result : PluginPlaceholders.Service("No service", "UNLOADED");

    // Get a <exists, tracking device> by guid
    public static (bool Exists, TrackingDevice Device) GetDevice(string guid)
    {
        return (TrackingDevicesList.TryGetValue(guid, out var device), device);
    }

    // Get a <exists, tracking device> by guid
    public static (bool Exists, ServiceEndpoint Service) GetService(string guid)
    {
        return (ServiceEndpointsList.TryGetValue(guid, out var service), service);
    }

    // Get a <exists, tracking device> by guid
    public static bool GetDevice(string guid, out TrackingDevice device)
    {
        if (!string.IsNullOrEmpty(guid))
            return TrackingDevicesList.TryGetValue(guid, out device);

        device = null;
        return false;
    }

    // Get a <exists, tracking device> by guid
    public static bool GetService(string guid, out ServiceEndpoint service)
    {
        if (!string.IsNullOrEmpty(guid))
            return ServiceEndpointsList.TryGetValue(guid, out service);

        service = null;
        return false;
    }

    // Resolve a device by its DeviceKey ("PluginGuid::Serial"),
    // or by a raw plugin GUID (mapped to its first device)
    public static TrackingDevice GetDeviceByKeyOrGuid(string keyOrGuid)
    {
        if (string.IsNullOrEmpty(keyOrGuid)) return null;
        if (TrackingDevicesByKeys.TryGetValue(keyOrGuid, out var device)) return device;
        return TrackingDevicesList.TryGetValue(keyOrGuid, out var legacyDevice) ? legacyDevice : null;
    }

    // Active DynamicHub / provider Devices.CollectionChanged subscriptions
    private static readonly Dictionary<string, (ITrackingDeviceProvider Provider, NotifyCollectionChangedEventHandler Handler)>
        ProviderCollectionSubscriptions = new(StringComparer.OrdinalIgnoreCase);

    private static string _activeRawTapKey;

    // Register an app device wrapper in both the GUID-keyed map and
    // the DeviceKey-keyed map. [listKey] is the plugin GUID for the first
    // device of a provider, or "PluginGuid::Serial" for any further devices.
    public static void RegisterDeviceWrapper(string listKey, TrackingDevice device)
    {
        TrackingDevicesList[listKey] = device;
        TrackingDevicesByKeys[device.DeviceKey] = device;
    }

    // Unregister every app device wrapper of the given plugin GUID,
    // from both the GUID-keyed and the DeviceKey-keyed maps
    public static void UnregisterDeviceWrappers(string pluginGuid)
    {
        DetachDeviceProvider(pluginGuid);
        TrackingDevicesList.Remove(pluginGuid);
        TrackingDevicesByKeys.Where(pair => pair.Value.Guid == pluginGuid)
            .Select(pair => pair.Key).ToList()
            .ForEach(key =>
            {
                TrackingDevicesByKeys.Remove(key);
                AppTrackingRuntime.App.UnregisterDevice(key);
            });
    }

    /// <summary>
    ///     Restore saved StaticOrManual instances via CreateDeviceAsync(savedSerial),
    ///     wrap all devices exposed by the provider, register them with the lifecycle
    ///     manager, and subscribe to provider.Devices.CollectionChanged for DynamicHub
    ///     / hot-plug updates.
    /// </summary>
    public static async Task AttachDeviceProviderAsync(
        string pluginGuid,
        string pluginName,
        string pluginLocation,
        Version version,
        string pluginFolder,
        ITrackingDeviceProvider provider,
        bool registerInTrackingDevicesList = true,
        CancellationToken ct = default)
    {
        if (provider is null || string.IsNullOrEmpty(pluginGuid)) return;

        DetachDeviceProvider(pluginGuid);

        static string EffectiveSerial(ITrackingDevice dev, string guid) =>
            dev.Serial is null or "INVALID" ? guid : dev.Serial;

        // StaticOrManual: restore any persisted multi-device serials via CreateDeviceAsync(savedSerial)
        if (provider.DiscoveryMode == DeviceDiscoveryMode.StaticOrManual)
        {
            var existingSerials = provider.Devices
                .Select(d => EffectiveSerial(d, pluginGuid))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var savedRecords = AppData.Settings.ConfiguredDevices
                .Where(r => string.Equals(r.PluginId, pluginGuid, StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var record in savedRecords)
            {
                if (existingSerials.Contains(record.Serial)) continue;
                try
                {
                    var created = await provider.CreateDeviceAsync(record.Serial, ct);
                    if (created is not null)
                    {
                        if (!provider.Devices.Contains(created))
                            provider.Devices.Add(created);
                        existingSerials.Add(EffectiveSerial(created, pluginGuid));
                    }
                }
                catch (Exception e)
                {
                    Logger.Warn($"Could not restore saved device ({pluginGuid}::{record.Serial}): {e.Message}");
                }
            }
        }

        void WrapAndRegister(ITrackingDevice providerDevice)
        {
            if (providerDevice is null) return;

            var deviceWrapper = new TrackingDevice(
                pluginName, pluginGuid, pluginLocation, version, providerDevice)
            {
                LocalizationResourcesRoot = (new LocalisationFileJson(),
                    PathsHandler.GetPluginStringsDirectory(pluginFolder))
            };

            if (registerInTrackingDevicesList)
            {
                var listKey = TrackingDevicesList.ContainsKey(pluginGuid)
                    ? deviceWrapper.DeviceKey
                    : pluginGuid;
                RegisterDeviceWrapper(listKey, deviceWrapper);
            }
            else
            {
                TrackingDevicesByKeys[deviceWrapper.DeviceKey] = deviceWrapper;
            }

            AppTrackingRuntime.App.RegisterDevice(deviceWrapper);
        }

        void UnregisterSingle(ITrackingDevice providerDevice)
        {
            if (providerDevice is null) return;

            var serial = EffectiveSerial(providerDevice, pluginGuid);
            var deviceKey = $"{pluginGuid}::{serial}";

            TrackingDevicesByKeys.Remove(deviceKey);
            if (registerInTrackingDevicesList)
            {
                foreach (var key in TrackingDevicesList
                             .Where(pair => ReferenceEquals(pair.Value.Device, providerDevice) ||
                                            string.Equals(pair.Value.DeviceKey, deviceKey, StringComparison.OrdinalIgnoreCase))
                             .Select(pair => pair.Key).ToList())
                    TrackingDevicesList.Remove(key);
            }

            AppTrackingRuntime.App.UnregisterDevice(deviceKey);
        }

        foreach (var providerDevice in provider.Devices.ToList())
            WrapAndRegister(providerDevice);

        // Subscribe to DynamicHub / runtime hot-plug additions and removals
        NotifyCollectionChangedEventHandler handler = (_, args) =>
        {
            void ApplyChange()
            {
                if (args.Action == NotifyCollectionChangedAction.Reset)
                {
                    foreach (var key in TrackingDevicesByKeys
                                 .Where(p => string.Equals(p.Value.Guid, pluginGuid, StringComparison.OrdinalIgnoreCase))
                                 .Select(p => p.Key).ToList())
                    {
                        TrackingDevicesByKeys.Remove(key);
                        AppTrackingRuntime.App.UnregisterDevice(key);
                    }

                    if (registerInTrackingDevicesList)
                    {
                        foreach (var key in TrackingDevicesList
                                     .Where(p => string.Equals(p.Value.Guid, pluginGuid, StringComparison.OrdinalIgnoreCase))
                                     .Select(p => p.Key).ToList())
                            TrackingDevicesList.Remove(key);
                    }

                    foreach (var dev in provider.Devices.ToList())
                        WrapAndRegister(dev);
                }
                else
                {
                    if (args.OldItems is not null)
                        foreach (var item in args.OldItems.OfType<ITrackingDevice>())
                            UnregisterSingle(item);

                    if (args.NewItems is not null)
                        foreach (var item in args.NewItems.OfType<ITrackingDevice>())
                            WrapAndRegister(item);
                }

                if (registerInTrackingDevicesList)
                    DevicesPageViewModel.NotifyExternalChange();
            }

            if (Dispatcher.UIThread.CheckAccess())
                ApplyChange();
            else
                Dispatcher.UIThread.Post(ApplyChange);
        };

        provider.Devices.CollectionChanged += handler;
        ProviderCollectionSubscriptions[pluginGuid] = (provider, handler);
    }

    public static void DetachDeviceProvider(string pluginGuid)
    {
        if (string.IsNullOrEmpty(pluginGuid)) return;
        if (!ProviderCollectionSubscriptions.Remove(pluginGuid, out var entry)) return;

        entry.Provider.Devices.CollectionChanged -= entry.Handler;
    }

    /// <summary>
    ///     Attach the active service endpoint's IPoseInterceptSink.RawDevicesTap
    ///     DynamicHub provider (if any), detaching any previous endpoint's tap.
    /// </summary>
    public static void SyncEndpointRawDevicesTap()
    {
        if (!string.IsNullOrEmpty(_activeRawTapKey))
        {
            UnregisterDeviceWrappers(_activeRawTapKey);
            _activeRawTapKey = null;
        }

        var endpoint = CurrentServiceEndpoint;
        var rawTap = endpoint?.PoseInterceptSink?.RawDevicesTap;
        if (rawTap is null) return;

        var tapGuid = $"{endpoint.Guid}::RAW_TAP";
        _activeRawTapKey = tapGuid;
        _ = AttachDeviceProviderAsync(
            tapGuid, $"{endpoint.Name} (Raw Tap)", endpoint.Location, endpoint.Version,
            string.Empty, rawTap, registerInTrackingDevicesList: false);
    }

    public static void UpdateTrackingDevicesInterface()
    {
        if (TrackingDevicesList.Count < 1) return; // Just give up

        var activeDevices = ActiveDevices();
        if (activeDevices.Count < 1) return; // Just give up

        var primaryDevice = activeDevices[0];
        var primaryStatusOk = primaryDevice.DeviceStatus == 0;

        var anyDeviceFailed = false;
        var failingDeviceGuid = "";

        foreach (var device in activeDevices.Where(device => device.DeviceStatus != 0))
        {
            anyDeviceFailed = true;
            failingDeviceGuid = device.Guid;
        }

        General.AdditionalDeviceErrorsHyperlinkTappedEvent =
            new Task(() => Dispatcher.UIThread.Post(async () =>
            {
                // Play a sound
                AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

                // Navigate to the devices page
                Shared.Main.MainNavigationView.SelectedItem =
                    Shared.Main.MainNavigationView.MenuItems[2];

                Shared.Main.NavigateToPage("devices",
                    new EntranceNavigationTransitionInfo());

                await Task.Delay(500);

                // Select the failing device; the page view model renders
                // the rest of its details from the selection
                DevicesPageViewModel.Instance.RequestSelectDevice(failingDeviceGuid);
            }));

        // Update general tab
        if (General.ErrorWhatText is not null)
        {
            // Don't show device errors if we've got a server error
            if (!Interfacing.IsServiceEndpointPresent)
                primaryStatusOk = true; // Skip if the server's failed

            var show = !primaryStatusOk;
            General.ErrorWhatText.IsVisible = show;
            General.ErrorWhatGrid.IsVisible = show;
            General.ErrorButtonsGrid.IsVisible = show;
            General.TrackingDeviceErrorLabel.IsVisible = show;

            // Split status and message by \n
            var message = StringUtils.SplitStatusStringOrDefault(primaryDevice.DeviceStatusString);

            General.DeviceNameLabel.Text = primaryDevice.Name;
            General.DeviceStatusLabel.Text = message[0];
            General.TrackingDeviceErrorLabel.Text = message[1];
            General.ErrorWhatText.Text = message[2];

            // Dim the calibration button if can't calibrate right now
            General.CalibrationButton.Opacity =
                !General.CalibrationButton.IsEnabled || // Don't dim if disabled
                activeDevices.Count > 1 ||
                primaryStatusOk // Don't dim if we have more devices or just are OK
                    ?
                    1.0 :
                    0.5;

            var anyDeviceHasCalibration = activeDevices.Any(d =>
                d.TrackedJoints.Any(x => x.Role is TrackedJointType.JointHead or TrackedJointType.JointSpineWaist) ||
                d.Device.CalibrationProvider is not null);

            var primaryCanAutoCalibrate =
                CurrentServiceEndpoint.HeadsetPose == null
                    ? primaryDevice.TrackedJoints.Any(x =>
                          x.Role is TrackedJointType.JointHead or TrackedJointType.JointSpineWaist) ||
                      primaryDevice.Device.CalibrationProvider is not null
                    : primaryDevice.TrackedJoints.Any(x => x.Role == TrackedJointType.JointHead) ||
                      primaryDevice.Device.CalibrationProvider is not null;

            // -- or the single configured device doesn't match the service
            if (activeDevices.Count <= 1 && primaryStatusOk &&
                CurrentServiceEndpoint.ControllerInputActions == null &&
                !primaryCanAutoCalibrate)
                General.CalibrationButton.Opacity = 0.5;

            // Hide the calibration button if no service calibration
            General.CalibrationButton.IsVisible =
                // Show either if input actions (manual calibration) is available
                CurrentServiceEndpoint.ControllerInputActions != null ||
                // Or when automatic / 1-point fixed-height / plugin calibration is available
                anyDeviceHasCalibration ||
                (CurrentServiceEndpoint.HeadsetPose != null &&
                 AppData.Settings.Trackers.Any(x => x.Role is TrackerType.TrackerHead && x.IsActive));

            // Show the 'additional errors' button if there are errors
            // Skip if the server driver's not present
            General.AdditionalDeviceErrorsHyperlink.IsVisible =
                anyDeviceFailed && Interfacing.IsServiceEndpointPresent;
        }
    }

    /// <summary>
    ///     Reconnected or not, the Devices page re-renders itself from its
    ///     view model: status, error and settings panels are all derived
    ///     from the selected device there.
    /// </summary>
    public static async Task HandleDeviceRefresh(bool shouldReconnect)
    {
        // Reconnect the currently selected device if asked to
        if (shouldReconnect && DevicesPageViewModel.Instance.SelectedDevice is { } selected)
            await selected.Initialize();

        DevicesPageViewModel.NotifyExternalChange();
    }

    /// <summary> The synchronous twin of <see cref="HandleDeviceRefresh" /> </summary>
    public static void HandleDeviceRefreshSync()
    {
        DevicesPageViewModel.NotifyExternalChange();
    }

    public static void TrackersConfigChanged(bool showToasts = true)
    {
        // Don't react to pre-init signals
        if (!Settings.SettingsTabSetupFinished) return;
        Logger.Info("Trackers configuration has been changed!");
        if (!showToasts) Logger.Info("Any toast won't be shown this time: force-disabled");

        // Refresh trackers MVVM (everywhere)
        AppData.Settings.OnPropertyChanged("Trackers");
        DevicesPageViewModel.NotifyExternalChange();

        // If this is the first time and happened runtime, also show the notification
        if (Interfacing.AppTrackersSpawned && CurrentServiceEndpoint.IsRestartOnChangesNeeded)
        {
            Logger.Info("Trackers config has changed! " +
                        "The selected tracking service endpoint needs to restart now!");

            if (Settings.RestartButton is not null &&
                !Settings.RestartButton.IsEnabled && showToasts)
            {
                Interfacing.ShowToast(
                    Interfacing.LocalizedJsonString(
                        "/SharedStrings/Toasts/TrackersConfigChanged/Title"),
                    Interfacing.LocalizedJsonString(
                        "/SharedStrings/Toasts/TrackersConfigChanged")
                        .Format(CurrentServiceEndpoint.Name),
                    false, "focus_restart");

                Interfacing.ShowServiceToast(
                    Interfacing.LocalizedJsonString(
                        "/SharedStrings/Toasts/TrackersConfigChanged/Title"),
                    Interfacing.LocalizedJsonString(
                        "/SharedStrings/Toasts/TrackersConfigChanged")
                        .Format(CurrentServiceEndpoint.Name));
            }

            // Compare with saved settings and unlock the restart
            if (Settings.RestartButton is not null)
                Settings.RestartButton.IsEnabled = true;
        }

        // If restarting isn't needed
        if (!CurrentServiceEndpoint.IsRestartOnChangesNeeded)
            Logger.Info("Trackers config has changed! " +
                        "The selected tracking service endpoint doesn't need to restart, though. What a lucky day~!");

    }

}
