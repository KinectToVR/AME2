using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Amethyst.Contract;
using Avalonia.Platform.Storage;

namespace plugin_OpenVR.Utils;

public static class PathsHandler
{
    public static async Task Setup(IDependencyInstaller.ILocalizationHost host)
    {
        var localStatePath = Path.Join(ProgramLocation.DirectoryName!, "AppData", "LocalState");
        Directory.CreateDirectory(localStatePath);
        LocalFolderPath = localStatePath;

        if (host?.StorageProvider is not null)
        {
            LocalFolderUnpackaged = await host.StorageProvider.TryGetFolderFromPathAsync(
                new Uri(localStatePath));
        }
    }

    public static FileInfo ProgramLocation
    {
        get
        {
            var hostPath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(hostPath) && File.Exists(hostPath))
                return new FileInfo(hostPath);

            var entryLocation = Assembly.GetEntryAssembly()?.Location;
            if (!string.IsNullOrEmpty(entryLocation) && File.Exists(entryLocation))
                return new FileInfo(entryLocation);

            return new FileInfo(Assembly.GetExecutingAssembly().Location);
        }
    }

    public static string LocalFolderPath { get; private set; } =
        Path.Join(ProgramLocation.DirectoryName!, "AppData", "LocalState");

    public static IStorageFolder LocalFolder => LocalFolderUnpackaged;

    public static IStorageFolder LocalFolderUnpackaged { get; set; } // Assigned on Setup()
}

public static class StorageExtensions
{
    public static void CopyToFolder(this DirectoryInfo source, string destination, bool log = false)
    {
        // Now Create all directories
        foreach (var dirPath in source.GetDirectories("*", SearchOption.AllDirectories))
            Directory.CreateDirectory(dirPath.FullName.Replace(source.FullName, destination));

        // Copy all the files & Replaces any files with the same name
        foreach (var newPath in source.GetFiles("*.*", SearchOption.AllDirectories))
            newPath.CopyTo(newPath.FullName.Replace(source.FullName, destination), true);
    }
}

public class InfoBarData
{
    public string Title { get; set; }
    public string Content { get; set; }
    public string Button { get; set; }
    public Action Click { get; set; }
    public bool Closable { get; set; }
    public bool IsOpen { get; set; }

    public (string Title, string Content, string Button, Action Click, bool Closable)? AsPackedData =>
        IsOpen ? (Title, Content, Button, Click, Closable) : null;

    public void ClickAction(object sender, object args)
    {
        Click();
    }
}
