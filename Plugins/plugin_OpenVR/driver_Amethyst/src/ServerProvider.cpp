#include "ServerProvider.h"
#include "InterfaceHookInjector.h"
#include "Logging.h"

#include <algorithm>
#include <cctype>
#include <cmath>
#include <cstring>
#include <format>
#include <ranges>
#include <string>

#if defined(_MSC_VER)
    #define DRIVER_EXPORT __declspec(dllexport)
#elif defined(__GNUC__)
    #define DRIVER_EXPORT __attribute__((visibility("default")))
#else
    #define DRIVER_EXPORT
#endif

extern "C" DRIVER_EXPORT void* HmdDriverFactory(const char* pInterfaceName, int* pReturnCode);

namespace amethyst::driver::implementation
{
    namespace
    {
        struct Vec3d
        {
            double x = 0.0, y = 0.0, z = 0.0;
        };

        struct Quatd
        {
            double x = 0.0, y = 0.0, z = 0.0, w = 1.0;
        };

        inline Quatd NormalizeQuat(const Quatd& q) noexcept
        {
            const double lenSq = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
            if (lenSq <= 1e-18)
                return {0.0, 0.0, 0.0, 1.0};
            const double inv = 1.0 / std::sqrt(lenSq);
            return {q.x * inv, q.y * inv, q.z * inv, q.w * inv};
        }

        inline Quatd ConjQuat(const Quatd& q) noexcept
        {
            return {-q.x, -q.y, -q.z, q.w};
        }

        inline Quatd MulQuat(const Quatd& a, const Quatd& b) noexcept
        {
            return {
                a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y,
                a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
                a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w,
                a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z
            };
        }

        inline Vec3d RotateVec(const Quatd& q, const Vec3d& v) noexcept
        {
            // q * (v, 0) * conj(q)
            const double tx = 2.0 * (q.y * v.z - q.z * v.y);
            const double ty = 2.0 * (q.z * v.x - q.x * v.z);
            const double tz = 2.0 * (q.x * v.y - q.y * v.x);
            return {
                v.x + q.w * tx + (q.y * tz - q.z * ty),
                v.y + q.w * ty + (q.z * tx - q.x * tz),
                v.z + q.w * tz + (q.x * ty - q.y * tx)
            };
        }

        inline Vec3d AddVec(const Vec3d& a, const Vec3d& b) noexcept
        {
            return {a.x + b.x, a.y + b.y, a.z + b.z};
        }

        inline Vec3d SubVec(const Vec3d& a, const Vec3d& b) noexcept
        {
            return {a.x - b.x, a.y - b.y, a.z - b.z};
        }

        inline Vec3d LerpVec(const Vec3d& a, const Vec3d& b, double t) noexcept
        {
            return {
                a.x + (b.x - a.x) * t,
                a.y + (b.y - a.y) * t,
                a.z + (b.z - a.z) * t
            };
        }

        inline Quatd SlerpQuat(const Quatd& qa, const Quatd& qbIn, double t) noexcept
        {
            Quatd a = NormalizeQuat(qa);
            Quatd b = NormalizeQuat(qbIn);

            double dot = a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w;
            if (dot < 0.0)
            {
                dot = -dot;
                b = {-b.x, -b.y, -b.z, -b.w};
            }

            if (dot > 0.9995)
            {
                return NormalizeQuat({
                    a.x + (b.x - a.x) * t,
                    a.y + (b.y - a.y) * t,
                    a.z + (b.z - a.z) * t,
                    a.w + (b.w - a.w) * t
                });
            }

            dot = std::clamp(dot, -1.0, 1.0);
            const double theta = std::acos(dot);
            const double sinTheta = std::sin(theta);
            const double s0 = std::sin((1.0 - t) * theta) / sinTheta;
            const double s1 = std::sin(t * theta) / sinTheta;

            return NormalizeQuat({
                a.x * s0 + b.x * s1,
                a.y * s0 + b.y * s1,
                a.z * s0 + b.z * s1,
                a.w * s0 + b.w * s1
            });
        }

        inline bool EqualsIgnoreCase(const std::string& a, const char* b)
        {
            const std::size_t len = std::strlen(b);
            if (a.size() != len)
                return false;
            for (std::size_t i = 0; i < len; ++i)
            {
                if (std::tolower(static_cast<unsigned char>(a[i])) !=
                    std::tolower(static_cast<unsigned char>(b[i])))
                    return false;
            }
            return true;
        }

