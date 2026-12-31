using System.ComponentModel;
using Amethyst.Classes;
using Amethyst.Utils;
using Amethyst.ViewModels;

namespace Amethyst.Installer.ViewModels;

/// <summary>
///     Step 1 of the guided setup: dedicated profile naming screen.
///     Validates a non-empty, unique profile name without invalid filename
///     or control characters before advancing to device selection.
/// </summary>
public sealed class GuidedSetupProfileStepViewModel : GuidedSetupStepViewModel
{
    private readonly GuidedSetupViewModel _owner;
    private readonly string _originalProfileName;

    public GuidedSetupProfileStepViewModel(GuidedSetupViewModel owner)
        : base(GuidedSetupStepKind.Profile, "/GuidedSetup/Steps/Profile")
    {
        _owner = owner;
        _originalProfileName = owner.ProfileName?.Trim() ?? string.Empty;
        _owner.PropertyChanged += OwnerOnPropertyChanged;
    }

    public string ProfileName
    {
        get => _owner.ProfileName;
        set => _owner.ProfileName = value;
    }

    public bool IsProfileNameEmpty => string.IsNullOrWhiteSpace(ProfileName);

    public bool HasInvalidCharacters =>
        !IsProfileNameEmpty && ProfilesViewModel.HasInvalidProfileNameCharacters(ProfileName.Trim());

    public bool IsDuplicateProfileName
    {
        get
        {
            if (IsProfileNameEmpty) return false;

            var trimmed = ProfileName.Trim();
            return AppData.Settings.Profiles.Any(p =>
                string.Equals(p.DisplayName?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase) &&
                (_owner.IsNewProfile ||
                 !string.Equals(p.DisplayName?.Trim(), _originalProfileName, StringComparison.OrdinalIgnoreCase)));
        }
    }

    public bool HasValidationError => IsProfileNameEmpty || HasInvalidCharacters || IsDuplicateProfileName;

    public string ValidationMessage
    {
        get
        {
            if (IsProfileNameEmpty)
                return Translator.Get.String("/GuidedSetup/Profile/ValidationEmpty");
            if (HasInvalidCharacters)
                return Translator.Get.String("/GuidedSetup/Profile/ValidationInvalidChars");
            if (IsDuplicateProfileName)
                return Translator.Get.String("/GuidedSetup/Profile/ValidationDuplicate");
            return string.Empty;
        }
    }

    public override bool CanProceed => !HasValidationError;

    private void OwnerOnPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(GuidedSetupViewModel.ProfileName)) return;

        OnPropertyChanged(nameof(ProfileName));
        OnPropertyChanged(nameof(IsProfileNameEmpty));
        OnPropertyChanged(nameof(HasInvalidCharacters));
        OnPropertyChanged(nameof(IsDuplicateProfileName));
        OnPropertyChanged(nameof(HasValidationError));
        OnPropertyChanged(nameof(ValidationMessage));
        OnPropertyChanged(nameof(CanProceed));
    }
}
