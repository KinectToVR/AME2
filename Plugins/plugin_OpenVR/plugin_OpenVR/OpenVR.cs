using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Amethyst.Contract;
using Avalonia.Controls;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using plugin_OpenVR.Pages;
using plugin_OpenVR.Utils;
using Valve.VR;
using Exception = System.Exception;

#pragma warning disable VSTHRD002 // Avoid problematic synchronous waits

namespace plugin_OpenVR;

[Export(typeof(IServiceEndpoint))]
[ExportMetadata("Name", "SteamVR")]
[ExportMetadata("Guid", "K2VRTEAM-AME2-APII-SNDP-SENDPTOPENVR")]
[ExportMetadata("Publisher", "K2VR Team")]
[ExportMetadata("Version", "3.0.0.0")]
[ExportMetadata("Website", "https://github.com/KinectToVR/AME2")]
[ExportMetadata("DependencyInstaller", typeof(DriverInstaller))]
[ExportMetadata("CoreSetupData", typeof(SetupData))]
public class SteamVR : IServiceEndpoint, IPoseInterceptSink
{
    private const string NullDriverBackupSettingKey = "NullDriverSettingsBackup";

    private InputActions _controllerInputActions = new()
    {
        CalibrationConfirmed = (_, _) => { },
        CalibrationModeChanged = (_, _) => { },
        SkeletonFlipToggled = (_, _) => { },
        TrackingFreezeToggled = (_, _) => { }
    };

    private uint _vrNotificationId;
    private ulong _vrOverlayHandle = OpenVR.k_ulOverlayHandleInvalid;
    private int _serviceStatus;
    private bool _lastHooksActiveState = true;
    private static bool _logInputVerbose;

    private readonly object _interceptLock = new();
    private List<InterceptableDeviceInfo> _interceptableDevices = [];
    private Dictionary<string, uint> _targetKeyToDeviceId = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<uint, string> _deviceIdToControllerType = [];
    private RawDevicesTapProvider _rawDevicesTap;

    public SteamVR()
    {
        Instance = this;
    }

    public static SteamVR Instance { get; set; }

    public static bool LogInputVerbose
    {
        get => _logInputVerbose;
        set
        {
            _logInputVerbose = value;
            Instance?.Host?.Log($"Changed verbose input logging to: {value}");
        }
    }

    // Unified single driver target on Windows & Linux
    public string DriverFolderName => "00Amethyst";
    public bool IsStandableSupportEnabled { get; set; } // Managed by SettingsPage

    public SteamEvrInput VrInput { get; set; }
    public static SteamEvrInput VrInputStatic { get; set; }
    public static bool Initialized { get; private set; }
    private static object InitLock { get; } = new();

    private bool PluginLoaded { get; set; }
    private UserControl InterfaceRoot { get; set; }
    private SettingsPage Settings { get; set; }

    private ShmTransport ShmTransport { get; set; }
    private ShmRpcClient ShmClient { get; set; }
    private Exception ServerDriverException { get; set; }

    public EVRInitError LastOpenVrInitError { get; private set; } = EVRInitError.None;

    public bool IsMissingHmdError =>
        LastOpenVrInitError is EVRInitError.Init_HmdNotFound or EVRInitError.Init_HmdNotFoundPresenceFailed;

    public bool IsNullHmdActive =>
        (ShmClient?.NullHmdActive ?? false) || IsNullDriverEnabledInSettings();

    private Vector3 VrPlayspaceTranslation =>
        OpenVR.System.GetRawZeroPoseToStandingAbsoluteTrackingPose().GetPosition();

    private Quaternion VrPlayspaceOrientationQuaternion =>
        OpenVR.System.GetRawZeroPoseToStandingAbsoluteTrackingPose().GetOrientation();

    [Import(typeof(IAmethystHost))] public IAmethystHost Host { get; set; }

    public static IAmethystHost HostStatic { get; set; }

    private Dictionary<TrackerType, SortedSet<IKeyInputAction>> _supportedInputActions => new()
    {
        {
            TrackerType.TrackerLeftHand, [
                new KeyInputAction<bool>
                {
                    Name = "Left Menu", Description = "Left controller's menu button", Guid = "1A3ABE96-B1B3-4ABF-9969-C87BB15B2C13", GetHost = () => Host
                },
                new KeyInputAction<bool>
                {
                    Name = "Left Trigger", Description = "Left controller's trigger button", Guid = "54B78337-23B6-4E36-A9C8-047061FB9256", GetHost = () => Host
                },
                new KeyInputAction<bool>
                {
                    Name = "Left Grip", Description = "Left controller's grip button", Guid = "36DE93FB-01DD-4DEC-ACE6-E9ADD96027B7", GetHost = () => Host
                },
                new KeyInputAction<bool>
                {
                    Name = "Left X", Description = "Left controller's X button", Guid = "DAE6AD34-B3E4-46D0-AFEE-1CACFB1387A1", GetHost = () => Host
                },
                new KeyInputAction<bool>
                {
                    Name = "Left Y", Description = "Left controller's Y button", Guid = "130B197B-EFC9-4A3A-9D3F-91A35BB83291", GetHost = () => Host
                },
                new KeyInputAction<double>
                {
                    Name = "Left Joystick X",
                    Description = "Left controller joystick's X axis",
                    Guid = "5F519116-9A5C-48BA-9693-D9A3741AF0AB",
                    GetHost = () => Host
                },
                new KeyInputAction<double>
                {
                    Name = "Left Joystick Y",
                    Description = "Left controller joystick's Y axis",
                    Guid = "FF80F249-7F8D-4FA1-AC88-B9A1F5D623CB",
                    GetHost = () => Host
                }
            ]
        },
        {
            TrackerType.TrackerRightHand, [
                new KeyInputAction<bool>
                {
                    Name = "Right Menu", Description = "Right controller's menu button", Guid = "6169CB90-4997-4266-AC33-83FF3FEF16AA", GetHost = () => Host
                },
                new KeyInputAction<bool>
                {
                    Name = "Right Trigger",
                    Description = "Right controller's trigger button",
                    Guid = "CC84BF86-6846-4A7D-9111-7919F22D0FA7",
                    GetHost = () => Host
                },
                new KeyInputAction<bool>
                {
                    Name = "Right Grip", Description = "Right controller's grip button", Guid = "65EAFD83-C5D6-496F-BA3C-7FB0F9FED824", GetHost = () => Host
                },
                new KeyInputAction<bool>
                {
                    Name = "Right A", Description = "Right controller's A button", Guid = "98279522-D951-4EAC-9705-71EB5A9151D0", GetHost = () => Host
                },
                new KeyInputAction<bool>
                {
                    Name = "Right B", Description = "Right controller's B button", Guid = "1D7238C7-3391-44BA-B40F-5F33AEE64114", GetHost = () => Host
                },
                new KeyInputAction<double>
                {
                    Name = "Right Joystick X",
                    Description = "Right controller joystick's X axis",
                    Guid = "46CD8C05-16F6-42D5-9265-133E57E0933B",
                    GetHost = () => Host
                },
                new KeyInputAction<double>
                {
                    Name = "Right Joystick Y",
                    Description = "Right controller joystick's Y axis",
                    Guid = "14E62950-A538-422E-B688-82CCB5B1E179",
                    GetHost = () => Host
                }
            ]
        }
    };

