using System.ComponentModel;
using System.ComponentModel.Composition;
using System.ComponentModel.Composition.Hosting;
using System.Data;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Models;
using Amethyst.Pages;
using Amethyst.Schedulers;
using Amethyst.Services.Relay;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Amethyst.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Media.Animation;
using FluentAvalonia.UI.Navigation;
using FluentAvalonia.UI.Windowing;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RestSharp;
using LoadAttemptedPlugin = Amethyst.Models.LoadAttemptedPlugin;
using Symbol = FluentIcons.Common.Symbol;
using TrackingDevice = Amethyst.Models.TrackingDevice;

namespace Amethyst;

public partial class MainWindow : UserControl, INotifyPropertyChanged
{
    private bool _mainPageInitFinished;
    private bool _mainPageLoadedOnce;
    private LargeDialog _licensesDialog;
    private FileSystemWatcher _localPluginWatcher;

    private MainViewModel Context => DataContext as MainViewModel;
    public AppWindow Owner { get; set; }

    private sealed class CachedNavigationPageFactory : INavigationPageFactory
    {
        private readonly Dictionary<Type, Control> _cache = new();

        public Control GetPage(Type srcType)
        {
            if (!_cache.TryGetValue(srcType, out var page))
            {
                page = Activator.CreateInstance(srcType) as Control;
                if (page is not null) _cache[srcType] = page;
            }

            return page;
        }

        public Control GetPageFromObject(object target) => target as Control;
    }

