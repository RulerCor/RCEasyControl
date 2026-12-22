#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include "FrameApi.h"
#include "GeometryImage.h"

#include <bcrypt.h>
#include <objbase.h>
#include <roapi.h>

#include <atomic>
#include <bit>
#include <chrono>
#include <cmath>
#include <cstring>
#include <cwchar>
#include <exception>
#include <future>
#include <iomanip>
#include <locale>
#include <memory>
#include <sstream>
#include <string>
#include <thread>
#include <utility>

namespace {
using namespace std::chrono_literals;

static_assert(sizeof(void*) == 8 && sizeof(RcFrameRequest) == 32 &&
    sizeof(RcgRequest) == 56 && sizeof(RcFrameResult) == 48 &&
    sizeof(RcgInfo) == 24 && sizeof(RcgPreviewBox) == 36);

struct Fault { const char* code; HRESULT hr; bool stop; };

void Require(bool ok, const char* code, bool stop = false) {
    if (!ok) throw Fault{code, S_OK, stop};
}

void CheckHr(HRESULT hr, const char* code) {
    if (hr != S_OK) throw Fault{code, hr, false};
}

struct CloseHandleFn {
    void operator()(HANDLE h) const { CloseHandle(h); }
};
using Handle = std::unique_ptr<void, CloseHandleFn>;

Handle Event() {
    Handle event(CreateEventW(nullptr, TRUE, FALSE, nullptr));
    Require(!!event, "event_create", true);
    return event;
}

struct Deadline {
    Handle cancelled = Event();
    Handle done = Event();
    std::thread timer;

    explicit Deadline(DWORD ms) : timer([this, ms] {
        if (WaitForSingleObject(done.get(), ms) != WAIT_OBJECT_0) SetEvent(cancelled.get());
    }) {}
    ~Deadline() {
        SetEvent(done.get());
        timer.join();
    }
    void Check() const {
        Require(WaitForSingleObject(cancelled.get(), 0) == WAIT_TIMEOUT, "deadline", true);
    }
};

std::wstring LocalDll(const wchar_t* argument) {
    const std::wstring input(argument);
    Require(input.size() > 3 && input[1] == L':' && input[2] == L'\\' &&
        input.find(L':', 2) == std::wstring::npos, "dll_absolute_local_path", true);
    const wchar_t drive[]{input[0], L':', L'\\', L'\0'};
    Require(GetDriveTypeW(drive) == DRIVE_FIXED, "dll_fixed_drive", true);
    std::array<wchar_t, 32768> full{};
    const DWORD length = GetFullPathNameW(input.c_str(), static_cast<DWORD>(full.size()), full.data(), nullptr);
    Require(length > 3 && length < full.size(), "dll_normalize_path", true);
    std::wstring path(full.data(), length);
    Require(path.size() > 4 && _wcsicmp(path.c_str() + path.size() - 4, L".dll") == 0,
        "dll_extension", true);
    // Check each prefix before following it. Use a regular file on a local drive.
    for (std::size_t end = path.find(L'\\', 3); ; end = path.find(L'\\', end + 1)) {
        const DWORD attrs = GetFileAttributesW(path.substr(0, end).c_str());
        const bool directory = end != std::wstring::npos;
        Require(attrs != INVALID_FILE_ATTRIBUTES && !(attrs & FILE_ATTRIBUTE_REPARSE_POINT) &&
            !!(attrs & FILE_ATTRIBUTE_DIRECTORY) == directory, "dll_path_attributes", true);
        if (!directory) break;
    }
    return path;
}

std::array<BYTE, 32> ParseSha(const wchar_t* text) {
    Require(std::wcslen(text) == 64, "sha256_required", true);
    const auto digit = [](wchar_t c) {
        if (c >= L'0' && c <= L'9') return c - L'0';
        if (c >= L'A' && c <= L'F') return c - L'A' + 10;
        if (c >= L'a' && c <= L'f') return c - L'a' + 10;
        throw Fault{"sha256_hex", S_OK, true};
    };
    std::array<BYTE, 32> digest{};
    for (std::size_t i = 0; i < digest.size(); ++i)
        digest[i] = static_cast<BYTE>(16 * digit(text[2 * i]) + digit(text[2 * i + 1]));
    return digest;
}

Handle PinDll(const std::wstring& path, const wchar_t* expected, const Deadline& deadline) {
    const auto pin = ParseSha(expected);
    const HANDLE file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr,
        OPEN_EXISTING, FILE_FLAG_SEQUENTIAL_SCAN | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    Require(file != INVALID_HANDLE_VALUE, "dll_open", true);
    Handle held(file);
    BY_HANDLE_FILE_INFORMATION info{};
    Require(GetFileInformationByHandle(file, &info) &&
        !(info.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)),
        "dll_regular_file", true);

