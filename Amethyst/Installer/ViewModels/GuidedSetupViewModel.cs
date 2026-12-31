using System.ComponentModel;
using Amethyst.Classes;
using Amethyst.Models;
using Amethyst.Services.Relay;
using Amethyst.Utils;
using Amethyst.ViewModels;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Amethyst.Installer.ViewModels;

/// <summary> Which step of the 4-step guided setup shell is shown </summary>
public enum GuidedSetupStepKind
{
    Profile,
    Device,
    Service,
    Review
}

/// <summary>
///     Inputs of the guided setup shell: the scanned device / service setup
///     plugins of the first-time (or re-run) flow, and the currently selected
///     plugins to preselect when the setup is re-opened.
/// </summary>
public sealed class GuidedSetupOptions
{
    /// <summary> Scanned device setup plugins (ITrackingDevice) </summary>
    public required IReadOnlyList<SetupPlugin> DevicePlugins { get; init; }

    /// <summary> Scanned service setup plugins (IServiceEndpoint) </summary>
    public required IReadOnlyList<SetupPlugin> ServicePlugins { get; init; }

    /// <summary> Current base device plugin GUID, preselected on re-run </summary>
    public string InitialDevicePluginId { get; init; } = "";

    /// <summary> Current service endpoint plugin GUID, preselected on re-run </summary>
    public string InitialServicePluginId { get; init; } = "";

    /// <summary> Name of the profile being configured (defaults to "Default") </summary>
    public string InitialProfileName { get; init; } = "Default";

    /// <summary> True when launched via "New profile" to create a new named profile </summary>
    public bool IsNewProfile { get; init; }
}

/// <summary> What the guided setup chose, raised with <see cref="GuidedSetupViewModel.SetupCompleted" /> </summary>
public sealed record GuidedSetupResult(
    string DevicePluginId,
    string ServicePluginId,
    string DeviceFamilyId,
    string VariantId,
    string ProfileName = "Default",
    bool IsNewProfile = false,
    IReadOnlyList<string> DevicePluginIds = null,
    bool IsRelaySender = false);

/// <summary>
///     One navigable step of the guided setup shell. Steps live for the whole
///     flow: navigating back and forth never resets a step's state, which is
///     how completed steps are preserved.
/// </summary>
public abstract partial class GuidedSetupStepViewModel : ObservableObject
{
    protected GuidedSetupStepViewModel(GuidedSetupStepKind kind, string titleKey)
    {
        Kind = kind;
        TitleKey = titleKey;
    }

    public GuidedSetupStepKind Kind { get; }

    public string TitleKey { get; }

    /// <summary> 1-based position of this step in the shell </summary>
    public int StepNumber { get; internal set; }

    /// <summary> Step title, resolved from the localized key </summary>
    public string Title => Translator.Get.String(TitleKey);

    /// <summary> Whether this step is the one currently shown </summary>
    [ObservableProperty]
    public partial bool IsCurrent { get; set; }

    /// <summary> Whether the user has already passed this step </summary>
    [ObservableProperty]
    public partial bool IsCompleted { get; set; }

    /// <summary> Set while the shell runs this step's proceed work </summary>
    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    /// <summary> Recoverable error text; empty while the step is healthy </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string ErrorText { get; set; } = "";

    public bool HasError => !string.IsNullOrEmpty(ErrorText);

    /// <summary> Whether the user may press Next on this step </summary>
    public abstract bool CanProceed { get; }

    /// <summary> Called whenever the step becomes the current one </summary>
    public virtual Task OnEnterAsync(CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    ///     Called when the user presses Next: validate or persist. Return false
    ///     to stay on this step; set <see cref="ErrorText" /> for a recoverable
    ///     error state.
    /// </summary>
    public virtual Task<bool> OnProceedAsync(CancellationToken ct = default) => Task.FromResult(true);

    public virtual void RefreshLocalization() => OnPropertyChanged(string.Empty);
}

/// <summary>
///     The 4-step guided setup shell:
///     Step 1 (Profile Name) -> Step 2 (Tracking Devices via modal
///     <see cref="DeviceConfiguratorViewModel" /> in SimplifiedMode) ->
///     Step 3 (Tracking Service) -> Step 4 (Review &amp; Finish).
///     Steps keep their state across Back / Next navigation.
/// </summary>
public sealed partial class GuidedSetupViewModel : ObservableObject
{
    private readonly CancellationTokenSource _cts = new();

