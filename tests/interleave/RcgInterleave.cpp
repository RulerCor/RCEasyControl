#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include "FrameApi.h"
#include <bcrypt.h>
#include <objbase.h>
#include <roapi.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <bit>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <cwchar>
#include <exception>
#include <filesystem>
#include <memory>
#include <mutex>
#include <semaphore>
#include <string_view>
#include <thread>
#include <vector>

namespace {
using Clock = std::chrono::steady_clock;
using namespace std::chrono_literals;
using Us = long long;
static_assert(sizeof(void*) == 8 && sizeof(RcgRequest) == 56 &&
    sizeof(RcFrameRequest) == 32 && sizeof(RcFrameResult) == 48 && sizeof(RcgInfo) == 24);

constexpr int Width = 320, Height = 240, Side = 160;
constexpr UINT WatchMs = 65000, IntervalMs = 50;
constexpr auto HoldTime = 140ms;
constexpr UINT Repaint = WM_APP + 1;
constexpr wchar_t WindowClass[] = L"RcgInterleaveFixture";

struct Failure { const char* code; };
struct Incomplete { const char* code; };
void Check(bool ok, const char* code) { if (!ok) throw Failure{code}; }

struct Handle {
    HANDLE value;
    explicit Handle(HANDLE h) : value(h) {}
    ~Handle() { if (value && value != INVALID_HANDLE_VALUE) CloseHandle(value); }
    Handle(const Handle&) = delete;
    Handle& operator=(const Handle&) = delete;
};

struct Event : Handle {
    Event() : Handle(CreateEventW(nullptr, TRUE, FALSE, nullptr)) { Check(value, "create_event"); }
    bool Set() const { return SetEvent(value) != FALSE; }
    bool IsSet() const { return WaitForSingleObject(value, 0) == WAIT_OBJECT_0; }
    void Wait() const { Check(WaitForSingleObject(value, INFINITE) == WAIT_OBJECT_0, "wait_event"); }
};

struct Deadline {
    Event done;
    std::thread timer{[this] {
        if (WaitForSingleObject(done.value, 69000) != WAIT_OBJECT_0)
            TerminateProcess(GetCurrentProcess(), 124);
    }};
    ~Deadline() { done.Set(); timer.join(); }
};

struct Apartment {
    Apartment() { Check(SUCCEEDED(RoInitialize(RO_INIT_MULTITHREADED)), "winrt_init"); }
    ~Apartment() { RoUninitialize(); }
};

struct Report {
    const Clock::time_point epoch = Clock::now();
    std::unique_ptr<FILE, decltype(&std::fclose)> file;
    Report() : file(Open(), std::fclose) {
        std::setvbuf(file.get(), nullptr, _IONBF, 0);
        std::fputs("event,round,target,operation,scenario,at_us,elapsed_us,hr,count,generation,detail\n",
            file.get());
    }
    static FILE* Open() {
        std::array<wchar_t, 32768> exe{};
        const auto n = GetModuleFileNameW(nullptr, exe.data(), static_cast<DWORD>(exe.size()));
        Check(n && n < exe.size(), "exe_location");
        auto csv = std::filesystem::path(exe.data()).replace_filename(L"interleave.csv");
        auto* out = _wfopen(csv.c_str(), L"wbx");
        Check(out, "create_report");
        return out;
    }
    Us At(Clock::time_point point = Clock::now()) const {
        return std::chrono::duration_cast<std::chrono::microseconds>(point - epoch).count();
    }
    void Row(const char* event, int round, const char* target, const char* op, const char* scenario,
             Us at, Us elapsed = -1, HRESULT hr = S_OK, int count = -1, int phase = -1,
             const char* detail = "ok") const noexcept {
        std::fprintf(file.get(), "%s,%d,%s,%s,%s,%lld,%lld,0x%08lX,%d,%d,%s\n",
            event, round, target, op, scenario, at, elapsed, static_cast<unsigned long>(hr),
            count, phase, detail);
    }
};

void VerifyLocalPath(const std::filesystem::path& path) {
    const auto& p = path.native();
    const bool drive = p.size() > 3 && ((p[0] >= L'A' && p[0] <= L'Z') ||
        (p[0] >= L'a' && p[0] <= L'z')) && p[1] == L':' && p[2] == L'\\';
    Check(drive && p.find(L':', 2) == p.npos && path == path.lexically_normal(), "dll_absolute_path");
    auto prefix = path.root_path();
    Check(GetDriveTypeW(prefix.c_str()) == DRIVE_FIXED, "dll_local_drive");
    for (const auto& part : path.relative_path()) {
        prefix /= part;
        const DWORD attr = GetFileAttributesW(prefix.c_str());
        Check(attr != INVALID_FILE_ATTRIBUTES && !(attr & FILE_ATTRIBUTE_REPARSE_POINT), "dll_local_file");
    }
}

void VerifyHash(HANDLE file, std::wstring_view expected) {
    struct Hash {
        BCRYPT_ALG_HANDLE algorithm{};
        BCRYPT_HASH_HANDLE state{};
        ~Hash() {
            if (state) BCryptDestroyHash(state);
            if (algorithm) BCryptCloseAlgorithmProvider(algorithm, 0);
        }
    } hash;
    Check(BCryptOpenAlgorithmProvider(&hash.algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) == 0 &&
        BCryptCreateHash(hash.algorithm, &hash.state, nullptr, 0, nullptr, 0, 0) == 0, "sha256_init");
    std::array<BYTE, 65536> chunk{};
    for (;;) {
        DWORD n{};
        Check(ReadFile(file, chunk.data(), static_cast<DWORD>(chunk.size()), &n, nullptr), "dll_read");
        if (!n) break;
        Check(BCryptHashData(hash.state, chunk.data(), n, 0) == 0, "sha256_update");
    }
    std::array<BYTE, 32> digest{};
    Check(BCryptFinishHash(hash.state, digest.data(), static_cast<ULONG>(digest.size()), 0) == 0,
        "sha256_finish");
    constexpr std::wstring_view upper = L"0123456789ABCDEF", lower = L"0123456789abcdef";
    Check(expected.size() == 64, "sha256_pin_format");
    for (size_t i = 0; i < expected.size(); ++i) {
        const auto nibble = (i % 2 == 0) ? digest[i / 2] >> 4 : digest[i / 2] & 15;
        Check(expected[i] == upper[nibble] || expected[i] == lower[nibble], "sha256_mismatch");
    }
}

struct Api {
    const Handle pin;
    HMODULE module{};
    RcgReadV2Fn read{};
    RcgWatchV2Fn watch{};
    RcgVisitV2Fn visit{};
    RcgPairV2Fn pair{};
    RcgCloseV2Fn close{};
    RcgShutdownV2Fn shutdown{};

