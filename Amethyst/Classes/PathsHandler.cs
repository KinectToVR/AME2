using System.Reflection;
using Amethyst.Contract;
using Amethyst.Utils;
using Avalonia.Controls;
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
        return await LocalFolder.CreateFileAsync(relativeFilePath);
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

    public static string GetAppDataFilePath(string relativeFilePath)
    {
        return Path.Join(LocalFolder.Path.AbsolutePath, relativeFilePath);
    }

    public static string GetAppDataLogFilePath(string relativeFilePath)
    {
        Directory.CreateDirectory(Path.Join(TemporaryFolder.Path.AbsolutePath, "Logs", "Amethyst"));
        return Path.Join(TemporaryFolder.Path.AbsolutePath, "Logs", "Amethyst", relativeFilePath);
    }
}

public class PluginsPathsHelper : IPathHelper
{
    // Main Amethyst.exe location
    public FileInfo ProgramLocation => PathsHandler.ProgramLocation;

    // AppData/TempState
    public DirectoryInfo TemporaryFolder => new(PathsHandler.TemporaryFolder.Path.AbsolutePath);

    // AppData/LocalState
    public DirectoryInfo LocalFolder => new(PathsHandler.LocalFolder.Path.AbsolutePath);

    // The location of ALL plugins folder
    public async Task<DirectoryInfo> GetPluginsFolder()
    {
        return new DirectoryInfo((await PathsHandler.GetPluginsFolder()).Path.AbsolutePath);
    }

    // The location of plugin working copies
    public async Task<DirectoryInfo> GetPluginsTempFolder()
    {
        return new DirectoryInfo((await PathsHandler.GetPluginsTempFolder()).Path.AbsolutePath);
    }

    // Get file from AppData/LocalState
    public async Task<FileInfo> GetAppDataFile(string relativeFilePath)
    {
        return new FileInfo((await PathsHandler.GetAppDataFile(relativeFilePath)).Path.AbsolutePath);
    }

    // Get folder from shared (not packed) plugin folder
    public async Task<DirectoryInfo> GetAppDataPluginFolder(string relativeFilePath)
    {
        return new DirectoryInfo((await PathsHandler.GetAppDataPluginFolder(relativeFilePath)).Path.AbsolutePath);
    }

    // Get folder from working copy plugin folder
    public async Task<DirectoryInfo> GetTempPluginFolder(string relativeFilePath)
    {
        return new DirectoryInfo((await PathsHandler.GetTempPluginFolder(relativeFilePath)).Path.AbsolutePath);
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
