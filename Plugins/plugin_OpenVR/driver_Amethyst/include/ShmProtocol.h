#pragma once

#include <cstddef>
#include <cstdint>

namespace amethyst::shm
{
    constexpr uint32_t kShmMagic = 0x33454D41u; // "AME3"
    constexpr uint32_t kShmAbiVersion = 1u;
    constexpr uint32_t kMaxVirtualTrackers = 16u;
    constexpr uint32_t kMaxControllerHands = 2u;
    constexpr uint32_t kMaxOpenVrDevices = 64u;
    constexpr uint32_t kCmdRingCapacity = 32u; // Power of two
    constexpr uint32_t kCmdRingMask = kCmdRingCapacity - 1u;
    constexpr uint32_t kShmRegionBytes = 65536u;
    constexpr int64_t  kHostHeartbeatTimeoutUs = 250000; // 250 ms fail-safe

    // ShmHeader::driverCapabilities bitmask
    constexpr uint32_t kCapHooksActive       = 1u << 0;
    constexpr uint32_t kCapInputEmulation    = 1u << 1;
    constexpr uint32_t kCapUnifiedVtableHook = 1u << 2;
    constexpr uint32_t kCapNullHmdActive     = 1u << 3;

    // ShmVirtualTrackerSlot::flags bitmask
    constexpr uint32_t kVtFlagConnected       = 1u << 0;
    constexpr uint32_t kVtFlagPoseValid       = 1u << 1;
    constexpr uint32_t kVtFlagHasVelocity     = 1u << 2;
    constexpr uint32_t kVtFlagHasAcceleration = 1u << 3;
    constexpr uint32_t kVtFlagHasAngVelocity  = 1u << 4;
    constexpr uint32_t kVtFlagHasAngAccel     = 1u << 5;
    constexpr uint32_t kVtFlagStandable       = 1u << 6;
    constexpr uint32_t kVtFlagStateInferred   = 1u << 7;

    // ShmPoseOverrideSlot::channelMask bitmask (matches Amethyst.Contract.PoseOverrideChannels)
    constexpr uint32_t kOverrideNone        = 0u;
    constexpr uint32_t kOverridePosition    = 1u << 0;
    constexpr uint32_t kOverrideOrientation = 1u << 1;
    constexpr uint32_t kOverrideVelocity    = 1u << 2;
    constexpr uint32_t kOverrideValidity    = 1u << 3;

    // ShmPoseOverrideSlot::flags bitmask
    constexpr uint32_t kOvFlagEnabled    = 1u << 0;
    constexpr uint32_t kOvFlagForceValid = 1u << 1;

    // ShmRawExternalDeviceSlot::flags bitmask
    constexpr uint32_t kRawFlagPresent         = 1u << 0;
    constexpr uint32_t kRawFlagConnected       = 1u << 1;
    constexpr uint32_t kRawFlagPoseValid       = 1u << 2;
    constexpr uint32_t kRawFlagIsAmethystOwned = 1u << 3;
    constexpr uint32_t kRawFlagIsNullDriver    = 1u << 4;

    // ShmControllerInputSlot::boolMask bit indices
    constexpr uint32_t kInputBoolSystemClick   = 1u << 0;
    constexpr uint32_t kInputBoolPrimaryClick  = 1u << 1; // X (left) / A (right)
    constexpr uint32_t kInputBoolPrimaryTouch  = 1u << 2;
    constexpr uint32_t kInputBoolSecondaryClick = 1u << 3; // Y (left) / B (right)
    constexpr uint32_t kInputBoolSecondaryTouch = 1u << 4;
    constexpr uint32_t kInputBoolTriggerTouch  = 1u << 5;
    constexpr uint32_t kInputBoolGripTouch     = 1u << 6;
    constexpr uint32_t kInputBoolJoystickClick = 1u << 7;
    constexpr uint32_t kInputBoolJoystickTouch = 1u << 8;

    // ShmControllerInputSlot::scalars indices
    constexpr uint32_t kInputScalarGrip    = 0u;
    constexpr uint32_t kInputScalarTrigger = 1u;
    constexpr uint32_t kInputScalarJoyX    = 2u;
    constexpr uint32_t kInputScalarJoyY    = 3u;

