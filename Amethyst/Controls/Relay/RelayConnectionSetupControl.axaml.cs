using Amethyst.Classes;
using Amethyst.Models;
using Amethyst.Services.Relay;
using Amethyst.Utils;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Amethyst.Controls.Relay;

public sealed record RelayConnectionCommittedEventArgs(
    RelayConnectionRecord Connection,
    IReadOnlyList<RelayRemoteDevice> Devices);

public partial class RelayConnectionSetupControl : UserControl
{
    private RelayDiscoveryClient _discoveryClient;
    private CancellationTokenSource _connectCts;
    private bool _isConnecting;
    private string _lastFailedHost = string.Empty;
    private int _lastFailedPort = RelayProtocol.DefaultDataPort;

    public RelayConnectionSetupControl()
    {
        InitializeComponent();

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
    }

    public event EventHandler<RelayConnectionCommittedEventArgs> ConnectionCommitted;

    public void Reset()
    {
        CancelPendingConnect();
        _isConnecting = false;
        _lastFailedHost = string.Empty;
        _lastFailedPort = RelayProtocol.DefaultDataPort;

        EndpointAutoCompleteBox.Text = string.Empty;
        EndpointAutoCompleteBox.SelectedItem = null;
        ErrorInfoBar.Message = string.Empty;
        ErrorInfoBar.IsVisible = false;
        AddAnywayButton.IsVisible = false;
        SetBusy(false);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Design.IsDesignMode) return;

        StartDiscovery();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (Design.IsDesignMode) return;

        CancelPendingConnect();
        StopDiscovery();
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

    private void CancelPendingConnect()
    {
        var cts = _connectCts;
        _connectCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { /* ignore */ }
            try { cts.Dispose(); } catch { /* ignore */ }
        }
    }

    private void SetBusy(bool busy)
    {
        _isConnecting = busy;
        ConnectingPanel.IsVisible = busy;
        EndpointAutoCompleteBox.IsEnabled = !busy;
        ConnectButton.IsEnabled = !busy;
        AddAnywayButton.IsEnabled = !busy;
    }

    private void EndpointAutoCompleteBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (EndpointAutoCompleteBox.SelectedItem is DiscoveredRelayHost selected)
        {
            EndpointAutoCompleteBox.Text = selected.EndpointText;
            ErrorInfoBar.IsVisible = false;
            AddAnywayButton.IsVisible = false;
        }
    }

    private void EndpointAutoCompleteBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !_isConnecting)
        {
            e.Handled = true;
            _ = AttemptConnectAsync(allowOffline: false);
        }
    }

    private void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isConnecting) return;
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        _ = AttemptConnectAsync(allowOffline: false);
    }

    private void AddAnywayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isConnecting) return;
        AppSounds.PlayAppSound(AppSounds.AppSoundType.Invoke);
        _ = AttemptConnectAsync(allowOffline: true);
    }

    private async Task AttemptConnectAsync(bool allowOffline)
    {
        string host;
        int port;

        var rawText = EndpointAutoCompleteBox.Text?.Trim() ?? string.Empty;
        if (!RelayNetworkUtils.TryParseHostPort(rawText, RelayProtocol.DefaultDataPort, out host, out port))
        {
            if (allowOffline && !string.IsNullOrWhiteSpace(_lastFailedHost))
            {
                host = _lastFailedHost;
                port = _lastFailedPort;
            }
            else
            {
                ErrorInfoBar.Message = RelayLocalizationHelper.Get(
                    "/Relay/Receiver/InvalidAddress",
                    "Enter a valid IP address or hostname (optionally with :port).");
                ErrorInfoBar.IsVisible = true;
                AddAnywayButton.IsVisible = false;
                return;
            }
        }

        CancelPendingConnect();
        _connectCts = new CancellationTokenSource();
        var ct = _connectCts.Token;

        ErrorInfoBar.IsVisible = false;
        if (!allowOffline)
            AddAnywayButton.IsVisible = false;

        SetBusy(true);

        try
        {
            var (success, record, devices, error) = await RelayManager.Instance.ReceiverProvider
                .AddConnectionAsync(host, port, allowOffline, ct);

            if (ct.IsCancellationRequested)
                return;

            if (success && record is not null)
            {
                ErrorInfoBar.IsVisible = false;
                AddAnywayButton.IsVisible = false;
                ConnectionCommitted?.Invoke(this, new RelayConnectionCommittedEventArgs(record, devices ?? []));
            }
            else
            {
                _lastFailedHost = host;
                _lastFailedPort = port;
                ErrorInfoBar.Message = string.IsNullOrWhiteSpace(error)
                    ? $"Could not connect to {host}:{port}."
                    : error;
                ErrorInfoBar.IsVisible = true;
                AddAnywayButton.IsVisible = true;
            }
        }
        catch (OperationCanceledException)
        {
            // Detached or reset while connecting.
        }
        catch (Exception ex)
        {
            _lastFailedHost = host;
            _lastFailedPort = port;
            ErrorInfoBar.Message = ex.Message;
            ErrorInfoBar.IsVisible = true;
            AddAnywayButton.IsVisible = true;
        }
        finally
        {
            SetBusy(false);
        }
    }
}
