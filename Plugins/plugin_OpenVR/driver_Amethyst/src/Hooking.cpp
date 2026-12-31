#include "Hooking.h"
#include "Logging.h"

#include <chrono>
#include <cstring>
#include <thread>
#include <vector>

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <Windows.h>
#else
#include <cerrno>
#include <fstream>
#include <sstream>
#include <sys/mman.h>
#include <unistd.h>
#endif

namespace amethyst::driver::hooking
{
    std::atomic<uint32_t> g_inFlightDetourCalls{0u};
    std::mutex VtableHookRegistry::mutex_;
    std::unordered_map<VtableSlotKey, InstalledVtableHook, VtableSlotKeyHash> VtableHookRegistry::hooks_;

#ifdef _WIN32
    // Isolated C-style SEH helper (MSVC prohibits __try in functions with C++ unwind objects).
    static bool Win32PatchVtableSlotSeh(void** slotAddr, void* newFunc, void** outOldFunc) noexcept
    {
        __try
        {
            if (slotAddr == nullptr || newFunc == nullptr)
                return false;

            DWORD oldProtect = 0;
            if (!::VirtualProtect(slotAddr, sizeof(void*), PAGE_READWRITE, &oldProtect))
                return false;

            void* prev = ::InterlockedExchangePointer(slotAddr, newFunc);

            DWORD unused = 0;
            ::VirtualProtect(slotAddr, sizeof(void*), oldProtect, &unused);

            if (outOldFunc != nullptr)
                *outOldFunc = prev;
            return true;
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            return false;
        }
    }

    static bool Win32ReadVtablePointerSeh(void* object, void*** outVtable) noexcept
    {
        __try
        {
            if (object == nullptr || outVtable == nullptr)
                return false;
            void** vtable = *reinterpret_cast<void***>(object);
            if (vtable == nullptr)
                return false;
            *outVtable = vtable;
            return true;
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            return false;
        }
    }
#else
    static bool LinuxQueryPageProtection(uintptr_t addr, int& outProt)
    {
        std::ifstream maps("/proc/self/maps");
        if (!maps.is_open())
            return false;

        std::string line;
        while (std::getline(maps, line))
        {
            // Format: start-end perms offset dev inode pathname
            const auto dashPos = line.find('-');
            const auto spacePos = line.find(' ');
            if (dashPos == std::string::npos || spacePos == std::string::npos)
                continue;

            const uintptr_t start = std::stoull(line.substr(0, dashPos), nullptr, 16);
            const uintptr_t end = std::stoull(line.substr(dashPos + 1, spacePos - dashPos - 1), nullptr, 16);
            if (addr >= start && addr < end)
            {
                const std::string perms = line.substr(spacePos + 1, 4);
                int prot = 0;
                if (perms.size() >= 3)
                {
                    if (perms[0] == 'r') prot |= PROT_READ;
                    if (perms[1] == 'w') prot |= PROT_WRITE;
                    if (perms[2] == 'x') prot |= PROT_EXEC;
                }
                outProt = prot;
                return true;
            }
        }
        return false;
    }

    static bool LinuxPatchVtableSlot(void** slotAddr, void* newFunc, void** outOldFunc)
    {
        if (slotAddr == nullptr || newFunc == nullptr)
            return false;

        const long pageSize = ::sysconf(_SC_PAGESIZE);
        if (pageSize <= 0)
            return false;

        const auto addr = reinterpret_cast<uintptr_t>(slotAddr);
        const auto endAddr = addr + sizeof(void*);
        const uintptr_t pageStart = addr & ~(static_cast<uintptr_t>(pageSize) - 1u);
        const uintptr_t pageEnd = (endAddr + static_cast<uintptr_t>(pageSize) - 1u) & ~(static_cast<uintptr_t>(pageSize) - 1u);
        const size_t pageLen = static_cast<size_t>(pageEnd - pageStart);

        int origProt = PROT_READ;
        LinuxQueryPageProtection(addr, origProt);

        if (::mprotect(reinterpret_cast<void*>(pageStart), pageLen, PROT_READ | PROT_WRITE) != 0)
        {
            logMessage("VtableHook: mprotect(RW) failed (errno=%d)", errno);
            return false;
        }

        void* prev = __atomic_exchange_n(slotAddr, newFunc, __ATOMIC_ACQ_REL);

        ::mprotect(reinterpret_cast<void*>(pageStart), pageLen, origProt);

        if (outOldFunc != nullptr)
            *outOldFunc = prev;
        return true;
    }
#endif

