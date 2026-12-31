using System.Collections.ObjectModel;
using Amethyst.Classes;
using Amethyst.Services.Relay;
using Amethyst.Utils;
using Amethyst.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;

namespace Amethyst.Controls.Relay;

public sealed record RelayHostDeviceItem(
    string DisplayName,
    string Subtitle,
    bool HasSubtitle,
    IBrush StatusBrush);

public partial class RelayRemoteDeviceSettingsControl : UserControl
{
    private readonly RelayRemoteDevice _device;
    private readonly ObservableCollection<RelayHostDeviceItem> _hostDevices = [];

    private RelayDiscoveryClient _discoveryClient;
    private DispatcherTimer _refreshTimer;
    private bool _suppressEvents;

    public RelayRemoteDeviceSettingsControl() : this(null)
    {
    }

    public RelayRemoteDeviceSettingsControl(RelayRemoteDevice device)
    {
        _device = device;
        InitializeComponent();

        HostDevicesItemsControl.ItemsSource = _hostDevices;

        EndpointAutoCompleteBox.ItemFilter = (search, item) =>
        {
            if (item is not DiscoveredRelayHost host)
                return false;
            if (string.IsNullOrWhiteSpace(search))
                return true;
            return host.SuggestionLabel.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                   host.EndpointText.Contains(search, StringComparison.OrdinalIgnoreCase);
        };

        EndpointAutoCompleteBox.ItemSelector = (_, item) =>
            item is DiscoveredRelayHost host ? host.EndpointText : item?.ToString();

        if (!Design.IsDesignMode && _device is not null)
            LoadConnectionFields();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Design.IsDesignMode || _device is null) return;

        LoadConnectionFields();
        RefreshLiveMetrics();
        StartDiscovery();

        _device.StateChanged += OnDeviceOrClientStateChanged;
        if (_device.Client is not null)
            _device.Client.ConnectionStateChanged += OnDeviceOrClientStateChanged;

        _refreshTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _refreshTimer.Tick += OnRefreshTimerTick;
        _refreshTimer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (Design.IsDesignMode) return;

        StopDiscovery();

        if (_device is not null)
        {
            _device.StateChanged -= OnDeviceOrClientStateChanged;
            if (_device.Client is not null)
                _device.Client.ConnectionStateChanged -= OnDeviceOrClientStateChanged;
        }

