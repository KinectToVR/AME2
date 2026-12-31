#include "InterfaceHookInjector.h"
#include "Hooking.h"
#include "Logging.h"
#include "ServerProvider.h"

#include <atomic>
#include <cstring>
#include <string_view>

namespace amethyst::driver::hooking
{
    namespace
    {
        using GetGenericInterfaceFn = void*(*)(vr::IVRDriverContext*, const char*, vr::EVRInitError*);
        using TrackedDevicePoseUpdatedFn = void(*)(vr::IVRServerDriverHost*, uint32_t, const vr::DriverPose_t&, uint32_t);

        std::atomic<amethyst::driver::implementation::ServerProvider*> g_driver{nullptr};
        std::atomic<GetGenericInterfaceFn> g_origGetGenericInterface{nullptr};
        std::atomic<TrackedDevicePoseUpdatedFn> g_origPoseUpdated005{nullptr};
        std::atomic<TrackedDevicePoseUpdatedFn> g_origPoseUpdated006{nullptr};

        constexpr int kSlotGetGenericInterface = 0;
        constexpr int kSlotTrackedDevicePoseUpdated = 1;

        void DetourTrackedDevicePoseUpdated005(
            vr::IVRServerDriverHost* self,
            uint32_t unWhichDevice,
            const vr::DriverPose_t& newPose,
            uint32_t unPoseStructSize)
        {
            InFlightDetourGuard guard;

            auto pose = newPose;
            auto* driver = g_driver.load(std::memory_order_acquire);
            bool forward = true;
            if (driver != nullptr)
                forward = driver->HandleDevicePoseUpdated(unWhichDevice, pose);

            if (forward)
            {
                auto fn = g_origPoseUpdated005.load(std::memory_order_acquire);
                if (fn == nullptr)
                    fn = reinterpret_cast<TrackedDevicePoseUpdatedFn>(
                        VtableHookRegistry::FindOriginalForObject(self, kSlotTrackedDevicePoseUpdated));
                if (fn != nullptr)
                    fn(self, unWhichDevice, pose, unPoseStructSize);
            }
        }

        void DetourTrackedDevicePoseUpdated006(
            vr::IVRServerDriverHost* self,
            uint32_t unWhichDevice,
            const vr::DriverPose_t& newPose,
            uint32_t unPoseStructSize)
        {
            InFlightDetourGuard guard;

            auto pose = newPose;
            auto* driver = g_driver.load(std::memory_order_acquire);
            bool forward = true;
            if (driver != nullptr)
                forward = driver->HandleDevicePoseUpdated(unWhichDevice, pose);

            if (forward)
            {
                auto fn = g_origPoseUpdated006.load(std::memory_order_acquire);
                if (fn == nullptr)
                    fn = reinterpret_cast<TrackedDevicePoseUpdatedFn>(
                        VtableHookRegistry::FindOriginalForObject(self, kSlotTrackedDevicePoseUpdated));
                if (fn != nullptr)
                    fn(self, unWhichDevice, pose, unPoseStructSize);
            }
        }

        bool TryHookServerDriverHost(void* hostInterface, std::string_view version)
        {
            if (hostInterface == nullptr)
                return false;

            if (version == "IVRServerDriverHost_005")
            {
                void* orig = nullptr;
                if (VtableHookRegistry::Install(
                        hostInterface,
                        kSlotTrackedDevicePoseUpdated,
                        reinterpret_cast<void*>(&DetourTrackedDevicePoseUpdated005),
                        "IVRServerDriverHost_005::TrackedDevicePoseUpdated",
                        &orig))
                {
                    if (orig != nullptr)
                        g_origPoseUpdated005.store(reinterpret_cast<TrackedDevicePoseUpdatedFn>(orig), std::memory_order_release);
                    return true;
                }
            }
            else if (version == "IVRServerDriverHost_006")
            {
                void* orig = nullptr;
                if (VtableHookRegistry::Install(
                        hostInterface,
                        kSlotTrackedDevicePoseUpdated,
                        reinterpret_cast<void*>(&DetourTrackedDevicePoseUpdated006),
                        "IVRServerDriverHost_006::TrackedDevicePoseUpdated",
                        &orig))
                {
                    if (orig != nullptr)
                        g_origPoseUpdated006.store(reinterpret_cast<TrackedDevicePoseUpdatedFn>(orig), std::memory_order_release);
                    return true;
                }
            }

            return false;
        }

