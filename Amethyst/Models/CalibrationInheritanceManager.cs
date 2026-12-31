
using Amethyst.Classes;

namespace Amethyst.Models;

/// <summary>
///     Cross-variant calibration carry-over. When a device's
///     Calibrations entry does not exist, the transform is inherited from an existing
///     entry of the same device family — preferring an exact hardware-serial match —
///     and marked InheritedFromVariantId until the user calibrates this variant
///     explicitly.
/// </summary>
public static class CalibrationInheritanceManager
{
    /// <param name="SourceDeviceKey"> The key the transform was copied from </param>
    /// <param name="SourceVariantId">
    ///     The variant the transform was inherited from; the source device key when
    ///     the variant is unknown, so the record stays visibly inherited
    /// </param>
    /// <param name="InheritedRecord"> The new calibration record created for the target </param>
    public sealed record InheritanceResult(
        string SourceDeviceKey,
        string SourceVariantId,
        CalibrationRecord InheritedRecord);

    /// <summary>
    ///     Add an inherited calibration for the target device, if it has none and a
    ///     same-family source exists. Never overwrites an existing entry and never
    ///     mutates the source record.
    /// </summary>
    /// <param name="settings"> The settings document providing the Calibrations store </param>
    /// <param name="targetDeviceKey"> The device needing a calibration ("PluginId::Serial") </param>
    /// <param name="targetDeviceFamilyId"> The target's DeviceFamilyId, e.g. "k2vr.kinect360" </param>
    /// <param name="targetHardwareSerial"> The target's physical (USB) serial, if known </param>
    /// <param name="knownDevices">
    ///     Registered devices, used to resolve the source variant for the
    ///     InheritedFromVariantId marker; optional
    /// </param>
    public static InheritanceResult TryInheritCalibration(
        AppSettings settings,
        string targetDeviceKey,
        string targetDeviceFamilyId,
        string targetHardwareSerial,
        IReadOnlyDictionary<string, LifecycleDeviceInfo> knownDevices = null)
    {
        if (string.IsNullOrEmpty(targetDeviceKey) ||
            string.IsNullOrEmpty(targetDeviceFamilyId) ||
            settings.Calibrations.ContainsKey(targetDeviceKey))
            return null;

        // Search rules:
        // 1) Same family AND matching non-null hardware serial (the same physical unit)
        // 2) Fallback: first entry with a matching family
        var match = FindSource(settings, targetDeviceFamilyId, targetHardwareSerial);
        if (match is null) return null;

        // The variant the transform was inherited from: the source device's variant
        // when it is (or was) registered, else the source device key as a visible marker
        var sourceVariantId = knownDevices is not null &&
                              knownDevices.TryGetValue(match.Value.Key, out var sourceInfo)
            ? sourceInfo.VariantId ?? match.Value.Key
            : match.Value.Key;

        // Copy the transform; mark as inherited until explicitly recalibrated
        var source = match.Value.Value;
        var inherited = new CalibrationRecord
        {
            Translation = source.Translation,
            Rotation = source.Rotation,
            Origin = source.Origin,
            DeviceFamilyId = targetDeviceFamilyId,
            HardwareSerial = targetHardwareSerial,
            InheritedFromVariantId = sourceVariantId,
            LastCalibratedUtc = source.LastCalibratedUtc
        };

        settings.Calibrations[targetDeviceKey] = inherited;
        return new InheritanceResult(match.Value.Key, sourceVariantId, inherited);
    }

    /// <summary>
    ///     Explicit calibration completion: clears the InheritedFromVariantId marker
    ///     and stamps the completion time.
    /// </summary>
    public static void MarkExplicitlyCalibrated(AppSettings settings, string deviceKey)
    {
        if (!settings.Calibrations.TryGetValue(deviceKey, out var record)) return;

        record.InheritedFromVariantId = null;
        record.LastCalibratedUtc = DateTimeOffset.UtcNow;
    }

    private static KeyValuePair<string, CalibrationRecord>? FindSource(
        AppSettings settings, string targetFamilyId, string targetHardwareSerial)
    {
        KeyValuePair<string, CalibrationRecord>? exact = null, family = null;

        foreach (var pair in settings.Calibrations)
        {
            if (!string.Equals(pair.Value.DeviceFamilyId, targetFamilyId,
                    StringComparison.OrdinalIgnoreCase)) continue;

            // Family fallback: the first matching entry
            family ??= pair;

            // Exact rule: the same non-null physical serial
            if (!string.IsNullOrEmpty(targetHardwareSerial) &&
                string.Equals(pair.Value.HardwareSerial, targetHardwareSerial,
                    StringComparison.OrdinalIgnoreCase))
                exact = pair;
        }

        return exact ?? family;
    }
}
