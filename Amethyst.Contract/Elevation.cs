namespace Amethyst.Contract;

/// <summary>
///     A single whitelisted step to execute with elevated privileges.
///     Executable must be an absolute path or a name resolvable by the
///     system; AbsoluteTargetPaths lists the absolute paths this step is
///     allowed to touch (shown to the user before the privilege prompt).
/// </summary>
public record ElevatedCommandStep(
    string Executable,
    IReadOnlyList<string> Args,
    string WorkingDirectory = null,
    IReadOnlyList<string> AbsoluteTargetPaths = null);

/// <summary>
///     A batch of elevated steps, executed by the out-of-process
///     amethyst-app:elevated-worker under a single privilege prompt.
/// </summary>
public record ElevatedCommandRequest(
    IReadOnlyList<ElevatedCommandStep> Steps);

/// <summary>
///     Result of an elevated command batch. On Linux, when pkexec exits
///     126 (authentication dismissed) or 127 (not found / no Polkit agent),
///     FallbackShellCommand contains the exact 'sudo ...' command the user
///     can run manually (with Copy + Re-check buttons in the wizard).
/// </summary>
public record ElevatedCommandResult(
    bool Succeeded,
    int ExitCode = 0,
    string FallbackShellCommand = null,
    string ErrorMessage = null);
