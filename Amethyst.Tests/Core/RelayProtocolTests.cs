using System.Net;
using System.Net.Sockets;
using System.Numerics;
using Amethyst.Models;
using Amethyst.Services.Relay;
using Xunit;

namespace Amethyst.Tests.Core;

public class RelayProtocolTests
{
    [Fact]
    public void PoseCodec_RoundTrip_WithoutAndWithPhysics()
    {
        const uint sessionToken = 0xCAFEBABEu;
        const ulong sequenceNumber = 42UL;
        const long senderTimestampUs = 123_456_789L;

        // Device 1: 25 joints without physics (5 + 25 * 42 = 1055 bytes)
        var jointsNoPhysics = new RelayJointFrameData[25];
        for (var i = 0; i < jointsNoPhysics.Length; i++)
        {
            jointsNoPhysics[i] = new RelayJointFrameData(
                role: (byte)i,
                trackingState: (byte)(i % 3),
                confidence: 0.5f + i * 0.02f,
                position: new Vector3(i * 0.1f, i * 0.2f, -i * 0.3f),
                orientation: Quaternion.Normalize(new Quaternion(0.1f * i, 0.2f, -0.3f, 1.0f)),
                poseTimestampUs: senderTimestampUs - i * 100L);
        }

        // Device 2: 3 joints with physics (5 + 3 * (42 + 48) = 275 bytes)
        // Combined with header (28 + 1055 + 275 = 1358 > 1350), forcing MTU split into 2 packets.
        var jointsWithPhysics = new RelayJointFrameData[3];
        for (var i = 0; i < jointsWithPhysics.Length; i++)
        {
            jointsWithPhysics[i] = new RelayJointFrameData(
                role: (byte)(10 + i),
                trackingState: 2,
                confidence: 0.95f - i * 0.1f,
                position: new Vector3(1.0f + i, 2.0f + i, 3.0f + i),
                orientation: Quaternion.Normalize(new Quaternion(0.05f, 0.1f * i, 0.15f, 0.98f)),
                poseTimestampUs: senderTimestampUs + i * 50L,
                velocity: new Vector3(0.5f + i, -0.25f, 1.25f),
                acceleration: new Vector3(0.01f, 0.02f + i, -0.03f),
                angularVelocity: new Vector3(1.1f, 2.2f, 3.3f + i),
                angularAcceleration: new Vector3(-0.4f, 0.5f, -0.6f - i));
        }

        var devices = new[]
        {
            new RelayDeviceFrameSnapshot
            {
                SlotId = 1,
                IsSkeletonTracked = true,
                HasPhysics = false,
                Joints = jointsNoPhysics
            },
            new RelayDeviceFrameSnapshot
            {
                SlotId = 2,
                IsSkeletonTracked = false,
                HasPhysics = true,
                Joints = jointsWithPhysics
            }
        };

        var packets = RelayPoseCodec.EncodePackets(
            sessionToken,
            sequenceNumber,
            senderTimestampUs,
            devices,
            maxPacketBytes: 1350);

        Assert.Equal(2, packets.Count);
        Assert.All(packets, p => Assert.True(p.Length <= 1350, $"Packet exceeded MTU: {p.Length}"));

        var decodedDevices = new List<RelayDeviceFrameSnapshot>();
        foreach (var packet in packets)
        {
            Assert.True(RelayPoseCodec.TryDecodePacket(packet, out var decoded));
            Assert.Equal(sessionToken, decoded.SessionToken);
            Assert.Equal(sequenceNumber, decoded.SequenceNumber);
            Assert.Equal(senderTimestampUs, decoded.SenderTimestampUs);
            decodedDevices.AddRange(decoded.Devices);
        }

        Assert.Equal(2, decodedDevices.Count);

        // Verify device 1 (no physics)
        var d1 = decodedDevices[0];
        Assert.Equal((ushort)1, d1.SlotId);
        Assert.True(d1.IsSkeletonTracked);
        Assert.False(d1.HasPhysics);
        Assert.Equal(25, d1.Joints.Length);
        for (var i = 0; i < 25; i++)
        {
            var expected = jointsNoPhysics[i];
            var actual = d1.Joints[i];
            Assert.Equal(expected.Role, actual.Role);
            Assert.Equal(expected.TrackingState, actual.TrackingState);
            Assert.Equal(expected.Confidence, actual.Confidence);
            Assert.Equal(expected.Position, actual.Position);
            Assert.Equal(expected.Orientation, actual.Orientation);
            Assert.Equal(expected.PoseTimestampUs, actual.PoseTimestampUs);
            Assert.Equal(Vector3.Zero, actual.Velocity);
            Assert.Equal(Vector3.Zero, actual.Acceleration);
            Assert.Equal(Vector3.Zero, actual.AngularVelocity);
            Assert.Equal(Vector3.Zero, actual.AngularAcceleration);
        }

        // Verify device 2 (with physics)
        var d2 = decodedDevices[1];
        Assert.Equal((ushort)2, d2.SlotId);
        Assert.False(d2.IsSkeletonTracked);
        Assert.True(d2.HasPhysics);
        Assert.Equal(3, d2.Joints.Length);
        for (var i = 0; i < 3; i++)
        {
            var expected = jointsWithPhysics[i];
            var actual = d2.Joints[i];
            Assert.Equal(expected.Role, actual.Role);
            Assert.Equal(expected.TrackingState, actual.TrackingState);
            Assert.Equal(expected.Confidence, actual.Confidence);
            Assert.Equal(expected.Position, actual.Position);
            Assert.Equal(expected.Orientation, actual.Orientation);
            Assert.Equal(expected.PoseTimestampUs, actual.PoseTimestampUs);
            Assert.Equal(expected.Velocity, actual.Velocity);
            Assert.Equal(expected.Acceleration, actual.Acceleration);
            Assert.Equal(expected.AngularVelocity, actual.AngularVelocity);
            Assert.Equal(expected.AngularAcceleration, actual.AngularAcceleration);
        }
    }

