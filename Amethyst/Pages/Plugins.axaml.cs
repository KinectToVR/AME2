using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using Amethyst.Classes;
using Amethyst.Models;
using Amethyst.Utils;
using Avalonia.Controls;
using FluentAvalonia.UI.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FluentAvalonia.UI.Media.Animation;
using Newtonsoft.Json.Linq;
using RestSharp;
using static Amethyst.Classes.Interfacing;
using LoadAttemptedPlugin = Amethyst.Models.LoadAttemptedPlugin;
using StorePlugin = Amethyst.Models.StorePlugin;

namespace Amethyst.Pages;

public sealed partial class Plugins : UserControl, INotifyPropertyChanged
{
    public delegate void RequestShowRateExceeded(object sender, EventArgs e);

    public static RequestShowRateExceeded RequestShowRateExceededEvent;
    private bool _pluginsPageLoadedOnce;

    public Plugins()
    {
        InitializeComponent();

        SearcherGrid.AddHandler(DragDrop.DragOverEvent, SearcherGrid_DragOver);
        SearcherGrid.AddHandler(DragDrop.DropEvent, SearcherGrid_Drop);

        Logger.Info($"Constructing page: '{GetType().FullName}'...");

        Shared.TeachingTips.PluginsPage.ManagerTeachingTip = PluginsListTeachingTip;
        Shared.TeachingTips.PluginsPage.StoreTeachingTip = PluginsStoreTeachingTip;

        RequestShowRateExceededEvent += (_, _) =>
            Dispatcher.UIThread.Post(() =>
            {
                // API rate exceeded, show the authorization toast
                SetOverlayVisibility(error: true);

                SearchButton.IsEnabled = false;
                SearchTextBox.IsEnabled = false;

                ResultForbiddenGrid.IsVisible = true;
                AppSounds.PlayAppSound(AppSounds.AppSoundType.Error);

                // Invalidate the token in settings
                AppData.Settings.GitHubToken = (false, string.Empty);
                AppData.Settings.SaveSettings();
            });

        Logger.Info("Registering a detached binary semaphore " +
                    $"reload handler for '{GetType().FullName}'...");

        Task.Run(() =>
        {
            Shared.Events.ReloadPluginsPageEvent =
                new ManualResetEvent(false);

            while (true)
            {
                // Wait for a reload signal (blocking)
                Shared.Events.ReloadPluginsPageEvent.WaitOne();

                // Reload & restart the waiting loop
                if (_pluginsPageLoadedOnce && CurrentPageTag == "plugins")
                    Dispatcher.UIThread.Post(Page_LoadedHandler);

                // Reset the event
                Shared.Events.ReloadPluginsPageEvent.Reset();
            }
        });
    }

    public IEnumerable<LoadAttemptedPlugin> LoadedPluginsList => AppPlugins.LoadedPluginsList;
    public IEnumerable<LoadAttemptedPlugin> ErrorPluginsList => AppPlugins.ErrorPluginsList;

    public bool LoadingData { get; set; }
    public bool FinishedLoadingData { get; set; } = true;

    private RestClient ApiClient { get; } = new("https://api.github.com");

    private RestClient GithubClient { get; } = new("https://github.com");

    public ObservableCollection<StorePlugin> FoundStorePluginsList { get; set; } = [];

    // MVVM stuff
    public new event PropertyChangedEventHandler PropertyChanged;

    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        Logger.Info($"Re/Loading page: '{GetType().FullName}'...");
        CurrentAppState = "plugins";

        // Execute the handler
        Page_LoadedHandler();

