using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Numerics;
using System.Runtime.CompilerServices;
using Avalonia.Platform.Storage;

namespace Amethyst.Contract;

/// <summary>
///     Helper class for the plugin metadata types
/// </summary>
/// <example>
///     Sample exported plugin class decorations:
///     [ExportMetadata("Name", "SampleDevice")]
///     [ExportMetadata("Guid", "SCONTOSO-AME2-APII-DVCE-DVCESMPLDVCE")]
///     [ExportMetadata("Publisher", "Contoso")]                     // Optional
///     [ExportMetadata("Website", "https://contoso.com")]           // Optional
///     [ExportMetadata("DependencyLink", "https://contoso.com")]    // Optional
///     [ExportMetadata("DependencySource", "https://contoso.com")]  // Optional
///     [ExportMetadata("DependencyInstaller", typeof(Installer))]   // Optional
///     [ExportMetadata("SetupWizardProvider", typeof(Wizard))]      // Optional
///     [ExportMetadata("CoreSetupData", typeof(SetupData))]         // Optional
/// </example>
public interface IPluginMetadata
{
    string Name { get; }
    string Guid { get; }

    [DefaultValue(null)] string Publisher { get; }
    [DefaultValue(null)] string Website { get; }
    [DefaultValue(null)] string UpdateEndpoint { get; }
    [DefaultValue("0.0.0.0")] string Version { get; }

    [DefaultValue(null)] string DependencyLink { get; }
    [DefaultValue(null)] string DependencySource { get; }

    [DefaultValue(null)] Type DependencyInstaller { get; }      // Implements IDependencyInstaller
    [DefaultValue(null)] Type SetupWizardProvider { get; }      // Implements ISetupWizardProvider (optional)
    [DefaultValue(null)] Type CoreSetupData { get; }             // Implements ICoreSetupData (optional)
}

/// <summary>
///     Variant metadata of a device plugin, exported alongside the device
///     provider. MUST live in lightweight types that do not trigger native
///     SDK loads (Kinect10.dll, Kinect20.dll, OpenNI2.dll), so setup and
///     variant pickers can be shown before any dependency is installed.
/// </summary>
public interface IDeviceVariantMetadata
{
    /// <summary>
    ///     Device family identifier, shared by all variants of one physical
    ///     device, e.g. "k2vr.kinect360", "k2vr.kinectone"
    /// </summary>
    string DeviceFamilyId { get; }

    /// <summary> Localized device family name, e.g. "Xbox 360 Kinect" </summary>
    string DeviceFamilyName { get; }

    /// <summary> Variant identifier within the family, e.g. "sdk", "nite", "mod120hz" </summary>
    string VariantId { get; }

    /// <summary> Localized variant name, e.g. "Microsoft Kinect SDK 1.8" </summary>
    string VariantName { get; }

    /// <summary> Localized variant summary string key or text </summary>
    string VariantSummary { get; }

    /// <summary> Variant tags, e.g. ["Windows", "Official SDK"] </summary>
    IReadOnlyList<string> VariantTags { get; }

    /// <summary> Highest priority is the default variant per OS </summary>
    int VariantPriority { get; }

    /// <summary>
    ///     Contention group, e.g. "usb.kinect360": initializing a device of
    ///     the same family but a different variant is blocked by the host
    /// </summary>
    string ExclusiveHardwareFamily { get; }
}

/// <summary>
///     Setup info dialog data, shown by the host when this plugin (or
///     service) is selected. All members are localized string keys or text.
/// </summary>
/// <param name="TitleKey"> Localized dialog title key </param>
/// <param name="BodyKey"> Localized dialog body key </param>
/// <param name="BulletKeys"> Localized bullet list item keys </param>
/// <param name="WarningKey"> Optional localized warning key </param>
/// <param name="RequireExplicitConfirm">
///     Show an explicit Cancel / Ok gate (used by service endpoints)
/// </param>
public record SetupInfoDialogData(
    string TitleKey,
    string BodyKey,
    IReadOnlyList<string> BulletKeys,
    string WarningKey = null,
    bool RequireExplicitConfirm = false);

