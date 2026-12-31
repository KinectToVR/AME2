using System.Collections.ObjectModel;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Amethyst.Utils;
using Avalonia;
using Avalonia.Threading;

namespace Amethyst.Services.Relay;

public sealed record DiscoveredRelayHost(
    string SenderInstanceId,
    string DisplayName,
    string Address,
    int Port,
    IReadOnlyList<string> Devices,
    string Os,
    DateTimeOffset LastSeenUtc)
{
    public string EndpointText => $"{Address}:{Port}";

    public string SuggestionLabel
    {
        get
        {
            var name = string.IsNullOrWhiteSpace(DisplayName) ? Address : DisplayName;
            if (Devices is { Count: > 0 })
                return $"{name} ({Address}:{Port}) - {string.Join(", ", Devices)}";
            return $"{name} ({Address}:{Port})";
        }
    }
}

public sealed class RelayDiscoveryResponder : IDisposable
{
    private readonly Func<RelayDiscoveryBeacon> _beaconFactory;
    private readonly object _sync = new();

    private UdpClient _udp;
    private CancellationTokenSource _cts;
    private Task _listenTask;
    private bool _disposed;

    public RelayDiscoveryResponder(Func<RelayDiscoveryBeacon> beaconFactory)
    {
        _beaconFactory = beaconFactory ?? throw new ArgumentNullException(nameof(beaconFactory));
    }

    public bool IsRunning { get; private set; }

