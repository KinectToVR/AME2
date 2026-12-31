#pragma once

#include <atomic>
#include <cstdint>
#include <mutex>
#include <string>
#include <unordered_map>

namespace amethyst::driver::hooking
{
    struct VtableSlotKey
    {
        void** vtable = nullptr;
        int slot = 0;

        bool operator==(const VtableSlotKey& other) const noexcept
        {
            return vtable == other.vtable && slot == other.slot;
        }
    };

    struct VtableSlotKeyHash
    {
        std::size_t operator()(const VtableSlotKey& key) const noexcept
        {
            const auto ptrVal = reinterpret_cast<std::uintptr_t>(key.vtable);
            return std::hash<std::uintptr_t>{}(ptrVal) ^ (static_cast<std::size_t>(key.slot) * 0x9E3779B9u);
        }
    };

    struct InstalledVtableHook
    {
        void** vtable = nullptr;
        int slot = 0;
        void* originalFunc = nullptr;
        void* detourFunc = nullptr;
        std::string label;
    };

    // Tracks in-flight detour calls across all threads so Cleanup() drains safely before unload.
    extern std::atomic<uint32_t> g_inFlightDetourCalls;

    struct InFlightDetourGuard
    {
        InFlightDetourGuard() noexcept
        {
            g_inFlightDetourCalls.fetch_add(1u, std::memory_order_acq_rel);
        }
        ~InFlightDetourGuard() noexcept
        {
            g_inFlightDetourCalls.fetch_sub(1u, std::memory_order_acq_rel);
        }
        InFlightDetourGuard(const InFlightDetourGuard&) = delete;
        InFlightDetourGuard& operator=(const InFlightDetourGuard&) = delete;
    };

    // Pure vtable slot swap manager (Windows VirtualProtect+SEH / Linux /proc/self/maps+mprotect).
    // Zero external hook libraries, zero RWX trampolines.
    class VtableHookRegistry
    {
    public:
        // Installs a vtable slot hook on `object`'s shared vtable at `slot`.
        // Deduplicated by (vtablePtr, slot). Returns true if newly installed or already installed.
        // Writes the original function pointer to `outOriginal` if non-null.
        static bool Install(void* object, int slot, void* detourFunc, const char* label, void** outOriginal);

        // Looks up the original function pointer for a given object's vtable and slot.
        // Lock-free fast path after hooks are installed? Uses shared lock/snapshot.
        static void* FindOriginalForObject(void* object, int slot);

        // Restores all patched vtable slots and waits for g_inFlightDetourCalls to drain to 0.
        static void RestoreAllAndDrain();

        static std::size_t InstalledCount();

    private:
        static bool PatchVtableSlot(void** vtable, int slot, void* newFunc, void** outOldFunc);

        static std::mutex mutex_;
        static std::unordered_map<VtableSlotKey, InstalledVtableHook, VtableSlotKeyHash> hooks_;
    };
}
