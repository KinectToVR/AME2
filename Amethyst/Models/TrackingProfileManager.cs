
using Amethyst.Classes;
using Amethyst.Services.Relay;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Avalonia.Threading;

namespace Amethyst.Models;

/// <summary>
///     Creates and applies <see cref="TrackingProfile" />s: named snapshots
///     of which devices, trackers, device fusions, and handoff rules are
///     enabled. Switching a profile only toggles the enable flags of the
///     stored configuration: no calibrations, tracker settings, rules, or
///     fusions are ever deleted.
/// </summary>
public static class TrackingProfileManager
{
    public const string DefaultProfileId = "default";
    public const string RelaySenderProfileId = "relay-sender";

    /// <summary>
    ///     Ensures the built-in default and Tracking Relay sender profiles exist.
    /// </summary>
    public static void EnsureBuiltInProfiles()
    {
        var settings = AppData.Settings;
        settings.Profiles ??= [];
        settings.GetOrCreateActiveProfile();

        if (GetProfile(DefaultProfileId) is null)
        {
            settings.Profiles.Insert(0, new TrackingProfile
            {
                Id = DefaultProfileId,
                DisplayName = "Default",
                Kind = ProfileKind.Standard
            });
        }

        var relayProfile = GetProfile(RelaySenderProfileId);
        if (relayProfile is null)
        {
            settings.Profiles.Add(new TrackingProfile
            {
                Id = RelaySenderProfileId,
                DisplayName = "Tracking Relay",
                Kind = ProfileKind.RelaySender
            });
        }
        else
        {
            relayProfile.Kind = ProfileKind.RelaySender;
            if (string.IsNullOrWhiteSpace(relayProfile.DisplayName))
                relayProfile.DisplayName = "Tracking Relay";
        }
    }

    /// <summary> The profile with the given Id, or null </summary>
    public static TrackingProfile GetProfile(string id) =>
        AppData.Settings.Profiles.FirstOrDefault(profile => profile.Id == id);

    /// <summary>
    ///     Capture the current configuration into a new named profile:
    ///     every used device, enabled tracker, handoff rule, and fusion.
    /// </summary>
    public static TrackingProfile CreateProfileFromCurrent(string displayName, string id = null)
    {
        var profile = new TrackingProfile
        {
            Id = string.IsNullOrEmpty(id) ? $"profile-{Guid.NewGuid():N}" : id,
            DisplayName = displayName,
            ActiveDeviceKeys = CaptureActiveDeviceKeys(),
            EnabledTrackerSerials =
            [
                .. AppData.Settings.Trackers
                    .Where(tracker => tracker.IsActiveEnabled)
                    .Select(tracker => tracker.Serial)
            ],
            EnabledHandoffTargetKeys =
            [
                .. AppData.Settings.HandoffRules
                    .Where(rule => rule.Enabled)
                    .Select(rule => rule.TargetKey)
            ],
            EnabledDeviceFusionIds =
            [
                .. AppData.Settings.DeviceFusions
                    .Where(fusion => fusion.Enabled)
                    .Select(fusion => fusion.Id)
            ]
        };

        AppData.Settings.Profiles.Add(profile);
        AppData.Settings.SaveSettings();

        Logger.Info($"Captured the tracking profile '{profile.Id}' ('{displayName}'): " +
                    $"{profile.ActiveDeviceKeys.Count} device(s), " +
                    $"{profile.EnabledTrackerSerials.Count} tracker(s), " +
                    $"{profile.EnabledHandoffTargetKeys.Count} handoff rule(s), " +
                    $"{profile.EnabledDeviceFusionIds.Count} fusion(s).");

        return profile;
    }

    /// <summary>
    ///     Apply a profile: toggle the enable flags of the stored devices,
    ///     trackers, fusions, and handoff rules. Stored calibrations and all
    ///     other settings are left untouched.
    /// </summary>
    public static bool SwitchProfile(string id) =>
        SwitchProfileCore(id, previousActiveKeysOverride: null);

    private static bool SwitchProfileCore(string id, ISet<string> previousActiveKeysOverride)
    {
        var profile = GetProfile(id);
        if (profile is null)
        {
            Logger.Warn($"Could not switch to the tracking profile '{id}': not found!");
            return false;
        }

        var wasSender = AppData.Settings.IsRelaySenderMode;

        var previousActiveKeys = previousActiveKeysOverride
            ?? AppData.Settings.ActiveProfile?.ActiveDeviceKeys
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? [];

        SeedRelaySenderProfileDevicesIfEmpty(profile, previousActiveKeys);
        ApplyProfile(profile);

        profile.ModifiedUtc = DateTimeOffset.UtcNow;
        AppData.Settings.ActiveProfileId = id;
        AppData.Settings.SaveSettings();
        AppData.Settings.OnPropertyChanged();

        var isSender = profile.IsRelaySender;
        var newActiveKeys = profile.ActiveDeviceKeys
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        _ = SyncProfileTransitionAsync(previousActiveKeys, newActiveKeys, wasSender, isSender);

        Logger.Info($"Switched to the tracking profile '{id}' ('{profile.DisplayName}').");
        return true;
    }