/// <summary>
///     Built-in tracker preset packages offered by the Smart Preset Configurator
/// </summary>
public enum TrackerPresetId
{
    /// <summary> Waist, LeftFoot, RightFoot </summary>
    ThreePoint,

    /// <summary> 3-Point + Knees </summary>
    FivePoint,

    /// <summary> 5-Point + Elbows </summary>
    SevenPoint,

    /// <summary> Waist, Chest, Elbows </summary>
    UpperBody,

    /// <summary> Every tracker role supported by the endpoint </summary>
    AllSupported,

    /// <summary> Waist only, with an HMD YawOnly ReplacePosition anchor </summary>
    WaistOnly,

    /// <summary> No package: the user manages joints manually </summary>
    Custom
}

/// <summary>
///     Implement this interface to provide tracking data to Amethyst
///     Your plugin will need to be explicitly selected by the user
/// </summary>
public interface ITrackingDevice
{
    /// <summary>
    ///     Joints' list / you need to (should) update at every update() call
    ///     Each must have its own role or _Manual to force user's manual set
    ///     Adding and removing trackers will cause an automatic UI refresh/
    ///     / note: only when the device HAS BEEN initialized WASN'T shut down
    /// </summary>
    ObservableCollection<TrackedJoint> TrackedJoints { get; }

    /// <summary>
    ///     Is the device connected/started?
    /// </summary>
    [DefaultValue(false)]
    bool IsInitialized { get; }

    /// <summary>
    ///     This should be updated on every frame,
    ///     along with joint devices
    ///     -> will lead to global tracking loss notification
    ///     if set to false at runtime some-when
    /// </summary>
    [DefaultValue(false)]
    bool IsSkeletonTracked { get; }

    /// <summary>
    ///     Should be set up at construction
    ///     This will tell Amethyst to disable all position filters on joints managed by this plugin
    /// </summary>
    [DefaultValue(false)]
    bool IsPositionFilterBlockingEnabled { get; }

    /// <summary>
    ///     Should be set up at construction
    ///     This will tell Amethyst not to auto-manage on joints managed by this plugin
    ///     Includes: velocity, acceleration, angular velocity, angular acceleration
    /// </summary>
    [DefaultValue(false)]
    bool IsPhysicsOverrideEnabled { get; }

    /// <summary>
    ///     Should be set up at construction
    ///     This will tell Amethyst not to auto-update this device
    ///     You should register some timer to update your device yourself
    /// </summary>
    [DefaultValue(false)]
    bool IsSelfUpdateEnabled { get; }

    /// <summary>
    ///     Should be set up at construction
    ///     Mark this as false ALSO if your device supports 360 tracking by itself
    /// </summary>
    [DefaultValue(false)]
    bool IsFlipSupported { get; }

    /// <summary>
    ///     Should be set up at construction
    ///     This will allow Amethyst to calculate rotations by itself, additionally
    /// </summary>
    [DefaultValue(false)]
    bool IsAppOrientationSupported { get; }

    /// <summary>
    ///     Settings UI root / MUST BE OF TYPE Avalonia.Controls.Control
    ///     Return your implemented Control/UserControl, and that's basically it!
    /// </summary>
    object SettingsInterfaceRoot { get; }

    /// <summary>
    ///     These will indicate the device's status [OK is (int)0]
    ///     Both should be updated either on call or as frequent as possible
    /// </summary>
    [DefaultValue(-1)]
    int DeviceStatus { get; }

    /// <summary>
    ///     Device status string: to get your resources, use RequestLocalizedString
    /// </summary>
    [DefaultValue("Not Defined\nE_NOT_DEFINED\nStatus message not defined!")]
    string DeviceStatusString { get; }

    /// <summary>
    ///     The link to launch when 'View Docs' is clicked while
    ///     this device is reporting a status error.
    ///     Supports custom protocols, e.g. "host://link"
    ///     [Note: launched via Launcher.LaunchUriAsync]
    /// </summary>
    /// <example>
    ///     "https://contoso.com/"
    /// </example>
    [DefaultValue(null)]
    Uri ErrorDocsUri { get; }

    /// <summary>
    ///     This is called after the app loads the plugin
    /// </summary>
    Task OnLoad();

