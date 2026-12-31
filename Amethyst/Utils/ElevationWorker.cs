using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Amethyst.Contract;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Amethyst.Utils;

/// <summary>
///     The privilege-elevation worker.
///
///     The normal app NEVER runs elevated: the Windows manifest stays
///     asInvoker and Linux startup refuses root. When a plugin or the
///     setup wizard needs privileged execution (driver installs, firmware
///     flashes...), the host exposes <see cref="RunElevatedAsync"/>, which:
///     1. creates an authenticated local transport (a Named Pipe on Windows
///        restricted to the current user via PipeOptions.CurrentUserOnly, a
///        chmod-600 Unix Domain Socket in the user's runtime dir on Linux),
///     2. launches THIS executable in the dedicated 'amethyst-app:elevated-worker'
///        mode under a single privilege prompt: one 'runas' (UAC) prompt on
///        Windows, 'pkexec' on Linux,
///     3. authenticates the worker with a 32-byte random token (passed only
///        to the process it spawned; the parent closes the connection on any
///        mismatch), then sends the batch of whitelisted
///        <see cref="ElevatedCommandStep"/> descriptors,
///     4. streams the batch's stdout/stderr/progress back over the transport
///        until the worker reports the final exit code.
///
///     The transport is newline-delimited UTF-8 JSON; the worker side is
///     fully headless (no Avalonia, no plugins, no settings) so it is safe
///     to run with an elevated/root token. On Linux, pkexec exit 126
///     (authentication dismissed) or 127 (pkexec/Polkit agent missing) maps
///     to <see cref="ElevatedCommandResult.FallbackShellCommand"/> with the
///     exact 'sudo ...' command the wizard can show to the user with its
///     Copy + Re-check buttons.
/// </summary>
public static class ElevationWorker
{
    /// <summary>Mode argument this executable recognizes as the elevation worker.</summary>
    public const string WorkerModeArgument = "amethyst-app:elevated-worker";

    private const int AuthTokenBytes = 32;

    // ------------------------------------------------------------------------
    // Normal-mode guards (Amethyst.Desktop/Program.cs entry points)
    // ------------------------------------------------------------------------

    /// <summary>
    ///     Whether the given command line asks for the elevation worker mode.
    /// </summary>
    public static bool IsWorkerMode(IReadOnlyList<string> args)
    {
        return args.Any(arg => string.Equals(arg, WorkerModeArgument, StringComparison.Ordinal));
    }

    /// <summary>
    ///     The normal app must never run elevated: if the process
    ///     is privileged but the command line is NOT the elevation worker, the
    ///     caller must refuse to start the application.
    /// </summary>
    public static bool ShouldBlockNormalStartup(bool isProcessElevated, IReadOnlyList<string> args)
    {
        return isProcessElevated && !IsWorkerMode(args);
    }

