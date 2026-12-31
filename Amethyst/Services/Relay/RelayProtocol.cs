using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Amethyst.Services.Relay;

public enum RelayMessageType : byte
{
    Hello = 1,
    Welcome = 2,
    ManifestUpdate = 3,
    DeviceStatusUpdate = 4,
    SignalJoint = 5,
    ReconnectDevice = 6,
    SwitchTransport = 7,
    PoseFrameTcp = 8,
    Ping = 9,
    Pong = 10,
    Goodbye = 11
}

public static class RelayProtocol
{
    public const int DefaultDataPort = 41769;
    public const int DefaultDiscoveryPort = 41768;
    public const uint Magic = 0x414D5231u; // "AMR1"
    public const int ProtocolVersion = 1;
    public const int MaxUdpDatagramBytes = 1350;
    public const int MaxControlPayloadBytes = 4 * 1024 * 1024;

    public const string DiscoveryProbeOp = "ame_relay_probe";
    public const string DiscoveryBeaconOp = "ame_relay_beacon";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };
}

public sealed record RelayHello(
    int Version,
    string ClientName,
    int ClientUdpPort,
    bool PreferTcpOnly,
    string AuthToken = "");

public sealed record RelayWelcome(
    int Version,
    string SenderInstanceId,
    string SenderDisplayName,
    uint SessionToken,
    bool TcpOnlyAccepted,
    List<RelayDeviceManifest> Devices);

public sealed record RelayJointDefinition(
    int Index,
    string Name,
    int Role);

public sealed record RelayDeviceManifest(
    ushort SlotId,
    string RemoteDeviceKey,
    string DisplayName,
    string OriginPluginName,
    string VariantName,
    string DeviceFamilyId,
    string VariantId,
    string HardwareSerial,
    bool IsFlipSupported,
    bool IsAppOrientationSupported,
    bool IsPositionFilterBlockingEnabled,
    bool IsPhysicsOverrideEnabled,
    int DefaultRecommendedPreset,
    int DeviceStatus,
    string DeviceStatusString,
    List<RelayJointDefinition> Joints);

public sealed record RelayDeviceStatusUpdate(
    ushort SlotId,
    string RemoteDeviceKey,
    int DeviceStatus,
    string DeviceStatusString);

public sealed record RelaySignalJoint(
    string RemoteDeviceKey,
    int JointId);

public sealed record RelayReconnectDevice(
    string RemoteDeviceKey);

public sealed record RelaySwitchTransport(
    bool TcpOnly);

public sealed record RelayPingPong(
    long SentMonotonicUs);

public sealed record RelayDiscoveryBeacon(
    string Op,
    int V,
    string Id,
    string Name,
    int Port,
    List<string> Devices,
    string Os);

public readonly struct RelayJointFrameData
{
    public RelayJointFrameData(
        byte role,
        byte trackingState,
        float confidence,
        Vector3 position,
        Quaternion orientation,
        long poseTimestampUs,
        Vector3 velocity = default,
        Vector3 acceleration = default,
        Vector3 angularVelocity = default,
        Vector3 angularAcceleration = default)
    {
        Role = role;
        TrackingState = trackingState;
        Confidence = confidence;
        Position = position;
        Orientation = orientation;
        PoseTimestampUs = poseTimestampUs;
        Velocity = velocity;
        Acceleration = acceleration;
        AngularVelocity = angularVelocity;
        AngularAcceleration = angularAcceleration;
    }

    public byte Role { get; }
    public byte TrackingState { get; }
    public float Confidence { get; }
    public Vector3 Position { get; }
    public Quaternion Orientation { get; }
    public long PoseTimestampUs { get; }
    public Vector3 Velocity { get; }
    public Vector3 Acceleration { get; }
    public Vector3 AngularVelocity { get; }
    public Vector3 AngularAcceleration { get; }

    public RelayJointFrameData WithPoseTimestampUs(long mappedTimestampUs) =>
        new(Role, TrackingState, Confidence, Position, Orientation, mappedTimestampUs,
            Velocity, Acceleration, AngularVelocity, AngularAcceleration);
}