    public bool IsControllerEmulationEnabled =>
        Host is not null &&
        (Host.IsTrackerEnabled(TrackerType.TrackerLeftHand) ||
         Host.IsTrackerEnabled(TrackerType.TrackerRightHand));

    public bool IsHeadsetEmulationEnabled =>
        Host is not null && Host.IsTrackerEnabled(TrackerType.TrackerHead);

    public bool IsEmulationEnabled =>
        IsControllerEmulationEnabled || IsHeadsetEmulationEnabled;

    public bool CanAutoStartAmethyst => true;
    public object SettingsInterfaceRoot => InterfaceRoot;

    public int? ServiceStatusSoftLock { get; set; }

    public bool IsLegacyDriverInPaths => OpenVrPaths.TryRead()?.external_drivers.Any(x =>
        !string.IsNullOrEmpty(x) &&
        x.EndsWith("Amethyst", StringComparison.OrdinalIgnoreCase) &&
        !x.EndsWith("00Amethyst", StringComparison.OrdinalIgnoreCase) &&
        !VrHelper.IsValidUnifiedDriverDirectory(x)) ?? false;

    public bool IsUnifiedDriverInPaths => OpenVrPaths.TryRead()?.external_drivers.Any(
        VrHelper.IsValidUnifiedDriverDirectory) ?? false;

    public int ServiceStatus
    {
        get => ServiceStatusSoftLock ?? _serviceStatus;
        private set
        {
            if (value is -110 or -111)
            {
                ServiceStatusSoftLock = value;
                UpdatePluginInfoBar();
                return;
            }

            _serviceStatus = value;
            ServiceStatusSoftLock = null;
            UpdatePluginInfoBar();
        }
    }

    private void UpdatePluginInfoBar()
    {
        if (Host is null) return;

        if (ServiceStatus == -110)
        {
            Host.SetPluginInfoBar(new InfoBarData(
                Host.RequestLocalizedString("/ServerStatuses/-110/Title"),
                Host.RequestLocalizedString("/ServerStatuses/-110/Content"),
                PluginInfoBarSeverity.Error,
                Host.RequestLocalizedString("/SettingsPage/Buttons/ReRegister"),
                () => Settings?.ReRegisterButton_OnClick(null, null),
                Closable: false));
        }
        else if (ServiceStatus == -111 || (Initialized && ShmClient is { IsDriverAlive: true, HooksActive: false }))
        {
            Host.SetPluginInfoBar(new InfoBarData(
                Host.RequestLocalizedString("/ServerStatuses/-111/Title"),
                Host.RequestLocalizedString("/ServerStatuses/-111/Content"),
                PluginInfoBarSeverity.Warning,
                Host.RequestLocalizedString("/SettingsPage/Buttons/ReRegister"),
                () => Settings?.ReRegisterButton_OnClick(null, null),
                Closable: true));
        }
        else
        {
            Host.SetPluginInfoBar(null);
        }
    }

    [DefaultValue("Not Defined\nE_NOT_DEFINED\nStatus message not defined!")]
    public string ServiceStatusString => PluginLoaded ?
        ServiceStatus switch
        {
            0 => Host.RequestLocalizedString("/ServerStatuses/Success")
                .Replace("{0}", ServiceStatus.ToString()),

            1 when VrHelper.IsOpenVrElevated() =>
                Host.RequestLocalizedString("/ServerStatuses/OpenVRElevatedError")
                    .Replace("{0}", "0x80070005"),

            1 when VrHelper.IsCurrentProcessElevated() =>
                Host.RequestLocalizedString("/ServerStatuses/AmethystElevatedError")
                    .Replace("{0}", "0x80080017"),

            1 => Host.RequestLocalizedString("/ServerStatuses/OpenVRError")
                .Replace("{0}", ServiceStatus.ToString()),

            2 => Host.RequestLocalizedString("/ServerStatuses/IVRInputError")
                .Replace("{0}", ServiceStatus.ToString()),

            -1 => Host.RequestLocalizedString("/ServerStatuses/ConnectionError")
                .Replace("{0}", ServiceStatus.ToString()),

            -10 => Host.RequestLocalizedString("/ServerStatuses/Exception")
                .Replace("{0}", ServiceStatus.ToString())
                .Replace("{1}", ServerDriverException?.Message ?? "Unknown"),

            -2 => Host.RequestLocalizedString("/ServerStatuses/RPCChannelFailure")
                .Replace("{0}", ServiceStatus.ToString()),

            10 => Host.RequestLocalizedString("/ServerStatuses/ServerFailure")
                .Replace("{0}", ServiceStatus.ToString()),

            -110 => Host.RequestLocalizedString("/ServerStatuses/NeedsEmulation")
                .Replace("{0}", ServiceStatus.ToString()),

            -111 => Host.RequestLocalizedString("/ServerStatuses/EmulationEnabled")
                .Replace("{0}", ServiceStatus.ToString()),

            _ => Host.RequestLocalizedString("/ServerStatuses/WTF")
        } :
        $"Undefined: {ServiceStatus}\nE_UNDEFINED\nSomething weird has happened, though we can't tell what.";

    public Uri ErrorDocsUri => new(ServiceStatus switch
    {
        -10 => $"https://docs.k2vr.tech/{Host?.DocsLanguageCode ?? "en"}/app/steamvr-driver-codes/#2",
        -1 => $"https://docs.k2vr.tech/{Host?.DocsLanguageCode ?? "en"}/app/steamvr-driver-codes/#3",
        _ => $"https://docs.k2vr.tech/{Host?.DocsLanguageCode ?? "en"}/app/steamvr-driver-codes/#6"
    });

    public Dictionary<TrackerType, SortedSet<IKeyInputAction>> SupportedInputActions =>
        Host is not null && (Host.IsTrackerEnabled(TrackerType.TrackerLeftHand) ||
                             Host.IsTrackerEnabled(TrackerType.TrackerRightHand))
            ? _supportedInputActions
            : [];

    public SortedSet<TrackerType> AdditionalSupportedTrackerTypes =>
    [
        TrackerType.TrackerHanded,
        TrackerType.TrackerLeftShoulder,
        TrackerType.TrackerRightShoulder,
        TrackerType.TrackerLeftElbow,
        TrackerType.TrackerRightElbow,
        TrackerType.TrackerLeftKnee,
        TrackerType.TrackerRightKnee,
        TrackerType.TrackerChest,
        TrackerType.TrackerCamera,
        TrackerType.TrackerKeyboard,
        TrackerType.TrackerHead,
        TrackerType.TrackerLeftHand,
        TrackerType.TrackerRightHand
    ];

    public bool IsRestartOnChangesNeeded => true;

    public InputActions ControllerInputActions
    {
        get => IsControllerEmulationEnabled ? null : _controllerInputActions;
        set => _controllerInputActions = value;
    }

    public bool AutoStartAmethyst
    {
        get => OpenVR.Applications?.GetApplicationAutoLaunch("K2VR.Amethyst") ?? false;
        set
        {
            if (!Initialized || OpenVR.Applications is null) return;
            Settings?.InstallVrApplicationManifest();
            var appError = OpenVR.Applications.SetApplicationAutoLaunch("K2VR.Amethyst", value);

            if (appError != EVRApplicationError.None)
            {
                Host.Log("Amethyst manifest not installed! Error: " +
                         $"{OpenVR.Applications.GetApplicationsErrorNameFromEnum(appError)}", LogSeverity.Warning);
            }
        }
    }

