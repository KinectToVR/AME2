using System.Collections.ObjectModel;
using System.ComponentModel;
using Amethyst.Classes;
using Amethyst.Utils;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FluentIcons.Common;

namespace Amethyst.Popups;

public sealed partial class Report : UserControl, INotifyPropertyChanged
{
    private readonly List<string> _languageList = [];

    private bool _blockHiddenSoundOnce;
    private bool _reportPageSetupFinished, _reportPageLoadedOnce;

    public Report() : this([])
    {
    }

    public Report(List<AppDataFile> dataFiles = null)
    {
        InitializeComponent();
        
        Logger.Info($"Constructing page: '{GetType().FullName}'...");
        CollectedFiles = new ObservableCollection<AppDataFile>(dataFiles ?? []);

        Logger.Info("Registering a detached binary semaphore " +
                    $"reload handler for '{GetType().FullName}'...");

        Task.Run(() =>
        {
            while (true)
            {
                // Wait for a reload signal (blocking)
                Shared.Events.ReloadVendorPagesEvent.WaitOne();

                // Reload & restart the waiting loop
                if (_reportPageLoadedOnce && Interfacing.CurrentAppState == "blocked")
                    Dispatcher.UIThread.Post(Page_LoadedHandler);

                // Reset the event
                Shared.Events.ReloadVendorPagesEvent.Reset();
            }
        });
    }

    public bool IsElevated => ISystemShell.Instance.IsCurrentProcessElevated();
    public bool IsNotElevated => !IsElevated;
    public double DragGridOpacity => IsElevated ? 0.5 : 1.0;

    public string DragCaption => IsElevated ?
        Interfacing.LocalizedJsonString("/ReportPage/Captions/Elevated") :
        Interfacing.LocalizedJsonString("/ReportPage/Captions/Drop");

    public ObservableCollection<AppDataFile> CollectedFiles { get; set; }

    public new event PropertyChangedEventHandler PropertyChanged;

    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        Logger.Info($"Re/Loading page: '{GetType().FullName}'...");
        Interfacing.CurrentAppState = "blocked";

        // Execute the handler
        Page_LoadedHandler();

        // Mark as loaded
        _reportPageLoadedOnce = true;
    }

    private void Page_LoadedHandler()
    {
        // Clear available languages' list
        _reportPageSetupFinished = false;
        LanguageOptionBox.Items.Clear();
        _languageList.Clear();

        // Push all the found languages
        if (Interfacing.GetAvailableResourceLanguages(entry =>
            {
                _languageList.Add(Path.GetFileNameWithoutExtension(entry));
                LanguageOptionBox.Items.Add(Interfacing.GetLocalizedLanguageName(
                    Path.GetFileNameWithoutExtension(entry)));

                if (Path.GetFileNameWithoutExtension(entry) == AppData.Settings.AppLanguage)
                    LanguageOptionBox.SelectedIndex = LanguageOptionBox.Items.Count - 1;
            }).Count <= 0) return;

        // Mark as ready to go
        LanguageOptionButton.Flyout?.Hide();
        _blockHiddenSoundOnce = true;
        _reportPageSetupFinished = true;

        // Reload
        OnPropertyChanged();
    }

    private void LanguageOptionBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Don't react to pre-init signals
        if (!_reportPageSetupFinished) return;
        if (LanguageOptionBox.SelectedIndex < 0)
            LanguageOptionBox.SelectedItem = e.RemovedItems[0];

        // Overwrite the current language code
        AppData.Settings.AppLanguage = _languageList[LanguageOptionBox.SelectedIndex];

        // Save made changes
        AppData.Settings.SaveSettings();

        // Reload language resources
        Interfacing.LoadJsonStringResourcesEnglish();
        Interfacing.LoadJsonStringResources(AppData.Settings.AppLanguage);

        // Request page reloads
        Translator.Get.OnPropertyChanged();
        Shared.Events.RequestInterfaceReload();

        // Reload this page
        Page_LoadedHandler();
        OnPropertyChanged();
    }

    private void OptionBox_DropDownOpened(object sender, EventArgs e)
    {
        // Don't react to pre-init signals
        if (!_reportPageSetupFinished) return;

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
    }

    private void OptionBox_DropDownClosed(object sender, EventArgs e)
    {
        // Don't react to pre-init signals
        if (!_reportPageSetupFinished) return;

        // If playing is not allowed yet
        if (_blockHiddenSoundOnce)
        {
            _blockHiddenSoundOnce = false;
            return; // Don't play the sound
        }

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
    }

    private void OnPropertyChanged(string propName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
    }
    private async void FilesGrid_OnPointerPressed(object sender, PointerPressedEventArgs e)
    {
        if (IsElevated || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        try
        {
            Logger.Info("Copying collected data files to the drag context...");
            var dataObject = new DataObject();
            dataObject.Set(DataFormats.Files, CollectedFiles.Select(x => x.DataFile).Where(x => x is not null).ToList());
            await DragDrop.DoDragDrop(e, dataObject, DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }
    }

    private async void CopyFilesButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Logger.Info("Copying collected data files to a new data package...");
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            var dataObject = new DataObject();
            dataObject.Set(DataFormats.Files, CollectedFiles.Select(x => x.DataFile).Where(x => x is not null).ToList());
            if (clipboard != null) await clipboard.SetDataObjectAsync(dataObject);
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }
    }
}

public class AppDataFile(IStorageItem file)
{
    public IStorageItem DataFile { get; } = file;
    public string Name => DataFile?.Name ?? string.Empty;

    public bool IsLog => Name.EndsWith(".log") || Name.EndsWith(".txt");

    public Symbol Icon => IsLog
        ? Symbol.DocumentText
        : Symbol.Settings;
}
