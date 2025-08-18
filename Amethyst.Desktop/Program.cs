using System;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using DesktopNotifications;
using DesktopNotifications.FreeDesktop;
using DesktopNotifications.Windows;

namespace Amethyst.Desktop;

internal class Program
{
    public static INotificationManager NotificationManager = null!;

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args) => BuildAvaloniaApp()
        .StartWithClassicDesktopLifetime(args);

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure(() => new App(NotificationManager))
            .UsePlatformDetect()
            .SetupDesktopNotifications(out NotificationManager!)
            .LogToTrace();
}

public static class AppBuilderExtensions
{
    public static AppBuilder SetupDesktopNotifications(this AppBuilder builder, out INotificationManager manager)
    {
        if (Environment.OSVersion.Platform == PlatformID.Win32NT)
        {
            var context = WindowsApplicationContext.FromCurrentProcess();
            manager = new WindowsNotificationManager(context);
        }
        else if (Environment.OSVersion.Platform == PlatformID.Unix)
        {
            var context = FreeDesktopApplicationContext.FromCurrentProcess();
            manager = new FreeDesktopNotificationManager(context);
        }
        else
        {
            //TODO: OSX once implemented/stable
            manager = null;
            return builder;
        }

        //TODO Any better way of doing this?
        manager.Initialize().GetAwaiter().GetResult();

        var notificationManager = manager;
        builder.AfterSetup(b =>
        {
            if (b.Instance?.ApplicationLifetime is IControlledApplicationLifetime lifetime)
            {
                lifetime.Exit += (s, e) => { notificationManager.Dispose(); };
            }
        });

        return builder;
    }
}