    struct Hash {
        BCRYPT_ALG_HANDLE provider{};
        BCRYPT_HASH_HANDLE hash{};
        ~Hash() {
            if (hash) BCryptDestroyHash(hash);
            if (provider) BCryptCloseAlgorithmProvider(provider, 0);
        }
    } state;
    Require(BCryptOpenAlgorithmProvider(&state.provider, BCRYPT_SHA256_ALGORITHM, nullptr, 0) == 0 &&
        BCryptCreateHash(state.provider, &state.hash, nullptr, 0, nullptr, 0, 0) == 0, "sha256_init", true);
    std::array<BYTE, 64 * 1024> chunk{};
    for (;;) {
        deadline.Check();
        DWORD got{};
        Require(ReadFile(file, chunk.data(), static_cast<DWORD>(chunk.size()), &got, nullptr) != FALSE,
            "dll_hash_read", true);
        if (got == 0) break;
        Require(BCryptHashData(state.hash, chunk.data(), got, 0) == 0, "sha256_update", true);
    }
    std::array<BYTE, 32> digest{};
    Require(BCryptFinishHash(state.hash, digest.data(), static_cast<ULONG>(digest.size()), 0) == 0,
        "sha256_finish", true);
    Require(digest == pin, "sha256_mismatch", true);
    return held;
}

struct Apartment {
    Apartment() {
        const HRESULT hr = RoInitialize(RO_INIT_MULTITHREADED);
        if (FAILED(hr)) CheckHr(hr, "winrt_mta");
    }
    ~Apartment() { RoUninitialize(); }
};

struct Module {
    const HMODULE handle;
    explicit Module(const std::wstring& path)
        : handle(LoadLibraryExW(path.c_str(), nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32)) {
        Require(handle != nullptr, "dll_load", true);
    }
    ~Module() { FreeLibrary(handle); }
    template<class Fn> Fn Find(const char* name) const {
        return std::bit_cast<Fn>(GetProcAddress(handle, name));
    }
};

struct Api {
    Module module;
    RcgReadV2Fn read = module.Find<RcgReadV2Fn>("RcgReadV2");
    RcgCloseV2Fn close = module.Find<RcgCloseV2Fn>("RcgCloseV2");
    RcgShutdownV2Fn shutdown = module.Find<RcgShutdownV2Fn>("RcgShutdownV2");
    RcgWatchV2Fn watch = module.Find<RcgWatchV2Fn>("RcgWatchV2");
    RcgWatchBoxV2Fn watchBox = module.Find<RcgWatchBoxV2Fn>("RcgWatchBoxV2");
    RcgPairV2Fn pair = module.Find<RcgPairV2Fn>("RcgPairV2");
    RcgInfo info{};

    explicit Api(const std::wstring& path) : module(path) {
        const auto query = module.Find<RcgQueryV2Fn>("RcgQueryV2");
        Require(query && read && close, "required_exports", true);
        info.bytes = sizeof(info);
        CheckHr(query(&info), "query_v2");
        constexpr UINT required = RcgScale | RcgCrop | RcgCancel | RcgPerWindow;
        Require(info.bytes == sizeof(info) && info.abi == 2 && info.maxTargets > 0 &&
            (info.features & required) == required, "required_abi_v2", true);
    }
    ~Api() {
        close(nullptr);
        if (shutdown) shutdown();
    }
};

constexpr wchar_t FixtureClass[] = L"RcgGeometryFixture";
constexpr UINT Change = WM_APP + 1, Finish = WM_APP + 2;
enum Pattern : WPARAM { ShowA, ShowB, Refresh, SwitchToA, SwitchToB };

struct Surface {
    HDC dc = CreateCompatibleDC(nullptr);
    HBITMAP bitmap{};
    HGDIOBJ previous{};
    void* pixels{};
    int loaded = -1;

    bool Create(Size size) {
        if (!dc) return false;
        BITMAPINFO format{};
        format.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
        format.bmiHeader.biWidth = size.width;
        format.bmiHeader.biHeight = -size.height;
        format.bmiHeader.biPlanes = 1;
        format.bmiHeader.biBitCount = 32;
        format.bmiHeader.biCompression = BI_RGB;
        bitmap = CreateDIBSection(dc, &format, DIB_RGB_COLORS, &pixels, nullptr, 0);
        if (!bitmap || !pixels) return false;
        previous = SelectObject(dc, bitmap);
        return previous != nullptr && previous != HGDI_ERROR;
    }
    ~Surface() {
        if (previous && previous != HGDI_ERROR) SelectObject(dc, previous);
        if (bitmap) DeleteObject(bitmap);
        if (dc) DeleteDC(dc);
    }
    bool Present(HWND window, Size size, int phase, const std::vector<BYTE>& card) {
        if (loaded != phase) {
            std::memcpy(pixels, card.data(), card.size());
            loaded = phase;
        }
        // Submit the complete bitmap, including pixels beyond the monitor.
        SIZE extent{size.width, size.height};
        POINT origin{};
        BLENDFUNCTION blend{AC_SRC_OVER, 0, 255, AC_SRC_ALPHA};
        return UpdateLayeredWindow(window, nullptr, nullptr, &extent, dc, &origin, 0, &blend, ULW_ALPHA) != FALSE;
    }
};

class Fixture {
public:
    const Size size;
    HWND window{};

    Fixture(Size dimensions, unsigned sequence)
        : size(dimensions), cards_{TestCard(size, sequence, false), TestCard(size, sequence + 1, true)} {
        std::promise<HWND> ready;
        auto result = ready.get_future();
        ui_ = std::thread([this, ready = std::move(ready)]() mutable { Ui(ready); });
        try { window = result.get(); }
        catch (...) { ui_.join(); throw; }
    }
    ~Fixture() { Stop(); }