        // Mark as loaded
        _pluginsPageLoadedOnce = true;
    }

    private void Page_LoadedHandler()
    {
        OnPropertyChanged(); // Just everything
    }

    private void OnPropertyChanged(string propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private async void SearchButton_Click(object sender, RoutedEventArgs e)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        await ProcessQuery(SearchTextBox.Text); // Search using our query
    }

    private async void SearchTextBox_KeyDown(object sender, KeyEventArgs keyEventArgs)
    {
        if (keyEventArgs.Key != Key.Enter) return; // Discard non-confirms
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        await ProcessQuery((sender as TextBox)?.Text);
    }

    private async Task ProcessQuery(string query)
    {
        if (string.IsNullOrEmpty(query))
        {
            await ExecuteSearch(query);
            return;
        }

        if (query.EndsWith(".zip") && Uri.TryCreate(query, UriKind.Absolute, out var uri))
            // The provided text is a link to the plugin zip, process as drag-and-drop
            await InstallRemoteZipPlugin(uri);
        else if (query.StartsWith("https://github.com/") || query.StartsWith("http://github.com/"))
            await ExecuteSearch(query // The provided text is a link
                .Replace("https://github.com/", string.Empty)
                .Replace("http://github.com/", string.Empty));
        else
            // Only a search query
            await ExecuteSearch(query);
    }

    private async Task ExecuteSearch(string query)
    {
        try
        {
            // Block the resource controls
            SearchButton.IsEnabled = false;
            SearchTextBox.IsEnabled = false;

            SetOverlayVisibility();

            // Mark as loading and trigger a partial refresh
            LoadingData = true;
            FinishedLoadingData = false;
            OnPropertyChanged("LoadingData");
            OnPropertyChanged("FinishedLoadingData");

            // FoundStorePluginsList
            var searchResponse = await ApiClient.GetAsyncAuthorized(
                new RestRequest("search/repositories")
                    .AddQueryParameter("q", $"topic:amethyst-plugin+{query}", false));

            // Check if the results are valid
            if (searchResponse.Content is not null && searchResponse.IsSuccessful)
            {
                // Clear all the results
                FoundStorePluginsList.Clear();

                // Parse all the retrieved items
                JObject.Parse(searchResponse.Content)["items"]?
                    .Children().ToList().ForEach(x =>
                    {
                        // Add a new item to the list
                        FoundStorePluginsList.Add(new StorePlugin
                        {
                            Name = x["name"]?.ToString() ?? string.Empty,
                            Repository = new StorePlugin.PluginRepository
                            {
                                Name = x["name"]?.ToString() ?? string.Empty,
                                Url = x["html_url"]?.ToString() ?? string.Empty,
                                FullName = x["full_name"]?.ToString() ?? string.Empty,
                                Owner = x["owner"]?["login"]?.ToString() ?? string.Empty,
                                Description = x["description"]?.ToString() ?? string.Empty
                            },
                            Official = (x["full_name"]?.ToString().StartsWith("KinectToVR/") ?? false) ||
                                       (x["full_name"]?.ToString().StartsWith("KimihikoAkayasaki/") ?? false)
                        });

                        // Also refresh the last item
                        FoundStorePluginsList.Last().OnPropertyChanged();
                    });

                // Show the status controls
                SetOverlayVisibility(results: FoundStorePluginsList.Any(), noResults: !FoundStorePluginsList.Any());
            }
            else
            {
                // Show the status controls
                SetOverlayVisibility(error: true);
            }
        }
        catch (HttpRequestException ex)
        {
            // API rate exceeded, show the authorization toast
            if (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            {
                RequestShowRateExceededEvent(this, EventArgs.Empty);
            }
            else
            {
                Logger.Warn(ex);

                // Show the status controls
                SetOverlayVisibility(error: true);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn(ex);

            // Show the status controls
            SetOverlayVisibility(error: true);
        }

        // Refresh everything else
        OnPropertyChanged();

        // Wait a bit and show the rest
        // This is to avoid weird transitions
        await Task.Delay(500);

        // Unblock the resource controls
        SearchButton.IsEnabled = true;
        SearchTextBox.IsEnabled = true;

        LoadingData = false;
        FinishedLoadingData = true;

        OnPropertyChanged("LoadingData");
        OnPropertyChanged("FinishedLoadingData");
    }

    private void Grid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (MainSplitView is null) return; // Give up before
        MainSplitView.OpenPaneLength = e.NewSize.Width - 700;

        // Optionally close the whole thing if it doesn't fit
        MainSplitView.IsPaneOpen = MainSplitView.OpenPaneLength >= 300;

        SecondarySectionNameTextBlock.IsVisible =
            MainSplitView.IsPaneOpen ? false : true;
        SecondarySectionNameTextBlock.Opacity = MainSplitView.IsPaneOpen ? 0.0 : 1.0;
    }

    //private async void SearcherGrid_Drop(object sender, DragEventArgs e)
    //{
    //    if (!SearchTextBox?.IsEnabled ?? true) return;
    //    if (e.DataView.Contains(StandardDataFormats.WebLink))
    //    {
    //        var uri = await e.DataView.GetWebLinkAsync();
    //        Logger.Info($"Dropped a web link! Data: {uri}");

    //        // Parse the url and display the status:
    //        // - Check if it's actually from GitHub
    //        // - Search for the releases and the manifest
    //        // - Install the plugin and prompt to restart

    //        if (uri.ToString().EndsWith(".zip"))
    //        {
    //            // The provided text is a link to the plugin zip, process as drag-and-drop
    //            await InstallRemoteZipPlugin(uri);
    //        }
    //        else if (uri.ToString().StartsWith("https://github.com/") ||
    //                 uri.ToString().StartsWith("http://github.com/"))
    //        {
    //            SearchTextBox.Text = uri.ToString();
    //            await ExecuteSearch(uri.ToString() // The provided text is a link
    //                .Replace("https://github.com/", string.Empty)
    //                .Replace("http://github.com/", string.Empty));
    //        }
    //        else
    //        {
    //            SearchTextBox.Text = uri.ToString();
    //            await ExecuteSearch(uri.ToString());
    //        }
    //    }
    //    else if (e.DataView.Contains(StandardDataFormats.Text))
    //    {
    //        var text = await e.DataView.GetTextAsync();
    //        Logger.Info($"Dropped a text chunk! Data: {text}");

    //        // (The same as upper)
    //        if (text.EndsWith(".zip") && Uri.TryCreate(text, UriKind.Absolute, out var uri))
    //        {
    //            // The provided text is a link to the plugin zip, process as drag-and-drop
    //            await InstallRemoteZipPlugin(uri);
    //        }
    //        else if (text.StartsWith("https://github.com/") ||
    //                 text.StartsWith("http://github.com/"))
    //        {
    //            SearchTextBox.Text = text;
    //            await ExecuteSearch(text // The provided text is a link
    //                .Replace("https://github.com/", string.Empty)
    //                .Replace("http://github.com/", string.Empty));
    //        }
    //        else
    //        {
    //            SearchTextBox.Text = text;
    //            await ExecuteSearch(text);
    //        }
    //    }
    //    else if (e.DataView.Contains(StandardDataFormats.StorageItems))
    //    {
    //        var files = await e.DataView.GetStorageItemsAsync();
    //        Logger.Info($"Dropped a StorageItem! Entities: {files.Count}");

    //        // Parse the result and display the status:
    //        // - If it's a .zip file:
    //        //     - Unpack it to Amethyst's shared plugin directory
    //        //     - Search for 'plugin*.dll' and prompt to restart if OK
    //        // - If it's a SINGLE folder:
    //        //     - Copy it to Amethyst's shared plugin directory
    //        //     - Search for 'plugin*.dll' and prompt to restart if OK
    //        try
    //        {
    //            switch (files.Count)
    //            {
    //                case <= 0:
    //                    Logger.Info("No files passed!");
    //                    return;

    //                case > 1:
    //                {
    //                    Logger.Info($"Dropped an installation package: {files.Count} file/s");

    //                    // Block other controls
    //                    SearchButton.IsEnabled = false;
    //                    SearchTextBox.IsEnabled = false;

    //                    // Hide everything
    //                    SearchPlaceholderGrid.Opacity = 0.0;
    //                    SearchErrorGrid.Opacity = 0.0;
    //                    NoResultsGrid.Opacity = 0.0;
    //                    DeviceCodeGrid.Opacity = 0.0;
    //                    DropInstallerGrid.Opacity = 0.0;
    //                    SearchResultsGrid.Opacity = 0.0;

    //                    DropInstallerMessageTextBlock.Opacity = 0.0;

    //                    // Search for a plugin dll
    //                    if (files.Any(x => x.Name.StartsWith("plugin") && x.Name.EndsWith(".dll")))
    //                    {
    //                        // Prepare our resources
    //                        DropInstallerProgressRing.IsIndeterminate = true;
    //                        DropInstallerProgressRing.Opacity = 1.0;
    //                        DropInstallerErrorIcon.Opacity = 0.0;

    //                        DropInstallerHeaderTextBlock.Text =
    //                            LocalizedJsonString("/SharedStrings/Plugins/Drop/Headers/Installing")
    //                                .Format(files.First(x => x.Name.StartsWith("plugin") && x.Name.EndsWith(".dll"))
    //                                    .Name.Replace(".dll", string.Empty));

    //                        // Show the progress indicator
    //                        DropInstallerGrid.Opacity = 1.0;
    //                        AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationComplete);

    //                        // Search for an empty folder in AppData
    //                        var installFolder = await GetAppDataPluginFolder(
    //                            string.Join("_", Guid.NewGuid().ToString().ToUpper()
    //                                .Split(Path.GetInvalidFileNameChars().Append('.').ToArray())));

    //                        // Create an empty folder in TempAppData
    //                        var downloadFolder = await GetTempPluginFolder(
    //                            string.Join("_", Guid.NewGuid().ToString().ToUpper()
    //                                .Split(Path.GetInvalidFileNameChars().Append('.').ToArray())));

    //                        Logger.Info("Preparing the file system...");

    //                        // Randomize the path if already exists
    //                        // Delete if only a single null folder
    //                        if (installFolder.GetItemsAsync().ToBlockingEnumerable().Any())
    //                            installFolder = await GetAppDataPluginFolder(
    //                                string.Join("_", Guid.NewGuid().ToString().ToUpper()
    //                                    .Split(Path.GetInvalidFileNameChars().Append('.').ToArray())));

    //                        // Try reserving the install folder
    //                        await installFolder.DeleteAsync();

    //                        // Try creating the download folder
    //                        await downloadFolder.DeleteAsync();

    //                        // Unpack the archive now
    //                        Logger.Info("Unpacking the new plugin from its package...");
    //                        foreach (var x in files.ToList())
    //                            switch (x)
    //                            {
    //                                case IStorageFile file:
    //                                    Logger.Info($"Copying file {file.Name} to {downloadFolder}\\");
    //                                    await file.CopyAsync(downloadFolder, file.Name);
    //                                    break;
    //                                case IStorageFolder folder:
    //                                    Logger.Info($"Copying folder {folder.Name} to {downloadFolder}\\");
    //                                    new DirectoryInfo(folder.Path.AbsolutePath).CopyToFolder(downloadFolder.Path.AbsolutePath, true);
    //                                    break;
    //                            }

    //                        // Move the plugin folder if everything's fine
    //                        Logger.Info($"Moving temp {downloadFolder.Path} to {installFolder.Path}...");
    //                        Directory.Move(downloadFolder.Path.AbsolutePath, installFolder.Path.AbsolutePath);

    //                        // Wait a bit
    //                        await Task.Delay(3000);

    //                        // Prepare our resources
    //                        DropInstallerProgressRing.IsIndeterminate = false;
    //                        DropInstallerProgressRing.Value = 100;

    //                        DropInstallerHeaderTextBlock.Text =
    //                            LocalizedJsonString("/SharedStrings/Plugins/Drop/Headers/Installed")
    //                                .Format(files.First(x => x.Name.StartsWith("plugin") && x.Name.EndsWith(".dll"))
    //                                    .Name.Replace(".dll", string.Empty));

    //                        DropInstallerMessageTextBlock.Text =
    //                            LocalizedJsonString("/SharedStrings/Plugins/Drop/Statuses/Installed")
    //                                .Format(files.First(x => x.Name.StartsWith("plugin") && x.Name.EndsWith(".dll"))
    //                                    .Name.Replace(".dll", string.Empty));

    //                        DropInstallerMessageTextBlock.Opacity = 1.0;
    //                        AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationComplete);

    //                        // Wait a moment and hide
    //                        await Task.Delay(3500);

    //                        // Unlock other controls
    //                        SearchButton.IsEnabled = true;
    //                        SearchTextBox.IsEnabled = true;

    //                        // Show everything
    //                        SearchPlaceholderGrid.Opacity = 1.0;
    //                        SearchErrorGrid.Opacity = 0.0;
    //                        NoResultsGrid.Opacity = 0.0;
    //                        DeviceCodeGrid.Opacity = 0.0;
    //                        DropInstallerGrid.Opacity = 0.0;
    //                    }
    //                    else
    //                    {
    //                        // Prepare our resources
    //                        DropInstallerProgressRing.Opacity = 0.0;
    //                        DropInstallerErrorIcon.Opacity = 1.0;

    //                        DropInstallerHeaderTextBlock.Text =
    //                            LocalizedJsonString("/SharedStrings/Plugins/Drop/Headers/Error/Validating")
    //                                .Format(files.Count + " " +
    //                                        LocalizedJsonString("/SharedStrings/Plugins/Drop/Resources/Files"));
    //                        DropInstallerMessageTextBlock.Text =
    //                            LocalizedJsonString("/SharedStrings/Plugins/Drop/Statuses/Error/NotFound/Plural")
    //                                .Format(files.Count + " " +
    //                                        LocalizedJsonString("/SharedStrings/Plugins/Drop/Resources/Files"));

    //                        DropInstallerMessageTextBlock.Opacity = 1.0;
    //                        AppSounds.PlayAppSound(AppSounds.AppSoundType.Error);

    //                        // Show the result
    //                        DropInstallerGrid.Opacity = 1.0;

    //                        // Wait a moment and hide
    //                        await Task.Delay(2500);

    //                        // Unlock other controls
    //                        SearchButton.IsEnabled = true;
    //                        SearchTextBox.IsEnabled = true;

    //                        // Show everything
    //                        SearchPlaceholderGrid.Opacity = 1.0;
    //                        SearchErrorGrid.Opacity = 0.0;
    //                        NoResultsGrid.Opacity = 0.0;
    //                        DeviceCodeGrid.Opacity = 0.0;
    //                        DropInstallerGrid.Opacity = 0.0;
    //                    }
    //                }
    //                    break;

    //                default:
    //                    switch (files[0])
    //                    {
    //                        case IStorageFolder:
    //                        {
    //                            var entries = Directory.EnumerateFiles(files[0].Path).ToList();
    //                            Logger.Info($"Dropped an installation package: {entries.Count} file/s");

    //                            // Block other controls
    //                            SearchButton.IsEnabled = false;
    //                            SearchTextBox.IsEnabled = false;

    //                            // Hide everything
    //                            SearchPlaceholderGrid.Opacity = 0.0;
    //                            SearchErrorGrid.Opacity = 0.0;
    //                            NoResultsGrid.Opacity = 0.0;
    //                            DeviceCodeGrid.Opacity = 0.0;
    //                            DropInstallerGrid.Opacity = 0.0;
    //                            SearchResultsGrid.Opacity = 0.0;

    //                            DropInstallerMessageTextBlock.Opacity = 0.0;

    //                            // Search for a plugin dll
    //                            if (entries.Select(x => new FileInfo(x))
    //                                .Any(x => x.Name.StartsWith("plugin") && x.Name.EndsWith(".dll")))
    //                            {
    //                                // Prepare our resources
    //                                DropInstallerProgressRing.IsIndeterminate = true;
    //                                DropInstallerProgressRing.Opacity = 1.0;
    //                                DropInstallerErrorIcon.Opacity = 0.0;

    //                                DropInstallerHeaderTextBlock.Text = LocalizedJsonString(
    //                                    "/SharedStrings/Plugins/Drop/Headers/Installing").Format(files[0].Name);

    //                                // Show the progress indicator
    //                                DropInstallerGrid.Opacity = 1.0;
    //                                AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationComplete);

    //                                // Search for an empty folder in AppData
    //                                var installFolder = await GetAppDataPluginFolder(
    //                                    string.Join("_", Guid.NewGuid().ToString().ToUpper()
    //                                        .Split(Path.GetInvalidFileNameChars().Append('.').ToArray())));

    //                                // Create an empty folder in TempAppData
    //                                var downloadFolder = await GetTempPluginFolder(
    //                                    string.Join("_", Guid.NewGuid().ToString().ToUpper()
    //                                        .Split(Path.GetInvalidFileNameChars().Append('.').ToArray())));

    //                                Logger.Info("Preparing the file system...");

    //                                // Randomize the path if already exists
    //                                // Delete if only a single null folder
    //                                if (installFolder.GetItemsAsync().ToBlockingEnumerable().Any())
    //                                    installFolder = await GetAppDataPluginFolder(
    //                                        string.Join("_", Guid.NewGuid().ToString().ToUpper()
    //                                            .Split(Path.GetInvalidFileNameChars().Append('.').ToArray())));

    //                                // Try reserving the install folder
    //                                await installFolder.DeleteAsync();

    //                                // Try creating the download folder
    //                                await downloadFolder.DeleteAsync();

    //                                // Unpack the archive now
    //                                Logger.Info("Unpacking the new plugin from its package...");
    //                                await foreach (var x in (files[0] as IStorageFolder)!.GetItemsAsync())
    //                                    switch (x)
    //                                    {
    //                                        case IStorageFile file:
    //                                            Logger.Info($"Copying file {file.Name} to {downloadFolder}\\");
    //                                            await file.CopyAsync(downloadFolder, file.Name);
    //                                            break;
    //                                        case IStorageFolder folder:
    //                                            Logger.Info($"Copying folder {folder.Name} to {downloadFolder}\\");
    //                                            new DirectoryInfo(folder.Path.AbsolutePath).CopyToFolder(downloadFolder.Path.AbsolutePath, true);
    //                                            break;
    //                                    }

    //                                // Move the plugin folder if everything's fine
    //                                Logger.Info($"Moving temp {downloadFolder.Path} to {installFolder.Path}...");
    //                                Directory.Move(downloadFolder.Path.AbsolutePath, installFolder.Path.AbsolutePath);

    //                                // Wait a bit
    //                                await Task.Delay(3000);

    //                                // Prepare our resources
    //                                DropInstallerProgressRing.IsIndeterminate = false;
    //                                DropInstallerProgressRing.Value = 100;

    //                                DropInstallerHeaderTextBlock.Text =
    //                                    LocalizedJsonString("/SharedStrings/Plugins/Drop/Headers/Installed")
    //                                        .Format(files[0].Name);
    //                                DropInstallerMessageTextBlock.Text =
    //                                    LocalizedJsonString("/SharedStrings/Plugins/Drop/Statuses/Installed")
    //                                        .Format(files[0].Name);

    //                                DropInstallerMessageTextBlock.Opacity = 1.0;
    //                                AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationComplete);

    //                                // Wait a moment and hide
    //                                await Task.Delay(3500);

    //                                // Unlock other controls
    //                                SearchButton.IsEnabled = true;
    //                                SearchTextBox.IsEnabled = true;

    //                                // Show everything
    //                                SearchPlaceholderGrid.Opacity = 1.0;
    //                                SearchErrorGrid.Opacity = 0.0;
    //                                NoResultsGrid.Opacity = 0.0;
    //                                DeviceCodeGrid.Opacity = 0.0;
    //                                DropInstallerGrid.Opacity = 0.0;
    //                            }
    //                            else
    //                            {
    //                                // Prepare our resources
    //                                DropInstallerProgressRing.Opacity = 0.0;
    //                                DropInstallerErrorIcon.Opacity = 1.0;

    //                                DropInstallerHeaderTextBlock.Text =
    //                                    LocalizedJsonString("/SharedStrings/Plugins/Drop/Headers/Error/Validating")
    //                                        .Format(files[0].Name);
    //                                DropInstallerMessageTextBlock.Text =
    //                                    LocalizedJsonString("/SharedStrings/Plugins/Drop/Statuses/Error/NotFound")
    //                                        .Format(files[0].Name);

    //                                DropInstallerMessageTextBlock.Opacity = 1.0;
    //                                AppSounds.PlayAppSound(AppSounds.AppSoundType.Error);

    //                                // Show the result
    //                                DropInstallerGrid.Opacity = 1.0;

    //                                // Wait a moment and hide
    //                                await Task.Delay(2500);

    //                                // Unlock other controls
    //                                SearchButton.IsEnabled = true;
    //                                SearchTextBox.IsEnabled = true;

    //                                // Show everything
    //                                SearchPlaceholderGrid.Opacity = 1.0;
    //                                SearchErrorGrid.Opacity = 0.0;
    //                                NoResultsGrid.Opacity = 0.0;
    //                                DeviceCodeGrid.Opacity = 0.0;
    //                                DropInstallerGrid.Opacity = 0.0;
    //                            }
    //                        }
    //                            break;
    //                        case IStorageFile:
    //                        {
    //                            Logger.Info($"Dropped an installation package: {files[0].Name}");

    //                            // Block other controls
    //                            SearchButton.IsEnabled = false;
    //                            SearchTextBox.IsEnabled = false;

    //                            // Hide everything
    //                            SearchPlaceholderGrid.Opacity = 0.0;
    //                            SearchErrorGrid.Opacity = 0.0;
    //                            NoResultsGrid.Opacity = 0.0;
    //                            DeviceCodeGrid.Opacity = 0.0;
    //                            DropInstallerGrid.Opacity = 0.0;
    //                            SearchResultsGrid.Opacity = 0.0;

    //                            DropInstallerMessageTextBlock.Opacity = 0.0;

    //                            // Check if the file is a zip
    //                            if (files[0].Name.EndsWith(".zip"))
    //                            {
    //                                // Search for a plugin dll
    //                                using var archive = ZipFile.OpenRead(files[0].Path);
    //                                if (archive.Entries.Any(x =>
    //                                        x.Name.StartsWith("plugin") && x.Name.EndsWith(".dll")))
    //                                {
    //                                    // Prepare our resources
    //                                    DropInstallerProgressRing.IsIndeterminate = true;
    //                                    DropInstallerProgressRing.Opacity = 1.0;
    //                                    DropInstallerErrorIcon.Opacity = 0.0;

    //                                    DropInstallerHeaderTextBlock.Text =
    //                                        LocalizedJsonString("/SharedStrings/Plugins/Drop/Headers/Installing")
    //                                            .Format(files[0].Name);

    //                                    // Show the progress indicator
    //                                    DropInstallerGrid.Opacity = 1.0;
    //                                    AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationComplete);

    //                                    // Search for an empty folder in AppData
    //                                    var installFolder = await GetAppDataPluginFolder(
    //                                        string.Join("_", Guid.NewGuid().ToString().ToUpper()
    //                                            .Split(Path.GetInvalidFileNameChars().Append('.').ToArray())));

    //                                    // Create an empty folder in TempAppData
    //                                    var downloadFolder = await GetTempPluginFolder(
    //                                        string.Join("_", Guid.NewGuid().ToString().ToUpper()
    //                                            .Split(Path.GetInvalidFileNameChars().Append('.').ToArray())));

    //                                    Logger.Info("Preparing the file system...");

    //                                    // Randomize the path if already exists
    //                                    // Delete if only a single null folder
    //                                    if (installFolder.GetItemsAsync().ToBlockingEnumerable().Any())
    //                                        installFolder = await GetAppDataPluginFolder(
    //                                            string.Join("_", Guid.NewGuid().ToString().ToUpper()
    //                                                .Split(Path.GetInvalidFileNameChars().Append('.').ToArray())));

    //                                    // Try reserving the install folder
    //                                    await installFolder.DeleteAsync();

    //                                    // Try creating the download folder
    //                                    await downloadFolder.DeleteAsync();

    //                                    // Unpack the archive now
    //                                    Logger.Info("Unpacking the new plugin from its package...");
    //                                    archive.ExtractToDirectory(downloadFolder.Path.AbsolutePath, true);

    //                                    // Move the plugin folder if everything's fine
    //                                    Logger.Info($"Moving temp {downloadFolder.Path} to {installFolder.Path}...");
    //                                    Directory.Move(downloadFolder.Path.AbsolutePath, installFolder.Path.AbsolutePath);

    //                                    // Wait a bit
    //                                    await Task.Delay(3000);

    //                                    // Prepare our resources
    //                                    DropInstallerProgressRing.IsIndeterminate = false;
    //                                    DropInstallerProgressRing.Value = 100;

    //                                    DropInstallerHeaderTextBlock.Text =
    //                                        LocalizedJsonString("/SharedStrings/Plugins/Drop/Headers/Installed")
    //                                            .Format(files[0].Name);
    //                                    DropInstallerMessageTextBlock.Text =
    //                                        LocalizedJsonString("/SharedStrings/Plugins/Drop/Statuses/Installed")
    //                                            .Format(files[0].Name);

    //                                    DropInstallerMessageTextBlock.Opacity = 1.0;
    //                                    AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationComplete);

    //                                    // Wait a moment and hide
    //                                    await Task.Delay(3500);

    //                                    // Unlock other controls
    //                                    SearchButton.IsEnabled = true;
    //                                    SearchTextBox.IsEnabled = true;

    //                                    // Show everything
    //                                    SearchPlaceholderGrid.Opacity = 1.0;
    //                                    SearchErrorGrid.Opacity = 0.0;
    //                                    NoResultsGrid.Opacity = 0.0;
    //                                    DeviceCodeGrid.Opacity = 0.0;
    //                                    DropInstallerGrid.Opacity = 0.0;
    //                                }
    //                                else
    //                                {
    //                                    // Prepare our resources
    //                                    DropInstallerProgressRing.Opacity = 0.0;
    //                                    DropInstallerErrorIcon.Opacity = 1.0;

    //                                    DropInstallerHeaderTextBlock.Text =
    //                                        LocalizedJsonString("/SharedStrings/Plugins/Drop/Headers/Error/Validating")
    //                                            .Format(files[0].Name);
    //                                    DropInstallerMessageTextBlock.Text =
    //                                        LocalizedJsonString("/SharedStrings/Plugins/Drop/Statuses/Error/NotFound")
    //                                            .Format(files[0].Name);

    //                                    DropInstallerMessageTextBlock.Opacity = 1.0;
    //                                    AppSounds.PlayAppSound(AppSounds.AppSoundType.Error);

    //                                    // Show the result
    //                                    DropInstallerGrid.Opacity = 1.0;

    //                                    // Wait a moment and hide
    //                                    await Task.Delay(2500);

    //                                    // Unlock other controls
    //                                    SearchButton.IsEnabled = true;
    //                                    SearchTextBox.IsEnabled = true;

    //                                    // Show everything
    //                                    SearchPlaceholderGrid.Opacity = 1.0;
    //                                    SearchErrorGrid.Opacity = 0.0;
    //                                    NoResultsGrid.Opacity = 0.0;
    //                                    DeviceCodeGrid.Opacity = 0.0;
    //                                    DropInstallerGrid.Opacity = 0.0;
    //                                }
    //                            }
    //                            else
    //                            {
    //                                // Prepare our resources
    //                                DropInstallerProgressRing.Opacity = 0.0;
    //                                DropInstallerErrorIcon.Opacity = 1.0;

    //                                DropInstallerHeaderTextBlock.Text =
    //                                    LocalizedJsonString("/SharedStrings/Plugins/Drop/Headers/Error/Validating")
    //                                        .Format(files[0].Name);
    //                                DropInstallerMessageTextBlock.Text =
    //                                    LocalizedJsonString("/SharedStrings/Plugins/Drop/Statuses/Error/Invalid")
    //                                        .Format(files[0].Name);

    //                                DropInstallerMessageTextBlock.Opacity = 1.0;
    //                                AppSounds.PlayAppSound(AppSounds.AppSoundType.Error);

    //                                // Show the result
    //                                DropInstallerGrid.Opacity = 1.0;

    //                                // Wait a moment and hide
    //                                await Task.Delay(2500);

    //                                // Unlock other controls
    //                                SearchButton.IsEnabled = true;
    //                                SearchTextBox.IsEnabled = true;

    //                                // Show everything
    //                                SearchPlaceholderGrid.Opacity = 1.0;
    //                                SearchErrorGrid.Opacity = 0.0;
    //                                NoResultsGrid.Opacity = 0.0;
    //                                DeviceCodeGrid.Opacity = 0.0;
    //                                DropInstallerGrid.Opacity = 0.0;
    //                            }
    //                        }
    //                            break;
    //                    }

    //                    break;
    //            }
    //        }
    //        catch (Exception ex)
    //        {
    //            // Prepare our resources
    //            DropInstallerProgressRing.Opacity = 0.0;
    //            DropInstallerErrorIcon.Opacity = 1.0;

    //            DropInstallerHeaderTextBlock.Text = LocalizedJsonString(
    //                "/SharedStrings/Plugins/Drop/Headers/Error/Exception");
    //            DropInstallerMessageTextBlock.Text =
    //                LocalizedJsonString("/SharedStrings/Plugins/Drop/Statuses/Error/Exception").Format(ex.Message);

    //            DropInstallerMessageTextBlock.Opacity = 1.0;
    //            AppSounds.PlayAppSound(AppSounds.AppSoundType.Error);

    //            // Show the result
    //            DropInstallerGrid.Opacity = 1.0;

    //            // Wait a moment and hide
    //            await Task.Delay(2500);

    //            // Unlock other controls
    //            SearchButton.IsEnabled = true;
    //            SearchTextBox.IsEnabled = true;

    //            // Show everything
    //            SearchPlaceholderGrid.Opacity = 1.0;
    //            SearchErrorGrid.Opacity = 0.0;
    //            NoResultsGrid.Opacity = 0.0;
    //            DeviceCodeGrid.Opacity = 0.0;
    //            DropInstallerGrid.Opacity = 0.0;
    //        }
    //    }
    //}

    private async Task InstallRemoteZipPlugin(Uri link)
    {
        Logger.Info($"Dropped an installation package: {link.AbsoluteUri}");

        // Block other controls
        SearchButton.IsEnabled = false;
        SearchTextBox.IsEnabled = false;

        // Hide everything
        SearchPlaceholderGrid.Opacity = 0.0;
        SearchErrorGrid.Opacity = 0.0;
        NoResultsGrid.Opacity = 0.0;
        DeviceCodeGrid.Opacity = 0.0;
        DropInstallerGrid.Opacity = 0.0;
        SearchResultsGrid.Opacity = 0.0;

        DropInstallerMessageTextBlock.Opacity = 0.0;

        // Check if the file is a zip
        if (link.IsAbsoluteUri)
        {
            // Try downloading the plugin archive from the link
            Logger.Info($"Downloading the plugin assuming it's under {link.AbsoluteUri}");
            try
            {
                Logger.Info("Preparing UI resources...");

                // Prepare our resources
                DropInstallerProgressRing.IsIndeterminate = true;
                DropInstallerProgressRing.Opacity = 1.0;
                DropInstallerErrorIcon.Opacity = 0.0;

                DropInstallerHeaderTextBlock.Text =
                    LocalizedJsonString("/SharedStrings/Plugins/Drop/Headers/Downloading")
                        .Format(link.Segments.LastOrDefault("package.zip"));

                // Show the progress indicator
                DropInstallerGrid.Opacity = 1.0;

                Logger.Info("Creating the download stream...");

                // Create a stream reader using the received Installer Uri
                await using var stream = await GithubClient.DownloadStreamAsync(new RestRequest(link));

                // Search for an empty folder in AppData
                var installFolder = await GetAppDataPluginFolder(
                    string.Join("_", Guid.NewGuid().ToString().ToUpper()
                        .Split(Path.GetInvalidFileNameChars().Append('.').ToArray())));

                // Create an empty folder in TempAppData
                var downloadFolder = await GetTempPluginFolder(
                    string.Join("_", Guid.NewGuid().ToString().ToUpper()
                        .Split(Path.GetInvalidFileNameChars().Append('.').ToArray())));

                Logger.Info("Preparing the file system...");

                // Randomize the path if already exists
                // Delete if only a single null folder
                if (installFolder.GetItemsAsync().ToBlockingEnumerable().Any())
                    installFolder = await GetAppDataPluginFolder(
                        string.Join("_", Guid.NewGuid().ToString().ToUpper()
                            .Split(Path.GetInvalidFileNameChars().Append('.').ToArray())));

                // Try reserving the install folder
                await installFolder.DeleteAsync();

                // Replace or create our installer file
                var pluginArchive = await downloadFolder.CreateFileAsync(
                    link.Segments.LastOrDefault("package.zip"));

                // Create an output stream and push all the available data to it
                await using var fsPluginArchive = await pluginArchive.OpenWriteAsync();
                await stream!.CopyToAsync(fsPluginArchive); // The runtime will do the rest for us

                // Close the stream
                await stream.DisposeAsync();
                await fsPluginArchive.DisposeAsync();

                Logger.Info($"Validating the downloaded archive at {pluginArchive.Path}...");

                // Search for a plugin dll
                using var archive = ZipFile.OpenRead(pluginArchive.GetLocalPath());
                if (archive.Entries.Any(x =>
                        x.Name.StartsWith("plugin") && x.Name.EndsWith(".dll")))
                {
                    // Prepare our resources
                    DropInstallerHeaderTextBlock.Text =
                        LocalizedJsonString("/SharedStrings/Plugins/Drop/Headers/Installing")
                            .Format(pluginArchive.Name);

                    Logger.Info($"Unpacking the archive at {pluginArchive.Path}...");
                    AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationComplete);

                    // Unpack the archive now
                    Logger.Info("Unpacking the new plugin from its package...");
                    archive.ExtractToDirectory(downloadFolder.GetLocalPath(), true);

                    archive.Dispose(); // Close the archive file, dispose
                    Logger.Info("Deleting the plugin installation package...");
                    File.Delete(pluginArchive.GetLocalPath()); // Cleanup after the install

                    // Move the plugin folder if everything's fine
                    Logger.Info($"Moving temp {downloadFolder.Path} to {installFolder.Path}...");
                    Directory.Move(downloadFolder.GetLocalPath(), installFolder.GetLocalPath());

                    // Wait a bit
                    await Task.Delay(3000);

                    // Prepare our resources
                    DropInstallerProgressRing.IsIndeterminate = false;
                    DropInstallerProgressRing.Value = 100;

                    DropInstallerHeaderTextBlock.Text = LocalizedJsonString(
                        "/SharedStrings/Plugins/Drop/Headers/Installed").Format(pluginArchive.Name);
                    DropInstallerMessageTextBlock.Text = LocalizedJsonString(
                        "/SharedStrings/Plugins/Drop/Statuses/Installed").Format(pluginArchive.Name);

                    DropInstallerMessageTextBlock.Opacity = 1.0;
                    AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationComplete);

                    // Wait a moment and hide
                    await Task.Delay(3500);

                    // Unlock other controls
                    SearchButton.IsEnabled = true;
                    SearchTextBox.IsEnabled = true;

                    // Show everything
                    SearchPlaceholderGrid.Opacity = 1.0;
                    SearchErrorGrid.Opacity = 0.0;
                    NoResultsGrid.Opacity = 0.0;
                    DeviceCodeGrid.Opacity = 0.0;
                    DropInstallerGrid.Opacity = 0.0;
                }
                else
                {
                    // Prepare our resources
                    DropInstallerProgressRing.Opacity = 0.0;
                    DropInstallerErrorIcon.Opacity = 1.0;

                    DropInstallerHeaderTextBlock.Text =
                        LocalizedJsonString("/SharedStrings/Plugins/Drop/Headers/Error/Validating")
                            .Format(pluginArchive.Name);
                    DropInstallerMessageTextBlock.Text =
                        LocalizedJsonString("/SharedStrings/Plugins/Drop/Statuses/Error/NotFound")
                            .Format(pluginArchive.Name);

                    DropInstallerMessageTextBlock.Opacity = 1.0;
                    AppSounds.PlayAppSound(AppSounds.AppSoundType.Error);

                    // Show the result
                    DropInstallerGrid.Opacity = 1.0;

                    // Wait a moment and hide
                    await Task.Delay(2500);

                    // Unlock other controls
                    SearchButton.IsEnabled = true;
                    SearchTextBox.IsEnabled = true;

                    // Show everything
                    SearchPlaceholderGrid.Opacity = 1.0;
                    SearchErrorGrid.Opacity = 0.0;
                    NoResultsGrid.Opacity = 0.0;
                    DeviceCodeGrid.Opacity = 0.0;
                    DropInstallerGrid.Opacity = 0.0;
                }
            }
            catch (Exception e)
            {
                Logger.Error(new Exception($"Error downloading the plugin! Message: {e.Message}"));

                // Prepare our resources
                DropInstallerProgressRing.Opacity = 0.0;
                DropInstallerErrorIcon.Opacity = 1.0;

                DropInstallerHeaderTextBlock.Text =
                    LocalizedJsonString("/SharedStrings/Plugins/Drop/Headers/Error/Installing")
                        .Format(link.Segments.LastOrDefault("package.zip"));

                DropInstallerMessageTextBlock.Text =
                    LocalizedJsonString("/SharedStrings/Plugins/Drop/Statuses/Error/Exception")
                        .Format(e.Message.TrimEnd('.'));

                DropInstallerMessageTextBlock.Opacity = 1.0;
                AppSounds.PlayAppSound(AppSounds.AppSoundType.Error);

                // Show the result
                DropInstallerGrid.Opacity = 1.0;

                // Wait a moment and hide
                await Task.Delay(2500);

                // Unlock other controls
                SearchButton.IsEnabled = true;
                SearchTextBox.IsEnabled = true;

                // Show everything
                SearchPlaceholderGrid.Opacity = 1.0;
                SearchErrorGrid.Opacity = 0.0;
                NoResultsGrid.Opacity = 0.0;
                DeviceCodeGrid.Opacity = 0.0;
                DropInstallerGrid.Opacity = 0.0;
            }
        }
        else
        {
            // Prepare our resources
            DropInstallerProgressRing.Opacity = 0.0;
            DropInstallerErrorIcon.Opacity = 1.0;

            DropInstallerHeaderTextBlock.Text =
                LocalizedJsonString("/SharedStrings/Plugins/Drop/Headers/Error/Validating").Format(link);
            DropInstallerMessageTextBlock.Text =
                LocalizedJsonString("/SharedStrings/Plugins/Drop/Statuses/Error/Invalid").Format(link);

            DropInstallerMessageTextBlock.Opacity = 1.0;
            AppSounds.PlayAppSound(AppSounds.AppSoundType.Error);

            // Show the result
            DropInstallerGrid.Opacity = 1.0;

            // Wait a moment and hide
            await Task.Delay(2500);

            // Unlock other controls
            SearchButton.IsEnabled = true;
            SearchTextBox.IsEnabled = true;

            // Show everything
            SearchPlaceholderGrid.Opacity = 1.0;
            SearchErrorGrid.Opacity = 0.0;
            NoResultsGrid.Opacity = 0.0;
            DeviceCodeGrid.Opacity = 0.0;
            DropInstallerGrid.Opacity = 0.0;
        }
    }

    private void SetOverlayVisibility(
        bool placeholder = false,
        bool error = false,
        bool noResults = false,
        bool deviceCode = false,
        bool dropInstaller = false,
        bool results = false)
    {
        SearchPlaceholderGrid.Opacity = placeholder ? 1.0 : 0.0;
        SearchPlaceholderGrid.IsHitTestVisible = placeholder;

        SearchErrorGrid.Opacity = error ? 1.0 : 0.0;
        SearchErrorGrid.IsHitTestVisible = error;

        NoResultsGrid.Opacity = noResults ? 1.0 : 0.0;
        NoResultsGrid.IsHitTestVisible = noResults;

        DeviceCodeGrid.Opacity = deviceCode ? 1.0 : 0.0;
        DeviceCodeGrid.IsHitTestVisible = deviceCode;

        DropInstallerGrid.Opacity = dropInstaller ? 1.0 : 0.0;
        DropInstallerGrid.IsHitTestVisible = dropInstaller;

        SearchResultsGrid.Opacity = results ? 1.0 : 0.0;
        SearchResultsGrid.IsHitTestVisible = results;
    }

    private void SearcherGrid_DragOver(object sender, DragEventArgs e)
    {
        e.DragEffects = (e.Data.Contains(DataFormats.Files) || e.Data.Contains(DataFormats.Text))
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void SearcherGrid_Drop(object sender, DragEventArgs e)
    {
        if (!SearchTextBox?.IsEnabled ?? true) return;

        if (e.Data.Contains(DataFormats.Files))
        {
            var items = e.Data.GetFiles()?.ToList() ?? [];
            if (items.Count == 0) return;

            SearchButton.IsEnabled = false;
            SearchTextBox.IsEnabled = false;
            SetOverlayVisibility(dropInstaller: true);
            DropInstallerMessageTextBlock.Opacity = 0.0;
            DropInstallerProgressRing.IsIndeterminate = true;
            DropInstallerProgressRing.Opacity = 1.0;
            DropInstallerErrorIcon.Opacity = 0.0;

            var installedCount = 0;
            var lastName = items[0].Name;
            foreach (var item in items)
            {
                var localPath = item.GetLocalPath();
                if (string.IsNullOrEmpty(localPath)) continue;
                lastName = item.Name;

                try
                {
                    if (item is IStorageFile && localPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        DropInstallerHeaderTextBlock.Text =
                            LocalizedJsonString("/SharedStrings/Plugins/Drop/Headers/Validating");

                        using var archive = ZipFile.OpenRead(localPath);
                        if (!archive.Entries.Any(x => x.Name.StartsWith("plugin") && x.Name.EndsWith(".dll")))
                            continue;

                        DropInstallerHeaderTextBlock.Text =
                            LocalizedJsonString("/SharedStrings/Plugins/Drop/Headers/Installing").Format(item.Name);

                        var installFolder = await GetAppDataPluginFolder(
                            string.Join("_", Guid.NewGuid().ToString().ToUpper()
                                .Split(Path.GetInvalidFileNameChars().Append('.').ToArray())));
                        archive.ExtractToDirectory(installFolder.GetLocalPath(), true);
                        installedCount++;
                    }
                    else if (item is IStorageFolder && Directory.Exists(localPath))
                    {
                        var dirInfo = new DirectoryInfo(localPath);
                        var hasPluginDll = dirInfo.GetFiles("plugin*.dll", SearchOption.TopDirectoryOnly).Any();
                        if (!hasPluginDll) continue;

                        DropInstallerHeaderTextBlock.Text =
                            LocalizedJsonString("/SharedStrings/Plugins/Drop/Headers/Installing").Format(dirInfo.Name);

                        var installFolder = await GetAppDataPluginFolder(
                            string.Join("_", Guid.NewGuid().ToString().ToUpper()
                                .Split(Path.GetInvalidFileNameChars().Append('.').ToArray())));
                        dirInfo.CopyToFolder(installFolder.GetLocalPath(), overwrite: true);
                        installedCount++;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(ex);
                }
            }

            if (installedCount > 0)
            {
                DropInstallerProgressRing.IsIndeterminate = false;
                DropInstallerProgressRing.Value = 100;
                DropInstallerHeaderTextBlock.Text = LocalizedJsonString(
                    "/SharedStrings/Plugins/Drop/Headers/Installed").Format(lastName);
                DropInstallerMessageTextBlock.Text = LocalizedJsonString(
                    "/SharedStrings/Plugins/Drop/Statuses/Installed").Format(lastName);
                DropInstallerMessageTextBlock.Opacity = 1.0;
                Shared.Main.PluginsInstallInfoBar.IsOpen = true;
                AppSounds.PlayAppSound(AppSounds.AppSoundType.CalibrationComplete);
                await Task.Delay(3000);
            }
            else
            {
                DropInstallerProgressRing.Opacity = 0.0;
                DropInstallerErrorIcon.Opacity = 1.0;
                DropInstallerHeaderTextBlock.Text = LocalizedJsonString(
                    "/SharedStrings/Plugins/Drop/Headers/NotValid").Format(lastName);
                AppSounds.PlayAppSound(AppSounds.AppSoundType.Error);
                await Task.Delay(2500);
            }

            SearchButton.IsEnabled = true;
            SearchTextBox.IsEnabled = true;
            SetOverlayVisibility(placeholder: true);
            return;
        }

        if (e.Data.Contains(DataFormats.Text))
        {
            var text = e.Data.GetText()?.Trim();
            if (string.IsNullOrEmpty(text)) return;

            if (text.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(text, UriKind.Absolute, out var zipUri))
            {
                await InstallRemoteZipPlugin(zipUri);
            }
            else if (text.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase) ||
                     text.StartsWith("http://github.com/", StringComparison.OrdinalIgnoreCase))
            {
                SearchTextBox.Text = text;
                await ExecuteSearch(text
                    .Replace("https://github.com/", string.Empty, StringComparison.OrdinalIgnoreCase)
                    .Replace("http://github.com/", string.Empty, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                SearchTextBox.Text = text;
                await ExecuteSearch(text);
            }
        }
    }

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty((sender as TextBox)?.Text)) return;
        SetOverlayVisibility(placeholder: true);
    }

    private async void LoginTextBlock_Tapped(object sender, TappedEventArgs tappedEventArgs)
    {
        // Hide everything else
        SetOverlayVisibility();

        try
        {
            // Request the device code
            var codeResponse = await GithubClient.PostAsync(new RestRequest("login/device/code")
                .AddQueryParameter("client_id", AppData.ApiToken, false)
                .AddHeader("Accept", "application/json"));

            if (!codeResponse.IsSuccessful || codeResponse.Content is null)
                throw new Exception(codeResponse.ErrorMessage);

            var codeResult = codeResponse.Content.TryParseJson(out var code);
            if (!codeResult || code is null)
                throw new Exception("The code result response was invalid!");

            // Update the app view with the received code
            DeviceCodeTextBlock.Text = code["user_code"]?.ToString() ?? "ERROR";
            SetOverlayVisibility(deviceCode: true);

            // Open the default web browser to paste the auth code
            await Launcher.LaunchUriAsync(
                new Uri(code["verification_uri"]?.ToString() ?? "https://github.com/login/device"));

            // Wait for the user to authorize the OAuth application
            var timer = new Stopwatch();
            timer.Start(); // Start the timer

            var intervalValid = int.TryParse(code["interval"]?.ToString(), out var interval);
            while (timer.Elapsed < TimeSpan.FromMinutes(13))
            {
                var authResponse = await GithubClient.PostAsync(new RestRequest("login/oauth/access_token")
                    .AddQueryParameter("client_id", AppData.ApiToken, false)
                    .AddQueryParameter("device_code", code["device_code"]?.ToString(), false)
                    .AddQueryParameter("grant_type", "urn:ietf:params:oauth:grant-type:device_code", false)
                    .AddHeader("Accept", "application/json"));

                // Check if the response was valid
                if (authResponse.IsSuccessful && authResponse.Content is not null)
                    if (authResponse.Content.TryParseJson(out var auth) && auth is not null)
                    {
                        // Search for any errors
                        if (auth["error"]?.ToString() == "access_denied")
                        {
                            Logger.Warn("Access denied, please reauthorize using GitHub.");
                            break; // Don't even care anymore
                        }

                        // Search for any errors
                        if (auth["error"]?.ToString() == "incorrect_device_code")
                        {
                            Logger.Warn("Invalid device code, please reauthorize using GitHub.");
                            break; // Don't even care anymore
                        }

                        // Search for any errors
                        if (auth["error"]?.ToString() == "incorrect_client_credentials")
                        {
                            Logger.Warn("Our fault, please reauthorize using GitHub.");
                            break; // Don't even care anymore
                        }

                        // Check the result
                        if (!string.IsNullOrEmpty(auth["access_token"]?.ToString()))
                        {
                            Logger.Info($"[{auth["token_type"]}] Token acquired!");
                            AppData.Settings.GitHubToken = (true, auth["access_token"]?.ToString());

                            // Save the token to settings
                            AppData.Settings.SaveSettings();

                            // Unblock the resource controls
                            SetOverlayVisibility(placeholder: true);

                            ResultForbiddenGrid.IsVisible = false;
                            SearchButton.IsEnabled = true;
                            SearchTextBox.IsEnabled = true;

                            // Refresh everything else
                            OnPropertyChanged();
                            return; // Deal with it
                        }
                    }

                // Wait 5 seconds before the next request
                await Task.Delay(TimeSpan.FromSeconds(intervalValid ? interval : 5));
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }

        // Show the resource controls
        SetOverlayVisibility(error: true);
    }

    private async void PluginsListTeachingTip_ActionButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        await Task.Delay(200);

        // Navigate to the info page
        Shared.Main.MainNavigationView.SelectedItem =
            Shared.Main.MainNavigationView.MenuItems[3];

        Shared.Main.NavigateToPage("info",
            new EntranceNavigationTransitionInfo());

        await Task.Delay(500);

        // Show the next tip
        Shared.TeachingTips.InfoPage.HelpTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        Shared.TeachingTips.InfoPage.HelpTeachingTip.IsOpen = true;
    }

    private void PluginsListTeachingTip_CloseButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        // Close the current tip
        PluginsListTeachingTip.IsOpen = false;

        // Show the previous one
        PluginsStoreTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        PluginsStoreTeachingTip.IsOpen = true;
    }

    private void PluginsStoreTeachingTip_ActionButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        // Close the current tip
        PluginsStoreTeachingTip.IsOpen = false;

        // Show the previous one
        PluginsListTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        PluginsListTeachingTip.IsOpen = true;
    }

    private async void PluginsStoreTeachingTip_CloseButtonClick(TeachingTip sender, EventArgs args)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        await Task.Delay(200);

        // Navigate to the info page
        Shared.Main.MainNavigationView.SelectedItem =
            Shared.Main.MainNavigationView.MenuItems[0];

        Shared.Main.NavigateToPage("general",
            new EntranceNavigationTransitionInfo());

        await Task.Delay(500);

        // Show the next tip
        Shared.TeachingTips.MainPage.EndingTeachingTip.TailVisibility = TeachingTipTailVisibility.Collapsed;
        Shared.TeachingTips.MainPage.EndingTeachingTip.IsOpen = true;
    }
}
