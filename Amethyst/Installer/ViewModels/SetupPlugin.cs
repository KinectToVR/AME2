using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Amethyst.Classes;
using Amethyst.Models;
using Amethyst.Contract;
using Amethyst.Utils;
using Avalonia.Controls;
using Avalonia.Threading;
using LoadAttemptedPlugin = Amethyst.Models.LoadAttemptedPlugin;

namespace Amethyst.Installer.ViewModels;

/// <summary>
///     A setup-time, metadata-only handle of a plugin assembly: the scanned
///     CoreSetupData / DependencyInstaller exports of a device or service
///     plugin that has not been loaded yet. The guided setup's device step
///     normalizes these into <see cref="Amethyst.ViewModels.DeviceConfiguratorEntry" />s.
/// </summary>
public class SetupPlugin : INotifyPropertyChanged
{
    public Type PluginType => CoreSetupData.PluginType;
    public string Name { get; set; } = "[UNKNOWN]";
    public string Guid { get; set; } = "[INVALID]";
    public string Publisher { get; set; }
    public string Website { get; set; }

    public string DependencyLink { get; set; }
    public string DependencySource { get; set; }

    public IDependencyInstaller DependencyInstaller { get; set; }
    public ICoreSetupData CoreSetupData { get; set; }
    public bool SupportsMultipleDevices { get; set; }
    public Control Icon => CoreSetupData?.PluginIcon as Control;

    public (LocalisationFileJson Root, string Directory) LocalizationResourcesRoot { get; set; }

    public Uri DependencyLinkUri => Uri.TryCreate(DependencyLink, UriKind.RelativeOrAbsolute, out var uri) ? uri : null;

    public Uri DependencySourceUri =>
        Uri.TryCreate(DependencySource, UriKind.RelativeOrAbsolute, out var uri) ? uri : null;

    public Uri WebsiteUri => Uri.TryCreate(Website, UriKind.RelativeOrAbsolute, out var uri) ? uri : null;

    public bool PublisherValid => !string.IsNullOrEmpty(Publisher);
    public bool WebsiteValid => !string.IsNullOrEmpty(Website);
    public bool GuidValid => !string.IsNullOrEmpty(Guid) && Guid is not "[INVALID]" and not "INVALID";
    public bool IsEnabled => true;

    public bool IsLimited => SetupData.LimitedSetup && (DependencyInstaller?
        .Dependencies.Any(x => x is { IsInstalled: false, IsMandatory: true }) ?? false);

    public bool IsLimitedDisplay => IsLimited && !SetupData.LimitedHide;

    public bool DependencyLinkValid => !string.IsNullOrEmpty(DependencyLink);
    public bool DependencySourceValid => !string.IsNullOrEmpty(DependencySource);
    public bool DependencyLinksValid => DependencyLinkValid && DependencySourceValid;

    public bool ShowDependencyInstaller => DependencyInstaller is not null;

    public bool ShowDependencyLinks =>
        !ShowDependencyInstaller && (DependencyLinkValid || DependencySourceValid);

    public event PropertyChangedEventHandler PropertyChanged;

    public string TrimString(string s, int l)
    {
        return s?[..Math.Min(s.Length, l)] +
               (s?.Length > l ? "..." : "");
    }

    public string ResolveString(string key)
    {
        if (string.IsNullOrEmpty(key))
            return string.Empty;

        if (!string.IsNullOrEmpty(Guid))
        {
            var pluginLocalized = Interfacing.Plugins.RequestLocalizedString(key, Guid);
            if (!string.IsNullOrEmpty(pluginLocalized) && pluginLocalized != key)
                return pluginLocalized;
        }

        return Translator.Get.String(key);
    }

    public static SetupPlugin CreateFrom(string pluginAssembly) =>
        CreateAllFrom(pluginAssembly).FirstOrDefault();