    /// <summary>
    ///     This initializes/connects the device
    /// </summary>
    Task Initialize();

    /// <summary>
    ///     This is called when the device is closed
    /// </summary>
    Task Shutdown();

    /// <summary>
    ///     This is called to update the device (each loop)
    /// </summary>
    void Update();

    /// <summary>
    ///     Signal the joint eg psm_id0 that it's been selected
    /// </summary>
    void SignalJoint(int jointId);

    /// <summary>
    ///     Stable serial of this device instance. Defaults to PluginId for
    ///     single-device plugins; e.g. a USB serial, "kinect-0", or a Relay
    ///     node ID for multi-instance devices. Part of DeviceIdentity.
    /// </summary>
    string Serial => "INVALID";

    /// <summary>
    ///     Optional physical (USB/sensor) serial, used for USB contention
    ///     detection and calibration inheritance matching
    /// </summary>
    string HardwareSerial => null;

    /// <summary>
    ///     Mutable or default display name of this device, e.g. "Xbox 360 Kinect #2".
    ///     Defaults to "INVALID": the host then falls back to the plugin name.
    /// </summary>
    string DisplayName => "INVALID";

    /// <summary>
    ///     Recommended tracking preset for this device: SevenPoint by
    ///     default, WaistOnly for IMUs, Custom otherwise
    /// </summary>
    TrackerPresetId DefaultRecommendedPreset => TrackerPresetId.FivePoint;

    /// <summary>
    ///     Mark as true for diagnostic/tap sources (e.g. RawDevicesTap)
    ///     that cannot be calibrated as standalone FBT sensors
    /// </summary>
    bool IsReadOnlySource => false;

    /// <summary>
    ///     Optional native fusion capability exposed by this device
    /// </summary>
    IFusionHandler FusionHandler => null;

    /// <summary>
    ///     Optional custom calibration steps provider
    /// </summary>
    ICalibrationProvider CalibrationProvider => null;
}

// Device discovery mode,
// see ITrackingDeviceProvider
public enum DeviceDiscoveryMode
{
    /// <summary>
    ///     The host persists (PluginId, Serial) pairs and calls
    ///     CreateDeviceAsync(savedSerial) on startup
    /// </summary>
    StaticOrManual,

    /// <summary>
    ///     The provider manages its Devices collection itself
    ///     (e.g. Tracking Relay, hot-plug USB hubs, OpenVR RawDevicesTap)
    /// </summary>
    DynamicHub
}

/// <summary>
///     Stable identity of a configured device instance. DeviceKey
///     ("PluginId::Serial") is the host-side lookup key used for
///     calibrations, joint bindings, and settings records.
/// </summary>
public record DeviceIdentity(
    string PluginId,
    string Serial,
    string HardwareSerial,
    string DeviceFamilyId,
    string VariantId)
{
    /// <summary> Stable lookup key of this device instance </summary>
    public string DeviceKey => $"{PluginId}::{Serial}";
}

/// <summary>
///     Tracking plugin export. Every tracking plugin exports this
///     interface via MEF ([Export(typeof(ITrackingDeviceProvider))]).
///     Single-device plugins inherit from SingleDeviceProvider&lt;TDevice&gt;.
/// </summary>
public interface ITrackingDeviceProvider
{
    /// <summary> How devices of this provider are discovered </summary>
    DeviceDiscoveryMode DiscoveryMode { get; }

    /// <summary>
    ///     Devices currently exposed by this provider.
    ///     The host marshals CollectionChanged to the UI thread.
    /// </summary>
    ObservableCollection<ITrackingDevice> Devices { get; }

    /// <summary> Optional provider-level settings UI root / MUST BE OF TYPE Avalonia.Controls.Control </summary>
    object ProviderSettingsRoot { get; }

    /// <summary> Whether this provider can manage more than one device at once </summary>
    bool SupportsMultipleDevices { get; }

    /// <summary>
    ///     This is called after the app loads the plugin
    /// </summary>
    Task OnLoad();

