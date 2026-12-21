using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Amethyst.Classes;
using Amethyst.Utils;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace Amethyst.Popups;

public sealed partial class Blocked : UserControl, INotifyPropertyChanged
{
    private readonly List<string> _languageList = [];
    private bool _blockedPageSetupFinished, _blockedPageLoadedOnce;

    private bool _blockHiddenSoundOnce;

    [SetsRequiredMembers]
    public Blocked() : this(string.Empty, [])
    {
    }

    [SetsRequiredMembers]
    public Blocked(string blockedPluginName, List<BlockingProcess> blockers)
    {
        InitializeComponent();
        
        Logger.Info($"Constructing page: '{GetType().FullName}'...");

        BlockedPluginName = blockedPluginName;
        Blockers = new ObservableCollection<BlockingProcess>(blockers);

        Logger.Info("Registering a detached binary semaphore " +
                    $"reload handler for '{GetType().FullName}'...");

        Task.Run(() =>
        {
            while (true)
            {
                // Wait for a reload signal (blocking)
                Shared.Events.ReloadVendorPagesEvent.WaitOne();

                // Reload & restart the waiting loop
                if (_blockedPageLoadedOnce && Interfacing.CurrentAppState == "blocked")
                    Dispatcher.UIThread.Post(Page_LoadedHandler);

                // Reset the event
                Shared.Events.ReloadVendorPagesEvent.Reset();
            }
        });

        Blockers.ToList().ForEach(x =>
            Task.Run(async () =>
            {
                while (true)
                {
                    if (x.Process.HasExited)
                    {
                        Dispatcher.UIThread.Post(() => ProcessOnExited(this, new DoWorkEventArgs(x)));
                        return; // That's all, exit this thread to save system resources
                    }

                    // Wait for process shutdown
                    await Task.Delay(1000);
                }
            }));
    }

    public required string BlockedPluginName { get; set; }
    public required ObservableCollection<BlockingProcess> Blockers { get; set; }
    public required Host ParentWindow { get; set; }

    private Process IndexProcess { get; set; }

    public string SkipUpdatingText => Interfacing.LocalizedJsonString(
        "/BlockedPage/Buttons/Skip").Format(BlockedPluginName);

    public string BlockedHeaderText => Interfacing.LocalizedJsonString(
        "/BlockedPage/Headers/Blocked").Format(BlockedPluginName);

    public string BlockedMessageText => Interfacing.LocalizedJsonString(
        "/BlockedPage/Contents/Blocked").Format(BlockedPluginName);

    public new event PropertyChangedEventHandler PropertyChanged;

    private void ProcessOnExited(object sender, DoWorkEventArgs e)
    {
        // Remove this process from the waiting queue
        Blockers.Remove(e.Argument as BlockingProcess);
        OnPropertyChanged(); // Refresh this data view

        // Check if all processes exited, continue
        if (Blockers.Any()) return;

        // Set success, close the parent window
        ParentWindow.Result = true;
        ParentWindow.Close();
    }

    private void Page_Loaded(object sender, RoutedEventArgs routedEventArgs)
    {
        Logger.Info($"Re/Loading page: '{GetType().FullName}'...");
        Interfacing.CurrentAppState = "blocked";

        // Execute the handler
        Page_LoadedHandler();

        // Mark as loaded
        _blockedPageLoadedOnce = true;
    }

    private void Page_LoadedHandler()
    {
        // Clear available languages' list
        _blockedPageSetupFinished = false;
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
        _blockedPageSetupFinished = true;

        // Reload
        OnPropertyChanged();
    }

    private void LanguageOptionBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Don't react to pre-init signals
        if (!_blockedPageSetupFinished) return;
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
        if (!_blockedPageSetupFinished) return;

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
    }

    private void OptionBox_DropDownClosed(object sender, EventArgs e)
    {
        // Don't react to pre-init signals
        if (!_blockedPageSetupFinished) return;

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

    private void KillProcessButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.DataContext is not BlockingProcess process) return;

        // If the blocking process is running as administrator, show an additional dialog
        if (process.IsElevated)
        {
            IndexProcess = process.Process; // Reference the process for children views
            (Resources["PermissionsFlyout_Open"] as Flyout)?.ShowAt(((Button)sender).Parent as Control);
        }

        // Else try to kill it
        else
        {
            try
            {
                // If we want to kill server, shut down monitor first
                if (process.Process.ProcessName == "vrserver")
                    Process.GetProcessesByName("vrmonitor").FirstOrDefault()?.Kill();

                process.Process.Kill(); // Now kill the actual process
            }
            catch (Exception ex)
            {
                Logger.Error(ex);
            }
        }
    }

    private void CancelElevationButton_Click(object sender, RoutedEventArgs e)
    {
        // Hide the flyout, canceled by user
        (Resources["PermissionsFlyout_Open"] as Flyout)?.Hide();
    }

    private void ElevatedKillButton_Click(object sender, RoutedEventArgs e)
    {
        Logger.Info("Restart requested: trying to restart the app...");

        var processPath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(processPath) || !File.Exists(processPath))
            processPath = OperatingSystem.IsWindows()
                ? Interfacing.ProgramLocation.FullName.Replace(".dll", ".exe")
                : Interfacing.ProgramLocation.FullName;

        // If we've found who asked
        if (!File.Exists(processPath)) return;

        // Log the caller
        Logger.Info($"The current caller process is: {processPath}");

        var psi = new ProcessStartInfo
        {
            FileName = processPath,
            Arguments = $"Kill {IndexProcess.Id}"
        };

        if (OperatingSystem.IsWindows())
        {
            psi.UseShellExecute = true;
            psi.Verb = "runas"; // Force UAC prompt
        }

        // Start amethyst process kill slave
        Process.Start(psi);
    }

    private void CancelUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        // Close the parent window
        ParentWindow.Close();
    }

    private void FluentSymbolIcon_Tapped(object sender, TappedEventArgs e)
    {
        if (sender is Control control)
            (Resources["PermissionsFlyout_Info"] as Flyout)?.ShowAt(control);
    }
}

public class BlockingProcess : INotifyPropertyChanged
{
    public FileInfo ProcessPath { get; set; }
    public Process Process { get; set; }
    public bool IsElevated { get; set; }

    public Bitmap ProcessImage => ISystemShell.Instance.GetFileIcon(ProcessPath.FullName);

    public bool ProcessInvalid => !ProcessPath.Exists;
    public bool IsNotElevated => !IsElevated;
    public event PropertyChangedEventHandler PropertyChanged;

    protected virtual void OnPropertyChanged(string propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
