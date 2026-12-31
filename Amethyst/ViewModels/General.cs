using Amethyst.Classes;
using Amethyst.Models;
using Amethyst.Services.Relay;
using Amethyst.Utils;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrackingDevice = Amethyst.Models.TrackingDevice;

namespace Amethyst.ViewModels;

/// <summary>
///     One entry of the skeleton preview device selector. Fused entries are
///     marked to render distinctly (an icon) in the dropdown.
/// </summary>
public sealed record CalibrationDeviceItem(
    TrackingDevice Device,
    string DisplayName,
    bool StatusOk,
    bool StatusError);

public sealed record SkeletonPreviewDevice(string Key, string DisplayName, bool IsFused = false);

public partial class GeneralViewModel : ObservableObject
{
    #region Static Properties

    public static AppSettings Settings => AppData.Settings;
    public static bool DeviceSupportsCamera => AppPlugins.CameraDevice.IsCameraSupported;
    public static List<TrackingDevice> TrackingDevices => AppPlugins.TrackingDevicesList.Values.ToList();
    public static bool AllowCalibration => Interfacing.AppTrackersInitialized && ServiceStatusOk && ServiceNotRelay;
    public static bool ServiceStatusError => AppPlugins.CurrentServiceEndpoint.StatusError;
    public static bool ServiceStatusOk => AppPlugins.CurrentServiceEndpoint.StatusOk;
    public static bool ServiceNotRelay => !Interfacing.IsRelaySenderMode;
    public static bool ServiceIsRelay => Interfacing.IsRelaySenderMode;
    public static GridLength TrackingControlsGridHeight => ServiceIsRelay ? new GridLength(1, GridUnitType.Star) : new GridLength(170);
    public static GridLength DeviceControlsGridHeight => ServiceIsRelay ? GridLength.Auto : new GridLength(1, GridUnitType.Star);

    public static IEnumerable<TrackingDevice> SelectedDevices => AppPlugins.ActiveDevices();

    public static IEnumerable<TrackingDevice> ForwardedDevices =>
        AppPlugins.ActiveDevices().Where(d => d.Device is not RelayRemoteDevice);

    /// <summary> Active devices with Explorer-unique display names for the calibration device picker </summary>
    public static IReadOnlyList<CalibrationDeviceItem> CalibrationDevices
    {
        get
        {
            var devices = AppPlugins.ActiveDevices().ToList();
            var names = DeviceNaming.BuildUniqueNames(devices);
            return devices.Select(d => new CalibrationDeviceItem(
                d,
                DeviceNaming.DisplayNameOf(d, names),
                d.StatusOk,
                d.StatusError)).ToList();
        }
    }

    #endregion

    #region Events

    public EventHandler<bool> OnOffsetsClosing;

    #endregion