public sealed class RelayDeviceFrameSnapshot
{
    public ushort SlotId { get; init; }
    public bool IsSkeletonTracked { get; init; }
    public bool HasPhysics { get; init; }
    public RelayJointFrameData[] Joints { get; init; } = [];
}

public sealed class RelayDecodedFrame
{
    public uint SessionToken { get; init; }
    public ulong SequenceNumber { get; init; }
    public long SenderTimestampUs { get; init; }
    public List<RelayDeviceFrameSnapshot> Devices { get; init; } = [];
}

public static class RelayPoseCodec
{
    // Header: Magic (4) + SessionToken (4) + SequenceNumber (8) + SenderTimestampUs (8) + DeviceCount (2) + Reserved (2) = 28 bytes
    public const int HeaderBytes = 28;
    public const int DeviceHeaderBytes = 5; // SlotId (2) + Flags (1) + JointCount (2)
    public const int JointBaseBytes = 42;   // Role (1) + TrackingState (1) + Confidence (4) + Pos (12) + Ori (16) + Ts (8)
    public const int JointPhysicsBytes = 48; // Vel (12) + Acc (12) + AngVel (12) + AngAcc (12)

    private const byte FlagSkeletonTracked = 1 << 0;
    private const byte FlagHasPhysics = 1 << 1;

    public static List<byte[]> EncodePackets(
        uint sessionToken,
        ulong sequenceNumber,
        long senderTimestampUs,
        IReadOnlyList<RelayDeviceFrameSnapshot> devices,
        int maxPacketBytes = RelayProtocol.MaxUdpDatagramBytes)
    {
        var packets = new List<byte[]>();
        if (devices is null || devices.Count == 0)
            return packets;

        var effectiveMax = Math.Max(maxPacketBytes, HeaderBytes + DeviceHeaderBytes);
        var currentBatch = new List<RelayDeviceFrameSnapshot>();
        var currentSize = HeaderBytes;

        for (var i = 0; i < devices.Count; i++)
        {
            var dev = devices[i];
            if (dev is null) continue;

            var devSize = ComputeDeviceBytes(dev);
            if (currentBatch.Count > 0 && currentSize + devSize > effectiveMax)
            {
                packets.Add(EncodeBatch(sessionToken, sequenceNumber, senderTimestampUs, currentBatch, currentSize));
                currentBatch.Clear();
                currentSize = HeaderBytes;
            }

            currentBatch.Add(dev);
            currentSize += devSize;
        }

        if (currentBatch.Count > 0)
            packets.Add(EncodeBatch(sessionToken, sequenceNumber, senderTimestampUs, currentBatch, currentSize));

        return packets;
    }

