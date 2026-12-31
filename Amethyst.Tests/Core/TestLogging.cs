using Amethyst.Utils;

namespace Amethyst.Tests.Core;

/// <summary>
///     Shared one-process logger initialization for the test classes: xUnit
///     runs test classes in parallel, and Logger.Init mutates a static
///     LogFilePath, so two concurrent inits race on the same file. Exactly
///     one caller wins the Interlocked; the rest reuse the open log.
/// </summary>
public static class TestLogging
{
    private static int _initialized;

    public static void EnsureInitialized(string filePrefix)
    {
        if (Interlocked.Exchange(ref _initialized, 1) == 1) return;

        Logger.Init(Path.Combine(AppContext.BaseDirectory,
            $"{filePrefix}_{DateTime.Now:yyyyMMdd-HHmmss.ffffff}.log"));
    }
}