    Image Card(unsigned phase) const {
        return {cards_[phase].data(), size, static_cast<std::size_t>(size.width) * 4};
    }
    bool Owns() const {
        DWORD pid{};
        return window && GetWindowThreadProcessId(window, &pid) == thread_ &&
            pid == GetCurrentProcessId() &&
            GetWindowLongPtrW(window, GWLP_USERDATA) == reinterpret_cast<LONG_PTR>(this);
    }
    void Check() const {
        Require(Owns(), "fixture_identity", true);
        constexpr LONG_PTR styles = WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
        const LONG_PTR ex = GetWindowLongPtrW(window, GWL_EXSTYLE);
        RECT client{}, outer{};
        DWORD affinity{};
        // HWND_BOTTOM was checked on placement. Shell-owned bands can remain below us.
        Require((ex & styles) == styles && !(ex & WS_EX_TOPMOST) &&
            (ex & WS_EX_TRANSPARENT) && (ex & WS_EX_LAYERED) && GetAncestor(window, GA_ROOT) == window &&
            IsWindowVisible(window) && !IsIconic(window) && !activated_ && !paintFailed_ &&
            GetWindowDisplayAffinity(window, &affinity) && affinity == WDA_NONE &&
            GetClientRect(window, &client) && GetWindowRect(window, &outer) &&
            client.right == size.width && client.bottom == size.height &&
            outer.right - outer.left == size.width && outer.bottom - outer.top == size.height,
            "fixture_state", true);
    }
    void Set(Pattern pattern) const {
        Check();
        DWORD_PTR painted{};
        Require(SendMessageTimeoutW(window, Change, pattern, 0, SMTO_BLOCK | SMTO_ABORTIFHUNG,
            750, &painted) && painted, "fixture_repaint", true);
        Check();
    }
    void Close() {
        Stop();
        Require(destroyed_, "fixture_destroy", true);
    }
    static LRESULT CALLBACK Procedure(HWND hwnd, UINT msg, WPARAM w, LPARAM l) {
        if (msg == WM_NCCREATE) {
            const auto* init = reinterpret_cast<const CREATESTRUCTW*>(l);
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(init->lpCreateParams));
        }
        auto* self = reinterpret_cast<Fixture*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
        if (self) {
            switch (msg) {
            case WM_ACTIVATE:
                if (LOWORD(w) != WA_INACTIVE) self->activated_ = true;
                break;
            case WM_SETFOCUS: self->activated_ = true; break;
            case WM_NCHITTEST: return HTTRANSPARENT;
            case WM_MOUSEACTIVATE: return MA_NOACTIVATEANDEAT;
            case WM_POINTERACTIVATE: return PA_NOACTIVATE;
            case WM_GETMINMAXINFO: {
                auto& info = *reinterpret_cast<MINMAXINFO*>(l);
                info.ptMaxTrackSize.x = std::max<LONG>(info.ptMaxTrackSize.x, self->size.width);
                info.ptMaxTrackSize.y = std::max<LONG>(info.ptMaxTrackSize.y, self->size.height);
                return 0;
            }
            case Change:
                if (self->timer_) KillTimer(hwnd, self->timer_);
                self->timer_ = 0;
                if (w == Refresh || w == SwitchToA || w == SwitchToB) {
                    if (!SetTimer(hwnd, w, w == Refresh ? 53 : 20, nullptr)) return 0;
                    self->timer_ = w;
                    return 1;
                }
                self->phase_ = w == ShowB;
                return self->Present(hwnd);
            case WM_TIMER:
                // A queued tick from a previous mode must not change the current phase.
                if (w && w == self->timer_) {
                    if (w != Refresh) self->phase_ = w == SwitchToB;
                    self->Present(hwnd);
                }
                return 0;
            case WM_CLOSE:
            case Finish: PostQuitMessage(0); return 0;
            }
        }
        return DefWindowProcW(hwnd, msg, w, l);
    }

private:
    bool Present(HWND windowToPaint) {
        const bool ok = surface_->Present(windowToPaint, size, static_cast<int>(phase_), cards_[phase_]);
        if (!ok) paintFailed_ = true;
        return ok;
    }
    void Ui(std::promise<HWND>& ready) {
        thread_ = GetCurrentThreadId();
        Surface surface;
        if (!surface.Create(size)) {
            ready.set_exception(std::make_exception_ptr(Fault{"fixture_dib", S_OK, true}));
            return;
        }
        surface_ = &surface;
        const HWND hwnd = CreateWindowExW(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_LAYERED |
            WS_EX_TRANSPARENT, FixtureClass,
            L"RCG Geometry", WS_POPUP, 0, 0, size.width, size.height, nullptr, nullptr,
            GetModuleHandleW(nullptr), this);
        if (!hwnd || !Present(hwnd) || !SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW)) {
            if (hwnd) DestroyWindow(hwnd);
            ready.set_exception(std::make_exception_ptr(Fault{"fixture_create", S_OK, true}));
            return;
        }
        ready.set_value(hwnd);
        MSG message{};
        while (GetMessageW(&message, hwnd, 0, 0) > 0) DispatchMessageW(&message);
        destroyed_ = DestroyWindow(hwnd) != FALSE;
    }
    void Stop() {
        if (!ui_.joinable()) return;
        if (Owns()) PostMessageW(window, Finish, 0, 0);
        ui_.join();
    }

    const std::array<std::vector<BYTE>, 2> cards_;
    std::thread ui_;
    Surface* surface_{}; // Used on the window thread while Ui owns it.
    DWORD thread_{};
    unsigned phase_{};
    UINT_PTR timer_{};
    std::atomic<bool> activated_{false}, paintFailed_{false};
    bool destroyed_{};
};