    public static bool TryDecodePacket(ReadOnlySpan<byte> data, out RelayDecodedFrame frame)
    {
        frame = null;
        if (data.Length < HeaderBytes)
            return false;

        var offset = 0;
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
        offset += 4;
        if (magic != RelayProtocol.Magic)
            return false;

        var sessionToken = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
        offset += 4;

        var sequenceNumber = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, 8));
        offset += 8;

        var senderTimestampUs = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset, 8));
        offset += 8;

        var deviceCount = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
        offset += 2;

        // Reserved (2 bytes)
        offset += 2;

        var devices = new List<RelayDeviceFrameSnapshot>(deviceCount);

        for (var d = 0; d < deviceCount; d++)
        {
            if (offset + DeviceHeaderBytes > data.Length)
                return false;

            var slotId = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
            offset += 2;

            var flags = data[offset++];
            var isSkeletonTracked = (flags & FlagSkeletonTracked) != 0;
            var hasPhysics = (flags & FlagHasPhysics) != 0;

            var jointCount = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
            offset += 2;

            var bytesPerJoint = JointBaseBytes + (hasPhysics ? JointPhysicsBytes : 0);
            if ((long)offset + (long)jointCount * bytesPerJoint > data.Length)
                return false;

            var joints = new RelayJointFrameData[jointCount];
            for (var j = 0; j < jointCount; j++)
            {
                var role = data[offset++];
                var trackingState = data[offset++];
                var confidence = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(offset, 4));
                offset += 4;

                var pos = ReadVector3(data, ref offset);
                var ori = ReadQuaternion(data, ref offset);

                var poseTimestampUs = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset, 8));
                offset += 8;

                Vector3 vel = default;
                Vector3 acc = default;
                Vector3 angVel = default;
                Vector3 angAcc = default;

                if (hasPhysics)
                {
                    vel = ReadVector3(data, ref offset);
                    acc = ReadVector3(data, ref offset);
                    angVel = ReadVector3(data, ref offset);
                    angAcc = ReadVector3(data, ref offset);
                }

                joints[j] = new RelayJointFrameData(
                    role, trackingState, confidence, pos, ori, poseTimestampUs,
                    vel, acc, angVel, angAcc);
            }

            devices.Add(new RelayDeviceFrameSnapshot
            {
                SlotId = slotId,
                IsSkeletonTracked = isSkeletonTracked,
                HasPhysics = hasPhysics,
                Joints = joints
            });
        }

        frame = new RelayDecodedFrame
        {
            SessionToken = sessionToken,
            SequenceNumber = sequenceNumber,
            SenderTimestampUs = senderTimestampUs,
            Devices = devices
        };
        return true;
    }

    private static int ComputeDeviceBytes(RelayDeviceFrameSnapshot dev)
    {
        var jointCount = dev.Joints?.Length ?? 0;
        var jointBytes = JointBaseBytes + (dev.HasPhysics ? JointPhysicsBytes : 0);
        return DeviceHeaderBytes + jointCount * jointBytes;
    }

    private static byte[] EncodeBatch(
        uint sessionToken,
        ulong sequenceNumber,
        long senderTimestampUs,
        List<RelayDeviceFrameSnapshot> batch,
        int totalBytes)
    {
        var buffer = new byte[totalBytes];
        var span = buffer.AsSpan();
        var offset = 0;

        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset, 4), RelayProtocol.Magic);
        offset += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset, 4), sessionToken);
        offset += 4;
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(offset, 8), sequenceNumber);
        offset += 8;
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(offset, 8), senderTimestampUs);
        offset += 8;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset, 2), (ushort)batch.Count);
        offset += 2;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset, 2), 0);
        offset += 2;

        foreach (var dev in batch)
        {
            var joints = dev.Joints ?? [];
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset, 2), dev.SlotId);
            offset += 2;

            byte flags = 0;
            if (dev.IsSkeletonTracked) flags |= FlagSkeletonTracked;
            if (dev.HasPhysics) flags |= FlagHasPhysics;
            span[offset++] = flags;

            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset, 2), (ushort)joints.Length);
            offset += 2;

            for (var j = 0; j < joints.Length; j++)
            {
                ref readonly var joint = ref joints[j];
                span[offset++] = joint.Role;
                span[offset++] = joint.TrackingState;
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset, 4), joint.Confidence);
                offset += 4;

                WriteVector3(span, ref offset, joint.Position);
                WriteQuaternion(span, ref offset, joint.Orientation);

                BinaryPrimitives.WriteInt64LittleEndian(span.Slice(offset, 8), joint.PoseTimestampUs);
                offset += 8;

                if (dev.HasPhysics)
                {
                    WriteVector3(span, ref offset, joint.Velocity);
                    WriteVector3(span, ref offset, joint.Acceleration);
                    WriteVector3(span, ref offset, joint.AngularVelocity);
                    WriteVector3(span, ref offset, joint.AngularAcceleration);
                }
            }
        }

        return buffer;
    }

    private static Vector3 ReadVector3(ReadOnlySpan<byte> data, ref int offset)
    {
        var x = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(offset, 4));
        var y = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(offset + 4, 4));
        var z = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(offset + 8, 4));
        offset += 12;
        return new Vector3(x, y, z);
    }

    private static Quaternion ReadQuaternion(ReadOnlySpan<byte> data, ref int offset)
    {
        var x = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(offset, 4));
        var y = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(offset + 4, 4));
        var z = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(offset + 8, 4));
        var w = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(offset + 12, 4));
        offset += 16;
        return new Quaternion(x, y, z, w);
    }

    private static void WriteVector3(Span<byte> span, ref int offset, Vector3 v)
    {
        BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset, 4), v.X);
        BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset + 4, 4), v.Y);
        BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset + 8, 4), v.Z);
        offset += 12;
    }

    private static void WriteQuaternion(Span<byte> span, ref int offset, Quaternion q)
    {
        BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset, 4), q.X);
        BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset + 4, 4), q.Y);
        BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset + 8, 4), q.Z);
        BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset + 12, 4), q.W);
        offset += 16;
    }
}

