using System.ComponentModel;
using Amethyst.Classes;
using Amethyst.Installer.ViewModels;
using Amethyst.Utils;
using Avalonia.Controls;
using FluentAvalonia.UI.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using static Amethyst.Classes.Shared.Events;

namespace Amethyst.Installer.Views;

public sealed partial class SetupError : UserControl, INotifyPropertyChanged
{
    private readonly List<string> _languageList = [];

    private bool _blockHiddenSoundOnce, _blockTipSoundOnce;
    private bool _pageSetupFinished, _pageLoadedOnce;

    public SetupError()
    {
        InitializeComponent();
        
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

    private ICustomError _error;
    public ICustomError Error
    {
        get => _error;
        set
        {
            _error = value;
            OnPropertyChanged(nameof(Error));
        }
    }
    public RaisedEvent ContinueEvent { get; set; }

    public new event PropertyChangedEventHandler PropertyChanged;

    private void Page_Loaded(object sender, RoutedEventArgs routedEventArgs)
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

        // Execute the handler
        Page_LoadedHandler();

        // Mark as loaded
        _pageLoadedOnce = true;
        MainGrid.Opacity = 1.0;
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
        LanguageOptionButton.Flyout?.Hide();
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

    private void ContinueTextBlock_Tapped(object sender, TappedEventArgs tappedEventArgs)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
        ContextTeachingTip.IsOpen = true;
    }

    private async void ActionButton_Click(object sender, RoutedEventArgs e)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        await Error.Action();
    }

    private void OnPropertyChanged(string propName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
    }

    private async void ContextTeachingTip_ActionButtonClick(TeachingTip sender, EventArgs args)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        _blockTipSoundOnce = true;
        ContextTeachingTip.IsOpen = false;

        MainGrid.Opacity = 0.0;
        await Task.Delay(500);

        ContinueEvent?.Invoke(this, EventArgs.Empty);
    }

    private void ContextTeachingTip_Closing(TeachingTip sender, TeachingTipClosingEventArgs args)
    {
        // If playing is not allowed yet
        if (_blockTipSoundOnce)
        {
            _blockTipSoundOnce = false;
            return; // Don't play the sound
        }

        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
    }
}