    public void Start()
    {
        lock (_sync)
        {
            if (_disposed || IsRunning)
                return;

            try
            {
                var udp = new UdpClient();
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.EnableBroadcast = true;
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, RelayProtocol.DefaultDiscoveryPort));

                _udp = udp;
                _cts = new CancellationTokenSource();
                IsRunning = true;
                _listenTask = Task.Run(() => ListenLoopAsync(udp, _cts.Token));
            }
            catch (Exception ex)
            {
                Logger.Warn($"Relay discovery responder could not bind UDP port {RelayProtocol.DefaultDiscoveryPort}: {ex.Message}");
                IsRunning = false;
            }
        }
    }

    public void Stop()
    {
        UdpClient udp;
        CancellationTokenSource cts;
        lock (_sync)
        {
            if (!IsRunning)
                return;
            IsRunning = false;
            udp = _udp;
            cts = _cts;
            _udp = null;
            _cts = null;
            _listenTask = null;
        }

        try { cts?.Cancel(); } catch { /* ignore */ }
        try { udp?.Dispose(); } catch { /* ignore */ }
        try { cts?.Dispose(); } catch { /* ignore */ }
    }

    public void SendAnnounce()
    {
        RelayDiscoveryBeacon beacon;
        try
        {
            beacon = _beaconFactory();
        }
        catch
        {
            return;
        }

        if (beacon is null)
            return;

        var payload = JsonSerializer.SerializeToUtf8Bytes(beacon, RelayProtocol.JsonOptions);
        _ = Task.Run(async () =>
        {
            try
            {
                using var sender = new UdpClient();
                sender.EnableBroadcast = true;
                foreach (var addr in RelayNetworkUtils.GetDirectedBroadcastAddresses())
                {
                    try
                    {
                        await sender.SendAsync(payload, new IPEndPoint(addr, RelayProtocol.DefaultDiscoveryPort)).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Ignore per-interface broadcast errors.
                    }
                }
            }
            catch
            {
                // Ignore announce errors.
            }
        });
    }

    private async Task ListenLoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await udp.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }
            catch (Exception ex)
            {
                Logger.Warn($"Relay discovery responder receive error: {ex.Message}");
                continue;
            }

            try
            {
                if (!IsProbeMessage(received.Buffer))
                    continue;

                var beacon = _beaconFactory();
                if (beacon is null)
                    continue;

                var responseBytes = JsonSerializer.SerializeToUtf8Bytes(beacon, RelayProtocol.JsonOptions);
                await udp.SendAsync(responseBytes, received.RemoteEndPoint, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Ignore malformed probes or transient send errors.
            }
        }
    }

    private static bool IsProbeMessage(byte[] buffer)
    {
        if (buffer is null || buffer.Length == 0 || buffer.Length > 2048)
            return false;

        try
        {
            using var doc = JsonDocument.Parse(buffer);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            if (!doc.RootElement.TryGetProperty("op", out var opEl))
                return false;

            return string.Equals(opEl.GetString(), RelayProtocol.DiscoveryProbeOp, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}

public sealed class RelayDiscoveryClient : IDisposable
{
    private static readonly byte[] ProbePayload =
        Encoding.UTF8.GetBytes($"{{\"op\":\"{RelayProtocol.DiscoveryProbeOp}\",\"v\":{RelayProtocol.ProtocolVersion}}}");

    private static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HostExpiry = TimeSpan.FromSeconds(10);

    private readonly object _sync = new();
    private readonly Dictionary<string, DiscoveredRelayHost> _hostsByKey = new(StringComparer.OrdinalIgnoreCase);

    private UdpClient _udp;
    private CancellationTokenSource _cts;
    private string _localSenderInstanceId = string.Empty;
    private bool _disposed;

    public ObservableCollection<DiscoveredRelayHost> DiscoveredHosts { get; } = [];

    public bool IsRunning { get; private set; }

    public void Start(string localSenderInstanceId = null)
    {
        lock (_sync)
        {
            if (_disposed || IsRunning)
                return;

            _localSenderInstanceId = localSenderInstanceId ?? string.Empty;

            try
            {
                var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
                udp.EnableBroadcast = true;

                _udp = udp;
                _cts = new CancellationTokenSource();
                IsRunning = true;

                var ct = _cts.Token;
                _ = Task.Run(() => ReceiveLoopAsync(udp, ct));
                _ = Task.Run(() => ProbeLoopAsync(ct));
            }
            catch (Exception ex)
            {
                Logger.Warn($"Relay discovery client failed to start: {ex.Message}");
                IsRunning = false;
            }
        }
    }

    public void Stop()
    {
        UdpClient udp;
        CancellationTokenSource cts;
        lock (_sync)
        {
            if (!IsRunning)
                return;
            IsRunning = false;
            udp = _udp;
            cts = _cts;
            _udp = null;
            _cts = null;
        }

        try { cts?.Cancel(); } catch { /* ignore */ }
        try { udp?.Dispose(); } catch { /* ignore */ }
        try { cts?.Dispose(); } catch { /* ignore */ }
    }

    public async Task ProbeNowAsync(CancellationToken ct = default)
    {
        UdpClient udp;
        lock (_sync)
        {
            udp = _udp;
        }

        if (udp is null)
            return;

        foreach (var addr in RelayNetworkUtils.GetDirectedBroadcastAddresses())
        {
            if (ct.IsCancellationRequested)
                break;

            try
            {
                await udp.SendAsync(ProbePayload, new IPEndPoint(addr, RelayProtocol.DefaultDiscoveryPort), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Ignore per-interface broadcast errors.
            }
        }
    }

    private async Task ProbeLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await ProbeNowAsync(ct).ConfigureAwait(false);
            PruneStaleHosts();

            try
            {
                await Task.Delay(ProbeInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ReceiveLoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await udp.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }
            catch
            {
                continue;
            }

            try
            {
                var beacon = JsonSerializer.Deserialize<RelayDiscoveryBeacon>(received.Buffer, RelayProtocol.JsonOptions);
                if (beacon is null ||
                    !string.Equals(beacon.Op, RelayProtocol.DiscoveryBeaconOp, StringComparison.Ordinal))
                    continue;

                if (!string.IsNullOrEmpty(_localSenderInstanceId) &&
                    string.Equals(beacon.Id, _localSenderInstanceId, StringComparison.OrdinalIgnoreCase))
                    continue;

                var port = beacon.Port is >= 1 and <= 65535 ? beacon.Port : RelayProtocol.DefaultDataPort;
                var host = new DiscoveredRelayHost(
                    SenderInstanceId: beacon.Id ?? string.Empty,
                    DisplayName: string.IsNullOrWhiteSpace(beacon.Name) ? received.RemoteEndPoint.Address.ToString() : beacon.Name,
                    Address: received.RemoteEndPoint.Address.ToString(),
                    Port: port,
                    Devices: beacon.Devices ?? [],
                    Os: beacon.Os ?? string.Empty,
                    LastSeenUtc: DateTimeOffset.UtcNow);

                UpsertHost(host);
            }
            catch
            {
                // Ignore malformed packets.
            }
        }
    }

    private void UpsertHost(DiscoveredRelayHost host)
    {
        var key = !string.IsNullOrWhiteSpace(host.SenderInstanceId)
            ? host.SenderInstanceId
            : host.EndpointText;

        lock (_sync)
        {
            _hostsByKey[key] = host;
        }

        RunOnUiOrDirect(() =>
        {
            for (var i = 0; i < DiscoveredHosts.Count; i++)
            {
                var existing = DiscoveredHosts[i];
                var existingKey = !string.IsNullOrWhiteSpace(existing.SenderInstanceId)
                    ? existing.SenderInstanceId
                    : existing.EndpointText;

                if (string.Equals(existingKey, key, StringComparison.OrdinalIgnoreCase))
                {
                    DiscoveredHosts[i] = host;
                    return;
                }
            }

            DiscoveredHosts.Add(host);
        });
    }

    private void PruneStaleHosts()
    {
        var cutoff = DateTimeOffset.UtcNow - HostExpiry;
        List<string> expiredKeys = null;

        lock (_sync)
        {
            foreach (var kvp in _hostsByKey)
            {
                if (kvp.Value.LastSeenUtc < cutoff)
                {
                    expiredKeys ??= [];
                    expiredKeys.Add(kvp.Key);
                }
            }

            if (expiredKeys is not null)
            {
                foreach (var key in expiredKeys)
                    _hostsByKey.Remove(key);
            }
        }

        if (expiredKeys is null || expiredKeys.Count == 0)
            return;

        var expiredSet = new HashSet<string>(expiredKeys, StringComparer.OrdinalIgnoreCase);
        RunOnUiOrDirect(() =>
        {
            for (var i = DiscoveredHosts.Count - 1; i >= 0; i--)
            {
                var item = DiscoveredHosts[i];
                var itemKey = !string.IsNullOrWhiteSpace(item.SenderInstanceId)
                    ? item.SenderInstanceId
                    : item.EndpointText;
                if (expiredSet.Contains(itemKey))
                    DiscoveredHosts.RemoveAt(i);
            }
        });
    }

    private static void RunOnUiOrDirect(Action action)
    {
        if (Application.Current is null)
        {
            action();
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