public static class RelayFrameIo
{
    public static async Task WriteControlAsync(
        Stream stream,
        RelayMessageType type,
        byte[] payload,
        CancellationToken ct = default)
    {
        payload ??= [];
        if (payload.Length > RelayProtocol.MaxControlPayloadBytes)
            throw new InvalidOperationException($"Control payload exceeds limit ({payload.Length} bytes).");

        var header = new byte[5];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), (uint)payload.Length);
        header[4] = (byte)type;

        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        if (payload.Length > 0)
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static Task WriteJsonControlAsync<T>(
        Stream stream,
        RelayMessageType type,
        T message,
        CancellationToken ct = default)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, RelayProtocol.JsonOptions);
        return WriteControlAsync(stream, type, bytes, ct);
    }

    public static async Task<(RelayMessageType Type, byte[] Payload)?> ReadControlAsync(
        Stream stream,
        CancellationToken ct = default)
    {
        var header = new byte[5];
        if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false))
            return null;

        var length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4));
        if (length > RelayProtocol.MaxControlPayloadBytes)
            throw new InvalidDataException($"Control frame length {length} exceeds maximum allowed size.");

        var type = (RelayMessageType)header[4];
        if (length == 0)
            return (type, []);

        var payload = new byte[length];
        if (!await ReadExactAsync(stream, payload, ct).ConfigureAwait(false))
            return null;

        return (type, payload);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0)
                return false;
            offset += read;
        }

        return true;
    }
}

public static partial class RelayNetworkUtils
{
    private static readonly double StopwatchTicksToUs = 1_000_000.0 / Stopwatch.Frequency;

    [GeneratedRegex(@"\(([^()]+)\)")]
    private static partial Regex ParenthesizedTokenRegex();

    public static long GetMonotonicMicroseconds() =>
        (long)(Stopwatch.GetTimestamp() * StopwatchTicksToUs);

