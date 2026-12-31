using System.Collections.ObjectModel;
using Amethyst.Classes;
using Amethyst.Services.Relay;
using Amethyst.Utils;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FluentAvalonia.UI.Controls;

namespace Amethyst.Controls.Relay;

public sealed record ConnectedClientItem(
    string ClientId,
    string ClientName,
    string MetricsText,
    string TransportLabel);

internal static class RelayLocalizationHelper
{
    public static string Get(string key, string fallback)
    {
        var value = Translator.Get.String(key);
        return string.IsNullOrEmpty(value) || string.Equals(value, key, StringComparison.Ordinal)
            ? fallback
            : value;
    }
}

public partial class RelaySenderSettingsControl : UserControl
{
    private readonly ObservableCollection<ConnectedClientItem> _connectedClients = [];

    private DispatcherTimer _refreshTimer;
    private bool _suppressEvents;

    public RelaySenderSettingsControl()
    {
        InitializeComponent();

        ConnectedClientsItemsControl.ItemsSource = _connectedClients;

        if (!Design.IsDesignMode)
            LoadSettingsToControls();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Design.IsDesignMode) return;

        LoadSettingsToControls();
        RefreshLiveState();

        RelayManager.Instance.Sender.StateChanged += OnSenderStateChanged;

        _refreshTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _refreshTimer.Tick += OnRefreshTimerTick;
        _refreshTimer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (Design.IsDesignMode) return;

        RelayManager.Instance.Sender.StateChanged -= OnSenderStateChanged;