    explicit Api(const std::filesystem::path& path) : pin(Open(path)) {}
    ~Api() { Unload(); }
    static HANDLE Open(const std::filesystem::path& path) {
        VerifyLocalPath(path);
        HANDLE file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        Check(file != INVALID_HANDLE_VALUE, "dll_open");
        return file;
    }
    template<class T> T Export(const char* name) const {
        return std::bit_cast<T>(GetProcAddress(module, name));
    }
    void Load(const std::filesystem::path& path, std::wstring_view sha256) {
        VerifyHash(pin.value, sha256);
        module = LoadLibraryExW(path.c_str(), nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        Check(module, "dll_load");
        const auto query = Export<RcgQueryV2Fn>("RcgQueryV2");
        read = Export<RcgReadV2Fn>("RcgReadV2");
        watch = Export<RcgWatchV2Fn>("RcgWatchV2");
        visit = Export<RcgVisitV2Fn>("RcgVisitV2");
        pair = Export<RcgPairV2Fn>("RcgPairV2");
        close = Export<RcgCloseV2Fn>("RcgCloseV2");
        shutdown = Export<RcgShutdownV2Fn>("RcgShutdownV2");
        Check(query && read && watch && visit && pair && close, "missing_export");
        RcgInfo info{};
        info.bytes = sizeof(info);
        constexpr UINT needed = RcgScale | RcgCancel | RcgPerWindow | RcgWatch | RcgVisit | RcgPair;
        Check(query(&info) == S_OK && info.bytes == sizeof(info) && info.abi == 2, "query_abi");
        Check((info.features & needed) == needed && info.maxTargets >= 2 &&
            info.maxPixels >= Width * Height && info.maxSide >= Width, "required_capabilities");
    }
    bool Unload() {
        const bool ok = !module || FreeLibrary(module);
        module = nullptr;
        return ok;
    }
};

bool OnInputDesktop() {
    HDESK input = OpenInputDesktop(0, FALSE, DESKTOP_READOBJECTS);
    if (!input) return false;
    wchar_t actual[128]{}, expected[128]{};
    const bool ok = GetUserObjectInformationW(input, UOI_NAME, expected, sizeof(expected), nullptr) &&
        GetUserObjectInformationW(GetThreadDesktop(GetCurrentThreadId()), UOI_NAME, actual, sizeof(actual),
            nullptr) && std::wcscmp(expected, actual) == 0;
    CloseDesktop(input);
    return ok;
}

constexpr COLORREF Markers[2][2] = {
    {RGB(202, 28, 46), RGB(31, 199, 172)}, {RGB(37, 67, 217), RGB(224, 175, 29)}
};
constexpr COLORREF Bits[] = {RGB(32, 32, 32), RGB(229, 229, 229)};

struct Target {
    const int index;
    const char* Name() const { return index == 0 ? "A" : "B"; }
    HWND hwnd{};
    DWORD gui{};
    unsigned phase{}; // GUI thread only
    std::atomic<bool> paintOk{false}, activated{false};

