
using System.Collections.ObjectModel;
using Amethyst.Contract;
using Amethyst.Utils;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Amethyst.ViewModels;

/// <summary>
///     The host of a plugin's <see cref="ISetupWizardProvider" />: renders the
///     wizard's steps inside a modal with a step index, Back / Next / Busy
///     state, progress, and a live <see cref="AppendLog" /> output pane, and
///     serves the steps as their <see cref="ISetupWizardHost" />. The same
///     host serves the guided setup and the Devices page's wizard requests.
/// </summary>
public sealed partial class SetupWizardViewModel : ObservableObject, ISetupWizardHost
{
    private readonly ISetupWizardProvider _provider;
    private readonly IReadOnlyList<ISetupWizardStep> _steps;
    private readonly CancellationTokenSource _cts = new();
    private bool _started;

    public SetupWizardViewModel(ISetupWizardProvider provider)
    {
        _provider = provider;
        _steps = provider.CreateSteps();

        // CanGoNext / CanGoBack re-evaluate when a step changes its state
        foreach (var step in _steps)
            step.StateChanged += (_, _) => OnStepStateChanged();
    }

    /// <summary> The wizard's localized title </summary>
    public string Title => _provider.WizardTitle;

    public int StepCount => _steps.Count;

    public bool IsLastStep => CurrentStepIndex == StepCount - 1;

    /// <summary> Label of the forward button: Next, or Finish on the last step </summary>
    public string NextButtonText => Translator.Get.String(
        IsLastStep ? "/SetupWizard/Buttons/Finish" : "/SetupWizard/Buttons/Next");

    public ISetupWizardStep CurrentStep => StepCount > 0 ? _steps[CurrentStepIndex] : null;

    /// <summary> The current step's content, rendered by the modal host </summary>
    public object CurrentStepContent => CurrentStep?.ContentView;

    /// <summary> The current step's localized title </summary>
    public string CurrentStepTitle => CurrentStep?.Title ?? string.Empty;

    /// <summary> Localized "Step {0} of {1}" step index label </summary>
    public string StepIndexLabel => Translator.Get.String("/SetupWizard/StepLabel")
        .Format((CurrentStepIndex + 1).ToString(), StepCount.ToString());

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentStep), nameof(IsLastStep), nameof(CanGoBack),
        nameof(CanGoNext), nameof(NextButtonText), nameof(CurrentStepContent),
        nameof(CurrentStepTitle), nameof(StepIndexLabel))]
    public partial int CurrentStepIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack), nameof(CanGoNext))]
    public partial bool IsBusy { get; set; }

    /// <summary> Overall progress, null for indeterminate </summary>
    [ObservableProperty]
    public partial double? ProgressFraction { get; set; }

    private bool _progressReported;

    /// <summary> Whether any progress was reported (shows the bar) </summary>
    public bool HasProgress => _progressReported;

    /// <summary> The last report was indeterminate (null fraction) </summary>
    public bool IsProgressIndeterminate => _progressReported && ProgressFraction is null;

    /// <summary> Current status label, replaced by ReportProgress </summary>
    [ObservableProperty]
    public partial string StatusText { get; set; } = "";

    /// <summary> The live output pane, appended by steps via AppendLog </summary>
    public ObservableCollection<string> LogLines { get; } = [];

    public bool CanGoBack => !IsBusy && CurrentStepIndex > 0;

    public bool CanGoNext => !IsBusy && CurrentStep?.CanProceed == true;

    /// <summary> Raised after the last step's Next finished the wizard </summary>
    public event EventHandler Finished;

    /// <summary> Raised when the user closes the wizard without finishing </summary>
    public event EventHandler CloseRequested;

    /// <summary> Enter the first step; idempotent for re-showing hosts </summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        if (_started || _steps.Count == 0) return;
        _started = true;
        await _steps[0].OnEnterAsync(this, ct);
    }

    /// <summary> Forward: run the step's OnNextAsync, then advance / finish </summary>
    [RelayCommand]
    public async Task NextAsync()
    {
        if (!CanGoNext) return;

        IsBusy = true;
        try
        {
            // A false result keeps the user on the current step
            if (!await CurrentStep!.OnNextAsync(this, _cts.Token)) return;

            if (IsLastStep)
            {
                Finished?.Invoke(this, EventArgs.Empty);
                return;
            }

            await CurrentStep!.OnLeaveAsync(_cts.Token);
            CurrentStepIndex++;
            await CurrentStep!.OnEnterAsync(this, _cts.Token);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary> Back: leave the current step, re-enter the previous one </summary>
    [RelayCommand]
    public async Task BackAsync()
    {
        if (!CanGoBack) return;

        IsBusy = true;
        try
        {
            await CurrentStep!.OnLeaveAsync(_cts.Token);
            CurrentStepIndex--;
            await CurrentStep!.OnEnterAsync(this, _cts.Token);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary> Close the wizard without finishing </summary>
    [RelayCommand]
    public void Close()
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    // ------------------------------------------------------------------
    // ISetupWizardHost
    // ------------------------------------------------------------------

    public void AppendLog(string line, LogSeverity severity = LogSeverity.Info)
    {
        var prefix = severity switch
        {
            LogSeverity.Error or LogSeverity.Fatal => "[Error] ",
            LogSeverity.Warning => "[Warn] ",
            _ => ""
        };

        LogLines.Add(prefix + line);
    }

    public void ReportProgress(double? fraction01, string statusText = null)
    {
        _progressReported = true;
        ProgressFraction = fraction01;
        if (statusText is not null) StatusText = statusText;
        OnPropertyChanged(nameof(HasProgress));
        OnPropertyChanged(nameof(IsProgressIndeterminate));
    }

    public Task<ElevatedCommandResult> RunElevatedAsync(
        ElevatedCommandRequest request, CancellationToken ct = default)
    {
        // Elevated output streams straight into the log pane
        return ElevationWorker.RunElevatedAsync(
            request, new Progress<string>(line => AppendLog(line)), ct);
    }

    public string RequestLocalizedString(string key) => Translator.Get.String(key);

    private void OnStepStateChanged()
    {
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(CanGoBack));
    }
}
