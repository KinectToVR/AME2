using System;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Amethyst.Contract;
using Xunit;

namespace Amethyst.Tests.Core;

public sealed class ShmAbiTests
{
    private static readonly Lazy<Assembly> PluginOpenVrAssembly = new(LoadPluginOpenVrAssembly);

    private static Assembly LoadPluginOpenVrAssembly() => LoadPluginOpenVrAssemblyFromPath();

    private static Assembly LoadPluginOpenVrAssemblyFromPath([System.Runtime.CompilerServices.CallerFilePath] string sourcePath = "")
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Amethyst.sln")))
            dir = dir.Parent;

        if (dir is null && !string.IsNullOrEmpty(sourcePath))
        {
            var srcDir = new FileInfo(sourcePath).Directory;
            while (srcDir is not null && !File.Exists(Path.Combine(srcDir.FullName, "Amethyst.sln")))
                srcDir = srcDir.Parent;
            dir = srcDir;
        }

        Assert.NotNull(dir);

        string[] candidates =
        [
            Path.Combine(dir.FullName, "Plugins", "plugin_OpenVR", "plugin_OpenVR", "bin", "Debug", "net8.0", "plugin_OpenVR.dll"),
            Path.Combine(dir.FullName, "Plugins", "plugin_OpenVR", "plugin_OpenVR", "bin", "x64", "Debug", "net8.0", "plugin_OpenVR.dll"),
            Path.Combine(dir.FullName, "Plugins", "plugin_OpenVR", "plugin_OpenVR", "bin", "Release", "net8.0", "plugin_OpenVR.dll"),
            Path.Combine(dir.FullName, "Plugins", "plugin_OpenVR", "plugin_OpenVR", "bin", "x64", "Release", "net8.0", "plugin_OpenVR.dll")
        ];

        foreach (var path in candidates)
        {
            if (File.Exists(path))
                return Assembly.LoadFrom(path);
        }