    bool Own() const {
        DWORD owner{};
        return hwnd && GetWindowThreadProcessId(hwnd, &owner) == gui && owner == GetCurrentProcessId() &&
            GetWindowLongPtrW(hwnd, GWLP_USERDATA) == reinterpret_cast<LONG_PTR>(this);
    }
    bool Valid() const {
        if (!Own() || !OnInputDesktop()) return false;
        const auto ex = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
        constexpr auto required = WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
        RECT rect{};
        DWORD affinity{};
        return GetAncestor(hwnd, GA_ROOT) == hwnd && IsWindowVisible(hwnd) && !IsIconic(hwnd) &&
            !IsWindowEnabled(hwnd) && (ex & required) == required && !(ex & WS_EX_TOPMOST) &&
            !activated.load() && paintOk.load() &&
            GetWindowDisplayAffinity(hwnd, &affinity) && affinity == WDA_NONE &&
            GetClientRect(hwnd, &rect) && rect.right == Width && rect.bottom == Height;
    }
    int Change() const {
        DWORD_PTR painted{};
        if (!Valid() || !SendMessageTimeoutW(hwnd, Repaint, 0, 0, SMTO_BLOCK | SMTO_ABORTIFHUNG,
            300, &painted) || painted < 1 || painted > 1024) return -1;
        return static_cast<int>(painted - 1);
    }
    RcgRequest Request(UINT flags, UINT maxSide, HANDLE cancel) const {
        RcgRequest result{};
        result.frame = {sizeof(result), flags, hwnd, GetCurrentProcessId(), maxSide, cancel};
        return result;
    }
};

LRESULT CALLBACK WindowProc(HWND hwnd, UINT message, WPARAM wParam, LPARAM lParam) {
    if (message == WM_NCCREATE) {
        const auto* creation = reinterpret_cast<const CREATESTRUCTW*>(lParam);
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(creation->lpCreateParams));
    }
    auto* target = reinterpret_cast<Target*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    if (message == WM_MOUSEACTIVATE) return MA_NOACTIVATEANDEAT;
    if (message == WM_NCHITTEST) return HTTRANSPARENT;
    if (target && message == WM_ACTIVATE && LOWORD(wParam) != WA_INACTIVE) target->activated = true;
    if (target && (message == Repaint || (message == WM_TIMER && wParam == 1))) {
        target->phase = (target->phase + 1) % 1024;
        const bool painted = RedrawWindow(hwnd, nullptr, nullptr, RDW_INVALIDATE | RDW_UPDATENOW) &&
            target->paintOk.load();
        return painted ? target->phase + 1 : 0;
    }
    if (target && message == WM_PAINT) {
        PAINTSTRUCT paint{};
        const auto dc = BeginPaint(hwnd, &paint);
        bool ok = dc != nullptr;
        for (int i = 0; ok && i < 12; ++i) {
            const int x = i % 4 * Width / 4, y = i / 4 * Height / 3;
            const RECT box{x, y, x + Width / 4, y + Height / 3};
            const COLORREF color = i == 0 || i == 11 ? Markers[target->index][i == 11] :
                Bits[(target->phase >> (i - 1)) & 1];
            SetDCBrushColor(dc, color);
            ok = FillRect(dc, &box, static_cast<HBRUSH>(GetStockObject(DC_BRUSH))) != 0;
        }
        EndPaint(hwnd, &paint);
        target->paintOk = ok;
        return 0;
    }
    return DefWindowProcW(hwnd, message, wParam, lParam);
}

struct Scene {
    std::array<Target, 2> targets{{{0}, {1}}};
    Event ready, stop;
    bool opened{}, closed{};
    std::thread gui{[this] { Run(); }};
    Scene() {
        ready.Wait();
        if (!opened) {
            gui.join();
            throw Failure{"fixture_setup"};
        }
    }
    ~Scene() { Close(); }
    void Close() {
        stop.Set();
        if (gui.joinable()) gui.join();
    }
    void Run() {
        const auto instance = GetModuleHandleW(nullptr);
        WNDCLASSW type{};
        type.hInstance = instance;
        type.lpfnWndProc = WindowProc;
        type.lpszClassName = WindowClass;
        const auto registered = OnInputDesktop() ? RegisterClassW(&type) : 0;
        opened = registered != 0;
        for (auto& t : targets) {
            if (!opened) break;
            t.gui = GetCurrentThreadId();
            t.hwnd = CreateWindowExW(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW, WindowClass,
                L"RCG interleave fixture", WS_POPUP | WS_DISABLED, 32 + t.index * (Width + 24),
                32, Width, Height, nullptr, nullptr, instance, &t);
            opened = t.hwnd && SetWindowPos(t.hwnd, HWND_BOTTOM, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW) &&
                RedrawWindow(t.hwnd, nullptr, nullptr, RDW_INVALIDATE | RDW_UPDATENOW) && t.Valid() &&
                SetTimer(t.hwnd, 1, t.index == 0 ? 137 : 110, nullptr) != 0;
        }
        ready.Set();
        if (opened) {
            MSG msg{};
            while (MsgWaitForMultipleObjects(1, &stop.value, FALSE, INFINITE, QS_ALLINPUT) == WAIT_OBJECT_0 + 1) {
                while (!stop.IsSet() && PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE))
                    DispatchMessageW(&msg);
            }
        }
        closed = true;
        for (const auto& t : targets) {
            if (!t.hwnd) continue;
            if (!t.Own()) {
                closed = false;
                continue;
            }
            closed &= DestroyWindow(t.hwnd) && !IsWindow(t.hwnd) && !t.activated.load();
        }
        if (registered) closed &= UnregisterClassW(WindowClass, instance) != FALSE;
    }
};

