using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Amethyst.Utils;

namespace Amethyst.Services.Relay;

public sealed record RelayConnectedClientInfo(
    string ClientId,
    string ClientName,
    string RemoteEndPoint,
    double RttMs,
    bool UsingTcpFallback,
    DateTimeOffset ConnectedUtc);

public sealed class RelaySenderServer : IDisposable
{
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DeadClientTimeout = TimeSpan.FromMilliseconds(3500);

    private readonly object _stateLock = new();
    private readonly ConcurrentDictionary<string, ClientSession> _clients = new(StringComparer.Ordinal);

    private TcpListener _tcpListener;
    private UdpClient _udpSender;
    private CancellationTokenSource _cts;
    private Task _acceptTask;
    private Task _keepaliveTask;

    private string _senderInstanceId = string.Empty;
    private string _displayName = string.Empty;
    private bool _forceTcpOnly;
    private List<RelayDeviceManifest> _currentManifest = [];
    private ulong _sequenceNumber;

    // Rate tracking for TxHz
    private long _txWindowStartUs;
    private int _txWindowFrames;
    private double _txHz;
    private bool _disposed;

    public bool IsRunning { get; private set; }
    public int DesiredPort { get; private set; } = RelayProtocol.DefaultDataPort;
    public int BoundPort { get; private set; } = RelayProtocol.DefaultDataPort;
    public bool UsedFallbackPort => BoundPort != DesiredPort;
    public string LastError { get; private set; } = string.Empty;
    public double TxHz => Volatile.Read(ref _txHz);

    public IReadOnlyList<RelayConnectedClientInfo> ConnectedClients =>
        _clients.Values
            .Select(c => c.ToInfo())
            .OrderBy(c => c.ConnectedUtc)
            .ToList();

    public event Action StateChanged;
    public event Action<string, int> SignalJointRequested;
    public event Action<string> ReconnectDeviceRequested;

    public void Start(string senderInstanceId, string displayName, int desiredPort, bool forceTcpOnly)
    {
        lock (_stateLock)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(RelaySenderServer));

            if (IsRunning)
                return;

            _senderInstanceId = string.IsNullOrWhiteSpace(senderInstanceId)
                ? Guid.NewGuid().ToString("N")
                : senderInstanceId;
            _displayName = string.IsNullOrWhiteSpace(displayName)
                ? Environment.MachineName
                : displayName;
            DesiredPort = Math.Clamp(desiredPort, 1024, 65535);
            _forceTcpOnly = forceTcpOnly;
            LastError = string.Empty;

