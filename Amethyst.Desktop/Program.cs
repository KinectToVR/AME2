using System;
using System.Runtime.InteropServices;
using Amethyst.Utils;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using DesktopNotifications;
using DesktopNotifications.FreeDesktop;
using DesktopNotifications.Windows;
using Splat;

namespace Amethyst.Desktop;

internal class Program
{
    public static INotificationManager NotificationManager = null;

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        // Dispatch the out-of-process elevation worker before anything else:
        // it is headless and must never touch the UI, plugins, or settings.
        if (ElevationWorker.IsWorkerMode(args))
        {
            Environment.ExitCode = ElevationWorker.RunWorkerMode(args);
            return;
        }

        // The normal app must never run elevated: device fixes
        // and installer steps go through the elevation worker instead.
        if (ElevationWorker.ShouldBlockNormalStartup(
                ElevationWorker.IsProcessElevatedOs(), args))
        {
            ElevationWorker.ShowElevationRefusalMessage();
            Environment.ExitCode = 1;
            return;
        }

        BuildAvaloniaApp()
            .StartWithClassicDesktopLifetime(args);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure(() => new App(NotificationManager))
            .UsePlatformDetect()
            .SetupShellHandlers()
            .SetupDesktopNotifications(out NotificationManager!)
            .LogToTrace();
}

public static class AppBuilderExtensions
{
    private static ISystemShell Shell { get; set; }

    public static AppBuilder SetupShellHandlers(this AppBuilder builder)
    {
        if (OperatingSystem.IsWindows()) Shell = new SystemShellWindows();
        else if (OperatingSystem.IsMacCatalyst() || OperatingSystem.IsMacOS()) Shell = new SystemShellMac();
        else if (OperatingSystem.IsLinux()) Shell = new SystemShellLinux();

        if (Shell is not null)
            builder.AfterSetup(_ => Locator.CurrentMutable.Register(() => Shell));

        return builder;
    }

    public static AppBuilder SetupDesktopNotifications(this AppBuilder builder, out INotificationManager manager)
    {
        try
        {
            // ReSharper disable once SwitchStatementHandlesSomeKnownEnumValuesWithDefault
            switch (Environment.OSVersion.Platform)
            {
                case PlatformID.Win32NT:
                {
                    var context = WindowsApplicationContext.FromCurrentProcess();
                    manager = new WindowsNotificationManager(context);
                    break;
                }
                case PlatformID.Unix when OperatingSystem.IsLinux():
                {
                    var context = FreeDesktopApplicationContext.FromCurrentProcess();
                    manager = new FreeDesktopNotificationManager(context);
                    break;
                }
                default:
                    // TODO: OSX once implemented/stable
                    manager = null;
                    return builder;
            }

            manager?.Initialize().GetAwaiter().GetResult();

            var notificationManager = manager;
            builder.AfterSetup(b =>
            {
                if (b.Instance?.ApplicationLifetime is IControlledApplicationLifetime lifetime)
                {
                    lifetime.Exit += (_, _) => { notificationManager?.Dispose(); };
                }
            });
        }
        catch (Exception)
        {
            manager = null;
        }

        return builder;
    }
}
