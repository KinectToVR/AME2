using System.Collections.ObjectModel;
using Amethyst.Classes;
using Amethyst.Models;
using Amethyst.Utils;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Amethyst.ViewModels;

/// <summary> One profile item of the profiles manager </summary>
public sealed partial class ProfileCardViewModel : ObservableObject
{
    public ProfileCardViewModel(TrackingProfile profile, bool isActive)
    {
        Profile = profile;
        Id = profile.Id;
        DisplayName = ResolveDisplayName();
        IsActive = isActive;
    }

    public TrackingProfile Profile { get; }

    public string Id { get; }

    public string DisplayName { get; private set; }

    /// <summary> The default profile can't be deleted or renamed </summary>
    public bool IsDefault => Id == TrackingProfileManager.DefaultProfileId;

    /// <summary> Built-in Tracking Relay sender profile </summary>
    public bool IsRelaySender => Profile.IsRelaySender;

    public bool IsEditable => !IsDefault && !IsRelaySender;

    public bool CanDelete => !IsDefault && !IsRelaySender;

    public bool IsReadOnlyTitle => IsDefault || IsRelaySender;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSwitch), nameof(ActionButtonText))]
    public partial bool IsActive { get; set; }

    public bool CanSwitch => !IsActive;

    public string ActionButtonText => Translator.Get.String(
        IsActive ? "/Profiles/Active" : "/Profiles/Switch");

    public int DeviceCount => Profile.ActiveDeviceKeys.Count;

    public int TrackerCount => Profile.EnabledTrackerSerials.Count;

    public int FusionCount => Profile.EnabledDeviceFusionIds.Count;

    public int HandoffRuleCount => Profile.EnabledHandoffTargetKeys.Count;

    /// <summary> Full summary of the captured element counts </summary>
    public string SummaryText => Translator.Get.String("/Profiles/Summary")
        .Format(DeviceCount.ToString(), TrackerCount.ToString(),
            FusionCount.ToString(), HandoffRuleCount.ToString());

    /// <summary> Compact secondary line shown under the name in the sidebar </summary>
    public string SidebarSubtitle => IsRelaySender
        ? TranslateOrFallback("/Relay/Profile/SidebarSubtitle", "Send local devices over LAN")
        : IsDefault
            ? Translator.Get.String("/Profiles/Default")
            : SummaryText;

    private string ResolveDisplayName()
    {
        if (IsDefault)
            return Translator.Get.String("/Profiles/Default");
        if (IsRelaySender)
            return TranslateOrFallback("/Relay/Title", "Tracking Relay");
        return Profile.DisplayName;
    }

    private static string TranslateOrFallback(string key, string fallback)
    {
        var value = Translator.Get.String(key);
        return string.IsNullOrEmpty(value) || string.Equals(value, key, StringComparison.Ordinal)
            ? fallback
            : value;
    }

    public void Refresh(bool isActive)
    {
        DisplayName = ResolveDisplayName();
        IsActive = isActive;
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(SidebarSubtitle));
        OnPropertyChanged(nameof(DeviceCount));
        OnPropertyChanged(nameof(TrackerCount));
        OnPropertyChanged(nameof(FusionCount));
        OnPropertyChanged(nameof(HandoffRuleCount));
        OnPropertyChanged(nameof(CanSwitch));
        OnPropertyChanged(nameof(ActionButtonText));
    }
}

/// <summary>
///     The profile management view model: browse profiles, rename custom
///     profiles inline, switch between profiles, delete them, duplicate the
///     current setup, or launch the guided setup for a new profile. Switching
///     never deletes stored calibrations; re-running the setup never wipes
///     the settings.
/// </summary>
public sealed partial class ProfilesViewModel : ObservableObject
{
    public ProfilesViewModel()
    {
        Refresh();
    }

    public ObservableCollection<ProfileCardViewModel> Profiles { get; } = [];

    public ObservableCollection<ProfileCardViewModel> StandardProfiles { get; } = [];

    public ObservableCollection<ProfileCardViewModel> RelaySenderProfiles { get; } = [];