    public static IReadOnlyList<SetupPlugin> CreateAllFrom(string assemblyPath)
    {
        var plugins = new List<SetupPlugin>();
        if (string.IsNullOrEmpty(assemblyPath) || !File.Exists(assemblyPath))
            return plugins;

        try
        {
            using var mlc = ModuleAssemblyLoadContext.CreateMetadataLoadContext(assemblyPath);
            var metadataContext = mlc.LoadFromAssemblyPath(assemblyPath);

            // Find every exported type that defines CoreSetupData metadata
            var setupExportTypes = metadataContext.ExportedTypes
                .Where(x => x.GetMetadata<Type>("CoreSetupData") is not null)
                .ToList();

            if (setupExportTypes.Count == 0)
                return plugins;

            var pluginAlc = new ModuleAssemblyLoadContext(assemblyPath);
            var loadedAssembly = pluginAlc.LoadFromAssemblyPath(assemblyPath);
            var pluginDir = Directory.GetParent(assemblyPath)?.FullName;

            foreach (var result in setupExportTypes)
            {
                try
                {
                    ICoreSetupData coreSetupDataContext = null;
                    IDependencyInstaller installerContext = null;
                    var placeholderGuid = System.Guid.NewGuid().ToString().ToUpper();

                    // Instantiate CoreSetupData
                    var coreSetupType = result.GetMetadata<Type>("CoreSetupData");
                    if (coreSetupType is not null)
                        try
                        {
                            var contextResult = loadedAssembly.GetType(
                                coreSetupType.FullName ?? string.Empty, true);

                            coreSetupDataContext = contextResult.Instantiate<ICoreSetupData>();
                        }
                        catch (Exception ex)
                        {
                            Logger.Error(ex);
                        }

                    if (coreSetupDataContext is null)
                        continue;

                    // Instantiate optional DependencyInstaller
                    var installerType = result.GetMetadata<Type>("DependencyInstaller");
                    if (installerType is not null)
                        try
                        {
                            var contextResult = loadedAssembly.GetType(
                                installerType.FullName ?? string.Empty, true);

                            installerContext = contextResult.Instantiate<IDependencyInstaller>();
                        }
                        catch (Exception ex)
                        {
                            Logger.Error(ex);
                        }

                    var pluginGuid = $"{result.GetMetadata("Guid", placeholderGuid)}:SETUP";
                    var bareGuid = pluginGuid.Replace(":SETUP", string.Empty);
                    var pluginName = result.GetMetadata("Name", Path.GetFileName(assemblyPath));
                    var supportsMultipleDevices = coreSetupDataContext.PluginType == typeof(ITrackingDevice) &&
                                                  ResolveSupportsMultipleDevices(result, loadedAssembly, bareGuid);

                    // Create the plugin object
                    var plugin = new SetupPlugin
                    {
                        Name = pluginName,
                        Guid = pluginGuid,
                        Publisher = result.GetMetadata("Publisher", string.Empty),
                        Website = result.GetMetadata("Website", string.Empty),

                        DependencyLink = result.GetMetadata("DependencyLink", string.Empty)
                            ?.Format(Interfacing.DocsLanguageCode),
                        DependencySource = result.GetMetadata("DependencySource", string.Empty),

                        DependencyInstaller = installerContext,
                        CoreSetupData = coreSetupDataContext,
                        SupportsMultipleDevices = supportsMultipleDevices
                    };

                    // Register in InstallerPluginsList under both :SETUP and bare GUID
                    // so localization lookups resolve cleanly from both SetupPlugin and DeviceConfiguratorViewModel.
                    for (var i = AppPlugins.InstallerPluginsList.Count - 1; i >= 0; i--)
                        if (AppPlugins.InstallerPluginsList[i].Guid == pluginGuid ||
                            AppPlugins.InstallerPluginsList[i].Guid == bareGuid)
                            AppPlugins.InstallerPluginsList.RemoveAt(i);
                    AppPlugins.InstallerPluginsList.Add(plugin);
                    if (!string.Equals(bareGuid, pluginGuid, StringComparison.Ordinal))
                    {
                        AppPlugins.InstallerPluginsList.Add(new SetupPlugin
                        {
                            Name = pluginName,
                            Guid = bareGuid,
                            CoreSetupData = coreSetupDataContext,
                            SupportsMultipleDevices = supportsMultipleDevices
                        });
                    }

                    // Register plugin string resources root (check Assets/Strings then Strings)
                    if (!string.IsNullOrEmpty(pluginDir))
                    {
                        var assetsStringsDir = Path.Combine(pluginDir, "Assets", "Strings");
                        var stringsDir = Path.Combine(pluginDir, "Strings");
                        var resolvedStringsDir = Directory.Exists(assetsStringsDir)
                            ? assetsStringsDir
                            : Directory.Exists(stringsDir)
                                ? stringsDir
                                : null;

                        if (resolvedStringsDir is not null)
                            try
                            {
                                Logger.Info($"Registering ({pluginName}, {pluginGuid}) " +
                                            $"default root language resource context from \"{resolvedStringsDir}\"...");

                                Interfacing.Plugins.SetLocalizationResourcesRoot(resolvedStringsDir, pluginGuid);
                                if (!string.Equals(bareGuid, pluginGuid, StringComparison.Ordinal))
                                    Interfacing.Plugins.SetLocalizationResourcesRoot(resolvedStringsDir, bareGuid);
                            }
                            catch (Exception ex)
                            {
                                Logger.Error(ex);
                            }
                    }

                    // Allow the dependency installer to use Amethyst APIs
                    if (installerContext is not null)
                        try
                        {
                            Logger.Info($"Overwriting ({pluginName}, {pluginGuid}) " +
                                        "'s localization host (IAmethystHost)...");

                            installerContext.Host = new CoreHost(pluginGuid);
                        }
                        catch (Exception ex)
                        {
                            Logger.Error(ex);
                        }

                    plugins.Add(plugin);
                }
                catch (Exception ex)
                {
                    Logger.Error(ex);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }

        return plugins;
    }

    /// <summary>
    ///     Safely determines whether a device plugin supports multiple simultaneous
    ///     instances without instantiating native SDK providers (e.g. Kinect 360/One).
    /// </summary>
    private static bool ResolveSupportsMultipleDevices(
        Type metadataProviderType, Assembly loadedAssembly, string bareGuid)
    {
        try
        {
            if (!string.IsNullOrEmpty(bareGuid) &&
                AppPlugins.DeviceProvidersList.TryGetValue(bareGuid, out var loadedProvider) &&
                loadedProvider is not null)
            {
                return loadedProvider.SupportsMultipleDevices;
            }

            if (metadataProviderType is null)
                return false;

            // Types inheriting from SingleDeviceProvider<T> are always single-instance;
            // inspect via metadata only so native SDK assemblies are never touched.
            for (var baseType = metadataProviderType.BaseType; baseType is not null; baseType = baseType.BaseType)
            {
                if (baseType.IsGenericType &&
                    baseType.GetGenericTypeDefinition().FullName == typeof(SingleDeviceProvider<>).FullName)
                    return false;
            }

            // Must implement ITrackingDeviceProvider to support multiple instances.
            var implementsProvider = metadataProviderType.GetInterfaces()
                .Any(i => i.FullName == typeof(ITrackingDeviceProvider).FullName);
            if (!implementsProvider)
                return false;

            // Custom ITrackingDeviceProvider not inheriting SingleDeviceProvider<>:
            // safely query SupportsMultipleDevices if a parameterless constructor is available.
            try
            {
                var runtimeType = loadedAssembly?.GetType(metadataProviderType.FullName ?? string.Empty, false);
                if (runtimeType is not null &&
                    !runtimeType.IsAbstract &&
                    runtimeType.GetConstructor(Type.EmptyTypes) is not null &&
                    Activator.CreateInstance(runtimeType) is ITrackingDeviceProvider provider)
                {
                    return provider.SupportsMultipleDevices;
                }
            }
            catch (Exception ex)
            {
                Logger.Info($"Could not instantiate provider '{metadataProviderType.FullName}' to query " +
                            $"SupportsMultipleDevices; defaulting to true for non-SingleDeviceProvider: {ex.Message}");
            }

            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to determine SupportsMultipleDevices for '{bareGuid}': {ex.Message}");
            return false;
        }
    }

    public void OnPropertyChanged(string propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
