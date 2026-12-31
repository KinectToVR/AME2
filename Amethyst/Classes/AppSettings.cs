using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using Amethyst.Contract;
using Amethyst.Models;
using Amethyst.Utils;
using Avalonia.Controls;
using Avalonia.Threading;
using KeySharp;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TrackingDevice = Amethyst.Models.TrackingDevice;

namespace Amethyst.Classes;

// The application settings document, serialized to AppData/Amethyst/AmethystSettings.json.
// It carries both the tracking configuration schema (profiles, calibrations, fusions,
// handoff rules) and the app preferences. The SchemaVersion marker distinguishes this
// format from the legacy settings file (which has no marker): a legacy file is never
// interpreted - on detection it is backed up and replaced with defaults.
public class AppSettings : INotifyPropertyChanged
{
    // === Loader / migrator constants ===

    public const int CurrentSchemaVersion = 3;
    public const string SettingsFileName = "AmethystSettings.json";

    // The OSC pose-sender endpoint is disabled by default
    public const string DefaultDisabledOscPluginId = "K2VRTEAM-AME2-APII-SNDP-SENDPTOVREMU";

    // The default tracker roles, in stable display order. Default trackers are
    // resolved by role; custom trackers keep their roles and missing default
    // roles are appended.
    public static readonly TrackerType[] DefaultTrackerRoles =
    [
        TrackerType.TrackerWaist,
        TrackerType.TrackerLeftFoot,
        TrackerType.TrackerRightFoot,
        TrackerType.TrackerLeftElbow,
        TrackerType.TrackerRightElbow,
        TrackerType.TrackerLeftKnee,
        TrackerType.TrackerRightKnee
    ];

    [JsonIgnore] public static string SettingsFilePath => PathsHandler.GetAppDataFilePath(SettingsFileName);

    // === Tracking configuration schema ===

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    // Currently selected profile, by Id
    public string ActiveProfileId { get; set; } = "default";

    // Named tracking configurations; switching the active profile selects which
    // configured devices, trackers, device fusions, and handoff rules are enabled,
    // without deleting any stored calibrations
    public List<TrackingProfile> Profiles { get; set; } = [];

    // Every configured device instance, keyed by (PluginId, Serial). Profiles
    // reference these records through ActiveDeviceKeys; device settings and
    // calibrations survive profile switches and temporary disconnects.
    public List<ConfiguredDeviceRecord> ConfiguredDevices { get; set; } = [];

    // Service endpoint plugin (GUID) handling the tracking output, e.g. OpenVR
    public string ServiceEndpointPluginId { get; set; } = Design.IsDesignMode ? "STUB" : "";

    // Plugins (by GUID) the user has disabled
    public SortedSet<string> DisabledPluginIds { get; set; } = [DefaultDisabledOscPluginId];

    // Calibration transforms, stored per DeviceKey ("PluginId::Serial")
    public Dictionary<string, CalibrationRecord> Calibrations { get; set; } = new();

    // Device-level (Scope == DeviceFullSkeleton) native fusions
    public List<DeviceFusionRecord> DeviceFusions { get; set; } = [];

    // Virtual FBT trackers spawned by Amethyst (never mixed with external intercept overrides)
    public ObservableCollection<AppTracker> Trackers { get; set; } = [];

    // External SteamVR device Tracking Handoff rules (managed by TrackingHandoffManager)
    public ObservableCollection<HandoffRule> HandoffRules { get; set; } = [];

    // Built-in Tracking Relay settings and saved remote host connections
    public RelaySenderSettings RelaySender { get; set; } = new();
    public List<RelayConnectionRecord> RelayConnections { get; set; } = [];

    // === Legacy device selection (migration input only) ===
    // The old base/override GUID split survives solely as an input to
    // MigrateLegacyDeviceConfiguration: loaded from pre-v3 settings files,
    // consumed once at startup, and cleared afterwards. Nothing else in
    // the app may read or write these.

    public string TrackingDeviceGuid { get; set; } = "";
    public SortedSet<string> OverrideDevicesGuidMap { get; set; } = [];

    // === App preferences ===

    // App sounds' volume and *nice* is the default
    private uint _appSoundsVolume = 69; // Always 0<x<100

    // Automatically spawn enabled trackers on startup and off is the default
    private bool _autoSpawnEnabledJoints;
    private bool _checkForOverlappingTrackers = true; // Check for overlapping roles

    // Enable application sounds and on is the default
    private bool _enableAppSounds = true;

    // Skeleton flip based on non-flip override devices' waist tracker;
    // legacy migration input, converted into per-instance record fields
    private bool _isExternalFlipEnabled;

    // Skeleton flip when facing away: One-For-All and on is the default;
    // legacy migration input, converted into per-instance record fields
    private bool _isFlipEnabled = true;

    // External flip device's calibration rotation
    public Quaternion ExternalFlipCalibrationMatrix = new();

#pragma warning disable CA1822
    // ReSharper disable once MemberCanBeMadeStatic.Global
    [JsonIgnore]
    public string AppLanguage
    {
        get
        {
            try
            {
                return PathsHandler.LocalSettings["AppLanguage"] as string ??
                       CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            }
            catch (Exception e)
            {
                Logger.Warn(e);
                return "en";
            }
        }
        set => PathsHandler.LocalSettings["AppLanguage"] = value;
    }
#pragma warning restore CA1822

