using System.Collections.ObjectModel;

namespace Amethyst.Installer.ViewModels;

/// <summary>
///     Step 4 of the guided setup: a read-only summary of the profile name,
///     all added tracking devices, and the selected service endpoint.
///     Its Next is the shell's Finish, which persists all selected devices
///     and activates the profile via <see cref="Models.TrackingProfileManager" />.
/// </summary>
public sealed partial class GuidedSetupReviewStepViewModel : GuidedSetupStepViewModel
{
    private readonly GuidedSetupViewModel _owner;

    public GuidedSetupReviewStepViewModel(GuidedSetupViewModel owner)
        : base(GuidedSetupStepKind.Review, "/GuidedSetup/Steps/Review") => _owner = owner;

    public override bool CanProceed => true;

    /// <summary> The profile name being configured </summary>
    public string ProfileName => _owner.EffectiveProfileName;

    /// <summary> All added tracking devices </summary>
    public ObservableCollection<GuidedSetupSelectedDevice> SelectedDevices => _owner.DeviceStep.SelectedDevices;

    /// <summary> Compact summary of the primary / added devices </summary>
    public string DeviceName => SelectedDevices.Count switch
    {
        0 => string.Empty,
        1 => SelectedDevices[0].Breadcrumb,
        _ => string.Join(", ", SelectedDevices.Select(d => d.DisplayName))
    };

    /// <summary> Publisher of the primary device plugin </summary>
    public string DevicePublisher => SelectedDevices.FirstOrDefault()?.Publisher ?? string.Empty;

    public bool HasDevicePublisher => !string.IsNullOrEmpty(DevicePublisher);

    /// <summary> The selected service endpoint's display name </summary>
    public string ServiceName => _owner.ServiceStep.SelectedService?.Name ?? string.Empty;

    /// <summary> Description of the selected service plugin (falls back to publisher if unavailable) </summary>
    public string ServiceDescription => _owner.ServiceStep.SelectedService?.Description ?? string.Empty;

    public bool HasServiceDescription => !string.IsNullOrEmpty(ServiceDescription);

    /// <summary> Publisher of the selected service plugin </summary>
    public string ServicePublisher => _owner.ServiceStep.SelectedService?.Publisher ?? string.Empty;

    public bool HasServicePublisher => !string.IsNullOrEmpty(ServicePublisher);

    /// <summary> Warning shown under the selected service, if it has one </summary>
    public string ServiceWarning => _owner.ServiceStep.SelectedService is { InfoDialog.WarningKey: { } key } selected
        ? selected.Plugin.ResolveString(key)
        : string.Empty;

    public bool HasServiceWarning => !string.IsNullOrEmpty(ServiceWarning);

    public override Task OnEnterAsync(CancellationToken ct = default)
    {
        ErrorText = string.Empty;
        OnPropertyChanged(nameof(ProfileName));
        OnPropertyChanged(nameof(SelectedDevices));
        OnPropertyChanged(nameof(DeviceName));
        OnPropertyChanged(nameof(DevicePublisher));
        OnPropertyChanged(nameof(HasDevicePublisher));
        OnPropertyChanged(nameof(ServiceName));
        OnPropertyChanged(nameof(ServiceDescription));
        OnPropertyChanged(nameof(HasServiceDescription));
        OnPropertyChanged(nameof(ServicePublisher));
        OnPropertyChanged(nameof(HasServicePublisher));
        OnPropertyChanged(nameof(ServiceWarning));
        OnPropertyChanged(nameof(HasServiceWarning));
        return Task.CompletedTask;
    }
}