        if (_refreshTimer is not null)
        {
            _refreshTimer.Stop();
            _refreshTimer.Tick -= OnRefreshTimerTick;
        }
    }

    private void StartDiscovery()
    {
        StopDiscovery();
        _discoveryClient = new RelayDiscoveryClient();
        EndpointAutoCompleteBox.ItemsSource = _discoveryClient.DiscoveredHosts;
        _discoveryClient.Start(AppData.Settings.RelaySender?.InstanceId);
    }

    private void StopDiscovery()
    {
        var client = _discoveryClient;
        _discoveryClient = null;
        if (client is not null)
        {
            EndpointAutoCompleteBox.ItemsSource = null;
            client.Stop();
            client.Dispose();
        }
    }

    private void OnDeviceOrClientStateChanged()
    {
        Dispatcher.UIThread.Post(RefreshLiveMetrics);
    }

    private void OnRefreshTimerTick(object sender, EventArgs e)
    {
        RefreshLiveMetrics();
    }

    private void LoadConnectionFields()
    {
        if (_device is null) return;

        _suppressEvents = true;
        try
        {
            var record = RelayManager.Instance.ReceiverProvider.GetConnectionRecord(_device.ConnectionId);
            var host = record?.Host ?? _device.Host;
            var port = record?.Port ?? _device.Port;

            EndpointAutoCompleteBox.Text = string.IsNullOrWhiteSpace(host) ? string.Empty : $"{host}:{port}";
            ForceTcpToggle.IsChecked = record?.PreferTcpOnly ?? _device.Client?.PreferTcpOnly ?? false;
            EndpointErrorInfoBar.IsVisible = false;
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private void RefreshLiveMetrics()
    {
        if (_device is null) return;

        var provider = RelayManager.Instance.ReceiverProvider;
        var client = _device.Client ?? provider.GetClient(_device.ConnectionId);
        var isConnected = client?.IsConnected ?? false;

        StatusTextBlock.Text = isConnected
            ? RelayLocalizationHelper.Get("/Relay/Receiver/StatusConnected", "Connected")
            : RelayLocalizationHelper.Get("/Relay/Receiver/StatusDisconnected", "Disconnected");

        StatusDot.Fill = ResolveStatusBrush(isConnected);

        if (isConnected && client is not null)
        {
            TransportBadge.IsVisible = true;
            TransportBadgeText.Text = client.UsingTcpFallback ? "TCP" : "UDP";

            var rttText = client.RttMs > 0 ? $"{client.RttMs:0.0} ms" : "-- ms";
            var hzText = client.RxHz > 0.5 ? $"{client.RxHz:0} Hz" : "0 Hz";
            MetricsSummaryText.Text = $"{client.Host}:{client.Port}  |  {rttText}  |  {hzText}";
            MetricsSummaryText.IsVisible = true;
        }
        else
        {
            TransportBadge.IsVisible = false;
            MetricsSummaryText.IsVisible = false;
        }

        var lastError = client?.LastError;
        LastErrorText.Text = lastError ?? string.Empty;
        LastErrorText.IsVisible = !isConnected && !string.IsNullOrWhiteSpace(lastError);

        RefreshHostDevicesList();
    }

    private void RefreshHostDevicesList()
    {
        if (_device is null) return;

        var siblingDevices = RelayManager.Instance.ReceiverProvider.Devices
            .OfType<RelayRemoteDevice>()
            .Where(d => string.Equals(d.ConnectionId, _device.ConnectionId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        _hostDevices.Clear();
        foreach (var dev in siblingDevices)
        {
            var subtitle = !string.IsNullOrWhiteSpace(dev.OriginPluginName)
                ? dev.OriginPluginName
                : dev.DetailSubtitle;
            _hostDevices.Add(new RelayHostDeviceItem(
                dev.DisplayName,
                subtitle,
                !string.IsNullOrWhiteSpace(subtitle),
                ResolveStatusBrush(dev.DeviceStatus == 0)));
        }
    }

    private IBrush ResolveStatusBrush(bool ok)
    {
        var key = ok ? "SystemFillColorSuccessBrush" : "SystemFillColorNeutralBrush";
        if (this.TryFindResource(key, ActualThemeVariant, out var res) && res is IBrush brush)
            return brush;
        return ok ? Brushes.LimeGreen : Brushes.Gray;
    }

    private void EndpointAutoCompleteBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (EndpointAutoCompleteBox.SelectedItem is DiscoveredRelayHost selected)
        {
            EndpointAutoCompleteBox.Text = selected.EndpointText;
            EndpointErrorInfoBar.IsVisible = false;
        }
    }

    private void EndpointAutoCompleteBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = ApplyEndpointChangesAsync();
        }
    }

    private void ApplyReconnectButton_Click(object sender, RoutedEventArgs e)
    {
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        _ = ApplyEndpointChangesAsync();
    }

    private void ForceTcpToggle_IsCheckedChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents || _device is null) return;

        var forceTcp = ForceTcpToggle.IsChecked ?? false;
        AppSounds.PlayAppSound(forceTcp ? AppSounds.AppSoundType.ToggleOn : AppSounds.AppSoundType.ToggleOff);
        _ = ApplyEndpointChangesAsync();
    }

    private async Task ApplyEndpointChangesAsync()
    {
        if (_device is null) return;

        var rawText = EndpointAutoCompleteBox.Text?.Trim() ?? string.Empty;
        if (!RelayNetworkUtils.TryParseHostPort(rawText, RelayProtocol.DefaultDataPort, out var host, out var port))
        {
            EndpointErrorInfoBar.Message = RelayLocalizationHelper.Get(
                "/Relay/Receiver/InvalidAddress",
                "Enter a valid IP address or hostname (optionally with :port).");
            EndpointErrorInfoBar.IsVisible = true;
            return;
        }

        EndpointErrorInfoBar.IsVisible = false;
        var preferTcp = ForceTcpToggle.IsChecked ?? false;

        await RelayManager.Instance.ReceiverProvider
            .UpdateConnectionEndpointAsync(_device.ConnectionId, host, port, preferTcp);

        RefreshLiveMetrics();
    }

    private async void RemoveHostButton_Click(object sender, RoutedEventArgs e)
    {
        if (_device is null) return;

        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        RemoveHostButton.IsEnabled = false;

        try
        {
            var connectionId = _device.ConnectionId;
            var provider = RelayManager.Instance.ReceiverProvider;

            var serialsToRemove = provider.Devices
                .OfType<RelayRemoteDevice>()
                .Where(d => string.Equals(d.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
                .Select(d => d.Serial)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            await provider.RemoveConnectionAsync(connectionId);

            if (serialsToRemove.Count > 0)
            {
                var deviceKeysToRemove = serialsToRemove
                    .Select(s => $"{RelayReceiverProvider.PluginGuid}::{s}")
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                AppData.Settings.ConfiguredDevices.RemoveAll(r =>
                    deviceKeysToRemove.Contains(r.DeviceKey));

                foreach (var profile in AppData.Settings.Profiles)
                {
                    foreach (var key in deviceKeysToRemove)
                        profile.ActiveDeviceKeys.Remove(key);
                }

                AppData.Settings.SaveSettings();
            }

            DevicesPageViewModel.NotifyExternalChange();
        }
        finally
        {
            RemoveHostButton.IsEnabled = true;
        }
    }
}
