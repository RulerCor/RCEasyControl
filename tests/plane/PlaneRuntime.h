#pragma once

#include <FrameApi.h>
#include <bcrypt.h>
#include <roapi.h>

#include <array>
#include <bit>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <filesystem>
#include <memory>
#include <string_view>
#include <thread>

namespace plane {
using Clock = std::chrono::steady_clock;
using namespace std::chrono_literals;
using Microseconds = long long;

#if !defined(__x86_64__) && !defined(_M_X64)
#error This verifier requires Windows x64.
#endif
static_assert(sizeof(void*) == 8 && sizeof(RcFrameRequest) == 32 && sizeof(RcgRequest) == 56 &&
    sizeof(RcFrameResult) == 48 && sizeof(RcgInfo) == 24 && sizeof(RcgPreviewBox) == 36 &&
    RcgWatchPlane == 512);

struct Fault {
    const char* detail;
    int exitCode;
    HRESULT hr;
};

inline void Require(bool condition, const char* detail, int exitCode = 1, HRESULT hr = E_FAIL) {
    if (!condition) throw Fault{detail, exitCode, hr};
}

inline Microseconds Us(Clock::duration duration) {
    return std::chrono::duration_cast<std::chrono::microseconds>(duration).count();
}

struct HandleCloser {
    void operator()(HANDLE handle) const { CloseHandle(handle); }
};
using Handle = std::unique_ptr<void, HandleCloser>;

class Event {
public:
    Event() : handle_(CreateEventW(nullptr, TRUE, FALSE, nullptr)) {
        Require(!!handle_, "event_create");
    }
    HANDLE Get() const { return handle_.get(); }
    bool Set() const { return SetEvent(Get()) != FALSE; }
    bool Wait(DWORD ms = 0) const { return WaitForSingleObject(Get(), ms) == WAIT_OBJECT_0; }

private:
    Handle handle_;
};

class Budget {
public:
    explicit Budget(DWORD ms) : end_(Clock::now() + std::chrono::milliseconds(ms)),
        timer_([this, ms] { if (!done_.Wait(ms)) cancel.Set(); }) {}
    ~Budget() { done_.Set(); timer_.join(); }

    UINT Clip(UINT wanted) const {
        const auto now = Clock::now();
        Require(now < end_ && !cancel.Wait(), "soft_deadline", 2);
        const auto remaining = std::chrono::ceil<std::chrono::milliseconds>(end_ - now).count();
        return remaining < wanted ? static_cast<UINT>(remaining) : wanted;
    }

    const Event cancel;

private:
    const Clock::time_point end_;
    const Event done_;
    std::thread timer_;
};

struct Apartment {
    Apartment() {
        const auto hr = RoInitialize(RO_INIT_MULTITHREADED);
        Require(SUCCEEDED(hr), "winrt_mta", 1, hr);
    }
    ~Apartment() { RoUninitialize(); }
};

inline bool OnInputDesktop() {
    const auto station = GetProcessWindowStation();
    USEROBJECTFLAGS flags{};
    DWORD needed{};
    if (!station || !GetUserObjectInformationW(station, UOI_FLAGS, &flags, sizeof(flags), &needed) ||
        !(flags.dwFlags & WSF_VISIBLE)) return false;
    const auto current = GetThreadDesktop(GetCurrentThreadId());
    const auto input = OpenInputDesktop(0, FALSE, DESKTOP_READOBJECTS);
    if (!input) return false;
    std::array<wchar_t, 256> a{}, b{};
    const bool same = current && GetUserObjectInformationW(current, UOI_NAME, a.data(), sizeof(a), &needed) &&
        GetUserObjectInformationW(input, UOI_NAME, b.data(), sizeof(b), &needed) &&
        std::wstring_view(a.data()) == std::wstring_view(b.data());
    CloseDesktop(input);
    return same;
}

inline std::filesystem::path LocalDll(std::wstring_view argument) {
    const bool drive = argument.size() > 3 &&
        ((argument[0] >= L'A' && argument[0] <= L'Z') || (argument[0] >= L'a' && argument[0] <= L'z')) &&
        argument[1] == L':' && argument[2] == L'\\';
    Require(drive && argument.find(L':', 2) == argument.npos, "dll_absolute_local_path", 2);
    const auto path = std::filesystem::path(argument).lexically_normal();
    Require(_wcsicmp(path.extension().c_str(), L".dll") == 0, "dll_extension", 2);
    auto prefix = path.root_path();
    Require(GetDriveTypeW(prefix.c_str()) == DRIVE_FIXED, "dll_fixed_drive", 2);
    for (const auto& component : path.relative_path()) {
        prefix /= component;
        const auto attributes = GetFileAttributesW(prefix.c_str());
        Require(attributes != INVALID_FILE_ATTRIBUTES && !(attributes & FILE_ATTRIBUTE_REPARSE_POINT),
            "dll_path_attributes", 2);
    }
    return path;
}

inline Handle PinDll(const std::filesystem::path& path, std::wstring_view expected, const Budget& budget) {
    constexpr std::wstring_view digits = L"0123456789abcdef";
    Require(expected.size() == 64, "sha256_format", 2);
    std::array<BYTE, 32> pin{};
    for (size_t i = 0; i < expected.size(); ++i) {
        wchar_t c = expected[i];
        if (c >= L'A' && c <= L'F') c += L'a' - L'A';
        const auto nibble = digits.find(c);
        Require(nibble != digits.npos, "sha256_format", 2);
        pin[i / 2] |= static_cast<BYTE>(nibble << (i % 2 == 0 ? 4 : 0));
    }

    const auto file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
        FILE_FLAG_SEQUENTIAL_SCAN | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    Require(file != INVALID_HANDLE_VALUE, "dll_open", 2, HRESULT_FROM_WIN32(GetLastError()));
    Handle held(file);
    BY_HANDLE_FILE_INFORMATION info{};
    Require(GetFileInformationByHandle(file, &info) &&
        !(info.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)),
        "dll_regular_file", 2);

