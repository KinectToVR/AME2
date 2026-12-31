using System.Reflection;
using Amethyst.Contract;
using Amethyst.Utils;
using Avalonia.Platform.Storage;

namespace Amethyst.Classes;

public static class PathsHandler
{
    public static async Task Setup()
    {
        var root = (await Shared.Storage.TryGetFolderFromPathAsync(
            Path.Join(ProgramLocation.DirectoryName!).ToUri()))!;

        TemporaryFolderUnpackaged = await (await root.CreateFolderAsync("AppData"))!
            .CreateFolderAsync("TempState");

        LocalFolderUnpackaged = await (await root.CreateFolderAsync("AppData"))!
            .CreateFolderAsync("LocalState");

        await LocalSettings.ReadSettingsAsync(silent: true);
    }
    
    public static AppDataContainer LocalSettings = new();

    public static FileInfo ProgramLocation => new(Assembly.GetEntryAssembly()?.Location ?? Environment.ProcessPath ?? "");

    public static IStorageFolder TemporaryFolder => TemporaryFolderUnpackaged;

    public static IStorageFolder LocalFolder => LocalFolderUnpackaged;

    public static IStorageFolder TemporaryFolderUnpackaged { get; set; } // Assigned on Setup()

    public static IStorageFolder LocalFolderUnpackaged { get; set; } // Assigned on Setup()

    public static async Task<IStorageFolder> GetPluginsFolder()
    {
        return await LocalFolder.CreateFolderAsync("Plugins");
    }

    public static async Task<IStorageFolder> GetPluginsTempFolder()
    {
        return await LocalFolder.CreateFolderAsync("Plugins");
    }

    public static async Task<IStorageFile> GetAppDataFile(string relativeFilePath)
    {
        return await LocalFolder.TryGetFileAsync(relativeFilePath) ??
               await LocalFolder.CreateFileAsync(relativeFilePath);
    }

    public static async Task<IStorageFolder> GetAppDataPluginFolder(string relativeFilePath)
    {
        return string.IsNullOrEmpty(relativeFilePath)
            ? await GetPluginsFolder()
            : await (await GetPluginsFolder()).CreateFolderAsync(relativeFilePath);
    }

    public static async Task<IStorageFolder> GetTempPluginFolder(string relativeFilePath)
    {   
        return string.IsNullOrEmpty(relativeFilePath)
            ? await GetPluginsTempFolder()
            : await (await GetPluginsTempFolder()).CreateFolderAsync(relativeFilePath);
    }

    public static string GetLocalPath(this IStorageItem item)
    {
        return item?.TryGetLocalPath() ?? item?.Path.LocalPath ?? string.Empty;
    }

    public static string GetAppDataFilePath(string relativeFilePath)
    {
        return Path.Join(LocalFolder.GetLocalPath(), relativeFilePath);
    }

    public static string GetAppDataLogFilePath(string relativeFilePath)
    {
        var logsDir = Path.Join(TemporaryFolder.GetLocalPath(), "Logs", "Amethyst");
        Directory.CreateDirectory(logsDir);
        return Path.Join(logsDir, relativeFilePath);
    }

    public static string GetPluginStringsDirectory(string pluginFolder)
    {
        return string.IsNullOrEmpty(pluginFolder) ? string.Empty : Path.Join(pluginFolder, "Strings");
    }
}

public class PluginsPathsHelper : IPathHelper
{
    // Main Amethyst.exe location
    public FileInfo ProgramLocation => PathsHandler.ProgramLocation;

    // AppData/TempState
    public DirectoryInfo TemporaryFolder => new(PathsHandler.TemporaryFolder.GetLocalPath());

    // AppData/LocalState
    public DirectoryInfo LocalFolder => new(PathsHandler.LocalFolder.GetLocalPath());

    // The location of ALL plugins folder
    public async Task<DirectoryInfo> GetPluginsFolder()
    {
        return new DirectoryInfo((await PathsHandler.GetPluginsFolder()).GetLocalPath());
    }

    // The location of plugin working copies
    public async Task<DirectoryInfo> GetPluginsTempFolder()
    {
        return new DirectoryInfo((await PathsHandler.GetPluginsTempFolder()).GetLocalPath());
    }

    // Get file from AppData/LocalState
    public async Task<FileInfo> GetAppDataFile(string relativeFilePath)
    {
        return new FileInfo((await PathsHandler.GetAppDataFile(relativeFilePath)).GetLocalPath());
    }

    // Get folder from shared (not packed) plugin folder
    public async Task<DirectoryInfo> GetAppDataPluginFolder(string relativeFilePath)
    {
        return new DirectoryInfo((await PathsHandler.GetAppDataPluginFolder(relativeFilePath)).GetLocalPath());
    }

    // Get folder from working copy plugin folder
    public async Task<DirectoryInfo> GetTempPluginFolder(string relativeFilePath)
    {
        return new DirectoryInfo((await PathsHandler.GetTempPluginFolder(relativeFilePath)).GetLocalPath());
    }

    // Get file path from AppData/LocalState
    public FileInfo GetAppDataFilePath(string relativeFilePath)
    {
        return new FileInfo(PathsHandler.GetAppDataFilePath(relativeFilePath));
    }

    // Get log file path from AppData/TempState
    public FileInfo GetAppDataLogFilePath(string relativeFilePath)
    {
        return new FileInfo(PathsHandler.GetAppDataLogFilePath(relativeFilePath));
    }
}