    public bool AutoCloseAmethyst
    {
        get => _vrOverlayHandle != OpenVR.k_ulOverlayHandleInvalid;
        set { }
    }

    public bool IsAmethystVisible
    {
        get
        {
            if (!Initialized || OpenVR.System is null || OpenVR.Overlay is null) return true;

            if (IsNullHmdActive)
                return true;

            StringBuilder systemStringBuilder = new(1024);
            var propertyError = ETrackedPropertyError.TrackedProp_Success;
            OpenVR.System.GetStringTrackedDeviceProperty(
                OpenVR.k_unTrackedDeviceIndex_Hmd, ETrackedDeviceProperty.Prop_TrackingSystemName_String,
                systemStringBuilder, 1024, ref propertyError);

            if (systemStringBuilder.ToString().Contains("null", StringComparison.OrdinalIgnoreCase) ||
                propertyError != ETrackedPropertyError.TrackedProp_Success)
                return true;

            var status = OpenVR.System.GetTrackedDeviceActivityLevel(OpenVR.k_unTrackedDeviceIndex_Hmd);
            if (status != EDeviceActivityLevel.k_EDeviceActivityLevel_UserInteraction &&
                status != EDeviceActivityLevel.k_EDeviceActivityLevel_UserInteraction_Timeout)
                return false;

            return OpenVR.Overlay?.IsDashboardVisible() ?? false;
        }
    }

    public string TrackingSystemName
    {
        get
        {
            if (!Initialized || OpenVR.System is null) return null;
            var controllerModel = new StringBuilder(1024);
            var error = ETrackedPropertyError.TrackedProp_Success;

            OpenVR.System.GetStringTrackedDeviceProperty(
                OpenVR.System.GetTrackedDeviceIndexForControllerRole(
                    ETrackedControllerRole.LeftHand),
                ETrackedDeviceProperty.Prop_ModelNumber_String,
                controllerModel, 1024, ref error);

            return controllerModel.ToString();
        }
    }

    #region IPoseInterceptSink

    public bool IsInterceptAvailable => Initialized && ShmClient is { HooksActive: true };

    public ITrackingDeviceProvider RawDevicesTap => _rawDevicesTap;

    public IReadOnlyList<InterceptableDeviceInfo> GetInterceptableDevices()
    {
        lock (_interceptLock)
            return _interceptableDevices.ToList();
    }

    public bool TryResolveRuntimeDeviceId(string targetKey, out uint runtimeDeviceId)
    {
        if (string.IsNullOrEmpty(targetKey))
        {
            runtimeDeviceId = 0;
            return false;
        }

        lock (_interceptLock)
            return _targetKeyToDeviceId.TryGetValue(targetKey, out runtimeDeviceId);
    }

    public Task<bool> SetInterceptEnabledAsync(uint runtimeDeviceId, bool enabled, CancellationToken ct = default)
    {
        if (ShmClient is null || !IsInterceptAvailable)
            return Task.FromResult(false);

        return ShmClient.SetInterceptEnabledAsync(runtimeDeviceId, enabled, ct);
    }

    public void WritePoseOverrides(ReadOnlySpan<PoseOverrideCommand> commands)
    {
        if (ShmClient is null || !IsInterceptAvailable)
            return;

        ShmClient.PulseHostHeartbeat();
        for (int i = 0; i < commands.Length; i++)
            ShmClient.WritePoseOverride(commands[i]);
    }