struct Fingerprint {
    int phase = -1;
    const char* issue = "plane_shape";
};

bool Near(const BYTE* pixel, COLORREF expect) {
    return std::abs(int(pixel[0]) - GetBValue(expect)) <= 8 &&
        std::abs(int(pixel[1]) - GetGValue(expect)) <= 8 &&
        std::abs(int(pixel[2]) - GetRValue(expect)) <= 8;
}

Fingerprint Sample(const RcFrameResult& p, UINT pitch, const Target& target, bool preview) {
    const bool route = preview ? (p.route == RcgScaled || p.route == RcgDirect) : p.route == RcgFull;
    const int w = preview ? Side : Width, h = preview ? Side * Height / Width : Height;
    if (p.bytes != sizeof(p) || !route || p.sourceWidth != Width || p.sourceHeight != Height ||
        p.width != w || p.height != h || !p.pixels || pitch < UINT(w * 4)) return {};
    const auto pixel = [&](int cell) {
        return p.pixels + static_cast<size_t>((cell / 4 * 2 + 1) * h / 6) * pitch +
            (cell % 4 * 2 + 1) * w / 8 * 4;
    };
    const auto markers = [&](int id) {
        return Near(pixel(0), Markers[id][0]) && Near(pixel(11), Markers[id][1]);
    };
    if (!markers(target.index)) return {-1, markers(1 - target.index) ? "cross_target" : "target_marker"};
    int phase{};
    for (int i = 1; i < 11; ++i) {
        if (Near(pixel(i), Bits[1])) phase |= 1 << (i - 1);
        else if (!Near(pixel(i), Bits[0])) return {-1, "phase_marker"};
    }
    return {phase, nullptr};
}

struct ReadResult {
    Us begin = -1, end = -1;
    HRESULT hr = E_FAIL;
    const char* issue{};
};

ReadResult ReadPeer(const Api& api, const Target& target, const Report& log, int round,
                    const char* scenario, HANDLE preCancelled) {
    Check(target.Valid(), "read_peer_before");
    const auto request = target.Request(RcFrameExact | RcFrameBurst, Width, preCancelled);
    struct Owned {
        RcFrameResult plane{};
        HRESULT hr = E_FAIL;
        ~Owned() { if (hr == S_OK) CoTaskMemFree(plane.pixels); }
    } frame;
    frame.plane.bytes = sizeof(frame.plane);
    ReadResult result;
    log.Row("read_start", round, target.Name(), "Read", scenario, log.At());
    result.begin = log.At();
    frame.hr = api.read(&request, &frame.plane);
    result.end = log.At();
    result.hr = frame.hr;
    Fingerprint observed;
    if (!target.Valid()) result.issue = "read_peer_after";
    else if (preCancelled) result.issue = FAILED(frame.hr) && !frame.plane.pixels ? nullptr : "read_cancel_contract";
    else if (frame.hr != S_OK) result.issue = "read_hresult";
    else {
        observed = Sample(frame.plane, Width * 4, target, false);
        result.issue = observed.issue;
    }
    log.Row("read", round, target.Name(), "Read", scenario, result.begin, result.end - result.begin,
        result.hr, -1, observed.phase, result.issue ? result.issue : "ok");
    return result;
}

