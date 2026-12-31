using System.Collections.ObjectModel;
using Amethyst.Classes;
using Amethyst.Contract;
using Amethyst.Models;
using Avalonia;
using Avalonia.Threading;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;

namespace Amethyst.Services.Relay;

public sealed class RelayCoreSetupData : ICoreSetupData
{
    public object PluginIcon
    {
        get
        {
            if (Application.Current is null || !Dispatcher.UIThread.CheckAccess())
                return null;

            return new SymbolIcon
            {
                Symbol = Symbol.Link
            };
        }
    }

    public string GroupName => "Tracking Relay";

    public Type PluginType => typeof(ITrackingDevice);

    public IDeviceVariantMetadata Variant => null;

    public SetupInfoDialogData InfoDialog => null;
}

public sealed class RelayReceiverProvider : ITrackingDeviceProvider
{
    public const string PluginGuid = "K2VRTEAM-AME2-APII-DVCE-RELAYRECEIVER";

    private readonly object _sync = new();
    private readonly Dictionary<string, RelayReceiverClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RelayRemoteDevice> _devicesBySerial = new(StringComparer.OrdinalIgnoreCase);

    public DeviceDiscoveryMode DiscoveryMode => DeviceDiscoveryMode.DynamicHub;

    public ObservableCollection<ITrackingDevice> Devices { get; } = [];

    public object ProviderSettingsRoot => null;

    public bool SupportsMultipleDevices => true;

    public Func<List<RelayConnectionRecord>> GetConnections { get; set; } = () => [];

    public Func<IReadOnlyList<ConfiguredDeviceRecord>> GetConfiguredDevices { get; set; } =
        () => AppData.Settings?.ConfiguredDevices ?? [];

    public Action SaveSettings { get; set; } = () => { };

    public Action<RelayRemoteDevice> OnRemoteDeviceDiscovered { get; set; }

    public RelayReceiverClient GetClient(string connectionId)
    {
        if (string.IsNullOrEmpty(connectionId))
            return null;

        lock (_sync)
        {
            return _clients.GetValueOrDefault(connectionId);
        }
    }