        thread_local bool g_inSyntheticPosePush = false;
    }

    vr::EVRInitError ServerProvider::Init(vr::IVRDriverContext* pDriverContext)
    {
        VR_INIT_SERVER_DRIVER_CONTEXT(pDriverContext);

        logMessage("Initializing the OpenVR driver...");

        if (!shm_.Open(reinterpret_cast<const void*>(&HmdDriverFactory)))
        {
            logMessage("Failed to initialize shared memory transport!");
            return vr::VRInitError_Driver_Failed;
        }

        // Prepare virtual BodyTracker instances (spawned lazily on RunFrame via SetTrackerState command)
        for (uint32_t role = 0; role <= static_cast<uint32_t>(Tracker_RightHand); ++role)
        {
            if (role == Tracker_Head)
                continue;

            const auto trackerRole = static_cast<ITrackerType>(role);
            tracker_vector_.emplace(
                trackerRole,
                BodyTracker(ITrackerType_Role_Serial.at(trackerRole), trackerRole, &amethystOwnedMask_));
        }

        // Check escape-hatch setting: "driver_00Amethyst": { "enableHooks": false } (default true)
        bool enableHooks = true;
        if (vr::VRSettings() != nullptr)
        {
            vr::EVRSettingsError settingsErr = vr::VRSettingsError_None;
            const bool cfgValue = vr::VRSettings()->GetBool("driver_00Amethyst", "enableHooks", &settingsErr);
            if (settingsErr == vr::VRSettingsError_None)
                enableHooks = cfgValue;
        }

        if (enableHooks)
        {
            logMessage("Installing vtable hooks...");
            hooksActive_ = hooking::InjectHooks(this, pDriverContext);
            if (!hooksActive_)
                logMessage("Hooks did not attach; continuing in virtual-tracker-only mode.");
        }
        else
        {
            logMessage("Hooks disabled by steamvr.vrsettings (driver_00Amethyst.enableHooks=false).");
            hooksActive_ = false;
        }

        // Mark HMD slot (0) dirty so RunFrame inspects Null driver status immediately
        dirtyMetaMask_.fetch_or(1ULL, std::memory_order_acq_rel);
        UpdateCapabilitiesWord();

        return vr::VRInitError_None;
    }

    void ServerProvider::Cleanup()
    {
        logMessage("Shutting down driver and restoring vtable hooks...");
        hooking::DisableHooks();
        hooksActive_ = false;
        shm_.Close();
    }

    const char* const* ServerProvider::GetInterfaceVersions()
    {
        return vr::k_InterfaceVersions;
    }

    void ServerProvider::UpdateCapabilitiesWord()
    {
        uint32_t caps = amethyst::shm::kCapInputEmulation;
        if (hooksActive_)
            caps |= amethyst::shm::kCapHooksActive | amethyst::shm::kCapUnifiedVtableHook;
        if (nullHmdActive_)
            caps |= amethyst::shm::kCapNullHmdActive;
        shm_.SetDriverCapabilities(caps);
    }

