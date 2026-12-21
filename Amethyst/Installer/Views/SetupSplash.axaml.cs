using System.ComponentModel;
using Amethyst.Classes;
using Amethyst.Installer.ViewModels;
using Amethyst.Utils;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using static Amethyst.Classes.Shared.Events;

namespace Amethyst.Installer.Views;

public sealed partial class SetupSplash : UserControl, INotifyPropertyChanged
{
    private readonly List<string> _languageList = [];

    private bool _blockHiddenSoundOnce;
    private bool _pageSetupFinished, _pageLoadedOnce;
    private VlcBitmapPlayer _bgVideoPlayer;

    public bool AnimateEnding { get; set; } = true;
    public TimeSpan? ShowWait { get; set; } = null;

    public SetupSplash()
    {
        InitializeComponent();
        Unloaded += (_, _) => StopBackgroundVideo();
        
        Logger.Info($"Constructing page: '{GetType().FullName}'...");
        Logger.Info("Registering a detached binary semaphore " +
                    $"reload handler for '{GetType().FullName}'...");

        Task.Run(() =>
        {
            while (true)
            {
                // Wait for a reload signal (blocking)
                ReloadVendorPagesEvent.WaitOne();

                // Reload & restart the waiting loop
                if (_pageLoadedOnce)
                    Dispatcher.UIThread.Post(Page_LoadedHandler);

                // Reset the event
                ReloadVendorPagesEvent.Reset();
            }
        });
    }

    private ICustomSplash _splash;
    public ICustomSplash Splash
    {
        get => _splash;
        set
        {
            _splash = value;
            OnPropertyChanged(nameof(Splash));
        }
    }

    public new event PropertyChangedEventHandler PropertyChanged;

    private async void Page_Loaded(object sender, RoutedEventArgs routedEventArgs)
    {
        Logger.Info($"Re/Loading page: '{GetType().FullName}'...");

        if (!_pageLoadedOnce)
        {
            Shared.Main.Window.Activated += (_, args) =>
            {
                if (_pageLoadedOnce)
                    Dispatcher.UIThread.Post(() =>
                    {
                        AppTitleLabel.Opacity = 1.0;
                    });
            };

            Shared.Main.Window.Deactivated += (_, args) =>
            {
                if (_pageLoadedOnce)
                    Dispatcher.UIThread.Post(() =>
                    {
                        AppTitleLabel.Opacity = 0.5;
                    });
            };
        }

        if (!_pageLoadedOnce && (Splash?.ShowVideo ?? false))
        {
            StartBackgroundVideo();
        }

        // Execute the handler
        Page_LoadedHandler();

        // Mark as loaded
        _pageLoadedOnce = true;

        if (ShowWait.HasValue) await Task.Delay(ShowWait.Value);
        MainGrid.Opacity = 1.0; // Show the splash now
    }

    private void Page_LoadedHandler()
    {
        // Clear available languages' list
        _pageSetupFinished = false;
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
        LanguageComboButton.Flyout?.Hide();
        _blockHiddenSoundOnce = true;
        _pageSetupFinished = true;

        // Reload
        OnPropertyChanged();
    }

    private void LanguageOptionBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Don't react to pre-init signals
        if (!_pageSetupFinished) return;
        if (LanguageOptionBox.SelectedIndex < 0)
        {
            if (e.RemovedItems.Count > 0) LanguageOptionBox.SelectedItem = e.RemovedItems[0];
            return;
        }

        // Overwrite the current language code
        AppData.Settings.AppLanguage = _languageList[LanguageOptionBox.SelectedIndex];

        // Save made changes
        AppData.Settings.SaveSettings();

        // Reload language resources
        Interfacing.LoadJsonStringResourcesEnglish();
        Interfacing.LoadJsonStringResources(AppData.Settings.AppLanguage);

        // Request page reloads
        Translator.Get.OnPropertyChanged();
        RequestInterfaceReload();

        // Reload this page
        Page_LoadedHandler();
        OnPropertyChanged();
    }

    private void StartBackgroundVideo()
    {
        StopBackgroundVideo();
        _bgVideoPlayer = new VlcBitmapPlayer(1280, 720);
        _bgVideoPlayer.Initialize(
            BackgroundVideoElement,
            "avares://Amethyst/Assets/Visuals/SetupPost.mp4",
            "SetupPost.mp4",
            autoPlay: true);
    }

    private void StopBackgroundVideo()
    {
        _bgVideoPlayer?.Dispose();
        _bgVideoPlayer = null;
    }

    private void OptionBox_DropDownOpened(object sender, EventArgs e)
    {
        // Don't react to pre-init signals
        if (!_pageSetupFinished) return;

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
    }

    private void OptionBox_DropDownClosed(object sender, EventArgs e)
    {
        // Don't react to pre-init signals
        if (!_pageSetupFinished) return;

        // If playing is not allowed yet
        if (_blockHiddenSoundOnce)
        {
            _blockHiddenSoundOnce = false;
            return; // Don't play the sound
        }

        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
    }

    private async void ActionButton_Click(object sender, RoutedEventArgs e)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        if (AnimateEnding)
        {
            MainGrid.Opacity = 0.0;
            await Task.Delay(500);
        }

        await Splash.Action();
    }

    private async void BottomTextBlock_Tapped(object sender, TappedEventArgs tappedEventArgs)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        await Splash.BottomTextAction();
    }

    private void OnPropertyChanged(string propName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
    }
}