    public RelayConnectionRecord GetConnectionRecord(string connectionId)
    {
        if (string.IsNullOrEmpty(connectionId))
            return null;

        return GetConnections().FirstOrDefault(c =>
            string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase));
    }

    public Task OnLoad()
    {
        RestoreOfflineDevices();
        return Task.CompletedTask;
    }

    public Task<ITrackingDevice> CreateDeviceAsync(string savedSerial = null, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(savedSerial))
            return Task.FromResult<ITrackingDevice>(null);

        lock (_sync)
        {
            return Task.FromResult<ITrackingDevice>(_devicesBySerial.GetValueOrDefault(savedSerial));
        }
    }

    public Task RemoveDeviceAsync(ITrackingDevice device, CancellationToken ct = default)
    {
        if (device is not RelayRemoteDevice remote)
            return Task.CompletedTask;

        RemoveDeviceInstance(remote);
        return Task.CompletedTask;
    }

    public async Task Shutdown()
    {
        await StopAllConnectionsAsync().ConfigureAwait(false);
    }

    public void StartAllConnections()
    {
        var connections = GetConnections().ToList();
        foreach (var record in connections)
        {
            var client = EnsureClient(record);
            client.Start();
        }
    }

    public async Task StopAllConnectionsAsync()
    {
        List<RelayReceiverClient> clients;
        lock (_sync)
        {
            clients = _clients.Values.ToList();
            _clients.Clear();
        }

        foreach (var client in clients)
        {
            UnhookClient(client);
            await client.StopAsync().ConfigureAwait(false);
            client.Dispose();
        }

        List<RelayRemoteDevice> allDevices;
        lock (_sync)
        {
            allDevices = _devicesBySerial.Values.ToList();
        }

        foreach (var dev in allDevices)
            dev.SetConnectionDisconnected("Relay receiver stopped.");
    }

    public async Task<(bool Success, RelayConnectionRecord Record, IReadOnlyList<RelayRemoteDevice> Devices, string Error)>
        AddConnectionAsync(string host, int port, bool allowOffline, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(host))
            return (false, null, [], "Host address cannot be empty.");

        var normalizedPort = Math.Clamp(port, 1, 65535);
        var (ok, welcome, error) = await RelayReceiverClient
            .ProbeAsync(host, normalizedPort, Environment.MachineName, ct)
            .ConfigureAwait(false);

        if (!ok && !allowOffline)
            return (false, null, [], error);

        var connections = GetConnections();
        RelayConnectionRecord record = null;

        if (ok && !string.IsNullOrWhiteSpace(welcome?.SenderInstanceId))
        {
            record = connections.FirstOrDefault(c =>
                string.Equals(c.SenderInstanceId, welcome.SenderInstanceId, StringComparison.OrdinalIgnoreCase));
        }

        record ??= connections.FirstOrDefault(c =>
            string.Equals(c.Host, host, StringComparison.OrdinalIgnoreCase) && c.Port == normalizedPort);

        if (record is null)
        {
            record = new RelayConnectionRecord
            {
                ConnectionId = Guid.NewGuid().ToString("N"),
                SenderInstanceId = welcome?.SenderInstanceId ?? string.Empty,
                Host = host,
                Port = normalizedPort,
                DisplayName = welcome?.SenderDisplayName ?? string.Empty,
                PreferTcpOnly = false
            };
            connections.Add(record);
        }
        else
        {
            record.Host = host;
            record.Port = normalizedPort;
            if (!string.IsNullOrWhiteSpace(welcome?.SenderInstanceId))
                record.SenderInstanceId = welcome.SenderInstanceId;
            if (!string.IsNullOrWhiteSpace(welcome?.SenderDisplayName))
                record.DisplayName = welcome.SenderDisplayName;
        }

        SaveSettings();

        var client = EnsureClient(record);
        var resultDevices = new List<RelayRemoteDevice>();

        if (ok && welcome is not null)
        {
            resultDevices.AddRange(ReconcileManifest(record, client, welcome, welcome.Devices ?? []));
        }
        else
        {
            var placeholderSerial = $"pending::{record.ConnectionId}";
            RelayRemoteDevice placeholder;
            bool created;
            lock (_sync)
            {
                if (!_devicesBySerial.TryGetValue(placeholderSerial, out placeholder))
                {
                    placeholder = new RelayRemoteDevice(
                        record.ConnectionId, record.Host, record.Port,
                        record.SenderInstanceId, record.DisplayName,
                        manifest: null, client);
                    _devicesBySerial[placeholder.Serial] = placeholder;
                    created = true;
                }
                else
                {
                    placeholder.Client = client;
                    placeholder.UpdateEndpointMetadata(record.Host, record.Port, record.DisplayName);
                    created = false;
                }
            }

            if (created)
            {
                AddDeviceToCollection(placeholder);
                OnRemoteDeviceDiscovered?.Invoke(placeholder);
            }

            resultDevices.Add(placeholder);
        }

        client.Start();
        return (true, record, resultDevices, string.Empty);
    }

    public async Task RemoveConnectionAsync(string connectionId)
    {
        if (string.IsNullOrEmpty(connectionId))
            return;

        RelayReceiverClient client;
        List<RelayRemoteDevice> toRemove;

        lock (_sync)
        {
            _clients.Remove(connectionId, out client);
            toRemove = _devicesBySerial.Values
                .Where(d => string.Equals(d.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var dev in toRemove)
                _devicesBySerial.Remove(dev.Serial);
        }

        if (client is not null)
        {
            UnhookClient(client);
            await client.StopAsync().ConfigureAwait(false);
            client.Dispose();
        }

        if (toRemove.Count > 0)
        {
            RunOnUiOrDirect(() =>
            {
                foreach (var dev in toRemove)
                    Devices.Remove(dev);
            });
        }

        var connections = GetConnections();
        var removedCount = connections.RemoveAll(c =>
            string.Equals(c.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase));
        if (removedCount > 0)
            SaveSettings();
    }

    public Task UpdateConnectionEndpointAsync(string connectionId, string host, int port, bool preferTcpOnly)
    {
        if (string.IsNullOrEmpty(connectionId) || string.IsNullOrWhiteSpace(host))
            return Task.CompletedTask;

        var normalizedPort = Math.Clamp(port, 1, 65535);
        var record = GetConnectionRecord(connectionId);
        if (record is not null)
        {
            record.Host = host;
            record.Port = normalizedPort;
            record.PreferTcpOnly = preferTcpOnly;
            SaveSettings();
        }

        RelayReceiverClient client;
        List<RelayRemoteDevice> affected;
        lock (_sync)
        {
            client = _clients.GetValueOrDefault(connectionId);
            affected = _devicesBySerial.Values
                .Where(d => string.Equals(d.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        client?.UpdateEndpoint(host, normalizedPort, preferTcpOnly);
        foreach (var dev in affected)
            dev.UpdateEndpointMetadata(host, normalizedPort, record?.DisplayName);

        return Task.CompletedTask;
    }

    private void RestoreOfflineDevices()
    {
        var connections = GetConnections();
        var configured = GetConfiguredDevices()
            .Where(r => string.Equals(r.PluginId, PluginGuid, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var cfg in configured)
        {
            if (string.IsNullOrWhiteSpace(cfg.Serial))
                continue;

            RelayRemoteDevice device = null;
            if (cfg.Serial.StartsWith("pending::", StringComparison.OrdinalIgnoreCase))
            {
                var connId = cfg.Serial["pending::".Length..];
                var record = connections.FirstOrDefault(c =>
                    string.Equals(c.ConnectionId, connId, StringComparison.OrdinalIgnoreCase));
                if (record is null) continue;

                device = new RelayRemoteDevice(
                    record.ConnectionId, record.Host, record.Port,
                    record.SenderInstanceId, record.DisplayName,
                    manifest: null, client: null);
            }
            else
            {
                var slashIdx = cfg.Serial.IndexOf('/');
                if (slashIdx <= 0 || slashIdx >= cfg.Serial.Length - 1)
                    continue;

                var senderId = cfg.Serial[..slashIdx];
                var remoteKey = cfg.Serial[(slashIdx + 1)..];
                var record = connections.FirstOrDefault(c =>
                    string.Equals(c.SenderInstanceId, senderId, StringComparison.OrdinalIgnoreCase));
                if (record is null) continue;

                var stubManifest = new RelayDeviceManifest(
                    SlotId: 0,
                    RemoteDeviceKey: remoteKey,
                    DisplayName: !string.IsNullOrWhiteSpace(cfg.CustomDisplayName) ? cfg.CustomDisplayName : remoteKey,
                    OriginPluginName: string.Empty,
                    VariantName: string.Empty,
                    DeviceFamilyId: string.Empty,
                    VariantId: string.Empty,
                    HardwareSerial: cfg.HardwareSerial ?? string.Empty,
                    IsFlipSupported: false,
                    IsAppOrientationSupported: false,
                    IsPositionFilterBlockingEnabled: false,
                    IsPhysicsOverrideEnabled: false,
                    DefaultRecommendedPreset: (int)TrackerPresetId.FivePoint,
                    DeviceStatus: -1,
                    DeviceStatusString: string.Empty,
                    Joints: []);

                device = new RelayRemoteDevice(
                    record.ConnectionId, record.Host, record.Port,
                    senderId, record.DisplayName,
                    stubManifest, client: null);
                device.SetConnectionDisconnected("Waiting for host...");
            }

            if (device is null)
                continue;

            bool added;
            lock (_sync)
            {
                added = _devicesBySerial.TryAdd(device.Serial, device);
            }

            if (added)
                AddDeviceToCollection(device);
        }
    }

    private RelayReceiverClient EnsureClient(RelayConnectionRecord record)
    {
        lock (_sync)
        {
            if (_clients.TryGetValue(record.ConnectionId, out var existing))
                return existing;

            var client = new RelayReceiverClient(
                record.ConnectionId,
                record.Host,
                record.Port,
                record.PreferTcpOnly,
                Environment.MachineName);

            HookClient(record, client);
            _clients[record.ConnectionId] = client;

            foreach (var dev in _devicesBySerial.Values)
            {
                if (string.Equals(dev.ConnectionId, record.ConnectionId, StringComparison.OrdinalIgnoreCase))
                    dev.Client = client;
            }

            return client;
        }
    }

    private void HookClient(RelayConnectionRecord record, RelayReceiverClient client)
    {
        client.ConnectionStateChanged += () => HandleClientStateChanged(record, client);
        client.ManifestReceived += (welcome, manifests) => HandleManifestReceived(record, client, welcome, manifests);
        client.DeviceStatusReceived += update => HandleDeviceStatusReceived(record.ConnectionId, update);
        client.FrameReceived += frame => HandleFrameReceived(record.ConnectionId, client, frame);
    }

    private static void UnhookClient(RelayReceiverClient client)
    {
        // Client is disposed immediately after unhooking; no external references remain.
        _ = client;
    }

    private void HandleClientStateChanged(RelayConnectionRecord record, RelayReceiverClient client)
    {
        if (client.IsConnected)
            return;

        List<RelayRemoteDevice> affected;
        lock (_sync)
        {
            affected = _devicesBySerial.Values
                .Where(d => string.Equals(d.ConnectionId, record.ConnectionId, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        foreach (var dev in affected)
            dev.SetConnectionDisconnected(client.LastError);
    }

    private void HandleManifestReceived(
        RelayConnectionRecord record,
        RelayReceiverClient client,
        RelayWelcome welcome,
        IReadOnlyList<RelayDeviceManifest> manifests)
    {
        ReconcileManifest(record, client, welcome, manifests);
    }

    private List<RelayRemoteDevice> ReconcileManifest(
        RelayConnectionRecord record,
        RelayReceiverClient client,
        RelayWelcome welcome,
        IReadOnlyList<RelayDeviceManifest> manifests)
    {
        var metadataChanged = false;
        if (!string.IsNullOrWhiteSpace(welcome.SenderInstanceId) &&
            !string.Equals(record.SenderInstanceId, welcome.SenderInstanceId, StringComparison.OrdinalIgnoreCase))
        {
            record.SenderInstanceId = welcome.SenderInstanceId;
            metadataChanged = true;
        }

        if (!string.IsNullOrWhiteSpace(welcome.SenderDisplayName) &&
            !string.Equals(record.DisplayName, welcome.SenderDisplayName, StringComparison.Ordinal))
        {
            record.DisplayName = welcome.SenderDisplayName;
            metadataChanged = true;
        }

        if (metadataChanged)
            SaveSettings();

        var senderId = !string.IsNullOrWhiteSpace(welcome.SenderInstanceId)
            ? welcome.SenderInstanceId
            : record.SenderInstanceId;
        var senderName = !string.IsNullOrWhiteSpace(welcome.SenderDisplayName)
            ? welcome.SenderDisplayName
            : record.DisplayName;

        var activeDevices = new List<RelayRemoteDevice>();
        var newlyAdded = new List<RelayRemoteDevice>();
        RelayRemoteDevice placeholderToRemove = null;

        lock (_sync)
        {
            var pendingSerial = $"pending::{record.ConnectionId}";
            if (manifests.Count > 0 && _devicesBySerial.Remove(pendingSerial, out var placeholder))
                placeholderToRemove = placeholder;

            foreach (var manifest in manifests)
            {
                if (manifest is null || string.IsNullOrWhiteSpace(manifest.RemoteDeviceKey))
                    continue;

                var serial = $"{senderId}/{manifest.RemoteDeviceKey}";
                if (_devicesBySerial.TryGetValue(serial, out var existing))
                {
                    existing.Client = client;
                    existing.UpdateEndpointMetadata(record.Host, record.Port, senderName, senderId);
                    existing.ApplyManifest(manifest);
                    activeDevices.Add(existing);
                }
                else
                {
                    var created = new RelayRemoteDevice(
                        record.ConnectionId,
                        record.Host,
                        record.Port,
                        senderId,
                        senderName,
                        manifest,
                        client);
                    _devicesBySerial[serial] = created;
                    newlyAdded.Add(created);
                    activeDevices.Add(created);
                }
            }
        }

        if (placeholderToRemove is not null || newlyAdded.Count > 0)
        {
            RunOnUiOrDirect(() =>
            {
                if (placeholderToRemove is not null)
                    Devices.Remove(placeholderToRemove);

                foreach (var dev in newlyAdded)
                {
                    if (!Devices.Contains(dev))
                        Devices.Add(dev);
                }
            });

            foreach (var dev in newlyAdded)
                OnRemoteDeviceDiscovered?.Invoke(dev);
        }

        return activeDevices;
    }

    private void HandleDeviceStatusReceived(string connectionId, RelayDeviceStatusUpdate update)
    {
        RelayRemoteDevice target = null;
        lock (_sync)
        {
            foreach (var dev in _devicesBySerial.Values)
            {
                if (!string.Equals(dev.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (dev.SlotId == update.SlotId ||
                    string.Equals(dev.RemoteDeviceKey, update.RemoteDeviceKey, StringComparison.OrdinalIgnoreCase))
                {
                    target = dev;
                    break;
                }
            }
        }

        target?.ApplyStatusUpdate(update);
    }

    private void HandleFrameReceived(string connectionId, RelayReceiverClient client, RelayDecodedFrame frame)
    {
        if (frame?.Devices is null || frame.Devices.Count == 0)
            return;

        foreach (var snapshot in frame.Devices)
        {
            RelayRemoteDevice target = null;
            lock (_sync)
            {
                foreach (var dev in _devicesBySerial.Values)
                {
                    if (string.Equals(dev.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase) &&
                        !dev.IsPendingPlaceholder &&
                        dev.SlotId == snapshot.SlotId)
                    {
                        target = dev;
                        break;
                    }
                }
            }

            // Timestamps in snapshot.Joints were already mapped by RelayReceiverClient before FrameReceived.
            target?.ApplyFrame(snapshot, mapTimestampUs: null);
        }
    }

    private void AddDeviceToCollection(RelayRemoteDevice device)
    {
        RunOnUiOrDirect(() =>
        {
            if (!Devices.Contains(device))
                Devices.Add(device);
        });
    }

    private void RemoveDeviceInstance(RelayRemoteDevice device)
    {
        lock (_sync)
        {
            _devicesBySerial.Remove(device.Serial);
        }

        RunOnUiOrDirect(() => Devices.Remove(device));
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
}