    private readonly CachedNavigationPageFactory _pageFactory = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = new MainViewModel();
        Shared.Main.Context = Context;
        ContentFrame.NavigationPageFactory = _pageFactory;
    }

    [Export(typeof(IAmethystHost))] private IAmethystHost AmethystPluginHost { get; set; }

    // MVVM stuff
    public new event PropertyChangedEventHandler PropertyChanged;

    public async Task SetupMainWindow(IProgress<(double Progress, string Status)> progress)
    {
        // Set up the shutdown handler
        Logger.Info("Setting up the close handler...");
        Owner.Closing += Window_Closed;

        // Disable mouse back/forward (XButton1/XButton2) Frame navigation so
        // NavigationView selection never desyncs from ContentFrame.
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
            if (kind is PointerUpdateKind.XButton1Pressed or PointerUpdateKind.XButton2Pressed)
                e.Handled = true;
        }, RoutingStrategies.Tunnel);

        // Cache needed UI elements
        Logger.Info("Making shared elements available for children views...");
        Shared.TeachingTips.MainPage.InitializerTeachingTip = InitializerTeachingTip;
        Shared.TeachingTips.MainPage.EndingTeachingTip = EndingTeachingTip;

        Shared.Main.MainNavigationView = NavView;
        Shared.Main.InterfaceBlockerGrid = InterfaceBlockerGrid;
        Shared.Main.MainContentFrame = ContentFrame;

        Shared.Main.EulaHeader = EulaHeader;
        Shared.Main.EulaText = EulaText;
        Shared.Main.EulaFlyout = HelpFlyoutLicensesButton.Resources["EulaFlyout"] as Flyout;
        Shared.Main.MainGrid = MainGrid;

        Shared.Main.NavigationItems.NavViewGeneralButtonIcon = NavViewGeneralButtonIcon;
        Shared.Main.NavigationItems.NavViewSettingsButtonIcon = NavViewSettingsButtonIcon;
        Shared.Main.NavigationItems.NavViewDevicesButtonIcon = NavViewDevicesButtonIcon;
        Shared.Main.NavigationItems.NavViewInfoButtonIcon = NavViewInfoButtonIcon;
        Shared.Main.NavigationItems.NavViewPluginsButtonIcon = NavViewPluginsButtonIcon;

        Shared.Main.NavigationItems.NavViewGeneralButtonLabel = NavViewGeneralButtonLabel;
        Shared.Main.NavigationItems.NavViewSettingsButtonLabel = NavViewSettingsButtonLabel;
        Shared.Main.NavigationItems.NavViewDevicesButtonLabel = NavViewDevicesButtonLabel;
        Shared.Main.NavigationItems.NavViewInfoButtonLabel = NavViewInfoButtonLabel;
        Shared.Main.NavigationItems.NavViewPluginsButtonLabel = NavViewPluginsButtonLabel;

        Logger.Info("Loading open-source licenses...");
        var uri = new Uri("avares://Amethyst/Assets/Licenses.txt");
        var licensesText = await new StreamReader(AssetLoader.Open(uri)).ReadToEndAsync();

        _licensesDialog = new LargeDialog()
        {
            Child = new ScrollViewer()
            {
                Padding = new Thickness(15, 0),
                Content = new StackPanel()
                {
                    Orientation = Orientation.Vertical,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Children =
                    {
                        new TextBlock() { Text = "LICENSES", FontSize = 35, Margin = new Thickness(0, 10, 0, 0) },
                        new TextBlock()
                        {
                            Text = licensesText,
                            FontSize = 16,
                            HorizontalAlignment = HorizontalAlignment.Stretch,
                            TextWrapping = TextWrapping.Wrap,
                            Margin = new Thickness(0, 20, 0, 10)
                        }
                    }
                }
            }
        };

        Logger.Info("Setting up the main window...");
        Shared.Events.OnAllowNavigationChanged += (_, b) =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                NavigationBlockerGrid.IsHitTestVisible = !b;
            });
        };

        Logger.Info("Making the app window available for children views... (XAML UI Window)");
        Shared.Main.Window = Owner;

        // Start the main program loop
        _ = Task.Run(Main.MainLoop);

        // Search the "Plugins" sub-directory for assemblies that match the imports.
        // Iterate over all directories in .\Plugins dir and add all * dirs to catalogs
        Logger.Info("Searching for local plugins now...");
        var localPluginsFolder = Path.Combine(Interfacing.ProgramLocation.DirectoryName!, "Plugins");

        var pluginDirectoryList = Directory.Exists(localPluginsFolder) ?
            Directory.EnumerateDirectories(localPluginsFolder, "*", SearchOption.TopDirectoryOnly).ToList() :
            []; // In case the folder doesn't exist, create an empty directory list

        // Search the "Plugins" AppData directory for assemblies that match the imports.
        // Iterate over all directories in Plugins dir and add all * dirs to catalogs
        Logger.Info("Searching for shared plugins now...");
        pluginDirectoryList.AddRange(Directory.EnumerateDirectories(
            (await Interfacing.GetAppDataPluginFolder("")).GetLocalPath(),
            "*", SearchOption.TopDirectoryOnly));

        pluginDirectoryList.RemoveAll(x => Path
            .GetFileName(x)?.StartsWith("_IGNORE_") ?? false);

        // Add the current assembly to support invoke method exports
        AssemblyLoadContext.Default.LoadFromAssemblyPath(
            Assembly.GetAssembly(typeof(ITrackingDevice))!.Location);

        Logger.Info("Enumerating all plugins now...");
        var catalog = new AggregateCatalog();

        pluginDirectoryList.ForEach(pluginPath =>
            catalog.Catalogs.AddPlugin(new DirectoryInfo(pluginPath)));

        if (catalog.Catalogs.Count < 1)
        {
            if (Debugger.IsAttached)
            {
                Debug.WriteLine("No plugin directories found, Amethyst will use bult-in stub plugins!");
                AppPlugins.ServiceEndpointsList.Add(AppPlugins.CurrentServiceEndpoint.Guid,
                    AppPlugins.CurrentServiceEndpoint);
                AppPlugins.RegisterDeviceWrapper(AppPlugins.PrimaryDevice.Guid, AppPlugins.PrimaryDevice);
                goto post_load;
            }

            Logger.Fatal(new CompositionException("No plugin directories found! Shutting down..."));
            Interfacing.Fail(Interfacing.LocalizedJsonString("/CrashHandler/Content/Crash/NoPlugins"));
        }

        Logger.Info($"Found {pluginDirectoryList.Count} potentially valid plugin directories...");
        try
        {
            // Loop over device catalog parts and compose
            foreach (var pluginCatalog in catalog.Catalogs)
            {
                var pCatalog = new AggregateCatalog();
                pCatalog.Catalogs.Add(pluginCatalog);

                using var container = new CompositionContainer(pCatalog,
                    CompositionOptions.DisableSilentRejection);

                Logger.Info($"Searching for tracking devices (providers) plugins within {pluginCatalog}...");
                var devicePlugins = container.GetExports<ITrackingDeviceProvider, IPluginMetadata>().ToList();

                Logger.Info($"Found {devicePlugins.Count} potentially valid exported plugin parts...");
                if (devicePlugins.Count <= 0)
                {
                    Logger.Info("Skipping this catalog part as it doesn't contain any usable plugins!");
                    continue; // Skip composing this plugin, it won't do any good!
                }

                var plugin = devicePlugins.First();
                Logger.Info($"Preparing exports for ({plugin.Metadata.Name}, {plugin.Metadata.Guid})...");

                try
                {
                    AmethystPluginHost = new PluginHost(plugin.Metadata.Guid);
                    container.ComposeParts(this);

                    Logger.Info($"Parsing ({plugin.Metadata.Name}, {plugin.Metadata.Guid})...");

                    // Skip debug-only plugins (the sample) in release builds
                    if (AppPlugins.IsPluginBlockedInThisBuild(plugin.Metadata.Guid))
                    {
                        Logger.Warn($"({plugin.Metadata.Name}, {plugin.Metadata.Guid}) is a debug-only " +
                                    "sample plugin, and this is a release build: discarding it!");
                        continue;
                    }

                    // Check the plugin GUID against others loaded, INVALID and null
                    if (string.IsNullOrEmpty(plugin.Metadata.Guid) || plugin.Metadata.Guid == "INVALID" ||
                        (AppPlugins.TrackingDevicesList.TryGetValue(plugin.Metadata.Guid,
                             out var alreadyExistingDevice) &&
                         alreadyExistingDevice.Version >= new Version(plugin.Metadata.Version)))
                    {
                        // Add the device to the 'attempted' list, mark as duplicate
                        AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
                        {
                            Name = plugin.Metadata.Name,
                            Guid = plugin.Metadata.Guid,
                            PluginType = AppPlugins.PluginType.TrackingDevice,
                            Publisher = plugin.Metadata.Publisher,
                            Website = plugin.Metadata.Website,
                            UpdateEndpoint = plugin.Metadata.UpdateEndpoint,
                            Version = new Version(plugin.Metadata.Version),
                            Status = AppPlugins.PluginLoadError.BadOrDuplicateGuid
                        });

                        Logger.Error(new DuplicateNameException($"({plugin.Metadata.Name}, {plugin.Metadata.Guid}) " +
                                                                "has a duplicate GUID value to another plugin, discarding it!"));
                        continue; // Give up on this one :(
                    }

                    // Check the plugin GUID against the ones we need to skip
                    if (AppData.Settings.DisabledPluginIds.Contains(plugin.Metadata.Guid))
                    {
                        // Add the device to the 'attempted' list, mark as duplicate
                        AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
                        {
                            Name = plugin.Metadata.Name,
                            Guid = plugin.Metadata.Guid,
                            PluginType = AppPlugins.PluginType.TrackingDevice,
                            Publisher = plugin.Metadata.Publisher,
                            Website = plugin.Metadata.Website,
                            UpdateEndpoint = plugin.Metadata.UpdateEndpoint,
                            Version = new Version(plugin.Metadata.Version),
                            Status = AppPlugins.PluginLoadError.LoadingSkipped
                        });

                        Logger.Error($"({plugin.Metadata.Name}, {plugin.Metadata.Guid}) " +
                                     "is requested to be skipped (via GUID), discarding it!");
                        continue; // Give up on this one :(
                    }

                    try
                    {
                        Logger.Info($"Trying to load ({plugin.Metadata.Name}, {plugin.Metadata.Guid})...");
                        Logger.Info($"Result: {plugin.Value}"); // Load the plugin
                    }
                    catch (CompositionException e)
                    {
                        Logger.Error($"Loading plugin ({plugin.Metadata.Name}, {plugin.Metadata.Guid}) " +
                                     "failed with a local (plugin-wise) MEF exception: " +
                                     $"Message: {e.Message}\nErrors occurred: {e.Errors}\n" +
                                     $"Possible causes: {e.RootCauses}\nTrace: {e.StackTrace}");

                        // Add the device to the 'attempted' list, mark as possibly missing deps
                        AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
                        {
                            Name = plugin.Metadata.Name,
                            Guid = plugin.Metadata.Guid,
                            PluginType = AppPlugins.PluginType.TrackingDevice,
                            Publisher = plugin.Metadata.Publisher,
                            Website = plugin.Metadata.Website,
                            UpdateEndpoint = plugin.Metadata.UpdateEndpoint,
                            Version = new Version(plugin.Metadata.Version),
                            Error = e.UnwrapCompositionException().Message,
                            Status = AppPlugins.PluginLoadError.NoPluginDependencyDll
                        });
                        continue; // Give up on this one :(
                    }
                    catch (Exception e)
                    {
                        Logger.Error($"Loading plugin ({plugin.Metadata.Name}, {plugin.Metadata.Guid}) " +
                                     "failed with an exception, probably some of its dependencies are missing. " +
                                     $"Message: {e.Message}, Trace: {e.StackTrace}");

                        // Add the device to the 'attempted' list, mark as unknown
                        AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
                        {
                            Name = plugin.Metadata.Name,
                            Guid = plugin.Metadata.Guid,
                            PluginType = AppPlugins.PluginType.TrackingDevice,
                            Publisher = plugin.Metadata.Publisher,
                            Website = plugin.Metadata.Website,
                            UpdateEndpoint = plugin.Metadata.UpdateEndpoint,
                            Version = new Version(plugin.Metadata.Version),
                            Error = e.Message,
                            Status = AppPlugins.PluginLoadError.Other
                        });
                        continue; // Give up on this one :(
                    }

                    // It must be good if we're somehow still here
                    var pluginLocation = Assembly.GetAssembly(plugin.Value.GetType()).Location;
                    var pluginFolder = Directory.GetParent(pluginLocation).FullName;

                    // Prepare a null context for instantiation
                    IDependencyInstaller installerContext = null;
                    string installerGuid = plugin.Metadata.Guid;

                    try
                    {
                        using var mlc = ModuleAssemblyLoadContext.CreateMetadataLoadContext(pluginLocation);
                        var metadataContext = mlc.LoadFromAssemblyPath(pluginLocation);

                        // Find the plugin export, if exists
                        var placeholderGuid = Guid.NewGuid().ToString().ToUpper();
                        var result = metadataContext.ExportedTypes.FirstOrDefault(x => x.CustomAttributes
                            .Any(export => export.ConstructorArguments.FirstOrDefault().Value?.ToString() is "Guid"));
                        installerGuid = result?.GetMetadata("Guid", placeholderGuid) ?? plugin.Metadata.Guid;

                        // Check whether the plugin defines a dependency installer
                        if (result?.GetMetadata<Type>("DependencyInstaller") is not null)
                            try
                            {
                                var contextResult = new ModuleAssemblyLoadContext(pluginLocation)
                                    .LoadFromAssemblyPath(pluginLocation)
                                    .GetType(result.GetMetadata<Type>(
                                        "DependencyInstaller")?.FullName ?? string.Empty, true);

                                // Instantiate the installer and capture it for the outer scope
                                installerContext = contextResult.Instantiate<IDependencyInstaller>();
                            }
                            catch (Exception ex)
                            {
                                Logger.Error(ex);
                            }
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(ex);
                    }

                    // Add the device to the 'attempted' list, mark as all fine
                    Logger.Info($"Adding ({plugin.Metadata.Name}, {plugin.Metadata.Guid}) " +
                                "to the load-attempted device plugins list (AppPlugins)...");
                    AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
                    {
                        Name = plugin.Metadata.Name,
                        Guid = plugin.Metadata.Guid,
                        PluginType = AppPlugins.PluginType.TrackingDevice,
                        Publisher = plugin.Metadata.Publisher,
                        Website = plugin.Metadata.Website,
                        UpdateEndpoint = plugin.Metadata.UpdateEndpoint,
                        Version = new Version(plugin.Metadata.Version),
                        Folder = pluginFolder,
                        Status = AppPlugins.PluginLoadError.NoError,
                        DependencyInstaller = installerContext
                    });

                    // Add the provider to the global device providers list
                    Logger.Info($"Adding ({plugin.Metadata.Name}, {plugin.Metadata.Guid}) " +
                                "to the global device providers list (AppPlugins)...");

                    if (AppPlugins.TrackingDevicesList.TryGetValue(plugin.Metadata.Guid, out var existingDevice) &&
                        existingDevice.Version < new Version(plugin.Metadata.Version))
                    {
                        Logger.Info($"There is a ({plugin.Metadata.Name}, {plugin.Metadata.Guid}) " +
                                    $"loaded from \"{existingDevice.Location}\"" +
                                    "already in the tracking device plugins list (AppPlugins)! " +
                                    "However, its version is lower - replacing it with the newer one...");

                        AppPlugins.UnregisterDeviceWrappers(plugin.Metadata.Guid); // Remove
                    }

                    AppPlugins.DeviceProvidersList[plugin.Metadata.Guid] = plugin.Value;

                    // Capture the plugin's optional setup data (variant /
                    // family metadata, icon) and wizard availability now:
                    // the devices page and the configurator read both from
                    // the shared registries instead of the raw metadata
                    try
                    {
                        if (plugin.Metadata.CoreSetupData is not null &&
                            Activator.CreateInstance(plugin.Metadata.CoreSetupData) is ICoreSetupData setupData)
                            AppPlugins.DeviceSetupDataList[plugin.Metadata.Guid] = setupData;
                    }
                    catch (Exception ex)
                    {
                        Logger.Error($"Could not create the core setup data of " +
                                     $"({plugin.Metadata.Name}, {plugin.Metadata.Guid})! Message: {ex.Message}");
                    }

                    if (plugin.Metadata.SetupWizardProvider is not null)
                    {
                        AppPlugins.DeviceWizardProviders.Add(plugin.Metadata.Guid);

                        // Instantiate the wizard now: the modal host reads it
                        // from the registry when the user requests the wizard
                        try
                        {
                            if (Activator.CreateInstance(plugin.Metadata.SetupWizardProvider)
                                is ISetupWizardProvider wizardProvider)
                                AppPlugins.DeviceWizardProviderInstances[plugin.Metadata.Guid] =
                                    wizardProvider;
                        }
                        catch (Exception ex)
                        {
                            Logger.Error($"Could not create the setup wizard provider of " +
                                         $"({plugin.Metadata.Name}, {plugin.Metadata.Guid})! " +
                                         $"Message: {ex.Message}");
                        }
                    }

                    if (installerContext is not null)
                        try
                        {
                            Logger.Info(
                                $"Registering ({plugin.Metadata.Name}, {plugin.Metadata.Guid}), INSTALLER " +
                                "default root language resource context (AppPlugins)...");

                            Interfacing.Plugins.SetLocalizationResourcesRoot(
                                Path.Join(pluginFolder, "Strings"), installerGuid);

                            Logger.Info(
                                $"Overwriting ({plugin.Metadata.Name}, {plugin.Metadata.Guid}), INSTALLER " +
                                "'s localization host (IAmethystHost)...");

                            installerContext.Host = new CoreHost(installerGuid);
                        }
                        catch (Exception ex)
                        {
                            Logger.Error(ex);
                        }

                    // Set the device's string resources root to its provided folder
                    // (If it wants to change it, it's gonna need to do that after OnLoad anyway)
                    Logger.Info($"Registering ({plugin.Metadata.Name}, {plugin.Metadata.Guid}) " +
                                "default root language resource context (AppPlugins)...");
                    Interfacing.Plugins.SetLocalizationResourcesRoot(
                        Path.Join(pluginFolder, "Strings"), plugin.Metadata.Guid);

                    Logger.Info($"Telling ({plugin.Metadata.Name}, {plugin.Metadata.Guid}) " +
                                "this it's just been loaded into the core app domain...");
                    await plugin.Value.OnLoad(); // The provider creates its device(s) now

                    // Wrap every device exposed by this provider into the app registries,
                    // restore saved StaticOrManual serials via CreateDeviceAsync, and
                    // subscribe to DynamicHub CollectionChanged for runtime hot-plug.
                    await AppPlugins.AttachDeviceProviderAsync(
                        plugin.Metadata.Guid, plugin.Metadata.Name, pluginLocation,
                        new Version(plugin.Metadata.Version), pluginFolder, plugin.Value);

                    foreach (var deviceWrapper in AppPlugins.TrackingDevicesByKeys.Values
                                 .Where(d => string.Equals(d.Guid, plugin.Metadata.Guid, StringComparison.OrdinalIgnoreCase)))
                    {
                        var providerDevice = deviceWrapper.Device;
                        Logger.Info($"Device ({plugin.Metadata.Name}, {plugin.Metadata.Guid}) \n" +
                                    $"with the device class library dll at: {pluginLocation}\n" +
                                    $"provides discoverable properties:\nStatus: {providerDevice.DeviceStatus}\n" +
                                    $"- Status String: {providerDevice.DeviceStatusString}\n" +
                                    $"- Supports Flip: {providerDevice.IsFlipSupported}\n" +
                                    $"- Initialized: {providerDevice.IsInitialized}\n" +
                                    $"- Overrides Physics: {providerDevice.IsPhysicsOverrideEnabled}\n" +
                                    $"- Blocks Filtering: {providerDevice.IsPositionFilterBlockingEnabled}\n" +
                                    $"- Updates By Itself: {providerDevice.IsSelfUpdateEnabled}\n" +
                                    $"- Provides Prepended Joints: {providerDevice.TrackedJoints.Count}\n" +
                                    $"- Serial: {deviceWrapper.Serial}\n" +
                                    $"- DeviceKey: {deviceWrapper.DeviceKey}");
                    }

                    // Check if the loaded device is used as anything (AppData.Settings)
                    Logger.Info($"Checking if ({plugin.Metadata.Name}, {plugin.Metadata.Guid}) has any roles set...");
                    if (AppData.Settings.ConfiguredDevices.Any(record =>
                            string.Equals(record.PluginId, plugin.Metadata.Guid,
                                StringComparison.OrdinalIgnoreCase)))
                        Logger.Info($"({plugin.Metadata.Name}, {plugin.Metadata.Guid}) is used by a configured device instance!");
                    else
                        Logger.Info($"({plugin.Metadata.Name}, {plugin.Metadata.Guid}) does not serve any purpose :/");
                }
                catch (Exception e)
                {
                    // Add the device to the 'attempted' list, mark as unknown
                    Logger.Error($"Loading plugin ({plugin.Metadata.Name}, {plugin.Metadata.Guid}) " +
                                 "failed with a global outer caught exception. " +
                                 $"Provided exception Message: {e.Message}, Trace: {e.StackTrace}");

                    AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
                    {
                        Name = plugin.Metadata.Name,
                        Guid = plugin.Metadata.Guid,
                        PluginType = AppPlugins.PluginType.TrackingDevice,
                        Publisher = plugin.Metadata.Publisher,
                        Website = plugin.Metadata.Website,
                        UpdateEndpoint = plugin.Metadata.UpdateEndpoint,
                        Version = new Version(plugin.Metadata.Version),
                        Error = $"{e.Message}\n\n{e.StackTrace}",
                        Status = AppPlugins.PluginLoadError.Other
                    });
                }
            }

            // Check if we have enough plugins to run the app
            if (!AppPlugins.TrackingDevicesList.Any())
            {
                if (Debugger.IsAttached)
                {
                    Debug.WriteLine("No importable plugins found, Amethyst will use bult-in stub device plugins!");
                    AppPlugins.RegisterDeviceWrapper(AppPlugins.PrimaryDevice.Guid, AppPlugins.PrimaryDevice);
                }
                else
                {
                    Logger.Fatal(new CompositionException("No plugins (tracking devices) loaded! Shutting down..."));
                    Interfacing.Fail(Interfacing.LocalizedJsonString("/CrashHandler/Content/Crash/NoDevices"));
                }
            }

            Logger.Info("Registration of tracking device plugins has ended, there are " +
                        $"[{AppPlugins.TrackingDevicesList.Count}] valid plugins in total.");

            AppPlugins.TrackingDevicesList.ToList().ForEach(x => Logger.Info(
                $"Loaded a valid tracking provider ({{{x.Key}}}, \"{x.Value.Name}\")"));

            // Device instances now have their real serials: migrate the old
            // base/override GUID selection before any runtime config is built.
            AppData.Settings.MigrateLegacyDeviceConfiguration();

            // Loop over service catalog parts and compose
            foreach (var pluginCatalog in catalog.Catalogs)
            {
                var pCatalog = new AggregateCatalog();
                pCatalog.Catalogs.Add(pluginCatalog);

                using var container = new CompositionContainer(pCatalog,
                    CompositionOptions.DisableSilentRejection);

                Logger.Info($"Searching for tracking services (endpoint) plugins within {pluginCatalog}...");
                var devicePlugins = container.GetExports<IServiceEndpoint, IPluginMetadata>().ToList();

                Logger.Info($"Found {devicePlugins.Count} potentially valid exported plugin parts...");
                if (devicePlugins.Count <= 0)
                {
                    Logger.Info("Skipping this catalog part as it doesn't contain any usable plugins!");
                    continue; // Skip composing this plugin, it won't do any good!
                }

                var plugin = devicePlugins.First();
                Logger.Info($"Preparing exports for ({plugin.Metadata.Name}, {plugin.Metadata.Guid})...");

                try
                {
                    AmethystPluginHost = new PluginHost(plugin.Metadata.Guid);
                    container.ComposeParts(this);

                    Logger.Info($"Parsing ({plugin.Metadata.Name}, {plugin.Metadata.Guid})...");

                    // Skip debug-only plugins (the sample) in release builds
                    if (AppPlugins.IsPluginBlockedInThisBuild(plugin.Metadata.Guid))
                    {
                        Logger.Warn($"({plugin.Metadata.Name}, {plugin.Metadata.Guid}) is a debug-only " +
                                    "sample plugin, and this is a release build: discarding it!");
                        continue;
                    }

                    // Check the plugin GUID against others loaded, INVALID and null
                    if (string.IsNullOrEmpty(plugin.Metadata.Guid) || plugin.Metadata.Guid == "INVALID" ||
                        (AppPlugins.ServiceEndpointsList.TryGetValue(plugin.Metadata.Guid,
                             out var alreadyExistingService) &&
                         alreadyExistingService.Version >= new Version(plugin.Metadata.Version)))
                    {
                        // Add the device to the 'attempted' list, mark as duplicate
                        AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
                        {
                            Name = plugin.Metadata.Name,
                            Guid = plugin.Metadata.Guid,
                            PluginType = AppPlugins.PluginType.ServiceEndpoint,
                            Publisher = plugin.Metadata.Publisher,
                            Website = plugin.Metadata.Website,
                            UpdateEndpoint = plugin.Metadata.UpdateEndpoint,
                            Version = new Version(plugin.Metadata.Version),
                            Status = AppPlugins.PluginLoadError.BadOrDuplicateGuid
                        });

                        Logger.Error(new DuplicateNameException($"({plugin.Metadata.Name}, {plugin.Metadata.Guid}) " +
                                                                "has a duplicate GUID value to another plugin, discarding it!"));
                        continue; // Give up on this one :(
                    }

                    // Check the plugin GUID against the ones we need to skip
                    if (AppData.Settings.DisabledPluginIds.Contains(plugin.Metadata.Guid))
                    {
                        // Add the device to the 'attempted' list, mark as duplicate
                        AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
                        {
                            Name = plugin.Metadata.Name,
                            Guid = plugin.Metadata.Guid,
                            PluginType = AppPlugins.PluginType.ServiceEndpoint,
                            Publisher = plugin.Metadata.Publisher,
                            Website = plugin.Metadata.Website,
                            UpdateEndpoint = plugin.Metadata.UpdateEndpoint,
                            Version = new Version(plugin.Metadata.Version),
                            Status = AppPlugins.PluginLoadError.LoadingSkipped
                        });

                        Logger.Error($"({plugin.Metadata.Name}, {plugin.Metadata.Guid}) " +
                                     "is requested to be skipped (via GUID), discarding it!");
                        continue; // Give up on this one :(
                    }

                    try
                    {
                        Logger.Info($"Trying to load ({plugin.Metadata.Name}, {plugin.Metadata.Guid})...");
                        Logger.Info($"Result: {plugin.Value}"); // Load the plugin
                    }
                    catch (CompositionException e)
                    {
                        Logger.Error($"Loading plugin ({plugin.Metadata.Name}, {plugin.Metadata.Guid}) " +
                                     "failed with a local (plugin-wise) MEF exception: " +
                                     $"Message: {e.Message}\nErrors occurred: {e.Errors}\n" +
                                     $"Possible causes: {e.RootCauses}\nTrace: {e.StackTrace}");

                        // Add the device to the 'attempted' list, mark as possibly missing deps
                        AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
                        {
                            Name = plugin.Metadata.Name,
                            Guid = plugin.Metadata.Guid,
                            PluginType = AppPlugins.PluginType.ServiceEndpoint,
                            Publisher = plugin.Metadata.Publisher,
                            Website = plugin.Metadata.Website,
                            UpdateEndpoint = plugin.Metadata.UpdateEndpoint,
                            Version = new Version(plugin.Metadata.Version),
                            Error = e.UnwrapCompositionException().Message,
                            Status = AppPlugins.PluginLoadError.NoPluginDependencyDll
                        });
                        continue; // Give up on this one :(
                    }
                    catch (Exception e)
                    {
                        Logger.Error($"Loading plugin ({plugin.Metadata.Name}, {plugin.Metadata.Guid}) " +
                                     "failed with an exception, probably some of its dependencies are missing. " +
                                     $"Message: {e.Message}, Trace: {e.StackTrace}");

                        // Add the device to the 'attempted' list, mark as unknown
                        AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
                        {
                            Name = plugin.Metadata.Name,
                            Guid = plugin.Metadata.Guid,
                            PluginType = AppPlugins.PluginType.ServiceEndpoint,
                            Publisher = plugin.Metadata.Publisher,
                            Website = plugin.Metadata.Website,
                            UpdateEndpoint = plugin.Metadata.UpdateEndpoint,
                            Version = new Version(plugin.Metadata.Version),
                            Error = e.Message,
                            Status = AppPlugins.PluginLoadError.Other
                        });
                        continue; // Give up on this one :(
                    }

                    // It must be good if we're somehow still here
                    var pluginLocation = Assembly.GetAssembly(plugin.Value.GetType()).Location;
                    var pluginFolder = Directory.GetParent(pluginLocation).FullName;

                    // Add the device to the global device list, add the plugin folder path
                    Logger.Info($"Adding ({plugin.Metadata.Name}, {plugin.Metadata.Guid}) " +
                                "to the global service endpoints plugins list (AppPlugins)...");

                    if (AppPlugins.ServiceEndpointsList.TryGetValue(plugin.Metadata.Guid, out var existingDevice) &&
                        existingDevice.Version < new Version(plugin.Metadata.Version))
                    {
                        Logger.Info($"There is a ({plugin.Metadata.Name}, {plugin.Metadata.Guid}) " +
                                    $"loaded from \"{existingDevice.Location}\"" +
                                    "already in the service endpoints plugins list (AppPlugins)! " +
                                    "However, it's version is lower - replacing it with the newer one...");

                        AppPlugins.ServiceEndpointsList.Remove(plugin.Metadata.Guid); // Remove
                    }

                    AppPlugins.ServiceEndpointsList.Add(plugin.Metadata.Guid, new ServiceEndpoint(
                        plugin.Metadata.Name, plugin.Metadata.Guid, pluginLocation,
                        new Version(plugin.Metadata.Version), plugin.Value)
                    {
                        LocalizationResourcesRoot = (new LocalisationFileJson(),
                            Path.Join(pluginFolder, "Strings"))
                    });

                    // Prepare a null context for instantiation
                    IDependencyInstaller installerContext = null;

                    try
                    {
                        using var mlc = ModuleAssemblyLoadContext.CreateMetadataLoadContext(pluginLocation);
                        var metadataContext = mlc.LoadFromAssemblyPath(pluginLocation);

                        // Find the plugin export, if exists
                        var placeholderGuid = Guid.NewGuid().ToString().ToUpper();
                        var result = metadataContext.ExportedTypes.FirstOrDefault(x => x.CustomAttributes
                            .Any(export => export.ConstructorArguments.FirstOrDefault().Value?.ToString() is "Guid"));

                        // Check whether the plugin defines a dependency installer
                        if (result?.GetMetadata<Type>("DependencyInstaller") is not null)
                            try
                            {
                                var contextResult = new ModuleAssemblyLoadContext(pluginLocation)
                                    .LoadFromAssemblyPath(pluginLocation)
                                    .GetType(result.GetMetadata<Type>(
                                        "DependencyInstaller")?.FullName ?? string.Empty, true);

                                // Instantiate the installer and capture it for the outer scope
                                installerContext = contextResult.Instantiate<IDependencyInstaller>();
                            }
                            catch (Exception ex)
                            {
                                Logger.Error(ex);
                            }

                        // Check whether the plugin defines a dependency installer
                        // ReSharper disable once InvertIf | Metadata already checked
                        if (installerContext is not null)
                            try
                            {
                                // Set the device's string resources root to its provided folder
                                // (If it wants to change it, it's gonna need to do that after OnLoad anyway)
                                Logger.Info(
                                    $"Registering ({plugin.Metadata.Name}, {plugin.Metadata.Guid}), INSTALLER " +
                                    "default root language resource context (AppPlugins)...");

                                Interfacing.Plugins.SetLocalizationResourcesRoot(
                                    Path.Join(pluginFolder, "Strings"),
                                    $"{result.GetMetadata("Guid", $"{placeholderGuid}")}");

                                Logger.Info(
                                    $"Overwriting ({plugin.Metadata.Name}, {plugin.Metadata.Guid}), INSTALLER " +
                                    "'s localization host (IAmethystHost)...");

                                // Allow the installer to use Amethyst APIs
                                installerContext.Host =
                                    new CoreHost($"{result.GetMetadata("Guid", $"{placeholderGuid}")}");
                            }
                            catch (Exception ex)
                            {
                                Logger.Error(ex);
                            }
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(ex);
                    }

                    // Set the device's string resources root to its provided folder
                    // (If it wants to change it, it's gonna need to do that after OnLoad anyway)
                    Logger.Info($"Registering ({plugin.Metadata.Name}, {plugin.Metadata.Guid}) " +
                                "default root language resource context (AppPlugins)...");
                    Interfacing.Plugins.SetLocalizationResourcesRoot(
                        Path.Join(pluginFolder, "Strings"), plugin.Metadata.Guid);

                    Logger.Info($"Telling ({plugin.Metadata.Name}, {plugin.Metadata.Guid}) " +
                                "this it's just been loaded into the core app domain...");
                    await plugin.Value.OnLoad(); // Call the OnLoad handler for the first time

                    Logger.Info($"Service ({plugin.Metadata.Name}, {plugin.Metadata.Guid}) \n" +
                                $"with the device class library dll at: {pluginLocation}\n" +
                                $"provides discoverable properties:\nStatus: {plugin.Value.ServiceStatus}\n" +
                                $"- Status String: {plugin.Value.ServiceStatusString}\n" +
                                $"- Supports manual calibration: {plugin.Value.ControllerInputActions != null}\n" +
                                $"- Supports automatic calibration: {plugin.Value.HeadsetPose != null}\n" +
                                $"- Needs to be restarted on changed: {plugin.Value.IsRestartOnChangesNeeded}\n" +
                                $"- Additional Supported Trackers: {plugin.Value.AdditionalSupportedTrackerTypes.ToList()}");

                    // Add the device to the 'attempted' list, mark as all fine
                    Logger.Info($"Adding ({plugin.Metadata.Name}, {plugin.Metadata.Guid}) " +
                                "to the load-attempted device plugins list (AppPlugins)...");
                    AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
                    {
                        Name = plugin.Metadata.Name,
                        Guid = plugin.Metadata.Guid,
                        PluginType = AppPlugins.PluginType.ServiceEndpoint,
                        Publisher = plugin.Metadata.Publisher,
                        Website = plugin.Metadata.Website,
                        UpdateEndpoint = plugin.Metadata.UpdateEndpoint,
                        Version = new Version(plugin.Metadata.Version),
                        Folder = pluginFolder,
                        Status = AppPlugins.PluginLoadError.NoError,
                        DependencyInstaller = installerContext
                    });

                    // Check if the loaded device is used as anything (AppData.Settings)
                    Logger.Info($"Checking if ({plugin.Metadata.Name}, {plugin.Metadata.Guid}) has any roles set...");
                    Logger.Info($"({plugin.Metadata.Name}, {plugin.Metadata.Guid}) " +
                                $"{(AppData.Settings.ServiceEndpointPluginId == plugin.Metadata.Guid ? "is the selected service!" : "does not serve any purpose :/")}");

                    // Check and use service's provided [freeze] action handlers
                    if (AppData.Settings.ServiceEndpointPluginId == plugin.Metadata.Guid &&
                        plugin.Value.ControllerInputActions?.TrackingFreezeToggled is not null)
                        plugin.Value.ControllerInputActions.TrackingFreezeToggled += Main.FreezeActionToggled;

                    // Check and use service's provided [flip] action handlers
                    if (AppData.Settings.ServiceEndpointPluginId == plugin.Metadata.Guid &&
                        plugin.Value.ControllerInputActions?.SkeletonFlipToggled is not null)
                        plugin.Value.ControllerInputActions.SkeletonFlipToggled += Main.FlipActionToggled;
                }
                catch (Exception e)
                {
                    // Add the device to the 'attempted' list, mark as unknown
                    Logger.Error($"Loading plugin ({plugin.Metadata.Name}, {plugin.Metadata.Guid}) " +
                                 "failed with a global outer caught exception. " +
                                 $"Provided exception Message: {e.Message}, Trace: {e.StackTrace}");

                    AppPlugins.LoadAttemptedPluginsList.Add(new LoadAttemptedPlugin
                    {
                        Name = plugin.Metadata.Name,
                        Guid = plugin.Metadata.Guid,
                        PluginType = AppPlugins.PluginType.ServiceEndpoint,
                        Publisher = plugin.Metadata.Publisher,
                        Website = plugin.Metadata.Website,
                        UpdateEndpoint = plugin.Metadata.UpdateEndpoint,
                        Version = new Version(plugin.Metadata.Version),
                        Error = $"{e.Message}\n\n{e.StackTrace}",
                        Status = AppPlugins.PluginLoadError.Other
                    });
                }
            }

            // Check if we have enough plugins to run the app
            if (AppPlugins.ServiceEndpointsList.Count < 1)
            {
                if (Debugger.IsAttached)
                {
                    Debug.WriteLine("No importable plugins found, Amethyst will use bult-in stub service plugins!");
                    AppPlugins.ServiceEndpointsList.Add(AppPlugins.CurrentServiceEndpoint.Guid,
                        AppPlugins.CurrentServiceEndpoint);
                }
                else
                {
                    Logger.Fatal(new CompositionException("No plugins (service endpoints) loaded! Shutting down..."));
                    Interfacing.Fail(Interfacing.LocalizedJsonString("/CrashHandler/Content/Crash/NoServices"));
                }
            }

            Logger.Info("Registration of service endpoint plugins has ended, there are " +
                        $"[{AppPlugins.ServiceEndpointsList.Count}] valid plugins in total.");

            AppPlugins.ServiceEndpointsList.ToList().ForEach(x => Logger.Info(
                $"Loaded a valid service endpoint ({{{x.Key}}}, \"{x.Value.Name}\")"));
        }
        catch (CompositionException e)
        {
            Logger.Error("Loading plugins failed with a global MEF exception: " +
                         $"Message: {e.Message}\nErrors occurred: {e.Errors}\n" +
                         $"Possible causes: {e.RootCauses}\nTrace: {e.StackTrace}");
        }

        post_load:

        // Ensure built-in Tracking Relay defaults, profiles, and provider are registered
        AppData.Settings.EnsureRelayDefaults();
        TrackingProfileManager.EnsureBuiltInProfiles();

        RelayManager.Instance.IsSenderMode = () => Interfacing.IsRelaySenderMode;
        RelayManager.Instance.GetSenderSettings = () => AppData.Settings.RelaySender;
        RelayManager.Instance.GetConnections = () => AppData.Settings.RelayConnections;
        RelayManager.Instance.SaveSettings = () => AppData.Settings.SaveSettings();
        RelayManager.Instance.ReceiverProvider.OnRemoteDeviceDiscovered = remote =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (Interfacing.IsRelaySenderMode || remote is null)
                    return;

                var deviceKey = $"{RelayReceiverProvider.PluginGuid}::{remote.Serial}";
                var wrapper = AppPlugins.GetDeviceByKeyOrGuid(deviceKey);
                if (wrapper is null)
                    return;

                AppData.Settings.ConfigureDevice(wrapper, activate: true);
                AppData.Settings.SaveSettings();
                DevicesPageViewModel.NotifyExternalChange();
            });
        };
        RelayRemoteDevice.SettingsViewFactory = device => new Amethyst.Controls.Relay.RelayRemoteDeviceSettingsControl(device);
        await RelayManager.Instance.RegisterBuiltInProviderAsync();

        // Try reading the default config
        Logger.Info("Checking out the default configuration settings...");

        // Validate the saved service plugin guid
        Logger.Info("Checking if the saved service endpoint exists in loaded plugins...");
        if (!AppPlugins.ServiceEndpointsList.ContainsKey(AppData.Settings.ServiceEndpointPluginId))
        {
            if (!string.IsNullOrEmpty(DefaultSettings.ServiceEndpoint) && // Check the guid first
                AppPlugins.ServiceEndpointsList.ContainsKey(DefaultSettings.ServiceEndpoint))
            {
                Logger.Info($"The selected service endpoint ({AppData.Settings.ServiceEndpointPluginId}) is invalid! " +
                            $"Resetting it to the default one selected in defaults: ({DefaultSettings.ServiceEndpoint})!");
                AppData.Settings.ServiceEndpointPluginId = DefaultSettings.ServiceEndpoint;
            }
            else
            {
                Logger.Info($"The default service endpoint ({AppData.Settings.ServiceEndpointPluginId}) is invalid! " +
                            $"Resetting it to the first one: ({AppPlugins.ServiceEndpointsList.First().Key})!");
                AppData.Settings.ServiceEndpointPluginId = AppPlugins.ServiceEndpointsList.First().Key;
            }
        }

        if (Interfacing.IsRelaySenderMode)
        {
            Logger.Info("Starting in Tracking Relay Sender mode; skipping service endpoint initialization...");
            await RelayManager.Instance.SyncModeAsync();
        }
        else
        {
            // Priority: Connect to the tracking service
            Logger.Info("Initializing the selected service endpoint...");
            await AppPlugins.CurrentServiceEndpoint.Initialize();

            // Attach the endpoint's RawDevicesTap DynamicHub (if IPoseInterceptSink is implemented)
            AppPlugins.SyncEndpointRawDevicesTap();

            Logger.Info("Checking the selected service endpoint...");
            Interfacing.ServiceEndpointSetup();

            await RelayManager.Instance.SyncModeAsync();
        }

        // Validate the saved device configuration: persistent records
        // survive unavailable plugins (the wrapper resolves once the
        // device comes back), so only the still-loaded instances enter
        // the runtime here.
        // Also reconcile placeholder Guided Setup records where Serial == PluginId
        // (created before the device plugin was instantiated) to the real loaded Serial.
        Logger.Info("Checking the configured device instances against loaded plugins...");
        var reconciledAny = false;
        var stalePlaceholders = new List<ConfiguredDeviceRecord>();
        foreach (var record in AppData.Settings.ConfiguredDevices.ToList())
        {
            var resolved = AppPlugins.GetDeviceByKeyOrGuid(record.DeviceKey);
            var isPlaceholderSerial = string.Equals(record.Serial, record.PluginId, StringComparison.OrdinalIgnoreCase);
            var isSingleDeviceProvider = AppPlugins.DeviceProvidersList.TryGetValue(record.PluginId, out var recProvider) &&
                                         !recProvider.SupportsMultipleDevices;
            if (resolved is null && (isPlaceholderSerial || isSingleDeviceProvider))
            {
                var matched = AppPlugins.TrackingDevicesList.Values
                    .FirstOrDefault(d => string.Equals(d.Guid, record.PluginId, StringComparison.OrdinalIgnoreCase));
                if (matched is not null)
                {
                    var oldKey = record.DeviceKey;
                    var newKey = matched.DeviceKey;
                    var existingReal = AppData.Settings.ConfiguredDevices.FirstOrDefault(r =>
                        !ReferenceEquals(r, record) &&
                        string.Equals(r.DeviceKey, newKey, StringComparison.OrdinalIgnoreCase));

                    if (existingReal is not null)
                    {
                        stalePlaceholders.Add(record);
                    }
                    else
                    {
                        record.Serial = matched.Serial;
                        record.HardwareSerial ??= matched.HardwareSerial;
                    }

                    foreach (var profile in AppData.Settings.Profiles)
                    {
                        if (profile.ActiveDeviceKeys.Remove(oldKey))
                            profile.ActiveDeviceKeys.Add(newKey);
                    }

                    if (AppData.Settings.Calibrations.Remove(oldKey, out var oldCal) &&
                        !AppData.Settings.Calibrations.ContainsKey(newKey))
                    {
                        AppData.Settings.Calibrations[newKey] = oldCal;
                    }

                    resolved = matched;
                    reconciledAny = true;
                    Logger.Info($"Reconciled Guided Setup placeholder device key ({oldKey}) -> ({newKey}).");
                }
            }

            Logger.Info(resolved is null
                ? $"The configured device ({record.DeviceKey}) is not loaded right now; " +
                  "its record will be kept and re-resolved once it returns."
                : $"The configured device ({record.DeviceKey}) resolved to ({resolved.Name}).");
        }

        if (stalePlaceholders.Count > 0)
            foreach (var stale in stalePlaceholders)
                AppData.Settings.ConfiguredDevices.Remove(stale);

        if (reconciledAny)
            AppData.Settings.SaveSettings();

        // First-run / broken-config fallback: if no active configured device
        // resolved to a loaded plugin (except in Relay Sender mode where an empty
        // sender list is valid), activate a fallback device WITHOUT deleting the
        // user's existing unresolved ConfiguredDevices or calibrations.
        var isRelaySenderProfile = AppData.Settings.ActiveProfile?.IsRelaySender == true;
        if (!isRelaySenderProfile && AppPlugins.ActiveDevices().Count < 1)
        {
            Logger.Warn(AppData.Settings.ConfiguredDevices.Count < 1
                ? "No configured device instances found! Applying the first-run default..."
                : "None of the active configured devices resolved to a loaded plugin! Falling back without deleting saved records...");

            // Prefer any already-configured device that IS loaded right now
            var fallbackDevice = AppData.Settings.ConfiguredDevices
                .Select(r => AppPlugins.GetDeviceByKeyOrGuid(r.DeviceKey))
                .FirstOrDefault(d => d is not null && d.TrackedJoints.Count > 0);

            if (fallbackDevice is null && !string.IsNullOrEmpty(DefaultSettings.TrackingDevice))
            {
                var candidate = AppPlugins.GetDevice(DefaultSettings.TrackingDevice).Device;
                if (candidate is not null && candidate.TrackedJoints.Count > 0)
                    fallbackDevice = candidate;
            }

            fallbackDevice ??= AppPlugins.TrackingDevicesList.Values
                .FirstOrDefault(device => device.TrackedJoints.Count > 0, null);

            if (fallbackDevice is not null)
            {
                Logger.Info($"Activating fallback tracking device: ({fallbackDevice.Name}, {fallbackDevice.DeviceKey})!");
                AppData.Settings.ConfigureDevice(fallbackDevice, activate: true);
                AppData.Settings.SaveSettings();
            }
            else
            {
                Logger.Warn("No tracking device could be configured automatically; " +
                            "the devices page (or the setup wizard) will guide the selection instead.");
            }
        }

        // Initialize the configured device instances now, through the
        // shared device lifecycle (Models/DeviceLifecycleManager.cs): the
        // shell consumer queues the wrapper's Initialize, which also
        // wires the TrackedJoints.CollectionChanged repair handler.
        Logger.Info("Initializing the configured device instances...");
        foreach (var device in AppPlugins.ActiveDevices())
        {
            Logger.Info($"Initializing the configured device ({device.Name}, {device.Guid})...");
            AppTrackingRuntime.App.EnsureDeviceActive(device);
            if (!await AppTrackingRuntime.App.WaitForDeviceInitializedAsync(
                    device, TimeSpan.FromSeconds(15)))
                Logger.Warn($"Device ({device.Name}, {device.Guid}) did not finish initializing in time; " +
                            "its status will be surfaced on the devices page.");
        }

        Logger.Info("Checking application settings config for loaded plugins...");
        AppData.Settings.CheckSettings();

        Logger.Info("Pushing control pages the global collection...");
        Shared.Main.Pages =
        [
            ("general", typeof(General)),
            ("settings", typeof(Settings)),
            ("devices", typeof(Devices)),
            ("info", typeof(Info)),
            ("plugins", typeof(Plugins))
        ];

        Logger.Info("Registering a detached binary semaphore " +
                    $"reload handler for '{GetType().FullName}'...");

        // Reload watchdog
        _ = Task.Run(() =>
        {
            Shared.Events.ReloadMainWindowEvent =
                new ManualResetEvent(false);

            while (true)
            {
                // Wait for a reload signal (blocking)
                Shared.Events.ReloadMainWindowEvent.WaitOne();

                // Reload & restart the waiting loop
                if (_mainPageLoadedOnce)
                    Dispatcher.UIThread.Post(MainGrid_LoadedHandler);

                // Rebuild devices' settings
                // (Trick the device into rebuilding its interface)
                AppPlugins.TrackingDevicesList.ReloadAll();

                Shared.Events.ReloadInfoBarsEvent?.Invoke(this, EventArgs.Empty);
                Shared.Events.ReloadMainWindowEvent.Reset(); // Reset the event
            }
        });

        // Refresh watchdog
        _ = Task.Run(() =>
        {
            Shared.Events.RefreshMainWindowEvent =
                new ManualResetEvent(false);

            while (true)
            {
                // Wait for a reload signal (blocking)
                Shared.Events.RefreshMainWindowEvent.WaitOne();

                // Reload & restart the waiting loop
                if (_mainPageLoadedOnce)
                    Dispatcher.UIThread.Post(() =>
                    {
                        OnPropertyChanged();
                        Context?.Refresh();
                    });

                // Reset the event
                Shared.Events.RefreshMainWindowEvent.Reset();
            }
        });

        // Update the UI
        AppPlugins.UpdateTrackingDevicesInterface();

        // Send a non-dismissible tip about reloading the app
        static void OnWatcherOnChanged(object o, FileSystemEventArgs fileSystemEventArgs)
        {
            Dispatcher.UIThread.Post(() =>
            {
                Logger.Info("Device plugin tree has changed, you need to reload!");
                Logger.Info($"What happened: {fileSystemEventArgs.ChangeType}");
                Logger.Info($"Where: {fileSystemEventArgs.FullPath} ({fileSystemEventArgs.Name})");

                Shared.Main.ReloadInfoBar.IsOpen = true;
            });
        }

        if (Directory.Exists(Path.Combine(Interfacing.ProgramLocation.DirectoryName, "Plugins")))
        {
            // Setup device change watchdog : local devices
            _localPluginWatcher?.Dispose();
            _localPluginWatcher = new FileSystemWatcher
            {
                Path = Path.Combine(Interfacing.ProgramLocation.DirectoryName, "Plugins"),
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.DirectoryName,
                Filter = "*.dll",
                IncludeSubdirectories = true,
                EnableRaisingEvents = true
            };

            // Add event handlers : local
            _localPluginWatcher.Changed += OnWatcherOnChanged;
            _localPluginWatcher.Created += OnWatcherOnChanged;
            _localPluginWatcher.Deleted += OnWatcherOnChanged;
            _localPluginWatcher.Renamed += OnWatcherOnChanged;
        }

        // Check settings once again and save
        AppSettings.DoNotSaveSettings = false;
        AppData.Settings.CheckSettings();
        AppData.Settings.SaveSettings();

        // Notify of the setup end
        _mainPageInitFinished = true;
        Shared.Main.MainWindowLoaded = true;

        Logger.OnLogMessage = null;
    }

    public double BoolToOpacity(bool v)
    {
        return v ? 1.0 : 0.0;
    }

    private void MainGrid_Loaded(object sender, RoutedEventArgs e)
    {
        if (!_mainPageInitFinished) return; // Don't care

        // Apply saved application theme
        if (Application.Current is not null)
        {
            Application.Current.RequestedThemeVariant = AppData.Settings.AppTheme switch
            {
                1 => ThemeVariant.Dark,
                2 => ThemeVariant.Light,
                _ => ThemeVariant.Default
            };
        }

        // Execute the handler
        MainGrid_LoadedHandler();

        // Register a theme watchdog
        NavView.ActualThemeVariantChanged += MainWindow_ActualThemeChanged;

        // Show the testing notice
        if (!_mainPageLoadedOnce && !Debugger.IsAttached)
            _ = new ContentDialog()
            {
                DefaultButton = ContentDialogButton.Close,
                IsPrimaryButtonEnabled = false,
                IsSecondaryButtonEnabled = false,
                CloseButtonText = "Ok",
                Content = new Grid()
                {
                    MaxHeight = 550,
                    Margin = new Thickness(0, -40, 0, 0),
                    VerticalAlignment = VerticalAlignment.Stretch,
                    RowDefinitions = { new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Star), },
                    Children =
                    {
                        new TextBlock() { Text = "Amethyst 2.0 Technical Preview", FontSize = 30, Margin = new Thickness(0, 0, 0, 20) }.InGrid(0),
                        new TextBlock()
                        {
                            FontSize = 16,
                            MaxHeight = 450,
                            TextWrapping = TextWrapping.Wrap,
                            Text = "This is a testing build of Amethyst 2.0, currently being dragged through the Avalonia porting process.\n\n" +
                                   "Things will break. Some of them already have. That’s normal.\n\n" +
                                   "If (when) you find something that doesn't work:\n" +
                                   "• Report it directly to the me (meruune/akaya) or\n" +
                                   "• Post it on the Discord server, preferably pinging a team member\n\n" +
                                   "Please:\n" +
                                   "• Check and toggle everything you can\n" +
                                   "• Test edge cases and invalid data inputs\n" +
                                   "• Try to break stuff, if you feel like it\n\n" +
                                   "By continuing, you acknowledge that this is an unstable test build. Please confirm, and report any issues you encounter.\n\n" +
                                   "Thank you for helping shape the new Amethyst! 💜",
                        }.InGrid(1)
                    }
                }
            }.ShowAsync();

        // Mark as loaded
        _mainPageLoadedOnce = true;
    }

    private SolidColorBrush ResolveThemeBrush(string key)
    {
        if (this.TryFindResource(key, ActualThemeVariant, out var result))
        {
            if (result is SolidColorBrush scb) return scb;
            if (result is ISolidColorBrush iscb) return new SolidColorBrush(iscb.Color);
            if (result is Color c) return new SolidColorBrush(c);
        }

        return new SolidColorBrush(Colors.Gray);
    }

    private void MainWindow_ActualThemeChanged(object o, EventArgs eventArgs)
    {
        Interfacing.ActualTheme = NavView.ActualThemeVariant;

        Shared.Main.AttentionBrush = ResolveThemeBrush("SystemFillColorAttentionBrush");
        Shared.Main.NeutralBrush = ResolveThemeBrush("SystemFillColorNeutralBrush");
        Shared.Main.CriticalBrush = ResolveThemeBrush("SystemFillColorCriticalBrush");
        Shared.Main.PrimaryBrush = ResolveThemeBrush("TextFillColorPrimaryBrush");

        // Request page reloads
        Shared.Events.RequestInterfaceReload();

        // Reload plugins' interfaces
        AppPlugins.TrackingDevicesList.ReloadAll();
        AppPlugins.ServiceEndpointsList.ReloadAll();

        OnPropertyChanged(); // Reload all
        Context?.Refresh();
        ReloadNavigationIcons();
    }

    private void MainGrid_LoadedHandler()
    {
        OnPropertyChanged(); // All
        Context?.Refresh();
        ReloadNavigationIcons();
    }

    private void ReloadNavigationIcons()
    {
        Shared.Main.ReloadNavigationIcons();

        HelpIcon.Foreground = Shared.Main.NeutralBrush;
        HelpIcon.Symbol = Symbol.QuestionCircle;
    }

    private async Task CheckUpdates(TimeSpan? delay = null)
    {
        // Attempt only after init
        if (!_mainPageInitFinished) return;

        // Check if we're midway updating
        if (Interfacing.UpdatingNow) return;

        await Task.Delay(delay ?? TimeSpan.Zero);

        // Don't check if found
        if (!Interfacing.UpdateFound)
        {
            // Check now
            Interfacing.UpdateFound = false;

            // Check for updates : Lang
            try
            {
                using var client = new RestClient();
                var getDocsLanguages = "en";

                // Language
                try
                {
                    Logger.Info("Checking available languages... [GET]");
                    var response = await client.ExecuteGetAsync("https://docs.k2vr.tech/shared/locales.json");
                    getDocsLanguages = response.Content ?? "en";
                }
                catch (Exception e)
                {
                    Logger.Error(new Exception($"Error getting the language info! Message: {e.Message}"));
                    Logger.Error(e); // Log the actual exception in the next message
                }

                // Language
                try
                {
                    if (!string.IsNullOrEmpty(getDocsLanguages))
                    {
                        // Parse the loaded json
                        var jsonRoot = JObject.Parse(getDocsLanguages);

                        // Check if the resource root is fine & the language code exists
                        Interfacing.DocsLanguageCode = AppData.Settings.AppLanguage;

                        if (!jsonRoot.ContainsKey(Interfacing.DocsLanguageCode))
                        {
                            Logger.Info("Docs do not contain a language with code " +
                                        $"\"{Interfacing.DocsLanguageCode}\", falling back to \"en\" (English)!");
                            Interfacing.DocsLanguageCode = "en";
                        }
                    }
                    else
                    {
                        Logger.Error(new NoNullAllowedException("Language-check failed, the string was empty."));
                    }
                }
                catch (Exception e)
                {
                    Logger.Error(new Exception($"Error updating the language info! Message: {e.Message}"));
                    Logger.Error(e); // Log the actual exception in the next message
                }
            }
            catch (Exception e)
            {
                Logger.Error($"Update failed, an exception occurred. Message: {e.Message}");
                Logger.Error(e); // Log the actual exception in the next message
            }

            // Check for updates : Notices
            try
            {
                // Data
                try
                {
                    Logger.Info("Checking available notices... [GET]");
                    var notice = JsonConvert.DeserializeObject<NoticeInfo>((await new RestClient().ExecuteGetAsync(
                        "https://github.com/KinectToVR/Amethyst/releases/latest/download/NoticeInfo.json")).Content!)!;

                    // Parse the loaded json
                    if (!notice.IsValid) return;

                    // Show the notice if available
                    Shared.Main.NoticeInfoBar.Title = notice.Title;
                    Shared.Main.NoticeInfoBar.Message = notice.Content;
                    Shared.Main.NoticeInfoBar.Closable = notice.Closable;
                    Shared.Main.NoticeInfoBar.Severity = (InfoBarSeverity)notice.Severity;

                    if (!string.IsNullOrEmpty(notice.ButtonText))
                    {
                        Shared.Main.NoticeInfoBar.ActionContent = notice.ButtonText;
                        Shared.Main.NoticeInfoBar.Action = async void () =>
                        {
                            try
                            {
                                await Launcher.LaunchUriAsync(new Uri(notice.ButtonLink));
                            }
                            catch (Exception)
                            {
                                // ignored
                            }

                            Dispatcher.UIThread.Post(() =>
                            {
                                Shared.Main.NoticeInfoBar.IsOpen = false;
                            });
                        };
                    }

                    // Finally show the notice
                    Shared.Main.NoticeInfoBar.IsOpen = true;
                }
                catch (Exception)
                {
                    // ignored
                }
            }
            catch (Exception)
            {
                // ignored
            }
        }

        // Check for plugin updates
        await Parallel.ForEachAsync(AppPlugins.LoadAttemptedPluginsList,
            async (x, _) => await x.CheckUpdates());
    }

    private void InitializerTeachingTip_ActionButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        // Dismiss the current tip
        Shared.TeachingTips.MainPage.InitializerTeachingTip.IsOpen = false;
        Interfacing.IsNuxPending = false;

        // Just dismiss the tip
        Shared.Main.InterfaceBlockerGrid.Opacity = 0.0;
        Shared.Main.InterfaceBlockerGrid.IsHitTestVisible = false;
    }

    private void InitializerTeachingTip_CloseButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        // Dismiss the current tip
        Shared.TeachingTips.MainPage.InitializerTeachingTip.IsOpen = false;

        // Navigate to the general page
        Shared.Main.MainNavigationView.SelectedItem =
            Shared.Main.MainNavigationView.MenuItems[0];

        Shared.Main.NavigateToPage("general",
            new EntranceNavigationTransitionInfo());

        // Show the next tip (general page)
        Shared.TeachingTips.GeneralPage.ToggleTrackersTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        Shared.TeachingTips.GeneralPage.ToggleTrackersTeachingTip.IsOpen = true;
    }

    private async void NavView_Loaded(object sender, RoutedEventArgs e)
    {
        if (!_mainPageInitFinished) return; // Don't care
        Interfacing.ActualTheme = NavView.ActualThemeVariant;

        Shared.Main.AttentionBrush = ResolveThemeBrush("SystemFillColorAttentionBrush");
        Shared.Main.NeutralBrush = ResolveThemeBrush("SystemFillColorNeutralBrush");
        Shared.Main.CriticalBrush = ResolveThemeBrush("SystemFillColorCriticalBrush");
        Shared.Main.PrimaryBrush = ResolveThemeBrush("TextFillColorPrimaryBrush");

        // NavView doesn't load any page by default, so load home page
        NavView.SelectedItem = NavView.MenuItems[0];

        // If navigation occurs on SelectionChanged, then this isn't needed.
        // Because we use ItemInvoked to navigate, we need to call Navigate
        // here to load the home page.
        Shared.Main.NavigateToPage("general", new EntranceNavigationTransitionInfo());

        // Pre-warm the Settings page while idle so the first switch to Settings doesn't stutter
        Dispatcher.UIThread.Post(() => _pageFactory.GetPage(typeof(Pages.Settings)), DispatcherPriority.ContextIdle);

        // Show the startup tour teachingtip
        if (!AppData.Settings.FirstTimeTourShown && !Debugger.IsAttached)
        {
            Interfacing.IsNuxPending = true;

            // Play a sound
            AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

            // Show the first tip
            Shared.Main.InterfaceBlockerGrid.Opacity = 0.35;
            Shared.Main.InterfaceBlockerGrid.IsHitTestVisible = true;

            Shared.TeachingTips.MainPage.InitializerTeachingTip.IsOpen = true;
        }

        // Check for updates (and show)
        await CheckUpdates(TimeSpan.FromSeconds(2));
    }

    private void NavView_ItemInvoked(object o,
        NavigationViewItemInvokedEventArgs args)
    {
        Shared.Main.NavigateToPage(
            args.InvokedItemContainer.Tag?.ToString(),
            new EntranceNavigationTransitionInfo());
    }

    private void NavView_BackRequested(object o,
        NavigationViewBackRequestedEventArgs args)
    {
        if (ContentFrame.CanGoBack && (!NavView.IsPaneOpen || NavView.DisplayMode is not
                (NavigationViewDisplayMode.Compact or NavigationViewDisplayMode.Minimal)))
            ContentFrame.GoBack();
    }

    private void HelpButton_Tapped(object sender, TappedEventArgs tappedEventArgs)
    {
        // Change the docs button's text
        HelpFlyoutDocsButton.Text = Interfacing.CurrentAppState switch
        {
            "general" => Interfacing.LocalizedJsonString(
                "/SharedStrings/Buttons/Help/Docs/GeneralPage/Overview"),
            "calibration" => Interfacing.LocalizedJsonString(
                "/SharedStrings/Buttons/Help/Docs/GeneralPage/Calibration/Main"),
            "calibration_auto" => Interfacing.LocalizedJsonString(
                "/SharedStrings/Buttons/Help/Docs/GeneralPage/Calibration/Automatic"),
            "calibration_manual" => Interfacing.LocalizedJsonString(
                "/SharedStrings/Buttons/Help/Docs/GeneralPage/Calibration/Manual"),
            "offsets" => Interfacing.LocalizedJsonString(
                "/SharedStrings/Buttons/Help/Docs/GeneralPage/Offsets"),
            "settings" => Interfacing.LocalizedJsonString(
                "/SharedStrings/Buttons/Help/Docs/SettingsPage/Overview"),
            "devices" => Interfacing.LocalizedJsonString(
                "/SharedStrings/Buttons/Help/Docs/DevicesPage/Overview"),
            "overrides" => Interfacing.LocalizedJsonString(
                "/SharedStrings/Buttons/Help/Docs/DevicesPage/Overrides"),
            "info" or _ => Interfacing.LocalizedJsonString(
                "/SharedStrings/Buttons/Help/Docs/InfoPage/OpenCollective")
        };

        // Show the help flyout
        (MainGrid.Resources["HelpFlyout"] as FAMenuFlyout)?.ShowAt(PluginsItem);
    }

    private void ContentFrame_NavigationFailed(object sender, NavigationFailedEventArgs e)
    {
        throw new Exception($"Failed to load page{e.SourcePageType.AssemblyQualifiedName}");
    }

    private void ButtonFlyout_Closing(object o,
        CancelEventArgs cancelEventArgs)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
    }

    private async void HelpFlyoutDocsButton_Click(object sender, RoutedEventArgs e)
    {
        await Launcher.LaunchUriAsync(new Uri(Interfacing.CurrentAppState switch
        {
            "calibration" => $"https://docs.k2vr.tech/{Interfacing.DocsLanguageCode}/calibration/",
            "calibration_auto" => $"https://docs.k2vr.tech/{Interfacing.DocsLanguageCode}/calibration/#3",
            "calibration_manual" => $"https://docs.k2vr.tech/{Interfacing.DocsLanguageCode}/calibration/#6",
            "devices" or "offsets" or "settings" => $"https://docs.k2vr.tech/{Interfacing.DocsLanguageCode}/",
            "overrides" => $"https://docs.k2vr.tech/{Interfacing.DocsLanguageCode}/overrides/",
            "info" => "https://opencollective.com/k2vr",
            "general" or _ => $"https://docs.k2vr.tech/{Interfacing.DocsLanguageCode}/"
        }));
    }

    private async void HelpFlyoutDiscordButton_Click(object sender, RoutedEventArgs e)
    {
        await Launcher.LaunchUriAsync(new Uri("https://discord.gg/YBQCRDG"));
    }

    private async void HelpFlyoutDevButton_Click(object sender, RoutedEventArgs e)
    {
        await Launcher.LaunchUriAsync(new Uri($"https://docs.k2vr.tech/{Interfacing.DocsLanguageCode}/dev/overview/"));
    }

    private void HelpFlyoutLicensesButton_Click(object sender, RoutedEventArgs e)
    {
        _licensesDialog.Show();
    }

    private void LicensesFlyout_Opening(object sender, EventArgs e)
    {
        Shared.Main.InterfaceBlockerGrid.Opacity = 0.35;
        Shared.Main.InterfaceBlockerGrid.IsHitTestVisible = true;

        // Load the license text

        // Play a sound
    }

    private void LicensesFlyout_Closed(object sender, EventArgs e)
    {
        Shared.Main.InterfaceBlockerGrid.Opacity = 0.0;
        Shared.Main.InterfaceBlockerGrid.IsHitTestVisible = false;
    }

    private void EulaFlyout_Opening(object sender, EventArgs e)
    {
        Shared.Main.InterfaceBlockerGrid.Opacity = 0.35;
        Shared.Main.InterfaceBlockerGrid.IsHitTestVisible = true;

        // Set the result
        Shared.Main.EulaFlyoutResult = false;

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
    }

    private void EulaFlyout_Closed(object sender, EventArgs e)
    {
        Shared.Main.InterfaceBlockerGrid.Opacity = 0.0;
        Shared.Main.InterfaceBlockerGrid.IsHitTestVisible = false;

        Shared.Main.EulaFlyoutClosed?.Release();
    }

    private void EulaFlyout_Closing(object sender, CancelEventArgs e)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
    }

    private async void Window_Closed(object sender, CancelEventArgs args)
    {
        // Handled(true) means Cancel()
        // and Handled(false) means Continue()
        // -> Block exiting until we're done
        args.Cancel = true;

        if (Interfacing.IsExitPending) return;
        switch (Interfacing.IsExitHandled)
        {
            // Show the close tip (if not shown yet)
            case false when
                !AppData.Settings.FirstShutdownTipShown:
                // Bring up the window
                Shared.Main.Window.Activate();

                // Show the tip
                ShutdownTeachingTip.IsOpen = true;

                AppData.Settings.FirstShutdownTipShown = true;
                AppData.Settings.SaveSettings(); // Save settings
                return;

            // Handle all the exit actions (if needed)
            case false:
            {
                // Mark as handled
                Interfacing.IsExitPending = true;

                // Hide the window immediately so closing feels instant while
                // device/service shutdown runs cleanly in the background.
                try
                {
                    Owner?.Hide();
                }
                catch (Exception)
                {
                    // ignored
                }

                // Stop built-in Tracking Relay services cleanly
                await RelayManager.Instance.ShutdownAsync();

                // Run shutdown tasks
                await ShutdownController.ExecuteAllTasks();

                // Mark as mostly done
                Interfacing.IsExitHandled = true;
                break;
            }
        }

        try
        {
            // Call before exiting for subsequent invocations to launch a new process
            Shared.Main.NotificationManager?.Dispose();
        }
        catch (Exception)
        {
            // ignored
        }

        // Finally allow exits
        args.Cancel = false;
        Environment.Exit(0);
    }

    public void OnPropertyChanged(string propName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
    }

    private void HelpFlyout_Opening(object sender, EventArgs e)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);

        HelpIcon.Foreground = Shared.Main.AttentionBrush;
        HelpIcon.SetTranslateTransform(0, 8);
        HelpIconText.Opacity = 0.0;
    }

    private void HelpFlyout_Closing(object o, CancelEventArgs cancelEventArgs)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);

        HelpIcon.Foreground = Shared.Main.NeutralBrush;
        HelpIcon.SetTranslateTransform();
        HelpIconText.Opacity = 1.0;
    }

    private void InterfaceBlockerGrid_DoubleTapped(object sender, TappedEventArgs tappedEventArgs)
    {
        if (!InitializerTeachingTip.IsOpen) return;

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Focus);

        // Dismiss the current tip
        Shared.TeachingTips.MainPage.InitializerTeachingTip.IsOpen = false;
        Interfacing.IsNuxPending = false;

        // Just dismiss the tip
        Shared.Main.InterfaceBlockerGrid.Opacity = 0.0;
        Shared.Main.InterfaceBlockerGrid.IsHitTestVisible = false;

        // We're done
        AppData.Settings.FirstTimeTourShown = true;
        AppData.Settings.SaveSettings();
    }

    private async void EndingTeachingTip_CloseButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        // Dismiss the current tip
        EndingTeachingTip.IsOpen = false;
        Interfacing.IsNuxPending = false;
        await Task.Delay(200);

        // Unblock the interface
        Shared.Main.InterfaceBlockerGrid.Opacity = 0.0;
        Shared.Main.InterfaceBlockerGrid.IsHitTestVisible = false;

        // We're done
        AppData.Settings.FirstTimeTourShown = true;
        AppData.Settings.SaveSettings();
    }

    private void AcceptEulaButton_Click(object sender, RoutedEventArgs e)
    {
        // Set the result
        Shared.Main.EulaFlyoutResult = true;

        // Close the EULA flyout
        Shared.Main.EulaFlyout.Hide();
    }

    private void InfoBar_OnCloseButtonClick(InfoBar sender, EventArgs args)
    {
        if (Context?.Notice is not null)
            Context.Notice.IsOpen = false;
    }

    private void TitleBarHost_OnPointerPressed(object sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2)
        {
            MaximizeButton_OnClick(sender, e);
            return;
        }

        Shared.Main.Window?.BeginMoveDrag(e);
    }

    private void CloseButton_OnClick(object sender, RoutedEventArgs e)
    {
        Shared.Main.Window?.Close();
    }

    private void MaximizeButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (Shared.Main.Window is null) return;
        Shared.Main.Window.WindowState = Shared.Main.Window.WindowState is WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void MinimizeButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (Shared.Main.Window is null) return;
        Shared.Main.Window.WindowState = WindowState.Minimized;
    }
}