    [Fact]
    public void NetworkUtils_TryParseHostPort_ParsesAllFormats()
    {
        const int defaultPort = RelayProtocol.DefaultDataPort;

        Assert.True(RelayNetworkUtils.TryParseHostPort("192.168.1.42", defaultPort, out var host, out var port));
        Assert.Equal("192.168.1.42", host);
        Assert.Equal(defaultPort, port);

        Assert.True(RelayNetworkUtils.TryParseHostPort("192.168.1.42:41770", defaultPort, out host, out port));
        Assert.Equal("192.168.1.42", host);
        Assert.Equal(41770, port);

        Assert.True(RelayNetworkUtils.TryParseHostPort("[::1]:41770", defaultPort, out host, out port));
        Assert.Equal("::1", host);
        Assert.Equal(41770, port);

        Assert.True(RelayNetworkUtils.TryParseHostPort("laptop.local:41771", defaultPort, out host, out port));
        Assert.Equal("laptop.local", host);
        Assert.Equal(41771, port);

        Assert.True(RelayNetworkUtils.TryParseHostPort("Laptop (192.168.1.42:41772) - Kinect", defaultPort, out host, out port));
        Assert.Equal("192.168.1.42", host);
        Assert.Equal(41772, port);

        // Invalid inputs
        Assert.False(RelayNetworkUtils.TryParseHostPort("", defaultPort, out _, out _));
        Assert.False(RelayNetworkUtils.TryParseHostPort("   ", defaultPort, out _, out _));
        Assert.False(RelayNetworkUtils.TryParseHostPort(null!, defaultPort, out _, out _));
        Assert.False(RelayNetworkUtils.TryParseHostPort("192.168.1.42:99999", defaultPort, out _, out _));
        Assert.False(RelayNetworkUtils.TryParseHostPort("192.168.1.42:notaport", defaultPort, out _, out _));
        Assert.False(RelayNetworkUtils.TryParseHostPort("[::1", defaultPort, out _, out _));
        Assert.False(RelayNetworkUtils.TryParseHostPort("not a valid host", defaultPort, out _, out _));
    }