    // GitHub API token, encrypted and stored using Keychain API
    [JsonIgnore]
    public (bool Valid, string Token) GitHubToken
    {
        get
        {
            try
            {
                return (field.Valid, Keyring.GetPassword("com.k2vr.amethyst", "GitHubLoginService", "default"));
            }
            catch (Exception ex)
            {
                Logger.Warn(ex);
            }

            return (false, string.Empty);
        }
        set
        {
            try
            {
                Keyring.SetPassword("com.k2vr.amethyst", "GitHubLoginService", "default", value.Token);
                field = (value.Valid, string.Empty);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex);
            }
        }
    } = (false, string.Empty);

    // 0:system, 1:dark, 2:light
    public uint AppTheme { get; set; }

    public bool UseTrackerPairs { get; set; } = true; // Pair feet, elbows and knees

    public bool CheckForOverlappingTrackers
    {
        get => _checkForOverlappingTrackers;
        set
        {
            _checkForOverlappingTrackers = value;
            OnPropertyChanged("CheckForOverlappingTrackers");
            AppData.Settings.SaveSettings();
        }
    }

    // Legacy migration inputs: per-instance flip lives in ConfiguredDeviceRecord
    public bool IsFlipEnabled
    {
        get => _isFlipEnabled;
        set
        {
            _isFlipEnabled = value;
            OnPropertyChanged("IsFlipEnabled");
            AppData.Settings.SaveSettings();
        }
    }

    public bool IsExternalFlipEnabled
    {
        get => _isExternalFlipEnabled;
        set
        {
            _isExternalFlipEnabled = value;
            OnPropertyChanged("IsExternalFlipEnabled");
            AppData.Settings.SaveSettings();
        }
    }

    public bool AutoSpawnEnabledJoints
    {
        get => _autoSpawnEnabledJoints;
        set
        {
            _autoSpawnEnabledJoints = value;
            OnPropertyChanged("AutoSpawnEnabledJoints");
            AppData.Settings.SaveSettings();
        }
    }

    public bool EnableAppSounds
    {
        get => _enableAppSounds;
        set
        {
            _enableAppSounds = value;
            OnPropertyChanged("EnableAppSounds");
            AppData.Settings.SaveSettings();
        }
    }

    public uint AppSoundsVolume
    {
        get => _appSoundsVolume;
        set
        {
            _appSoundsVolume = value;
            OnPropertyChanged("AppSoundsVolume");
            AppData.Settings.SaveSettings();
        }
    }

    // Calibration helpers - points number
    public uint CalibrationPointsNumber { get; set; } = 3; // Always 3<=x<=5

    // Save the skeleton preview state
    public bool SkeletonPreviewEnabled { get; set; } = true;

    // Save the camera preview state
    public bool CameraPreviewEnabled { get; set; } = false;

    // Save the calibration mode type
    public bool PoseCaptureAutomatic { get; set; } = true;

    // Save the calibration mode type tip state
    public bool PoseCaptureTipShown { get; set; } = false;

    // If we wanna dismiss all warnings during the preview
    public bool ForceSkeletonPreview { get; set; } = false;

    // If we wanna freeze only lower body trackers or all
    public bool FreezeLowerBodyOnly { get; set; } = false;

    // If the freeze bindings teaching tip has been shown
    public bool TeachingTipShownFreeze { get; set; } = false;

    // If the flip bindings teaching tip has been shown
    public bool TeachingTipShownFlip { get; set; } = false;

    // If the silhouette manual joint-override teaching tip has been shown
    public bool TeachingTipShownSilhouetteOverride { get; set; } = false;

    // If the first-launch guide's been shown
    public bool FirstTimeTourShown { get; set; } = false;

    // If the shutdown warning has been shown
    public bool FirstShutdownTipShown { get; set; } = false;

    // Disable/Enable optional data
    public bool IsTelemetryEnabled { get; set; } = false;

    [JsonIgnore] public static bool CheckingSettings { get; private set; }

    [JsonIgnore] public static bool DoNotSaveSettings { get; set; }

    private bool BlockRaisedEvents { get; set; }

    public AppSettings()
    {
        EnsureRelayDefaults();
    }

    // MVVM stuff
    public event PropertyChangedEventHandler PropertyChanged;

    /// <summary>
    ///     Ensures built-in Tracking Relay settings have valid defaults.
    /// </summary>
    public void EnsureRelayDefaults()
    {
        RelaySender ??= new RelaySenderSettings();
        RelayConnections ??= [];

        if (string.IsNullOrWhiteSpace(RelaySender.InstanceId))
            RelaySender.InstanceId = Guid.NewGuid().ToString("N");

        if (string.IsNullOrWhiteSpace(RelaySender.DisplayName))
            RelaySender.DisplayName = Environment.MachineName;

        RelaySender.Port = RelaySender.Port <= 0
            ? 41769
            : Math.Clamp(RelaySender.Port, 1024, 65535);
    }

    /// <summary>
    ///     The calibration record of the device a managing GUID (base or override list
    ///     key) resolves to, or null when the device is not calibrated.
    /// </summary>
    public CalibrationRecord GetCalibration(string managingDeviceGuid)
    {
        var (exists, device) = AppPlugins.GetDevice(managingDeviceGuid);
        return exists ? Calibrations.GetValueOrDefault(device.DeviceKey) : null;
    }

    /// <summary> The selected profile, or the first available profile as a fallback </summary>
    [JsonIgnore]
    public TrackingProfile ActiveProfile =>
        Profiles.FirstOrDefault(profile => profile.Id == ActiveProfileId) ?? Profiles.FirstOrDefault();

    /// <summary> Whether the active profile is the built-in Tracking Relay sender mode </summary>
    [JsonIgnore]
    public bool IsRelaySenderMode =>
        ActiveProfile?.IsRelaySender == true ||
        string.Equals(ActiveProfileId, TrackingProfileManager.RelaySenderProfileId, StringComparison.OrdinalIgnoreCase);

    /// <summary> Find a configured instance by its stable DeviceKey </summary>
    public ConfiguredDeviceRecord GetConfiguredDevice(string deviceKey) =>
        ConfiguredDevices.FirstOrDefault(record =>
            string.Equals(record.DeviceKey, deviceKey, StringComparison.OrdinalIgnoreCase));

    /// <summary> Configured instances enabled by the active profile, in configuration order </summary>
    public IReadOnlyList<ConfiguredDeviceRecord> GetActiveDevices()
    {
        var profile = ActiveProfile;
        if (profile is null) return [];
        return ConfiguredDevices
            .Where(record => profile.ActiveDeviceKeys.Contains(record.DeviceKey))
            .ToList();
    }

    /// <summary>
    ///     Add or update a device instance and optionally enable it in the active
    ///     profile. Existing flip and display-name settings are preserved.
    /// </summary>
    public ConfiguredDeviceRecord ConfigureDevice(
        TrackingDevice device, bool activate = true, bool? flipEnabled = null)
    {
        if (device is null) throw new ArgumentNullException(nameof(device));

        var record = GetConfiguredDevice(device.DeviceKey);
        if (record is null)
        {
            record = new ConfiguredDeviceRecord
            {
                PluginId = device.Guid,
                Serial = device.Serial,
                HardwareSerial = device.HardwareSerial,
                FlipEnabled = flipEnabled ?? false
            };
            ConfiguredDevices.Add(record);
        }
        else
        {
            record.HardwareSerial = device.HardwareSerial;
            if (flipEnabled.HasValue) record.FlipEnabled = flipEnabled.Value;
        }

        if (activate)
        {
            GetOrCreateActiveProfile().ActiveDeviceKeys.Add(record.DeviceKey);
            DisabledPluginIds.Remove(device.Guid);
        }

        // Cross-variant calibration carry-over: if this variant has no
        // calibration yet, inherit from an existing calibrated variant of
        // the same device family (preferring matching HardwareSerial).
        var identity = device.Identity;
        if (!string.IsNullOrEmpty(identity.DeviceFamilyId) &&
            !Calibrations.ContainsKey(record.DeviceKey))
        {
            CalibrationInheritanceManager.TryInheritCalibration(
                this, record.DeviceKey, identity.DeviceFamilyId,
                device.Device.HardwareSerial,
                AppTrackingRuntime.App.Lifecycle.RegisteredDevices
                    .ToDictionary(info => info.DeviceKey, StringComparer.OrdinalIgnoreCase));
        }

        OnPropertyChanged(nameof(ConfiguredDevices));
        return record;
    }

    /// <summary> Enable or disable a configured instance in the active profile </summary>
    public void SetDeviceActive(TrackingDevice device, bool active)
    {
        if (active)
        {
            ConfigureDevice(device);
            return;
        }

        var record = GetConfiguredDevice(device.DeviceKey);
        if (record is not null) ActiveProfile?.ActiveDeviceKeys.Remove(record.DeviceKey);
        OnPropertyChanged(nameof(ConfiguredDevices));
    }

    /// <summary>
    ///     Remove a device from the active profile. If another profile still
    ///     references it, its ConfiguredDeviceRecord is preserved and false is
    ///     returned; otherwise it is removed globally and true is returned.
    /// </summary>
    public bool RemoveDeviceFromActiveProfile(TrackingDevice device) =>
        device is not null && RemoveDeviceFromActiveProfile(device.DeviceKey);

    /// <summary>
    ///     Remove a device by DeviceKey from the active profile, keeping its
    ///     ConfiguredDeviceRecord if any other profile still uses it.
    /// </summary>
    public bool RemoveDeviceFromActiveProfile(string deviceKey)
    {
        if (string.IsNullOrEmpty(deviceKey)) return false;

        var activeProfile = ActiveProfile;
        var usedByOtherProfile = Profiles.Any(profile =>
            !ReferenceEquals(profile, activeProfile) &&
            profile.ActiveDeviceKeys.Any(key =>
                string.Equals(key, deviceKey, StringComparison.OrdinalIgnoreCase)));

        if (!usedByOtherProfile)
            return RemoveConfiguredDevice(deviceKey);

        activeProfile?.ActiveDeviceKeys.RemoveWhere(key =>
            string.Equals(key, deviceKey, StringComparison.OrdinalIgnoreCase));

        ClearActiveDeviceReferences(deviceKey);
        OnPropertyChanged(nameof(ConfiguredDevices));
        return false;
    }

    /// <summary>
    ///     Remove a configured device instance from settings, all profiles,
    ///     explicit tracker/handoff bindings, and device/joint fusions.
    ///     Per-device calibrations are preserved so re-adding keeps them.
    /// </summary>
    public bool RemoveConfiguredDevice(TrackingDevice device) =>
        device is not null && RemoveConfiguredDevice(device.DeviceKey);

    /// <summary>
    ///     Remove a configured device instance by its DeviceKey.
    /// </summary>
    public bool RemoveConfiguredDevice(string deviceKey)
    {
        if (string.IsNullOrEmpty(deviceKey)) return false;

        var removed = ConfiguredDevices.RemoveAll(record =>
            string.Equals(record.DeviceKey, deviceKey, StringComparison.OrdinalIgnoreCase));
        if (removed == 0) return false;

        foreach (var profile in Profiles)
            profile.ActiveDeviceKeys.RemoveWhere(key =>
                string.Equals(key, deviceKey, StringComparison.OrdinalIgnoreCase));

        ClearActiveDeviceReferences(deviceKey);
        OnPropertyChanged(nameof(ConfiguredDevices));
        return true;
    }

    private void ClearActiveDeviceReferences(string deviceKey)
    {
        foreach (var record in ConfiguredDevices)
        {
            if (string.Equals(record.ExternalFlipSourceDeviceKey, deviceKey, StringComparison.OrdinalIgnoreCase))
                record.ExternalFlipSourceDeviceKey = null;
        }

        foreach (var tracker in Trackers)
        {
            if (string.Equals(tracker.PositionSource?.DeviceKey, deviceKey, StringComparison.OrdinalIgnoreCase))
                tracker.PositionSource = null;

            if (string.Equals(tracker.OrientationSource?.DeviceKey, deviceKey, StringComparison.OrdinalIgnoreCase))
                tracker.OrientationSource = null;

            if (tracker.Anchor is { TargetKind: AnchorTargetKind.DeviceJoint } anchor &&
                string.Equals(anchor.TargetDeviceKey, deviceKey, StringComparison.OrdinalIgnoreCase))
                tracker.Anchor = null;

            if (tracker.Fusion is { } fusion)
            {
                PruneFusionDevice(fusion, deviceKey);
                if (fusion.PositionSources.Count + fusion.OrientationSources.Count < 2)
                    tracker.Fusion = null;
            }
        }

        foreach (var rule in HandoffRules)
        {
            if (string.Equals(rule.AuxiliarySource?.DeviceKey, deviceKey, StringComparison.OrdinalIgnoreCase))
                rule.AuxiliarySource = null;

            if (rule.AuxiliaryFusion is { } fusion)
            {
                PruneFusionDevice(fusion, deviceKey);
                if (fusion.PositionSources.Count + fusion.OrientationSources.Count < 2)
                    rule.AuxiliaryFusion = null;
            }
        }

        var removedFusionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = DeviceFusions.Count - 1; i >= 0; i--)
        {
            var fusion = DeviceFusions[i];
            if (string.Equals(fusion.TargetDeviceKey, deviceKey, StringComparison.OrdinalIgnoreCase))
            {
                removedFusionIds.Add(fusion.Id);
                DeviceFusions.RemoveAt(i);
                continue;
            }

            fusion.AttachedSourceDeviceKeys.RemoveWhere(key =>
                string.Equals(key, deviceKey, StringComparison.OrdinalIgnoreCase));

            if (fusion.AttachedSourceDeviceKeys.Count == 0)
            {
                removedFusionIds.Add(fusion.Id);
                DeviceFusions.RemoveAt(i);
            }
        }

        if (removedFusionIds.Count > 0)
        {
            foreach (var profile in Profiles)
                profile.EnabledDeviceFusionIds.RemoveWhere(id => removedFusionIds.Contains(id));
        }
    }

    private static void PruneFusionDevice(JointFusionConfig fusion, string deviceKey)
    {
        fusion.PositionSources.RemoveAll(source =>
            source is not null &&
            string.Equals(source.DeviceKey, deviceKey, StringComparison.OrdinalIgnoreCase));
        fusion.OrientationSources.RemoveAll(source =>
            source is not null &&
            string.Equals(source.DeviceKey, deviceKey, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    ///     Replace one configured instance with another variant while preserving
    ///     profile membership, tracker/handoff bindings, fusion wiring and calibration.
    /// </summary>
    public void ReplaceConfiguredDevice(TrackingDevice target, TrackingDevice replacement)
    {
        if (target is null || replacement is null) return;
        if (target.DeviceKey == replacement.DeviceKey)
        {
            ConfigureDevice(replacement);
            return;
        }

        var previous = GetConfiguredDevice(target.DeviceKey);
        var replacementRecord = ConfigureDevice(replacement, false, previous?.FlipEnabled ?? false);
        if (previous is not null)
        {
            replacementRecord.CustomDisplayName = previous.CustomDisplayName;
            replacementRecord.ExternalFlipEnabled = previous.ExternalFlipEnabled;
            replacementRecord.ExternalFlipSourceDeviceKey = previous.ExternalFlipSourceDeviceKey;
        }

        ConfiguredDevices.RemoveAll(record =>
            string.Equals(record.DeviceKey, target.DeviceKey, StringComparison.OrdinalIgnoreCase));

        foreach (var profile in Profiles)
            if (profile.ActiveDeviceKeys.Remove(target.DeviceKey))
                profile.ActiveDeviceKeys.Add(replacementRecord.DeviceKey);

        foreach (var tracker in Trackers)
        {
            ReplaceSourceDevice(tracker.PositionSource, target.DeviceKey, replacementRecord);
            ReplaceSourceDevice(tracker.OrientationSource, target.DeviceKey, replacementRecord);
            ReplaceFusionDevices(tracker.Fusion, target.DeviceKey, replacementRecord);
        }

        foreach (var rule in HandoffRules)
        {
            ReplaceSourceDevice(rule.AuxiliarySource, target.DeviceKey, replacementRecord);
            ReplaceFusionDevices(rule.AuxiliaryFusion, target.DeviceKey, replacementRecord);
        }

        foreach (var fusion in DeviceFusions)
        {
            if (string.Equals(fusion.TargetDeviceKey, target.DeviceKey, StringComparison.OrdinalIgnoreCase))
                fusion.TargetDeviceKey = replacementRecord.DeviceKey;
            if (fusion.AttachedSourceDeviceKeys.Remove(target.DeviceKey))
                fusion.AttachedSourceDeviceKeys.Add(replacementRecord.DeviceKey);
        }

        // Keep calibrations separate per DeviceKey: never delete the old
        // variant's calibration. If the replacement has no calibration yet,
        // inherit from the same family (preferring matching HardwareSerial).
        if (!Calibrations.ContainsKey(replacementRecord.DeviceKey))
        {
            var familyId = replacement.Identity.DeviceFamilyId ?? target.Identity.DeviceFamilyId;
            if (!string.IsNullOrEmpty(familyId))
            {
                if (Calibrations.TryGetValue(target.DeviceKey, out var targetCal) &&
                    string.IsNullOrEmpty(targetCal.DeviceFamilyId))
                    targetCal.DeviceFamilyId = familyId;

                CalibrationInheritanceManager.TryInheritCalibration(
                    this, replacementRecord.DeviceKey, familyId,
                    replacement.Device.HardwareSerial,
                    AppTrackingRuntime.App.Lifecycle.RegisteredDevices
                        .ToDictionary(info => info.DeviceKey, StringComparer.OrdinalIgnoreCase));
            }
            else if (Calibrations.TryGetValue(target.DeviceKey, out var fallbackSource))
            {
                Calibrations[replacementRecord.DeviceKey] = new CalibrationRecord
                {
                    Translation = fallbackSource.Translation,
                    Rotation = fallbackSource.Rotation,
                    Origin = fallbackSource.Origin,
                    DeviceFamilyId = fallbackSource.DeviceFamilyId,
                    HardwareSerial = replacement.Device.HardwareSerial,
                    InheritedFromVariantId = target.Identity.VariantId ?? target.DeviceKey,
                    LastCalibratedUtc = fallbackSource.LastCalibratedUtc
                };
            }
        }

        OnPropertyChanged(nameof(ConfiguredDevices));
    }

    private static void ReplaceFusionDevices(
        JointFusionConfig fusion, string previousKey, ConfiguredDeviceRecord replacement)
    {
        if (fusion is null) return;
        foreach (var source in fusion.PositionSources.Concat(fusion.OrientationSources))
            ReplaceSourceDevice(source, previousKey, replacement);
    }

    private static void ReplaceSourceDevice(
        JointSourceRef source, string previousKey, ConfiguredDeviceRecord replacement)
    {
        if (source is null || !string.Equals(
                source.DeviceKey, previousKey, StringComparison.OrdinalIgnoreCase)) return;
        source.PluginId = replacement.PluginId;
        source.Serial = replacement.Serial;
    }

    /// <summary>
    ///     Convert the legacy base/override GUID selection into persistent
    ///     per-instance records once plugins have been composed. Existing v3
    ///     records always win; this runs as a migration only when none exist.
    ///     The legacy GUID fields and global flip flags are consumed here and
    ///     cleared afterwards: nothing else in the app reads them.
    /// </summary>
    public void MigrateLegacyDeviceConfiguration()
    {
        if (ConfiguredDevices.Count > 0) return;

        var legacyBaseGuid = TrackingDeviceGuid;
        var legacyDevices = new List<TrackingDevice>();
        if (legacyBaseGuid is not (null or "" or "UNLOADED") &&
            AppPlugins.TrackingDevicesList.TryGetValue(legacyBaseGuid, out var legacyBase))
            legacyDevices.Add(legacyBase);

        foreach (var guid in OverrideDevicesGuidMap)
            if (guid != legacyBaseGuid &&
                AppPlugins.TrackingDevicesList.TryGetValue(guid, out var legacyOverride))
                    legacyDevices.Add(legacyOverride);

        // The legacy fields are an input only: clear them either way so
        // nothing downstream (and no future save) can observe them
        TrackingDeviceGuid = "";
        OverrideDevicesGuidMap.Clear();

        if (legacyDevices.Count == 0) return;

        foreach (var device in legacyDevices)
        {
            var record = ConfigureDevice(device, flipEnabled:
                string.Equals(device.Guid, legacyBaseGuid, StringComparison.OrdinalIgnoreCase) &&
                IsFlipEnabled);

            if (string.Equals(device.Guid, legacyBaseGuid, StringComparison.OrdinalIgnoreCase) &&
                IsExternalFlipEnabled)
            {
                record.ExternalFlipEnabled = true;
                record.ExternalFlipSourceDeviceKey = Trackers
                    .FirstOrDefault(tracker => tracker.Role == TrackerType.TrackerWaist)
                    ?.OrientationSource?.DeviceKey;
            }
        }

        // The global flip flags were migration inputs as well
        _isFlipEnabled = false;
        _isExternalFlipEnabled = false;

        var profile = GetOrCreateActiveProfile();
        if (profile.EnabledTrackerSerials.Count == 0)
            profile.EnabledTrackerSerials.UnionWith(Trackers
                .Where(tracker => tracker.IsActiveEnabled)
                .Select(tracker => tracker.Serial));
        if (profile.EnabledHandoffTargetKeys.Count == 0)
            profile.EnabledHandoffTargetKeys.UnionWith(HandoffRules
                .Where(rule => rule.Enabled)
                .Select(rule => rule.TargetKey));
        if (profile.EnabledDeviceFusionIds.Count == 0)
            profile.EnabledDeviceFusionIds.UnionWith(DeviceFusions
                .Where(fusion => fusion.Enabled)
                .Select(fusion => fusion.Id));
    }

    /// <summary> Get the selected profile, creating the default one if necessary </summary>
    public TrackingProfile GetOrCreateActiveProfile()
    {
        var profile = ActiveProfile;
        if (profile is not null)
        {
            ActiveProfileId = profile.Id;
            return profile;
        }

        profile = new TrackingProfile
        {
            Id = "default",
            DisplayName = "Default",
            ActiveDeviceKeys = [.. ConfiguredDevices.Select(record => record.DeviceKey)],
            EnabledTrackerSerials =
            [
                .. Trackers
                    .Where(tracker => tracker.IsActiveEnabled)
                    .Select(tracker => tracker.Serial)
            ],
            EnabledHandoffTargetKeys =
            [
                .. HandoffRules
                    .Where(rule => rule.Enabled)
                    .Select(rule => rule.TargetKey)
            ],
            EnabledDeviceFusionIds =
            [
                .. DeviceFusions
                    .Where(fusion => fusion.Enabled)
                    .Select(fusion => fusion.Id)
            ]
        };
        Profiles.Add(profile);
        ActiveProfileId = profile.Id;
        return profile;
    }

    /// <summary> Keep the active standard profile's EnabledTrackerSerials in sync with live Trackers </summary>
    public void SyncActiveProfileTrackers()
    {
        if (ActiveProfile is not { Kind: ProfileKind.Standard } profile) return;

        profile.EnabledTrackerSerials.Clear();
        profile.EnabledTrackerSerials.UnionWith(Trackers
            .Where(tracker => tracker.IsActive && !string.IsNullOrEmpty(tracker.Serial))
            .Select(tracker => tracker.Serial));
    }

    // Save settings
    public void SaveSettings()
    {
        if (CheckingSettings || DoNotSaveSettings) return;
        AppData.Settings.SyncActiveProfileTrackers();
        Save(AppData.Settings, SettingsFilePath);
    }

    // Re/Load settings, migrating a legacy file if needed
    public void ReadSettings()
    {
        try
        {
            // Read application settings from $env:AppData/Amethyst/
            var result = LoadOrMigrate(SettingsFilePath);
            AppData.Settings = result.Settings;
            AppData.Settings.EnsureRelayDefaults();
            AppData.Settings.SyncActiveProfileTrackers();

            if (result.Outcome is SettingsLoadOutcome.MigratedFromLegacy or SettingsLoadOutcome.RecoveredFromCorrupt)
                Logger.Info($"The original settings file was backed up to \"{result.BackupFilePath}\" " +
                            "and replaced with defaults!");
        }
        catch (Exception e)
        {
            Logger.Error($"Error reading application settings! Message: {e.Message}");
        }

        Logger.Info("Requesting re-subscription from listeners...");
        Interfacing.AppSettingsRead(AppData.Settings, EventArgs.Empty);

        AppData.Settings.CheckSettings(true); // Check partially
    }

    public void CheckSettings(bool partial = false, TrackingDevice device = null, bool blockEvents = true,
        [CallerLineNumber] int lineNumber = 0, [CallerFilePath] string filePath = "",
        [CallerMemberName] string memberName = "")
    {
        // Basic config: global and pre-setup settings
        Logger.Info($"[Requested by {filePath}::{memberName}:{lineNumber}] " +
                    "Checking Amethyst AppSettings [global] configuration...");

        CheckingSettings = true; // Don't check interface
        BlockRaisedEvents = blockEvents; // Don't refresh

        // Check if the trackers set is broken
        // Default trackers are resolved by role, never by positional slots;
        // custom trackers keep their roles, missing defaults are appended
        var vectorBroken = DefaultTrackerRoles.Any(role => Trackers.All(tracker => tracker.Role != role));

        // Fix tracker serials and append any missing default roles
        EnsureDefaultTrackers(this);

        foreach (var tracker in Trackers)
        {
            // Force disable software orientation if used by a non-foot
            if (tracker.Role != TrackerType.TrackerLeftFoot &&
                tracker.Role != TrackerType.TrackerRightFoot &&
                tracker.OrientationTrackingOption is JointRotationTrackingOption.SoftwareCalculatedRotation
                    or JointRotationTrackingOption.SoftwareCalculatedRotationV2)
                tracker.OrientationTrackingOption = JointRotationTrackingOption.DeviceInferredRotation;
        }

        // If the set was broken, override the core lower-body trackers' statuses
        if (vectorBroken)
        {
            Trackers.Where(tracker => tracker.Role is TrackerType.TrackerWaist
                    or TrackerType.TrackerLeftFoot or TrackerType.TrackerRightFoot)
                .ToList().ForEach(tracker => tracker.IsActiveEnabled = true);

            // Try reading the default config
            Logger.Info("Checking out the default configuration settings...");

            // Enable more trackers if valid and requested
            if (DefaultSettings.ExtraTrackers ?? false)
            {
                Trackers.Where(tracker => tracker.Role is TrackerType.TrackerLeftElbow
                        or TrackerType.TrackerRightElbow or TrackerType.TrackerLeftKnee
                        or TrackerType.TrackerRightKnee)
                    .ToList().ForEach(tracker => tracker.IsActiveEnabled = true);
            }
        }

        // Scan for duplicate trackers
        foreach (var tracker in Trackers.GroupBy(x => x.Role)
                     .Where(g => g.Count() > 1)
                     .Select(y => y.First()).ToList())
        {
            Logger.Warn("A duplicate tracker was found in the trackers vector! Removing it...");
            Trackers.Remove(tracker); // Remove the duplicate tracker
        }

        // Check if any trackers are enabled
        // -> No trackers are enabled, force-enable the waist tracker (by role)
        if (!Trackers.Any(x => x.IsActiveEnabled))
        {
            Logger.Warn("All trackers were disabled, force-enabling the waist tracker!");

            var waistTracker = Trackers.FirstOrDefault(x => x.Role == TrackerType.TrackerWaist);
            if (waistTracker is not null)
                waistTracker.IsActiveEnabled = true; // Enable the waist tracker
        }

        // Fix statuses (optional)
        var pairedTrackerTypes = new List<(TrackerType L, TrackerType R)>
        {
            (TrackerType.TrackerLeftFoot, TrackerType.TrackerRightFoot),
            (TrackerType.TrackerLeftKnee, TrackerType.TrackerRightKnee),
            (TrackerType.TrackerLeftElbow, TrackerType.TrackerRightElbow),
            (TrackerType.TrackerLeftShoulder, TrackerType.TrackerRightShoulder)
        };

        if (!partial)
            Trackers.Where(tracker => !tracker.IsSupported).ToList()
                .ForEach(tracker => Logger.Info(
                    $"Tracker role {tracker.Role} is not supported by " +
                    $"({AppPlugins.CurrentServiceEndpoint.Guid}, " +
                    $"{AppPlugins.CurrentServiceEndpoint.Name})! " +
                    "Disabling this tracker and marking as unsupported!"));

        // Check pairs' configs
        if (UseTrackerPairs)
            pairedTrackerTypes.ForEach(typePair =>
            {
                var lT = Trackers.ToList().Find(x => x.Role == typePair.L);
                var rT = Trackers.ToList().Find(x => x.Role == typePair.R);
                if (lT is null || rT is null) return;

                rT.IsActiveEnabled = lT.IsActiveEnabled;
                rT.OrientationTrackingOption = lT.OrientationTrackingOption;
                rT.PositionTrackingFilterOption = lT.PositionTrackingFilterOption;
                rT.OrientationTrackingFilterOption = lT.OrientationTrackingFilterOption;
            });

        // Check filter indexes
        Logger.Info("Checking pose filter index settings...");
        Trackers.ToList().ForEach(tracker =>
        {
            tracker.PositionTrackingFilterOption =
                (JointPositionTrackingOption)Math.Clamp(
                    (int)tracker.PositionTrackingFilterOption,
                    (int)JointPositionTrackingOption.PositionTrackingFilterLerp,
                    (int)JointPositionTrackingOption.NoPositionTrackingFilter);

            tracker.OrientationTrackingFilterOption =
                (RotationTrackingFilterOption)Math.Clamp(
                    (int)tracker.OrientationTrackingFilterOption,
                    (int)RotationTrackingFilterOption.OrientationTrackingFilterSlerp,
                    (int)RotationTrackingFilterOption.NoOrientationTrackingFilter);

            tracker.OrientationTrackingOption =
                (JointRotationTrackingOption)Math.Clamp(
                    (int)tracker.OrientationTrackingOption,
                    (int)JointRotationTrackingOption.DeviceInferredRotation,
                    (int)JointRotationTrackingOption.DisableJointRotation);
        });

        // Optionally fix volume if too big somehow
        AppSoundsVolume = Math.Clamp(AppSoundsVolume, 0, 100);

        // Optionally fix calibration points
        CalibrationPointsNumber = Math.Clamp(CalibrationPointsNumber, 3, 5);

        // Optionally fix the app theme value
        AppTheme = Math.Clamp(AppTheme, 0, 2);

        // Optionally fix the selected language / select a new one
        var resourcePath = Path.Join(
            Interfacing.StringsDirectory, AppLanguage + ".json");

        // If there's no specified language, fallback to {system}
        if (string.IsNullOrEmpty(AppLanguage))
        {
            AppLanguage = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;

            Logger.Warn($"No language specified! Trying with the system one: \"{AppLanguage}\"!");
            resourcePath = Path.Join(
                Interfacing.StringsDirectory, AppLanguage + ".json");
        }

        // If the specified language doesn't exist somehow, fallback to 'en'
        if (!File.Exists(resourcePath))
        {
            Logger.Warn($"Could not load language resources at \"{resourcePath}\", falling back to 'en' (en.json)!");

            AppLanguage = "en"; // Change to english
            resourcePath = Path.Join(
                Interfacing.StringsDirectory, AppLanguage + ".json");
        }

        // If failed again, just give up
        if (!File.Exists(resourcePath))
            Logger.Warn($"Could not load language resources at \"{resourcePath}\", the app interface will be broken!");

        // That's all for basic config!
        CheckingSettings = false;
        BlockRaisedEvents = false;
        if (partial) return; // Don't.

        // Advanced config: runtime and tracking settings
        Logger.Info("Checking AppSettings [runtime] configuration...");
        var trackingDevice = device ?? AppPlugins.PrimaryDevice;

        // Check orientation option configs : feet (by role, not by slot)
        Logger.Info("Checking foot orientation settings...");
        foreach (var footTracker in Trackers.Where(tracker =>
                     tracker.Role is TrackerType.TrackerLeftFoot or TrackerType.TrackerRightFoot))
        {
            if (footTracker.OrientationTrackingOption is
                    JointRotationTrackingOption.SoftwareCalculatedRotation or
                    JointRotationTrackingOption.SoftwareCalculatedRotationV2 &&
                !trackingDevice.IsAppOrientationSupported)
                footTracker.OrientationTrackingOption =
                    JointRotationTrackingOption.DeviceInferredRotation;
        }

        // Validate the saved joint sources against the loaded devices:
        // unresolvable refs drop to the automatic role-mapped binding, and
        // re-enumerated devices get their serials refreshed
        Logger.Info("Checking if saved tracker joint sources resolve in loaded plugins...");
        foreach (var appTracker in Trackers)
        {
            var validPositionSource = AppTracker.ValidateSource(appTracker.PositionSource);
            if (!ReferenceEquals(validPositionSource, appTracker.PositionSource))
                appTracker.PositionSource = validPositionSource;

            var validOrientationSource = AppTracker.ValidateSource(appTracker.OrientationSource);
            if (!ReferenceEquals(validOrientationSource, appTracker.OrientationSource))
                appTracker.OrientationSource = validOrientationSource;

            // A tracker anchored to itself is meaningless: drop it
            // (the picker prevents creating these, saved files may not)
            if (appTracker.Anchor is
                    { TargetKind: AnchorTargetKind.TrackerRole, TargetTrackerRole: { } targetRole } &&
                targetRole == appTracker.Role)
                appTracker.Anchor = null;
        }
    }

    public void OnPropertyChanged(string propName = null)
    {
        if (BlockRaisedEvents) return; // Don't notify if blocked
        if (Dispatcher.UIThread.CheckAccess())
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
        else
            Dispatcher.UIThread.Post(() =>
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName)));
    }

    // === Loader / migrator ===

    /// <summary> Fresh defaults: default profile, seven default trackers, no devices </summary>
    public static AppSettings CreateDefaults()
    {
        var settings = new AppSettings
        {
            ActiveProfileId = "default",
            Profiles =
            [
                new TrackingProfile
                {
                    Id = "default",
                    DisplayName = "Default"
                }
            ],
            DisabledPluginIds = [DefaultDisabledOscPluginId]
        };

        EnsureDefaultTrackers(settings);
        settings.EnsureRelayDefaults();
        return settings;
    }

    /// <summary>
    ///     Load the settings file, migrating legacy (schema &lt; 3) or unreadable files:
    ///     the original is backed up (never overwritten) and replaced with defaults.
    /// </summary>
    public static SettingsLoadResult LoadOrMigrate(string filePath)
    {
        // No settings file: create and persist fresh defaults
        if (!File.Exists(filePath))
        {
            var fresh = CreateDefaults();
            Save(fresh, filePath);
            return new SettingsLoadResult(fresh, SettingsLoadOutcome.FreshInstall, null);
        }

        // Probe the schema marker before trusting the file.
        // 0 => no marker at all: a legacy file; 1..2 => explicit legacy schema; -1 => unparseable.
        var schemaVersion = 0;
        try
        {
            var parsed = JObject.Parse(File.ReadAllText(filePath));
            if (parsed.TryGetValue("SchemaVersion", out var marker) && marker.Type == JTokenType.Integer)
                schemaVersion = marker.Value<int>();
        }
        catch (Exception e)
        {
            schemaVersion = -1;
            Logger.Error($"Settings file \"{filePath}\" could not be parsed: {e.Message}");
        }

        // Current (or newer) schema: load it as-is and sanitize the tracker set
        if (schemaVersion >= CurrentSchemaVersion)
        {
            try
            {
                var loaded = JsonConvert.DeserializeObject<AppSettings>(
                    File.ReadAllText(filePath)) ?? CreateDefaults();

                loaded.Profiles ??= [];
                loaded.ConfiguredDevices ??= [];
                EnsureDefaultTrackers(loaded);
                loaded.GetOrCreateActiveProfile();
                loaded.EnsureRelayDefaults();
                return new SettingsLoadResult(loaded, SettingsLoadOutcome.LoadedCurrent, null);
            }
            catch (Exception e)
            {
                Logger.Error($"Could not deserialize settings from \"{filePath}\": {e.Message}");
                // Fall through: back the unusable file up and reset
            }
        }

        // Legacy (schema < 3) or otherwise unusable: back the original up and reset to defaults
        var backupPath = BackupFile(filePath);
        var defaults = CreateDefaults();
        Save(defaults, filePath);

        var outcome = schemaVersion is >= 0 and < CurrentSchemaVersion
            ? SettingsLoadOutcome.MigratedFromLegacy
            : SettingsLoadOutcome.RecoveredFromCorrupt;

        return new SettingsLoadResult(defaults, outcome, backupPath);
    }

    /// <summary> Persist the settings to disk (pretty-printed JSON) </summary>
    public static void Save(AppSettings settings, string filePath)
    {
        try
        {
            var directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            File.WriteAllText(filePath, JsonConvert.SerializeObject(settings, Formatting.Indented));
        }
        catch (Exception e)
        {
            Logger.Error($"Error saving application settings! Message: {e.Message}");
        }
    }

    /// <summary>
    ///     Sanitize the tracker set: default-role trackers get their role serials, and any
    ///     missing default role is appended (enabled for the core lower-body set). Existing
    ///     custom trackers are never overwritten.
    /// </summary>
    public static void EnsureDefaultTrackers(AppSettings settings)
    {
        // Default trackers' serials follow their roles
        foreach (var tracker in settings.Trackers)
            if (DefaultTrackerRoles.Contains(tracker.Role) &&
                TypeUtils.TrackerTypeRoleSerialDictionary.TryGetValue(tracker.Role, out var roleSerial))
                tracker.Serial = roleSerial;

        // Append any missing default role
        foreach (var role in DefaultTrackerRoles.Where(
                     role => settings.Trackers.All(tracker => tracker.Role != role)))
        {
            settings.Trackers.Add(new AppTracker
            {
                Role = role,
                Serial = TypeUtils.TrackerTypeRoleSerialDictionary.GetValueOrDefault(role),

                // The core lower-body set is enabled out of the box
                IsActiveEnabled = role is TrackerType.TrackerWaist
                    or TrackerType.TrackerLeftFoot or TrackerType.TrackerRightFoot
            });
        }
    }

    /// <summary> Copy the file next to itself, never overwriting an existing backup </summary>
    private static string BackupFile(string filePath)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (string.IsNullOrEmpty(directory)) directory = ".";

        var name = Path.GetFileNameWithoutExtension(filePath);
        var extension = Path.GetExtension(filePath);

        var backupPath = Path.Join(directory, $"{name}.legacy-backup{extension}");
        for (var i = 1; File.Exists(backupPath); i++)
            backupPath = Path.Join(directory, $"{name}.legacy-backup-{i}{extension}");

        File.Copy(filePath, backupPath);
        return backupPath;
    }
}