    /// <summary>
    ///     Create (or return the already existing) device for a saved serial.
    ///     Called for StaticOrManual providers on startup, and whenever the
    ///     user adds a device. Returns null if the device is unavailable.
    /// </summary>
    Task<ITrackingDevice> CreateDeviceAsync(string savedSerial = null, CancellationToken ct = default);

    /// <summary>
    ///     Remove a previously created device.
    ///     Only meaningful for providers that support multiple devices.
    /// </summary>
    Task RemoveDeviceAsync(ITrackingDevice device, CancellationToken ct = default);

    /// <summary>
    ///     This is called when the provider is closed / unloaded
    /// </summary>
    Task Shutdown();
}

/// <summary>
///     Base class for plugins exposing exactly one device instance.
///     The instance is created on OnLoad and returned from
///     CreateDeviceAsync for every configured serial.
/// </summary>
public abstract class SingleDeviceProvider<TDevice> : ITrackingDeviceProvider
    where TDevice : class, ITrackingDevice
{
    /// <summary> The single device instance owned by this provider </summary>
    protected TDevice Instance { get; private set; }

    public DeviceDiscoveryMode DiscoveryMode => DeviceDiscoveryMode.StaticOrManual;

    public ObservableCollection<ITrackingDevice> Devices { get; } = [];

    public virtual object ProviderSettingsRoot => null;

    public virtual bool SupportsMultipleDevices => false;

    /// <summary> Create the device instance owned by this provider </summary>
    protected abstract TDevice CreateInstance();

    public virtual async Task OnLoad()
    {
        Instance = CreateInstance();
        await Instance.OnLoad();
        Devices.Add(Instance);
    }

    public Task<ITrackingDevice> CreateDeviceAsync(string savedSerial = null, CancellationToken ct = default)
        => Task.FromResult<ITrackingDevice>(Instance);

    public Task RemoveDeviceAsync(ITrackingDevice device, CancellationToken ct = default)
        => Task.CompletedTask;

    public virtual Task Shutdown() => Instance?.Shutdown() ?? Task.CompletedTask;
}

/// <summary>
///     Implement this interface to receive tracking data from Amethyst
///     Your plugin will need to be explicitly selected by the user
/// </summary>
public interface IServiceEndpoint
{
    /// <summary>
    ///     Settings UI root / MUST BE OF TYPE Avalonia.Controls.Control
    ///     Return your implemented Control/UserControl, and that's basically it!
    /// </summary>
    object SettingsInterfaceRoot { get; }

    /// <summary>
    ///     These will indicate the device's status [OK is (int)0]
    ///     Both should be updated either on call or as frequent as possible
    /// </summary>
    [DefaultValue(-1)]
    int ServiceStatus { get; }

    /// <summary>
    ///     Device status string: to get your resources, use RequestLocalizedString
    /// </summary>
    [DefaultValue("Not Defined\nE_NOT_DEFINED\nStatus message not defined!")]
    string ServiceStatusString { get; }

    /// <summary>
    ///     Additional supported tracker types set
    ///     The mandatory ones are: waist, left foot, and right foot
    /// </summary>
    SortedSet<TrackerType> AdditionalSupportedTrackerTypes { get; }

    /// <summary>
    ///     Mark as true to tell the user that they need to restart/
    ///     /in case they want to add more trackers after spawning
    ///     This is the case with OpenVR, where settings need to be reloaded
    /// </summary>
    [DefaultValue(false)]
    bool IsRestartOnChangesNeeded { get; }

    /// <summary>
    ///     Controller input actions, for calibration and others
    ///     Also provides support for flip/freeze quick toggling
    ///     Leaving this null will result in marking the
    ///     manual calibration and input actions support as [false]
    /// </summary>
    InputActions ControllerInputActions { get; set; }

    /// <summary>
    ///     For AutoStartAmethyst: check if it's even possible
    ///     Mark as true to state that starting your app/service
    ///     / can automatically start Amethyst at the same time
    /// </summary>
    [DefaultValue(false)]
    bool CanAutoStartAmethyst { get; }

    /// <summary>
    ///     Check or set if starting the service should auto-start Amethyst
    ///     This is only available for a few actual cases, like OpenVR
    /// </summary>
    [DefaultValue(false)]
    bool AutoStartAmethyst { get; set; }