    // ShmCommand::opCode values
    constexpr uint16_t kCmdSetTrackerState     = 1u;
    constexpr uint16_t kCmdRequestVrRestart    = 2u;
    constexpr uint16_t kCmdSetInterceptEnabled = 3u;
    constexpr uint16_t kCmdRefreshDeviceMeta   = 4u;

    struct alignas(64) ShmHeader
    {
        uint32_t magic;                 // 0x33454D41
        uint32_t abiVersion;            // 1
        uint32_t driverCapabilities;    // bit0: HooksActive, bit1: InputEmulation, bit2: UnifiedVtableHook, bit3: NullHmdActive
        uint32_t hostPid;
        uint32_t driverPid;
        uint32_t reserved0;
        int64_t  hostHeartbeatUs;       // Monotonic microseconds, written by Amethyst every frame
        int64_t  driverHeartbeatUs;     // Monotonic microseconds, written by driver in RunFrame()
        uint64_t activeOverrideMask;    // Bitmask for openVRID 0..63
        uint32_t activeTrackerMask;     // Bitmask for TrackerType 0..15
        uint32_t controlPortReserved;   // 0 (reserved)
        uint32_t pad[2];                // Explicit tail padding to 64 bytes
    };

    struct alignas(8) ShmVirtualTrackerSlot
    {
        uint32_t seqLock;               // Even = stable, Odd = writer in progress (atomic release/acquire)
        uint32_t flags;                 // bit0: Connected, bit1: PoseValid, bit2..5: HasVel/Acc/AngVel/AngAcc, bit6: Standable
        float    pos[3];
        float    rot[4];                // (x, y, z, w)
        float    vel[3];
        float    acc[3];
        float    angVel[3];
        float    angAcc[3];
        uint32_t reserved0;             // Explicit padding for 8-byte alignment of timestampUs
        int64_t  timestampUs;
    };

    struct alignas(8) ShmControllerInputSlot
    {
        uint32_t seqLock;
        uint32_t boolMask;              // 9 boolean components per hand
        float    scalars[4];            // [0]=grip, [1]=trigger, [2]=joyX, [3]=joyY
        uint64_t epoch;                 // Incremented on any input change
    };

    struct alignas(8) ShmPoseOverrideSlot
    {
        uint32_t seqLock;
        uint32_t channelMask;           // PoseOverrideChannels bitmask
        uint32_t flags;                 // bit0: Enabled, bit1: ForceValid
        float    blendAlpha;            // [0.0 .. 1.0]
        float    posRawWorld[3];        // OpenVR Raw World Space
        float    rotRawWorld[4];        // (x, y, z, w)
        float    velRawWorld[3];
        int64_t  timestampUs;
    };

    struct alignas(8) ShmRawExternalDeviceSlot
    {
        uint32_t seqLock;
        uint32_t flags;                 // bit0: Present, bit1: Connected, bit2: PoseValid, bit3: IsAmethystOwned, bit4: IsNullDriver
        uint32_t deviceClass;           // vr::ETrackedDeviceClass
        int32_t  trackingResult;        // Raw pre-hook vr::ETrackingResult
        float    posRawWorld[3];        // Pre-hook pose converted via qWorldFromDriver + qDriverFromHead
        float    rotRawWorld[4];        // (x, y, z, w)
        float    velRawWorld[3];        // Pre-hook linear velocity converted via qWorldFromDriver
        float    angVelRawWorld[3];     // Pre-hook angular velocity converted via qWorldFromDriver
        uint32_t reserved0;             // Explicit 8-byte alignment padding for timestampUs
        int64_t  timestampUs;           // Monotonic us when DetourTrackedDevicePoseUpdated last fired
        char     serial[48];            // Null-terminated UTF-8 from VRProperties
    };

    struct alignas(8) ShmCommand
    {
        uint32_t requestId;
        uint16_t opCode;                // 1=SetTrackerState, 2=RequestVrRestart, 3=SetInterceptEnabled, 4=RefreshDeviceMeta
        uint16_t flags;
        uint32_t arg0;                  // role or deviceIndex
        uint32_t arg1;                  // enabled/standable bitflags
        uint8_t  payload[256];          // UTF-8 serial or restart reason
    };