    bool VtableHookRegistry::PatchVtableSlot(void** vtable, int slot, void* newFunc, void** outOldFunc)
    {
        if (vtable == nullptr || slot < 0 || newFunc == nullptr)
            return false;

        void** slotAddr = &vtable[slot];
#ifdef _WIN32
        return Win32PatchVtableSlotSeh(slotAddr, newFunc, outOldFunc);
#else
        return LinuxPatchVtableSlot(slotAddr, newFunc, outOldFunc);
#endif
    }

    bool VtableHookRegistry::Install(void* object, int slot, void* detourFunc, const char* label, void** outOriginal)
    {
        if (object == nullptr || slot < 0 || detourFunc == nullptr)
            return false;

        void** vtable = nullptr;
#ifdef _WIN32
        if (!Win32ReadVtablePointerSeh(object, &vtable))
        {
            logMessage("VtableHook: failed reading vtable pointer for %s", label ? label : "unknown");
            return false;
        }
#else
        vtable = *reinterpret_cast<void***>(object);
        if (vtable == nullptr)
            return false;
#endif

        std::lock_guard<std::mutex> lock(mutex_);
        const VtableSlotKey key{vtable, slot};

        if (const auto it = hooks_.find(key); it != hooks_.end())
        {
            if (outOriginal != nullptr)
                *outOriginal = it->second.originalFunc;
            return true;
        }

        void* original = nullptr;
        if (!PatchVtableSlot(vtable, slot, detourFunc, &original))
        {
            logMessage("VtableHook: failed to patch vtable=%p slot=%d (%s)",
                       static_cast<void*>(vtable), slot, label ? label : "unknown");
            return false;
        }

        if (original == detourFunc)
        {
            // Already patched by us (defensive guard)
            return false;
        }

        hooks_.emplace(key, InstalledVtableHook{
            .vtable = vtable,
            .slot = slot,
            .originalFunc = original,
            .detourFunc = detourFunc,
            .label = label ? label : ""
        });

        if (outOriginal != nullptr)
            *outOriginal = original;

        logMessage("VtableHook: installed %s (vtable=%p slot=%d orig=%p)",
                   label ? label : "unknown", static_cast<void*>(vtable), slot, original);
        return true;
    }

    void* VtableHookRegistry::FindOriginalForObject(void* object, int slot)
    {
        if (object == nullptr)
            return nullptr;

        void** vtable = nullptr;
#ifdef _WIN32
        if (!Win32ReadVtablePointerSeh(object, &vtable))
            return nullptr;
#else
        vtable = *reinterpret_cast<void***>(object);
        if (vtable == nullptr)
            return nullptr;
#endif

        std::lock_guard<std::mutex> lock(mutex_);
        const auto it = hooks_.find(VtableSlotKey{vtable, slot});
        return it != hooks_.end() ? it->second.originalFunc : nullptr;
    }

    void VtableHookRegistry::RestoreAllAndDrain()
    {
        std::vector<InstalledVtableHook> toRestore;
        {
            std::lock_guard<std::mutex> lock(mutex_);
            toRestore.reserve(hooks_.size());
            for (const auto& [_, entry] : hooks_)
                toRestore.push_back(entry);
            hooks_.clear();
        }

        for (const auto& entry : toRestore)
        {
            if (entry.vtable != nullptr && entry.originalFunc != nullptr)
            {
                void* prev = nullptr;
                PatchVtableSlot(entry.vtable, entry.slot, entry.originalFunc, &prev);
                logMessage("VtableHook: restored %s (vtable=%p slot=%d)",
                           entry.label.c_str(), static_cast<void*>(entry.vtable), entry.slot);
            }
        }

        // Wait for any in-flight detour calls to exit before driver DLL/SO unloads.
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(250);
        while (g_inFlightDetourCalls.load(std::memory_order_acquire) > 0u)
        {
            if (std::chrono::steady_clock::now() >= deadline)
            {
                logMessage("VtableHook: drain timed out with %u in-flight calls",
                           g_inFlightDetourCalls.load(std::memory_order_acquire));
                break;
            }
            std::this_thread::yield();
        }
    }

    std::size_t VtableHookRegistry::InstalledCount()
    {
        std::lock_guard<std::mutex> lock(mutex_);
        return hooks_.size();
    }
}
