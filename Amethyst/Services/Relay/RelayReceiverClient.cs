using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Amethyst.Utils;

namespace Amethyst.Services.Relay;

public sealed class RelayReceiverClient : IDisposable
{
    private static readonly int[] ReconnectBackoffSeconds = [1, 2, 4, 5];
    private static readonly TimeSpan UdpFallbackTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(2500);

    private readonly object _sync = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private CancellationTokenSource _runCts;
    private CancellationTokenSource _connectionCts;
    private Task _runTask;
    private NetworkStream _activeStream;
    private uint _sessionToken;
    private readonly Dictionary<ushort, ulong> _lastSeqBySlot = new();
    private bool _hasActiveDevices;
    private bool _disposed;

    // Clock-skew estimation (receiverNowUs - senderTimestampUs)
    private bool _hasClockOffset;
    private double _clockOffsetUs;
    private double _minRttUs = double.MaxValue;

    // RxHz tracking
    private long _rxWindowStartUs;
    private int _rxWindowFrames;
    private double _rxHz;
    private double _rttMs;
    private long _lastUdpPacketUs;

    public RelayReceiverClient(string connectionId, string host, int port, bool preferTcpOnly, string clientName = null)
    {
        ConnectionId = connectionId ?? throw new ArgumentNullException(nameof(connectionId));
        Host = host ?? string.Empty;
        Port = Math.Clamp(port, 1, 65535);
        PreferTcpOnly = preferTcpOnly;
        ClientName = string.IsNullOrWhiteSpace(clientName) ? Environment.MachineName : clientName;
    }

    public string ConnectionId { get; }
    public string Host { get; private set; }
    public int Port { get; private set; }
    public bool PreferTcpOnly { get; private set; }
    public string ClientName { get; }

    public bool IsConnected { get; private set; }
    public double RttMs => Volatile.Read(ref _rttMs);
    public double RxHz => Volatile.Read(ref _rxHz);
    public bool UsingTcpFallback { get; private set; }
    public string LastError { get; private set; } = string.Empty;
    public string SenderInstanceId { get; private set; } = string.Empty;
    public string SenderDisplayName { get; private set; } = string.Empty;

    public event Action ConnectionStateChanged;
    public event Action<RelayWelcome, IReadOnlyList<RelayDeviceManifest>> ManifestReceived;
    public event Action<RelayDeviceStatusUpdate> DeviceStatusReceived;
    public event Action<RelayDecodedFrame> FrameReceived;