    /// <summary>
    ///     Whether the current process holds an elevated (administrator on
    ///     Windows, root on Linux) token. Self-contained on purpose: it must
    ///     work in Program.Main before the DI shell handlers are registered,
    ///     so it cannot rely on <see cref="ISystemShell.Instance"/>.
    /// </summary>
    public static bool IsProcessElevatedOs()
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }

        if (OperatingSystem.IsLinux())
            return geteuid() == 0;

        return false; // macOS/others: no elevation path implemented yet
    }

    /// <summary>
    ///     Tell the user the app must not run elevated, in the most basic way
    ///     possible: this runs before Avalonia/localization are available.
    /// </summary>
    public static void ShowElevationRefusalMessage()
    {
        const string text =
            "Amethyst must not run with administrator or root privileges.\n\n" +
            "Device fixes and installer steps use a separate elevation worker " +
            "instead. Please re-launch Amethyst normally.";

        if (OperatingSystem.IsWindows())
        {
            _ = MessageBoxW(IntPtr.Zero, text, "Amethyst", MB_ICONERROR | MB_OK);
        }
        else
        {
            Console.Error.WriteLine(text);
        }
    }

    // ------------------------------------------------------------------------
    // Worker-mode entry (Amethyst.Desktop/Program.cs dispatches here)
    // ------------------------------------------------------------------------

    /// <summary>
    ///     Blocking elevation-worker entry point. Parses --ipc/--token, connects
    ///     to the parent's transport, authenticates, executes the step batch,
    ///     and returns the batch's exit code as the process exit code.
    /// </summary>
    public static int RunWorkerMode(string[] args)
    {
        var endpoint = FindOptionValue(args, "--ipc");
        var tokenHex = FindOptionValue(args, "--token");

        if (string.IsNullOrEmpty(endpoint) || string.IsNullOrEmpty(tokenHex))
        {
            Console.Error.WriteLine(
                $"{WorkerModeArgument}: both --ipc and --token options are required.");
            return 2;
        }

        try
        {
            return RunWorkerModeAsync(endpoint, tokenHex).GetAwaiter().GetResult();
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"{WorkerModeArgument}: {e.Message}");
            return 3;
        }
    }

    private static async Task<int> RunWorkerModeAsync(string endpoint, string tokenHex)
    {
        using var transport = await ConnectWorkerTransportAsync(endpoint);
        return await RunWorkerAsync(transport, tokenHex);
    }

    private static string FindOptionValue(IReadOnlyList<string> args, string option)
    {
        for (var i = 0; i < args.Count - 1; i++)
            if (string.Equals(args[i], option, StringComparison.Ordinal))
                return args[i + 1];

        return null;
    }

    private static async Task<Stream> ConnectWorkerTransportAsync(string endpoint)
    {
        if (OperatingSystem.IsWindows())
        {
            // The parent creates the pipe server BEFORE launching the worker,
            // so the connect itself is instant; the timeout is only a safety net.
            var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut);
            await pipe.ConnectAsync(CancellationToken.None);
            return pipe;
        }

        // Linux/macOS: Unix Domain Socket at an absolute path
        var lastError = (Exception)null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(endpoint), CancellationToken.None);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception e)
            {
                lastError = e;
                await Task.Delay(500);
            }
        }

        throw lastError!;
    }

    // ------------------------------------------------------------------------
    // Worker protocol (also driven directly by the tests)
    // ------------------------------------------------------------------------

    /// <summary>
    ///     The worker side of the protocol, over an already-connected transport:
    ///     send auth, wait for the parent's step batch, execute it while
    ///     streaming output, then report the final exit code and disconnect.
    ///     The batch stops at the first failing step (chained installers must
    ///     not continue past a failure); its exit code is the result.
    ///     Exits with -1 whenever the parent disappears before sending steps
    ///     (e.g. authentication was rejected, or the app cancelled the run).
    /// </summary>
    internal static async Task<int> RunWorkerAsync(Stream transport, string tokenHex)
    {
        var reader = new StreamReader(transport, Encoding.UTF8, false, 1024, leaveOpen: true);
        var writer = new StreamWriter(transport, Encoding.UTF8, leaveOpen: true) { AutoFlush = false };

        try
        {
            // 1) Authenticate: the parent closes the connection on any mismatch.
            await ElevationProtocol.WriteAsync(writer,
                ElevationProtocol.Auth(tokenHex), CancellationToken.None);

            // 2) Wait for the step batch. The parent only ever sends this.
            var batch = await ElevationProtocol.ReadAsync(reader, CancellationToken.None);
            if (batch is null || !string.Equals(batch.Value<string>("type"), ElevationProtocol.StepsType))
            {
                // Parent closed the connection (auth rejected / cancelled)
                // or broke the protocol. Nothing was executed.
                return -1;
            }

            var steps = ElevationProtocol.ParseSteps(batch);
            if (steps.Count == 0)
            {
                await ElevationProtocol.WriteAsync(writer,
                    ElevationProtocol.Exit(-1, "The parent sent an empty step batch."), CancellationToken.None);
                return -1;
            }

            // 3) Execute the batch, stopping at the first failure.
            var exitCode = 0;
            string errorMessage = null;

            for (var i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                await ElevationProtocol.WriteAsync(writer, ElevationProtocol.Stream(
                    ElevationProtocol.ProgressType,
                    $"Executing step {i + 1}/{steps.Count}: {step.Executable}" +
                    (step.Args.Count > 0 ? $" {string.Join(' ', step.Args)}" : "")), CancellationToken.None);

                var (code, error) = await RunStepAsync(writer, step, i);
                if (code != 0)
                {
                    exitCode = code;
                    errorMessage = error;
                    break;
                }
            }

            // 4) Report and close.
            await ElevationProtocol.WriteAsync(writer,
                ElevationProtocol.Exit(exitCode, errorMessage), CancellationToken.None);
            return exitCode;
        }
        catch (IOException)
        {
            // The parent is gone; report nothing (it cannot read it anyway).
            return -1;
        }
        finally
        {
            try
            {
                transport.Dispose();
            }
            catch (Exception)
            {
                // ignored
            }
        }
    }

    private static async Task<(int Code, string Error)> RunStepAsync(
        StreamWriter writer, ElevatedCommandStep step, int index)
    {
        // Light descriptor validation: executables are either absolute paths
        // or bare names resolved by the system PATH. Anything else could be
        // a user-profile-relative path, which is exactly what the elevated
        // context must never resolve on its own.
        if (string.IsNullOrWhiteSpace(step.Executable))
            return (-1, $"Step {index + 1}: the executable is empty.");

        if (!Path.IsPathRooted(step.Executable) &&
            step.Executable.Contains(Path.DirectorySeparatorChar))
            return (-1, $"Step {index + 1}: '{step.Executable}' is neither an absolute path " +
                        "nor a bare command name.");

        try
        {
            var info = new ProcessStartInfo
            {
                FileName = step.Executable,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            foreach (var arg in step.Args)
                info.ArgumentList.Add(arg);

            if (!string.IsNullOrEmpty(step.WorkingDirectory))
                info.WorkingDirectory = step.WorkingDirectory;

            using var process = Process.Start(info);
            if (process is null)
                return (-1, $"Step {index + 1}: the process could not be started.");

            // Stream the child's output while it runs. Full lines only: a
            // trailing partial line (no newline before exit) is dropped, which
            // is fine for the installers/flashes this worker is meant for.
            // Serialize concurrent stdout/stderr writes onto the shared StreamWriter.
            using var writeLock = new SemaphoreSlim(1, 1);
            var stdout = StreamChildOutputAsync(process.StandardOutput, writer, writeLock, ElevationProtocol.StdoutType);
            var stderr = StreamChildOutputAsync(process.StandardError, writer, writeLock, ElevationProtocol.StderrType);

            await process.WaitForExitAsync(CancellationToken.None);
            await stdout;
            await stderr;

            return process.ExitCode == 0
                ? (0, null)
                : (process.ExitCode, $"Step {index + 1} ({step.Executable}) exited with code {process.ExitCode}.");
        }
        catch (Exception e)
        {
            return (-1, $"Step {index + 1} ({step.Executable}) could not be started: {e.Message}");
        }
    }

    private static async Task StreamChildOutputAsync(
        StreamReader source, StreamWriter writer, SemaphoreSlim writeLock, string messageType)
    {
        while (await source.ReadLineAsync() is { } line)
        {
            await writeLock.WaitAsync(CancellationToken.None);
            try
            {
                await ElevationProtocol.WriteAsync(writer,
                    ElevationProtocol.Stream(messageType, line), CancellationToken.None);
            }
            finally
            {
                writeLock.Release();
            }
        }
    }

    // ------------------------------------------------------------------------
    // Host API (PluginHost RunElevatedAsync calls into this)
    // ------------------------------------------------------------------------

    /// <summary>
    ///     Execute an elevated command batch under a single privilege prompt and
    ///     stream its output into <paramref name="logOutput"/>. Never throws:
    ///     every failure (dismissed prompt, transport error, step failure,
    ///     cancellation) maps to a failed <see cref="ElevatedCommandResult"/>.
    /// </summary>
    public static Task<ElevatedCommandResult> RunElevatedAsync(
        ElevatedCommandRequest request, IProgress<string> logOutput = null,
        CancellationToken ct = default)
    {
        return RunElevatedCoreAsync(request, logOutput, ct,
            CreateDefaultLauncher(), CreateDefaultChannel());
    }

    /// <summary>Test seam: the full parent pipeline with injected transport/launcher.</summary>
    internal static async Task<ElevatedCommandResult> RunElevatedCoreAsync(
        ElevatedCommandRequest request, IProgress<string> logOutput,
        CancellationToken ct, IElevationLauncher launcher, IElevationChannel channel)
    {
        if (request.Steps is not { Count: > 0 })
            return new ElevatedCommandResult(
                Succeeded: false, ExitCode: -1,
                ErrorMessage: "The elevated command request is empty.");

        var tokenHex = Convert.ToHexString(RandomNumberGenerator.GetBytes(AuthTokenBytes));
        var context = new ElevationLaunchContext(channel.Endpoint, tokenHex);

        logOutput?.Report($"Requesting elevated execution of {request.Steps.Count} step(s)...");

        IElevationProcess workerProcess = null;
        Stream transport = null;
        try
        {
            try
            {
                workerProcess = await launcher.LaunchAsync(context, ct);
            }
            catch (PkexecUnavailableException)
            {
                // pkexec isn't installed / no Polkit agent: the plan's 127 path.
                return new ElevatedCommandResult(
                    Succeeded: false, ExitCode: 127,
                    FallbackShellCommand: BuildFallbackShellCommand(request.Steps),
                    ErrorMessage: "pkexec is not available on this system. " +
                                  "The command below can be run manually instead.");
            }
            catch (Win32Exception e) when (e.NativeErrorCode == ERROR_CANCELLED)
            {
                // The user dismissed the UAC prompt (Windows runas).
                return new ElevatedCommandResult(
                    Succeeded: false, ExitCode: -1,
                    ErrorMessage: "The elevation request was dismissed.");
            }
            catch (Exception e)
            {
                return new ElevatedCommandResult(
                    Succeeded: false, ExitCode: -1, ErrorMessage: e.Message);
            }

            // Race the worker's connection against the launcher process:
            // a dismissed pkexec prompt exits 126/127 without ever connecting.
            var acceptTask = channel.AcceptAsync(ct);
            var exitTask = workerProcess.WaitForExitAsync(ct);

            var finished = await Task.WhenAny(acceptTask, exitTask);
            if (ReferenceEquals(finished, exitTask))
            {
                var exitCode = await exitTask;

                if (exitCode is 126 or 127)
                {
                    var dismissed = exitCode == 126;
                    return new ElevatedCommandResult(
                        Succeeded: false, ExitCode: exitCode,
                        FallbackShellCommand: BuildFallbackShellCommand(request.Steps),
                        ErrorMessage: dismissed
                            ? "The polkit authentication request was dismissed."
                            : "pkexec could not start the elevation worker " +
                              "(no Polkit agent?). The command below can be run manually instead.");
                }

                return new ElevatedCommandResult(
                    Succeeded: false, ExitCode: exitCode,
                    ErrorMessage: $"The elevation worker exited before connecting (exit code {exitCode}).");
            }

            transport = await acceptTask;
            var reader = new StreamReader(transport, Encoding.UTF8, false, 1024, leaveOpen: true);
            var writer = new StreamWriter(transport, Encoding.UTF8, leaveOpen: true) { AutoFlush = false };

            // 1) The worker must authenticate first. Mismatch -> close, fail.
            //    (The finally block closes the transport, which makes the
            //    worker exit on its own.)
            var auth = await ElevationProtocol.ReadAsync(reader, ct);
            var authToken = auth?.Value<string>("token");
            if (auth is null || !string.Equals(
                    auth.Value<string>("type"), ElevationProtocol.AuthType, StringComparison.Ordinal) ||
                !string.Equals(authToken, tokenHex, StringComparison.Ordinal))
            {
                return new ElevatedCommandResult(
                    Succeeded: false, ExitCode: -1,
                    ErrorMessage: "The elevation worker failed to authenticate.");
            }

            // 2) Send the whole batch (one prompt covers every step).
            await ElevationProtocol.WriteAsync(writer,
                ElevationProtocol.Steps(request.Steps), ct);

            // 3) Stream output until the worker reports its final exit code.
            while (await ElevationProtocol.ReadAsync(reader, ct) is { } message)
            {
                var type = message.Value<string>("type");
                if (string.Equals(type, ElevationProtocol.StdoutType) ||
                    string.Equals(type, ElevationProtocol.StderrType) ||
                    string.Equals(type, ElevationProtocol.ProgressType))
                {
                    if (message.Value<string>("data") is { } data)
                        logOutput?.Report(data);
                    continue;
                }

                if (string.Equals(type, ElevationProtocol.ExitType))
                {
                    var code = message.Value<int?>("code") ?? -1;
                    var error = message.Value<string>("errorMessage");
                    return new ElevatedCommandResult(
                        Succeeded: code == 0 && string.IsNullOrEmpty(error),
                        ExitCode: code, ErrorMessage: error);
                }
            }

            // 4) The worker died without reporting a result.
            var lostCode = await workerProcess.WaitForExitAsync(CancellationToken.None);
            return new ElevatedCommandResult(
                Succeeded: false, ExitCode: lostCode,
                ErrorMessage: $"The elevation worker exited before reporting a result (exit code {lostCode}).");
        }
        catch (OperationCanceledException)
        {
            // The caller cancelled: closing the transport makes the worker
            // stop after its current step and exit on its own.
            return new ElevatedCommandResult(
                Succeeded: false, ExitCode: -1,
                ErrorMessage: "The elevated command run was cancelled.");
        }
        catch (Exception e)
        {
            return new ElevatedCommandResult(
                Succeeded: false, ExitCode: -1, ErrorMessage: e.Message);
        }
        finally
        {
            // Closing the transport (and the listener) makes the worker stop
            // after its current step and exit on its own.
            if (transport is not null)
            {
                try
                {
                    transport.Dispose();
                }
                catch (Exception)
                {
                    // ignored
                }
            }

            workerProcess?.Dispose();
            channel.Dispose();
        }
    }

    /// <summary>
    ///     The 'sudo ...' command the Linux wizard shows when polkit is not an
    ///     option: one sudo per step, chained with '&&' so a failure stops the
    ///     batch, with minimal double-quoting for paths/arguments with spaces.
    /// </summary>
    internal static string BuildFallbackShellCommand(IReadOnlyList<ElevatedCommandStep> steps)
    {
        static string Quote(string value)
        {
            return value.Contains(' ') && !value.StartsWith('"') && !value.EndsWith('"')
                ? $"\"{value}\""
                : value;
        }

        return string.Join(" && ", steps.Select(step =>
            "sudo " + Quote(step.Executable) +
            (step.Args.Count > 0 ? " " + string.Join(" ", step.Args.Select(Quote)) : "")));
    }

    private static IElevationLauncher CreateDefaultLauncher()
    {
        if (OperatingSystem.IsWindows()) return new WindowsRunasLauncher();
        if (OperatingSystem.IsLinux()) return new LinuxPkexecLauncher();

        return new UnsupportedLauncher();
    }

    private static IElevationChannel CreateDefaultChannel()
    {
        if (OperatingSystem.IsWindows()) return new NamedPipeChannel();
        if (OperatingSystem.IsLinux()) return new UnixSocketChannel();

        return new UnsupportedChannel();
    }

    private const int ERROR_CANCELLED = 1223;

    // ------------------------------------------------------------------------
    // Platform launchers
    // ------------------------------------------------------------------------

    private sealed class WindowsRunasLauncher : IElevationLauncher
    {
        public Task<IElevationProcess> LaunchAsync(
            ElevationLaunchContext context, CancellationToken ct)
        {
            // One 'runas' prompt covers the whole batch: the worker executes
            // every step under its single elevated token.
            var executable = context.ExecutablePathOverride ?? Environment.ProcessPath;
            if (string.IsNullOrEmpty(executable))
                throw new InvalidOperationException(
                    "Could not resolve the current executable path.");

            var info = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = $"{WorkerModeArgument} --ipc {context.Endpoint} --token {context.TokenHex}",
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(executable) ?? string.Empty
            };

            return Task.FromResult<IElevationProcess>(new ProcessWrapper(Process.Start(info)));
        }
    }

    private sealed class LinuxPkexecLauncher : IElevationLauncher
    {
        public Task<IElevationProcess> LaunchAsync(
            ElevationLaunchContext context, CancellationToken ct)
        {
            // pkexec re-runs THIS executable as root; explicit absolute paths
            // only (never $HOME or ~, which the root context resolves wrong).
            var executable = context.ExecutablePathOverride ?? Environment.ProcessPath;
            if (string.IsNullOrEmpty(executable) || !Path.IsPathRooted(executable))
                throw new InvalidOperationException(
                    "The Amethyst executable path must be absolute for pkexec.");

            var info = new ProcessStartInfo
            {
                FileName = "pkexec",
                UseShellExecute = false,
                RedirectStandardOutput = false,
                RedirectStandardError = false
            };

            info.ArgumentList.Add(executable);
            info.ArgumentList.Add(WorkerModeArgument);
            info.ArgumentList.Add("--ipc");
            info.ArgumentList.Add(context.Endpoint);
            info.ArgumentList.Add("--token");
            info.ArgumentList.Add(context.TokenHex);

            try
            {
                return Task.FromResult<IElevationProcess>(new ProcessWrapper(Process.Start(info)));
            }
            catch (Win32Exception e) when (e.NativeErrorCode == ERROR_FILE_NOT_FOUND)
            {
                throw new PkexecUnavailableException(e.Message);
            }
        }
    }

    private sealed class UnsupportedLauncher : IElevationLauncher
    {
        public Task<IElevationProcess> LaunchAsync(
            ElevationLaunchContext context, CancellationToken ct)
        {
            throw new PlatformNotSupportedException(
                "Privilege elevation is not supported on this platform.");
        }
    }

    private sealed class ProcessWrapper : IElevationProcess
    {
        private readonly Process _process;

        public ProcessWrapper(Process process)
        {
            if (process is null)
                throw new InvalidOperationException("The worker process could not be started.");

            _process = process;
        }

        public async Task<int> WaitForExitAsync(CancellationToken ct)
        {
            await _process.WaitForExitAsync(ct);
            return _process.ExitCode;
        }

        public void Dispose()
        {
            try
            {
                // Best effort: the worker also exits on its own when the
                // transport closes, which is the reliable path.
                if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
                // ignored: elevated children often cannot be killed directly
            }

            _process.Dispose();
        }
    }

    // ------------------------------------------------------------------------
    // Platform transports (parent = server, worker = client)
    // ------------------------------------------------------------------------

    /// <summary>Parent-side transport server: one worker connection per run.</summary>
    private sealed class NamedPipeChannel : IElevationChannel
    {
        private readonly NamedPipeServerStream _server;

        public NamedPipeChannel()
        {
            Endpoint = $"ame2-elevated-{Guid.NewGuid():N}";

            // CurrentUserOnly pins the pipe DACL to the current user's SID:
            // the elevated worker (same user, admin token) may connect, every
            // other account may not. Administrators keep their default access.
            _server = new NamedPipeServerStream(Endpoint, PipeDirection.InOut,
                1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        }

        public string Endpoint { get; }

        public async Task<Stream> AcceptAsync(CancellationToken ct)
        {
            await _server.WaitForConnectionAsync(ct);
            return _server;
        }

        public void Dispose()
        {
            _server.Dispose();
        }
    }

    private sealed class UnixSocketChannel : IElevationChannel
    {
        private readonly Socket _listener;
        private readonly string _path;

        public UnixSocketChannel()
        {
            var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            if (string.IsNullOrEmpty(runtimeDir) || !Directory.Exists(runtimeDir))
                runtimeDir = Path.GetTempPath();

            _path = Path.Combine(runtimeDir, $"ame2-elevated-{Guid.NewGuid():N}.sock");
            Endpoint = _path;

            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(new UnixDomainSocketEndPoint(_path));

            // chmod 600: only the current user may connect. The root worker
            // bypasses permissions anyway; this keeps other accounts out.
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(_path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite);

            _listener.Listen(1);
        }

        public string Endpoint { get; }

        public async Task<Stream> AcceptAsync(CancellationToken ct)
        {
            var client = await _listener.AcceptAsync(ct);
            return new NetworkStream(client, ownsSocket: true);
        }

        public void Dispose()
        {
            _listener.Dispose();
            try
            {
                File.Delete(_path);
            }
            catch (Exception)
            {
                // ignored
            }
        }
    }

    private sealed class UnsupportedChannel : IElevationChannel
    {
        public string Endpoint => throw new PlatformNotSupportedException(
            "Privilege elevation is not supported on this platform.");

        public Task<Stream> AcceptAsync(CancellationToken ct)
        {
            throw new PlatformNotSupportedException(
                "Privilege elevation is not supported on this platform.");
        }

        public void Dispose()
        {
        }
    }

    // ------------------------------------------------------------------------
    // Win32 interop (guards only)
    // ------------------------------------------------------------------------

    private const uint MB_OK = 0x00000000;
    private const uint MB_ICONERROR = 0x00000010;
    private const int ERROR_FILE_NOT_FOUND = 2;

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    [DllImport("libc")]
    private static extern uint geteuid();
}

