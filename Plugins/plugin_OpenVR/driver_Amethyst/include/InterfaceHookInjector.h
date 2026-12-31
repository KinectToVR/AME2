#pragma once

#include <openvr_driver.h>

namespace amethyst::driver::implementation
{
    class ServerProvider;
}

namespace amethyst::driver::hooking
{
    // Installs unified pure vtable hooks on IVRDriverContext[0] and proactively
    // hooks IVRServerDriverHost_005[1] / IVRServerDriverHost_006[1].
    // Returns true if hooking succeeded and at least one host/context hook is active.
    bool InjectHooks(amethyst::driver::implementation::ServerProvider* driver, vr::IVRDriverContext* pDriverContext);

    // Restores all patched vtable slots and drains in-flight detour calls.
    void DisableHooks();
}
