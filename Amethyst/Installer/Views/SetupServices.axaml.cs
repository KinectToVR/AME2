using System.ComponentModel;
using Amethyst.Classes;
using Amethyst.Installer.ViewModels;
using Amethyst.Contract;
using Amethyst.Utils;
using Avalonia;
using Avalonia.Controls;
using FluentAvalonia.UI.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using FluentAvalonia.UI.Controls.Experimental;
using static Amethyst.Classes.Shared.Events;

namespace Amethyst.Installer.Views;

public sealed partial class SetupServices : UserControl, INotifyPropertyChanged
{
    private readonly List<string> _languageList = [];

    private bool _blockHiddenSoundOnce;
    private bool _pageSetupFinished, _pageLoadedOnce;
    private ListBox _activeServiceListBox;

    public SetupServices()
    {
        InitializeComponent();
                
        Logger.Info($"Constructing page: '{GetType().FullName}'...");
        Logger.Info("Registering a detached binary semaphore " +
                    $"reload handler for '{GetType().FullName}'...");

        NextButton = new Button
        {
            Content = "Next",
            Margin = new Thickness(0, 0, 10, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Classes = { "accent" }
        };

        NextButton.Click += SetupData.LimitedSetup ? NextButtonNextPageOnClick : NextButton_Click;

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

    private Button NextButton { get; }
    public RaisedEvent ContinueEvent { get; set; }

    private List<SetupPlugin> _services = [];
    public List<SetupPlugin> Services
    {
        get => _services;
        set
        {
            _services = value ?? [];
            OnPropertyChanged(nameof(Services));
            OnPropertyChanged(nameof(GroupedServices));
        }
    }

    private (Control Container, SetupPlugin Item)? SelectedService { get; set; }
    private List<IDependency> DependenciesToInstall { get; set; }
    private List<IFix> FixesToApply { get; set; }
	private SemaphoreSlim NextButtonClickedSemaphore { get; } = new(0);

    public List<SetupPluginGroup> GroupedServices =>
        (Services ?? []).GroupBy(
            service => service.CoreSetupData?.GroupName ?? string.Empty,
            service => service,
            (groupName, plugins) =>
                new SetupPluginGroup
                {
                    Name = groupName,
                    Plugins = plugins.ToList()
                }
        ).ToList();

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

    private void ContextTextBlock_Tapped(object sender, TappedEventArgs tappedEventArgs)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
        ContextTeachingTip.IsOpen = true;
    }

    private void ContextTeachingTip_Closing(TeachingTip sender, TeachingTipClosingEventArgs args)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
    }
    private async void PluginListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ListBox listBox) return;

        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        var selected = listBox.SelectedItem as SetupPlugin;
        if (selected is not null && !selected.IsEnabled)
        {
            listBox.SelectedItem = null;
            return;
        }

        if (selected is not null)
        {
            if (_activeServiceListBox is not null && _activeServiceListBox != listBox)
                _activeServiceListBox.SelectedItem = null;

            _activeServiceListBox = listBox;
            SelectedService = (listBox.ContainerFromItem(selected), selected);
        }
        else if (_activeServiceListBox == listBox)
        {
            SelectedService = null;
            _activeServiceListBox = null;
        }

        if (SelectedService is not null)
        {
            if (!NextButtonContainer.Children.Contains(NextButton))
                NextButtonContainer.Children.Add(NextButton);
            NextButton.Opacity = 1.0;
        }
        else
        {
            NextButton.Opacity = 0.0;
            await Task.Delay(500);
            if (SelectedService is null)
                NextButtonContainer.Children.Remove(NextButton);
        }
    }

    private async void NextButton_Click(object sender, RoutedEventArgs e)
    {
        // Omit this handler during setup
        if (InterfaceBlockerGrid.IsHitTestVisible || SelectedService is null) return;

        // De-nullify the selected service
        var service = SelectedService.Value;
        if (service.Item.DependencyInstaller?.Dependencies
                .All(x => x.IsInstalled) ?? true)
        {
            NextButtonNextPageOnClick(sender, e);
            return; // Don't care anymore
        }

        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        InterfaceBlockerGrid.Opacity = 0.35;
        InterfaceBlockerGrid.IsHitTestVisible = true;
        NextButton.IsEnabled = false; // Disable
        await Task.Delay(200); // Wait a bit

        /* Forward animation */

        var animationGuid = Guid.NewGuid().ToString();
        var backAnimationGuid = Guid.NewGuid().ToString();

        MainPluginScrollViewer.ScrollToElement(service.Container, false);
        await Task.Delay(500); // Wait a bit here

        // Prepare for the animation
        var animation = ConnectedAnimationService.GetForView(TopLevel.GetTopLevel(this))
            .PrepareToAnimate(animationGuid, service.Container);

        service.Item.InstallHandler.HideProgress = true;
        service.Item.InstallHandler.NoProgress = true;
        service.Item.InstallHandler.ProgressIndeterminate = false;
        service.Item.InstallHandler.CirclePending = true;
        service.Item.InstallHandler.StageName = Interfacing.LocalizedJsonString("/Installer/Views/Setup/Dep/Select");
        service.Item.InstallHandler.OnPropertyChanged();

        animation.Configuration = new DirectConnectedAnimationConfiguration();

        service.Container.Opacity = 0.0;
        ConnectedAnimationService.GetForView(TopLevel.GetTopLevel(this))
            .GetAnimation(animationGuid)?.TryStart(ServiceSetupGrid);

        ServiceSetupGrid.IsVisible = true;
        ServiceSetupGrid.Opacity = 1.0;
        SetupItems.ItemsSource = new List<SetupPlugin> { service.Item };

        /* Service setup */

        DependenciesToInstall = service.Item.DependencyInstaller?.Dependencies
            .Where(x => x is { IsMandatory: true, IsInstalled: false }).ToList();

        FixesToApply = service.Item.DependencyInstaller?.Fixes
	        .Where(x => x is { IsMandatory: true, IsNecessary: true }).ToList();

		// Enable the 'next button and wait
		NextButton.Click += NextButtonOnClick;
        NextButton.IsEnabled = true;

        await NextButtonClickedSemaphore.WaitAsync();
        NextButton.Click -= NextButtonOnClick;
        NextButton.IsEnabled = false;

		// Skip the animation if there's nothing to install
		if (!(DependenciesToInstall?.Any() ?? true) &&
		    !(FixesToApply?.Any() ?? true)) goto backAnim;

		// Block user input
		service.Item.DependencySetupPending = true;
        service.Item.OnPropertyChanged();

        // Loop over all dependencies and install them
        foreach (var dependency in DependenciesToInstall ?? [])
        {
            eula:
            if (!string.IsNullOrEmpty(dependency.InstallerEula))
            {
                // Set the progress indicator and title
                service.Item.InstallHandler.NoProgress = true;
                service.Item.InstallHandler.HideProgress = true;
                service.Item.InstallHandler.ProgressIndeterminate = true;

                service.Item.InstallHandler.StageName =
                    Interfacing.LocalizedJsonString("/Installer/Views/Setup/Dep/Eula");
                service.Item.InstallHandler.OnPropertyChanged();
                await Task.Delay(2500);

                // Set up EULA values and open the flyout
                EulaHeader.Text = "{0} EULA".Format(dependency.Name);
                EulaText.Markdown = dependency.InstallerEula;
                (Resources["EulaFlyout"] as Flyout)?.ShowAt(MainGrid);

                // Wait for the eula flyout to be closed
                await Shared.Main.EulaFlyoutClosed.WaitAsync();

                // Validate the result and try again
                if (!Shared.Main.EulaFlyoutResult) goto eula;
            }

            // The EULA must have already been accepted, install now
            service.Item.InstallHandler.NoProgress = false;
            service.Item.InstallHandler.StageName = " ";
            await service.Item.PerformDependencyInstallation(dependency);
            service.Item.InstallHandler.NoProgress = true;
        }

        // Loop over all fixes and apply them
        foreach (var fix in FixesToApply ?? [])
		{
	        eula:
	        if (!string.IsNullOrEmpty(fix.InstallerEula))
	        {
		        // Set the progress indicator and title
		        service.Item.InstallHandler.NoProgress = true;
		        service.Item.InstallHandler.HideProgress = true;
		        service.Item.InstallHandler.ProgressIndeterminate = true;

		        service.Item.InstallHandler.StageName =
			        Interfacing.LocalizedJsonString("/Installer/Views/Setup/Dep/Eula");
		        service.Item.InstallHandler.OnPropertyChanged();
		        await Task.Delay(2500);

		        // Set up EULA values and open the flyout
		        EulaHeader.Text = "{0} EULA".Format(fix.Name);
		        EulaText.Markdown = fix.InstallerEula;
                (Resources["EulaFlyout"] as Flyout)?.ShowAt(MainGrid);

		        // Wait for the eula flyout to be closed
		        await Shared.Main.EulaFlyoutClosed.WaitAsync();

		        // Validate the result and try again
		        if (!Shared.Main.EulaFlyoutResult) goto eula;
	        }

	        // The EULA must have already been accepted, install now
	        service.Item.InstallHandler.NoProgress = false;
	        service.Item.InstallHandler.StageName = " ";
	        await service.Item.PerformFixApplication(fix);
	        service.Item.InstallHandler.NoProgress = true;
        }

		/* Back animation */

		// Mark as done, wait a bit and go back
		service.Item.InstallHandler.HideProgress = true;
        service.Item.InstallHandler.NoProgress = true;
        service.Item.InstallHandler.ProgressIndeterminate = false;
        service.Item.InstallHandler.CirclePending = false;

        service.Item.InstallHandler.StageName = Interfacing.LocalizedJsonString("/Installer/Views/Setup/Dep/Success")
            .Format(service.Item.Name);
        service.Item.InstallHandler.OnPropertyChanged();
        await Task.Delay(2500);

        // Prepare for the animation
        backAnim:
        var backAnimation = ConnectedAnimationService.GetForView(TopLevel.GetTopLevel(this))
            .PrepareToAnimate(backAnimationGuid, ServiceSetupGrid);

        backAnimation.Configuration = new DirectConnectedAnimationConfiguration();

        ServiceSetupGrid.IsVisible = false;
        ServiceSetupGrid.Opacity = 0.0;
        ConnectedAnimationService.GetForView(TopLevel.GetTopLevel(this))
            .GetAnimation(backAnimationGuid)?.TryStart(service.Container);

        service.Container.Opacity = 1.0;
        await Task.Delay(500); // Wait a bit here

        NextButton.Click -= NextButton_Click;
        NextButton.Click += NextButtonNextPageOnClick;

        InterfaceBlockerGrid.Opacity = 0.0;
        NextButton.IsEnabled = true;
    }

    private void NextButtonOnClick(object sender, RoutedEventArgs e)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        NextButtonClickedSemaphore.Release();
    }

    private async void NextButtonNextPageOnClick(object sender, RoutedEventArgs e)
    {
        // Save the selected service to the default configuration
        try
        {
            // Overwrite the data
            DefaultSettings.ServiceEndpoint =
                SelectedService?.Item.Guid.Replace(":SETUP", string.Empty);
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
        }

        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);

        MainGrid.Opacity = 0.0;
        await Task.Delay(500);

        ContinueEvent?.Invoke(this, EventArgs.Empty);
    }

    private void DependencyCheckBox_Toggled(object sender, RoutedEventArgs e)
    {
        if (((sender as CheckBox)?.DataContext as IDependency) is null) return;
        AppSounds.PlayAppSound(((CheckBox)sender).IsChecked ?? false
            ? AppSounds.AppSoundType.ToggleOn
            : AppSounds.AppSoundType.ToggleOff);

        // Find the dependency that's been enabled or disabled
        var dependency = ((CheckBox)sender).DataContext as IDependency;

        // Add or remove it, depending on the checkbox value
        if (((CheckBox)sender).IsChecked ?? false)
            DependenciesToInstall.Add(dependency);
        else DependenciesToInstall.Remove(dependency);
    }

    private void EulaFlyout_Opening(object sender, EventArgs e)
    {
        InterfaceBlockerGrid.Opacity = 0.35;
        InterfaceBlockerGrid.IsHitTestVisible = true;
        Shared.Main.EulaFlyoutResult = false;
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Show);
    }

    private void EulaFlyout_Closed(object sender, EventArgs e)
    {
        InterfaceBlockerGrid.Opacity = 0.0;
        InterfaceBlockerGrid.IsHitTestVisible = false;
        Shared.Main.EulaFlyoutClosed?.Release();
    }

    private void EulaFlyout_Closing(object sender, CancelEventArgs e)
    {
        // Play a sound
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Hide);
    }

    private void AcceptEulaButton_Click(object sender, RoutedEventArgs e)
    {
        // Set the result
        Shared.Main.EulaFlyoutResult = true;

        // Close the EULA flyout
        (Resources["EulaFlyout"] as Flyout)?.Hide();
    }

    private void OnPropertyChanged(string propName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
    }
}