    public void Start()
    {
        lock (_sync)
        {
            if (_disposed || _runTask is not null)
                return;

            _runCts = new CancellationTokenSource();
            var ct = _runCts.Token;
            _runTask = Task.Run(() => ReconnectLoopAsync(ct));
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource runCts;
        CancellationTokenSource connCts;
        Task runTask;

        lock (_sync)
        {
            runCts = _runCts;
            connCts = _connectionCts;
            runTask = _runTask;
            _runCts = null;
            _connectionCts = null;
            _runTask = null;
        }

        try
        {
            if (_activeStream is not null)
            {
                using var byeCts = new CancellationTokenSource(250);
                await SendControlLockedAsync(RelayMessageType.Goodbye, [], byeCts.Token).ConfigureAwait(false);
            }
        }
        catch { /* ignore */ }

        try { connCts?.Cancel(); } catch { /* ignore */ }
        try { runCts?.Cancel(); } catch { /* ignore */ }

        if (runTask is not null)
        {
            try { await runTask.ConfigureAwait(false); } catch { /* ignore */ }
        }

        try { connCts?.Dispose(); } catch { /* ignore */ }
        try { runCts?.Dispose(); } catch { /* ignore */ }

        SetDisconnected(string.Empty);
    }

    public void ForceReconnect()
    {
        lock (_sync)
        {
            try { _connectionCts?.Cancel(); } catch { /* ignore */ }
        }
    }

    public void UpdateEndpoint(string host, int port, bool preferTcpOnly)
    {
        lock (_sync)
        {
            Host = host ?? string.Empty;
            Port = Math.Clamp(port, 1, 65535);
            PreferTcpOnly = preferTcpOnly;
            try { _connectionCts?.Cancel(); } catch { /* ignore */ }
        }
    }

    public long MapSenderTimestampUs(long senderTimestampUs)
    {
        if (!_hasClockOffset)
            return RelayNetworkUtils.GetMonotonicMicroseconds();

        return senderTimestampUs + (long)Math.Round(_clockOffsetUs);
    }

    public Task SendSignalJointAsync(string remoteDeviceKey, int jointId, CancellationToken ct = default)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new RelaySignalJoint(remoteDeviceKey, jointId), RelayProtocol.JsonOptions);
        return SendControlLockedAsync(RelayMessageType.SignalJoint, payload, ct);
    }

    public Task SendReconnectDeviceAsync(string remoteDeviceKey, CancellationToken ct = default)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new RelayReconnectDevice(remoteDeviceKey), RelayProtocol.JsonOptions);
        return SendControlLockedAsync(RelayMessageType.ReconnectDevice, payload, ct);
    }

    public static async Task<(bool Success, RelayWelcome Welcome, string Error)> ProbeAsync(
        string host,
        int port,
        string clientName,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(host))
            return (false, null, "Host address is empty.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ProbeTimeout);
        var token = timeoutCts.Token;

        try
        {
            using var tcp = new TcpClient();
            tcp.NoDelay = true;
            await tcp.ConnectAsync(host, Math.Clamp(port, 1, 65535), token).ConfigureAwait(false);

            var stream = tcp.GetStream();
            var hello = new RelayHello(
                Version: RelayProtocol.ProtocolVersion,
                ClientName: string.IsNullOrWhiteSpace(clientName) ? Environment.MachineName : clientName,
                ClientUdpPort: 0,
                PreferTcpOnly: true);

            await RelayFrameIo.WriteJsonControlAsync(stream, RelayMessageType.Hello, hello, token).ConfigureAwait(false);

            var reply = await RelayFrameIo.ReadControlAsync(stream, token).ConfigureAwait(false);
            if (reply is null)
                return (false, null, "Remote host closed the connection before responding.");

            if (reply.Value.Type != RelayMessageType.Welcome)
                return (false, null, $"Unexpected response message ({reply.Value.Type}).");

            var welcome = JsonSerializer.Deserialize<RelayWelcome>(reply.Value.Payload, RelayProtocol.JsonOptions);
            if (welcome is null)
                return (false, null, "Invalid welcome payload from remote host.");

            try
            {
                await RelayFrameIo.WriteControlAsync(stream, RelayMessageType.Goodbye, [], token).ConfigureAwait(false);
            }
            catch { /* ignore */ }

            return (true, welcome, string.Empty);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, null, $"Timed out connecting to {host}:{port}.");
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
    }

    private async Task ReconnectLoopAsync(CancellationToken runCt)
    {
        var attempt = 0;

        while (!runCt.IsCancellationRequested)
        {
            var (host, port, preferTcp) = GetEndpointSnapshot();
            if (string.IsNullOrWhiteSpace(host))
            {
                SetDisconnected("No host configured.");
                try { await Task.Delay(TimeSpan.FromSeconds(2), runCt).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            CancellationTokenSource connCts;
            lock (_sync)
            {
                _connectionCts?.Dispose();
                _connectionCts = CancellationTokenSource.CreateLinkedTokenSource(runCt);
                connCts = _connectionCts;
            }

            var connectedSuccessfully = await RunSingleSessionAsync(host, port, preferTcp, connCts.Token).ConfigureAwait(false);
            if (connectedSuccessfully)
                attempt = 0;

            if (runCt.IsCancellationRequested)
                break;

            var delaySeconds = ReconnectBackoffSeconds[Math.Min(attempt, ReconnectBackoffSeconds.Length - 1)];
            attempt++;

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), runCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<bool> RunSingleSessionAsync(string host, int port, bool preferTcpOnly, CancellationToken ct)
    {
        TcpClient tcp = null;
        UdpClient udp = null;
        Task udpTask = null;
        Task fallbackWatchTask = null;
        var everConnected = false;

        try
        {
            tcp = new TcpClient { NoDelay = true };
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connectCts.CancelAfter(TimeSpan.FromSeconds(3));
                await tcp.ConnectAsync(host, port, connectCts.Token).ConfigureAwait(false);
            }

            var clientUdpPort = 0;
            if (!preferTcpOnly)
            {
                udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
                clientUdpPort = ((IPEndPoint)udp.Client.LocalEndPoint).Port;
            }

            var stream = tcp.GetStream();
            var hello = new RelayHello(
                Version: RelayProtocol.ProtocolVersion,
                ClientName: ClientName,
                ClientUdpPort: clientUdpPort,
                PreferTcpOnly: preferTcpOnly);

            await RelayFrameIo.WriteJsonControlAsync(stream, RelayMessageType.Hello, hello, ct).ConfigureAwait(false);

            var reply = await RelayFrameIo.ReadControlAsync(stream, ct).ConfigureAwait(false);
            if (reply is null || reply.Value.Type != RelayMessageType.Welcome)
            {
                SetDisconnected("Handshake failed with remote host.");
                return false;
            }

            var welcome = JsonSerializer.Deserialize<RelayWelcome>(reply.Value.Payload, RelayProtocol.JsonOptions);
            if (welcome is null)
            {
                SetDisconnected("Invalid handshake response.");
                return false;
            }

            _activeStream = stream;
            _sessionToken = welcome.SessionToken;
            lock (_lastSeqBySlot) _lastSeqBySlot.Clear();
            _hasClockOffset = false;
            _minRttUs = double.MaxValue;
            _rxWindowStartUs = RelayNetworkUtils.GetMonotonicMicroseconds();
            _rxWindowFrames = 0;
            Volatile.Write(ref _rxHz, 0);
            Volatile.Write(ref _lastUdpPacketUs, 0);

            SenderInstanceId = welcome.SenderInstanceId ?? string.Empty;
            SenderDisplayName = string.IsNullOrWhiteSpace(welcome.SenderDisplayName) ? host : welcome.SenderDisplayName;
            UsingTcpFallback = welcome.TcpOnlyAccepted || preferTcpOnly || udp is null;
            _hasActiveDevices = welcome.Devices is { Count: > 0 };
            LastError = string.Empty;
            IsConnected = true;
            everConnected = true;

            ConnectionStateChanged?.Invoke();
            ManifestReceived?.Invoke(welcome, welcome.Devices ?? []);

            if (udp is not null && !UsingTcpFallback)
            {
                var sessionStartUs = RelayNetworkUtils.GetMonotonicMicroseconds();
                udpTask = Task.Run(() => UdpReceiveLoopAsync(udp, ct), ct);
                fallbackWatchTask = Task.Run(() => WatchUdpFallbackAsync(sessionStartUs, ct), ct);
            }

            // Control receive loop
            while (!ct.IsCancellationRequested)
            {
                var msg = await RelayFrameIo.ReadControlAsync(stream, ct).ConfigureAwait(false);
                if (msg is null)
                {
                    SetDisconnected("Connection closed by remote host.");
                    break;
                }

                var (type, payload) = msg.Value;
                switch (type)
                {
                    case RelayMessageType.Ping:
                    {
                        await SendControlLockedAsync(RelayMessageType.Pong, payload, ct).ConfigureAwait(false);
                        break;
                    }
                    case RelayMessageType.Pong:
                    {
                        var pong = JsonSerializer.Deserialize<RelayPingPong>(payload, RelayProtocol.JsonOptions);
                        if (pong is not null)
                        {
                            var rttUs = RelayNetworkUtils.GetMonotonicMicroseconds() - pong.SentMonotonicUs;
                            if (rttUs >= 0)
                            {
                                var rttMs = rttUs / 1000.0;
                                var prev = Volatile.Read(ref _rttMs);
                                Volatile.Write(ref _rttMs, prev <= 0 ? rttMs : prev * 0.8 + rttMs * 0.2);
                                if (rttUs < _minRttUs)
                                    _minRttUs = rttUs;
                            }
                        }
                        break;
                    }
                    case RelayMessageType.ManifestUpdate:
                    {
                        var devices = JsonSerializer.Deserialize<List<RelayDeviceManifest>>(payload, RelayProtocol.JsonOptions) ?? [];
                        _hasActiveDevices = devices.Count > 0;
                        ManifestReceived?.Invoke(welcome, devices);
                        break;
                    }
                    case RelayMessageType.DeviceStatusUpdate:
                    {
                        var update = JsonSerializer.Deserialize<RelayDeviceStatusUpdate>(payload, RelayProtocol.JsonOptions);
                        if (update is not null)
                            DeviceStatusReceived?.Invoke(update);
                        break;
                    }
                    case RelayMessageType.PoseFrameTcp:
                    {
                        HandlePosePacket(payload);
                        break;
                    }
                    case RelayMessageType.Goodbye:
                    {
                        SetDisconnected("Remote host stopped relay.");
                        return everConnected;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            SetDisconnected(string.Empty);
        }
        catch (Exception ex)
        {
            SetDisconnected(ex.Message);
        }
        finally
        {
            _activeStream = null;
            try { udp?.Dispose(); } catch { /* ignore */ }
            try { tcp?.Dispose(); } catch { /* ignore */ }
            if (udpTask is not null)
            {
                try { await udpTask.ConfigureAwait(false); } catch { /* ignore */ }
            }
            if (fallbackWatchTask is not null)
            {
                try { await fallbackWatchTask.ConfigureAwait(false); } catch { /* ignore */ }
            }
        }

        return everConnected;
    }

    private async Task UdpReceiveLoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await udp.ReceiveAsync(ct).ConfigureAwait(false);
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

            Volatile.Write(ref _lastUdpPacketUs, RelayNetworkUtils.GetMonotonicMicroseconds());
            HandlePosePacket(result.Buffer);
        }
    }

    private async Task WatchUdpFallbackAsync(long sessionStartUs, CancellationToken ct)
    {
        try
        {
            await Task.Delay(UdpFallbackTimeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (ct.IsCancellationRequested || !IsConnected || UsingTcpFallback)
            return;

        if (!_hasActiveDevices)
            return;

        var lastUdp = Volatile.Read(ref _lastUdpPacketUs);
        if (lastUdp > sessionStartUs)
            return;

        // No UDP packets arrived within 1.5 s: switch to TCP framing
        try
        {
            UsingTcpFallback = true;
            var payload = JsonSerializer.SerializeToUtf8Bytes(new RelaySwitchTransport(true), RelayProtocol.JsonOptions);
            await SendControlLockedAsync(RelayMessageType.SwitchTransport, payload, ct).ConfigureAwait(false);
            Logger.Warn($"RelayReceiverClient ({Host}:{Port}): no UDP frames within 1.5s, switched to TCP fallback.");
            ConnectionStateChanged?.Invoke();
        }
        catch
        {
            // Ignore; control loop will handle disconnect if dead.
        }
    }

    private void HandlePosePacket(byte[] buffer)
    {
        if (!RelayPoseCodec.TryDecodePacket(buffer, out var frame))
            return;

        if (frame.SessionToken != _sessionToken)
            return;

        // Drop out-of-order packets per device slot while allowing multi-packet
        // frames that share the same SequenceNumber across different slots.
        List<RelayDeviceFrameSnapshot> acceptedDevices = null;
        lock (_lastSeqBySlot)
        {
            foreach (var dev in frame.Devices)
            {
                if (_lastSeqBySlot.TryGetValue(dev.SlotId, out var prevSeq) && frame.SequenceNumber <= prevSeq)
                    continue;
                _lastSeqBySlot[dev.SlotId] = frame.SequenceNumber;
                acceptedDevices ??= new List<RelayDeviceFrameSnapshot>(frame.Devices.Count);
                acceptedDevices.Add(dev);
            }
        }

        if (acceptedDevices is null || acceptedDevices.Count == 0)
            return;

        if (acceptedDevices.Count != frame.Devices.Count)
        {
            frame = new RelayDecodedFrame
            {
                SessionToken = frame.SessionToken,
                SequenceNumber = frame.SequenceNumber,
                SenderTimestampUs = frame.SenderTimestampUs,
                Devices = acceptedDevices
            };
        }

        var receiverNowUs = RelayNetworkUtils.GetMonotonicMicroseconds();
        UpdateClockSkew(receiverNowUs, frame.SenderTimestampUs);
        UpdateRxRate(receiverNowUs);

        // Apply smoothed clock-skew offset to every joint's PoseTimestampUs
        var mappedOffset = (long)Math.Round(_clockOffsetUs);
        foreach (var device in frame.Devices)
        {
            var joints = device.Joints;
            for (var i = 0; i < joints.Length; i++)
            {
                var origTs = joints[i].PoseTimestampUs;
                var mappedTs = origTs > 0 ? origTs + mappedOffset : receiverNowUs;
                joints[i] = joints[i].WithPoseTimestampUs(mappedTs);
            }
        }

        FrameReceived?.Invoke(frame);
    }

    private void UpdateClockSkew(long receiverNowUs, long senderTimestampUs)
    {
        if (senderTimestampUs <= 0)
            return;

        var oneWayUs = _minRttUs < double.MaxValue ? _minRttUs * 0.5 : 0.0;
        var sampleOffset = (receiverNowUs - oneWayUs) - senderTimestampUs;

        if (!_hasClockOffset)
        {
            _clockOffsetUs = sampleOffset;
            _hasClockOffset = true;
        }
        else
        {
            // Smooth exponential moving average
            _clockOffsetUs = _clockOffsetUs * 0.95 + sampleOffset * 0.05;
        }
    }

    private void UpdateRxRate(long nowUs)
    {
        _rxWindowFrames++;
        var elapsedUs = nowUs - _rxWindowStartUs;
        if (elapsedUs >= 1_000_000)
        {
            var hz = _rxWindowFrames * 1_000_000.0 / elapsedUs;
            Volatile.Write(ref _rxHz, hz);
            _rxWindowFrames = 0;
            _rxWindowStartUs = nowUs;
        }
    }

    private async Task SendControlLockedAsync(RelayMessageType type, byte[] payload, CancellationToken ct)
    {
        var stream = _activeStream;
        if (stream is null)
            return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            stream = _activeStream;
            if (stream is null) return;
            await RelayFrameIo.WriteControlAsync(stream, type, payload, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private (string Host, int Port, bool PreferTcpOnly) GetEndpointSnapshot()
    {
        lock (_sync)
        {
            return (Host, Port, PreferTcpOnly);
        }
    }

    private void SetDisconnected(string error)
    {
        var changed = IsConnected || !string.Equals(LastError, error, StringComparison.Ordinal);
        IsConnected = false;
        Volatile.Write(ref _rxHz, 0);
        LastError = error ?? string.Empty;

        if (changed)
            ConnectionStateChanged?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _ = StopAsync();
        _writeLock.Dispose();
    }
}