    struct alignas(8) ShmResponse
    {
        uint32_t requestId;
        int32_t  statusCode;            // 0 = OK, non-zero = error code
        uint32_t result0;
        uint32_t result1;
        uint8_t  payload[128];
    };

    struct alignas(64) ShmControlRings
    {
        uint32_t cmdWriteIdx;           // Written by Host (release), read by Driver (acquire)
        uint32_t cmdReadIdx;            // Written by Driver (release), read by Host (acquire)
        uint32_t respWriteIdx;          // Written by Driver (release), read by Host (acquire)
        uint32_t respReadIdx;           // Written by Host (release), read by Driver (acquire)
        uint8_t  pad[48];
        ShmCommand  commands[kCmdRingCapacity];   // 8,704 bytes
        ShmResponse responses[kCmdRingCapacity];  // 4,608 bytes
    };

    struct alignas(64) AmethystShmRegion
    {
        ShmHeader                header;                                 // 64 bytes       (offset 0)
        ShmVirtualTrackerSlot    virtualTrackers[kMaxVirtualTrackers];   // 1,536 bytes    (offset 64)
        ShmControllerInputSlot   controllerInputs[kMaxControllerHands];  // 64 bytes       (offset 1600)
        ShmPoseOverrideSlot      poseOverrides[kMaxOpenVrDevices];       // 4,096 bytes    (offset 1664)
        ShmRawExternalDeviceSlot rawExternalDevices[kMaxOpenVrDevices];  // 8,192 bytes    (offset 5760)
        ShmControlRings          control;                                // 13,376 bytes   (offset 13952)
    };

    // Compile-time ABI size verification
    static_assert(sizeof(ShmHeader) == 64, "ShmHeader must be 64 bytes");
    static_assert(sizeof(ShmVirtualTrackerSlot) == 96, "ShmVirtualTrackerSlot must be 96 bytes");
    static_assert(sizeof(ShmControllerInputSlot) == 32, "ShmControllerInputSlot must be 32 bytes");
    static_assert(sizeof(ShmPoseOverrideSlot) == 64, "ShmPoseOverrideSlot must be 64 bytes");
    static_assert(sizeof(ShmRawExternalDeviceSlot) == 128, "ShmRawExternalDeviceSlot must be 128 bytes");
    static_assert(sizeof(ShmCommand) == 272, "ShmCommand must be 272 bytes");
    static_assert(sizeof(ShmResponse) == 144, "ShmResponse must be 144 bytes");
    static_assert(sizeof(ShmControlRings) == 13376, "ShmControlRings must be 13,376 bytes");
    static_assert(sizeof(AmethystShmRegion) == 27328, "AmethystShmRegion must be 27,328 bytes");
    static_assert(sizeof(AmethystShmRegion) <= kShmRegionBytes, "AmethystShmRegion must fit in 64 KB mapping");

    // Compile-time ABI offset verification
    static_assert(offsetof(ShmHeader, magic) == 0);
    static_assert(offsetof(ShmHeader, abiVersion) == 4);
    static_assert(offsetof(ShmHeader, driverCapabilities) == 8);
    static_assert(offsetof(ShmHeader, hostPid) == 12);
    static_assert(offsetof(ShmHeader, driverPid) == 16);
    static_assert(offsetof(ShmHeader, reserved0) == 20);
    static_assert(offsetof(ShmHeader, hostHeartbeatUs) == 24);
    static_assert(offsetof(ShmHeader, driverHeartbeatUs) == 32);
    static_assert(offsetof(ShmHeader, activeOverrideMask) == 40);
    static_assert(offsetof(ShmHeader, activeTrackerMask) == 48);
    static_assert(offsetof(ShmHeader, controlPortReserved) == 52);
    static_assert(offsetof(ShmHeader, pad) == 56);

    static_assert(offsetof(ShmVirtualTrackerSlot, seqLock) == 0);
    static_assert(offsetof(ShmVirtualTrackerSlot, flags) == 4);
    static_assert(offsetof(ShmVirtualTrackerSlot, pos) == 8);
    static_assert(offsetof(ShmVirtualTrackerSlot, rot) == 20);
    static_assert(offsetof(ShmVirtualTrackerSlot, vel) == 36);
    static_assert(offsetof(ShmVirtualTrackerSlot, acc) == 48);
    static_assert(offsetof(ShmVirtualTrackerSlot, angVel) == 60);
    static_assert(offsetof(ShmVirtualTrackerSlot, angAcc) == 72);
    static_assert(offsetof(ShmVirtualTrackerSlot, reserved0) == 84);
    static_assert(offsetof(ShmVirtualTrackerSlot, timestampUs) == 88);

