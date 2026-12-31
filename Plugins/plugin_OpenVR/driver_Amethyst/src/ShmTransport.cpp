#include "ShmTransport.h"
#include "Logging.h"

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <Windows.h>
#else
#include <dlfcn.h>
#include <fcntl.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>
#include <filesystem>
#endif

namespace amethyst::shm
{
    int64_t GetMonotonicTimeUs()
    {
#ifdef _WIN32
        static const int64_t freq = []() -> int64_t
        {
            LARGE_INTEGER f{};
            QueryPerformanceFrequency(&f);
            return f.QuadPart > 0 ? f.QuadPart : 10000000LL;
        }();
        LARGE_INTEGER counter{};
        QueryPerformanceCounter(&counter);
        const int64_t qpc = counter.QuadPart;
        return (qpc / freq) * 1000000LL + ((qpc % freq) * 1000000LL) / freq;
#else
        struct timespec ts{};
        clock_gettime(CLOCK_MONOTONIC, &ts);
        return static_cast<int64_t>(ts.tv_sec) * 1000000LL +
               static_cast<int64_t>(ts.tv_nsec) / 1000LL;
#endif
    }

    uint32_t GetCurrentProcessIdU32()
    {
#ifdef _WIN32
        return static_cast<uint32_t>(::GetCurrentProcessId());
#else
        return static_cast<uint32_t>(::getpid());
#endif
    }

    DriverShmTransport::~DriverShmTransport()
    {
        Close();
    }