    void ServerProvider::RefreshDirtyDeviceMetadata()
    {
        const uint64_t dirty = dirtyMetaMask_.exchange(0ULL, std::memory_order_acq_rel);
        if (dirty == 0ULL || vr::VRProperties() == nullptr)
            return;

        auto* region = shm_.Region();
        for (uint32_t idx = 0; idx < amethyst::shm::kMaxOpenVrDevices; ++idx)
        {
            if ((dirty & (1ULL << idx)) == 0ULL)
                continue;

            const auto props = vr::VRProperties()->TrackedDeviceToPropertyContainer(idx);
            if (props == vr::k_ulInvalidPropertyContainer)
                continue;

            vr::ETrackedPropertyError err = vr::TrackedProp_Success;
            const int32_t devClass = vr::VRProperties()->GetInt32Property(props, vr::Prop_DeviceClass_Int32, &err);
            if (err == vr::TrackedProp_Success)
                deviceMeta_[idx].deviceClass.store(static_cast<uint32_t>(devClass), std::memory_order_release);

            err = vr::TrackedProp_Success;
            const std::string serial = vr::VRProperties()->GetStringProperty(props, vr::Prop_SerialNumber_String, &err);
            if (err == vr::TrackedProp_Success && !serial.empty())
            {
                std::memset(deviceMeta_[idx].serial, 0, sizeof(deviceMeta_[idx].serial));
                const std::size_t copyLen = (std::min)(serial.size(), sizeof(deviceMeta_[idx].serial) - 1);
                std::memcpy(deviceMeta_[idx].serial, serial.data(), copyLen);
            }

            err = vr::TrackedProp_Success;
            const std::string trackingSys = vr::VRProperties()->GetStringProperty(
                props, vr::Prop_TrackingSystemName_String, &err);
            const bool isNullTrackingSys = (err == vr::TrackedProp_Success) && EqualsIgnoreCase(trackingSys, "null");

            err = vr::TrackedProp_Success;
            const std::string manufacturer = vr::VRProperties()->GetStringProperty(
                props, vr::Prop_ManufacturerName_String, &err);
            const bool isNullMfg = (err == vr::TrackedProp_Success) && EqualsIgnoreCase(manufacturer, "null");

            const bool isNull = isNullTrackingSys || isNullMfg;
            deviceMeta_[idx].isNullDriver.store(isNull ? 1u : 0u, std::memory_order_release);

            if (idx == 0u)
            {
                nullHmdActive_ = isNull;
                UpdateCapabilitiesWord();
            }

            // Also push metadata directly to SHM slot even if no pose arrived yet (e.g., static null HMD)
            if (region != nullptr)
            {
                amethyst::shm::ShmRawExternalDeviceSlot slot{};
                amethyst::shm::SeqlockRead(region->rawExternalDevices[idx], slot);
                slot.deviceClass = deviceMeta_[idx].deviceClass.load(std::memory_order_acquire);
                if (isNull)
                    slot.flags |= amethyst::shm::kRawFlagIsNullDriver;
                else
                    slot.flags &= ~amethyst::shm::kRawFlagIsNullDriver;
                std::memcpy(slot.serial, deviceMeta_[idx].serial, sizeof(slot.serial));
                amethyst::shm::SeqlockWrite(region->rawExternalDevices[idx], slot);
            }
        }
    }

    void ServerProvider::DrainCommands()
    {
        amethyst::shm::ShmCommand cmd{};
        while (shm_.TryPopCommand(cmd))
        {
            amethyst::shm::ShmResponse resp{};
            resp.requestId = cmd.requestId;
            resp.statusCode = 0;

            switch (cmd.opCode)
            {
            case amethyst::shm::kCmdSetTrackerState:
            {
                const auto role = static_cast<ITrackerType>(cmd.arg0);
                const bool connected = (cmd.arg1 & 1u) != 0u;

                if (auto it = tracker_vector_.find(role); it != tracker_vector_.end())
                {
                    if (!it->second.is_added())
                        it->second.spawn(); // Guaranteed on SteamVR RunFrame() main thread!
                    it->second.set_state(connected);
                    resp.result0 = it->second.get_index();
                }
                else
                {
                    resp.statusCode = -2;
                }
                break;
            }
            case amethyst::shm::kCmdRequestVrRestart:
            {
                char reason[sizeof(cmd.payload) + 1]{};
                std::memcpy(reason, cmd.payload, sizeof(cmd.payload));
                reason[sizeof(cmd.payload)] = '\0';
                vr::VRServerDriverHost()->RequestRestart(
                    reason[0] != '\0' ? reason : "Amethyst requested SteamVR restart.",
                    "vrstartup.exe", "", "");
                break;
            }
            case amethyst::shm::kCmdSetInterceptEnabled:
            {
                const uint32_t deviceIndex = cmd.arg0;
                const bool enabled = (cmd.arg1 & 1u) != 0u;
                if (deviceIndex < amethyst::shm::kMaxOpenVrDevices)
                {
                    shm_.SetOverrideMaskBit(deviceIndex, enabled);
                }
                else
                {
                    resp.statusCode = -3;
                }
                break;
            }
            case amethyst::shm::kCmdRefreshDeviceMeta:
            {
                const uint64_t seen = seenDeviceMask_.load(std::memory_order_acquire);
                dirtyMetaMask_.fetch_or(seen | 1ULL, std::memory_order_acq_rel);
                break;
            }
            default:
                resp.statusCode = -1;
                break;
            }

            shm_.TryPushResponse(resp);
        }
    }

