#pragma once

#include "BodyTracker.h"
#include "ShmProtocol.h"
#include "ShmTransport.h"

#include <array>
#include <atomic>
#include <cstdint>
#include <map>
#include <openvr_driver.h>

namespace amethyst::driver::implementation
{
    struct CachedDeviceMeta
    {
        std::atomic<uint32_t> deviceClass{0u};
        std::atomic<uint32_t> isNullDriver{0u};
        char serial[48]{};
    };

    class ServerProvider : public vr::IServerTrackedDeviceProvider
    {
    public:
        ServerProvider() = default;

        vr::EVRInitError Init(vr::IVRDriverContext* pDriverContext) override;
        void Cleanup() override;
        const char* const* GetInterfaceVersions() override;
        void RunFrame() override;
        bool ShouldBlockStandbyMode() override { return false; }
        void EnterStandby() override {}
        void LeaveStandby() override {}

        // Called from concurrent SteamVR driver threads inside vtable detour.
        // Strictly lock-free: reads/writes SHM via seqlock + atomics only.
        bool HandleDevicePoseUpdated(uint32_t openVRID, vr::DriverPose_t& pose);

    private:
        void DrainCommands();
        void RefreshDirtyDeviceMetadata();
        void UpdateCapabilitiesWord();

        amethyst::shm::DriverShmTransport shm_;
        std::map<ITrackerType, BodyTracker> tracker_vector_;

        std::atomic<uint64_t> amethystOwnedMask_{0ULL};
        std::atomic<uint64_t> seenDeviceMask_{0ULL};
        std::atomic<uint64_t> dirtyMetaMask_{0ULL};
        std::atomic<bool> loggedHmdHook_{false};
        std::atomic<bool> loggedHmdOverride_{false};
        std::atomic<bool> loggedHmdSynth_{false};

        std::array<CachedDeviceMeta, amethyst::shm::kMaxOpenVrDevices> deviceMeta_{};
        std::array<std::atomic<int64_t>, amethyst::shm::kMaxOpenVrDevices> lastExternalPoseUs_{};
        std::array<amethyst::shm::ShmVirtualTrackerSlot, amethyst::shm::kMaxVirtualTrackers> lastVirtualSlots_{};
        std::array<uint64_t, amethyst::shm::kMaxControllerHands> lastInputEpoch_{0ULL, 0ULL};

        bool hooksActive_ = false;
        bool nullHmdActive_ = false;
    };
}
