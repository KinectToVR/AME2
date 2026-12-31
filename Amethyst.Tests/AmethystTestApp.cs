using Amethyst;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(Amethyst.Tests.AmethystTestAppBuilder))]
// UI and core tests mutate shared static registries (AppData.Settings, AppPlugins, LargeDialog.OpenDialogs).
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Amethyst.Tests;

/// <summary>
///     Headless stand-in for the real application. The inherited <see cref="App.Initialize" />
///     still loads App.axaml (converters, icon sources, FluentAvaloniaTheme), so the controls
///     and pages under test resolve exactly the resources they use in production. Everything
///     that would touch the filesystem, spawn processes, or exit the process is suppressed by
///     not calling the base <see cref="App.OnFrameworkInitializationCompleted" />.
/// </summary>
internal sealed class AmethystTestApp : App
{
    public AmethystTestApp() : base(null)
    {
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // Intentionally empty: block the real splash/mutex/watchdog/MEF startup.
    }
}

public static class AmethystTestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<AmethystTestApp>()
            // Real (Skia) rendering instead of the stub: the stub font manager
            // cannot load embedded icon fonts, which icon-bearing controls need
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .UseSkia();
}