    [Fact]
    public void NetworkUtils_FindAvailablePort_SkipsBusyPort()
    {
        var listener = new TcpListener(IPAddress.Any, 0);
        try
        {
            listener.Start();
            var busyPort = ((IPEndPoint)listener.LocalEndpoint).Port;

            var foundPort = RelayNetworkUtils.FindAvailablePort(busyPort);

            Assert.NotEqual(busyPort, foundPort);
            Assert.True(foundPort > busyPort, $"Expected port > {busyPort}, got {foundPort}");
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task SenderAndReceiver_Loopback_HandshakeUdpStreamOutOfOrderClockSkewAndSignalJoint()
    {
        var port = RelayNetworkUtils.FindAvailablePort(45100);
        var server = new RelaySenderServer();
        RelayReceiverClient client = null;

        try
        {
            var initialManifest = new List<RelayDeviceManifest>
            {
                CreateManifest(slotId: 1, key: "K2VR.TEST::dev-1", name: "Test Device 1", jointCount: 3)
            };

            server.UpdateManifest(initialManifest);
            server.Start("sender-test-1", "Test Sender", port, forceTcpOnly: false);
            Assert.True(server.IsRunning, $"Server failed to start: {server.LastError}");

            var initialManifestTcs = new TaskCompletionSource<IReadOnlyList<RelayDeviceManifest>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var updatedManifestTcs = new TaskCompletionSource<IReadOnlyList<RelayDeviceManifest>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var frameTcs = new TaskCompletionSource<RelayDecodedFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            var signalTcs = new TaskCompletionSource<(string Key, int JointId)>(TaskCreationOptions.RunContinuationsAsynchronously);

            server.SignalJointRequested += (key, jointId) => signalTcs.TrySetResult((key, jointId));

            client = new RelayReceiverClient("conn-udp", "127.0.0.1", server.BoundPort, preferTcpOnly: false, "Test Receiver");
            client.ManifestReceived += (_, devices) =>
            {
                if (!initialManifestTcs.Task.IsCompleted)
                    initialManifestTcs.TrySetResult(devices);
                else if (devices.Count == 2)
                    updatedManifestTcs.TrySetResult(devices);
            };
            client.FrameReceived += frame => frameTcs.TrySetResult(frame);

            client.Start();

            // Wait for handshake and initial manifest
            var receivedManifest = await initialManifestTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(client.IsConnected);
            Assert.False(client.UsingTcpFallback);
            Assert.Single(receivedManifest);
            Assert.Equal("K2VR.TEST::dev-1", receivedManifest[0].RemoteDeviceKey);
            Assert.Equal(3, receivedManifest[0].Joints.Count);

            // Publish UDP pose frames until one arrives
            var publishCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var publishTask = Task.Run(async () =>
            {
                while (!frameTcs.Task.IsCompleted && !publishCts.IsCancellationRequested)
                {
                    var nowUs = RelayNetworkUtils.GetMonotonicMicroseconds();
                    server.PublishFrame(
                    [
                        new RelayDeviceFrameSnapshot
                        {
                            SlotId = 1,
                            IsSkeletonTracked = true,
                            HasPhysics = false,
                            Joints =
                            [
                                new RelayJointFrameData(0, 2, 1.0f, new Vector3(1, 2, 3), Quaternion.Identity, nowUs),
                                new RelayJointFrameData(1, 2, 0.9f, new Vector3(4, 5, 6), Quaternion.Identity, nowUs),
                                new RelayJointFrameData(2, 2, 0.8f, new Vector3(7, 8, 9), Quaternion.Identity, nowUs)
                            ]
                        }
                    ]);
                    await Task.Delay(15, publishCts.Token);
                }
            });

            var receivedFrame = await frameTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            publishCts.Cancel();
            try { await publishTask; } catch (OperationCanceledException) { }

            Assert.False(client.UsingTcpFallback);
            Assert.Single(receivedFrame.Devices);
            Assert.Equal((ushort)1, receivedFrame.Devices[0].SlotId);
            Assert.Equal(3, receivedFrame.Devices[0].Joints.Length);

            var localNowUs = RelayNetworkUtils.GetMonotonicMicroseconds();
            var deltaUs = Math.Abs(localNowUs - receivedFrame.Devices[0].Joints[0].PoseTimestampUs);
            Assert.True(deltaUs < 500_000, $"Mapped PoseTimestampUs drifted too far from local clock: {deltaUs} us");

            // Verify SignalJoint round-trip
            await client.SendSignalJointAsync("K2VR.TEST::dev-1", 2);
            var (sigKey, sigJointId) = await signalTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("K2VR.TEST::dev-1", sigKey);
            Assert.Equal(2, sigJointId);

            // Verify dynamic manifest hot-plug (2nd device)
            var updatedManifest = new List<RelayDeviceManifest>
            {
                initialManifest[0],
                CreateManifest(slotId: 2, key: "K2VR.TEST::dev-2", name: "Test Device 2", jointCount: 2)
            };
            server.UpdateManifest(updatedManifest);

            var receivedUpdated = await updatedManifestTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, receivedUpdated.Count);
            Assert.Equal("K2VR.TEST::dev-2", receivedUpdated[1].RemoteDeviceKey);
        }
        finally
        {
            if (client is not null)
            {
                await client.StopAsync();
                client.Dispose();
            }
            await server.StopAsync();
            server.Dispose();
        }
    }

    [Fact]
    public async Task SenderAndReceiver_Loopback_TcpOnlyFallback_DeliversFrames()
    {
        var port = RelayNetworkUtils.FindAvailablePort(45200);
        var server = new RelaySenderServer();
        RelayReceiverClient client = null;

        try
        {
            server.UpdateManifest(
            [
                CreateManifest(slotId: 1, key: "K2VR.TEST::tcp-dev", name: "TCP Device", jointCount: 2)
            ]);
            server.Start("sender-test-tcp", "Test TCP Sender", port, forceTcpOnly: false);
            Assert.True(server.IsRunning, $"Server failed to start: {server.LastError}");

            var manifestTcs = new TaskCompletionSource<IReadOnlyList<RelayDeviceManifest>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var frameTcs = new TaskCompletionSource<RelayDecodedFrame>(TaskCreationOptions.RunContinuationsAsynchronously);

            client = new RelayReceiverClient("conn-tcp", "127.0.0.1", server.BoundPort, preferTcpOnly: true, "Test TCP Receiver");
            client.ManifestReceived += (_, devices) => manifestTcs.TrySetResult(devices);
            client.FrameReceived += frame => frameTcs.TrySetResult(frame);

            client.Start();

            await manifestTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(client.IsConnected);
            Assert.True(client.UsingTcpFallback);

            var nowUs = RelayNetworkUtils.GetMonotonicMicroseconds();
            server.PublishFrame(
            [
                new RelayDeviceFrameSnapshot
                {
                    SlotId = 1,
                    IsSkeletonTracked = true,
                    HasPhysics = false,
                    Joints =
                    [
                        new RelayJointFrameData(0, 2, 1.0f, new Vector3(0.5f, 1.5f, -0.5f), Quaternion.Identity, nowUs),
                        new RelayJointFrameData(1, 2, 0.75f, new Vector3(-0.5f, 0.5f, 0.5f), Quaternion.Identity, nowUs)
                    ]
                }
            ]);

            var receivedFrame = await frameTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(client.UsingTcpFallback);
            Assert.Single(receivedFrame.Devices);
            Assert.Equal((ushort)1, receivedFrame.Devices[0].SlotId);
            Assert.Equal(2, receivedFrame.Devices[0].Joints.Length);
            Assert.Equal(new Vector3(0.5f, 1.5f, -0.5f), receivedFrame.Devices[0].Joints[0].Position);
        }
        finally
        {
            if (client is not null)
            {
                await client.StopAsync();
                client.Dispose();
            }
            await server.StopAsync();
            server.Dispose();
        }
    }

    [Fact]
    public void TrackingProfileManager_RelaySenderProfile_CannotBeRenamedOrDeleted()
    {
        TrackingProfileManager.EnsureBuiltInProfiles();

        var relayProfile = TrackingProfileManager.GetProfile(TrackingProfileManager.RelaySenderProfileId);
        Assert.NotNull(relayProfile);
        Assert.True(relayProfile!.IsRelaySender);

        Assert.False(TrackingProfileManager.RenameProfile(TrackingProfileManager.RelaySenderProfileId, "Renamed Relay"));
        Assert.False(TrackingProfileManager.DeleteProfile(TrackingProfileManager.RelaySenderProfileId));
    }

    private static RelayDeviceManifest CreateManifest(ushort slotId, string key, string name, int jointCount)
    {
        var joints = new List<RelayJointDefinition>(jointCount);
        for (var i = 0; i < jointCount; i++)
            joints.Add(new RelayJointDefinition(i, $"Joint{i}", i));

        return new RelayDeviceManifest(
            SlotId: slotId,
            RemoteDeviceKey: key,
            DisplayName: name,
            OriginPluginName: "TestPlugin",
            VariantName: string.Empty,
            DeviceFamilyId: "test.family",
            VariantId: string.Empty,
            HardwareSerial: $"SER-{slotId}",
            IsFlipSupported: false,
            IsAppOrientationSupported: false,
            IsPositionFilterBlockingEnabled: false,
            IsPhysicsOverrideEnabled: false,
            DefaultRecommendedPreset: 0,
            DeviceStatus: 0,
            DeviceStatusString: "OK",
            Joints: joints);
    }
}
