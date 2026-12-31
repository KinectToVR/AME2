
using Amethyst.Classes;
using Amethyst.Models;

namespace Amethyst.Utils;

/// <summary>
///     Explorer-style unique display names for configured device instances:
///     the first instance keeps its name, every colliding one gets a " (n)"
///     suffix. Names are derived at display time (never persisted), so
///     removing the original instance never leaves a stale suffix behind.
/// </summary>
public static class DeviceNaming
{
    /// <summary>
    ///     Unique display names for [devices], keyed by DeviceKey, in the
    ///     order given. Instances of one plugin typically share their
    ///     plugin-provided name; the suffixes tell them apart everywhere a
    ///     user picks a device (the Devices page, the joint source picker).
    /// </summary>
    public static IReadOnlyDictionary<string, string> BuildUniqueNames(
        IEnumerable<TrackingDevice> devices)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var result = new Dictionary<string, string>();

        foreach (var device in devices)
        {
            if (device is null || result.ContainsKey(device.DeviceKey)) continue;

            // The plugin-provided name, or the key when nothing better exists
            var name = device.DisplayName;
            if (string.IsNullOrWhiteSpace(name)) name = device.Name;
            if (string.IsNullOrWhiteSpace(name)) name = device.DeviceKey;

            result[device.DeviceKey] = MakeUnique(name, used);
        }

        return result;
    }

    /// <summary> The unique display name of one device, or its raw name </summary>
    public static string DisplayNameOf(TrackingDevice device,
        IReadOnlyDictionary<string, string> names)
    {
        return device is not null && names.TryGetValue(device.DeviceKey, out var name)
            ? name
            : device?.DisplayName ?? string.Empty;
    }

    /// <summary>
    ///     The devices configured in settings, resolved against the loaded
    ///     wrappers, in configuration order. Shared by every surface that
    ///     lists configured instances (the Devices page, the pickers).
    /// </summary>
    public static List<TrackingDevice> ConfiguredWrappers()
    {
        var records = AppData.Settings.ActiveProfile is not null
            ? AppData.Settings.GetActiveDevices()
            : AppData.Settings.ConfiguredDevices;

        return records
            .Select(record => AppPlugins.GetDeviceByKeyOrGuid(record.DeviceKey))
            .Where(device => device is not null)
            .DistinctBy(device => device.DeviceKey)
            .ToList();
    }

    private static string MakeUnique(string name, HashSet<string> used)
    {
        if (used.Add(name)) return name;

        // Windows Explorer-style: "Name", "Name (1)", "Name (2)", ...
        for (var i = 1; ; i++)
        {
            var candidate = $"{name} ({i})";
            if (used.Add(candidate)) return candidate;
        }
    }
}