    /// <summary>
    ///     Check or set if closing the service should auto-close Amethyst
    ///     This is only available for a few actual cases, like OpenVR
    /// </summary>
    [DefaultValue(true)]
    bool AutoCloseAmethyst { get; set; }

    /// <summary>
    ///     Check if Amethyst is shown in the service dashboard or similar
    ///     This is only available for a few actual cases, like OpenVR
    /// </summary>
    [DefaultValue(true)]
    bool IsAmethystVisible { get; }

    /// <summary>
    ///     Check running system name, this is important for input
    /// </summary>
    /// <example>
    ///     "Oculus" | "VIVE" | "Index" | "WMR" | ...
    /// </example>
    [DefaultValue("Oculus")]
    string TrackingSystemName { get; }

    /// <summary>
    ///     The link to launch when 'View Docs' is clicked while
    ///     this service is reporting a status error.
    ///     Supports custom protocols, e.g. "host://link"
    ///     [Note: launched via Launcher.LaunchUriAsync]
    /// </summary>
    /// <example>
    ///     "https://contoso.com/"
    /// </example>
    [DefaultValue(null)]
    Uri ErrorDocsUri { get; }

    /// <summary>
    ///     Keeps all supported input actions that may be received from ProcessKeyInput
    ///     You will not be able to receive actions from unsupported TrackerType either
    /// </summary>
    [DefaultValue(null)]
    Dictionary<TrackerType, SortedSet<IKeyInputAction>> SupportedInputActions { get; }

    /// <summary>
    ///     Get the absolute pose of the HMD, calibrated against the play space
    ///     Return null if unknown to the service or unavailable
    ///     You'll need to provide this to support automatic calibration
    /// </summary>
    (Vector3 Position, Quaternion Orientation)? HeadsetPose { get; }

    /// <summary>
    ///     This is called after the app loads the plugin
    /// </summary>
    Task OnLoad();

    /// <summary>
    ///     This is called right before the pose compose
    /// </summary>
    void Heartbeat();

    /// <summary>
    ///     This initializes/connects to the service
    /// </summary>
    Task Initialize();

    /// <summary>
    ///     This is called when the service is closed
    /// </summary>
    Task Shutdown();

    /// <summary>
    ///     Implement if your service supports custom toasts
    ///     Services like OpenVR can show internal toasts
    /// </summary>
    void DisplayToast((string Title, string Text) message);

    /// <summary>
    ///     Request a restart of the tracking endpoint service
    /// </summary>
    bool? RequestServiceRestart(string reason, bool wantReply = false);

    /// <summary>
    ///     Find an already-existing tracker and get its pose
    ///     For no results found return null, also check if it's from amethyst
    /// </summary>
    TrackerBase GetTrackerPose(string contains, bool canBeFromAmethyst = true);

    /// <summary>
    ///     Set tracker states, add/spawn if not present yet
    ///     Default to the serial, update the role if needed
    ///     Returns the same vector with paired success property (or null)
    /// </summary>
    Task<IEnumerable<(TrackerBase Tracker, bool Success)>> SetTrackerStates(
        IEnumerable<TrackerBase> trackerBases, bool wantReply = true);

    /// <summary>
    ///     Update tracker positions and physics components
    ///     Check physics against null, they're passed as optional
    ///     Returns the same vector with paired success property (or null)
    /// </summary>
    Task<IEnumerable<(TrackerBase Tracker, bool Success)>> UpdateTrackerPoses(
        IEnumerable<TrackerBase> trackerBases, bool wantReply = true, CancellationToken? token = null);

    /// <summary>
    ///     Check connection: status, serialized status, combined ping time
    /// </summary>
    Task<(int Status, string StatusMessage, long PingTime)> TestConnection();

    /// <summary>
    ///     Process a key input event sent by a device, that was assigned and found
    /// </summary>
    Task ProcessKeyInput(IKeyInputAction action, object data,
        TrackerType? receiver, CancellationToken? token = null);
}