    static_assert(offsetof(ShmControllerInputSlot, seqLock) == 0);
    static_assert(offsetof(ShmControllerInputSlot, boolMask) == 4);
    static_assert(offsetof(ShmControllerInputSlot, scalars) == 8);
    static_assert(offsetof(ShmControllerInputSlot, epoch) == 24);

    static_assert(offsetof(ShmPoseOverrideSlot, seqLock) == 0);
    static_assert(offsetof(ShmPoseOverrideSlot, channelMask) == 4);
    static_assert(offsetof(ShmPoseOverrideSlot, flags) == 8);
    static_assert(offsetof(ShmPoseOverrideSlot, blendAlpha) == 12);
    static_assert(offsetof(ShmPoseOverrideSlot, posRawWorld) == 16);
    static_assert(offsetof(ShmPoseOverrideSlot, rotRawWorld) == 28);
    static_assert(offsetof(ShmPoseOverrideSlot, velRawWorld) == 44);
    static_assert(offsetof(ShmPoseOverrideSlot, timestampUs) == 56);

    static_assert(offsetof(ShmRawExternalDeviceSlot, seqLock) == 0);
    static_assert(offsetof(ShmRawExternalDeviceSlot, flags) == 4);
    static_assert(offsetof(ShmRawExternalDeviceSlot, deviceClass) == 8);
    static_assert(offsetof(ShmRawExternalDeviceSlot, trackingResult) == 12);
    static_assert(offsetof(ShmRawExternalDeviceSlot, posRawWorld) == 16);
    static_assert(offsetof(ShmRawExternalDeviceSlot, rotRawWorld) == 28);
    static_assert(offsetof(ShmRawExternalDeviceSlot, velRawWorld) == 44);
    static_assert(offsetof(ShmRawExternalDeviceSlot, angVelRawWorld) == 56);
    static_assert(offsetof(ShmRawExternalDeviceSlot, reserved0) == 68);
    static_assert(offsetof(ShmRawExternalDeviceSlot, timestampUs) == 72);
    static_assert(offsetof(ShmRawExternalDeviceSlot, serial) == 80);

    static_assert(offsetof(ShmCommand, requestId) == 0);
    static_assert(offsetof(ShmCommand, opCode) == 4);
    static_assert(offsetof(ShmCommand, flags) == 6);
    static_assert(offsetof(ShmCommand, arg0) == 8);
    static_assert(offsetof(ShmCommand, arg1) == 12);
    static_assert(offsetof(ShmCommand, payload) == 16);

    static_assert(offsetof(ShmResponse, requestId) == 0);
    static_assert(offsetof(ShmResponse, statusCode) == 4);
    static_assert(offsetof(ShmResponse, result0) == 8);
    static_assert(offsetof(ShmResponse, result1) == 12);
    static_assert(offsetof(ShmResponse, payload) == 16);

    static_assert(offsetof(ShmControlRings, cmdWriteIdx) == 0);
    static_assert(offsetof(ShmControlRings, cmdReadIdx) == 4);
    static_assert(offsetof(ShmControlRings, respWriteIdx) == 8);
    static_assert(offsetof(ShmControlRings, respReadIdx) == 12);
    static_assert(offsetof(ShmControlRings, commands) == 64);
    static_assert(offsetof(ShmControlRings, responses) == 8768);

    static_assert(offsetof(AmethystShmRegion, header) == 0);
    static_assert(offsetof(AmethystShmRegion, virtualTrackers) == 64);
    static_assert(offsetof(AmethystShmRegion, controllerInputs) == 1600);
    static_assert(offsetof(AmethystShmRegion, poseOverrides) == 1664);
    static_assert(offsetof(AmethystShmRegion, rawExternalDevices) == 5760);
    static_assert(offsetof(AmethystShmRegion, control) == 13952);
}