// ------------------------------------------------------------------------
// Protocol / transport abstractions (internal: test fakes implement these)
// ------------------------------------------------------------------------

/// <summary>Where the worker must connect back: pipe name (Win) or socket path.</summary>
internal sealed record ElevationLaunchContext(
    string Endpoint,
    string TokenHex,
    string ExecutablePathOverride = null);

internal interface IElevationChannel : IDisposable
{
    string Endpoint { get; }

    Task<Stream> AcceptAsync(CancellationToken ct);
}

internal interface IElevationLauncher
{
    Task<IElevationProcess> LaunchAsync(ElevationLaunchContext context, CancellationToken ct);
}

internal interface IElevationProcess : IDisposable
{
    Task<int> WaitForExitAsync(CancellationToken ct);
}

/// <summary>
///     pkexec itself is missing on this system (or cannot be started), so no
///     polkit prompt can ever be shown: the parent maps this to the plan's
///     exit-127 fallback path with the 'sudo ...' shell command.
/// </summary>
internal sealed class PkexecUnavailableException : Exception
{
    public PkexecUnavailableException(string message) : base(message)
    {
    }
}

/// <summary>
///     Newline-delimited UTF-8 JSON framing shared by the parent and the
///     worker. Message shapes:
///     worker→parent: {"type":"auth","token":"..."} then, while running,
///     {"type":"stdout"|"stderr"|"progress","data":"..."} and finally
///     {"type":"exit","code":N,"errorMessage":...};
///     parent→worker: {"type":"steps","steps":[{...ElevatedCommandStep...}]}.
/// </summary>
internal static class ElevationProtocol
{
    internal const string AuthType = "auth";
    internal const string StepsType = "steps";
    internal const string StdoutType = "stdout";
    internal const string StderrType = "stderr";
    internal const string ProgressType = "progress";
    internal const string ExitType = "exit";

