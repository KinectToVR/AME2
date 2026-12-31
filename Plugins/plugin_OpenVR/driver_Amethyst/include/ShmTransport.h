#pragma once

#include "ShmProtocol.h"

#include <atomic>
#include <cstring>
#include <string>

namespace amethyst::shm
{
    // Monotonic microseconds using the exact same OS clock as .NET Stopwatch.GetTimestamp():
    //   Windows: QueryPerformanceCounter
    //   Linux:   clock_gettime(CLOCK_MONOTONIC)
    int64_t GetMonotonicTimeUs();

    // Current process ID
    uint32_t GetCurrentProcessIdU32();

    // Lock-free seqlock helpers (requires T to have `uint32_t seqLock` at offset 0)
    template <typename T>
    inline void SeqlockWrite(T& slot, const T& value)
    {
        std::atomic_ref<uint32_t> seq(slot.seqLock);
        const uint32_t s = seq.load(std::memory_order_relaxed);
        seq.store(s + 1u, std::memory_order_release);

        // Copy payload bytes after seqLock
        std::memcpy(
            reinterpret_cast<uint8_t*>(&slot) + sizeof(uint32_t),
            reinterpret_cast<const uint8_t*>(&value) + sizeof(uint32_t),
            sizeof(T) - sizeof(uint32_t));

        seq.store(s + 2u, std::memory_order_release);
    }

    template <typename T>
    inline bool SeqlockRead(const T& slot, T& outValue, int maxRetries = 4)
    {
        auto& mutableSeq = const_cast<uint32_t&>(slot.seqLock);
        std::atomic_ref<uint32_t> seq(mutableSeq);

        for (int attempt = 0; attempt < maxRetries; ++attempt)
        {
            const uint32_t s1 = seq.load(std::memory_order_acquire);
            if ((s1 & 1u) != 0u)
                continue;

            std::memcpy(&outValue, &slot, sizeof(T));
            std::atomic_thread_fence(std::memory_order_acquire);

            const uint32_t s2 = seq.load(std::memory_order_relaxed);
            if (s1 == s2)
                return true;
        }
        return false;
    }

    class DriverShmTransport
    {
    public:
        DriverShmTransport() = default;
        ~DriverShmTransport();

        DriverShmTransport(const DriverShmTransport&) = delete;
        DriverShmTransport& operator=(const DriverShmTransport&) = delete;

        // Opens/creates the shared memory mapping and initializes header fields.
        // On Linux, `moduleSymbolAddr` is used with dladdr() to locate `<driver_root>/amethyst_openvr_v3.shm`.
        bool Open(const void* moduleSymbolAddr = nullptr);
        void Close();

        [[nodiscard]] bool IsMapped() const noexcept { return region_ != nullptr; }
        [[nodiscard]] AmethystShmRegion* Region() noexcept { return region_; }
        [[nodiscard]] const AmethystShmRegion* Region() const noexcept { return region_; }

        void UpdateDriverHeartbeat(int64_t nowUs);
        void SetDriverCapabilities(uint32_t capabilities);
        [[nodiscard]] uint32_t GetDriverCapabilities() const;

        [[nodiscard]] int64_t ReadHostHeartbeatUs() const;
        [[nodiscard]] bool IsHostAlive(int64_t nowUs) const;

        [[nodiscard]] uint64_t ReadActiveOverrideMask() const;
        void SetOverrideMaskBit(uint32_t deviceIndex, bool enabled);

        // SPSC command/response ring (Driver is consumer of commands, producer of responses)
        bool TryPopCommand(ShmCommand& outCmd);
        bool TryPushResponse(const ShmResponse& resp);

        [[nodiscard]] const std::string& MappedPath() const noexcept { return mappedPath_; }

    private:
        AmethystShmRegion* region_ = nullptr;
        std::string mappedPath_;
#ifdef _WIN32
        void* mappingHandle_ = nullptr;
#else
        int fd_ = -1;
#endif
    };
}