/// <summary>
///     Data of the plugin info bar shown in the main window.
///     Passing null to IAmethystHost.SetPluginInfoBar dismisses it.
/// </summary>
public record InfoBarData(
    string Title,
    string Message = null,
    PluginInfoBarSeverity Severity = PluginInfoBarSeverity.Informational,
    string ButtonLabel = null,
    Action ButtonClick = null,
    bool Closable = true);

/// <summary>
///     Severity of the plugin info bar, see InfoBarData.
///     (Named distinctly from FluentAvalonia's InfoBarSeverity to avoid
///     collisions in plugin sources importing both namespaces.)
/// </summary>
public enum PluginInfoBarSeverity
{
    /// <summary> Neutral, informational message </summary>
    Informational,

    /// <summary> Success confirmation </summary>
    Success,

    /// <summary> Warning, non-fatal </summary>
    Warning,

    /// <summary> Error, needs user attention </summary>
    Error
}

/// <summary>
///     Import this interface to invoke AME methods
/// </summary>
public interface IAmethystHost
{
    /// <summary>
    ///     Get the app storage handler
    /// </summary>
    IStorageProvider StorageProvider { get; }

    /// <summary>
    ///     Helper to get all joints' positions from the app, which are added in Amethyst.
    ///     Note: if joint's off, its trackingState will be ITrackedJointState::State_NotTracked
    ///     Note: [AppJointPoses] will always be returned raw and w/o tweaks/offsets
    ///     /     if you need the final ones, please consider writing an IServiceEndpoint
    /// </summary>
    List<TrackedJoint> AppJointPoses { get; }

    /// <summary>
    ///     Get the raw HMD yaw from the current service endpoint
    ///     Note: or 0 if the current service doesn't provide one
    /// </summary>
    double HmdOrientationYaw { get; }

    /// <summary>
    ///     Get the raw HMD pose from the current service endpoint
    ///     or (zero, identity) if the service doesn't provide one
    /// </summary>
    (Vector3 Position, Quaternion Orientation) HmdPose { get; }

    /// <summary>
    ///     Get Amethyst UI language
    /// </summary>
    string LanguageCode { get; }

    /// <summary>
    ///     Get Amethyst Docs (web) language
    /// </summary>
    string DocsLanguageCode { get; }

    /// <summary>
    ///     Get/Set a serialized object from/to the plugin settings
    ///     Access either via GetSetting (pass the desired Type,
    ///     and optionally the fallback value for) or SetSetting.
    ///     Types you save must either be serializable by ToString()
    ///     or the Newtonsoft.Json (JSON.NET) serialization library
    /// </summary>
    IPluginSettings PluginSettings { get; }

    /// <summary>
    ///    Helper class that provides path-related methods,
    ///    as Amethyst may be both packaged and unpackaged,
    ///    this aims to make path handling easier and safer.
    ///    In packaged mode, AppData will return shared, packaged AppData
    ///    and in unpackaged mode, AppData will be created near main exe.
    ///    This is to ensure portability and prevent the need for cleanup
    /// </summary>
    IPathHelper PathHelper { get; }

    /// <summary>
    ///     Get the current pose of the joint with the selected role, provided
    ///     by the device identified with [deviceKey] ("PluginId::Serial").
    ///     Returns null if the device or joint is unknown or unavailable.
    ///     Mark [calibrated] as [true] to get the calibrated joint pose
    ///     Note: poses are always returned raw and w/o tweaks/offsets
    ///     /     if you need the final ones, please consider writing an IServiceEndpoint
    /// </summary>
    (Vector3 Position, Quaternion Orientation)? GetJointPose(string deviceKey, TrackedJointType jointType, bool calibrated = false);

    /// <summary>
    ///     Get the current calibration transform of the device
    ///     identified with [deviceKey] ("PluginId::Serial")
    /// </summary>
    bool TryGetDeviceCalibration(string deviceKey, out DeviceCalibrationTransform transform);

    /// <summary>
    ///     Show or update the plugin info bar in the main window.
    ///     Passing null dismisses it; if there's no bar, passing data shows it.
    ///     Replaces the old reflection hack used for the relay info bar
    /// </summary>
    void SetPluginInfoBar(InfoBarData data);