struct FixtureRegistration {
    const HINSTANCE instance = GetModuleHandleW(nullptr);
    FixtureRegistration() {
        WNDCLASSW wc{};
        wc.lpfnWndProc = Fixture::Procedure;
        wc.hInstance = instance;
        wc.lpszClassName = FixtureClass;
        Require(RegisterClassW(&wc) != 0, "fixture_class", true);
    }
    ~FixtureRegistration() { UnregisterClassW(FixtureClass, instance); }
};

struct Target {
    const Api& api;
    Fixture& fixture;
    bool pending = true;
    ~Target() { if (pending && fixture.Owns()) api.close(fixture.window); }
    void Close() {
        fixture.Check();
        api.close(fixture.window);
        pending = false;
        fixture.Check();
        fixture.Close();
    }
};

struct Row {
    const char* check;
    const char* kind = "correctness";
    const char* status = "pass";
    int cap{};
    Rect rect{};
    Size output{};
    UINT route{};
    std::uint64_t checked{}, mismatches{};
    const char* detail = "";
    HRESULT hr = S_OK;
    const Metrics* metrics{};
};

class Report {
public:
    Report() {
        std::array<wchar_t, 32768> exe{};
        const auto size = GetModuleFileNameW(nullptr, exe.data(), static_cast<DWORD>(exe.size()));
        Require(size && size < exe.size(), "report_path", true);
        std::wstring path(exe.data(), size);
        path.resize(path.find_last_of(L'\\') + 1);
        path += L"geometry.csv";
        const auto file = CreateFileW(path.c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr,
            CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
        Require(file != INVALID_HANDLE_VALUE, "report_create", true);
        file_.reset(file);
        Write("case,source_width,source_height,check,kind,status,cap,left,top,rect_width,rect_height,"
            "output_width,output_height,route,ratio_x,ratio_y,checked,mismatches,mae_rgb,psnr_db,"
            "max_abs_rgb,detail,hresult\r\n");
    }
    void Emit(unsigned index, Size source, const Row& row) const {
        std::ostringstream line;
        line.imbue(std::locale::classic());
        line << index << ',' << source.width << ',' << source.height << ',' << row.check << ','
             << row.kind << ',' << row.status << ',' << row.cap << ',' << row.rect.x << ',' << row.rect.y
             << ',' << row.rect.width << ',' << row.rect.height << ',' << row.output.width << ','
             << row.output.height << ',' << row.route << ',' << std::fixed << std::setprecision(6);
        if (row.output.width > 0 && row.output.height > 0 && std::strcmp(row.kind, "watch_box_bgra") != 0)
            line << double(row.rect.width) / row.output.width << ',' << double(row.rect.height) / row.output.height;
        else line << ',';
        line << ',' << row.checked << ',' << row.mismatches << ',';
        if (const auto* m = row.metrics) {
            line << double(m->absolute) / m->samples << ',';
            if (m->squared) line << 10 * std::log10(255.0 * 255 * m->samples / m->squared);
            else line << "inf";
            line << ',' << m->maximum;
        } else line << ",,";
        line << ',' << row.detail << ",0x" << std::hex << std::uppercase << std::setw(8) << std::setfill('0')
             << static_cast<std::uint32_t>(row.hr) << "\r\n";
        Write(line.str());
    }
private:
    Handle file_;
    void Write(const std::string& line) const {
        DWORD written{};
        Require(WriteFile(file_.get(), line.data(), static_cast<DWORD>(line.size()), &written, nullptr) &&
            written == line.size(), "report_write", true);
    }
};

struct Frame {
    struct Free { void operator()(BYTE* p) const { CoTaskMemFree(p); } };
    RcFrameResult result{};
    std::unique_ptr<BYTE, Free> owned;
};

Image View(const RcFrameResult& p, std::size_t pitch = 0) {
    return {p.pixels, {p.width, p.height}, pitch ? pitch : static_cast<std::size_t>(p.width) * 4};
}

constexpr UINT Route(UINT code) { return 1u << code; }
constexpr UINT PreviewRoutes = Route(RcgScaled) | Route(RcgDirect);

void Shape(const RcFrameResult& p, Size source, Rect region, int cap, UINT routes) {
    Require(p.bytes == sizeof(p) && p.pixels && p.sourceWidth == source.width && p.sourceHeight == source.height,
        "plane_metadata");
    Require(p.route < 32 && (Route(p.route) & routes), "plane_route");
    Require(p.width > 0 && p.height > 0 && p.width <= region.width && p.height <= region.height,
        "plane_bounds");
    const int longSide = std::max(region.width, region.height);
    if (cap == 0 || cap >= longSide) {
        Require(p.width == region.width && p.height == region.height, "plane_exact_size");
    } else {
        Require(p.width == std::max(1, (region.width * cap + longSide / 2) / longSide) &&
            p.height == std::max(1, (region.height * cap + longSide / 2) / longSide),
            "plane_scale_geometry");
    }
}

struct Box { const char* name; Rect rect; };

std::array<Box, 8> Boxes(Size s) {
    return {{{"top_row", {0, 0, s.width, 1}}, {"bottom_row", {0, s.height - 1, s.width, 1}},
        {"left_column", {0, 0, 1, s.height}}, {"right_column", {s.width - 1, 0, 1, s.height}},
        {"corner_pixel", {s.width - 1, s.height - 1, 1, 1}},
        {"center_row", {s.width / 3, s.height / 2, s.width / 3, 1}},
        {"center_column", {s.width / 2, s.height / 3, 1, s.height / 3}},
        {"center_box", {s.width / 2 - 3, s.height / 2 - 2, 7, 5}}}};
}

std::uint64_t ExactErrors(Image a, Image b) {
    std::uint64_t bad{};
    for (int y = 0; y < a.size.height; ++y)
        for (int x = 0; x < a.size.width; ++x) bad += !SameRgb(a.At(x, y), b.At(x, y));
    return bad;
}

struct Snapshot {
    RcFrameResult meta{};
    std::vector<BYTE> bytes;
    void Copy(const RcFrameResult& p, std::size_t pitch) {
        meta = p;
        meta.pixels = nullptr;
        const auto row = static_cast<std::size_t>(p.width) * 4;
        Require(pitch >= row && pitch <= 131072, "borrowed_pitch");
        bytes.resize(row * p.height);
        for (int y = 0; y < p.height; ++y)
            std::memcpy(bytes.data() + y * row, p.pixels + y * pitch, row);
    }
    Image Get() const { return {bytes.data(), {meta.width, meta.height}, static_cast<std::size_t>(meta.width) * 4}; }
};

struct State {
    const Report& report;
    bool failed{}, incomplete{};
};

struct Case {
    unsigned index;
    State& state;
    const Api& api;
    const Deadline& deadline;
    Fixture& fixture;
    const Size size = fixture.size;
    Row where{"fixture"};

