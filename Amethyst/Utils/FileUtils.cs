using System.Diagnostics;

namespace Amethyst.Utils;

internal interface IFileUtils
{
    public List<Process> WhoIsLocking(string path);
    public bool IsCurrentProcessElevated();
    public bool IsProcessElevated(Process process);
    public string GetProcessFilename(Process p);
    public string GetSteamInstallDirectory();
}

public static class Launcher
{
    public static Task LaunchUriAsync(Uri uri)
    {
        OpenUri(uri.ToString());
        return Task.CompletedTask;
    }

    public static Task LaunchUriAsync(string uri)
    {
        OpenUri(uri);
        return Task.CompletedTask;
    }

    private static void OpenUri(string uri)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = uri,
            UseShellExecute = true
        });
    }
}