public enum SettingsLoadOutcome
{
    /// <summary> No settings file existed: fresh defaults were created and persisted </summary>
    FreshInstall,

    /// <summary> An existing file with the current schema was loaded as-is </summary>
    LoadedCurrent,

    /// <summary> A file with an older schema was backed up and replaced with defaults </summary>
    MigratedFromLegacy,

    /// <summary> An unreadable file was backed up and replaced with defaults </summary>
    RecoveredFromCorrupt
}

public sealed record SettingsLoadResult(
    AppSettings Settings,
    SettingsLoadOutcome Outcome,
    string BackupFilePath);

public static class DefaultSettings
{
    public static string TrackingDevice
    {
        get => PathsHandler.LocalSettings["TrackingDevice"] as string;
        set => PathsHandler.LocalSettings["TrackingDevice"] = value;
    }

    public static string ServiceEndpoint
    {
        get => PathsHandler.LocalSettings["ServiceEndpoint"] as string;
        set => PathsHandler.LocalSettings["ServiceEndpoint"] = value;
    }

    public static bool? ExtraTrackers
    {
        get => PathsHandler.LocalSettings["ExtraTrackers"] as bool?;
        set => PathsHandler.LocalSettings["ExtraTrackers"] = value;
    }

    public static bool SetupFinished
    {
        get => PathsHandler.LocalSettings["FirstSetupFinished"] as bool? ?? false;
        set => PathsHandler.LocalSettings["FirstSetupFinished"] = value;
    }

    public static string PendingSetupProfileName
    {
        get => PathsHandler.LocalSettings["PendingSetupProfileName"] as string;
        set => PathsHandler.LocalSettings["PendingSetupProfileName"] = value;
    }

    public static bool PendingSetupIsNewProfile
    {
        get => PathsHandler.LocalSettings["PendingSetupIsNewProfile"] as bool? ?? false;
        set => PathsHandler.LocalSettings["PendingSetupIsNewProfile"] = value;
    }
}

public class LocalizationSettings
{
    public string AmethystStringsFolder { get; set; }
    public SortedDictionary<string, string> PluginStringFolders { get; set; }
}