    public static bool IsTcpAndUdpPortAvailable(int port)
    {
        if (port < 1024 || port > 65535)
            return false;

        try
        {
            var props = IPGlobalProperties.GetIPGlobalProperties();
            foreach (var ep in props.GetActiveTcpListeners())
                if (ep.Port == port) return false;
            foreach (var ep in props.GetActiveUdpListeners())
                if (ep.Port == port) return false;
        }
        catch
        {
            // Fall through to actual bind probe if IPGlobalProperties is restricted.
        }

        try
        {
            using var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            tcp.ExclusiveAddressUse = true;
            tcp.Bind(new IPEndPoint(IPAddress.Any, port));

            using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            udp.ExclusiveAddressUse = true;
            udp.Bind(new IPEndPoint(IPAddress.Any, port));
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static int FindAvailablePort(int preferredPort)
    {
        var start = Math.Clamp(preferredPort, 1024, 65535);
        for (var p = start; p <= 65535; p++)
            if (IsTcpAndUdpPortAvailable(p))
                return p;

        for (var p = 1024; p < start; p++)
            if (IsTcpAndUdpPortAvailable(p))
                return p;

        return start;
    }

    public static IReadOnlyList<string> GetLocalIPv4Addresses()
    {
        var results = new List<(int Priority, string Address)>();

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                var priority = nic.NetworkInterfaceType switch
                {
                    NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or
                        NetworkInterfaceType.FastEthernetT => 0,
                    NetworkInterfaceType.Wireless80211 => 1,
                    _ => 2
                };

                var props = nic.GetIPProperties();
                foreach (var uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;
                    if (IPAddress.IsLoopback(uni.Address))
                        continue;

                    var bytes = uni.Address.GetAddressBytes();
                    if (bytes[0] == 169 && bytes[1] == 254)
                        continue; // Skip APIPA

                    results.Add((priority, uni.Address.ToString()));
                }
            }
        }
        catch
        {
            // Ignore enumeration errors on restricted platforms.
        }

        return results
            .OrderBy(r => r.Priority)
            .ThenBy(r => r.Address, StringComparer.Ordinal)
            .Select(r => r.Address)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    public static IReadOnlyList<IPAddress> GetDirectedBroadcastAddresses()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<IPAddress>();

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                var props = nic.GetIPProperties();
                foreach (var uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;
                    if (IPAddress.IsLoopback(uni.Address))
                        continue;

                    var ipBytes = uni.Address.GetAddressBytes();
                    if (ipBytes[0] == 169 && ipBytes[1] == 254)
                        continue;

                    var maskBytes = uni.IPv4Mask?.GetAddressBytes();
                    if (maskBytes is null || maskBytes.Length != 4)
                        continue;

                    var broadcastBytes = new byte[4];
                    for (var i = 0; i < 4; i++)
                        broadcastBytes[i] = (byte)(ipBytes[i] | ~maskBytes[i]);

                    var broadcastIp = new IPAddress(broadcastBytes);
                    if (set.Add(broadcastIp.ToString()))
                        list.Add(broadcastIp);
                }
            }
        }
        catch
        {
            // Ignore enumeration errors.
        }

        if (set.Add(IPAddress.Broadcast.ToString()))
            list.Add(IPAddress.Broadcast);

        return list;
    }

    public static bool TryParseHostPort(string input, int defaultPort, out string host, out int port)
    {
        host = string.Empty;
        port = Math.Clamp(defaultPort, 1, 65535);

        if (string.IsNullOrWhiteSpace(input))
            return false;

        var trimmed = input.Trim();

        // Support formatted autofill labels such as "Laptop (192.168.1.42:41769) - Kinect"
        var parenMatch = ParenthesizedTokenRegex().Match(trimmed);
        if (parenMatch.Success)
        {
            var candidate = parenMatch.Groups[1].Value.Trim();
            if (TryParseRawHostPort(candidate, port, out host, out port))
                return true;
        }

        return TryParseRawHostPort(trimmed, port, out host, out port);
    }

    private static bool TryParseRawHostPort(string value, int defaultPort, out string host, out int port)
    {
        host = string.Empty;
        port = defaultPort;

        if (string.IsNullOrWhiteSpace(value))
            return false;

        // Strip accidental scheme prefix if pasted
        if (value.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase))
            value = value[6..];
        else if (value.StartsWith("udp://", StringComparison.OrdinalIgnoreCase))
            value = value[6..];

        value = value.Trim();

        // Bracketed IPv6: [::1]:41769 or [::1]
        if (value.StartsWith('['))
        {
            var closeIdx = value.IndexOf(']');
            if (closeIdx <= 1)
                return false;

            var innerHost = value[1..closeIdx].Trim();
            if (string.IsNullOrWhiteSpace(innerHost))
                return false;

            var remainder = value[(closeIdx + 1)..];
            if (string.IsNullOrEmpty(remainder))
            {
                host = innerHost;
                port = defaultPort;
                return true;
            }

            if (remainder[0] != ':' || !int.TryParse(remainder[1..], out var parsedPort) ||
                parsedPort < 1 || parsedPort > 65535)
                return false;

            host = innerHost;
            port = parsedPort;
            return true;
        }

        // Unbracketed bare IPv6 address (contains multiple colons)
        var firstColon = value.IndexOf(':');
        var lastColon = value.LastIndexOf(':');
        if (firstColon != lastColon)
        {
            if (IPAddress.TryParse(value, out _))
            {
                host = value;
                port = defaultPort;
                return true;
            }

            return false;
        }

        // host:port or plain host / IPv4
        if (firstColon > 0)
        {
            var hostPart = value[..firstColon].Trim();
            var portPart = value[(firstColon + 1)..].Trim();
            if (string.IsNullOrWhiteSpace(hostPart) || hostPart.Any(char.IsWhiteSpace))
                return false;
            if (!int.TryParse(portPart, out var parsedPort) || parsedPort < 1 || parsedPort > 65535)
                return false;

            host = hostPart;
            port = parsedPort;
            return true;
        }

        if (value.Any(char.IsWhiteSpace))
            return false;

        host = value;
        port = defaultPort;
        return true;
    }
}