    struct Hash {
        BCRYPT_ALG_HANDLE provider{};
        BCRYPT_HASH_HANDLE state{};
        ~Hash() {
            if (state) BCryptDestroyHash(state);
            if (provider) BCryptCloseAlgorithmProvider(provider, 0);
        }
    } hash;
    Require(BCryptOpenAlgorithmProvider(&hash.provider, BCRYPT_SHA256_ALGORITHM, nullptr, 0) == 0 &&
        BCryptCreateHash(hash.provider, &hash.state, nullptr, 0, nullptr, 0, 0) == 0, "sha256_init");
    std::array<BYTE, 65536> chunk{};
    for (;;) {
        budget.Clip(1);
        DWORD count{};
        Require(ReadFile(file, chunk.data(), static_cast<DWORD>(chunk.size()), &count, nullptr) != FALSE,
            "dll_hash_read", 2);
        if (!count) break;
        Require(BCryptHashData(hash.state, chunk.data(), count, 0) == 0, "sha256_update");
    }
    std::array<BYTE, 32> actual{};
    Require(BCryptFinishHash(hash.state, actual.data(), static_cast<ULONG>(actual.size()), 0) == 0,
        "sha256_finish");
    Require(pin == actual, "sha256_mismatch", 2);
    return held;
}

class Module {
public:
    explicit Module(const std::filesystem::path& path)
        : handle_(LoadLibraryExW(path.c_str(), nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32)) {
        Require(handle_ != nullptr, "dll_load", 2, HRESULT_FROM_WIN32(GetLastError()));
    }
    ~Module() { Unload(); }

    template<class Fn>
    Fn Find(const char* name) const { return std::bit_cast<Fn>(GetProcAddress(handle_, name)); }

    bool Unload() {
        if (!handle_) return true;
        const bool ok = FreeLibrary(handle_) != FALSE;
        if (ok) handle_ = nullptr;
        return ok;
    }

private:
    HMODULE handle_;
};

class Api {
private:
    const Handle pin_;
    Module module_;
    RcgShutdownV2Fn shutdown_ = module_.Find<RcgShutdownV2Fn>("RcgShutdownV2");
    bool active_{};

public:
    const RcgWatchPlaneV2Fn plane = module_.Find<RcgWatchPlaneV2Fn>("RcgWatchPlaneV2");
    const RcgWatchV2Fn watch = module_.Find<RcgWatchV2Fn>("RcgWatchV2");
    const RcgWatchBoxV2Fn watchBox = module_.Find<RcgWatchBoxV2Fn>("RcgWatchBoxV2");
    const RcgCloseV2Fn close = module_.Find<RcgCloseV2Fn>("RcgCloseV2");
    RcgInfo info{};

    Api(const std::filesystem::path& path, std::wstring_view sha, const Budget& budget)
        : pin_(PinDll(path, sha, budget)), module_(path) {
        const auto query = module_.Find<RcgQueryV2Fn>("RcgQueryV2");
        Require(query && close, "query_or_close_export_missing", 2);
        info.bytes = sizeof(info);
        const auto hr = query(&info);
        Require(hr == S_OK, "query_v2", 2, hr);
        active_ = true;
    }
    ~Api() { End(); }

    bool End() {
        if (active_) {
            close(nullptr);
            if (shutdown_) shutdown_();
            active_ = false;
        }
        return module_.Unload();
    }
};

inline Microseconds ProcessCpuUs() {
    FILETIME create{}, exit{}, kernel{}, user{};
    if (!GetProcessTimes(GetCurrentProcess(), &create, &exit, &kernel, &user)) return -1;
    const auto ticks = [](FILETIME time) {
        return (static_cast<unsigned long long>(time.dwHighDateTime) << 32) | time.dwLowDateTime;
    };
    return static_cast<Microseconds>((ticks(kernel) + ticks(user)) / 10);
}
} // namespace plane