    public async Task<bool> RegisterInterceptDriverAsync(CancellationToken ct = default)
    {
        if (Host is null)
            return false;

        try
        {
            var local00AmethystPath = Path.Join(Host.PathHelper.LocalFolder.FullName, DriverFolderName);
            await Task.Run(() =>
            {
                var pluginDir = Directory.GetParent(Assembly.GetExecutingAssembly().Location)?.FullName;
                if (!string.IsNullOrEmpty(pluginDir))
                {
                    var packagedDriverDir = new DirectoryInfo(Path.Join(pluginDir, "Driver", DriverFolderName));
                    if (VrHelper.IsValidUnifiedDriverDirectory(packagedDriverDir.FullName))
                    {
                        Directory.CreateDirectory(local00AmethystPath);
                        packagedDriverDir.CopyToFolder(local00AmethystPath);
                    }
                }
            }, ct).ConfigureAwait(false);

            if (!VrHelper.IsValidUnifiedDriverDirectory(local00AmethystPath))
            {
                Host.Log($"00Amethyst driver directory not found or incomplete at: {local00AmethystPath}", LogSeverity.Warning);
                return false;
            }

            var openVrPaths = OpenVrPaths.TryRead();
            if (openVrPaths is null)
            {
                Host.Log("Unable to read openvrpaths.vrpath while registering 00Amethyst.", LogSeverity.Warning);
                return false;
            }

            openVrPaths.RegisterUnified00Amethyst(local00AmethystPath);

            try
            {
                var resultPaths = new VrHelper().UpdateSteamPaths();
                if (resultPaths.Exists.VrSettingsExist && File.Exists(resultPaths.Path.VrSettingsPath))
                {
                    var steamVrSettings = JObject.Parse(
                        await File.ReadAllTextAsync(resultPaths.Path.VrSettingsPath, ct).ConfigureAwait(false));
                    steamVrSettings.Remove("driver_Amethyst");
                    steamVrSettings.Remove("driver_00Amethyst");
                    steamVrSettings.Add("driver_00Amethyst", JObject.FromObject(
                        new { enable = true, blocked_by_safe_mode = false }));

                    await File.WriteAllTextAsync(
                        resultPaths.Path.VrSettingsPath, steamVrSettings.ToString(), ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Host.Log($"Updating steamvr.vrsettings during 00Amethyst registration failed: {ex.Message}", LogSeverity.Warning);
            }

            RequestServiceRestart("Register 00Amethyst driver");
            return true;
        }
        catch (Exception ex)
        {
            Host.Log($"Failed to register 00Amethyst driver: {ex.Message}", LogSeverity.Error);
            return false;
        }
    }

    #endregion

    public Task OnLoad()
    {
        VrInput ??= new SteamEvrInput(Host, this);
        VrInputStatic = VrInput;
        HostStatic = Host;

        EnsureShmOpened();

        Settings = new SettingsPage { DataParent = this, Host = Host };
        InterfaceRoot = Settings;

        PluginLoaded = true;
        IsStandableSupportEnabled = Host?.PluginSettings
            .GetSetting("StandableSupport", false) ?? false;

        return Task.CompletedTask;
    }

    public async Task Initialize()
    {
        ServiceStatus = 0;

        if (VrHelper.IsCurrentProcessElevated() != VrHelper.IsOpenVrElevated() ||
            !await Task.Run(OpenVrStartup))
        {
            ServiceStatus = 1;
            Settings?.RefreshNullDriverMenuVisibility();
            return;
        }

        Settings?.InstallVrApplicationManifest();
        UpdateBindingTexts();
        EvrActionsStartup();

        await K2ServerDriverRefresh();
        RefreshInterceptableDevices();
        Settings?.RefreshNullDriverMenuVisibility();
    }

    public void Heartbeat()
    {
        try
        {
            ShmClient?.PulseHostHeartbeat();

            lock (InitLock)
            {
                UpdateInputBindings();
                ParseVrEvents();
            }

            if (Initialized && ShmTransport is { IsMapped: true })
            {
                // Detect any newly present external devices in SHM not yet indexed
                if (HasUnindexedPresentShmDevice())
                    RefreshInterceptableDevices();

                _rawDevicesTap?.UpdateAllFromShm();

                bool hooksNow = ShmClient?.HooksActive ?? false;
                if (hooksNow != _lastHooksActiveState)
                {
                    _lastHooksActiveState = hooksNow;
                    UpdatePluginInfoBar();
                }
            }
        }
        catch (Exception e)
        {
            Host?.Log("Exception processing a heart beat call! " +
                      $"Message: {e.Message}", LogSeverity.Error);
        }
    }

    public Task Shutdown()
    {
        lock (InitLock)
        lock (Host.UpdateThreadLock)
        {
            Initialized = false;
            OpenVR.Shutdown();

            ShmClient?.Dispose();
            ShmClient = null;
            ShmTransport?.Dispose();
            ShmTransport = null;

            ServiceStatus = 1;
            Host?.RefreshStatusInterface();
        }

        return Task.CompletedTask;
    }

    public void DisplayToast((string Title, string Text) message)
    {
        if (_vrOverlayHandle == OpenVR.k_ulOverlayHandleInvalid ||
            string.IsNullOrEmpty(message.Title) ||
            string.IsNullOrEmpty(message.Text)) return;

        if (_vrNotificationId != 0)
            OpenVR.Notifications?.RemoveNotification(_vrNotificationId);

        var notificationBitmap = new NotificationBitmap_t();
        OpenVR.Notifications?.CreateNotification(
            _vrOverlayHandle, 0, EVRNotificationType.Transient,
            message.Title + '\n' + message.Text, EVRNotificationStyle.Application,
            ref notificationBitmap, ref _vrNotificationId);
    }

    public bool? RequestServiceRestart(string reason, bool wantReply = false)
    {
        try
        {
            if (!Initialized || OpenVR.System is null || ShmClient is null)
                return wantReply ? false : null;

            _ = ShmClient.RequestVrRestartAsync(reason);
            return true;
        }
        catch (Exception)
        {
            return wantReply ? false : null;
        }
    }

    public unsafe (Vector3 Position, Quaternion Orientation)? HeadsetPose
    {
        get
        {
            if (!Initialized || OpenVR.System is null)
                return (Vector3.Zero, Quaternion.Identity);

            // Prefer pre-hook raw HMD pose from 00Amethyst SHM tap when hooks are active
            if (ShmClient is { HooksActive: true } &&
                ShmTransport is { IsMapped: true } &&
                ShmTransport.TryReadRawExternalDevice(OpenVR.k_unTrackedDeviceIndex_Hmd, out var rawHmd) &&
                (rawHmd.Flags & ShmConstants.RawFlagPresent) != 0u)
            {
                // Null HMD is permanently static at (0,0,0): return null only when headset
                // emulation is enabled so CalibrationView switches to 1-point Fixed-Height
                // Calibration, while keeping standard calibration when Head is disabled.
                if (IsHeadsetEmulationEnabled && (rawHmd.Flags & ShmConstants.RawFlagIsNullDriver) != 0u)
                    return null;

                var pos = new Vector3(rawHmd.PosRawWorld[0], rawHmd.PosRawWorld[1], rawHmd.PosRawWorld[2]);
                var rot = new Quaternion(rawHmd.RotRawWorld[0], rawHmd.RotRawWorld[1], rawHmd.RotRawWorld[2], rawHmd.RotRawWorld[3]);
                if (rot.LengthSquared() < 1e-8f) rot = Quaternion.Identity;
                return (pos, Quaternion.Normalize(rot));
            }

            // Fallback to OpenVR.System when HooksActive == 0
            if (IsHeadsetEmulationEnabled && IsNullHmdActive)
                return null;

            var devicePose = new TrackedDevicePose_t[1];
            OpenVR.System.GetDeviceToAbsoluteTrackingPose(
                ETrackingUniverseOrigin.TrackingUniverseStanding, 0, devicePose);

            if (OpenVR.System.GetTrackedDeviceClass(0) != ETrackedDeviceClass.HMD)
                return (Vector3.Zero, Quaternion.Identity);

            (Vector3 Position, Quaternion Orientation) raw =
                (devicePose[0].mDeviceToAbsoluteTracking.GetPosition(),
                    devicePose[0].mDeviceToAbsoluteTracking.GetOrientation());

            return (IsHeadsetEmulationEnabled
                    ? Vector3.Zero
                    : Vector3.Transform(raw.Position - VrPlayspaceTranslation,
                        Quaternion.Inverse(VrPlayspaceOrientationQuaternion)),
                Quaternion.Inverse(VrPlayspaceOrientationQuaternion) * raw.Orientation);
        }
    }

    public unsafe TrackerBase GetTrackerPose(string contains, bool canBeFromAmethyst = true)
    {
        if (!Initialized || OpenVR.System is null) return null;

        // Route external (non-Amethyst) tracker reads (e.g. ExtFlip) through RawExternalDevices[64] SHM tap when HooksActive
        if (!canBeFromAmethyst && ShmClient is { HooksActive: true } && ShmTransport is { IsMapped: true })
        {
            List<InterceptableDeviceInfo> snapshot;
            Dictionary<uint, string> ctrlTypes;
            lock (_interceptLock)
            {
                snapshot = _interceptableDevices.ToList();
                ctrlTypes = new Dictionary<uint, string>(_deviceIdToControllerType);
            }

            foreach (var dev in snapshot)
            {
                bool matches =
                    (ctrlTypes.TryGetValue(dev.RuntimeDeviceId, out var ct) &&
                     ct.IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    dev.Serial.IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    dev.DisplayName.IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0;

                if (!matches) continue;

                if (ShmTransport.TryReadRawExternalDevice(dev.RuntimeDeviceId, out var rawSlot) &&
                    (rawSlot.Flags & ShmConstants.RawFlagPresent) != 0u &&
                    (rawSlot.Flags & ShmConstants.RawFlagIsAmethystOwned) == 0u &&
                    (rawSlot.Flags & ShmConstants.RawFlagConnected) != 0u)
                {
                    var rot = new Quaternion(
                        rawSlot.RotRawWorld[0], rawSlot.RotRawWorld[1],
                        rawSlot.RotRawWorld[2], rawSlot.RotRawWorld[3]);
                    if (rot.LengthSquared() < 1e-8f) rot = Quaternion.Identity;

                    return new TrackerBase
                    {
                        Serial = dev.Serial,
                        Role = TrackerType.TrackerWaist,
                        ConnectionState = true,
                        TrackingState = (rawSlot.Flags & ShmConstants.RawFlagPoseValid) != 0u
                            ? TrackedJointState.StateTracked
                            : TrackedJointState.StateInferred,
                        Position = new Vector3(rawSlot.PosRawWorld[0], rawSlot.PosRawWorld[1], rawSlot.PosRawWorld[2]),
                        Orientation = Quaternion.Normalize(rot),
                        Velocity = new Vector3(rawSlot.VelRawWorld[0], rawSlot.VelRawWorld[1], rawSlot.VelRawWorld[2]),
                        AngularVelocity = new Vector3(rawSlot.AngVelRawWorld[0], rawSlot.AngVelRawWorld[1], rawSlot.AngVelRawWorld[2])
                    };
                }
            }
        }

        // Fallback to OpenVR.System when HooksActive == 0 or canBeFromAmethyst == true
        (bool Found, uint Index) FindVrTracker(string role, bool canBeAme)
        {
            for (uint i = 0; i < OpenVR.k_unMaxTrackedDeviceCount; i++)
            {
                StringBuilder roleStringBuilder = new(1024);
                var roleError = ETrackedPropertyError.TrackedProp_Success;
                OpenVR.System.GetStringTrackedDeviceProperty(
                    i, ETrackedDeviceProperty.Prop_ControllerType_String,
                    roleStringBuilder, (uint)roleStringBuilder.Capacity, ref roleError);

                if (roleStringBuilder.Length <= 0)
                    continue;

                if (roleStringBuilder.ToString().IndexOf(role, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                var status = OpenVR.System.GetTrackedDeviceActivityLevel(i);
                if (status != EDeviceActivityLevel.k_EDeviceActivityLevel_UserInteraction &&
                    status != EDeviceActivityLevel.k_EDeviceActivityLevel_UserInteraction_Timeout)
                    continue;

                StringBuilder serialStringBuilder = new(1024);
                var serialError = ETrackedPropertyError.TrackedProp_Success;
                OpenVR.System.GetStringTrackedDeviceProperty(i, ETrackedDeviceProperty.Prop_SerialNumber_String,
                    serialStringBuilder, (uint)serialStringBuilder.Capacity, ref serialError);

                if (!(!canBeAme && serialStringBuilder.ToString().Contains("AME-")))
                    return (true, i);
            }

            return (false, OpenVR.k_unTrackedDeviceIndexInvalid);
        }

        var devicePose = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
        OpenVR.System.GetDeviceToAbsoluteTrackingPose(
            ETrackingUniverseOrigin.TrackingUniverseStanding, 0, devicePose);

        var trackerPair = FindVrTracker(contains, canBeFromAmethyst);
        if (!trackerPair.Found) return null;

        var waistPose = devicePose[trackerPair.Index];
        return new TrackerBase
        {
            Serial = contains,
            Role = TrackerType.TrackerWaist,
            Position = Vector3.Transform(
                waistPose.mDeviceToAbsoluteTracking.GetPosition() - VrPlayspaceTranslation,
                Quaternion.Inverse(VrPlayspaceOrientationQuaternion)),
            Orientation = Quaternion.Inverse(VrPlayspaceOrientationQuaternion) *
                          waistPose.mDeviceToAbsoluteTracking.GetOrientation()
        };
    }

    public async Task<IEnumerable<(TrackerBase Tracker, bool Success)>> SetTrackerStates(
        IEnumerable<TrackerBase> trackerBases, bool wantReply = true)
    {
        if (!Initialized || OpenVR.System is null || ShmClient is null || ServiceStatus != 0)
            return wantReply ? [] : null;

        try
        {
            ShmClient.PulseHostHeartbeat();
            var list = trackerBases.ToList();
            var results = new List<(TrackerBase Tracker, bool Success)>(list.Count);

            foreach (var tracker in list)
            {
                bool ok = await ShmClient.SetTrackerStateAsync(tracker, IsStandableSupportEnabled).ConfigureAwait(false);
                results.Add((tracker, ok));
            }

            return wantReply ? results : null;
        }
        catch (Exception e)
        {
            Host?.Log($"Failed to set tracker states, exception: {e.Message}");
            return wantReply ? [(null, false)] : null;
        }
    }

    private bool _loggedFirstHeadOverride;

    public Task<IEnumerable<(TrackerBase Tracker, bool Success)>> UpdateTrackerPoses(
        IEnumerable<TrackerBase> trackerBases, bool wantReply = true, CancellationToken? token = null)
    {
        if (!Initialized || OpenVR.System is null || ShmClient is null || ServiceStatus != 0)
            return Task.FromResult<IEnumerable<(TrackerBase Tracker, bool Success)>>(wantReply ? [] : null);

        try
        {
            ShmClient.PulseHostHeartbeat();
            var list = trackerBases.ToList();

            foreach (var tracker in list)
            {
                if (tracker.Role == TrackerType.TrackerHead)
                {
                    if (IsInterceptAvailable)
                    {
                        var headCmd = new PoseOverrideCommand
                        {
                            RuntimeDeviceId = OpenVR.k_unTrackedDeviceIndex_Hmd,
                            Channels = PoseOverrideChannels.Position |
                                       (IsNullHmdActive ? PoseOverrideChannels.Orientation : PoseOverrideChannels.None) |
                                       PoseOverrideChannels.Velocity |
                                       PoseOverrideChannels.Validity,
                            PositionRawWorld = tracker.Position,
                            OrientationRawWorld = tracker.Orientation,
                            VelocityRawWorld = tracker.Velocity ?? Vector3.Zero,
                            BlendAlpha = tracker.ConnectionState ? 1.0f : 0.0f,
                            ForceValid = tracker.TrackingState != TrackedJointState.StateNotTracked
                        };
                        ShmClient.WritePoseOverride(headCmd);
                        if (!_loggedFirstHeadOverride)
                        {
                            _loggedFirstHeadOverride = true;
                            Host?.Log($"First HMD PoseOverride written: pos={tracker.Position}, state={tracker.TrackingState}, conn={tracker.ConnectionState}, nullHmd={IsNullHmdActive}");
                        }
                    }
                }
                else
                {
                    ShmClient.WriteVirtualTrackerPose(tracker, IsStandableSupportEnabled);
                }
            }

            return Task.FromResult<IEnumerable<(TrackerBase Tracker, bool Success)>>(
                wantReply ? list.Select(x => (x, true)).ToList() : null);
        }
        catch (Exception e)
        {
            Host?.Log($"Failed to update tracker poses, exception: {e.Message}");
            return Task.FromResult<IEnumerable<(TrackerBase Tracker, bool Success)>>(
                wantReply ? [(null, false)] : null);
        }
    }

    public Task ProcessKeyInput(IKeyInputAction action, object data, TrackerType? receiver, CancellationToken? token = null)
    {
        if (!IsEmulationEnabled)
        {
            Host?.Log("Input actions are not supported with emulation disabled.");
            return Task.CompletedTask;
        }

        if (!Initialized || OpenVR.System is null || ShmClient is null || ServiceStatus != 0)
            return Task.CompletedTask;

        if (data is null || action.DataType != data.GetType())
        {
            Host?.Log($"Received invalid data {data} with type {data?.GetType()} incompatible " +
                      $"with key input \"{action.Name}\" of type {action.DataType} for {receiver}.");
            return Task.CompletedTask;
        }

        var trackerType = receiver ?? SupportedInputActions.FirstOrDefault(x => x.Value.Any(y => y.Equals(action))).Key;
        if (data is not false && data is not 0.0f && data is not 0.0)
            Host?.Log($"Processed key input \"{action.Name}\" of type {action.DataType} with data {data} for {trackerType}.");

        switch (data)
        {
            case bool boolData:
                ShmClient.UpdateControllerInputBoolean(trackerType, action.Guid, boolData);
                break;
            case float scalarData:
                ShmClient.UpdateControllerInputScalar(trackerType, action.Guid, scalarData);
                break;
            case double scalarData:
                ShmClient.UpdateControllerInputScalar(trackerType, action.Guid, (float)scalarData);
                break;
            default:
                Host?.Log($"Data {data} with type {data.GetType()} was not processed because its type is not supported.");
                break;
        }

        return Task.CompletedTask;
    }

    public async Task<(int Status, string StatusMessage, long PingTime)> TestConnection()
    {
        try
        {
            UpdateBindingTexts();
            await K2ServerDriverRefresh();

            if (!Initialized || OpenVR.System is null || ShmClient is null || ServiceStatus != 0)
                return (-1, "SERVICE_INVALID", 0);

            var sw = Stopwatch.StartNew();
            bool ok = await ShmClient.RefreshDeviceMetaAsync().ConfigureAwait(false);
            sw.Stop();

            if (!ok)
                return (-1, "SHM_COMMAND_TIMEOUT", sw.ElapsedTicks);

            Host?.Log($"SHM Round-trip: {sw.Elapsed.TotalMilliseconds:F2} ms (HooksActive={ShmClient.HooksActive}, NullHmd={ShmClient.NullHmdActive})");
            return (0, "OK", sw.ElapsedTicks);
        }
        catch (Exception e)
        {
            ServiceStatus = -10;
            ServerDriverException = e;
            return (-1, $"EXCEPTION {e.Message}", 0);
        }
    }

    #region SHM & External Device Discovery

    private void EnsureShmOpened()
    {
        if (ShmTransport is { IsMapped: true })
            return;

        string linuxDriverRoot = Host is not null
            ? Path.Join(Host.PathHelper.LocalFolder.FullName, DriverFolderName)
            : null;

        ShmTransport = ShmTransport.OpenOrCreate(linuxDriverRoot);
        ShmClient = new ShmRpcClient(ShmTransport);
        _rawDevicesTap = new RawDevicesTapProvider(ShmTransport);
    }

    private Task<int> CheckK2ServerStatusAsync()
    {
        if (ServiceStatus == 1) return Task.FromResult(1);

        try
        {
            EnsureShmOpened();
            ShmClient.PulseHostHeartbeat();

            if (!Initialized || OpenVR.System is null)
                return Task.FromResult(1);

            if (!IsUnifiedDriverInPaths)
                return Task.FromResult(-110);

            if (!ShmClient.IsDriverAlive)
                return Task.FromResult(-1);

            _lastHooksActiveState = ShmClient.HooksActive;
            Host?.Log($"Connected to 00Amethyst SHM (DriverPid={ShmTransport.DriverPid}, Caps=0x{ShmTransport.DriverCapabilities:X}, HooksActive={ShmClient.HooksActive}, NullHmd={ShmClient.NullHmdActive})");
            return Task.FromResult(0);
        }
        catch (Exception e)
        {
            Host?.Log($"SHM driver status check failed: {e.Message}", LogSeverity.Error);
            ServerDriverException = e;
            return Task.FromResult(-10);
        }
    }

    private async Task K2ServerDriverRefresh()
    {
        ServiceStatus = await CheckK2ServerStatusAsync();
        UpdatePluginInfoBar();
        Host?.RefreshStatusInterface();
    }

    private bool HasUnindexedPresentShmDevice()
    {
        if (ShmTransport is not { IsMapped: true }) return false;

        lock (_interceptLock)
        {
            for (uint i = 0; i < ShmConstants.MaxOpenVrDevices; i++)
            {
                if (!ShmTransport.TryReadRawExternalDevice(i, out var slot))
                    continue;

                if ((slot.Flags & ShmConstants.RawFlagPresent) == 0u ||
                    (slot.Flags & ShmConstants.RawFlagIsAmethystOwned) != 0u)
                    continue;

                bool alreadyIndexed = _interceptableDevices.Any(d => d.RuntimeDeviceId == i);
                if (!alreadyIndexed)
                    return true;
            }
        }
        return false;
    }

    private void RefreshInterceptableDevices()
    {
        if (!Initialized || OpenVR.System is null)
            return;

        var discovered = new List<InterceptableDeviceInfo>();
        var keyMap = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        var ctrlTypeMap = new Dictionary<uint, string>();

        for (uint idx = 0; idx < OpenVR.k_unMaxTrackedDeviceCount; idx++)
        {
            var cls = OpenVR.System.GetTrackedDeviceClass(idx);
            if (cls is not (ETrackedDeviceClass.HMD or ETrackedDeviceClass.Controller or ETrackedDeviceClass.GenericTracker))
                continue;

            var trackingSystem = GetStringProperty(idx, ETrackedDeviceProperty.Prop_TrackingSystemName_String);
            if (string.Equals(trackingSystem, "amethyst", StringComparison.OrdinalIgnoreCase))
                continue;

            if (ShmTransport is { IsMapped: true } &&
                ShmTransport.TryReadRawExternalDevice(idx, out var rawSlot) &&
                (rawSlot.Flags & ShmConstants.RawFlagIsAmethystOwned) != 0u)
                continue;

            var serial = GetStringProperty(idx, ETrackedDeviceProperty.Prop_SerialNumber_String);
            var model = GetStringProperty(idx, ETrackedDeviceProperty.Prop_ModelNumber_String);
            var ctrlType = GetStringProperty(idx, ETrackedDeviceProperty.Prop_ControllerType_String);
            if (!string.IsNullOrEmpty(ctrlType))
                ctrlTypeMap[idx] = ctrlType;

            InterceptDeviceClass interceptClass;
            string targetKey;
            string roleSuffix;

            if (cls == ETrackedDeviceClass.HMD)
            {
                interceptClass = InterceptDeviceClass.Hmd;
                targetKey = "openvr::role::Hmd";
                roleSuffix = "HMD";
            }
            else if (cls == ETrackedDeviceClass.Controller)
            {
                var role = OpenVR.System.GetControllerRoleForTrackedDeviceIndex(idx);
                if (role == ETrackedControllerRole.Invalid)
                {
                    var propErr = ETrackedPropertyError.TrackedProp_Success;
                    int hint = OpenVR.System.GetInt32TrackedDeviceProperty(
                        idx, ETrackedDeviceProperty.Prop_ControllerRoleHint_Int32, ref propErr);
                    if (propErr == ETrackedPropertyError.TrackedProp_Success)
                        role = (ETrackedControllerRole)hint;
                }

                if (role == ETrackedControllerRole.LeftHand)
                {
                    interceptClass = InterceptDeviceClass.LeftController;
                    targetKey = "openvr::role::LeftController";
                    roleSuffix = "Left Controller";
                }
                else if (role == ETrackedControllerRole.RightHand)
                {
                    interceptClass = InterceptDeviceClass.RightController;
                    targetKey = "openvr::role::RightController";
                    roleSuffix = "Right Controller";
                }
                else
                {
                    interceptClass = InterceptDeviceClass.GenericTracker;
                    targetKey = $"openvr::serial::{(string.IsNullOrEmpty(serial) ? idx.ToString() : serial)}";
                    roleSuffix = "Controller";
                }
            }
            else
            {
                interceptClass = InterceptDeviceClass.GenericTracker;
                targetKey = $"openvr::serial::{(string.IsNullOrEmpty(serial) ? idx.ToString() : serial)}";
                roleSuffix = "Tracker";
            }

            var displayName = string.IsNullOrWhiteSpace(model)
                ? $"{roleSuffix} #{idx}"
                : $"{model} ({roleSuffix})";

            var info = new InterceptableDeviceInfo(
                targetKey, idx, serial, trackingSystem, displayName, interceptClass);
            discovered.Add(info);
            keyMap[targetKey] = idx;
        }

        lock (_interceptLock)
        {
            _interceptableDevices = discovered;
            _targetKeyToDeviceId = keyMap;
            _deviceIdToControllerType = ctrlTypeMap;
        }

        _rawDevicesTap?.SyncDiscoveredDevices(discovered);
    }

    private static string GetStringProperty(uint deviceIndex, ETrackedDeviceProperty prop)
    {
        if (OpenVR.System is null) return string.Empty;
        var sb = new StringBuilder(256);
        var err = ETrackedPropertyError.TrackedProp_Success;
        OpenVR.System.GetStringTrackedDeviceProperty(deviceIndex, prop, sb, (uint)sb.Capacity, ref err);
        return err == ETrackedPropertyError.TrackedProp_Success ? sb.ToString() : string.Empty;
    }

    #endregion

    #region OpenVR Interfacing & Null Driver Backup/Restore

    private bool OpenVrStartup()
    {
        LastOpenVrInitError = EVRInitError.None;

        if (OpenVR.System is null)
        {
            Host.Log("Attempting connection to VRSystem...");

            try
            {
                var eError = EVRInitError.None;
                OpenVR.Init(ref eError, EVRApplicationType.VRApplication_Overlay);
                LastOpenVrInitError = eError;

                if (eError != EVRInitError.None)
                {
                    Initialized = false;
                    Host.Log($"IVRSystem could not be initialized: EVRInitError Code {eError}", LogSeverity.Error);
                    return false;
                }

                Initialized = true;
            }
            catch (Exception e)
            {
                Initialized = false;
                Host.Log($"The VR System failed to initialize ({e.Message}), giving up!", LogSeverity.Error);
                return false;
            }
        }

        if (OpenVR.System is null) return false;

        Host.Log("Looks like the VR System is ready to go!");
        OpenVR.Overlay?.DestroyOverlay(_vrOverlayHandle);
        OpenVR.Overlay?.CreateOverlay("k2vr.amethyst.desktop", "Amethyst", ref _vrOverlayHandle);
        return true;
    }

    private bool EvrActionsStartup()
    {
        Host.Log("Attempting to set up EVR Input Actions...");
        if (!VrInput.InitInputActions())
        {
            Host.Log("Could not set up Input Actions.", LogSeverity.Error);
            return false;
        }
        Host.Log("EVR Input Actions set up OK");
        return true;
    }

    private void UpdateInputBindings()
    {
        if (!Initialized || OpenVR.System is null) return;

        if (IsControllerEmulationEnabled)
        {
            _controllerInputActions.MovePositionValues = Vector3.Zero;
            _controllerInputActions.AdjustRotationValues = Vector2.Zero;
            return;
        }

        var bFreezeState = VrInput.TrackerFreezeActionData;
        var bFlipToggleState = VrInput.TrackerFlipToggleData;

        if (!VrInput.UpdateActionStates())
            Host.Log("Could not update EVR Input Actions.", LogSeverity.Error);

        if (!VrInput.TrackerFreezeActionData && bFreezeState)
            _controllerInputActions.TrackingFreezeToggled?.Invoke(this, EventArgs.Empty);

        if (!VrInput.TrackerFlipToggleData && bFlipToggleState)
            _controllerInputActions.SkeletonFlipToggled?.Invoke(this, EventArgs.Empty);

        if (VrInput.ConfirmAndSaveActionData)
            _controllerInputActions.CalibrationConfirmed?.Invoke(this, EventArgs.Empty);

        if (VrInput.ModeSwapActionData)
            _controllerInputActions.CalibrationModeChanged?.Invoke(this, EventArgs.Empty);

        var posMultiplexer = VrInput.FineTuneActionData ? .0015f : .015f;
        var rotMultiplexer = VrInput.FineTuneActionData ? .1f : 1f;

        _controllerInputActions.MovePositionValues =
            new Vector3(VrInput.LeftJoystickActionData.X * posMultiplexer,
                VrInput.RightJoystickActionData.Y * posMultiplexer,
                -VrInput.LeftJoystickActionData.Y * posMultiplexer);

        _controllerInputActions.AdjustRotationValues =
            new Vector2(VrInput.RightJoystickActionData.Y * MathF.PI / 280f * rotMultiplexer,
                -VrInput.LeftJoystickActionData.X * MathF.PI / 280f * rotMultiplexer);
    }

    private void ParseVrEvents()
    {
        if (!Initialized || OpenVR.System is null) return;

        bool topologyChanged = false;
        var vrEvent = new VREvent_t();
        uint eventSize = (uint)Marshal.SizeOf<VREvent_t>();

        if (OpenVR.Overlay is not null)
        {
            while (OpenVR.Overlay.PollNextOverlayEvent(_vrOverlayHandle, ref vrEvent, eventSize))
            {
                if (vrEvent.eventType == (uint)EVREventType.VREvent_Quit)
                {
                    Host.Log("VREvent_Quit received, exiting cleanly...");
                    Initialized = false;
                    _ = Task.Run(() => Host.RequestExit("OpenVR shutting down!"));
                    OpenVR.System.AcknowledgeQuit_Exiting();
                    return;
                }

                if (IsTopologyEvent((EVREventType)vrEvent.eventType))
                    topologyChanged = true;
            }
        }

        while (OpenVR.System.PollNextEvent(ref vrEvent, eventSize))
        {
            if (IsTopologyEvent((EVREventType)vrEvent.eventType))
                topologyChanged = true;
        }

        if (topologyChanged)
            RefreshInterceptableDevices();
    }

    private static bool IsTopologyEvent(EVREventType type) => type is
        EVREventType.VREvent_TrackedDeviceActivated or
        EVREventType.VREvent_TrackedDeviceDeactivated or
        EVREventType.VREvent_TrackedDeviceRoleChanged or
        EVREventType.VREvent_PropertyChanged;

    private void UpdateBindingTexts()
    {
        if (!Initialized || OpenVR.System is null) return;

        var controllerModel = GetStringProperty(
            OpenVR.System.GetTrackedDeviceIndexForControllerRole(ETrackedControllerRole.LeftHand),
            ETrackedDeviceProperty.Prop_ModelNumber_String);

        string ResolveButtons(string baseKey)
        {
            if (controllerModel.Contains("knuckles", StringComparison.OrdinalIgnoreCase) ||
                controllerModel.Contains("index", StringComparison.OrdinalIgnoreCase))
                return Host.RequestLocalizedString($"{baseKey}/Buttons/Index");
            if (controllerModel.Contains("vive", StringComparison.OrdinalIgnoreCase))
                return Host.RequestLocalizedString($"{baseKey}/Buttons/VIVE");
            if (controllerModel.Contains("mr", StringComparison.OrdinalIgnoreCase))
                return Host.RequestLocalizedString($"{baseKey}/Buttons/WMR");
            return Host.RequestLocalizedString($"{baseKey}/Buttons/Oculus");
        }

        _controllerInputActions.TrackingFreezeActionTitleString =
            Host.RequestLocalizedString("/GeneralPage/Tips/TrackingFreeze/Header")
                .Replace("{0}", ResolveButtons("/GeneralPage/Tips/TrackingFreeze"));
        _controllerInputActions.TrackingFreezeActionContentString =
            Host.RequestLocalizedString("/GeneralPage/Tips/TrackingFreeze/Footer");

        _controllerInputActions.SkeletonFlipActionTitleString =
            Host.RequestLocalizedString("/SettingsPage/Tips/FlipToggle/Header")
                .Replace("{0}", ResolveButtons("/SettingsPage/Tips/FlipToggle"));
        _controllerInputActions.SkeletonFlipActionContentString =
            Host.RequestLocalizedString("/SettingsPage/Tips/FlipToggle/Footer");
    }

    public string ToggleActionLogging()
    {
        if (VrInput is null) return "VR Input was not initialized!";
        VrInput.LogActionDataChanges = !VrInput.LogActionDataChanges;
        return $"Action data changes logging {(VrInput.LogActionDataChanges ? "enabled" : "disabled")}";
    }

    public bool IsNullDriverEnabledInSettings()
    {
        try
        {
            var resultPaths = new VrHelper().UpdateSteamPaths();
            if (!resultPaths.Exists.VrSettingsExist || !File.Exists(resultPaths.Path.VrSettingsPath))
                return false;

            var settings = JObject.Parse(File.ReadAllText(resultPaths.Path.VrSettingsPath));
            bool driverNullEnabled = settings["driver_null"]?["enable"]?.Value<bool>() ?? false;
            bool forcedNull = string.Equals(
                settings["steamvr"]?["forcedDriver"]?.Value<string>(),
                "null",
                StringComparison.OrdinalIgnoreCase);
            return driverNullEnabled || forcedNull;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public bool EnableNullDriverWithBackup(bool enableViewport = false)
    {
        Host?.PlayAppSound(SoundType.Invoke);

        var resultPaths = new VrHelper().UpdateSteamPaths();
        if (!resultPaths.Exists.SteamExists || !resultPaths.Exists.VrSettingsExist)
        {
            Host?.Log("SteamVR settings not found while enabling Null Driver.", LogSeverity.Warning);
            return false;
        }

        try
        {
            var settings = JObject.Parse(File.ReadAllText(resultPaths.Path.VrSettingsPath));

            // Back up existing values once (don't overwrite an existing backup if already backed up)
            if (string.IsNullOrEmpty(Host?.PluginSettings.GetSetting<string>(NullDriverBackupSettingKey, null)))
            {
                var backup = new JObject
                {
                    ["driver_null"] = settings["driver_null"]?.DeepClone(),
                    ["forcedDriver"] = settings["steamvr"]?["forcedDriver"]?.DeepClone(),
                    ["activateMultipleDrivers"] = settings["steamvr"]?["activateMultipleDrivers"]?.DeepClone(),
                    ["enableHomeApp"] = settings["steamvr"]?["enableHomeApp"]?.DeepClone()
                };
                Host?.PluginSettings.SetSetting(NullDriverBackupSettingKey, backup.ToString(Formatting.None));
            }

            settings["steamvr"] ??= new JObject();
            settings["steamvr"]["activateMultipleDrivers"] = true;
            settings["steamvr"]["forcedDriver"] = "null";
            settings["driver_null"] = JObject.FromObject(new
            {
                displayFrequency = 60,
                enable = true,
                id = "Null Driver",
                renderHeight = 0,
                renderWidth = 0,
                secondsFromVsyncToPhotons = 0.10000000149011612,
                serialNumber = "Null 4711",
                windowHeight = enableViewport ? 1080 : 0,
                windowWidth = enableViewport ? 1920 : 0,
                windowX = 0,
                windowY = 0
            });

            File.WriteAllText(resultPaths.Path.VrSettingsPath, settings.ToString(Formatting.Indented));
            return true;
        }
        catch (Exception ex)
        {
            Host?.Log(ex, LogSeverity.Error);
            return false;
        }
    }

    public bool DisableNullDriverAndRestore()
    {
        Host?.PlayAppSound(SoundType.Invoke);

        var resultPaths = new VrHelper().UpdateSteamPaths();
        if (!resultPaths.Exists.SteamExists || !resultPaths.Exists.VrSettingsExist)
        {
            Host?.Log("SteamVR settings not found while disabling Null Driver.", LogSeverity.Warning);
            return false;
        }

        try
        {
            var settings = JObject.Parse(File.ReadAllText(resultPaths.Path.VrSettingsPath));
            var backupJson = Host?.PluginSettings.GetSetting<string>(NullDriverBackupSettingKey, null);

            if (!string.IsNullOrEmpty(backupJson))
            {
                var backup = JObject.Parse(backupJson);
                if (backup["driver_null"] is { Type: not JTokenType.Null } prevNull)
                    settings["driver_null"] = prevNull;
                else
                    settings.Remove("driver_null");

                settings["steamvr"] ??= new JObject();
                RestoreKey((JObject)settings["steamvr"], "forcedDriver", backup["forcedDriver"]);
                RestoreKey((JObject)settings["steamvr"], "activateMultipleDrivers", backup["activateMultipleDrivers"]);
                RestoreKey((JObject)settings["steamvr"], "enableHomeApp", backup["enableHomeApp"]);

                Host?.PluginSettings.SetSetting(NullDriverBackupSettingKey, string.Empty);
            }
            else
            {
                settings.Remove("driver_null");
                if (settings["steamvr"] is JObject steamVrObj)
                    steamVrObj.Remove("forcedDriver");
            }

            File.WriteAllText(resultPaths.Path.VrSettingsPath, settings.ToString(Formatting.Indented));
            RequestServiceRestart("Null Driver disabled by Amethyst; restarting SteamVR.");
            return true;
        }
        catch (Exception ex)
        {
            Host?.Log(ex, LogSeverity.Error);
            return false;
        }

        static void RestoreKey(JObject target, string key, JToken backupVal)
        {
            if (backupVal is { Type: not JTokenType.Null })
                target[key] = backupVal;
            else
                target.Remove(key);
        }
    }

    public bool SetupNullDriver(bool enableDriver, bool enableViewport = false) =>
        enableDriver ? EnableNullDriverWithBackup(enableViewport) : DisableNullDriverAndRestore();

    #endregion
}

public static class OvrExtensions
{
    public static Vector3 GetPosition(this HmdMatrix34_t mat)
    {
        return new Vector3(mat.m3, mat.m7, mat.m11);
    }

    private static bool IsOrientationValid(this HmdMatrix34_t mat)
    {
        return (mat.m2 != 0 || mat.m6 != 0 || mat.m10 != 0) &&
               (mat.m1 != 0 || mat.m5 != 0 || mat.m9 != 0);
    }

    public static Quaternion GetOrientation(this HmdMatrix34_t mat)
    {
        if (!mat.IsOrientationValid()) return Quaternion.Identity;

        var q = new Quaternion
        {
            W = MathF.Sqrt(MathF.Max(0, 1 + mat.m0 + mat.m5 + mat.m10)) / 2,
            X = MathF.Sqrt(MathF.Max(0, 1 + mat.m0 - mat.m5 - mat.m10)) / 2,
            Y = MathF.Sqrt(MathF.Max(0, 1 - mat.m0 + mat.m5 - mat.m10)) / 2,
            Z = MathF.Sqrt(MathF.Max(0, 1 - mat.m0 - mat.m5 + mat.m10)) / 2
        };

        q.X = MathF.CopySign(q.X, mat.m9 - mat.m6);
        q.Y = MathF.CopySign(q.Y, mat.m2 - mat.m8);
        q.Z = MathF.CopySign(q.Z, mat.m4 - mat.m1);
        return q;
    }

    public static void ShowDialog(this IAmethystHost host, Control control)
    {
        host?.GetType()?.GetMethod("ShowDialog")?.Invoke(host, [control]);
    }
}