    internal static JObject Auth(string tokenHex)
    {
        return new JObject { ["type"] = AuthType, ["token"] = tokenHex };
    }

    internal static JObject Steps(IReadOnlyList<ElevatedCommandStep> steps)
    {
        return new JObject
        {
            ["type"] = StepsType,
            ["steps"] = new JArray(steps.Select(step => new JObject
            {
                ["executable"] = step.Executable,
                ["args"] = new JArray(step.Args),
                ["workingDirectory"] = step.WorkingDirectory,
                ["absoluteTargetPaths"] = new JArray(step.AbsoluteTargetPaths ?? Array.Empty<string>())
            }))
        };
    }

    internal static JObject Stream(string type, string data)
    {
        return new JObject { ["type"] = type, ["data"] = data };
    }

    internal static JObject Exit(int code, string errorMessage)
    {
        return new JObject
        {
            ["type"] = ExitType,
            ["code"] = code,
            ["errorMessage"] = errorMessage is null ? JValue.CreateNull() : errorMessage
        };
    }

    internal static IReadOnlyList<ElevatedCommandStep> ParseSteps(JObject batch)
    {
        var steps = new List<ElevatedCommandStep>();
        if (batch["steps"] is not JArray array) return steps;

        foreach (var entry in array)
        {
            var executable = entry.Value<string>("executable");
            if (string.IsNullOrWhiteSpace(executable)) continue;

            var args = entry["args"] is JArray argArray
                ? argArray.Values<string>().Where(arg => arg is not null).Cast<string>().ToList()
                : new List<string>();

            steps.Add(new ElevatedCommandStep(
                executable,
                args,
                entry.Value<string>("workingDirectory"),
                entry["absoluteTargetPaths"] is JArray targets
                    ? targets.Values<string>().Where(target => target is not null).Cast<string>().ToList()
                    : null));
        }

        return steps;
    }

    internal static async Task<JObject> ReadAsync(StreamReader reader, CancellationToken ct)
    {
        var line = await reader.ReadLineAsync(ct);
        if (string.IsNullOrEmpty(line)) return null;

        try
        {
            return JObject.Parse(line);
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static async Task WriteAsync(StreamWriter writer, JObject message, CancellationToken ct)
    {
        await writer.WriteLineAsync(message.ToString(Formatting.None));
        await writer.FlushAsync(ct);
    }
}