    void Guard() const { deadline.Check(); fixture.Check(); }
    void Emit(Row row) const { state.report.Emit(index, size, row); }
    void Verdict(Row row, std::uint64_t count, std::uint64_t bad, const char* detail = "") {
        row.status = bad ? "fail" : "pass";
        row.checked = count;
        row.mismatches = bad;
        row.detail = detail;
        Emit(row);
        state.failed |= bad != 0;
    }
    void Missing(Row row, const char* detail) {
        row.status = "incomplete";
        row.detail = detail;
        Emit(row);
        state.incomplete = true;
    }
    template<class Check> void Attempt(Row row, Check check) {
        where = row;
        try {
            check();
        } catch (const Fault& error) {
            if (error.stop) throw;
            where.status = "fail";
            where.detail = error.code;
            where.hr = error.hr;
            Emit(where);
            state.failed = true;
        }
    }
    RcgRequest Request(UINT flags, int cap) const {
        RcgRequest q{};
        q.frame = {sizeof(q), flags, fixture.window, GetCurrentProcessId(),
            static_cast<UINT>(cap ? cap : std::max(size.width, size.height)), deadline.cancelled.get()};
        return q;
    }
    Frame Read(UINT flags, Rect region, int cap, UINT routes, bool crop = false) {
        auto q = Request(flags, cap);
        if (crop) {
            q.expectedWidth = size.width;
            q.expectedHeight = size.height;
            q.left = region.x; q.top = region.y;
            q.width = region.width; q.height = region.height;
        }
        Frame frame;
        frame.result.bytes = sizeof(frame.result);
        Guard();
        const auto hr = api.read(&q, &frame.result);
        if (hr == S_OK) frame.owned.reset(frame.result.pixels);
        Guard();
        CheckHr(hr, "read_v2");
        Shape(frame.result, size, region, cap, routes);
        return frame;
    }
    void Quality(Row row, Image source, Image output, bool sequenceOk = true) {
        Guard();
        const auto error = AreaError(source, output);
        Guard();
        row.kind = "quality";
        row.status = sequenceOk ? "measured" : "diagnostic";
        if (!sequenceOk) row.detail = "sequence_mismatch";
        row.metrics = &error;
        row.checked = error.samples;
        if (sequenceOk && error.maximum > 2) {
            row.detail = "area_reference_error_above_two";
            row.status = "fail";
            state.failed = true;
        }
        Emit(row);
    }
    bool Marker(Row row, Image output) {
        std::uint64_t total{}, bad{};
        // The outer quarters are far from the central phase transition in green.
        for (int y = 0; y < output.size.height; ++y) {
            for (int x = 0; x < output.size.width; ++x) {
                if (x >= output.size.width / 4 && x < 3 * output.size.width / 4) continue;
                const bool high = x >= output.size.width / 2;
                bad += (output.At(x, y)[1] >= 128) != high;
                ++total;
            }
        }
        row.kind = "preview_sequence";
        Verdict(row, total, bad, "outer_quarters");
        return bad == 0;
    }
};

struct WatchCapture {
    Case& test;
    Rect region;
    int scale;
    UINT routes;
    const DWORD thread = GetCurrentThreadId();
    Snapshot image;
    std::exception_ptr failure;
    std::atomic<bool> wrongThread{false};