        if (_refreshTimer is not null)
        {
            _refreshTimer.Stop();
            _refreshTimer.Tick -= OnRefreshTimerTick;
        }
    }

    private void OnSenderStateChanged()
    {
        Dispatcher.UIThread.Post(RefreshLiveState);
    }

    private void OnRefreshTimerTick(object sender, EventArgs e)
    {
        RefreshLiveState();
    }

    private void LoadSettingsToControls()
    {
        _suppressEvents = true;
        try
        {
            AppData.Settings.EnsureRelayDefaults();
            var settings = AppData.Settings.RelaySender;

            DisplayNameTextBox.Text = string.IsNullOrWhiteSpace(settings.DisplayName)
                ? Environment.MachineName
                : settings.DisplayName;
            PortNumberBox.Value = Math.Clamp(settings.Port, 1024, 65535);
            DiscoverableToggle.IsChecked = settings.DiscoverableOnLan;
            ForceTcpToggle.IsChecked = settings.ForceTcpOnly;
        }
        finally
        {
            _suppressEvents = false;
        }

        RefreshLocalAddresses(force: true);
    }

    private void RefreshLiveState()
    {
        var sender = RelayManager.Instance.Sender;
        var isRunning = sender.IsRunning;

        ListeningStatusCard.IsVisible = isRunning;
        ConnectedClientsCard.IsVisible = isRunning;

        if (isRunning)
        {
            var listeningFormat = RelayLocalizationHelper.Get(
                "/Relay/Sender/ListeningOn",
                "Listening on 0.0.0.0:{0}");
            ListeningStatusText.Text = listeningFormat.Format(sender.BoundPort.ToString());

            var txHz = sender.TxHz;
            SenderTxHzText.Text = txHz > 0.5 ? $"{txHz:0} Hz" : string.Empty;

            if (sender.UsedFallbackPort)
            {
                var fallbackFormat = RelayLocalizationHelper.Get(
                    "/Relay/Sender/BoundPortFallback",
                    "Port {0} is already in use. Listening on port {1} instead.");
                FallbackPortInfoBar.Message = fallbackFormat.Format(
                    sender.DesiredPort.ToString(),
                    sender.BoundPort.ToString());
                FallbackPortInfoBar.IsVisible = true;
            }
            else
            {
                FallbackPortInfoBar.IsVisible = false;
            }

            var clients = sender.ConnectedClients;
            _connectedClients.Clear();
            foreach (var c in clients)
            {
                var rttText = c.RttMs > 0 ? $"{c.RttMs:0.0} ms" : "-- ms";
                var hzText = txHz > 0.5 ? $"{txHz:0} Hz" : "0 Hz";
                _connectedClients.Add(new ConnectedClientItem(
                    c.ClientId,
                    c.ClientName,
                    $"{c.RemoteEndPoint}  |  {rttText}  |  {hzText}",
                    c.UsingTcpFallback ? "TCP" : "UDP"));
            }

            var hasClients = _connectedClients.Count > 0;
            NoClientsText.IsVisible = !hasClients;
            ConnectedClientsItemsControl.IsVisible = hasClients;
        }
        else
        {
            FallbackPortInfoBar.IsVisible = false;
            _connectedClients.Clear();
        }

        RefreshLocalAddresses(force: false);
    }

    private void RefreshLocalAddresses(bool force)
    {
        if (!force && !string.IsNullOrEmpty(LocalAddressesText.Text))
            return;

        var ips = RelayNetworkUtils.GetLocalIPv4Addresses();
        LocalAddressesText.Text = ips.Count == 0
            ? "127.0.0.1"
            : string.Join(", ", ips);
    }

    private void CommitDisplayName()
    {
        if (_suppressEvents) return;

        var trimmed = DisplayNameTextBox.Text?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            trimmed = Environment.MachineName;
            _suppressEvents = true;
            DisplayNameTextBox.Text = trimmed;
            _suppressEvents = false;
        }

        var settings = AppData.Settings.RelaySender;
        if (string.Equals(settings.DisplayName, trimmed, StringComparison.Ordinal))
            return;

        settings.DisplayName = trimmed;
        AppData.Settings.SaveSettings();

        if (Interfacing.IsRelaySenderMode || RelayManager.Instance.Sender.IsRunning)
            _ = RelayManager.Instance.SyncModeAsync();
    }

    private void DisplayNameTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        CommitDisplayName();
    }

    private void DisplayNameTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitDisplayName();
            TopLevel.GetTopLevel(this)?.FocusManager?.ClearFocus();
            e.Handled = true;
        }
    }

    private void PortNumberBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_suppressEvents || double.IsNaN(args.NewValue))
            return;

        var newPort = Math.Clamp((int)Math.Round(args.NewValue), 1024, 65535);
        var settings = AppData.Settings.RelaySender;
        if (settings.Port == newPort)
            return;

        settings.Port = newPort;
        AppData.Settings.SaveSettings();
        RefreshLocalAddresses(force: true);

        if (Interfacing.IsRelaySenderMode || RelayManager.Instance.Sender.IsRunning)
            _ = RelayManager.Instance.SyncModeAsync();
    }

    private void DiscoverableToggle_IsCheckedChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;

        var enabled = DiscoverableToggle.IsChecked ?? false;
        var settings = AppData.Settings.RelaySender;
        if (settings.DiscoverableOnLan == enabled)
            return;

        settings.DiscoverableOnLan = enabled;
        AppData.Settings.SaveSettings();
        AppSounds.PlayAppSound(enabled ? AppSounds.AppSoundType.ToggleOn : AppSounds.AppSoundType.ToggleOff);

        if (RelayManager.Instance.Sender.IsRunning)
        {
            if (enabled)
            {
                RelayManager.Instance.DiscoveryResponder.Start();
                RelayManager.Instance.DiscoveryResponder.SendAnnounce();
            }
            else
            {
                RelayManager.Instance.DiscoveryResponder.Stop();
            }
        }
    }

    private void ForceTcpToggle_IsCheckedChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;

        var forceTcp = ForceTcpToggle.IsChecked ?? false;
        var settings = AppData.Settings.RelaySender;
        if (settings.ForceTcpOnly == forceTcp)
            return;

        settings.ForceTcpOnly = forceTcp;
        AppData.Settings.SaveSettings();
        AppSounds.PlayAppSound(forceTcp ? AppSounds.AppSoundType.ToggleOn : AppSounds.AppSoundType.ToggleOff);

        if (Interfacing.IsRelaySenderMode || RelayManager.Instance.Sender.IsRunning)
            _ = RelayManager.Instance.SyncModeAsync();
    }

    private void KickClientButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: ConnectedClientItem item })
            return;

        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        RelayManager.Instance.Sender.KickClient(item.ClientId);
    }
}
