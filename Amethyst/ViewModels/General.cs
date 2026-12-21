using Amethyst.Classes;
using Amethyst.Utils;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrackingDevice = Amethyst.Models.TrackingDevice;

namespace Amethyst.ViewModels;

public partial class GeneralViewModel : ObservableObject
{
    #region Static Properties

    public static AppSettings Settings => AppData.Settings;
    public static bool DeviceSupportsCamera => AppPlugins.BaseTrackingDevice.IsCameraSupported;
    public static List<TrackingDevice> TrackingDevices => AppPlugins.TrackingDevicesList.Values.ToList();
    public static bool AllowCalibration => Interfacing.AppTrackersInitialized && ServiceStatusOk && ServiceNotRelay;
    public static bool ServiceStatusError => AppPlugins.CurrentServiceEndpoint.StatusError;
    public static bool ServiceStatusOk => AppPlugins.CurrentServiceEndpoint.StatusOk;
    public static bool ServiceNotRelay => AppPlugins.CurrentServiceEndpoint.Guid is not "K2VRTEAM-AME2-APII-DVCE-TRACKINGRELAY";
    public static bool ServiceIsRelay => AppPlugins.CurrentServiceEndpoint.Guid is "K2VRTEAM-AME2-APII-DVCE-TRACKINGRELAY";
    public static GridLength TrackingControlsGridHeight => ServiceIsRelay ? new GridLength(1, GridUnitType.Star) : new GridLength(170);
    public static GridLength DeviceControlsGridHeight => ServiceIsRelay ? GridLength.Auto : new GridLength(1, GridUnitType.Star);

    public static IEnumerable<TrackingDevice> SelectedDevices => new List<TrackingDevice>().Append(AppPlugins.BaseTrackingDevice)
        .Concat(AppData.Settings.OverrideDevicesGuidMap.Select(overrideGuid => AppPlugins.GetDevice(overrideGuid).Device))
        .Where(x => x is not null);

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
        "/GeneralPage/Buttons/DeviceSettings").Format(AppPlugins.BaseTrackingDevice.Name);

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