            try
            {
                var availablePort = RelayNetworkUtils.FindAvailablePort(DesiredPort);

                var listener = new TcpListener(IPAddress.Any, availablePort);
                listener.Start();

                var udp = new UdpClient(new IPEndPoint(IPAddress.Any, availablePort));

                _tcpListener = listener;
                _udpSender = udp;
                BoundPort = availablePort;
                _cts = new CancellationTokenSource();
                _txWindowStartUs = RelayNetworkUtils.GetMonotonicMicroseconds();
                _txWindowFrames = 0;
                Volatile.Write(ref _txHz, 0);
                IsRunning = true;

                var ct = _cts.Token;
                _acceptTask = Task.Run(() => AcceptLoopAsync(listener, ct));
                _keepaliveTask = Task.Run(() => KeepaliveLoopAsync(ct));
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Logger.Error($"RelaySenderServer failed to start: {ex.Message}");
                CleanupSocketsLocked();
                IsRunning = false;
            }
        }

        StateChanged?.Invoke();
    }

    public async Task StopAsync()
    {
        TcpListener listener;
        UdpClient udp;
        CancellationTokenSource cts;
        Task acceptTask;
        Task keepaliveTask;

        lock (_stateLock)
        {
            if (!IsRunning && _tcpListener is null)
                return;

            IsRunning = false;
            listener = _tcpListener;
            udp = _udpSender;
            cts = _cts;
            acceptTask = _acceptTask;
            keepaliveTask = _keepaliveTask;

            _tcpListener = null;
            _udpSender = null;
            _cts = null;
            _acceptTask = null;
            _keepaliveTask = null;
            Volatile.Write(ref _txHz, 0);
        }

        try { cts?.Cancel(); } catch { /* ignore */ }
        try { listener?.Stop(); } catch { /* ignore */ }

        var sessions = _clients.Values.ToList();
        _clients.Clear();
        foreach (var session in sessions)
        {
            try
            {
                using var goodbyeCts = new CancellationTokenSource(250);
                await session.SendControlAsync(RelayMessageType.Goodbye, [], goodbyeCts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Ignore disconnect errors on shutdown.
            }

            session.Dispose();
        }

        try { udp?.Dispose(); } catch { /* ignore */ }

        try
        {
            if (acceptTask is not null) await acceptTask.ConfigureAwait(false);
        }
        catch { /* ignore */ }

        try
        {
            if (keepaliveTask is not null) await keepaliveTask.ConfigureAwait(false);
        }
        catch { /* ignore */ }

        try { cts?.Dispose(); } catch { /* ignore */ }

        StateChanged?.Invoke();
    }

    public void UpdateManifest(IReadOnlyList<RelayDeviceManifest> manifest)
    {
        var copy = manifest is null ? [] : manifest.ToList();
        lock (_stateLock)
        {
            _currentManifest = copy;
        }

        if (!IsRunning || _clients.IsEmpty)
            return;

        var payload = JsonSerializer.SerializeToUtf8Bytes(copy, RelayProtocol.JsonOptions);
        BroadcastControl(RelayMessageType.ManifestUpdate, payload);
    }

    public void UpdateDeviceStatus(RelayDeviceStatusUpdate update)
    {
        if (update is null)
            return;

        lock (_stateLock)
        {
            for (var i = 0; i < _currentManifest.Count; i++)
            {
                var item = _currentManifest[i];
                if (item.SlotId == update.SlotId ||
                    string.Equals(item.RemoteDeviceKey, update.RemoteDeviceKey, StringComparison.OrdinalIgnoreCase))
                {
                    _currentManifest[i] = item with
                    {
                        DeviceStatus = update.DeviceStatus,
                        DeviceStatusString = update.DeviceStatusString
                    };
                    break;
                }
            }
        }

        if (!IsRunning || _clients.IsEmpty)
            return;

        var payload = JsonSerializer.SerializeToUtf8Bytes(update, RelayProtocol.JsonOptions);
        BroadcastControl(RelayMessageType.DeviceStatusUpdate, payload);
    }

    public void PublishFrame(IReadOnlyList<RelayDeviceFrameSnapshot> frames)
    {
        if (!IsRunning || frames is null || frames.Count == 0)
            return;

        var nowUs = RelayNetworkUtils.GetMonotonicMicroseconds();
        UpdateTxRate(nowUs);

        if (_clients.IsEmpty)
            return;

        var seq = Interlocked.Increment(ref _sequenceNumber);
        var udp = _udpSender;

        foreach (var session in _clients.Values)
        {
            if (session.IsDisposed)
                continue;

            var packets = RelayPoseCodec.EncodePackets(
                session.SessionToken,
                seq,
                nowUs,
                frames,
                session.UseTcpFallback ? RelayProtocol.MaxControlPayloadBytes : RelayProtocol.MaxUdpDatagramBytes);

            if (packets.Count == 0)
                continue;

            if (session.UseTcpFallback || session.UdpEndPoint is null || udp is null)
            {
                foreach (var packet in packets)
                    session.TryEnqueueTcpPose(packet);
            }
            else
            {
                var ep = session.UdpEndPoint;
                foreach (var packet in packets)
                {
                    try
                    {
                        udp.Send(packet, packet.Length, ep);
                    }
                    catch
                    {
                        // Transient UDP send failure; client will auto-switch to TCP if persistent.
                    }
                }
            }
        }
    }

    public void KickClient(string clientId)
    {
        if (string.IsNullOrEmpty(clientId))
            return;

        if (_clients.TryRemove(clientId, out var session))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var cts = new CancellationTokenSource(250);
                    await session.SendControlAsync(RelayMessageType.Goodbye, [], cts.Token).ConfigureAwait(false);
                }
                catch { /* ignore */ }
                session.Dispose();
            });
            StateChanged?.Invoke();
        }
    }

    private void BroadcastControl(RelayMessageType type, byte[] payload)
    {
        foreach (var session in _clients.Values)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await session.SendControlAsync(type, payload, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    RemoveSession(session.ClientId);
                }
            });
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient tcpClient;
            try
            {
                tcpClient = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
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
                Logger.Warn($"RelaySenderServer accept error: {ex.Message}");
                continue;
            }

            tcpClient.NoDelay = true;
            _ = Task.Run(() => HandleClientAsync(tcpClient, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient tcpClient, CancellationToken serverCt)
    {
        ClientSession session = null;

        try
        {
            var stream = tcpClient.GetStream();

            // Expect Hello within 3 seconds
            using var helloTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
            helloTimeoutCts.CancelAfter(TimeSpan.FromSeconds(3));

            var firstFrame = await RelayFrameIo.ReadControlAsync(stream, helloTimeoutCts.Token).ConfigureAwait(false);
            if (firstFrame is null || firstFrame.Value.Type != RelayMessageType.Hello)
            {
                tcpClient.Dispose();
                return;
            }

            var hello = JsonSerializer.Deserialize<RelayHello>(firstFrame.Value.Payload, RelayProtocol.JsonOptions);
            if (hello is null || hello.Version != RelayProtocol.ProtocolVersion)
            {
                tcpClient.Dispose();
                return;
            }

            var remoteEp = tcpClient.Client.RemoteEndPoint as IPEndPoint;
            var remoteText = remoteEp?.ToString() ?? "unknown";
            var useTcpOnly = _forceTcpOnly || hello.PreferTcpOnly || hello.ClientUdpPort <= 0 || remoteEp is null;
            IPEndPoint udpEp = !useTcpOnly
                ? new IPEndPoint(remoteEp.Address, hello.ClientUdpPort)
                : null;

            var sessionToken = GenerateSessionToken();
            var clientId = Guid.NewGuid().ToString("N");
            var clientName = string.IsNullOrWhiteSpace(hello.ClientName) ? remoteText : hello.ClientName;

            session = new ClientSession(clientId, clientName, remoteText, tcpClient, stream, sessionToken, udpEp, useTcpOnly);

            List<RelayDeviceManifest> manifestSnapshot;
            lock (_stateLock)
            {
                manifestSnapshot = [.. _currentManifest];
            }

            var welcome = new RelayWelcome(
                Version: RelayProtocol.ProtocolVersion,
                SenderInstanceId: _senderInstanceId,
                SenderDisplayName: _displayName,
                SessionToken: sessionToken,
                TcpOnlyAccepted: useTcpOnly,
                Devices: manifestSnapshot);

            var welcomeBytes = JsonSerializer.SerializeToUtf8Bytes(welcome, RelayProtocol.JsonOptions);
            await session.SendControlAsync(RelayMessageType.Welcome, welcomeBytes, serverCt).ConfigureAwait(false);

            _clients[clientId] = session;
            StateChanged?.Invoke();

            // Read control messages until disconnect
            while (!serverCt.IsCancellationRequested && !session.IsDisposed)
            {
                var frame = await RelayFrameIo.ReadControlAsync(stream, serverCt).ConfigureAwait(false);
                if (frame is null)
                    break;

                session.TouchReceived();
                var (type, payload) = frame.Value;

                switch (type)
                {
                    case RelayMessageType.Pong:
                    {
                        var pong = JsonSerializer.Deserialize<RelayPingPong>(payload, RelayProtocol.JsonOptions);
                        if (pong is not null)
                        {
                            var rttUs = RelayNetworkUtils.GetMonotonicMicroseconds() - pong.SentMonotonicUs;
                            if (rttUs >= 0)
                                session.UpdateRttMs(rttUs / 1000.0);
                        }
                        break;
                    }
                    case RelayMessageType.Ping:
                    {
                        await session.SendControlAsync(RelayMessageType.Pong, payload, serverCt).ConfigureAwait(false);
                        break;
                    }
                    case RelayMessageType.SwitchTransport:
                    {
                        var sw = JsonSerializer.Deserialize<RelaySwitchTransport>(payload, RelayProtocol.JsonOptions);
                        if (sw is not null)
                        {
                            session.UseTcpFallback = _forceTcpOnly || sw.TcpOnly || session.UdpEndPoint is null;
                            StateChanged?.Invoke();
                        }
                        break;
                    }
                    case RelayMessageType.SignalJoint:
                    {
                        var sig = JsonSerializer.Deserialize<RelaySignalJoint>(payload, RelayProtocol.JsonOptions);
                        if (sig is not null)
                            SignalJointRequested?.Invoke(sig.RemoteDeviceKey, sig.JointId);
                        break;
                    }
                    case RelayMessageType.ReconnectDevice:
                    {
                        var rec = JsonSerializer.Deserialize<RelayReconnectDevice>(payload, RelayProtocol.JsonOptions);
                        if (rec is not null)
                            ReconnectDeviceRequested?.Invoke(rec.RemoteDeviceKey);
                        break;
                    }
                    case RelayMessageType.Goodbye:
                        return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (IOException)
        {
            // Client disconnected.
        }
        catch (SocketException)
        {
            // Client disconnected.
        }
        catch (Exception ex)
        {
            Logger.Warn($"RelaySenderServer client loop error: {ex.Message}");
        }
        finally
        {
            if (session is not null)
                RemoveSession(session.ClientId);
            else
                tcpClient.Dispose();
        }
    }

    private async Task KeepaliveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(PingInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            var nowUs = RelayNetworkUtils.GetMonotonicMicroseconds();
            var pingPayload = JsonSerializer.SerializeToUtf8Bytes(new RelayPingPong(nowUs), RelayProtocol.JsonOptions);
            var deadTimeoutUs = (long)DeadClientTimeout.TotalMicroseconds;

            foreach (var session in _clients.Values)
            {
                if (nowUs - session.LastReceivedUs > deadTimeoutUs)
                {
                    RemoveSession(session.ClientId);
                    continue;
                }

                try
                {
                    await session.SendControlAsync(RelayMessageType.Ping, pingPayload, ct).ConfigureAwait(false);
                }
                catch
                {
                    RemoveSession(session.ClientId);
                }
            }
        }
    }

    private void RemoveSession(string clientId)
    {
        if (_clients.TryRemove(clientId, out var session))
        {
            session.Dispose();
            StateChanged?.Invoke();
        }
    }

    private void UpdateTxRate(long nowUs)
    {
        _txWindowFrames++;
        var elapsedUs = nowUs - _txWindowStartUs;
        if (elapsedUs >= 1_000_000)
        {
            var hz = _txWindowFrames * 1_000_000.0 / elapsedUs;
            Volatile.Write(ref _txHz, hz);
            _txWindowFrames = 0;
            _txWindowStartUs = nowUs;
        }
    }

    private static uint GenerateSessionToken()
    {
        Span<byte> buf = stackalloc byte[4];
        RandomNumberGenerator.Fill(buf);
        var token = BitConverter.ToUInt32(buf);
        return token == 0 ? 1u : token;
    }

    private void CleanupSocketsLocked()
    {
        try { _tcpListener?.Stop(); } catch { /* ignore */ }
        try { _udpSender?.Dispose(); } catch { /* ignore */ }
        try { _cts?.Dispose(); } catch { /* ignore */ }
        _tcpListener = null;
        _udpSender = null;
        _cts = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _ = StopAsync();
    }

    private sealed class ClientSession : IDisposable
    {
        private readonly TcpClient _tcp;
        private readonly NetworkStream _stream;
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        private long _lastReceivedUs;
        private double _rttMs;
        private int _disposed;
        private int _tcpPoseInFlight;

        public ClientSession(
            string clientId,
            string clientName,
            string remoteEndPoint,
            TcpClient tcp,
            NetworkStream stream,
            uint sessionToken,
            IPEndPoint udpEndPoint,
            bool useTcpFallback)
        {
            ClientId = clientId;
            ClientName = clientName;
            RemoteEndPoint = remoteEndPoint;
            _tcp = tcp;
            _stream = stream;
            SessionToken = sessionToken;
            UdpEndPoint = udpEndPoint;
            UseTcpFallback = useTcpFallback;
            ConnectedUtc = DateTimeOffset.UtcNow;
            _lastReceivedUs = RelayNetworkUtils.GetMonotonicMicroseconds();
        }

        public string ClientId { get; }
        public string ClientName { get; }
        public string RemoteEndPoint { get; }
        public uint SessionToken { get; }
        public IPEndPoint UdpEndPoint { get; }
        public bool UseTcpFallback { get; set; }
        public DateTimeOffset ConnectedUtc { get; }
        public long LastReceivedUs => Volatile.Read(ref _lastReceivedUs);
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void TouchReceived() => Volatile.Write(ref _lastReceivedUs, RelayNetworkUtils.GetMonotonicMicroseconds());

        public void UpdateRttMs(double rttMs)
        {
            var prev = Volatile.Read(ref _rttMs);
            var smoothed = prev <= 0 ? rttMs : prev * 0.8 + rttMs * 0.2;
            Volatile.Write(ref _rttMs, smoothed);
        }

        public RelayConnectedClientInfo ToInfo() => new(
            ClientId,
            ClientName,
            RemoteEndPoint,
            Volatile.Read(ref _rttMs),
            UseTcpFallback,
            ConnectedUtc);

        public async Task SendControlAsync(RelayMessageType type, byte[] payload, CancellationToken ct)
        {
            if (IsDisposed) return;

            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (IsDisposed) return;
                await RelayFrameIo.WriteControlAsync(_stream, type, payload, ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public void TryEnqueueTcpPose(byte[] packet)
        {
            if (IsDisposed) return;

            // Drop intermediate TCP pose frames if the previous send is still draining
            if (Interlocked.CompareExchange(ref _tcpPoseInFlight, 1, 0) != 0)
                return;

            _ = Task.Run(async () =>
            {
                try
                {
                    await SendControlAsync(RelayMessageType.PoseFrameTcp, packet, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Handled by read loop / keepalive.
                }
                finally
                {
                    Volatile.Write(ref _tcpPoseInFlight, 0);
                }
            });
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try { _stream.Dispose(); } catch { /* ignore */ }
            try { _tcp.Dispose(); } catch { /* ignore */ }
            try { _writeLock.Dispose(); } catch { /* ignore */ }
        }
    }
}
