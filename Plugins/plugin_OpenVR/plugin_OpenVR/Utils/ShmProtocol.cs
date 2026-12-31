using System;
using System.Runtime.InteropServices;
using System.Text;

namespace plugin_OpenVR.Utils;

public static class ShmConstants
{
    public const uint Magic = 0x33454D41u; // "AME3"
    public const uint AbiVersion = 1u;
    public const int MaxVirtualTrackers = 16;
    public const int MaxControllerHands = 2;
    public const int MaxOpenVrDevices = 64;
    public const int CmdRingCapacity = 32; // Power of two
    public const uint CmdRingMask = CmdRingCapacity - 1u;
    public const int RegionBytes = 65536;
    public const long HostHeartbeatTimeoutUs = 250_000;
    public const long DriverHeartbeatTimeoutUs = 1_000_000;

    public const string WindowsMappingName = "Local\\Amethyst_OpenVR_SHM_v3";
    public const string LinuxFileName = "amethyst_openvr_v3.shm";

    // ShmHeader.DriverCapabilities
    public const uint CapHooksActive = 1u << 0;
    public const uint CapInputEmulation = 1u << 1;
    public const uint CapUnifiedVtableHook = 1u << 2;
    public const uint CapNullHmdActive = 1u << 3;

    // ShmVirtualTrackerSlot.Flags
    public const uint VtFlagConnected = 1u << 0;
    public const uint VtFlagPoseValid = 1u << 1;
    public const uint VtFlagHasVelocity = 1u << 2;
    public const uint VtFlagHasAcceleration = 1u << 3;
    public const uint VtFlagHasAngVelocity = 1u << 4;
    public const uint VtFlagHasAngAccel = 1u << 5;
    public const uint VtFlagStandable = 1u << 6;
    public const uint VtFlagStateInferred = 1u << 7;

    // ShmPoseOverrideSlot.Flags
    public const uint OvFlagEnabled = 1u << 0;
    public const uint OvFlagForceValid = 1u << 1;

    // ShmRawExternalDeviceSlot.Flags
    public const uint RawFlagPresent = 1u << 0;
    public const uint RawFlagConnected = 1u << 1;
    public const uint RawFlagPoseValid = 1u << 2;
    public const uint RawFlagIsAmethystOwned = 1u << 3;
    public const uint RawFlagIsNullDriver = 1u << 4;

    // ShmControllerInputSlot.BoolMask
    public const uint InputBoolSystemClick = 1u << 0;
    public const uint InputBoolPrimaryClick = 1u << 1;
    public const uint InputBoolPrimaryTouch = 1u << 2;
    public const uint InputBoolSecondaryClick = 1u << 3;
    public const uint InputBoolSecondaryTouch = 1u << 4;
    public const uint InputBoolTriggerTouch = 1u << 5;
    public const uint InputBoolGripTouch = 1u << 6;
    public const uint InputBoolJoystickClick = 1u << 7;
    public const uint InputBoolJoystickTouch = 1u << 8;

    // ShmControllerInputSlot.Scalars indices
    public const int InputScalarGrip = 0;
    public const int InputScalarTrigger = 1;
    public const int InputScalarJoyX = 2;
    public const int InputScalarJoyY = 3;

    // ShmCommand.OpCode
    public const ushort CmdSetTrackerState = 1;
    public const ushort CmdRequestVrRestart = 2;
    public const ushort CmdSetInterceptEnabled = 3;
    public const ushort CmdRefreshDeviceMeta = 4;

    // Structural offsets
    public const int ControlCommandsOffset = 64;
    public const int ControlResponsesOffset = 8768;
}

[StructLayout(LayoutKind.Explicit, Size = 64)]
public unsafe struct ShmHeader
{
    [FieldOffset(0)] public uint Magic;
    [FieldOffset(4)] public uint AbiVersion;
    [FieldOffset(8)] public uint DriverCapabilities;
    [FieldOffset(12)] public uint HostPid;
    [FieldOffset(16)] public uint DriverPid;
    [FieldOffset(20)] public uint Reserved0;
    [FieldOffset(24)] public long HostHeartbeatUs;
    [FieldOffset(32)] public long DriverHeartbeatUs;
    [FieldOffset(40)] public ulong ActiveOverrideMask;
    [FieldOffset(48)] public uint ActiveTrackerMask;
    [FieldOffset(52)] public uint ControlPortReserved;
    [FieldOffset(56)] public fixed uint Pad[2];
}

[StructLayout(LayoutKind.Explicit, Size = 96)]
public unsafe struct ShmVirtualTrackerSlot
{
    [FieldOffset(0)] public uint SeqLock;
    [FieldOffset(4)] public uint Flags;
    [FieldOffset(8)] public fixed float Pos[3];
    [FieldOffset(20)] public fixed float Rot[4];
    [FieldOffset(36)] public fixed float Vel[3];
    [FieldOffset(48)] public fixed float Acc[3];
    [FieldOffset(60)] public fixed float AngVel[3];
    [FieldOffset(72)] public fixed float AngAcc[3];
    [FieldOffset(84)] public uint Reserved0;
    [FieldOffset(88)] public long TimestampUs;
}

