using System.ComponentModel;
using System.Text;
using Amethyst.Contract;
using Amethyst.Utils;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Amethyst.Tests.Core;

/// <summary>
///     Fake-process coverage for the amethyst-app:elevated-worker protocol:
///     the OS privilege prompt is faked (an IElevationLauncher that drives
///     the real in-proc worker or a scripted client over an in-memory duplex
///     transport), while the protocol, batch execution and result mapping
///     all run the real parent/worker code paths.
/// </summary>
public class ElevationWorkerTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    // --------------------------------------------------------------------
    // Guard rules (the normal app refuses to run elevated)
    // --------------------------------------------------------------------

    [Fact]
    public void NormalAppRefusesToRunElevatedButWorkerModeIsExempt()
    {
        Assert.True(ElevationWorker.ShouldBlockNormalStartup(
            true, ["Amethyst.Desktop.exe"]));
        Assert.False(ElevationWorker.ShouldBlockNormalStartup(
            false, ["Amethyst.Desktop.exe"]));

        // The dedicated worker mode is the one privileged context allowed
        Assert.False(ElevationWorker.ShouldBlockNormalStartup(
            true, ["Amethyst.Desktop.exe", ElevationWorker.WorkerModeArgument,
                "--ipc", "pipe", "--token", "abc"]));

        Assert.True(ElevationWorker.IsWorkerMode(
            ["Amethyst.Desktop.exe", "amethyst-app:elevated-worker", "--ipc", "x", "--token", "y"]));
        Assert.False(ElevationWorker.IsWorkerMode(["Amethyst.Desktop.exe"]));
        Assert.False(ElevationWorker.IsWorkerMode([]));
    }

    // --------------------------------------------------------------------
    // Empty requests never reach the privilege prompt
    // --------------------------------------------------------------------

    [Fact]
    public async Task EmptyRequestFailsWithoutLaunchingTheWorker()
    {
        var launched = false;
        var launcher = new InlineLauncher((_, _) =>
        {
            launched = true;
            return Task.FromResult<IElevationProcess>(new InlineProcess(Task.FromResult(0)));
        });

        var result = await ElevationWorker.RunElevatedCoreAsync(
            new ElevatedCommandRequest([]), new ProgressCollector(),
            CancellationToken.None, launcher, new HangingChannel());

        Assert.False(launched);
        Assert.False(result.Succeeded);
        Assert.Equal(-1, result.ExitCode);
        Assert.Null(result.FallbackShellCommand);
        Assert.NotNull(result.ErrorMessage);
    }

    // --------------------------------------------------------------------
    // Authentication (the parent closes immediately on token mismatch)
    // --------------------------------------------------------------------

    [Fact]
    public async Task AuthMismatchIsRejectedWithoutExecutingSteps()
    {
        var channel = new FakeDuplexChannel();
        var sawSteps = false;
        Task script = null;

        var launcher = new InlineLauncher((ctx, _) =>
        {
            script = Task.Run(async () =>
            {
                using var side = channel.WorkerSide;
                var (reader, writer) = Frame(side);

                // Wrong token: the parent must close the transport instead
                // of ever sending the step batch.
                await ElevationProtocol.WriteAsync(writer,
                    ElevationProtocol.Auth("definitely-not-the-token"), CancellationToken.None);

                var steps = await ElevationProtocol.ReadAsync(reader, CancellationToken.None);
                sawSteps = steps is not null &&
                           steps.Value<string>("type") == ElevationProtocol.StepsType;
            });

            return Task.FromResult<IElevationProcess>(new InlineProcess(Task.FromResult(0)));
        });

        var result = await ElevationWorker.RunElevatedCoreAsync(
            Request(EchoStep("must not run")), new ProgressCollector(),
            CancellationToken.None, launcher, channel);

        await script!.WaitAsync(TestTimeout);
        Assert.False(sawSteps);
        Assert.False(result.Succeeded);
        Assert.Null(result.FallbackShellCommand);
        Assert.Contains("authenticate", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WorkerExitsWhenTheParentClosesBeforeSendingSteps()
    {
        var (parent, worker) = DuplexBufferStream.CreatePair();
        parent.Dispose(); // the parent is already gone (rejected / cancelled)

        var code = await ElevationWorker.RunWorkerAsync(worker, "any-token")
            .WaitAsync(TestTimeout);

        Assert.Equal(-1, code);
    }

    // --------------------------------------------------------------------
    // Streaming and exit codes (scripted worker, parent pipeline real)
    // --------------------------------------------------------------------

    [Fact]
    public async Task StreamedOutputIsForwardedInOrderUntilTheExitCode()
    {
        var channel = new FakeDuplexChannel();
        var collector = new ProgressCollector();

        var launcher = new InlineLauncher((ctx, _) =>
        {
            var script = Task.Run(async () =>
            {
                using var side = channel.WorkerSide;
                var (reader, writer) = Frame(side);

                await ElevationProtocol.WriteAsync(writer,
                    ElevationProtocol.Auth(ctx.TokenHex), CancellationToken.None);
                await ElevationProtocol.ReadAsync(reader, CancellationToken.None);

                await ElevationProtocol.WriteAsync(writer,
                    ElevationProtocol.Stream(ElevationProtocol.ProgressType, "preparing"), CancellationToken.None);
                await ElevationProtocol.WriteAsync(writer,
                    ElevationProtocol.Stream(ElevationProtocol.StdoutType, "out-line"), CancellationToken.None);
                await ElevationProtocol.WriteAsync(writer,
                    ElevationProtocol.Stream(ElevationProtocol.StderrType, "err-line"), CancellationToken.None);
                await ElevationProtocol.WriteAsync(writer,
                    ElevationProtocol.Exit(7, "the installer failed"), CancellationToken.None);
            });

            return Task.FromResult<IElevationProcess>(new InlineProcess(script));
        });

        var result = await ElevationWorker.RunElevatedCoreAsync(
            Request(EchoStep("x")), collector, CancellationToken.None, launcher, channel);

        Assert.False(result.Succeeded);
        Assert.Equal(7, result.ExitCode);
        Assert.Equal("the installer failed", result.ErrorMessage);

        Assert.Equal(
        [
            "Requesting elevated execution of 1 step(s)...",
            "preparing", "out-line", "err-line"
        ], collector.Lines);
    }

    [Fact]
    public async Task ZeroExitCodeWithNoErrorMapsToSuccess()
    {
        var channel = new FakeDuplexChannel();

        var launcher = new InlineLauncher((ctx, _) =>
        {
            var script = Task.Run(async () =>
            {
                using var side = channel.WorkerSide;
                var (reader, writer) = Frame(side);

                await ElevationProtocol.WriteAsync(writer,
                    ElevationProtocol.Auth(ctx.TokenHex), CancellationToken.None);
                await ElevationProtocol.ReadAsync(reader, CancellationToken.None);
                await ElevationProtocol.WriteAsync(writer,
                    ElevationProtocol.Exit(0, null), CancellationToken.None);
            });

            return Task.FromResult<IElevationProcess>(new InlineProcess(script));
        });

        var result = await ElevationWorker.RunElevatedCoreAsync(
            Request(EchoStep("x")), new ProgressCollector(),
            CancellationToken.None, launcher, channel);

        Assert.True(result.Succeeded);
        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.ErrorMessage);
    }

    [Fact]
    public async Task TransportDroppingBeforeTheExitMessageUsesTheWorkerExitCode()
    {
        var channel = new FakeDuplexChannel();

        var launcher = new InlineLauncher((ctx, _) =>
        {
            var script = Task.Run(async () =>
            {
                using var side = channel.WorkerSide; // disposed at the end: no exit message
                var (reader, writer) = Frame(side);

                await ElevationProtocol.WriteAsync(writer,
                    ElevationProtocol.Auth(ctx.TokenHex), CancellationToken.None);
                await ElevationProtocol.ReadAsync(reader, CancellationToken.None);
                // ... and nothing else: the worker dies silently
            });

            return Task.FromResult<IElevationProcess>(new InlineProcess(
                Task.FromResult(17))); // what the launcher process reports
        });

        var result = await ElevationWorker.RunElevatedCoreAsync(
            Request(EchoStep("x")), new ProgressCollector(),
            CancellationToken.None, launcher, channel);

        Assert.False(result.Succeeded);
        Assert.Equal(17, result.ExitCode);
        Assert.Contains("exited before reporting", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    // --------------------------------------------------------------------
    // Real worker: batch execution, streaming, stop-on-first-failure
    // --------------------------------------------------------------------

    [Fact]
    public async Task WorkerExecutesTheBatchAndStreamsRealChildOutput()
    {
        var channel = new FakeDuplexChannel();
        var collector = new ProgressCollector();
        Task<int> workerTask = null;

        var launcher = new InlineLauncher((ctx, _) =>
        {
            workerTask = Task.Run(() => ElevationWorker.RunWorkerAsync(
                channel.WorkerSide, ctx.TokenHex));
            return Task.FromResult<IElevationProcess>(new InlineProcess(workerTask));
        });

        var result = await ElevationWorker.RunElevatedCoreAsync(
            Request([EchoStep("hello from step one"), FailingStep(3)]),
            collector, CancellationToken.None, launcher, channel);

        await workerTask!.WaitAsync(TestTimeout);

        Assert.False(result.Succeeded);
        Assert.Equal(3, result.ExitCode);
        Assert.Contains("exited with code 3", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // The parent's own status line, then the worker's progress + streams
        Assert.Equal("Requesting elevated execution of 2 step(s)...", collector.Lines[0]);
        Assert.Contains(collector.Lines, line => line.Contains("Executing step 1/2"));
        Assert.Contains(collector.Lines, line => line.Contains("Executing step 2/2"));
        Assert.Contains("hello from step one", collector.Lines);
    }

    [Fact]
    public async Task WorkerStopsTheBatchAfterTheFirstFailingStep()
    {
        var channel = new FakeDuplexChannel();
        var collector = new ProgressCollector();
        Task<int> workerTask = null;

        var launcher = new InlineLauncher((ctx, _) =>
        {
            workerTask = Task.Run(() => ElevationWorker.RunWorkerAsync(
                channel.WorkerSide, ctx.TokenHex));
            return Task.FromResult<IElevationProcess>(new InlineProcess(workerTask));
        });

        var result = await ElevationWorker.RunElevatedCoreAsync(
            Request([FailingStep(3), EchoStep("SECOND_STEP_RAN")]),
            collector, CancellationToken.None, launcher, channel);

        await workerTask!.WaitAsync(TestTimeout);

        Assert.False(result.Succeeded);
        Assert.Equal(3, result.ExitCode);
        Assert.DoesNotContain(collector.Lines, line => line.Contains("SECOND_STEP_RAN"));
    }

    [Fact]
    public async Task WorkerRejectsRelativePathsWithSeparators()
    {
        var channel = new FakeDuplexChannel();
        Task<int> workerTask = null;

        var launcher = new InlineLauncher((ctx, _) =>
        {
            workerTask = Task.Run(() => ElevationWorker.RunWorkerAsync(
                channel.WorkerSide, ctx.TokenHex));
            return Task.FromResult<IElevationProcess>(new InlineProcess(workerTask));
        });

        // Neither absolute nor a bare command name: the elevated context must
        // never resolve user-profile-relative paths on its own.
        var result = await ElevationWorker.RunElevatedCoreAsync(
            Request(new ElevatedCommandStep(Path.Join("relative", "tool.sh"), [])),
            new ProgressCollector(), CancellationToken.None, launcher, channel);

        await workerTask!.WaitAsync(TestTimeout);

        Assert.False(result.Succeeded);
        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("neither an absolute path", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    // --------------------------------------------------------------------
    // Linux pkexec fallback (126 dismissed / 127 missing)
    // --------------------------------------------------------------------

    [Fact]
    public async Task PkexecAuthDismissedYieldsTheSudoFallback()
    {
        var steps = new[]
        {
            new ElevatedCommandStep("/usr/bin/ame-firmware-tool", ["--flash", "device.bin"]),
            new ElevatedCommandStep("msiexec", [])
        };

        var launcher = new InlineLauncher((_, _) =>
            Task.FromResult<IElevationProcess>(new InlineProcess(Task.FromResult(126))));

        var result = await ElevationWorker.RunElevatedCoreAsync(
            Request(steps), new ProgressCollector(),
            CancellationToken.None, launcher, new HangingChannel());

        Assert.False(result.Succeeded);
        Assert.Equal(126, result.ExitCode);
        Assert.Equal(ElevationWorker.BuildFallbackShellCommand(steps), result.FallbackShellCommand);
        Assert.Contains("dismissed", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PkexecMissingYieldsTheSudoFallback()
    {
        var steps = new[] { new ElevatedCommandStep("/usr/bin/ame-firmware-tool", ["--flash"]) };

        var launcher = new InlineLauncher((_, _) =>
            Task.FromResult<IElevationProcess>(new InlineProcess(Task.FromResult(127))));

        var result = await ElevationWorker.RunElevatedCoreAsync(
            Request(steps), new ProgressCollector(),
            CancellationToken.None, launcher, new HangingChannel());

        Assert.False(result.Succeeded);
        Assert.Equal(127, result.ExitCode);
        Assert.NotNull(result.FallbackShellCommand);
        Assert.Contains("pkexec", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MissingPkexecBinaryYieldsTheSudoFallbackToo()
    {
        var steps = new[] { new ElevatedCommandStep("/usr/bin/tool", []) };

        var launcher = new InlineLauncher((_, _) =>
            throw new PkexecUnavailableException("The system cannot find the file specified."));

        var result = await ElevationWorker.RunElevatedCoreAsync(
            Request(steps), new ProgressCollector(),
            CancellationToken.None, launcher, new HangingChannel());

        Assert.False(result.Succeeded);
        Assert.Equal(127, result.ExitCode);
        Assert.NotNull(result.FallbackShellCommand);
        Assert.Contains("pkexec is not available", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FallbackShellCommandQuotesAndChainsSteps()
    {
        var steps = new[]
        {
            new ElevatedCommandStep("/opt/my tools/run.sh", ["--flag with space"]),
            new ElevatedCommandStep("msiexec", [])
        };

        Assert.Equal(
            "sudo \"/opt/my tools/run.sh\" \"--flag with space\" && sudo msiexec",
            ElevationWorker.BuildFallbackShellCommand(steps));
    }

    // --------------------------------------------------------------------
    // Windows UAC prompt dismissed (runas throws ERROR_CANCELLED)
    // --------------------------------------------------------------------

    [Fact]
    public async Task DismissedUacPromptFailsWithoutAShellFallback()
    {
        var launcher = new InlineLauncher((_, _) =>
            throw new Win32Exception(1223)); // ERROR_CANCELLED from 'runas'

        var result = await ElevationWorker.RunElevatedCoreAsync(
            Request(EchoStep("x")), new ProgressCollector(),
            CancellationToken.None, launcher, new FakeDuplexChannel());

        Assert.False(result.Succeeded);
        Assert.Equal(-1, result.ExitCode);
        Assert.Null(result.FallbackShellCommand);
        Assert.Contains("dismissed", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    // --------------------------------------------------------------------
    // Helpers
    // --------------------------------------------------------------------

    private static ElevatedCommandRequest Request(params ElevatedCommandStep[] steps)
        => new(steps);

    /// <summary>A cross-platform 'echo' step (real child process output).</summary>
    private static ElevatedCommandStep EchoStep(string text) => OperatingSystem.IsWindows()
        ? new ElevatedCommandStep("cmd.exe", ["/c", $"echo {text}"])
        : new ElevatedCommandStep("/bin/sh", ["-c", $"echo {text}"]);

    /// <summary>A cross-platform step that exits with the given code.</summary>
    private static ElevatedCommandStep FailingStep(int code) => OperatingSystem.IsWindows()
        ? new ElevatedCommandStep("cmd.exe", ["/c", $"exit {code}"])
        : new ElevatedCommandStep("/bin/sh", ["-c", $"exit {code}"]);

    private static (StreamReader Reader, StreamWriter Writer) Frame(Stream transport)
    {
        return (
            new StreamReader(transport, Encoding.UTF8, false, 1024, leaveOpen: true),
            new StreamWriter(transport, new UTF8Encoding(false), 1024, leaveOpen: true));
    }

    private sealed class ProgressCollector : IProgress<string>
    {
        private readonly object _gate = new();
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> Lines
        {
            get
            {
                lock (_gate) return _lines.ToArray();
            }
        }

        public void Report(string value)
        {
            lock (_gate) _lines.Add(value);
        }
    }

    /// <summary>Launcher double: runs whatever the test needs synchronously.</summary>
    private sealed class InlineLauncher : IElevationLauncher
    {
        private readonly Func<ElevationLaunchContext, CancellationToken, Task<IElevationProcess>> _launch;

        public InlineLauncher(Func<ElevationLaunchContext, CancellationToken, Task<IElevationProcess>> launch)
        {
            _launch = launch;
        }

        public Task<IElevationProcess> LaunchAsync(ElevationLaunchContext context, CancellationToken ct)
            => _launch(context, ct);
    }

    /// <summary>Process double: the exit code comes from a Task, not a real process.</summary>
    private sealed class InlineProcess : IElevationProcess
    {
        private readonly Task<int> _exit;

        public InlineProcess(Task<int> exit)
        {
            _exit = exit;
        }

        /// <summary>Scripts that don't care about their exit code report 0.</summary>
        public InlineProcess(Task exit)
        {
            _exit = ExitCodeOf(exit);
        }

        public Task<int> WaitForExitAsync(CancellationToken ct)
            => _exit.WaitAsync(ct);

        public void Dispose()
        {
        }

        private static async Task<int> ExitCodeOf(Task exit)
        {
            await exit;
            return 0;
        }
    }

    /// <summary>In-memory connected transport: AcceptAsync hands out the parent side.</summary>
    private sealed class FakeDuplexChannel : IElevationChannel
    {
        private readonly TaskCompletionSource<Stream> _accept = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public FakeDuplexChannel()
        {
            (var parent, var worker) = DuplexBufferStream.CreatePair();
            WorkerSide = worker;
            _accept.SetResult(parent);
        }

        public DuplexBufferStream WorkerSide { get; }

        public string Endpoint => "fake-ipc-endpoint";

        public Task<Stream> AcceptAsync(CancellationToken ct)
            => _accept.Task.WaitAsync(ct);

        public void Dispose()
        {
        }
    }

    /// <summary>Transport double for workers that never connect (dismissed prompts).</summary>
    private sealed class HangingChannel : IElevationChannel
    {
        private readonly TaskCompletionSource<Stream> _accept = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public string Endpoint => "hanging-ipc-endpoint";

        public Task<Stream> AcceptAsync(CancellationToken ct)
            => _accept.Task.WaitAsync(ct);

        public void Dispose()
        {
        }
    }

    /// <summary>
    ///     A fully-connected in-memory duplex stream pair, safe for concurrent
    ///     reads/writes from two threads: each direction is a blocking byte
    ///     queue, and async operations park on the thread pool so a blocked
    ///     read can never stall the xUnit synchronization context.
    /// </summary>
    private sealed class DuplexBufferStream : Stream
    {
        private readonly ByteQueue _readable;
        private readonly ByteQueue _writable;

        private DuplexBufferStream(ByteQueue readable, ByteQueue writable)
        {
            _readable = readable;
            _writable = writable;
        }

        public static (DuplexBufferStream A, DuplexBufferStream B) CreatePair()
        {
            var a2b = new ByteQueue(); // A writes -> B reads
            var b2a = new ByteQueue(); // B writes -> A reads
            return (new DuplexBufferStream(b2a, a2b), new DuplexBufferStream(a2b, b2a));
        }

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
            => _readable.Read(buffer, offset, count);

        public override void Write(byte[] buffer, int offset, int count)
            => _writable.Write(buffer, offset, count);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            => Task.Run(() => Read(buffer, offset, count), ct);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            => Task.Run(() => Write(buffer, offset, count), ct);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin)
            => throw new NotSupportedException();

        public override void SetLength(long value)
            => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // Unblock the peer's pending reads with an EOF and drop
                // anything it might still try to send to us.
                _readable.Shutdown();
                _writable.Shutdown();
            }

            base.Dispose(disposing);
        }

        private sealed class ByteQueue
        {
            private readonly Queue<byte[]> _chunks = new();
            private byte[] _current = Array.Empty<byte>();
            private int _currentOffset;
            private bool _closed;

            public void Write(byte[] buffer, int offset, int count)
            {
                lock (this)
                {
                    if (_closed || count == 0) return;
                    _chunks.Enqueue(buffer[offset..(offset + count)]);
                    Monitor.Pulse(this);
                }
            }

            public int Read(byte[] buffer, int offset, int count)
            {
                lock (this)
                {
                    while (true)
                    {
                        if (_currentOffset >= _current.Length && _chunks.Count > 0)
                        {
                            _current = _chunks.Dequeue();
                            _currentOffset = 0;
                        }

                        if (_currentOffset < _current.Length)
                        {
                            var available = Math.Min(count, _current.Length - _currentOffset);
                            Array.Copy(_current, _currentOffset, buffer, offset, available);
                            _currentOffset += available;
                            return available;
                        }

                        if (_closed) return 0; // EOF for the reader
                        Monitor.Wait(this);
                    }
                }
            }

            public void Shutdown()
            {
                lock (this)
                {
                    _closed = true;
                    Monitor.PulseAll(this);
                }
            }
        }
    }
}