// A single MTA worker supplies both the baseline and the competing requests.
// Only the coordinator arms, starts and collects a job. The callback may start
// a job on that coordinator thread, without entering RCG itself.
struct PeerReader {
    const Api& api;
    const Target& target;
    const Report& log;
    std::binary_semaphore go{0}, done{0};
    bool stop{}, started{};
    int round{};
    const char* scenario{};
    HANDLE cancel{};
    ReadResult result;
    std::thread worker{[this] { Run(); }};

    PeerReader(const Api& a, const Target& t, const Report& l) : api(a), target(t), log(l) {}
    ~PeerReader() { Close(); }
    void Arm(int r, const char* s, HANDLE event = nullptr) {
        round = r;
        scenario = s;
        cancel = event;
        result = {};
    }
    void Start() { started = true; go.release(); }
    ReadResult Collect() {
        if (started) done.acquire();
        started = false;
        return result;
    }
    ReadResult Read(int r, const char* s, HANDLE event = nullptr) {
        Arm(r, s, event);
        Start();
        return Collect();
    }
    void Close() {
        if (!worker.joinable()) return;
        Collect();
        stop = true;
        go.release();
        worker.join();
    }
    void Run() noexcept {
        const auto init = RoInitialize(RO_INIT_MULTITHREADED);
        for (;;) {
            go.acquire();
            if (stop) break;
            try {
                Check(SUCCEEDED(init), "peer_winrt_init");
                result = ReadPeer(api, target, log, round, scenario, cancel);
            } catch (const Failure& error) { result.issue = error.code; }
            catch (...) { result.issue = "peer_exception"; }
            done.release();
        }
        if (SUCCEEDED(init)) RoUninitialize();
    }
};

enum class EndMode { Cancel, Stop, Reject };
const char* Name(EndMode mode) {
    if (mode == EndMode::Stop) return "stop";
    if (mode == EndMode::Reject) return "reject";
    return "cancel";
}

struct WatchRun {
    const Api& api;
    const Target& target;
    const Report& log;
    const int round;
    Event cancel;
    std::mutex control;
    std::atomic<bool> returned{false}, stray{false};
    std::atomic<Us> lastPlane{-1};
    DWORD caller{};
    bool armed{}, terminal{};
    EndMode mode{};
    int planes{}, privacy{}, discarded{};
    Us begin = -1, end = -1, requestAt = -1, callbackAt = -1;
    HRESULT hr = E_FAIL;
    const char* issue{};
    std::thread worker;

    WatchRun(const Api& a, const Target& t, const Report& l, int r)
        : api(a), target(t), log(l), round(r), worker([this] { Run(); }) {}
    ~WatchRun() { Drain(); }
    void Drain() {
        if (worker.joinable()) {
            {
                std::lock_guard lock(control);
                cancel.Set();
            }
            worker.join();
        }
    }
    static HRESULT WINAPI Preview(const RcFrameResult* p, void* context) noexcept {
        auto& self = *static_cast<WatchRun*>(context);
        if (GetCurrentThreadId() != self.caller || self.returned.load()) {
            self.stray = true;
            return E_UNEXPECTED;
        }
        std::lock_guard lock(self.control);
        if (self.terminal) {
            self.stray = true;
            return E_UNEXPECTED;
        }
        if (self.cancel.IsSet()) {
            ++self.discarded;
            self.terminal = true;
            return E_ABORT;
        }
        if (!self.target.Valid()) self.issue = "watch_callback_identity";
        if (p && !self.issue) {
            const auto fp = Sample(*p, Side * 4, self.target, true);
            self.issue = fp.issue;
            const auto at = self.log.At();
            self.log.Row("watch_plane", self.round, self.target.Name(), "Watch", "observe",
                at, -1, S_OK, ++self.planes, fp.phase, fp.issue ? fp.issue : "ok");
            if (!self.issue) self.lastPlane = at;
        }
        if (!p) ++self.privacy;
        if (self.issue || (p && self.armed)) {
            self.terminal = true;
            self.callbackAt = self.log.At();
            if (self.issue) return E_UNEXPECTED;
            return self.mode == EndMode::Stop ? S_FALSE : E_ACCESSDENIED;
        }
        return S_OK;
    }
    void Run() noexcept {
        try {
            Apartment mta;
            Check(target.Valid(), "watch_before");
            caller = GetCurrentThreadId();
            const auto request = target.Request(RcFrameBurst, Side, cancel.value);
            log.Row("watch_start", round, target.Name(), "Watch", "observe", log.At());
            begin = log.At();
            hr = api.watch(&request, IntervalMs, WatchMs, Preview, this);
            end = log.At();
            returned = true;
            if (!target.Valid() && !issue) issue = "watch_after";
        } catch (const Failure& error) { issue = error.code; }
        catch (...) { issue = "watch_exception"; }
        returned = true;
        log.Row("watch_end", round, target.Name(), "Watch", "observe", begin,
            end < 0 ? -1 : end - begin, hr, planes, -1, issue ? issue : "ok");
        log.Row("watch_privacy", round, target.Name(), "Watch", "observe", log.At(), -1, S_OK, privacy);
        log.Row("watch_revoked_entry", round, target.Name(), "Watch", "observe", log.At(), -1, S_OK, discarded);
    }
    Us Finish(EndMode how) {
        {
            std::lock_guard lock(control);
            if (returned.load()) throw Incomplete{"watch_ended_before_stop_request"};
            mode = how;
            requestAt = log.At();
            if (how == EndMode::Cancel) Check(cancel.Set(), "watch_cancel_signal");
            else armed = true;
        }
        log.Row("watch_stop_request", round, target.Name(), "Watch", Name(how), requestAt);
        if (how != EndMode::Cancel) Check(target.Change() >= 0, "watch_stop_repaint");
        worker.join();
        const Us anchor = how == EndMode::Cancel ? requestAt : callbackAt;
        log.Row("watch_stop", round, target.Name(), "Watch", Name(how), anchor,
            anchor < 0 ? -1 : end - anchor, hr);
        Check(!issue && !stray, issue ? issue : "watch_extra_callback");
        Check(end >= requestAt && end - begin < static_cast<Us>(WatchMs) * 1000, "watch_stop_contract");
        if (how != EndMode::Cancel) {
            Check(callbackAt >= requestAt && terminal, "watch_terminal_callback");
            Check(how == EndMode::Stop ? SUCCEEDED(hr) : FAILED(hr), "watch_terminal_status");
        }
        return end;
    }
};