    bool DriverShmTransport::Open(const void* moduleSymbolAddr)
    {
        if (region_ != nullptr)
            return true;

#ifdef _WIN32
        (void)moduleSymbolAddr;
        constexpr wchar_t kWinShmName[] = L"Local\\Amethyst_OpenVR_SHM_v3";
        mappedPath_ = "Local\\Amethyst_OpenVR_SHM_v3";

        HANDLE hMap = ::CreateFileMappingW(
            INVALID_HANDLE_VALUE,
            nullptr,
            PAGE_READWRITE,
            0,
            kShmRegionBytes,
            kWinShmName);

        if (hMap == nullptr)
        {
            logMessage("ShmTransport: CreateFileMappingW failed (err=%lu)", ::GetLastError());
            return false;
        }

        const bool alreadyExisted = (::GetLastError() == ERROR_ALREADY_EXISTS);
        void* view = ::MapViewOfFile(hMap, FILE_MAP_ALL_ACCESS, 0, 0, kShmRegionBytes);
        if (view == nullptr)
        {
            logMessage("ShmTransport: MapViewOfFile failed (err=%lu)", ::GetLastError());
            ::CloseHandle(hMap);
            return false;
        }

        mappingHandle_ = hMap;
        region_ = reinterpret_cast<AmethystShmRegion*>(view);

        if (!alreadyExisted || region_->header.magic != kShmMagic || region_->header.abiVersion != kShmAbiVersion)
        {
            std::memset(region_, 0, sizeof(AmethystShmRegion));
            region_->header.magic = kShmMagic;
            region_->header.abiVersion = kShmAbiVersion;
        }
#else
        std::filesystem::path shmFile;
        Dl_info info{};
        const void* probeAddr = moduleSymbolAddr != nullptr
            ? moduleSymbolAddr
            : reinterpret_cast<const void*>(&GetMonotonicTimeUs);

        if (::dladdr(probeAddr, &info) != 0 && info.dli_fname != nullptr)
        {
            // Expected layout: <driver_root>/bin/linux64/driver_00Amethyst.so
            std::filesystem::path libPath(info.dli_fname);
            std::filesystem::path driverRoot = libPath.parent_path().parent_path().parent_path();
            if (!driverRoot.empty() && std::filesystem::exists(driverRoot))
                shmFile = driverRoot / "amethyst_openvr_v3.shm";
            else
                shmFile = libPath.parent_path() / "amethyst_openvr_v3.shm";
        }
        else
        {
            shmFile = "/tmp/amethyst_openvr_v3.shm";
        }

        mappedPath_ = shmFile.string();
        int fd = ::open(mappedPath_.c_str(), O_RDWR | O_CREAT, 0600);
        if (fd < 0)
        {
            logMessage("ShmTransport: open(%s) failed", mappedPath_.c_str());
            return false;
        }

        struct stat st{};
        const bool needZero = (::fstat(fd, &st) != 0 || st.st_size < static_cast<off_t>(kShmRegionBytes));
        if (::ftruncate(fd, static_cast<off_t>(kShmRegionBytes)) != 0)
        {
            logMessage("ShmTransport: ftruncate(%s) failed", mappedPath_.c_str());
            ::close(fd);
            return false;
        }

        void* view = ::mmap(nullptr, kShmRegionBytes, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
        if (view == MAP_FAILED)
        {
            logMessage("ShmTransport: mmap(%s) failed", mappedPath_.c_str());
            ::close(fd);
            return false;
        }

        fd_ = fd;
        region_ = reinterpret_cast<AmethystShmRegion*>(view);

        if (needZero || region_->header.magic != kShmMagic || region_->header.abiVersion != kShmAbiVersion)
        {
            std::memset(region_, 0, sizeof(AmethystShmRegion));
            region_->header.magic = kShmMagic;
            region_->header.abiVersion = kShmAbiVersion;
        }
#endif

        std::atomic_ref<uint32_t>(region_->header.driverPid).store(GetCurrentProcessIdU32(), std::memory_order_release);
        std::atomic_ref<int64_t>(region_->header.driverHeartbeatUs).store(GetMonotonicTimeUs(), std::memory_order_release);
        std::atomic_ref<uint32_t>(region_->header.controlPortReserved).store(0u, std::memory_order_release);

        logMessage("ShmTransport: mapped %s (%zu bytes)", mappedPath_.c_str(), sizeof(AmethystShmRegion));
        return true;
    }

    void DriverShmTransport::Close()
    {
        if (region_ != nullptr)
        {
            // Clear driver heartbeat & capabilities so host sees disconnect cleanly
            std::atomic_ref<uint32_t>(region_->header.driverCapabilities).store(0u, std::memory_order_release);
            std::atomic_ref<int64_t>(region_->header.driverHeartbeatUs).store(0, std::memory_order_release);
            std::atomic_ref<uint32_t>(region_->header.driverPid).store(0u, std::memory_order_release);
        }

#ifdef _WIN32
        if (region_ != nullptr)
        {
            ::UnmapViewOfFile(region_);
            region_ = nullptr;
        }
        if (mappingHandle_ != nullptr)
        {
            ::CloseHandle(static_cast<HANDLE>(mappingHandle_));
            mappingHandle_ = nullptr;
        }
#else
        if (region_ != nullptr)
        {
            ::munmap(region_, kShmRegionBytes);
            region_ = nullptr;
        }
        if (fd_ >= 0)
        {
            ::close(fd_);
            fd_ = -1;
        }
#endif
    }

    void DriverShmTransport::UpdateDriverHeartbeat(int64_t nowUs)
    {
        if (region_ == nullptr) return;
        std::atomic_ref<int64_t>(region_->header.driverHeartbeatUs).store(nowUs, std::memory_order_release);
    }

    void DriverShmTransport::SetDriverCapabilities(uint32_t capabilities)
    {
        if (region_ == nullptr) return;
        std::atomic_ref<uint32_t>(region_->header.driverCapabilities).store(capabilities, std::memory_order_release);
    }

    uint32_t DriverShmTransport::GetDriverCapabilities() const
    {
        if (region_ == nullptr) return 0u;
        return std::atomic_ref<uint32_t>(const_cast<uint32_t&>(region_->header.driverCapabilities))
            .load(std::memory_order_acquire);
    }

    int64_t DriverShmTransport::ReadHostHeartbeatUs() const
    {
        if (region_ == nullptr) return 0;
        return std::atomic_ref<int64_t>(const_cast<int64_t&>(region_->header.hostHeartbeatUs))
            .load(std::memory_order_acquire);
    }

    bool DriverShmTransport::IsHostAlive(int64_t nowUs) const
    {
        const int64_t hb = ReadHostHeartbeatUs();
        if (hb <= 0) return false;
        const int64_t age = nowUs - hb;
        return age >= -50000 && age <= kHostHeartbeatTimeoutUs;
    }

    uint64_t DriverShmTransport::ReadActiveOverrideMask() const
    {
        if (region_ == nullptr) return 0ULL;
        return std::atomic_ref<uint64_t>(const_cast<uint64_t&>(region_->header.activeOverrideMask))
            .load(std::memory_order_acquire);
    }

    void DriverShmTransport::SetOverrideMaskBit(uint32_t deviceIndex, bool enabled)
    {
        if (region_ == nullptr || deviceIndex >= kMaxOpenVrDevices) return;
        const uint64_t bit = 1ULL << deviceIndex;
        std::atomic_ref<uint64_t> mask(region_->header.activeOverrideMask);
        if (enabled)
            mask.fetch_or(bit, std::memory_order_acq_rel);
        else
            mask.fetch_and(~bit, std::memory_order_acq_rel);
    }

    bool DriverShmTransport::TryPopCommand(ShmCommand& outCmd)
    {
        if (region_ == nullptr) return false;
        auto& ctrl = region_->control;
        std::atomic_ref<uint32_t> writeIdx(ctrl.cmdWriteIdx);
        std::atomic_ref<uint32_t> readIdx(ctrl.cmdReadIdx);

        const uint32_t r = readIdx.load(std::memory_order_relaxed);
        const uint32_t w = writeIdx.load(std::memory_order_acquire);
        if (r == w)
            return false;

        std::memcpy(&outCmd, &ctrl.commands[r & kCmdRingMask], sizeof(ShmCommand));
        readIdx.store(r + 1u, std::memory_order_release);
        return true;
    }

    bool DriverShmTransport::TryPushResponse(const ShmResponse& resp)
    {
        if (region_ == nullptr) return false;
        auto& ctrl = region_->control;
        std::atomic_ref<uint32_t> writeIdx(ctrl.respWriteIdx);
        std::atomic_ref<uint32_t> readIdx(ctrl.respReadIdx);

        const uint32_t w = writeIdx.load(std::memory_order_relaxed);
        const uint32_t r = readIdx.load(std::memory_order_acquire);
        if ((w - r) >= kCmdRingCapacity)
            return false;

        std::memcpy(&ctrl.responses[w & kCmdRingMask], &resp, sizeof(ShmResponse));
        writeIdx.store(w + 1u, std::memory_order_release);
        return true;
    }
}
