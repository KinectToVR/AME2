using System.ComponentModel;
using Amethyst.Classes;
using Amethyst.Utils;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using FluentAvalonia.UI.Controls;
using Avalonia.Interactivity;

namespace Amethyst.Popups;

public sealed partial class CrashDialog : UserControl
{
    private readonly string _logFileLocation = "0";

    private readonly string _primaryButtonText = "[NOT SET]";
    private readonly string _secondaryButtonText = "[NOT SET]";
    private readonly SemaphoreSlim _semaphoreObject = new(0);

    private bool _confirmationFlyoutResult,
        _confirmationFlyoutRunning;

    public CrashDialog()
    {
        InitializeComponent();
    }

    public CrashDialog
    (
        string title = "[NO TITLE]",
        string content = "[CONTENT NOT SET]",
        string primaryButtonText = "[NOT SET]",
        string secondaryButtonText = "[NOT SET]",
        EventHandler<RoutedEventArgs> primaryButtonHandler = null,
        EventHandler<RoutedEventArgs> secondaryButtonHandler = null,
        bool accentPrimaryButton = true,
        string logFileLocation = "0"
    )
    {
        InitializeComponent();
        
        DialogTitle.Content = title;
        DialogContent.Text = content;

        // Back up
        _primaryButtonText = primaryButtonText;
        _secondaryButtonText = secondaryButtonText;
        _logFileLocation = logFileLocation;

        DialogPrimaryButton.Content = _primaryButtonText;
        DialogSecondaryButton.Content = _secondaryButtonText;

        DialogPrimaryButton.Click += primaryButtonHandler;
        DialogSecondaryButton.Click += secondaryButtonHandler;

        if (accentPrimaryButton) DialogPrimaryButton.Classes.Add("accent");

        LogFilesRun.Text = File.Exists(_logFileLocation)
            ? "If you're looking for the log file, it's"
            : "If you're looking for log files, they're";
    }

    private void LogsHyperlink_OnClick(object o, RoutedEventArgs routedEventArgs)
    {
        ISystemShell.Instance.OpenFolderAndSelectItem(File.Exists(_logFileLocation)
            ? _logFileLocation
            : Path.Join(Interfacing.TemporaryFolder.GetLocalPath(), "Logs", "Amethyst"));
    }

    private async void DiscordHyperlink_OnClick(object o, RoutedEventArgs routedEventArgs)
    {
        await Launcher.LaunchUriAsync(new Uri("https://discord.gg/YBQCRDG"));
    }

    public async Task<bool> HandlePrimaryButtonConfirmationFlyout(string content, string confirmButtonText,
        string cancelButtonText)
    {
        // Set up flyout contents
        ConfirmationFlyoutContent.Text = content;
        ConfirmationFlyoutConfirmActionButton.Content = confirmButtonText;
        ConfirmationFlyoutCancelActionButton.Content = cancelButtonText;

        ConfirmationFlyoutConfirmActionButton.IsVisible = !string.IsNullOrEmpty(confirmButtonText);
        ConfirmationFlyoutCancelActionButton.IsVisible = !string.IsNullOrEmpty(cancelButtonText);

        // Show the flyout
        _confirmationFlyoutRunning = true;
        if (FlyoutBase.GetAttachedFlyout(DialogPrimaryButton) is Flyout flyout)
            flyout.Placement = PlacementMode.TopEdgeAlignedLeft;
        FlyoutBase.ShowAttachedFlyout(DialogPrimaryButton);

        // Wait for the result
        await _semaphoreObject.WaitAsync();

        // Wait a bit
        await Task.Delay(1200);

        // Return the result
        return _confirmationFlyoutResult;
    }

    public async Task<bool> HandleSecondaryButtonConfirmationFlyout(string content, string confirmButtonText,
        string cancelButtonText)
    {
        // Set up flyout contents
        ConfirmationFlyoutContent.Text = content;
        ConfirmationFlyoutConfirmActionButton.Content = confirmButtonText;
        ConfirmationFlyoutCancelActionButton.Content = cancelButtonText;

        ConfirmationFlyoutConfirmActionButton.IsVisible = !string.IsNullOrEmpty(confirmButtonText);
        ConfirmationFlyoutCancelActionButton.IsVisible = !string.IsNullOrEmpty(cancelButtonText);

        // Show the flyout
        _confirmationFlyoutRunning = true;
        if (FlyoutBase.GetAttachedFlyout(DialogPrimaryButton) is Flyout flyout)
            flyout.Placement = PlacementMode.TopEdgeAlignedRight;
        FlyoutBase.GetAttachedFlyout(DialogPrimaryButton)?.ShowAt(DialogSecondaryButton);

        // Wait for the result
        await _semaphoreObject.WaitAsync();

        // Return the result
        return _confirmationFlyoutResult;
    }

    private void ConfirmationFlyoutConfirmActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_confirmationFlyoutRunning) return;

        // Set the result and release the semaphore
        _confirmationFlyoutResult = true;
        _semaphoreObject.Release();

        _confirmationFlyoutRunning = false;
        FlyoutBase.GetAttachedFlyout(DialogPrimaryButton)?.Hide();
    }

    private void ConfirmationFlyoutCancelActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_confirmationFlyoutRunning) return;

        // Set the result and release the semaphore
        _confirmationFlyoutResult = false;
        _semaphoreObject.Release();

        _confirmationFlyoutRunning = false;
        FlyoutBase.GetAttachedFlyout(DialogPrimaryButton)?.Hide();
    }

    private void ConfirmationFlyout_Closing(object o, CancelEventArgs cancelEventArgs)
    {
        if (!_confirmationFlyoutRunning) return;

        // Set the result and release the semaphore
        _confirmationFlyoutResult = false;
        _semaphoreObject.Release();

        _confirmationFlyoutRunning = false;
    }

    public void PrimaryButtonActionPending(bool actionPending)
    {
        ProgressRing ring = new()
        {
            IsActive = true,
            IsIndeterminate = true
        };
        Viewbox viewbox = new()
        {
            Child = ring,
            Height = 20
        };

        DialogPrimaryButton.Content = actionPending ? viewbox : _primaryButtonText;
    }

    public void SecondaryButtonActionPending(bool actionPending)
    {
        ProgressRing ring = new()
        {
            IsActive = true,
            IsIndeterminate = true
        };
        Viewbox viewbox = new()
        {
            Child = ring,
            Height = 22
        };

        DialogSecondaryButton.Content = actionPending ? viewbox : _secondaryButtonText;
    }
}