[StructLayout(LayoutKind.Explicit, Size = 32)]
public unsafe struct ShmControllerInputSlot
{
    [FieldOffset(0)] public uint SeqLock;
    [FieldOffset(4)] public uint BoolMask;
    [FieldOffset(8)] public fixed float Scalars[4];
    [FieldOffset(24)] public ulong Epoch;
}

[StructLayout(LayoutKind.Explicit, Size = 64)]
public unsafe struct ShmPoseOverrideSlot
{
    [FieldOffset(0)] public uint SeqLock;
    [FieldOffset(4)] public uint ChannelMask;
    [FieldOffset(8)] public uint Flags;
    [FieldOffset(12)] public float BlendAlpha;
    [FieldOffset(16)] public fixed float PosRawWorld[3];
    [FieldOffset(28)] public fixed float RotRawWorld[4];
    [FieldOffset(44)] public fixed float VelRawWorld[3];
    [FieldOffset(56)] public long TimestampUs;
}

[StructLayout(LayoutKind.Explicit, Size = 128)]
public unsafe struct ShmRawExternalDeviceSlot
{
    [FieldOffset(0)] public uint SeqLock;
    [FieldOffset(4)] public uint Flags;
    [FieldOffset(8)] public uint DeviceClass;
    [FieldOffset(12)] public int TrackingResult;
    [FieldOffset(16)] public fixed float PosRawWorld[3];
    [FieldOffset(28)] public fixed float RotRawWorld[4];
    [FieldOffset(44)] public fixed float VelRawWorld[3];
    [FieldOffset(56)] public fixed float AngVelRawWorld[3];
    [FieldOffset(68)] public uint Reserved0;
    [FieldOffset(72)] public long TimestampUs;
    [FieldOffset(80)] public fixed byte Serial[48];

    public string GetSerialString()
    {
        fixed (byte* ptr = Serial)
        {
            int len = 0;
            while (len < 48 && ptr[len] != 0)
                len++;
            return len == 0 ? string.Empty : Encoding.UTF8.GetString(ptr, len);
        }
    }

    public void SetSerialString(string value)
    {
        fixed (byte* ptr = Serial)
        {
            new Span<byte>(ptr, 48).Clear();
            if (string.IsNullOrEmpty(value)) return;
            var bytes = Encoding.UTF8.GetBytes(value);
            int copyLen = Math.Min(bytes.Length, 47);
            Marshal.Copy(bytes, 0, (IntPtr)ptr, copyLen);
        }
    }
}

[StructLayout(LayoutKind.Explicit, Size = 272)]
public unsafe struct ShmCommand
{
    [FieldOffset(0)] public uint RequestId;
    [FieldOffset(4)] public ushort OpCode;
    [FieldOffset(6)] public ushort Flags;
    [FieldOffset(8)] public uint Arg0;
    [FieldOffset(12)] public uint Arg1;
    [FieldOffset(16)] public fixed byte Payload[256];

    public void SetPayloadUtf8(string value)
    {
        fixed (byte* ptr = Payload)
        {
            new Span<byte>(ptr, 256).Clear();
            if (string.IsNullOrEmpty(value)) return;
            var bytes = Encoding.UTF8.GetBytes(value);
            int copyLen = Math.Min(bytes.Length, 255);
            Marshal.Copy(bytes, 0, (IntPtr)ptr, copyLen);
        }
    }

    public string GetPayloadUtf8()
    {
        fixed (byte* ptr = Payload)
        {
            int len = 0;
            while (len < 256 && ptr[len] != 0)
                len++;
            return len == 0 ? string.Empty : Encoding.UTF8.GetString(ptr, len);
        }
    }
}

[StructLayout(LayoutKind.Explicit, Size = 144)]
public unsafe struct ShmResponse
{
    [FieldOffset(0)] public uint RequestId;
    [FieldOffset(4)] public int StatusCode;
    [FieldOffset(8)] public uint Result0;
    [FieldOffset(12)] public uint Result1;
    [FieldOffset(16)] public fixed byte Payload[128];
}

[StructLayout(LayoutKind.Explicit, Size = 13376)]
public unsafe struct ShmControlRings
{
    [FieldOffset(0)] public uint CmdWriteIdx;
    [FieldOffset(4)] public uint CmdReadIdx;
    [FieldOffset(8)] public uint RespWriteIdx;
    [FieldOffset(12)] public uint RespReadIdx;
    [FieldOffset(16)] public fixed byte Pad[48];
    [FieldOffset(64)] public ShmCommand Commands;
    [FieldOffset(8768)] public ShmResponse Responses;
}

[StructLayout(LayoutKind.Explicit, Size = 27328)]
public struct AmethystShmRegion
{
    [FieldOffset(0)] public ShmHeader Header;
    [FieldOffset(64)] public ShmVirtualTrackerSlot VirtualTrackers;
    [FieldOffset(1600)] public ShmControllerInputSlot ControllerInputs;
    [FieldOffset(1664)] public ShmPoseOverrideSlot PoseOverrides;
    [FieldOffset(5760)] public ShmRawExternalDeviceSlot RawExternalDevices;
    [FieldOffset(13952)] public ShmControlRings Control;
}