    /// <summary> Currently selected profile in the sidebar </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(IsSelectedStandard), nameof(IsSelectedRelaySender))]
    public partial ProfileCardViewModel SelectedProfile { get; set; }

    public bool HasSelection => SelectedProfile is not null;

    public bool IsSelectedStandard => SelectedProfile is { IsRelaySender: false };

    public bool IsSelectedRelaySender => SelectedProfile is { IsRelaySender: true };

    /// <summary> Inline-editable name of the selected non-default profile </summary>
    [ObservableProperty]
    public partial string EditableProfileName { get; set; } = "";

    /// <summary> Name for the profile captured from the current setup </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCreate))]
    public partial string NewProfileName { get; set; } = "";

    /// <summary> Recoverable error, e.g. an empty profile name </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string ErrorText { get; set; } = "";

    public bool HasError => !string.IsNullOrEmpty(ErrorText);

    public bool CanCreate => !string.IsNullOrWhiteSpace(NewProfileName);

    /// <summary> Raised after a profile was applied </summary>
    public event EventHandler<string> ProfileSwitched;

    /// <summary> The user asked to re-run the first-time setup </summary>
    public event EventHandler ReRunSetupRequested;

    /// <summary> The user asked to create a new named profile via guided setup </summary>
    public event EventHandler<string> NewProfileSetupRequested;

    partial void OnSelectedProfileChanged(ProfileCardViewModel value)
    {
        EditableProfileName = value?.DisplayName ?? "";
        ErrorText = "";
    }

    private static readonly char[] InvalidProfileNameChars = Path.GetInvalidFileNameChars();

    /// <summary> Returns true if the name contains invalid filename or control characters </summary>
    public static bool HasInvalidProfileNameCharacters(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        foreach (var c in name)
        {
            if (char.IsControl(c) || Array.IndexOf(InvalidProfileNameChars, c) >= 0)
                return true;
        }

        return false;
    }