        void* DetourGetGenericInterface(
            vr::IVRDriverContext* self,
            const char* pchInterfaceVersion,
            vr::EVRInitError* peError)
        {
            InFlightDetourGuard guard;

            auto origFn = g_origGetGenericInterface.load(std::memory_order_acquire);
            if (origFn == nullptr)
                origFn = reinterpret_cast<GetGenericInterfaceFn>(
                    VtableHookRegistry::FindOriginalForObject(self, kSlotGetGenericInterface));
            if (origFn == nullptr)
                return nullptr;

            void* iface = origFn(self, pchInterfaceVersion, peError);
            if (iface != nullptr && pchInterfaceVersion != nullptr)
            {
                const std::string_view ver(pchInterfaceVersion);
                // Strict allowlist: only IVRServerDriverHost_005 and IVRServerDriverHost_006
                if (ver == "IVRServerDriverHost_005" || ver == "IVRServerDriverHost_006")
                    TryHookServerDriverHost(iface, ver);
            }

            return iface;
        }
    }

    bool InjectHooks(amethyst::driver::implementation::ServerProvider* driver, vr::IVRDriverContext* pDriverContext)
    {
        if (driver == nullptr || pDriverContext == nullptr)
            return false;

        g_driver.store(driver, std::memory_order_release);

        bool anyHostHooked = false;

        // Proactively hook IVRServerDriverHost_005 and _006 immediately so drivers loaded
        // BEFORE 00Amethyst are also intercepted.
        constexpr const char* kAllowlistedHostVersions[] = {
            "IVRServerDriverHost_005",
            "IVRServerDriverHost_006"
        };

        for (const char* ver : kAllowlistedHostVersions)
        {
            vr::EVRInitError err = vr::VRInitError_None;
            void* hostIface = pDriverContext->GetGenericInterface(ver, &err);
            if (hostIface != nullptr && err == vr::VRInitError_None)
            {
                if (TryHookServerDriverHost(hostIface, ver))
                    anyHostHooked = true;
            }
        }

        // Also hook IVRDriverContext::GetGenericInterface[0] to catch any distinct host
        // vtables returned to drivers loaded AFTER 00Amethyst.
        void* origGetGeneric = nullptr;
        const bool contextHooked = VtableHookRegistry::Install(
            pDriverContext,
            kSlotGetGenericInterface,
            reinterpret_cast<void*>(&DetourGetGenericInterface),
            "IVRDriverContext::GetGenericInterface",
            &origGetGeneric);

        if (contextHooked && origGetGeneric != nullptr)
            g_origGetGenericInterface.store(reinterpret_cast<GetGenericInterfaceFn>(origGetGeneric), std::memory_order_release);

        logMessage("InjectHooks: contextHooked=%d anyHostHooked=%d totalHooks=%zu",
                   contextHooked ? 1 : 0, anyHostHooked ? 1 : 0, VtableHookRegistry::InstalledCount());

        return anyHostHooked || contextHooked;
    }

    void DisableHooks()
    {
        g_driver.store(nullptr, std::memory_order_release);
        VtableHookRegistry::RestoreAllAndDrain();
        g_origGetGenericInterface.store(nullptr, std::memory_order_release);
        g_origPoseUpdated005.store(nullptr, std::memory_order_release);
        g_origPoseUpdated006.store(nullptr, std::memory_order_release);
    }
}