    /// <summary>
    ///     Run the requested commands with elevated (administrator) privileges.
    ///     The user is asked for confirmation before anything is executed;
    ///     see Elevation.cs for the request/result records
    /// </summary>
    Task<ElevatedCommandResult> RunElevatedAsync(ElevatedCommandRequest request,
        IProgress<string> logOutput = null, CancellationToken ct = default);

    /// <summary>
    ///     Get all devices currently added/loaded into Amethyst,
    ///     with their identities, for plugin inspection if needed
    /// </summary>
    IReadOnlyList<(DeviceIdentity Identity, ITrackingDevice Device)> GetActiveDevices();

    /// <summary>
    ///     Check if a tracker with the specified role is enabled and active
    /// </summary>
    bool IsTrackerEnabled(TrackerType trackerType);

    /// <summary>
    ///     Lock the main update loop while in scope with [lock (UpdateThreadLock) { }]
    ///     This will block AME from updating while locked, and also wait for when the/
    ///     / lock is available => multiple plugins can never lock it at the same time!
    /// </summary>
    object UpdateThreadLock { get; }

    /// <summary>
    ///     Log a message to Amethyst logs : handler
    /// </summary>
    void Log(string message, LogSeverity severity = LogSeverity.Info, [CallerLineNumber] int lineNumber = 0,
        [CallerFilePath] string filePath = "", [CallerMemberName] string memberName = "");

    /// <summary>
    ///     Log a message to Amethyst logs : handler
    /// </summary>
    void Log(object message, LogSeverity severity = LogSeverity.Info, [CallerLineNumber] int lineNumber = 0,
        [CallerFilePath] string filePath = "", [CallerMemberName] string memberName = "");

    /// <summary>
    ///     Play a sound from the resources
    /// </summary>
    void PlayAppSound(SoundType sound);

    /// <summary>
    ///     Request a refresh of the status/name/etc. interface
    /// </summary>
    void RefreshStatusInterface();

    /// <summary>
    ///     Request a string from AME resources, empty for no match
    ///     Warning: The primarily searched resource is the device-provided one!
    /// </summary>
    string RequestLocalizedString(string key);

    /// <summary>
    ///     Request a folder to be set as device's AME resources,
    ///     you can access these resources with the lower function later (after onLoad)
    ///     Warning: Resources are containerized and can't be accessed in-between devices!
    ///     Warning: The default root is "[plugin_folder_path]/resources/Strings"!
    /// </summary>
    bool SetLocalizationResourcesRoot(string path);

    /// <summary>
    ///     Show a desktop toast notification
    /// </summary>
    void DisplayToast((string Title, string Text) message);

    /// <summary>
    ///     Request an application exit, non-fatal by default
    ///     Mark fatal as true to show the crash handler with your message
    /// </summary>
    void RequestExit(string message, bool fatal = false);

    /// <summary>
    ///     Process a key input action called from a single joint
    ///     The handler will check whether the action is used anywhere,
    ///     and trigger the linked output action if applicable
    /// </summary>
    /// <param name="action">
    ///     Definition of the input action called
    /// </param>
    /// <param name="data">
    ///     Data to be sent, involved with the action
    /// </param>
    void ReceiveKeyInput(IKeyInputAction action, object data);

    /// <summary>
    ///     Check whether a KeyInputAction is used for anything
    ///     Devices may use this to skip updating unused actions
    /// </summary>
    /// <param name="action">
    ///     Definition of the input action to validate
    /// </param>
    bool CheckInputActionIsUsed(IKeyInputAction action);
}

/// <summary>
///     Implement this interface and put its type inside your plugin metadata
///     under "DependencyInstaller" for dependency installation functionality
///     Note: you should only use basic/local functionality, as it is unknown
///     whether the load context will contain any external libraries you may
///     be relying on - like framework or device proprietary SDKs and such, etc.
/// </summary>
public interface IDependencyInstaller
{
    /// <summary>
    ///     The list of dependencies that will need to be installed,
    ///     or tools that can be optionally included, see IDependency
    /// </summary>
    List<IDependency> Dependencies { get; }

    /// <summary>
    ///     The list of fixes that may need to be applied,
    ///     or tools that can be included, see the IFix class
    /// </summary>
    List<IFix> Fixes { get; }