    static HRESULT WINAPI Preview(const RcFrameResult* plane, void* context) noexcept {
        auto& self = *static_cast<WatchCapture*>(context);
        if (GetCurrentThreadId() != self.thread) {
            self.wrongThread = true;
            return E_UNEXPECTED;
        }
        try {
            self.test.Guard();
            Require(self.image.bytes.empty(), "watch_callback_after_stop");
            if (!plane) return S_OK;
            Shape(*plane, self.test.size, self.region, self.scale, self.routes);
            self.image.Copy(*plane, static_cast<std::size_t>(plane->width) * 4);
            return S_FALSE;
        } catch (...) {
            self.failure = std::current_exception();
            return E_ABORT;
        }
    }
};

Snapshot Watch(Case& test, int cap, Rect sample, const RcgPreviewBox* box = nullptr) {
    WatchCapture capture{test, sample, box ? 0 : cap, box ? Route(RcgPreviewTile) : PreviewRoutes,
        GetCurrentThreadId(), {}, {}};
    const auto q = test.Request(RcFrameBurst, cap);  // Whole-source geometry fields remain zero.
    test.Guard();
    const HRESULT hr = box ? test.api.watchBox(&q, box, 33, 1000, WatchCapture::Preview, &capture) :
        test.api.watch(&q, 33, 1000, WatchCapture::Preview, &capture);
    test.Guard();
    if (capture.failure) std::rethrow_exception(capture.failure);
    Require(!capture.wrongThread, "watch_callback_thread");
    if (FAILED(hr)) CheckHr(hr, box ? "watch_box_v2" : "watch_v2");
    Require(!capture.image.bytes.empty(), "watch_no_plane");
    return std::move(capture.image);
}

void CheckBoxes(Case& test, Image source, int cap) {
    const auto whole = Whole(test.size);
    const auto full = Watch(test, cap, whole);
    const Image preview = full.Get();
    test.where.output = preview.size;
    test.where.route = full.meta.route;
    const bool sequenceOk = test.Marker(test.where, preview);
    test.Quality(test.where, source, preview, sequenceOk);
    if (!sequenceOk) {
        test.Missing({"watch_boxes", "watch_box_bgra", "incomplete", cap}, "full_watch_sequence_mismatch");
        return;
    }
    for (const auto& [name, r] : Boxes(preview.size)) {
        test.Attempt({name, "watch_box_bgra", "pass", cap, r}, [&] {
            const RcgPreviewBox box{sizeof(RcgPreviewBox), UINT(test.size.width), UINT(test.size.height),
                UINT(preview.size.width), UINT(preview.size.height), UINT(r.x), UINT(r.y), UINT(r.width), UINT(r.height)};
            const auto tile = Watch(test, cap, r, &box);
            const auto expected = preview.Crop(r);
            const auto actual = tile.Get();
            std::uint64_t bad{};
            for (int y = 0; y < r.height; ++y) {
                const auto* row = actual.At(0, y);
                const auto* want = expected.At(0, y);
                for (int i = 0; i < 4 * r.width; ++i) bad += row[i] != want[i];
            }
            test.where.output = {r.width, r.height};
            test.where.route = tile.meta.route;
            test.Verdict(test.where, std::uint64_t(r.width) * r.height * 4, bad, "full_watch_grid");
        });
    }
}

struct PairCapture {
    Case& test;
    int cap;
    const DWORD thread = GetCurrentThreadId();
    Snapshot preview;
    std::exception_ptr failure;
    int count{};
    std::uint64_t exactBad{};
    std::atomic<bool> wrongThread{false};