    public GuidedSetupViewModel(GuidedSetupOptions options)
    {
        IsNewProfile = options.IsNewProfile;
        ProfileName = string.IsNullOrWhiteSpace(options.InitialProfileName)
            ? Translator.Get.String("/Profiles/Default")
            : options.InitialProfileName.Trim();

        ProfileStep = new GuidedSetupProfileStepViewModel(this);
        DeviceStep = new GuidedSetupDeviceStepViewModel(
            options.DevicePlugins, options.InitialDevicePluginId);
        ServiceStep = new GuidedSetupServiceStepViewModel(
            options.ServicePlugins, options.InitialServicePluginId);
        ReviewStep = new GuidedSetupReviewStepViewModel(this);

        Steps = IsNewProfile
            ? [ProfileStep, DeviceStep, ServiceStep, ReviewStep]
            : [DeviceStep, ServiceStep];

        for (var i = 0; i < Steps.Count; i++)
        {
            Steps[i].PropertyChanged += StepOnPropertyChanged;
            Steps[i].IsCurrent = i == CurrentStepIndex;
            Steps[i].StepNumber = i + 1;
        }

        ServiceStep.SetupCommitted += (_, _) =>
        {
            if (!ReferenceEquals(CurrentStep, ServiceStep)) return;

            ServiceStep.IsCompleted = true;
            if (IsLastStep)
            {
                // First-time / re-run setup: go straight to Finish -> EndingSplash ("Have fun!")
                if (Result is null)
                    _ = FinishAsync();
            }
            else
            {
                // New profile setup: advance to Review step
                CurrentStepIndex++;
                _ = CurrentStep.OnEnterAsync(_cts.Token);
            }

            OnPropertyChanged(nameof(CanGoBack));
            OnPropertyChanged(nameof(ShowCancelButton));
        };
    }

    public IReadOnlyList<GuidedSetupStepViewModel> Steps { get; }

    public GuidedSetupProfileStepViewModel ProfileStep { get; }

    public GuidedSetupDeviceStepViewModel DeviceStep { get; }

    public GuidedSetupServiceStepViewModel ServiceStep { get; }

    public GuidedSetupReviewStepViewModel ReviewStep { get; }

    /// <summary> True when launched to create a new profile rather than first-time/re-run setup </summary>
    public bool IsNewProfile { get; }

    /// <summary> Editable name of the profile being configured </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveProfileName), nameof(HeaderProfileName), nameof(HeaderSubtitle), nameof(StepProgressSubtitle))]
    public partial string ProfileName { get; set; } = "Default";

    /// <summary> Resolved non-empty profile name used on completion </summary>
    public string EffectiveProfileName => !IsNewProfile || string.IsNullOrWhiteSpace(ProfileName)
        ? Translator.Get.String("/Profiles/Default")
        : ProfileName.Trim();

    /// <summary> Display label used in the setup header progress subtitle </summary>
    public string HeaderProfileName => !IsNewProfile
        ? Translator.Get.String("/GuidedSetup/DefaultProfileLabel")
        : EffectiveProfileName;

    /// <summary> Subtitle shown in the setup header indicating which profile is being configured </summary>
    public string HeaderSubtitle => Translator.Get.String("/GuidedSetup/ProfileSubtitle")
        .Format(EffectiveProfileName);

    /// <summary> Clean progress subtitle: "Step X of Y · &lt;Profile&gt;" </summary>
    public string StepProgressSubtitle => Translator.Get.String("/GuidedSetup/StepProgressSubtitle")
        .Format(CurrentStepIndex + 1, Steps.Count, HeaderProfileName);

    /// <summary> Normalized 0..1 progress bar value for the 4-step flow </summary>
    public double ProgressValue => Steps.Count == 0 ? 0.0 : (double)(CurrentStepIndex + 1) / Steps.Count;

    public GuidedSetupStepViewModel CurrentStep => Steps[CurrentStepIndex];

    /// <summary> Current step title for the top bar </summary>
    public string StepTitle => CurrentStep.Title;

    public bool IsFirstStep => CurrentStepIndex == 0;

    public bool IsLastStep => CurrentStepIndex == Steps.Count - 1;

