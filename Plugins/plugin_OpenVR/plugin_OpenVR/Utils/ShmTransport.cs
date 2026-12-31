using System;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace plugin_OpenVR.Utils;

/// <summary>
///     Cross-platform lock-free shared-memory transport for the unified 00Amethyst OpenVR driver.
///     Windows: Named MemoryMappedFile ("Local\Amethyst_OpenVR_SHM_v3").
///     Linux:   File-backed MemoryMappedFile at &lt;driver_root&gt;/amethyst_openvr_v3.shm.
/// </summary>
public sealed unsafe class ShmTransport : IDisposable
{
    private MemoryMappedFile _mmf;
    private MemoryMappedViewAccessor _accessor;
    private byte* _basePtr;
    private GCHandle _pinnedTestBuffer;
    private bool _disposed;

    public bool IsMapped => _basePtr != null && !_disposed;
    public string MappedLocation { get; private set; } = string.Empty;

    private ShmTransport()
    {
    }

    public static long GetMonotonicTimeUs()
    {
        long qpc = Stopwatch.GetTimestamp();
        long freq = Stopwatch.Frequency;
        return (qpc / freq) * 1_000_000L + ((qpc % freq) * 1_000_000L) / freq;
    }

    /// <summary>
    ///     Opens or creates the shared memory region for the active platform.
    /// </summary>
    /// <param name="linuxDriverRootPath">
    ///     Directory containing driver.vrdrivermanifest on Linux (ignored on Windows).
    /// </param>
    public static ShmTransport OpenOrCreate(string linuxDriverRootPath = null)
    {
        var transport = new ShmTransport();

        if (OperatingSystem.IsWindows())
        {
            transport.MappedLocation = ShmConstants.WindowsMappingName;
            transport._mmf = MemoryMappedFile.CreateOrOpen(
                ShmConstants.WindowsMappingName,
                ShmConstants.RegionBytes,
                MemoryMappedFileAccess.ReadWrite);
        }
        else
        {
            var root = string.IsNullOrWhiteSpace(linuxDriverRootPath)
                ? Path.GetTempPath()
                : linuxDriverRootPath;
            Directory.CreateDirectory(root);
            var filePath = Path.Combine(root, ShmConstants.LinuxFileName);
            transport.MappedLocation = filePath;

            var fs = new FileStream(filePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            if (fs.Length < ShmConstants.RegionBytes)
                fs.SetLength(ShmConstants.RegionBytes);

            transport._mmf = MemoryMappedFile.CreateFromFile(
                fs, null, ShmConstants.RegionBytes,
                MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
        }

        transport._accessor = transport._mmf.CreateViewAccessor(0, ShmConstants.RegionBytes, MemoryMappedFileAccess.ReadWrite);
        byte* ptr = null;
        transport._accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
        transport._basePtr = ptr + transport._accessor.PointerOffset;
        transport.InitializeHostHeader();
        return transport;
    }

    /// <summary>
    ///     Creates an in-memory ShmTransport backed by a pinned byte array (for deterministic unit tests).
    /// </summary>
    public static ShmTransport CreateInMemoryForTests(byte[] backingBuffer = null)
    {
        backingBuffer ??= new byte[ShmConstants.RegionBytes];
        if (backingBuffer.Length < Marshal.SizeOf<AmethystShmRegion>())
            throw new ArgumentException("Backing buffer is smaller than AmethystShmRegion.", nameof(backingBuffer));

        var transport = new ShmTransport
        {
            MappedLocation = "memory://test",
            _pinnedTestBuffer = GCHandle.Alloc(backingBuffer, GCHandleType.Pinned)
        };
        transport._basePtr = (byte*)transport._pinnedTestBuffer.AddrOfPinnedObject();
        transport.InitializeHostHeader();
        return transport;
    }

    private void InitializeHostHeader()
    {
        var region = RegionPtr;
        if (Volatile.Read(ref region->Header.Magic) != ShmConstants.Magic ||
            Volatile.Read(ref region->Header.AbiVersion) != ShmConstants.AbiVersion)
        {
            new Span<byte>(_basePtr, Marshal.SizeOf<AmethystShmRegion>()).Clear();
            Volatile.Write(ref region->Header.Magic, ShmConstants.Magic);
            Volatile.Write(ref region->Header.AbiVersion, ShmConstants.AbiVersion);
        }

        Volatile.Write(ref region->Header.HostPid, (uint)Environment.ProcessId);
        Volatile.Write(ref region->Header.HostHeartbeatUs, GetMonotonicTimeUs());
    }

    private AmethystShmRegion* RegionPtr => (AmethystShmRegion*)_basePtr;

    public uint AbiVersion => IsMapped ? Volatile.Read(ref RegionPtr->Header.AbiVersion) : 0u;
    public uint DriverPid => IsMapped ? Volatile.Read(ref RegionPtr->Header.DriverPid) : 0u;
    public uint DriverCapabilities => IsMapped ? Volatile.Read(ref RegionPtr->Header.DriverCapabilities) : 0u;

    public bool HooksActive => (DriverCapabilities & ShmConstants.CapHooksActive) != 0u;
    public bool InputEmulationSupported => (DriverCapabilities & ShmConstants.CapInputEmulation) != 0u;
    public bool UnifiedVtableHookActive => (DriverCapabilities & ShmConstants.CapUnifiedVtableHook) != 0u;
    public bool NullHmdActive => (DriverCapabilities & ShmConstants.CapNullHmdActive) != 0u;

    public void UpdateHostHeartbeat()
    {
        UpdateHostHeartbeat(GetMonotonicTimeUs());
    }

    public void UpdateHostHeartbeat(long nowUs)
    {
        if (!IsMapped) return;
        Volatile.Write(ref RegionPtr->Header.HostHeartbeatUs, nowUs);
    }

    public long ReadHostHeartbeatUs() => IsMapped ? Volatile.Read(ref RegionPtr->Header.HostHeartbeatUs) : 0L;

    public long ReadDriverHeartbeatUs() => IsMapped ? Volatile.Read(ref RegionPtr->Header.DriverHeartbeatUs) : 0L;

    public void SetDriverHeartbeatForTests(long nowUs, uint capabilities)
    {
        if (!IsMapped) return;
        Volatile.Write(ref RegionPtr->Header.DriverCapabilities, capabilities);
        Volatile.Write(ref RegionPtr->Header.DriverHeartbeatUs, nowUs);
    }

    public bool IsDriverAlive(long? nowUsOverride = null)
    {
        if (!IsMapped) return false;
        long hb = ReadDriverHeartbeatUs();
        if (hb <= 0) return false;
        long now = nowUsOverride ?? GetMonotonicTimeUs();
        long age = now - hb;
        return age >= -100_000 && age <= ShmConstants.DriverHeartbeatTimeoutUs;
    }

    public bool IsHostAlive(long nowUs)
    {
        if (!IsMapped) return false;
        long hb = ReadHostHeartbeatUs();
        if (hb <= 0) return false;
        long age = nowUs - hb;
        return age >= -50_000 && age <= ShmConstants.HostHeartbeatTimeoutUs;
    }

    public ulong ReadActiveOverrideMask() => IsMapped ? Volatile.Read(ref RegionPtr->Header.ActiveOverrideMask) : 0UL;

    public void SetActiveOverrideMaskBit(uint deviceIndex, bool enabled)
    {
        if (!IsMapped || deviceIndex >= ShmConstants.MaxOpenVrDevices) return;
        ulong bit = 1UL << (int)deviceIndex;
        ref ulong mask = ref RegionPtr->Header.ActiveOverrideMask;
        while (true)
        {
            ulong current = Volatile.Read(ref mask);
            ulong next = enabled ? (current | bit) : (current & ~bit);
            if (Interlocked.CompareExchange(ref mask, next, current) == current)
                break;
        }
    }

    public void SetActiveTrackerMaskBit(int roleIndex, bool enabled)
    {
        if (!IsMapped || roleIndex < 0 || roleIndex >= ShmConstants.MaxVirtualTrackers) return;
        uint bit = 1u << roleIndex;
        ref uint mask = ref RegionPtr->Header.ActiveTrackerMask;
        while (true)
        {
            uint current = Volatile.Read(ref mask);
            uint next = enabled ? (current | bit) : (current & ~bit);
            if (Interlocked.CompareExchange(ref mask, next, current) == current)
                break;
        }
    }

    #region Generic Seqlock Helpers

    private static void SeqlockWrite<T>(T* slotPtr, in T value) where T : unmanaged
    {
        uint* seqPtr = (uint*)slotPtr;
        uint s = Volatile.Read(ref *seqPtr);
        Volatile.Write(ref *seqPtr, s + 1u);
        Thread.MemoryBarrier();

        int payloadSize = sizeof(T) - sizeof(uint);
        fixed (T* srcPtr = &value)
        {
            Buffer.MemoryCopy((byte*)srcPtr + sizeof(uint), (byte*)slotPtr + sizeof(uint), payloadSize, payloadSize);
        }

        Thread.MemoryBarrier();
        Volatile.Write(ref *seqPtr, s + 2u);
    }

    private static bool SeqlockRead<T>(T* slotPtr, out T value, int maxRetries = 4) where T : unmanaged
    {
        uint* seqPtr = (uint*)slotPtr;
        T local = default;

        for (int attempt = 0; attempt < maxRetries; attempt++)
        {
            uint s1 = Volatile.Read(ref *seqPtr);
            if ((s1 & 1u) != 0u)
                continue;

            Buffer.MemoryCopy(slotPtr, &local, sizeof(T), sizeof(T));
            Thread.MemoryBarrier();

            uint s2 = Volatile.Read(ref *seqPtr);
            if (s1 == s2)
            {
                value = local;
                return true;
            }
        }

        value = default;
        return false;
    }

    #endregion

    #region Data Planes

    public void WriteVirtualTracker(int roleIndex, in ShmVirtualTrackerSlot slot)
    {
        if (!IsMapped || roleIndex < 0 || roleIndex >= ShmConstants.MaxVirtualTrackers) return;
        ShmVirtualTrackerSlot* baseSlot = &RegionPtr->VirtualTrackers;
        SeqlockWrite(baseSlot + roleIndex, slot);
    }

    public bool TryReadVirtualTracker(int roleIndex, out ShmVirtualTrackerSlot slot, int maxRetries = 4)
    {
        if (!IsMapped || roleIndex < 0 || roleIndex >= ShmConstants.MaxVirtualTrackers)
        {
            slot = default;
            return false;
        }
        ShmVirtualTrackerSlot* baseSlot = &RegionPtr->VirtualTrackers;
        return SeqlockRead(baseSlot + roleIndex, out slot, maxRetries);
    }

    public void WriteControllerInput(int handIndex, in ShmControllerInputSlot slot)
    {
        if (!IsMapped || handIndex < 0 || handIndex >= ShmConstants.MaxControllerHands) return;
        ShmControllerInputSlot* baseSlot = &RegionPtr->ControllerInputs;
        SeqlockWrite(baseSlot + handIndex, slot);
    }

    public bool TryReadControllerInput(int handIndex, out ShmControllerInputSlot slot, int maxRetries = 4)
    {
        if (!IsMapped || handIndex < 0 || handIndex >= ShmConstants.MaxControllerHands)
        {
            slot = default;
            return false;
        }
        ShmControllerInputSlot* baseSlot = &RegionPtr->ControllerInputs;
        return SeqlockRead(baseSlot + handIndex, out slot, maxRetries);
    }

    public void WritePoseOverride(uint deviceIndex, in ShmPoseOverrideSlot slot)
    {
        if (!IsMapped || deviceIndex >= ShmConstants.MaxOpenVrDevices) return;
        ShmPoseOverrideSlot* baseSlot = &RegionPtr->PoseOverrides;
        SeqlockWrite(baseSlot + deviceIndex, slot);
    }

    public bool TryReadPoseOverride(uint deviceIndex, out ShmPoseOverrideSlot slot, int maxRetries = 4)
    {
        if (!IsMapped || deviceIndex >= ShmConstants.MaxOpenVrDevices)
        {
            slot = default;
            return false;
        }
        ShmPoseOverrideSlot* baseSlot = &RegionPtr->PoseOverrides;
        return SeqlockRead(baseSlot + deviceIndex, out slot, maxRetries);
    }

    public bool TryReadRawExternalDevice(uint deviceIndex, out ShmRawExternalDeviceSlot slot, int maxRetries = 4)
    {
        if (!IsMapped || deviceIndex >= ShmConstants.MaxOpenVrDevices)
        {
            slot = default;
            return false;
        }
        ShmRawExternalDeviceSlot* baseSlot = &RegionPtr->RawExternalDevices;
        return SeqlockRead(baseSlot + deviceIndex, out slot, maxRetries);
    }

    public void WriteRawExternalDevice(uint deviceIndex, in ShmRawExternalDeviceSlot slot)
    {
        if (!IsMapped || deviceIndex >= ShmConstants.MaxOpenVrDevices) return;
        ShmRawExternalDeviceSlot* baseSlot = &RegionPtr->RawExternalDevices;
        SeqlockWrite(baseSlot + deviceIndex, slot);
    }

    #endregion

    #region SPSC Control Rings

    public bool TryEnqueueCommand(in ShmCommand cmd)
    {
        if (!IsMapped) return false;
        ShmControlRings* ctrl = &RegionPtr->Control;
        uint w = Volatile.Read(ref ctrl->CmdWriteIdx);
        uint r = Volatile.Read(ref ctrl->CmdReadIdx);
        if ((w - r) >= ShmConstants.CmdRingCapacity)
            return false;

        ShmCommand* slots = &ctrl->Commands;
        slots[w & ShmConstants.CmdRingMask] = cmd;
        Thread.MemoryBarrier();
        Volatile.Write(ref ctrl->CmdWriteIdx, w + 1u);
        return true;
    }

    public bool TryDequeueResponse(out ShmResponse resp)
    {
        if (!IsMapped)
        {
            resp = default;
            return false;
        }
        ShmControlRings* ctrl = &RegionPtr->Control;
        uint r = Volatile.Read(ref ctrl->RespReadIdx);
        uint w = Volatile.Read(ref ctrl->RespWriteIdx);
        if (r == w)
        {
            resp = default;
            return false;
        }

        ShmResponse* slots = &ctrl->Responses;
        resp = slots[r & ShmConstants.CmdRingMask];
        Thread.MemoryBarrier();
        Volatile.Write(ref ctrl->RespReadIdx, r + 1u);
        return true;
    }

    // Driver-side ring methods exposed for unit tests
    public bool TryDequeueCommandForTests(out ShmCommand cmd)
    {
        if (!IsMapped)
        {
            cmd = default;
            return false;
        }
        ShmControlRings* ctrl = &RegionPtr->Control;
        uint r = Volatile.Read(ref ctrl->CmdReadIdx);
        uint w = Volatile.Read(ref ctrl->CmdWriteIdx);
        if (r == w)
        {
            cmd = default;
            return false;
        }

        ShmCommand* slots = &ctrl->Commands;
        cmd = slots[r & ShmConstants.CmdRingMask];
        Thread.MemoryBarrier();
        Volatile.Write(ref ctrl->CmdReadIdx, r + 1u);
        return true;
    }

    public bool TryEnqueueResponseForTests(in ShmResponse resp)
    {
        if (!IsMapped) return false;
        ShmControlRings* ctrl = &RegionPtr->Control;
        uint w = Volatile.Read(ref ctrl->RespWriteIdx);
        uint r = Volatile.Read(ref ctrl->RespReadIdx);
        if ((w - r) >= ShmConstants.CmdRingCapacity)
            return false;

        ShmResponse* slots = &ctrl->Responses;
        slots[w & ShmConstants.CmdRingMask] = resp;
        Thread.MemoryBarrier();
        Volatile.Write(ref ctrl->RespWriteIdx, w + 1u);
        return true;
    }

    #endregion

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_basePtr != null)
        {
            // Clear host heartbeat so driver enters 250ms fail-safe cleanly
            Volatile.Write(ref RegionPtr->Header.HostHeartbeatUs, 0L);
            Volatile.Write(ref RegionPtr->Header.HostPid, 0u);
        }

        if (_accessor != null)
        {
            _accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            _accessor.Dispose();
            _accessor = null;
        }

        _mmf?.Dispose();
        _mmf = null;

        if (_pinnedTestBuffer.IsAllocated)
            _pinnedTestBuffer.Free();

        _basePtr = null;
    }
}
