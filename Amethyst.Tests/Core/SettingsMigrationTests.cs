using System.Numerics;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Models;
using Amethyst.Utils;
using Avalonia.Headless.XUnit;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Amethyst.Tests.Core;

/// <summary>
///     Settings migration coverage: schema &lt; 3 detection, backup creation,
///     default reset, and a clean round-trip of the seven default trackers.
/// </summary>
public class SettingsMigrationTests : IDisposable
{
    private static int _loggerInitialized;

    private readonly string _tempDir;

    public SettingsMigrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ame2-settings-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        // AppTracker setters autosave into the real app data folder; suppress that here
        AppSettings.DoNotSaveSettings = true;

        // The corrupt-file path logs through Logger, which needs a log file configured
        if (Interlocked.Exchange(ref _loggerInitialized, 1) == 1) return;
        Logger.Init(Path.Combine(_tempDir, $"Amethyst.Tests_{DateTime.Now:yyyyMMdd-HHmmss.ffffff}.log"));
    }

    public void Dispose()
    {
        AppSettings.DoNotSaveSettings = false;

        try
        {
            Directory.Delete(_tempDir, true);
        }
        catch
        {
            // Best effort: temp files are disposable
        }
    }

    private string SettingsPath => Path.Combine(_tempDir, "AmethystSettings.json");

    private static void AssertDefaultTrackers(AppSettings settings)
    {
        // The seven default trackers, in the canonical role order
        Assert.Equal(7, settings.Trackers.Count);
        Assert.Equal(AppSettings.DefaultTrackerRoles, settings.Trackers.Select(tracker => tracker.Role));

        // Serials follow roles
        foreach (var tracker in settings.Trackers)
            Assert.Equal(TypeUtils.TrackerTypeRoleSerialDictionary[tracker.Role], tracker.Serial);

        // The core lower-body set is enabled out of the box, the rest is not
        foreach (var tracker in settings.Trackers)
            Assert.Equal(
                tracker.Role is TrackerType.TrackerWaist
                    or TrackerType.TrackerLeftFoot or TrackerType.TrackerRightFoot,
                tracker.IsActiveEnabled);
    }

    [AvaloniaFact]
    public void NoSettingsFile_CreatesFreshDefaults()
    {
        var result = AppSettings.LoadOrMigrate(SettingsPath);

        Assert.Equal(SettingsLoadOutcome.FreshInstall, result.Outcome);
        Assert.Null(result.BackupFilePath);
        Assert.Equal(AppSettings.CurrentSchemaVersion, result.Settings.SchemaVersion);
        Assert.Equal("default", result.Settings.ActiveProfileId);
        Assert.Single(result.Settings.Profiles, profile => profile.Id == "default");
        Assert.Contains(AppSettings.DefaultDisabledOscPluginId, result.Settings.DisabledPluginIds);
        AssertDefaultTrackers(result.Settings);

        // The fresh settings were persisted to disk, with the schema marker
        Assert.True(File.Exists(SettingsPath));
        Assert.Equal(AppSettings.CurrentSchemaVersion,
            (int)JObject.Parse(File.ReadAllText(SettingsPath))["SchemaVersion"]!);
    }

    [AvaloniaFact]
    public void LegacyFileWithoutSchemaMarker_IsBackedUpAndReset()
    {
        // A realistic legacy settings file: no SchemaVersion marker anywhere
        const string legacyText = """
            {
              "AppTheme": 1,
              "IsFlipEnabled": true,
              "TrackingDeviceGuid": "K2VRTEAM-AME2-APII-DVCE-DVCEKINECTV1",
              "ServiceEndpointGuid": "K2VRTEAM-AME2-APII-SNDP-OPENVR",
              "TrackersVector": [
                { "Role": "TrackerWaist", "Serial": "AME-WAIST", "IsActiveEnabled": true },
                { "Role": "TrackerLeftFoot", "Serial": "AME-LFOOT", "IsActiveEnabled": true }
              ],
              "DeviceCalibrationRotationMatrices": {
                "K2VRTEAM-AME2-APII-DVCE-DVCEKINECTV1": { "X": 0.0, "Y": 0.0, "Z": 0.0, "W": 1.0 }
              }
            }
            """;
        File.WriteAllText(SettingsPath, legacyText);

        var result = AppSettings.LoadOrMigrate(SettingsPath);

        // The legacy file was detected, backed up, and replaced with defaults
        Assert.Equal(SettingsLoadOutcome.MigratedFromLegacy, result.Outcome);
        Assert.NotNull(result.BackupFilePath);
        Assert.Equal(legacyText, File.ReadAllText(result.BackupFilePath!));
        AssertDefaultTrackers(result.Settings);

        // The settings file itself is now the current schema
        Assert.Equal(AppSettings.CurrentSchemaVersion,
            (int)JObject.Parse(File.ReadAllText(SettingsPath))["SchemaVersion"]!);
    }

    [AvaloniaFact]
    public void ExplicitSchemaVersionBelowThree_IsBackedUpAndReset()
    {
        File.WriteAllText(SettingsPath,
            """{ "SchemaVersion": 2, "IsFlipEnabled": true, "TrackersVector": [] }""");

        var result = AppSettings.LoadOrMigrate(SettingsPath);

        Assert.Equal(SettingsLoadOutcome.MigratedFromLegacy, result.Outcome);
        Assert.NotNull(result.BackupFilePath);
        Assert.Equal(AppSettings.CurrentSchemaVersion, result.Settings.SchemaVersion);
        AssertDefaultTrackers(result.Settings);
    }

    [AvaloniaFact]
    public void CorruptSettingsFile_IsBackedUpAndReset()
    {
        const string corruptText = "{ definitely not valid json";
        File.WriteAllText(SettingsPath, corruptText);

        var result = AppSettings.LoadOrMigrate(SettingsPath);

        Assert.Equal(SettingsLoadOutcome.RecoveredFromCorrupt, result.Outcome);
        Assert.NotNull(result.BackupFilePath);
        Assert.Equal(corruptText, File.ReadAllText(result.BackupFilePath!));
        AssertDefaultTrackers(result.Settings);

        // The settings file itself is valid again
        Assert.Equal(AppSettings.CurrentSchemaVersion,
            (int)JObject.Parse(File.ReadAllText(SettingsPath))["SchemaVersion"]!);
    }

    [AvaloniaFact]
    public void Settings_RoundTripSevenDefaultTrackersAndRecords()
    {
        var settings = AppSettings.CreateDefaults();
        settings.ConfiguredDevices.Add(new ConfiguredDeviceRecord
        {
            PluginId = "K2VRTEAM-AME2-APII-DVCE-DVCEKINECTV1",
            Serial = "kinect360",
            HardwareSerial = "usb-123",
            CustomDisplayName = "Living room Kinect",
            FlipEnabled = true,
            ExternalFlipEnabled = true,
            ExternalFlipSourceDeviceKey = "openvr::tracker-1"
        });
        settings.Profiles[0].ActiveDeviceKeys.Add(
            "K2VRTEAM-AME2-APII-DVCE-DVCEKINECTV1::kinect360");

        // Populate every storage area to verify a full round-trip
        settings.Calibrations["K2VRTEAM-AME2-APII-DVCE-DVCEKINECTV1::kinect360"] = new CalibrationRecord
        {
            Translation = new Vector3(0.1f, 0.2f, 0.3f),
            Rotation = Quaternion.CreateFromYawPitchRoll(0.4f, 0.5f, 0.6f),
            Origin = new Vector3(1, 2, 3),
            LastCalibratedUtc = DateTimeOffset.FromUnixTimeSeconds(1700000000)
        };

        settings.HandoffRules.Add(new HandoffRule
        {
            TargetKey = "openvr::role::LeftController",
            AuxiliarySource = new JointSourceRef
            {
                PluginId = "K2VRTEAM-AME2-APII-DVCE-DVCEKINECTV1",
                Serial = "kinect360",
                JointRole = TrackedJointType.JointHandLeft,
                Weight = 0.75f
            },
            Timing = new TrackingHandoffConfig { CrossfadeInSeconds = 0.2f }
        });

        settings.DeviceFusions.Add(new DeviceFusionRecord
        {
            Id = "fusion-1",
            TargetDeviceKey = "K2VRTEAM-AME2-APII-DVCE-DVCEKINECTV1::kinect360",
            NativeFusionId = "kinect.fusion"
        });

        settings.Profiles.Add(new TrackingProfile
        {
            Id = "full",
            DisplayName = "Full body",
            ActiveDeviceKeys = ["K2VRTEAM-AME2-APII-DVCE-DVCEKINECTV1::kinect360"],
            EnabledHandoffTargetKeys = ["openvr::role::LeftController"],
            EnabledDeviceFusionIds = ["fusion-1"]
        });

        AppSettings.Save(settings, SettingsPath);
        var result = AppSettings.LoadOrMigrate(SettingsPath);

        Assert.Equal(SettingsLoadOutcome.LoadedCurrent, result.Outcome);
        Assert.Null(result.BackupFilePath);

        // The seven default trackers survived the round-trip untouched
        AssertDefaultTrackers(result.Settings);

        var configuredDevice = Assert.Single(result.Settings.ConfiguredDevices);
        Assert.Equal("K2VRTEAM-AME2-APII-DVCE-DVCEKINECTV1", configuredDevice.PluginId);
        Assert.Equal("kinect360", configuredDevice.Serial);
        Assert.Equal("usb-123", configuredDevice.HardwareSerial);
        Assert.Equal("Living room Kinect", configuredDevice.CustomDisplayName);
        Assert.True(configuredDevice.FlipEnabled);
        Assert.True(configuredDevice.ExternalFlipEnabled);
        Assert.Equal("openvr::tracker-1", configuredDevice.ExternalFlipSourceDeviceKey);
        Assert.Contains(configuredDevice.DeviceKey, result.Settings.Profiles[0].ActiveDeviceKeys);

        // Calibrations (stored per DeviceKey)
        var calibration = result.Settings.Calibrations["K2VRTEAM-AME2-APII-DVCE-DVCEKINECTV1::kinect360"];
        Assert.Equal(new Vector3(0.1f, 0.2f, 0.3f), calibration.Translation);
        Assert.Equal(Quaternion.CreateFromYawPitchRoll(0.4f, 0.5f, 0.6f), calibration.Rotation);
        Assert.Equal(new Vector3(1, 2, 3), calibration.Origin);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000000), calibration.LastCalibratedUtc);

        // Handoff rules and their timing config
        var rule = Assert.Single(result.Settings.HandoffRules);
        Assert.Equal("openvr::role::LeftController", rule.TargetKey);
        Assert.True(rule.Enabled);
        Assert.NotNull(rule.AuxiliarySource);
        Assert.Equal(TrackedJointType.JointHandLeft, rule.AuxiliarySource!.JointRole);
        Assert.Equal(0.75f, rule.AuxiliarySource.Weight, 5);
        Assert.Equal(0.2f, rule.Timing.CrossfadeInSeconds, 5);
        Assert.Equal(0.20f, rule.Timing.CrossfadeOutSeconds, 5); // Spec default

        // Device fusions
        var fusion = Assert.Single(result.Settings.DeviceFusions);
        Assert.Equal("fusion-1", fusion.Id);
        Assert.Equal("kinect.fusion", fusion.NativeFusionId);

        // Profiles: the default plus the stored one, with references intact
        Assert.Equal(2, result.Settings.Profiles.Count);
        var fullProfile = result.Settings.Profiles.Single(profile => profile.Id == "full");
        Assert.Equal("Full body", fullProfile.DisplayName);
        Assert.Contains("K2VRTEAM-AME2-APII-DVCE-DVCEKINECTV1::kinect360", fullProfile.ActiveDeviceKeys);
        Assert.Contains("openvr::role::LeftController", fullProfile.EnabledHandoffTargetKeys);
        Assert.Contains("fusion-1", fullProfile.EnabledDeviceFusionIds);
    }

    [AvaloniaFact]
    public void LegacyBaseAndOverridesMigrateToActiveConfiguredInstances()
    {
        var previousSettings = AppData.Settings;
        try
        {
            AppPlugins.TrackingDevicesList.Clear();
            AppPlugins.TrackingDevicesByKeys.Clear();
            var primary = PluginPlaceholders.Device("LEGACYBASE", "serial-base");
            var secondary = PluginPlaceholders.Device("LEGACYOVR", "serial-override");
            AppPlugins.RegisterDeviceWrapper(primary.Guid, primary);
            AppPlugins.RegisterDeviceWrapper(secondary.Guid, secondary);

            var settings = AppSettings.CreateDefaults();
            AppData.Settings = settings;
            settings.TrackingDeviceGuid = primary.Guid;
            settings.OverrideDevicesGuidMap.Add(secondary.Guid);
            settings.IsFlipEnabled = true;

            settings.MigrateLegacyDeviceConfiguration();

            Assert.Equal(2, settings.ConfiguredDevices.Count);
            Assert.Equal(2, settings.ActiveProfile.ActiveDeviceKeys.Count);
            Assert.True(settings.GetConfiguredDevice(primary.DeviceKey).FlipEnabled);
            Assert.False(settings.GetConfiguredDevice(secondary.DeviceKey).FlipEnabled);

            // The legacy fields are consumed and cleared: the records are
            // the only source of truth from now on
            Assert.Equal(string.Empty, settings.TrackingDeviceGuid);
            Assert.Empty(settings.OverrideDevicesGuidMap);
            Assert.False(settings.IsFlipEnabled);
            Assert.False(settings.IsExternalFlipEnabled);

            Assert.Equal(settings.Trackers.Where(tracker => tracker.IsActiveEnabled)
                    .Select(tracker => tracker.Serial).OrderBy(serial => serial),
                settings.ActiveProfile.EnabledTrackerSerials.OrderBy(serial => serial));
        }
        finally
        {
            AppData.Settings = previousSettings;
            AppPlugins.TrackingDevicesList.Clear();
            AppPlugins.TrackingDevicesByKeys.Clear();
        }
    }

    [AvaloniaFact]
    public void LoadCurrentSchema_AppendsMissingDefaultTrackerRoles()
    {
        // A hand-trimmed settings file: only the waist tracker survived
        File.WriteAllText(SettingsPath, """
            {
              "SchemaVersion": 3,
              "ActiveProfileId": "default",
              "Trackers": [
                { "Role": "TrackerWaist", "Serial": "AME-WAIST", "IsActiveEnabled": false }
              ]
            }
            """);

        var result = AppSettings.LoadOrMigrate(SettingsPath);

        Assert.Equal(SettingsLoadOutcome.LoadedCurrent, result.Outcome);
        Assert.Equal(7, result.Settings.Trackers.Count);
        Assert.Equal(AppSettings.DefaultTrackerRoles,
            result.Settings.Trackers.Select(tracker => tracker.Role));

        // The existing tracker is preserved as-is (still disabled);
        // the appended core trackers are enabled, the rest are not
        var waist = result.Settings.Trackers.Single(tracker => tracker.Role == TrackerType.TrackerWaist);
        Assert.False(waist.IsActiveEnabled);

        var leftFoot = result.Settings.Trackers.Single(tracker => tracker.Role == TrackerType.TrackerLeftFoot);
        Assert.True(leftFoot.IsActiveEnabled);
    }
}