    /// <summary>
    ///     The localization host, use it to request your strings
    ///     Note: this property will be overwritten by Amethyst
    ///     upon the initialization of your implemented class!
    ///     You may use it ONLY after it's done constructing
    /// </summary>
    ILocalizationHost Host { get; set; }

    /// <summary>
    ///     Use this interface to invoke AME localization methods
    /// </summary>
    public interface ILocalizationHost
    {
        /// <summary>
        ///     Get Amethyst UI language
        /// </summary>
        string LanguageCode { get; }

        /// <summary>
        ///     Get Amethyst Docs (web) language
        /// </summary>
        string DocsLanguageCode { get; }

        /// <summary>
        ///     Get the app storage handler
        /// </summary>
        IStorageProvider StorageProvider { get; }

        /// <summary>
        ///     Log a message to Amethyst logs : handler
        /// </summary>
        void Log(string message, LogSeverity severity = LogSeverity.Info, [CallerLineNumber] int lineNumber = 0,
            [CallerFilePath] string filePath = "", [CallerMemberName] string memberName = "");

        /// <summary>
        ///     Log a message to Amethyst logs : handler
        /// </summary>
        void Log(object message, LogSeverity severity = LogSeverity.Info, [CallerLineNumber] int lineNumber = 0,
            [CallerFilePath] string filePath = "", [CallerMemberName] string memberName = "");

        /// <summary>
        ///     Request a string from AME resources, empty for no match
        ///     Warning: The primarily searched resource is the device-provided one!
        /// </summary>
        string RequestLocalizedString(string key);

        /// <summary>
        ///     Request a folder to be set as device's AME resources,
        ///     you can access these resources with the lower function later (after onLoad)
        ///     Warning: Resources are containerized and can't be accessed in-between devices!
        ///     Warning: The default root is "[plugin_folder_path]/resources/Strings"!
        /// </summary>
        bool SetLocalizationResourcesRoot(string path);

        /// <summary>
        ///     Run the requested commands with elevated (administrator) privileges.
        ///     The user is asked for confirmation before anything is executed;
        ///     see Elevation.cs for the request/result records
        /// </summary>
        Task<ElevatedCommandResult> RunElevatedAsync(ElevatedCommandRequest request,
            IProgress<string> logOutput = null, CancellationToken ct = default);
    }
}

/// <summary>
///     Implement this interface and put its type inside your plugin metadata
///     under "CoreSetupData" for Amethyst to use it during on-boarding setup
///     Note: you should only use basic/local functionality, as it is unknown
///     whether the load context will contain any external libraries you may
///     be relying on - like framework or device proprietary SDKs and such
///     Note: this is reserved for plugins published by K2VR Team and there
///     is no guarantee that vendor plugins will show up during primary setup
/// </summary>
public interface ICoreSetupData
{
    /// <summary>
    ///     The icon that will be shown during on-boarding setup
    ///     Note: MUST BE OF Avalonia.Controls.Control (e.g. PathIcon)
    ///     Note: This icon will be auto-scaled, keep it high-res
    /// </summary>
    object PluginIcon { get; }

    /// <summary>
    ///     The name of the group the plugin (device/service)
    ///     will be put into during the setup. Think of it as
    ///     about the RadioButton group that links them together
    ///     Note: case-sensitive, treated the same as serials
    /// </summary>
    string GroupName { get; }

    /// <summary>
    ///     States whether the plugin is an ITrackingDevice or
    ///     an IServiceEndpoint, put one of these typeof-s here
    ///     Note: this has to match with the plugin type,
    ///     and is here because MEF will be unavailable at the
    ///     point of scanning the core setup data from plugins
    /// </summary>
    Type PluginType { get; }

    /// <summary>
    ///     Variant metadata of this plugin, if it exposes a device variant.
    ///     Defaults to null for plugins that do not expose a device variant.
    /// </summary>
    IDeviceVariantMetadata Variant => null;

    /// <summary>
    ///     Optional info dialog shown when this plugin is selected during
    ///     setup. Defaults to null (no dialog).
    /// </summary>
    SetupInfoDialogData InfoDialog => null;
}