    /// <summary> Commit an inline rename of the selected non-default profile </summary>
    public void CommitRename()
    {
        var card = SelectedProfile;
        if (card is null || !card.IsEditable) return;

        var trimmed = EditableProfileName?.Trim() ?? "";
        if (string.IsNullOrEmpty(trimmed))
        {
            EditableProfileName = card.DisplayName;
            ErrorText = "";
            return;
        }

        if (HasInvalidProfileNameCharacters(trimmed))
        {
            ErrorText = Translator.Get.String("/Profiles/NameInvalidChars");
            EditableProfileName = card.DisplayName;
            return;
        }

        var isDuplicate = AppData.Settings.Profiles.Any(p =>
            !string.Equals(p.Id, card.Id, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(p.DisplayName?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));

        if (isDuplicate)
        {
            ErrorText = Translator.Get.String("/Profiles/NameDuplicate");
            EditableProfileName = card.DisplayName;
            return;
        }

        if (trimmed == card.DisplayName)
        {
            ErrorText = "";
            return;
        }

        if (TrackingProfileManager.RenameProfile(card.Id, trimmed))
        {
            card.Refresh(card.IsActive);
            EditableProfileName = card.DisplayName;
            ErrorText = "";
        }
    }

    /// <summary> Revert an in-progress inline rename </summary>
    public void RevertRename()
    {
        EditableProfileName = SelectedProfile?.DisplayName ?? "";
        ErrorText = "";
    }

    /// <summary> Capture the current setup into a new named profile </summary>
    [RelayCommand]
    private void CreateProfile()
    {
        var trimmed = NewProfileName?.Trim() ?? "";
        if (string.IsNullOrEmpty(trimmed))
        {
            ErrorText = Translator.Get.String("/Profiles/NameEmpty");
            return;
        }

        if (HasInvalidProfileNameCharacters(trimmed))
        {
            ErrorText = Translator.Get.String("/Profiles/NameInvalidChars");
            return;
        }

        if (AppData.Settings.Profiles.Any(p =>
                string.Equals(p.DisplayName?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            ErrorText = Translator.Get.String("/Profiles/NameDuplicate");
            return;
        }

        ErrorText = "";
        var created = TrackingProfileManager.CreateProfileFromCurrent(trimmed);
        NewProfileName = "";
        Refresh(selectProfileId: created.Id);
    }

    /// <summary> Snapshot the current setup into a new profile immediately </summary>
    [RelayCommand]
    private void DuplicateCurrentAsNewProfile()
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        ErrorText = "";
        var created = TrackingProfileManager.CreateProfileFromCurrent(GetNextSuggestedProfileName());
        Refresh(selectProfileId: created.Id);
    }

    /// <summary> Apply the chosen profile </summary>
    [RelayCommand]
    private void SwitchProfile(ProfileCardViewModel card)
    {
        if (card is null || card.IsActive) return;

        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        if (TrackingProfileManager.SwitchProfile(card.Id))
        {
            Refresh(selectProfileId: card.Id);
            ProfileSwitched?.Invoke(this, card.Id);
        }
    }

    /// <summary> Apply the currently selected profile </summary>
    [RelayCommand]
    private void SwitchSelectedProfile() => SwitchProfile(SelectedProfile);

    /// <summary> Delete a profile (the default can't be deleted) </summary>
    [RelayCommand]
    private void DeleteProfile(ProfileCardViewModel card)
    {
        if (card is null || !card.CanDelete) return;

        var wasActive = card.IsActive ||
                        string.Equals(AppData.Settings.ActiveProfileId, card.Id, StringComparison.OrdinalIgnoreCase);

        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        if (!TrackingProfileManager.DeleteProfile(card.Id)) return;

        var newActiveId = AppData.Settings.ActiveProfileId;
        Refresh(selectProfileId: newActiveId);

        if (wasActive)
            ProfileSwitched?.Invoke(this, newActiveId);
    }

    /// <summary> Delete the currently selected profile </summary>
    [RelayCommand]
    private void DeleteSelectedProfile() => DeleteProfile(SelectedProfile);

    /// <summary> Launch guided setup to configure a new named profile </summary>
    [RelayCommand]
    private void NewProfile()
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        if (NewProfileSetupRequested is not null)
            NewProfileSetupRequested.Invoke(this, GetNextSuggestedProfileName());
        else
            ReRunSetupRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary> Re-run the first-time guided setup without wiping settings </summary>
    [RelayCommand]
    private void ReRunSetup()
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        ReRunSetupRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary> Suggest the next unused "Profile N" name </summary>
    public static string GetNextSuggestedProfileName()
    {
        var existing = AppData.Settings.Profiles
            .Select(p => p.DisplayName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        for (var i = 2; i < 1000; i++)
        {
            var candidate = $"Profile {i}";
            if (!existing.Contains(candidate))
                return candidate;
        }

        return $"Profile {AppData.Settings.Profiles.Count + 1}";
    }

    /// <summary> Reload the cards from the stored profiles </summary>
    public void Refresh(string selectProfileId = null)
    {
        TrackingProfileManager.EnsureBuiltInProfiles();

        var targetId = selectProfileId ?? SelectedProfile?.Id ?? AppData.Settings.ActiveProfileId;

        Profiles.Clear();
        StandardProfiles.Clear();
        RelaySenderProfiles.Clear();

        var activeId = AppData.Settings.ActiveProfileId;
        var orderedStandard = AppData.Settings.Profiles
            .Where(p => !p.IsRelaySender)
            .OrderByDescending(p => p.Id == TrackingProfileManager.DefaultProfileId);

        foreach (var profile in orderedStandard)
        {
            var card = new ProfileCardViewModel(profile, profile.Id == activeId);
            Profiles.Add(card);
            StandardProfiles.Add(card);
        }

        foreach (var profile in AppData.Settings.Profiles.Where(p => p.IsRelaySender))
        {
            var card = new ProfileCardViewModel(profile, profile.Id == activeId);
            Profiles.Add(card);
            RelaySenderProfiles.Add(card);
        }

        SelectedProfile = Profiles.FirstOrDefault(p => p.Id == targetId)
                          ?? Profiles.FirstOrDefault(p => p.IsActive)
                          ?? Profiles.FirstOrDefault();

        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(IsSelectedStandard));
        OnPropertyChanged(nameof(IsSelectedRelaySender));
    }
}
