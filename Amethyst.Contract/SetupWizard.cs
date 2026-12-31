namespace Amethyst.Contract;

/// <summary>
///     A single step of a multi-step setup wizard, hosted by Amethyst.
/// </summary>
public interface ISetupWizardStep
{
    /// <summary> Stable identifier of this step </summary>
    string StepId { get; }

    /// <summary> Localized step title </summary>
    string Title { get; }

    /// <summary> Step content / MUST BE OF TYPE Avalonia.Controls.Control </summary>
    object ContentView { get; }

    /// <summary> Whether the user can move to the next step </summary>
    bool CanProceed { get; }

    /// <summary> Whether the step is currently busy and should block navigation </summary>
    bool IsBusy { get; }

    /// <summary> Fired when CanProceed or IsBusy changes </summary>
    event EventHandler StateChanged;

    /// <summary> Called when the host enters this step </summary>
    Task OnEnterAsync(ISetupWizardHost host, CancellationToken ct = default);

    /// <summary>
    ///     Called when the user presses Next. Return false to stay on this step.
    /// </summary>
    Task<bool> OnNextAsync(ISetupWizardHost host, CancellationToken ct = default);

    /// <summary> Called when the host leaves this step </summary>
    Task OnLeaveAsync(CancellationToken ct = default);
}

/// <summary>
///     Host services available to setup wizard steps.
/// </summary>
public interface ISetupWizardHost
{
    /// <summary> Append a line to the wizard's log output pane </summary>
    void AppendLog(string line, LogSeverity severity = LogSeverity.Info);

    /// <summary>
    ///     Report progress: fraction01 in [0, 1], or null for indeterminate.
    ///     StatusText, if provided, replaces the current status label.
    /// </summary>
    void ReportProgress(double? fraction01, string statusText = null);

    /// <summary>
    ///     Execute whitelisted steps with elevated (admin/root) privileges,
    ///     streamed back to the wizard's log output pane
    /// </summary>
    Task<ElevatedCommandResult> RunElevatedAsync(ElevatedCommandRequest request, CancellationToken ct = default);

    /// <summary> Request a localized string from Amethyst resources </summary>
    string RequestLocalizedString(string key);
}

/// <summary>
///     Multi-step setup wizard, exported by plugins that need guided
///     firmware/service configuration. Hosted inside a modal by Amethyst.
/// </summary>
public interface ISetupWizardProvider
{
    /// <summary> Localized wizard title </summary>
    string WizardTitle { get; }

    /// <summary> Create the wizard's steps, in execution order </summary>
    IReadOnlyList<ISetupWizardStep> CreateSteps();
}