    #region Auto-Properties

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AllowAutoCalibration))]
    [NotifyPropertyChangedFor(nameof(IsSkeletonPreviewEnabled))]
    [NotifyPropertyChangedFor(nameof(NoSkeletonText))]
    public partial bool IsCalibrating { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AllowAutoCalibration))]
    public partial bool CalibrationRotationOnly { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AllowAutoCalibration))]
    public partial bool AutoCalibrationStillPending { get; set; }

    #endregion

    #region Get-only Properties

    public bool AllowAutoCalibration => !IsCalibrating && !AutoCalibrationStillPending;

    #endregion

    #region Computed Properties

    public bool IsSkeletonPreviewEnabled
    {
        get => AppData.Settings.SkeletonPreviewEnabled || IsCalibrating;
        set
        {
            if (AppData.Settings.SkeletonPreviewEnabled == value) return;
            AppData.Settings.SkeletonPreviewEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SkeletonToggleButtonText));
        }
    }

    // ------------------------------------------------------------------
    // Skeleton preview device selection
    // ------------------------------------------------------------------

    /// <summary> Sentinel key of the fused-output preview </summary>
    public const string FusedOutputKey = "FUSED";

    // Survives view re-creation; null/empty = the base device
    private static string _previewDeviceKey = string.Empty;

    /// <summary> All active non-readonly devices, plus the fused output (omitted in Relay Sender mode) </summary>
    public static IReadOnlyList<SkeletonPreviewDevice> PreviewDevices
    {
        get
        {
            var names = DeviceNaming.BuildUniqueNames(DeviceNaming.ConfiguredWrappers());
            var devices = AppPlugins.ActiveDevices()
                .Where(device => !device.IsReadOnlySource &&
                                 (!Interfacing.IsRelaySenderMode || device.Device is not RelayRemoteDevice))
                .Select(device => new SkeletonPreviewDevice(
                    device.DeviceKey, DeviceNaming.DisplayNameOf(device, names)))
                .ToList();

            if (!Interfacing.IsRelaySenderMode)
            {
                devices.Add(new SkeletonPreviewDevice(FusedOutputKey,
                    Interfacing.LocalizedJsonString("/GeneralPage/Captions/Preview/FusedOutput"), true));
            }

            return devices;
        }
    }

    public SkeletonPreviewDevice SelectedPreviewDevice
    {
        get => PreviewDevices.FirstOrDefault(device => device.Key == _previewDeviceKey)
               ?? PreviewDevices.FirstOrDefault();
        set
        {
            if (value is null || value.Key == _previewDeviceKey) return;
            _previewDeviceKey = value.Key;
            OnPropertyChanged();
        }
    }

    /// <summary>
    ///     The preview device key the selector should currently show,
    ///     mirroring <see cref="SelectedPreviewDevice" /> without building
    ///     the device list: the stored key, the primary device when unset,
    ///     or the fused output when nothing is active. Cheap enough to poll
    ///     from the skeleton draw loop.
    /// </summary>
    public static string GetEffectivePreviewDeviceKey()
    {
        if (_previewDeviceKey is { Length: > 0 } &&
            (!Interfacing.IsRelaySenderMode || _previewDeviceKey != FusedOutputKey))
            return _previewDeviceKey;

        return AppPlugins.ActiveDevices()
            .Where(device => !device.IsReadOnlySource &&
                             (!Interfacing.IsRelaySenderMode || device.Device is not RelayRemoteDevice))
            .Select(device => device.DeviceKey)
            .FirstOrDefault() ?? (Interfacing.IsRelaySenderMode ? string.Empty : FusedOutputKey);
    }

    /// <summary>
    ///     Point the skeleton preview at a device (or the fused output) by
    ///     key, without needing a live view-model instance. Callers outside
    ///     this page (e.g. the diagnostics drawer) use this; the skeleton
    ///     draw loop picks the new source up on its next tick, and the
    ///     selector combo is synced by the same loop.
    /// </summary>
    public static void SetPreviewDeviceKey(string key)
    {
        _previewDeviceKey = string.IsNullOrEmpty(key) ? string.Empty : key;
        var previewConsumerKey = string.IsNullOrEmpty(_previewDeviceKey) || _previewDeviceKey == FusedOutputKey
            ? null
            : _previewDeviceKey;
        AppTrackingRuntime.App.SetSkeletonPreviewConsumer(previewConsumerKey);
    }

    /// <summary>
    ///     The wrapper whose joints the skeleton preview draws; null for the
    ///     fused output (tracker poses after the engine).
    /// </summary>
    public static TrackingDevice GetPreviewDevice()
    {
        if (_previewDeviceKey is not { Length: > 0 } or FusedOutputKey)
            return AppPlugins.PrimaryDevice;

        return AppPlugins.TrackingDevicesByKeys.TryGetValue(_previewDeviceKey, out var wrapper)
            ? wrapper
            : AppPlugins.PrimaryDevice;
    }

    public static bool IsFusedOutputPreview => _previewDeviceKey == FusedOutputKey;

    public bool CaptureModeAutomatic
    {
        get => AppData.Settings.PoseCaptureAutomatic;
        set
        {
            AppData.Settings.PoseCaptureAutomatic = value;
            AppData.Settings.SaveSettings();
            Refresh();
        }
    }

    public bool IsNavigationAllowed
    {
        set => Shared.Events.OnAllowNavigationChanged?.Invoke(null, value);
    }

    #endregion

    #region Commands

    [RelayCommand]
    public void Toggled()
    {
        AppData.Settings.SaveSettings();
        AppSounds.PlayAppSound(AppData.Settings.SkeletonPreviewEnabled ? AppSounds.AppSoundType.ToggleOn : AppSounds.AppSoundType.ToggleOff);
        OnPropertyChanged(propertyName: null);
    }

    [RelayCommand]
    public void ForceToggled()
    {
        AppData.Settings.SaveSettings();
        AppSounds.PlayAppSound(AppData.Settings.ForceSkeletonPreview ? AppSounds.AppSoundType.ToggleOn : AppSounds.AppSoundType.ToggleOff);
        OnPropertyChanged(propertyName: null);
    }

    [RelayCommand]
    public void ToggledSilent()
    {
        AppData.Settings.SaveSettings();
    }

    [RelayCommand]
    public void Refresh()
    {
        OnPropertyChanged(propertyName: null);
    }

    [RelayCommand]
    public void DisableNavigation()
    {
        IsNavigationAllowed = false;
    }

    [RelayCommand]
    public void AllowNavigation()
    {
        IsNavigationAllowed = true;
    }

    #endregion

    #region Strings

    public string NoSkeletonText => Interfacing.LocalizedJsonString(
        IsCalibrating ? "/GeneralPage/Captions/Preview/NoSkeletonTextCalibrating" : "/GeneralPage/Captions/Preview/NoSkeletonText");

    public string SkeletonToggleButtonText => Interfacing.LocalizedJsonString(
        AppData.Settings.SkeletonPreviewEnabled ? "/GeneralPage/Buttons/Skeleton/Hide" : "/GeneralPage/Buttons/Skeleton/Show");

    public string ServiceSettingsText => Interfacing.LocalizedJsonString(
        "/SettingsPage/Buttons/ServiceSettings").Format(AppPlugins.CurrentServiceEndpoint.Name);

    public string DeviceSettingsText => Interfacing.LocalizedJsonString(
        "/GeneralPage/Buttons/DeviceSettings").Format(AppPlugins.PrimaryDevice.Name);

    public string AutoStartTipText => Interfacing.LocalizedJsonString(
        "/NUX/Tip2/Content").Format(AppPlugins.CurrentServiceEndpoint.Name);

    public string ServiceStatusLabel => Interfacing.LocalizedJsonString(
        "/GeneralPage/Captions/DriverStatus/Label").Format(AppPlugins.CurrentServiceEndpoint.Name);

    public static string[] ServiceStatusText
    {
        get
        {
            var message = StringUtils.SplitStatusString(AppPlugins.CurrentServiceEndpoint.ServiceStatusString);
            return message is null || message.Length < 3 ?
                ["The status message was broken!", "E_FIX_YOUR_SHIT", "AAAAA"] :
                message; // If everything is all right this time
        }
    }

    #endregion
}