    /// <summary>
    ///     Async variant of <see cref="SwitchProfile" /> that awaits device shutdown/initialization.
    /// </summary>
    public static async Task<bool> SwitchProfileAsync(string id)
    {
        var profile = GetProfile(id);
        if (profile is null)
        {
            Logger.Warn($"Could not switch to the tracking profile '{id}': not found!");
            return false;
        }

        var wasSender = AppData.Settings.IsRelaySenderMode;

        var previousActiveKeys = AppData.Settings.ActiveProfile?.ActiveDeviceKeys
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];

        SeedRelaySenderProfileDevicesIfEmpty(profile, previousActiveKeys);
        ApplyProfile(profile);

        profile.ModifiedUtc = DateTimeOffset.UtcNow;
        AppData.Settings.ActiveProfileId = id;
        AppData.Settings.SaveSettings();
        AppData.Settings.OnPropertyChanged();

        var isSender = profile.IsRelaySender;
        var newActiveKeys = profile.ActiveDeviceKeys
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        await SyncProfileTransitionAsync(previousActiveKeys, newActiveKeys, wasSender, isSender);

        Logger.Info($"Switched to the tracking profile '{id}' ('{profile.DisplayName}').");
        return true;
    }

    private static void SeedRelaySenderProfileDevicesIfEmpty(
        TrackingProfile profile, ISet<string> previousActiveKeys)
    {
        if (!profile.IsRelaySender || profile.ActiveDeviceKeys.Count > 0)
            return;

        var relayPrefix = $"{RelayReceiverProvider.PluginGuid}::";
        foreach (var key in previousActiveKeys)
        {
            if (string.IsNullOrWhiteSpace(key))
                continue;
            if (key.StartsWith(relayPrefix, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, RelayReceiverProvider.PluginGuid, StringComparison.OrdinalIgnoreCase))
                continue;

            profile.ActiveDeviceKeys.Add(key);
        }
    }

    private static async Task SyncProfileTransitionAsync(
        ISet<string> previousActiveKeys,
        ISet<string> newActiveKeys,
        bool wasSender,
        bool isSender)
    {
        if (!wasSender && isSender)
        {
            // Entering Relay Sender mode
            Interfacing.AppTrackersInitialized = false;
            try
            {
                await AppPlugins.CurrentServiceEndpoint.Shutdown();
            }
            catch (Exception ex)
            {
                Logger.Warn($"Failed to shut down service endpoint when entering Relay Sender mode: {ex.Message}");
            }

            await SyncActiveDeviceLifecycleAsync(previousActiveKeys, newActiveKeys);
            await RelayManager.Instance.SyncModeAsync();
        }
        else if (wasSender && !isSender)
        {
            // Leaving Relay Sender mode
            await RelayManager.Instance.SyncModeAsync();
            await SyncActiveDeviceLifecycleAsync(previousActiveKeys, newActiveKeys);

            try
            {
                await AppPlugins.CurrentServiceEndpoint.Initialize();
            }
            catch (Exception ex)
            {
                Logger.Warn($"Failed to initialize service endpoint when leaving Relay Sender mode: {ex.Message}");
            }

            AppPlugins.SyncEndpointRawDevicesTap();
            Interfacing.ServiceEndpointSetup();
        }
        else
        {
            await SyncActiveDeviceLifecycleAsync(previousActiveKeys, newActiveKeys);
        }

        if (wasSender != isSender)
        {
            Dispatcher.UIThread.Post(() =>
            {
                Shared.Main.Context?.Refresh();
                Shared.Events.RequestInterfaceReload();
            });
        }
    }

    private static async Task SyncActiveDeviceLifecycleAsync(
        ISet<string> previousActiveKeys, ISet<string> newActiveKeys)
    {
        var toShutdown = previousActiveKeys
            .Where(key => !newActiveKeys.Contains(key))
            .Select(AppPlugins.GetDeviceByKeyOrGuid)
            .Where(device => device is { IsInitialized: true })
            .DistinctBy(device => device.DeviceKey)
            .ToList();

        var toInitialize = newActiveKeys
            .Where(key => !previousActiveKeys.Contains(key))
            .Select(AppPlugins.GetDeviceByKeyOrGuid)
            .Where(device => device is { IsInitialized: false })
            .DistinctBy(device => device.DeviceKey)
            .ToList();

        // Shut down outgoing devices first so exclusive hardware (e.g. Kinect USB) is released
        foreach (var device in toShutdown)
        {
            try
            {
                await device.Shutdown();
            }
            catch (Exception ex)
            {
                Logger.Warn($"Failed to shut down '{device.DeviceKey}' on profile switch: {ex.Message}");
            }
        }

        foreach (var device in toInitialize)
        {
            try
            {
                await device.Initialize();
            }
            catch (Exception ex)
            {
                Logger.Warn($"Failed to initialize '{device.DeviceKey}' on profile switch: {ex.Message}");
            }
        }

        AppData.Settings.CheckSettings(false, AppPlugins.ActiveDevices().FirstOrDefault());
        AppData.Settings.Trackers.ToList().ForEach(tracker => tracker.OnPropertyChanged());
        AppPlugins.UpdateTrackingDevicesInterface();
        AppPlugins.TrackersConfigChanged();
        DevicesPageViewModel.NotifyExternalChange();
        Shared.Events.RequestJointSettingsRefreshEvent?.Invoke(null, EventArgs.Empty);
    }

    /// <summary> Rename a profile; built-in profiles keep their system names </summary>
    public static bool RenameProfile(string id, string displayName)
    {
        if (string.Equals(id, DefaultProfileId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(id, RelaySenderProfileId, StringComparison.OrdinalIgnoreCase))
            return false;

        var profile = GetProfile(id);
        if (profile is null || string.IsNullOrEmpty(displayName)) return false;

        profile.DisplayName = displayName;
        profile.ModifiedUtc = DateTimeOffset.UtcNow;
        AppData.Settings.SaveSettings();
        AppData.Settings.OnPropertyChanged();
        return true;
    }

    /// <summary>
    ///     Delete a profile. Built-in profiles can't be deleted, and at least one
    ///     standard profile must remain; deleting the active one falls back to the
    ///     default (and applies it).
    /// </summary>
    public static bool DeleteProfile(string id)
    {
        if (string.Equals(id, DefaultProfileId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(id, RelaySenderProfileId, StringComparison.OrdinalIgnoreCase))
            return false;

        var profile = GetProfile(id);
        if (profile is null || profile.IsRelaySender) return false;

        if (AppData.Settings.Profiles.Count(p => !p.IsRelaySender) <= 1) return false;

        var previousActiveKeys = profile.ActiveDeviceKeys
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        AppData.Settings.Profiles.Remove(profile);

        if (AppData.Settings.ActiveProfileId == id)
        {
            // The active profile is gone: fall back to the default (or first surviving standard profile)
            var fallbackId = GetProfile(DefaultProfileId)?.Id
                ?? AppData.Settings.Profiles.First(p => !p.IsRelaySender).Id;
            Logger.Info($"The deleted profile '{id}' was active, falling back to '{fallbackId}'...");
            return SwitchProfileCore(fallbackId, previousActiveKeys);
        }

        AppData.Settings.SaveSettings();
        return true;
    }

    /// <summary> DeviceKeys ("PluginGuid::Serial") of every used device </summary>
    private static SortedSet<string> CaptureActiveDeviceKeys() =>
        AppData.Settings.ConfiguredDevices.Count > 0
            ? [.. AppData.Settings.GetActiveDevices().Select(record => record.DeviceKey)]
            :
            [
                .. AppPlugins.TrackingDevicesByKeys
                    .Where(pair => pair.Value.IsUsed)
                    .Select(pair => pair.Key)
            ];

    private static void ApplyProfile(TrackingProfile profile)
    {
        var settings = AppData.Settings;

        // Device activation is projected directly from ActiveDeviceKeys by
        // TrackingRuntimeConfigBuilder. DisabledPluginIds is a separate global
        // plugin-loader preference and must not be rewritten by profile switches.

        // Trackers: only the enabled flag flips, all settings are kept
        foreach (var tracker in settings.Trackers)
            tracker.IsActiveEnabled = profile.EnabledTrackerSerials.Contains(tracker.Serial);

        // Handoff rules: only the enabled flag flips
        foreach (var rule in settings.HandoffRules)
            rule.Enabled = profile.EnabledHandoffTargetKeys.Contains(rule.TargetKey);

        // Device fusions: only the enabled flag flips
        foreach (var fusion in settings.DeviceFusions)
            fusion.Enabled = profile.EnabledDeviceFusionIds.Contains(fusion.Id);
    }
}