struct Trial {
    const char* name;
    bool pair;
    int rejectAt; // one-based callback index, 0 for acceptance
    bool cancel;
    bool repaint;
    const char* post;
    const char* Op() const { return pair ? "Pair" : "Visit"; }
};
constexpr Trial Trials[] = {
    {"visit_ok", false, 0, false, false, nullptr},
    {"visit_reject", false, 1, false, false, "post_visit_reject"},
    {"pair_ok", true, 0, false, true, nullptr},
    {"pair_reject_preview", true, 2, false, false, "post_pair_reject"},
    {"pair_cancel", true, 0, true, false, "post_pair_cancel"},
};

struct BorrowRun {
    const Target& target;
    PeerReader& reader;
    const Report& log;
    const Trial trial;
    const int round;
    const DWORD caller = GetCurrentThreadId();
    Event cancel;
    std::atomic<bool> returned{false}, stray{false};
    int count{}, original = -1;
    bool terminal{};
    Us holdBegin = -1, holdEnd = -1, signalAt = -1, end = -1;
    const char* issue{};
    RcFrameResult first{};

    BorrowRun(const Target& t, PeerReader& worker, const Report& l, Trial test, int r)
        : target(t), reader(worker), log(l), trial(test), round(r) {}
    static HRESULT WINAPI Plane(const RcFrameResult* plane, UINT pitch, void* context) noexcept {
        auto& self = *static_cast<BorrowRun*>(context);
        if (GetCurrentThreadId() != self.caller || self.returned.load() || self.terminal) {
            self.stray = true;
            return E_UNEXPECTED;
        }
        const int n = ++self.count;
        Fingerprint fp;
        if (!self.target.Valid()) self.issue = "borrow_callback_identity";
        else if (!plane || n > (self.trial.pair ? 2 : 1)) self.issue = "borrow_callback_count";
        else {
            fp = Sample(*plane, pitch, self.target, n == 2);
            self.issue = fp.issue;
            if (n == 1) {
                self.first = *plane;
                self.first.pixels = nullptr;
                self.original = fp.phase;
            } else if (!self.issue && self.original != fp.phase) self.issue = "pair_different_generation";
        }
        self.log.Row("borrow_plane", self.round, "A", self.trial.Op(), self.trial.name, self.log.At(),
            -1, S_OK, n, fp.phase, self.issue ? self.issue : "ok");
        if (!self.issue && n == 1) {
            const auto started = Clock::now();
            self.holdBegin = self.log.At(started);
            self.reader.Start();
            if (self.trial.repaint) {
                const int phase = self.target.Change();
                if (phase < 0 || phase == self.original) self.issue = "pair_repaint";
                self.log.Row("repaint", self.round, "A", self.trial.Op(), self.trial.name, self.log.At(),
                    -1, S_OK, -1, phase, self.issue ? self.issue : "ok");
            }
            if (self.trial.cancel) {
                std::this_thread::sleep_until(started + 40ms);
                self.signalAt = self.log.At();
                if (!self.cancel.Set()) self.issue = "pair_cancel_signal";
                self.log.Row("pair_cancel_signal", self.round, "A", "Pair", self.trial.name, self.signalAt,
                    -1, S_OK, -1, -1, self.issue ? self.issue : "ok");
            }
            std::this_thread::sleep_until(started + HoldTime);
            self.holdEnd = self.log.At();
            self.log.Row("hold", self.round, "A", self.trial.Op(), self.trial.name, self.holdBegin,
                self.holdEnd - self.holdBegin);
            if (!self.target.Valid()) self.issue = "borrow_callback_after_hold";
        }
        self.terminal = self.issue || self.trial.cancel || self.trial.rejectAt == n;
        if (self.issue) return E_UNEXPECTED;
        return self.trial.rejectAt == n ? E_ACCESSDENIED : S_OK;
    }