        throw new FileNotFoundException($"Could not locate built plugin_OpenVR.dll. Checked: {string.Join(", ", candidates)}");
    }

    private static Type GetPluginType(string fullName)
    {
        var t = PluginOpenVrAssembly.Value.GetType(fullName, throwOnError: false);
        Assert.NotNull(t);
        return t!;
    }

    private static void AssertFieldOffset(Type type, string fieldName, int expectedOffset)
    {
        var actual = Marshal.OffsetOf(type, fieldName).ToInt32();
        Assert.Equal(expectedOffset, actual);
    }

    [Fact]
    public void ShmStructsMatchCppAbiSizesAndOffsets()
    {
        var header = GetPluginType("plugin_OpenVR.Utils.ShmHeader");
        Assert.Equal(64, Marshal.SizeOf(header));
        AssertFieldOffset(header, "Magic", 0);
        AssertFieldOffset(header, "AbiVersion", 4);
        AssertFieldOffset(header, "DriverCapabilities", 8);
        AssertFieldOffset(header, "HostPid", 12);
        AssertFieldOffset(header, "DriverPid", 16);
        AssertFieldOffset(header, "Reserved0", 20);
        AssertFieldOffset(header, "HostHeartbeatUs", 24);
        AssertFieldOffset(header, "DriverHeartbeatUs", 32);
        AssertFieldOffset(header, "ActiveOverrideMask", 40);
        AssertFieldOffset(header, "ActiveTrackerMask", 48);
        AssertFieldOffset(header, "ControlPortReserved", 52);
        AssertFieldOffset(header, "Pad", 56);

        var vt = GetPluginType("plugin_OpenVR.Utils.ShmVirtualTrackerSlot");
        Assert.Equal(96, Marshal.SizeOf(vt));
        AssertFieldOffset(vt, "SeqLock", 0);
        AssertFieldOffset(vt, "Flags", 4);
        AssertFieldOffset(vt, "Pos", 8);
        AssertFieldOffset(vt, "Rot", 20);
        AssertFieldOffset(vt, "Vel", 36);
        AssertFieldOffset(vt, "Acc", 48);
        AssertFieldOffset(vt, "AngVel", 60);
        AssertFieldOffset(vt, "AngAcc", 72);
        AssertFieldOffset(vt, "Reserved0", 84);
        AssertFieldOffset(vt, "TimestampUs", 88);

        var ctrlInput = GetPluginType("plugin_OpenVR.Utils.ShmControllerInputSlot");
        Assert.Equal(32, Marshal.SizeOf(ctrlInput));
        AssertFieldOffset(ctrlInput, "SeqLock", 0);
        AssertFieldOffset(ctrlInput, "BoolMask", 4);
        AssertFieldOffset(ctrlInput, "Scalars", 8);
        AssertFieldOffset(ctrlInput, "Epoch", 24);

        var ov = GetPluginType("plugin_OpenVR.Utils.ShmPoseOverrideSlot");
        Assert.Equal(64, Marshal.SizeOf(ov));
        AssertFieldOffset(ov, "SeqLock", 0);
        AssertFieldOffset(ov, "ChannelMask", 4);
        AssertFieldOffset(ov, "Flags", 8);
        AssertFieldOffset(ov, "BlendAlpha", 12);
        AssertFieldOffset(ov, "PosRawWorld", 16);
        AssertFieldOffset(ov, "RotRawWorld", 28);
        AssertFieldOffset(ov, "VelRawWorld", 44);
        AssertFieldOffset(ov, "TimestampUs", 56);

        var raw = GetPluginType("plugin_OpenVR.Utils.ShmRawExternalDeviceSlot");
        Assert.Equal(128, Marshal.SizeOf(raw));
        AssertFieldOffset(raw, "SeqLock", 0);
        AssertFieldOffset(raw, "Flags", 4);
        AssertFieldOffset(raw, "DeviceClass", 8);
        AssertFieldOffset(raw, "TrackingResult", 12);
        AssertFieldOffset(raw, "PosRawWorld", 16);
        AssertFieldOffset(raw, "RotRawWorld", 28);
        AssertFieldOffset(raw, "VelRawWorld", 44);
        AssertFieldOffset(raw, "AngVelRawWorld", 56);
        AssertFieldOffset(raw, "Reserved0", 68);
        AssertFieldOffset(raw, "TimestampUs", 72);
        AssertFieldOffset(raw, "Serial", 80);

        var cmd = GetPluginType("plugin_OpenVR.Utils.ShmCommand");
        Assert.Equal(272, Marshal.SizeOf(cmd));
        AssertFieldOffset(cmd, "RequestId", 0);
        AssertFieldOffset(cmd, "OpCode", 4);
        AssertFieldOffset(cmd, "Flags", 6);
        AssertFieldOffset(cmd, "Arg0", 8);
        AssertFieldOffset(cmd, "Arg1", 12);
        AssertFieldOffset(cmd, "Payload", 16);

        var resp = GetPluginType("plugin_OpenVR.Utils.ShmResponse");
        Assert.Equal(144, Marshal.SizeOf(resp));
        AssertFieldOffset(resp, "RequestId", 0);
        AssertFieldOffset(resp, "StatusCode", 4);
        AssertFieldOffset(resp, "Result0", 8);
        AssertFieldOffset(resp, "Result1", 12);
        AssertFieldOffset(resp, "Payload", 16);

        var rings = GetPluginType("plugin_OpenVR.Utils.ShmControlRings");
        Assert.Equal(13376, Marshal.SizeOf(rings));
        AssertFieldOffset(rings, "CmdWriteIdx", 0);
        AssertFieldOffset(rings, "CmdReadIdx", 4);
        AssertFieldOffset(rings, "RespWriteIdx", 8);
        AssertFieldOffset(rings, "RespReadIdx", 12);
        AssertFieldOffset(rings, "Commands", 64);
        AssertFieldOffset(rings, "Responses", 8768);

        var region = GetPluginType("plugin_OpenVR.Utils.AmethystShmRegion");
        Assert.Equal(27328, Marshal.SizeOf(region));
        AssertFieldOffset(region, "Header", 0);
        AssertFieldOffset(region, "VirtualTrackers", 64);
        AssertFieldOffset(region, "ControllerInputs", 1600);
        AssertFieldOffset(region, "PoseOverrides", 1664);
        AssertFieldOffset(region, "RawExternalDevices", 5760);
        AssertFieldOffset(region, "Control", 13952);
    }

    [Fact]
    public async Task SeqlockStressTestHasZeroTornReads()
    {
        var transportType = GetPluginType("plugin_OpenVR.Utils.ShmTransport");
        var slotType = GetPluginType("plugin_OpenVR.Utils.ShmPoseOverrideSlot");
        var createMem = transportType.GetMethod("CreateInMemoryForTests", BindingFlags.Public | BindingFlags.Static)!;
        var writeMethod = transportType.GetMethod("WritePoseOverride", BindingFlags.Public | BindingFlags.Instance)!;
        var readMethod = transportType.GetMethod("TryReadPoseOverride", BindingFlags.Public | BindingFlags.Instance)!;

        using var transport = (IDisposable)createMem.Invoke(null, [null])!;
        var cts = new CancellationTokenSource();
        int tornReads = 0;
        long totalReads = 0;

        // 1 writer writing coherent tuples (TimestampUs == k, BlendAlpha == (k % 1000) / 1000f, ChannelMask == (uint)k)
        var writerTask = Task.Run(() =>
        {
            var flagsField = slotType.GetField("Flags")!;
            var channelField = slotType.GetField("ChannelMask")!;
            var blendField = slotType.GetField("BlendAlpha")!;
            var tsField = slotType.GetField("TimestampUs")!;

            for (int k = 1; k <= 100_000; k++)
            {
                object slot = Activator.CreateInstance(slotType)!;
                flagsField.SetValue(slot, 1u);
                channelField.SetValue(slot, (uint)k);
                blendField.SetValue(slot, (k % 1000) / 1000f);
                tsField.SetValue(slot, (long)k);
                writeMethod.Invoke(transport, [(uint)2, slot]);
            }

            cts.Cancel();
        });

        // 4 concurrent readers verifying every successful read is completely coherent
        var channelGetter = slotType.GetField("ChannelMask")!;
        var blendGetter = slotType.GetField("BlendAlpha")!;
        var tsGetter = slotType.GetField("TimestampUs")!;

        Task[] readers = new Task[4];
        for (int r = 0; r < readers.Length; r++)
        {
            readers[r] = Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    object[] args = [(uint)2, null!, 4];
                    bool ok = (bool)readMethod.Invoke(transport, args)!;
                    if (!ok) continue;

                    var snap = args[1];
                    long ts = (long)tsGetter.GetValue(snap)!;
                    if (ts == 0) continue;

                    uint ch = (uint)channelGetter.GetValue(snap)!;
                    float blend = (float)blendGetter.GetValue(snap)!;
                    float expectedBlend = (ts % 1000) / 1000f;

                    if (ch != (uint)ts || MathF.Abs(blend - expectedBlend) > 1e-6f)
                        Interlocked.Increment(ref tornReads);

                    Interlocked.Increment(ref totalReads);
                }
            });
        }

        await Task.WhenAll([writerTask, .. readers]);

        Assert.Equal(0, tornReads);
        Assert.True(totalReads > 0);
    }

    [Fact]
    public void SpscRingWrapAroundAndBackpressureAndCorrelationWork()
    {
        var transportType = GetPluginType("plugin_OpenVR.Utils.ShmTransport");
        var cmdType = GetPluginType("plugin_OpenVR.Utils.ShmCommand");
        var respType = GetPluginType("plugin_OpenVR.Utils.ShmResponse");

        var createMem = transportType.GetMethod("CreateInMemoryForTests", BindingFlags.Public | BindingFlags.Static)!;
        var enqueueCmd = transportType.GetMethod("TryEnqueueCommand", BindingFlags.Public | BindingFlags.Instance)!;
        var dequeueCmd = transportType.GetMethod("TryDequeueCommandForTests", BindingFlags.Public | BindingFlags.Instance)!;
        var enqueueResp = transportType.GetMethod("TryEnqueueResponseForTests", BindingFlags.Public | BindingFlags.Instance)!;
        var dequeueResp = transportType.GetMethod("TryDequeueResponse", BindingFlags.Public | BindingFlags.Instance)!;

        using var transport = (IDisposable)createMem.Invoke(null, [null])!;

        var cmdReqIdField = cmdType.GetField("RequestId")!;
        var cmdOpField = cmdType.GetField("OpCode")!;
        var respReqIdField = respType.GetField("RequestId")!;
        var respStatusField = respType.GetField("StatusCode")!;

        // 1. Fill ring to capacity (32), assert 33rd returns false (backpressure)
        for (uint i = 1; i <= 32; i++)
        {
            object cmd = Activator.CreateInstance(cmdType)!;
            cmdReqIdField.SetValue(cmd, i);
            cmdOpField.SetValue(cmd, (ushort)1);
            Assert.True((bool)enqueueCmd.Invoke(transport, [cmd])!);
        }

        object overflowCmd = Activator.CreateInstance(cmdType)!;
        cmdReqIdField.SetValue(overflowCmd, 33u);
        Assert.False((bool)enqueueCmd.Invoke(transport, [overflowCmd])!);

        // 2. Drain all 32 and verify FIFO order
        for (uint i = 1; i <= 32; i++)
        {
            object[] args = [null!];
            Assert.True((bool)dequeueCmd.Invoke(transport, args)!);
            Assert.Equal(i, (uint)cmdReqIdField.GetValue(args[0])!);
        }

        // Empty now
        object[] emptyArgs = [null!];
        Assert.False((bool)dequeueCmd.Invoke(transport, emptyArgs)!);

        // 3. Wrap-around across 100 command/response pairs
        for (uint i = 100; i < 200; i++)
        {
            object cmd = Activator.CreateInstance(cmdType)!;
            cmdReqIdField.SetValue(cmd, i);
            cmdOpField.SetValue(cmd, (ushort)4);
            Assert.True((bool)enqueueCmd.Invoke(transport, [cmd])!);

            object[] cmdOut = [null!];
            Assert.True((bool)dequeueCmd.Invoke(transport, cmdOut)!);
            uint poppedId = (uint)cmdReqIdField.GetValue(cmdOut[0])!;
            Assert.Equal(i, poppedId);

            object resp = Activator.CreateInstance(respType)!;
            respReqIdField.SetValue(resp, poppedId);
            respStatusField.SetValue(resp, 0);
            Assert.True((bool)enqueueResp.Invoke(transport, [resp])!);

            object[] respOut = [null!];
            Assert.True((bool)dequeueResp.Invoke(transport, respOut)!);
            Assert.Equal(i, (uint)respReqIdField.GetValue(respOut[0])!);
            Assert.Equal(0, (int)respStatusField.GetValue(respOut[0])!);
        }
    }

    [Fact]
    public void HostHeartbeat250msFailSafeTriggersWhenStale()
    {
        var transportType = GetPluginType("plugin_OpenVR.Utils.ShmTransport");
        var createMem = transportType.GetMethod("CreateInMemoryForTests", BindingFlags.Public | BindingFlags.Static)!;
        var updateHb = transportType.GetMethod("UpdateHostHeartbeat", [typeof(long)])!;
        var isHostAlive = transportType.GetMethod("IsHostAlive", [typeof(long)])!;

        using var transport = (IDisposable)createMem.Invoke(null, [null])!;

        long t0 = 10_000_000L;
        updateHb.Invoke(transport, [t0]);

        Assert.True((bool)isHostAlive.Invoke(transport, [t0 + 100_000L])!);  // 100 ms -> alive
        Assert.True((bool)isHostAlive.Invoke(transport, [t0 + 250_000L])!);  // 250 ms -> boundary alive
        Assert.False((bool)isHostAlive.Invoke(transport, [t0 + 250_001L])!); // > 250 ms -> fail-safe passthrough
    }

    [Fact]
    public void NonIdentityWorldFromDriverForwardAndInverseRoundTripPreservesPartialMask()
    {
        // Non-identity WMR-style driver transform
        var qWfd = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.75f, -0.2f, 0.35f));
        var tWfd = new Vector3(1.25f, -0.4f, 2.1f);
        var qDfh = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(-0.15f, 0.1f, -0.05f));
        var tDfh = new Vector3(0.02f, -0.03f, 0.05f);

        var origDrvPos = new Vector3(0.4f, 1.1f, -0.6f);
        var origDrvRot = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.5f, 0.3f, -0.4f));
        var origDrvVel = new Vector3(0.8f, -0.2f, 0.4f);

        // Forward: Driver Space -> OpenVR Raw World Space (PLAN.md §3.4)
        var rawWorldPos = Vector3.Transform(origDrvPos + Vector3.Transform(tDfh, origDrvRot), qWfd) + tWfd;
        var rawWorldRot = Quaternion.Normalize(qWfd * origDrvRot * qDfh);
        var rawWorldVel = Vector3.Transform(origDrvVel, qWfd);

        // Inverse: OpenVR Raw World Space -> Driver Space (full override with identical target should recover exact original)
        var qWfdInv = Quaternion.Conjugate(qWfd);
        var qDfhInv = Quaternion.Conjugate(qDfh);

        var recoveredRot = Quaternion.Normalize(qWfdInv * rawWorldRot * qDfhInv);
        var recoveredPos = Vector3.Transform(rawWorldPos - tWfd, qWfdInv) - Vector3.Transform(tDfh, recoveredRot);
        var recoveredVel = Vector3.Transform(rawWorldVel, qWfdInv);

        Assert.True(Vector3.Distance(origDrvPos, recoveredPos) < 1e-5f);
        Assert.True(Vector3.Distance(origDrvVel, recoveredVel) < 1e-5f);
        Assert.True(MathF.Abs(Quaternion.Dot(origDrvRot, recoveredRot)) > 0.999999f);

        // Partial channel mask (Position | Velocity only, Orientation untouched):
        var overrideWorldPos = new Vector3(-0.3f, 1.45f, 0.2f);
        var overrideWorldVel = new Vector3(-0.5f, 0.1f, 0.9f);
        var channels = PoseOverrideChannels.Position | PoseOverrideChannels.Velocity | PoseOverrideChannels.Validity;

        var qForDfh = (channels & PoseOverrideChannels.Orientation) != 0 ? recoveredRot : origDrvRot;
        var injectedDrvPos = Vector3.Transform(overrideWorldPos - tWfd, qWfdInv) - Vector3.Transform(tDfh, qForDfh);
        var injectedDrvVel = Vector3.Transform(overrideWorldVel, qWfdInv);

        // Re-forward check: injected driver pose maps back to exact overrideWorldPos with origDrvRot preserved
        var finalWorldPos = Vector3.Transform(injectedDrvPos + Vector3.Transform(tDfh, qForDfh), qWfd) + tWfd;
        var finalWorldVel = Vector3.Transform(injectedDrvVel, qWfd);

        Assert.Equal(origDrvRot, qForDfh);
        Assert.True(Vector3.Distance(overrideWorldPos, finalWorldPos) < 1e-5f);
        Assert.True(Vector3.Distance(overrideWorldVel, finalWorldVel) < 1e-5f);
    }
}