    /// <summary> Cancel is shown in the bottom-left slot on Step 1 and on the new-profile Review step </summary>
    public bool ShowCancelButton => IsFirstStep || (IsLastStep && IsNewProfile);

    /// <summary> Subtle bottom-center shortcut on first-time / re-run Device step to configure this PC as a Relay sender </summary>
    public bool ShowRelaySenderShortcut => !IsNewProfile && CurrentStep is GuidedSetupDeviceStepViewModel;

    /// <summary> Label of the forward button: Next, or Finish on the last step </summary>
    public string NextButtonText => Translator.Get.String(
        IsLastStep ? "/GuidedSetup/Buttons/Finish" : "/GuidedSetup/Buttons/Next");

    public bool HasError => CurrentStep.HasError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(CurrentStep), nameof(StepTitle), nameof(StepProgressSubtitle), nameof(ProgressValue),
        nameof(IsFirstStep), nameof(IsLastStep), nameof(ShowCancelButton), nameof(ShowRelaySenderShortcut),
        nameof(CanGoBack), nameof(CanGoNext), nameof(NextButtonText), nameof(HasError))]
    public partial int CurrentStepIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack), nameof(CanGoNext))]
    public partial bool IsBusy { get; set; }

    /// <summary> Back is available past Step 1, never while busy or on the final Review step </summary>
    public bool CanGoBack =>
        CurrentStepIndex > 0 &&
        !IsBusy &&
        !CurrentStep.IsBusy &&
        !(IsLastStep && IsNewProfile);

    /// <summary> Next needs a complete, healthy current step </summary>
    public bool CanGoNext => !IsBusy && !CurrentStep.IsBusy && CurrentStep.CanProceed;

    /// <summary> Raised after Finish persisted the selections and profile </summary>
    public event EventHandler<GuidedSetupResult> SetupCompleted;

    /// <summary> Raised when the user cancels the setup flow </summary>
    public event EventHandler CancelRequested;

    /// <summary> The primary confirmed device selection, null until a device is added </summary>
    public DeviceConfiguratorResult ConfirmedDeviceSelection => DeviceStep.ConfirmedSelection;

    /// <summary> Plugin GUID of the primary confirmed device ('' until added) </summary>
    public string ConfirmedDevicePluginId => DeviceStep.ConfirmedPluginId;

    /// <summary> Plugin GUID of the selected service ('' until selected) </summary>
    public string ConfirmedServicePluginId => ServiceStep.SelectedService?.PluginId ?? "";

    /// <summary> Final result produced on Finish (null until completed) </summary>
    public GuidedSetupResult Result { get; private set; }

    /// <summary>
    ///     Move forward: run the current step's proceed work, then advance.
    ///     On the review step this finishes the whole flow.
    /// </summary>
    [RelayCommand]
    public async Task NextAsync()
    {
        if (!CanGoNext) return;

        var step = CurrentStep;
        IsBusy = true;
        step.IsBusy = true;
        try
        {
            if (!await step.OnProceedAsync(_cts.Token)) return;

            if (IsLastStep)
            {
                if (Result is null)
                    await FinishAsync();
                return;
            }

            if (ReferenceEquals(CurrentStep, step))
            {
                step.IsCompleted = true;
                CurrentStepIndex++;
                await CurrentStep.OnEnterAsync(_cts.Token);
            }
        }
        finally
        {
            IsBusy = false;
            step.IsBusy = false;
        }
    }

    /// <summary>
    ///     Move back. Steps keep their state and completed flags: this only
    ///     moves the cursor so every added device and choice survives navigation.
    /// </summary>
    [RelayCommand]
    public void GoBack()
    {
        if (!CanGoBack) return;
        CurrentStepIndex--;
    }

    /// <summary> Cancel the flow: the host decides what that means </summary>
    [RelayCommand]
    public void Cancel()
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        CancelRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    ///     Configure this PC as a Tracking Relay sender using the selected local
    ///     tracking devices, skipping the VR service step and completing setup.
    /// </summary>
    [RelayCommand]
    public async Task UseAsRelaySenderAsync()
    {
        if (IsBusy || Result is not null) return;

        var localDevices = DeviceStep.SelectedDevices
            .Where(d => !string.Equals(d.PluginId, RelayReceiverProvider.PluginGuid, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (localDevices.Count == 0)
        {
            DeviceStep.ErrorText = Translator.Get.String("/GuidedSetup/RelaySender/NeedDevice");
            return;
        }

        DeviceStep.ErrorText = string.Empty;
        IsBusy = true;
        DeviceStep.IsBusy = true;
        try
        {
            if (!await DeviceStep.OnProceedAsync(_cts.Token))
                return;

            var settings = AppData.Settings;
            var selectedDeviceKeys = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var device in localDevices)
            {
                var existingRecord = settings.ConfiguredDevices.FirstOrDefault(r =>
                    string.Equals(r.PluginId, device.PluginId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(r.Serial, device.InstanceId, StringComparison.OrdinalIgnoreCase));

                if (existingRecord is null)
                {
                    var customName = string.Equals(
                        device.DisplayName, device.Selection.Family.FamilyName, StringComparison.Ordinal)
                        ? null
                        : device.DisplayName;

                    existingRecord = new ConfiguredDeviceRecord
                    {
                        PluginId = device.PluginId,
                        Serial = device.InstanceId,
                        CustomDisplayName = customName
                    };
                    settings.ConfiguredDevices.Add(existingRecord);
                }

                selectedDeviceKeys.Add(existingRecord.DeviceKey);
            }

            TrackingProfileManager.EnsureBuiltInProfiles();
            var relayProfile = TrackingProfileManager.GetProfile(TrackingProfileManager.RelaySenderProfileId);
            if (relayProfile is not null)
                relayProfile.ActiveDeviceKeys = [.. selectedDeviceKeys];

            var primaryDevice = localDevices[0];
            DefaultSettings.TrackingDevice = primaryDevice.PluginId;
            DefaultSettings.SetupFinished = true;
            DefaultSettings.PendingSetupProfileName = null;
            DefaultSettings.PendingSetupIsNewProfile = false;

            settings.ActiveProfileId = TrackingProfileManager.RelaySenderProfileId;
            settings.SaveSettings();

            var result = new GuidedSetupResult(
                primaryDevice.PluginId,
                string.Empty,
                primaryDevice.DeviceFamilyId,
                primaryDevice.VariantId,
                relayProfile?.DisplayName ?? "Tracking Relay",
                IsNewProfile: false,
                DevicePluginIds: localDevices.Select(d => d.PluginId).ToList(),
                IsRelaySender: true);

            Result = result;
            SetupCompleted?.Invoke(this, result);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Could not configure Tracking Relay sender profile: {ex.Message}");
            DeviceStep.ErrorText = ex.Message;
        }
        finally
        {
            IsBusy = false;
            DeviceStep.IsBusy = false;
        }
    }

    /// <summary>
    ///     Persist all selected devices, service choice, and profile via
    ///     <see cref="TrackingProfileManager" /> without deleting existing
    ///     calibrations or unrelated settings.
    /// </summary>
    /// <summary>
    ///     Re-notify all localized computed properties after a runtime language change.
    /// </summary>
    public void RefreshLocalization()
    {
        OnPropertyChanged(string.Empty);
        foreach (var step in Steps)
            step.RefreshLocalization();

        foreach (var service in ServiceStep.Services)
            service.RefreshLocalization();
    }

    private async Task FinishAsync()
    {
        if (Result is not null) return;
        ReviewStep.ErrorText = string.Empty;

        var effectiveProfileName = EffectiveProfileName;
        var allDeviceIds = DeviceStep.SelectedDevices.Select(d => d.PluginId).ToList();

        var result = new GuidedSetupResult(
            ConfirmedDevicePluginId,
            ConfirmedServicePluginId,
            ConfirmedDeviceSelection?.DeviceFamilyId ?? "",
            ConfirmedDeviceSelection?.VariantId ?? "",
            effectiveProfileName,
            IsNewProfile,
            allDeviceIds);

        try
        {
            DefaultSettings.TrackingDevice = result.DevicePluginId;
            DefaultSettings.ServiceEndpoint = result.ServicePluginId;
            DefaultSettings.SetupFinished = true;
            DefaultSettings.PendingSetupProfileName = null;
            DefaultSettings.PendingSetupIsNewProfile = false;

            PersistProfileAndDevices(effectiveProfileName, DeviceStep.SelectedDevices, result.ServicePluginId);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Could not persist guided setup profile '{effectiveProfileName}': {ex.Message}");
            ReviewStep.ErrorText = ex.Message;
            return;
        }

        Result = result;
        await Task.CompletedTask;
        SetupCompleted?.Invoke(this, result);
    }

    private void PersistProfileAndDevices(
        string profileName,
        IReadOnlyList<GuidedSetupSelectedDevice> selectedDevices,
        string servicePluginId)
    {
        var settings = AppData.Settings;
        var defaultLabel = Translator.Get.String("/Profiles/Default");
        var isDefaultName = string.Equals(profileName, defaultLabel, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(profileName, "Default", StringComparison.OrdinalIgnoreCase);

        // Ensure every selected device instance has a persisted ConfiguredDeviceRecord
        // without clobbering existing records or calibrations.
        var selectedDeviceKeys = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in selectedDevices)
        {
            // If the plugin is already loaded in AppPlugins (e.g. re-running setup in-app),
            // prefer the real device Serial over the placeholder InstanceId == PluginId.
            var effectiveSerial = device.InstanceId;
            if (string.Equals(effectiveSerial, device.PluginId, StringComparison.OrdinalIgnoreCase))
            {
                var loaded = AppPlugins.TrackingDevicesList.Values
                    .FirstOrDefault(d => string.Equals(d.Guid, device.PluginId, StringComparison.OrdinalIgnoreCase));
                if (loaded is not null && !string.IsNullOrEmpty(loaded.Serial))
                    effectiveSerial = loaded.Serial;
            }

            var existingRecord = settings.ConfiguredDevices.FirstOrDefault(r =>
                string.Equals(r.PluginId, device.PluginId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.Serial, effectiveSerial, StringComparison.OrdinalIgnoreCase));

            if (existingRecord is null)
            {
                var customName = string.Equals(
                    device.DisplayName, device.Selection.Family.FamilyName, StringComparison.Ordinal)
                    ? null
                    : device.DisplayName;

                existingRecord = new ConfiguredDeviceRecord
                {
                    PluginId = device.PluginId,
                    Serial = effectiveSerial,
                    CustomDisplayName = customName
                };
                settings.ConfiguredDevices.Add(existingRecord);
            }

            selectedDeviceKeys.Add(existingRecord.DeviceKey);
        }

        if (!string.IsNullOrEmpty(servicePluginId))
            settings.ServiceEndpointPluginId = servicePluginId;

        // Ensure the default profile exists before creating or switching
        if (TrackingProfileManager.GetProfile(TrackingProfileManager.DefaultProfileId) is null)
        {
            TrackingProfileManager.CreateProfileFromCurrent(
                defaultLabel, TrackingProfileManager.DefaultProfileId);
        }

        TrackingProfile targetProfile;
        if (IsNewProfile || !isDefaultName)
        {
            var existing = settings.Profiles.FirstOrDefault(p =>
                !string.Equals(p.Id, TrackingProfileManager.DefaultProfileId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.DisplayName, profileName, StringComparison.OrdinalIgnoreCase));

            if (existing is not null && !IsNewProfile)
            {
                targetProfile = existing;
            }
            else
            {
                targetProfile = TrackingProfileManager.CreateProfileFromCurrent(profileName);
            }

            if (IsNewProfile)
            {
                targetProfile.ActiveDeviceKeys = [.. selectedDeviceKeys];
            }
            else
            {
                foreach (var key in selectedDeviceKeys)
                    targetProfile.ActiveDeviceKeys.Add(key);
            }

            TrackingProfileManager.SwitchProfile(targetProfile.Id);
        }
        else
        {
            targetProfile = TrackingProfileManager.GetProfile(TrackingProfileManager.DefaultProfileId);
            if (targetProfile is not null)
            {
                foreach (var key in selectedDeviceKeys)
                    targetProfile.ActiveDeviceKeys.Add(key);
            }

            settings.ActiveProfileId = TrackingProfileManager.DefaultProfileId;
            settings.SaveSettings();
        }
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);

        if (e.PropertyName != nameof(CurrentStepIndex)) return;
        for (var i = 0; i < Steps.Count; i++)
            Steps[i].IsCurrent = i == CurrentStepIndex;
    }

    private void StepOnPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(GuidedSetupStepViewModel.CanProceed)
            or nameof(GuidedSetupStepViewModel.IsBusy)
            or nameof(GuidedSetupStepViewModel.ErrorText))) return;

        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(HasError));
    }
}