    bool Exercise(const Api& api) {
        Check(target.Valid(), "borrow_before");
        reader.Arm(round, trial.name);
        const auto request = target.Request(RcFrameExact, trial.pair ? Side : Width, cancel.value);
        RcFrameResult meta{};
        meta.bytes = sizeof(meta);
        log.Row("borrow_start", round, "A", trial.Op(), trial.name, log.At());
        const auto start = log.At();
        const auto hr = (trial.pair ? api.pair : api.visit)(&request, &meta, Plane, this);
        end = log.At();
        returned = true;
        const auto peer = reader.Collect();
        log.Row("borrow_end", round, "A", trial.Op(), trial.name, start, end - start, hr, count,
            original, issue ? issue : "ok");
        if (signalAt >= 0)
            log.Row("pair_cancel", round, "A", "Pair", trial.name, signalAt, end - signalAt, hr, count);
        Check(target.Valid(), "borrow_after");
        Check(!issue && !stray, issue ? issue : "borrow_extra_callback");
        if (trial.cancel || trial.rejectAt) {
            Check(FAILED(hr) && !meta.pixels && !meta.width && !meta.height && (!trial.pair || !meta.route) &&
                count == (trial.cancel ? 1 : trial.rejectAt), "borrow_revoke_contract");
            if (trial.rejectAt) Check(hr == E_ACCESSDENIED, "borrow_reject_status");
        } else {
            Check(hr == S_OK && count == (trial.pair ? 2 : 1) && !meta.pixels &&
                meta.bytes == sizeof(meta) && meta.route == first.route && meta.width == first.width &&
                meta.height == first.height && meta.sourceWidth == first.sourceWidth &&
                meta.sourceHeight == first.sourceHeight, "borrow_success_metadata");
        }
        const bool overlap = peer.begin >= holdBegin && peer.begin < holdEnd && holdBegin >= 0;
        const auto finishOffset = overlap ? peer.end - holdEnd : -1;
        log.Row("peer_overlap", round, "B", "Read", trial.name, peer.begin, finishOffset, peer.hr,
            overlap ? 1 : 0, -1, overlap ? (finishOffset <= 0 ? "inside" : "after") : "missed");
        Check(!peer.issue, peer.issue);
        return overlap;
    }
};

template<class Predicate>
void AwaitEvidence(Predicate hasEvidence, Clock::time_point deadline, const char* code) {
    while (!hasEvidence()) {
        if (Clock::now() >= deadline) throw Incomplete{code};
        std::this_thread::sleep_for(5ms);
    }
}

struct Workload {
    Api& api;
    Scene& scene;
    const Report& log;
    PeerReader reader;
    std::vector<std::unique_ptr<WatchRun>> watchers;
    std::vector<std::unique_ptr<BorrowRun>> borrows;