    void ServerProvider::RunFrame()
    {
        if (!shm_.IsMapped())
            return;

        const int64_t nowUs = amethyst::shm::GetMonotonicTimeUs();
        shm_.UpdateDriverHeartbeat(nowUs);

        // 1. Drain SPSC command ring on SteamVR's main thread
        DrainCommands();

        // 2. Lazily refresh metadata (serial, class, IsNullDriver) for newly seen devices
        RefreshDirtyDeviceMetadata();

        // 3. Read virtual trackers via lock-free seqlock + 250 ms heartbeat fail-safe
        const bool hostAlive = shm_.IsHostAlive(nowUs);
        auto* region = shm_.Region();

        for (auto& [role, tracker] : tracker_vector_)
        {
            const auto slotIdx = static_cast<uint32_t>(role);
            if (slotIdx < amethyst::shm::kMaxVirtualTrackers)
            {
                amethyst::shm::ShmVirtualTrackerSlot slot{};
                if (amethyst::shm::SeqlockRead(region->virtualTrackers[slotIdx], slot))
                    lastVirtualSlots_[slotIdx] = slot;

                tracker.apply_shm_slot(lastVirtualSlots_[slotIdx], hostAlive);
            }
            tracker.update();
        }

        // 4. Read emulated controller inputs (Left = 0, Right = 1)
        if (hostAlive)
        {
            constexpr ITrackerType kHandRoles[2] = {Tracker_LeftHand, Tracker_RightHand};
            for (uint32_t hand = 0; hand < amethyst::shm::kMaxControllerHands; ++hand)
            {
                amethyst::shm::ShmControllerInputSlot inputSlot{};
                if (amethyst::shm::SeqlockRead(region->controllerInputs[hand], inputSlot))
                {
                    if (inputSlot.epoch != lastInputEpoch_[hand])
                    {
                        lastInputEpoch_[hand] = inputSlot.epoch;
                        if (auto it = tracker_vector_.find(kHandRoles[hand]); it != tracker_vector_.end())
                            it->second.apply_controller_input(inputSlot);
                    }
                }
            }
        }

        // 5. Push synthetic poses for overridden devices whose underlying driver is silent
        //    (e.g., SteamVR's built-in null HMD driver, which does not call TrackedDevicePoseUpdated each frame).
        if (hostAlive)
        {
            const uint64_t ovMask = shm_.ReadActiveOverrideMask();
            auto* host = ovMask != 0ULL ? vr::VRServerDriverHost() : nullptr;
            if (host != nullptr)
            {
                const uint64_t ownedMask = amethystOwnedMask_.load(std::memory_order_acquire);
                for (uint32_t devIdx = 0; devIdx < amethyst::shm::kMaxOpenVrDevices; ++devIdx)
                {
                    const uint64_t devBit = 1ULL << devIdx;
                    if ((ovMask & devBit) == 0ULL || (ownedMask & devBit) != 0ULL)
                        continue;

                    // Active 90Hz+ drivers push poses every ~11 ms and are overridden inline in HandleDevicePoseUpdated.
                    // Only synthesize if the underlying driver hasn't pushed a pose in > 25 ms.
                    const int64_t lastExtUs = lastExternalPoseUs_[devIdx].load(std::memory_order_acquire);
                    if (lastExtUs > 0 && (nowUs - lastExtUs) < 25000)
                        continue;

                    amethyst::shm::ShmPoseOverrideSlot ov{};
                    if (!amethyst::shm::SeqlockRead(region->poseOverrides[devIdx], ov))
                        continue;
                    if ((ov.flags & amethyst::shm::kOvFlagEnabled) == 0u || ov.blendAlpha <= 0.0f)
                        continue;

                    vr::DriverPose_t synthPose{};
                    synthPose.poseTimeOffset = 0.0;
                    synthPose.qWorldFromDriverRotation = {1.0, 0.0, 0.0, 0.0};
                    synthPose.qDriverFromHeadRotation = {1.0, 0.0, 0.0, 0.0};
                    synthPose.qRotation = {1.0, 0.0, 0.0, 0.0};
                    synthPose.deviceIsConnected = true;
                    synthPose.poseIsValid = (ov.flags & amethyst::shm::kOvFlagForceValid) != 0u;
                    synthPose.result = synthPose.poseIsValid
                        ? vr::TrackingResult_Running_OK
                        : vr::TrackingResult_Running_OutOfRange;

                    if ((ov.channelMask & amethyst::shm::kOverridePosition) != 0u)
                    {
                        synthPose.vecPosition[0] = ov.posRawWorld[0];
                        synthPose.vecPosition[1] = ov.posRawWorld[1];
                        synthPose.vecPosition[2] = ov.posRawWorld[2];
                    }

                    if ((ov.channelMask & amethyst::shm::kOverrideOrientation) != 0u)
                    {
                        const Quatd q = NormalizeQuat({
                            ov.rotRawWorld[0], ov.rotRawWorld[1], ov.rotRawWorld[2], ov.rotRawWorld[3]
                        });
                        synthPose.qRotation = {q.w, q.x, q.y, q.z};
                    }

                    if ((ov.channelMask & amethyst::shm::kOverrideVelocity) != 0u)
                    {
                        synthPose.vecVelocity[0] = ov.velRawWorld[0];
                        synthPose.vecVelocity[1] = ov.velRawWorld[1];
                        synthPose.vecVelocity[2] = ov.velRawWorld[2];
                    }

                    g_inSyntheticPosePush = true;
                    host->TrackedDevicePoseUpdated(devIdx, synthPose, sizeof(synthPose));
                    g_inSyntheticPosePush = false;

                    if (devIdx == 0u && !loggedHmdSynth_.exchange(true, std::memory_order_acq_rel))
                    {
                        logMessage("HMD synthetic pose push active (pos=%.3f,%.3f,%.3f ch=0x%X flags=0x%X alpha=%.2f lastExtUs=%lld)",
                                   synthPose.vecPosition[0], synthPose.vecPosition[1], synthPose.vecPosition[2],
                                   ov.channelMask, ov.flags, ov.blendAlpha, static_cast<long long>(lastExtUs));
                    }
                }
            }
        }
    }