    static HRESULT WINAPI Copy(const RcFrameResult* p, UINT pitch, void* context) noexcept {
        auto& self = *static_cast<PairCapture*>(context);
        if (GetCurrentThreadId() != self.thread) {
            self.wrongThread = true;
            return E_UNEXPECTED;
        }
        try {
            self.test.Guard();
            const auto size = self.test.size;
            Require(p && (self.count == 0 || self.count == 1), "pair_callback_count");
            if (++self.count == 1) {
                Shape(*p, size, Whole(size), 0, Route(RcgFull));
                Require(pitch >= static_cast<UINT>(size.width) * 4 && pitch <= 131072, "pair_exact_pitch");
                self.exactBad = ExactErrors(View(*p, pitch), self.test.fixture.Card(0));
                self.test.fixture.Set(ShowB);
                std::this_thread::sleep_for(80ms);
                self.test.Guard();
            } else {
                Shape(*p, size, Whole(size), self.cap, PreviewRoutes);
                self.preview.Copy(*p, pitch);
            }
            return S_OK;
        } catch (...) {
            self.failure = std::current_exception();
            return E_ABORT;
        }
    }
};

void CheckPair(Case& test, Image source, int cap) {
    PairCapture capture{test, cap, GetCurrentThreadId(), {}, {}, 0, 0};
    auto q = test.Request(RcFrameExact, cap);
    RcFrameResult metadata{};
    metadata.bytes = sizeof(metadata);
    test.Guard();
    const auto hr = test.api.pair(&q, &metadata, PairCapture::Copy, &capture);
    test.Guard();
    if (capture.failure) std::rethrow_exception(capture.failure);
    Require(!capture.wrongThread, "pair_callback_thread");
    CheckHr(hr, "pair_v2");
    Require(capture.count == 2 && !metadata.pixels && metadata.bytes == sizeof(metadata) &&
        metadata.route == RcgFull && metadata.width == test.size.width && metadata.height == test.size.height &&
        metadata.sourceWidth == test.size.width && metadata.sourceHeight == test.size.height, "pair_metadata");
    auto exact = test.where;
    exact.check = "pair_exact";
    exact.output = test.size;
    exact.route = metadata.route;
    test.Verdict(exact, std::uint64_t(test.size.width) * test.size.height, capture.exactBad, "sequence_a");
    const auto preview = capture.preview.Get();
    test.where.output = preview.size;
    test.where.route = capture.preview.meta.route;
    const bool sequenceOk = test.Marker(test.where, preview);
    if (!capture.exactBad) test.Quality(test.where, source, preview, sequenceOk);

    test.Attempt({"pair_repaint", "exact_rgb", "pass", 0, Whole(test.size)}, [&] {
        for (int attempt = 0; attempt < 3; ++attempt) {
            const auto updated = test.Read(RcFrameExact, Whole(test.size), 0, Route(RcgFull));
            test.where.output = test.size;
            test.where.route = updated.result.route;
            const auto out = View(updated.result);
            const auto bad = ExactErrors(out, test.fixture.Card(1));
            if (!bad || ExactErrors(out, test.fixture.Card(0))) {
                test.Verdict(test.where, std::uint64_t(test.size.width) * test.size.height, bad, "sequence_b");
                return;
            }
            test.fixture.Set(ShowB);
            std::this_thread::sleep_for(45ms);
        }
        test.Missing(test.where, "sequence_b_not_observed");
    });
}

void CheckTransitions(Case& test) {
    test.where = {"tear_exact", "correctness", "pass", 0, Whole(test.size), test.size, RcgFull};
    // Alternate settled reads with reads started while a single phase change is pending.
    // Hold each new phase until the next change so a slow compositor cannot alias the flips.
    constexpr std::array<Pattern, 8> phases{
        ShowA, SwitchToB, ShowB, SwitchToA, ShowA, SwitchToB, ShowB, SwitchToA};
    unsigned seenA{}, seenB{};
    for (const auto phase : phases) {
        test.Guard();
        test.fixture.Set(phase);
        if (phase == ShowA || phase == ShowB) {
            test.fixture.Set(Refresh);
            std::this_thread::sleep_for(150ms);
        }
        const auto frame = test.Read(RcFrameExact | RcFrameBurst, Whole(test.size), 0, Route(RcgFull));
        const auto out = View(frame.result);
        const auto a = test.fixture.Card(0);
        const auto b = test.fixture.Card(1);
        std::uint64_t hitsA{}, hitsB{}, other{};
        for (int y = 0; y < test.size.height; ++y) {
            for (int x = 0; x < test.size.width; ++x) {
                const auto* p = out.At(x, y);
                if (SameRgb(p, a.At(x, y))) ++hitsA;
                else if (SameRgb(p, b.At(x, y))) ++hitsB;
                else ++other;
            }
        }
        const bool mixed = hitsA && hitsB;
        seenA += hitsA && !hitsB && !other;
        seenB += hitsB && !hitsA && !other;
        const char* detail = mixed ? "mixed_sequences" :
            other ? "unknown_pixels" : hitsA ? "sequence_a" : "sequence_b";
        test.Verdict(test.where, hitsA + hitsB + other, other + std::min(hitsA, hitsB), detail);
    }
    test.fixture.Set(ShowA);
    if (!seenA || !seenB) test.Missing({"tear_phase_coverage"}, "both_sequences_required");
}

struct Spec { Size size; std::array<int, 2> caps; };
constexpr std::array<Spec, 15> Matrix{{
    {{257, 193}, {191, 129}}, {{321, 239}, {197, 151}}, {{239, 353}, {217, 129}},
    {{511, 287}, {383, 167}}, {{639, 359}, {383, 131}}, {{721, 481}, {511, 193}},
    {{901, 637}, {577, 256}}, {{1023, 769}, {701, 223}}, {{1365, 767}, {853, 239}},
    {{1919, 1079}, {1001, 257}}, {{2559, 1439}, {1153, 257}},
    {{2112, 187}, {1440, 768}}, {{187, 2112}, {768, 1440}},
    {{3840, 2160}, {1440, 256}}, {{4160, 1441}, {1279, 256}}
}};

void Verify(Case& test, const Spec& spec) {
    const auto s = spec.size;
    const auto whole = Whole(s);
    test.fixture.Set(Refresh);
    // Allow several compositor refreshes after the first complete synthetic paint.
    std::this_thread::sleep_for(150ms);
    test.where = {"full_exact", "exact_rgb", "pass", 0, whole};
    const auto full = test.Read(RcFrameExact | RcFrameBurst, whole, 0, Route(RcgFull));
    const auto source = View(full.result);
    const auto fullBad = ExactErrors(source, test.fixture.Card(0));
    test.where.output = source.size;
    test.where.route = full.result.route;
    test.Verdict(test.where, std::uint64_t(s.width) * s.height, fullBad, "sequence_a");
    if (fullBad) {
        test.Missing({"exact_reference_dependents"}, "full_exact_mismatch");
        CheckTransitions(test);
        return;
    }

    for (const auto& [name, r] : Boxes(s)) {
        test.Attempt({name, "crop_exact_rgb", "pass", 0, r}, [&] {
            const auto crop = test.Read(RcFrameExact | RcFrameBurst, r, 0, Route(RcgRegion), true);
            test.where.output = {r.width, r.height};
            test.where.route = crop.result.route;
            test.Verdict(test.where, std::uint64_t(r.width) * r.height,
                ExactErrors(View(crop.result), source.Crop(r)));
        });
    }
    const Rect interior{s.width / 7 + 1, s.height / 9 + 1, s.width * 2 / 3 - 1, s.height * 2 / 3 - 1};
    const Rect thin{s.width - 1, 0, 1, s.height};
    for (const auto& r : {interior, thin}) {
        const int cap = std::max(128, std::max(r.width, r.height) * 3 / 5);
        test.Attempt({"crop_scaled", "correctness", "pass", cap, r}, [&] {
            const auto crop = test.Read(RcFrameBurst, r, cap, Route(RcgRegionScaled), true);
            const auto out = View(crop.result);
            test.where.output = out.size;
            test.where.route = crop.result.route;
            test.Verdict(test.where, 0, 0, "route_and_geometry");
            test.Quality(test.where, source.Crop(r), out);
        });
    }

    const auto features = test.api.info.features;
    const bool boxes = (features & (RcgWatch | RcgWatchBox)) == (RcgWatch | RcgWatchBox);
    if (!boxes) test.Missing({"watch_box_bgra"}, "watch_features_absent");
    for (const int cap : spec.caps) {
        test.Attempt({"read_preview", "correctness", "pass", cap, whole}, [&] {
            const auto scaled = test.Read(RcFrameBurst, whole, cap, PreviewRoutes);
            const auto out = View(scaled.result);
            test.where.output = out.size;
            test.where.route = scaled.result.route;
            const bool sequenceOk = test.Marker(test.where, out);
            test.Quality(test.where, source, out, sequenceOk);
        });
        if (boxes) {
            test.Attempt({"watch_full", "correctness", "pass", cap, whole}, [&] {
                CheckBoxes(test, source, cap);
            });
        }
    }

    if (features & RcgPair) {
        test.Attempt({"pair", "correctness", "pass", spec.caps[1], whole}, [&] {
            CheckPair(test, source, spec.caps[1]);
        });
    } else {
        test.Emit({"pair", "correctness", "skipped", spec.caps[1], whole, {}, 0, 0, 0, "optional_feature_absent"});
    }
    CheckTransitions(test);
}

void Run(const std::wstring& path, const wchar_t* pin, DWORD ms, State& state) {
    Deadline deadline(ms);
    const auto verified = PinDll(path, pin, deadline);
    Require(SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2) != FALSE,
        "physical_pixel_dpi", true);
    Apartment apartment;
    Api api(path);
    const auto features = api.info.features;
    Require((!(features & RcgWatch) || api.watch) && (!(features & RcgWatchBox) || api.watchBox) &&
        (!(features & RcgPair) || api.pair), "advertised_export_missing", true);
    FixtureRegistration windowClass;
    for (unsigned i = 0; i < Matrix.size(); ++i) {
        deadline.Check();
        const auto& spec = Matrix[i];
        const auto s = spec.size;
        if (UINT(std::max(s.width, s.height)) > api.info.maxSide ||
                std::uint64_t(s.width) * s.height > api.info.maxPixels) {
            state.incomplete = true;
            state.report.Emit(i + 1, s, {"case", "correctness", "incomplete", 0, Whole(s),
                {}, 0, 0, 0, "abi_size_limit"});
            continue;
        }
        Fixture fixture(s, 2 * (i + 1));
        Target target{api, fixture};
        Case test{i + 1, state, api, deadline, fixture};
        test.Attempt({"fixture"}, [&] {
            Verify(test, spec);
        });
        target.Close();
        test.Emit({"window_close"});
        deadline.Check();
    }
}
} // namespace

int wmain(int argc, wchar_t** argv) {
    // This check precedes report creation, loading and all GUI operations.
    if (argc != 5 || std::wcscmp(argv[1], L"--input-desktop") != 0) return 2;
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
    try {
        Report report;
        State state{report};
        try {
            wchar_t* end{};
            const auto ms = std::wcstoul(argv[4], &end, 10);
            Require(end != argv[4] && !*end && ms >= 10000 && ms <= 595000, "deadline_arg", true);
            Run(LocalDll(argv[2]), argv[3], ms, state);
        } catch (const Fault& e) {
            report.Emit(0, {}, {"run", "correctness", "fail", 0, {}, {}, 0, 0, 0, e.code, e.hr});
            state.failed = true;
        } catch (...) {
            report.Emit(0, {}, {"run", "correctness", "fail", 0, {}, {}, 0, 0, 0, "host_exception"});
            state.failed = true;
        }
        report.Emit(0, {}, {"suite", "correctness", state.failed ? "fail" : state.incomplete ? "incomplete" : "pass"});
        return state.failed ? 1 : state.incomplete ? 2 : 0;
    } catch (...) {
        return 1;
    }
}