    Workload(Api& a, Scene& s, const Report& l) : api(a), scene(s), log(l), reader(a, s.targets[1], l) {}
    WatchRun& Watch(const Target& t, int round) {
        watchers.push_back(std::make_unique<WatchRun>(api, t, log, round));
        return *watchers.back();
    }
    void Run(int rounds) {
        auto& a = scene.targets[0];
        auto& b = scene.targets[1];
        const auto epoch = Clock::now();
        const auto coverageDeadline = [&] { return std::min(Clock::now() + 3s, log.epoch + 64s); };
        const auto stillWatching = [](WatchRun& w) {
            if (w.returned.load()) {
                w.Drain();
                if (w.issue || w.stray) throw Failure{w.issue ? w.issue : "watch_extra_callback"};
                if (w.lastPlane >= 0) throw Failure{"watch_ended_during_load"};
                throw Incomplete{"watch_ended_early"};
            }
        };
        auto& peer = Watch(b, 0);
        const auto peerProgress = [&](int round, Us after, const char* scenario) {
            const auto post = reader.Read(round, scenario);
            Check(!post.issue, post.issue);
            AwaitEvidence([&] {
                stillWatching(peer);
                return peer.lastPlane > after;
            }, coverageDeadline(), "no_peer_preview_after_primary_termination");
            log.Row("peer_preview_after", round, "B", "Watch", scenario, peer.lastPlane);
        };
        std::array<unsigned, std::size(Trials)> overlaps{};
        Event preCancelled;
        Check(preCancelled.Set(), "pre_cancel_signal");
        for (int round = 1; round <= rounds; ++round) {
            log.Row("round", round, "all", "Run", "mixed", log.At());
            auto& primary = Watch(a, round);
            AwaitEvidence([&] {
                stillWatching(peer);
                stillWatching(primary);
                return peer.lastPlane >= 0 && primary.lastPlane >= 0;
            }, coverageDeadline(), "no_two_active_preview_streams");
            const auto baseline = reader.Read(round, "baseline");
            Check(!baseline.issue, baseline.issue);
            if (round == 1) {
                const auto cancelled = reader.Read(round, "pre_cancel", preCancelled.value);
                Check(!cancelled.issue, cancelled.issue);
            }

            for (size_t i = 0; i < std::size(Trials); ++i) {
                if (Clock::now() > log.epoch + 64s) throw Incomplete{"round_budget"};
                stillWatching(peer);
                stillWatching(primary);
                borrows.push_back(std::make_unique<BorrowRun>(a, reader, log, Trials[i], round));
                const auto& trial = Trials[i];
                overlaps[i] += borrows.back()->Exercise(api) ? 1 : 0;
                if (trial.post) peerProgress(round, borrows.back()->end, trial.post);
            }
            constexpr EndMode ends[] = {EndMode::Stop, EndMode::Reject, EndMode::Cancel};
            const auto how = ends[(round - 1) % std::size(ends)];
            peerProgress(round, primary.Finish(how), Name(how));
            std::this_thread::sleep_until(epoch + 5s * round);
        }
        peer.Finish(EndMode::Cancel);
        for (const auto n : overlaps) if (!n) throw Incomplete{"missing_confirmed_overlap"};
    }

    void Close() {
        for (auto& w : watchers) w->Drain();
        reader.Close();
        for (const auto& target : scene.targets) {
            if (target.Own()) {
                api.close(target.hwnd);
                log.Row("close", 0, target.Name(), "Close", "target", log.At());
            }
        }
        api.close(nullptr);
        if (api.shutdown) api.shutdown();
        Check(api.Unload(), "dll_unload");
        log.Row("close", 0, "all", "Close", "module", log.At());
        scene.Close();
        Check(scene.closed, "fixture_destroy");
        log.Row("close", 0, "all", "Window", "fixture_destroyed", log.At(), -1, S_OK, 2);
        for (const auto& w : watchers)
            Check(!w->stray && !w->issue, w->issue ? w->issue : "watch_extra_callback");
        for (const auto& b : borrows) Check(!b->stray, "borrow_extra_callback");
    }
};
} // namespace

int wmain(int argc, wchar_t** argv) {
    if (argc != 5 || std::wstring_view(argv[1]) != L"--input-desktop") return 2;
    wchar_t* end{};
    const auto rounds = std::wcstol(argv[4], &end, 10);
    if (!end || *end || rounds < 4 || rounds > 12) return 2;
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
    try {
        Report log;
        Deadline deadline;
        try {
            Check(OnInputDesktop(), "not_input_desktop");
            Check(SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2), "dpi_awareness");
            Apartment mta;
            const std::filesystem::path dll(argv[2]);
            Api api(dll);
            api.Load(dll, argv[3]);
            log.Row("abi", 0, "all", "Query", "v2", log.At());
            Scene scene;
            log.Row("fixture", 0, "all", "Window", "bottom_noactivate", log.At(), -1, S_OK, 2);
            Workload test(api, scene, log);
            std::exception_ptr failed;
            try { test.Run(static_cast<int>(rounds)); }
            catch (...) { failed = std::current_exception(); }
            test.Close();
            if (failed) std::rethrow_exception(failed);
            log.Row("result", 0, "all", "Run", "pass", log.At());
            return std::ferror(log.file.get()) ? 1 : 0;
        } catch (const Incomplete& error) {
            log.Row("result", 0, "all", "Run", "incomplete", log.At(), -1, S_OK, -1, -1, error.code);
            return 2;
        } catch (const Failure& error) {
            log.Row("result", 0, "all", "Run", "failed", log.At(), -1, E_FAIL, -1, -1, error.code);
            return 1;
        } catch (...) {
            log.Row("result", 0, "all", "Run", "failed", log.At(), -1, E_FAIL, -1, -1, "unexpected_exception");
            return 1;
        }
    } catch (...) {
        std::fputs("RCG interleave could not initialize its report or watchdog.\n", stderr);
        return 1;
    }
}