    bool ServerProvider::HandleDevicePoseUpdated(uint32_t openVRID, vr::DriverPose_t& pose)
    {
        if (g_inSyntheticPosePush || openVRID >= amethyst::shm::kMaxOpenVrDevices || !shm_.IsMapped())
            return true;

        auto* region = shm_.Region();
        const int64_t nowUs = amethyst::shm::GetMonotonicTimeUs();
        const uint64_t devBit = 1ULL << openVRID;

        // Check if this device belongs to 00Amethyst's own BodyTracker
        if ((amethystOwnedMask_.load(std::memory_order_acquire) & devBit) != 0ULL)
        {
            amethyst::shm::ShmRawExternalDeviceSlot ownedSlot{};
            ownedSlot.flags = amethyst::shm::kRawFlagPresent |
                              amethyst::shm::kRawFlagIsAmethystOwned |
                              (pose.deviceIsConnected ? amethyst::shm::kRawFlagConnected : 0u) |
                              (pose.poseIsValid ? amethyst::shm::kRawFlagPoseValid : 0u);
            ownedSlot.trackingResult = static_cast<int32_t>(pose.result);
            ownedSlot.timestampUs = nowUs;
            amethyst::shm::SeqlockWrite(region->rawExternalDevices[openVRID], ownedSlot);
            return true;
        }

        lastExternalPoseUs_[openVRID].store(nowUs, std::memory_order_release);

        if (openVRID == 0u && !loggedHmdHook_.exchange(true, std::memory_order_acq_rel))
        {
            logMessage("HMD HandleDevicePoseUpdated hook hit (valid=%d conn=%d pos=%.3f,%.3f,%.3f)",
                       pose.poseIsValid ? 1 : 0, pose.deviceIsConnected ? 1 : 0,
                       pose.vecPosition[0], pose.vecPosition[1], pose.vecPosition[2]);
        }

        // Trigger lazy metadata lookup on RunFrame() the first time we see this device index
        if ((seenDeviceMask_.fetch_or(devBit, std::memory_order_acq_rel) & devBit) == 0ULL)
            dirtyMetaMask_.fetch_or(devBit, std::memory_order_acq_rel);

        // Pre-hook transform: Driver Space -> OpenVR Raw World Space
        const Quatd qWFD = NormalizeQuat({
            pose.qWorldFromDriverRotation.x,
            pose.qWorldFromDriverRotation.y,
            pose.qWorldFromDriverRotation.z,
            pose.qWorldFromDriverRotation.w
        });
        const Vec3d tWFD = {
            pose.vecWorldFromDriverTranslation[0],
            pose.vecWorldFromDriverTranslation[1],
            pose.vecWorldFromDriverTranslation[2]
        };
        const Quatd qDFH = NormalizeQuat({
            pose.qDriverFromHeadRotation.x,
            pose.qDriverFromHeadRotation.y,
            pose.qDriverFromHeadRotation.z,
            pose.qDriverFromHeadRotation.w
        });
        const Vec3d tDFH = {
            pose.vecDriverFromHeadTranslation[0],
            pose.vecDriverFromHeadTranslation[1],
            pose.vecDriverFromHeadTranslation[2]
        };
        const Quatd qDrv = NormalizeQuat({
            pose.qRotation.x,
            pose.qRotation.y,
            pose.qRotation.z,
            pose.qRotation.w
        });
        const Vec3d pDrv = {
            pose.vecPosition[0],
            pose.vecPosition[1],
            pose.vecPosition[2]
        };
        const Vec3d vDrv = {
            pose.vecVelocity[0],
            pose.vecVelocity[1],
            pose.vecVelocity[2]
        };
        const Vec3d wDrv = {
            pose.vecAngularVelocity[0],
            pose.vecAngularVelocity[1],
            pose.vecAngularVelocity[2]
        };

        // p_rawWorld = Rotate(qWFD, pDrv + Rotate(qDrv, tDFH)) + tWFD
        const Vec3d pRawWorld = AddVec(RotateVec(qWFD, AddVec(pDrv, RotateVec(qDrv, tDFH))), tWFD);
        // q_rawWorld = Normalize(qWFD * qDrv * qDFH)
        const Quatd qRawWorld = NormalizeQuat(MulQuat(MulQuat(qWFD, qDrv), qDFH));
        // v_rawWorld = Rotate(qWFD, vDrv)
        const Vec3d vRawWorld = RotateVec(qWFD, vDrv);
        // w_rawWorld = Rotate(qWFD, wDrv)
        const Vec3d wRawWorld = RotateVec(qWFD, wDrv);

        // Publish pre-hook raw pose + status to SHM BEFORE checking overrides
        amethyst::shm::ShmRawExternalDeviceSlot rawSlot{};
        rawSlot.flags = amethyst::shm::kRawFlagPresent |
                        (pose.deviceIsConnected ? amethyst::shm::kRawFlagConnected : 0u) |
                        (pose.poseIsValid ? amethyst::shm::kRawFlagPoseValid : 0u) |
                        (deviceMeta_[openVRID].isNullDriver.load(std::memory_order_acquire) != 0u
                             ? amethyst::shm::kRawFlagIsNullDriver
                             : 0u);
        rawSlot.deviceClass = deviceMeta_[openVRID].deviceClass.load(std::memory_order_acquire);
        rawSlot.trackingResult = static_cast<int32_t>(pose.result);
        rawSlot.posRawWorld[0] = static_cast<float>(pRawWorld.x);
        rawSlot.posRawWorld[1] = static_cast<float>(pRawWorld.y);
        rawSlot.posRawWorld[2] = static_cast<float>(pRawWorld.z);
        rawSlot.rotRawWorld[0] = static_cast<float>(qRawWorld.x);
        rawSlot.rotRawWorld[1] = static_cast<float>(qRawWorld.y);
        rawSlot.rotRawWorld[2] = static_cast<float>(qRawWorld.z);
        rawSlot.rotRawWorld[3] = static_cast<float>(qRawWorld.w);
        rawSlot.velRawWorld[0] = static_cast<float>(vRawWorld.x);
        rawSlot.velRawWorld[1] = static_cast<float>(vRawWorld.y);
        rawSlot.velRawWorld[2] = static_cast<float>(vRawWorld.z);
        rawSlot.angVelRawWorld[0] = static_cast<float>(wRawWorld.x);
        rawSlot.angVelRawWorld[1] = static_cast<float>(wRawWorld.y);
        rawSlot.angVelRawWorld[2] = static_cast<float>(wRawWorld.z);
        rawSlot.timestampUs = nowUs;
        std::memcpy(rawSlot.serial, deviceMeta_[openVRID].serial, sizeof(rawSlot.serial));
        amethyst::shm::SeqlockWrite(region->rawExternalDevices[openVRID], rawSlot);

        // Post-hook override injection (only if enabled, mask bit set, and host heartbeat alive <= 250 ms)
        if ((shm_.ReadActiveOverrideMask() & devBit) == 0ULL || !shm_.IsHostAlive(nowUs))
            return true;

        amethyst::shm::ShmPoseOverrideSlot ov{};
        if (!amethyst::shm::SeqlockRead(region->poseOverrides[openVRID], ov))
            return true;

        if ((ov.flags & amethyst::shm::kOvFlagEnabled) == 0u || ov.blendAlpha <= 0.0f)
            return true;

        const double alpha = std::clamp(static_cast<double>(ov.blendAlpha), 0.0, 1.0);
        const Quatd qWFDInv = ConjQuat(qWFD);
        const Quatd qDFHInv = ConjQuat(qDFH);

        const Quatd ovRot = NormalizeQuat({
            ov.rotRawWorld[0], ov.rotRawWorld[1], ov.rotRawWorld[2], ov.rotRawWorld[3]
        });
        const Vec3d ovPos = {ov.posRawWorld[0], ov.posRawWorld[1], ov.posRawWorld[2]};
        const Vec3d ovVel = {ov.velRawWorld[0], ov.velRawWorld[1], ov.velRawWorld[2]};

        const Quatd qDrvTarget = NormalizeQuat(MulQuat(MulQuat(qWFDInv, ovRot), qDFHInv));
        const Quatd qForDfh = (ov.channelMask & amethyst::shm::kOverrideOrientation) != 0u
            ? SlerpQuat(qDrv, qDrvTarget, alpha)
            : qDrv;

        if ((ov.channelMask & amethyst::shm::kOverrideOrientation) != 0u)
        {
            pose.qRotation.x = qForDfh.x;
            pose.qRotation.y = qForDfh.y;
            pose.qRotation.z = qForDfh.z;
            pose.qRotation.w = qForDfh.w;
        }

        if ((ov.channelMask & amethyst::shm::kOverridePosition) != 0u)
        {
            const Vec3d pDrvTarget = SubVec(RotateVec(qWFDInv, SubVec(ovPos, tWFD)), RotateVec(qForDfh, tDFH));
            const Vec3d pBlended = LerpVec(pDrv, pDrvTarget, alpha);
            pose.vecPosition[0] = pBlended.x;
            pose.vecPosition[1] = pBlended.y;
            pose.vecPosition[2] = pBlended.z;
        }

        if ((ov.channelMask & amethyst::shm::kOverrideVelocity) != 0u)
        {
            const Vec3d vDrvTarget = RotateVec(qWFDInv, ovVel);
            const Vec3d vBlended = LerpVec(vDrv, vDrvTarget, alpha);
            pose.vecVelocity[0] = vBlended.x;
            pose.vecVelocity[1] = vBlended.y;
            pose.vecVelocity[2] = vBlended.z;
        }

        if ((ov.channelMask & amethyst::shm::kOverrideValidity) != 0u &&
            (ov.flags & amethyst::shm::kOvFlagForceValid) != 0u)
        {
            pose.poseIsValid = true;
            pose.deviceIsConnected = true;
            pose.result = vr::TrackingResult_Running_OK;
        }

        if (openVRID == 0u && !loggedHmdOverride_.exchange(true, std::memory_order_acq_rel))
        {
            logMessage("HMD inline override applied (pos=%.3f,%.3f,%.3f ch=0x%X alpha=%.2f)",
                       pose.vecPosition[0], pose.vecPosition[1], pose.vecPosition[2],
                       ov.channelMask, ov.blendAlpha);
        }

        return true;
    }

    class DriverWatchdog : public vr::IVRWatchdogProvider
    {
    public:
        DriverWatchdog() = default;
        virtual ~DriverWatchdog() = default;

        vr::EVRInitError Init(vr::IVRDriverContext* pDriverContext) override
        {
            VR_INIT_WATCHDOG_DRIVER_CONTEXT(pDriverContext);
            return vr::VRInitError_None;
        }

        void Cleanup() override {}
    };
}

extern "C" DRIVER_EXPORT void* HmdDriverFactory(const char* pInterfaceName, int* pReturnCode)
{
    static amethyst::driver::implementation::ServerProvider k2_server_provider;
    static amethyst::driver::implementation::DriverWatchdog k2_watchdog_driver;

    if (pInterfaceName != nullptr && 0 == std::strcmp(vr::IServerTrackedDeviceProvider_Version, pInterfaceName))
        return &k2_server_provider;

    if (pInterfaceName != nullptr && 0 == std::strcmp(vr::IVRWatchdogProvider_Version, pInterfaceName))
        return &k2_watchdog_driver;

    if (pReturnCode != nullptr)
        *pReturnCode = vr::VRInitError_Init_InterfaceNotFound;

    return nullptr;
}
