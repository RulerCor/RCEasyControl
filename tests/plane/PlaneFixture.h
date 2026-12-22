#pragma once

#include "PlaneRuntime.h"

#include <algorithm>
#include <atomic>
#include <future>
#include <utility>

namespace plane {

struct Size { int width, height; };
struct Region { int left, top, width, height; };
struct Scene {
    const char* name;
    Size source, preview;
    int firstSequence;

    Region Area(bool box) const {
        if (box) return {preview.width - 79, preview.height - 81, 79, 81};
        return {0, 0, preview.width, preview.height};
    }
    RcgPreviewBox Box() const {
        const auto box = Area(true);
        return {sizeof(RcgPreviewBox), UINT(source.width), UINT(source.height), UINT(preview.width),
            UINT(preview.height), UINT(box.left), UINT(box.top), UINT(box.width), UINT(box.height)};
    }
    bool Scaled() const { return source.width != preview.width || source.height != preview.height; }
};

inline constexpr UINT MaxSide = 1440;
inline constexpr std::array Scenes{
    Scene{"uhd", {3840, 2160}, {1440, 810}, 1},
    Scene{"odd", {1439, 809}, {1439, 809}, 3}
};

struct Pixel { BYTE blue, green, red, alpha; };
static_assert(sizeof(Pixel) == 4);

inline BYTE Green(int sequence) { return static_cast<BYTE>(31 + 47 * sequence); }

inline Pixel Pattern(const Scene& scene, int x, int y, int sequence) {
    const int cellX = x / 32, cellY = y / 32;
    const int edge = scene.Scaled() ? 16 : 1;
    const int blue = (37 + 47 * cellX + 29 * cellY) ^ (x >= scene.source.width - edge ? 0xA5 : 0);
    const int red = (61 + 19 * cellX + 83 * cellY) ^ (y >= scene.source.height - edge ? 0x6B : 0);
    return {static_cast<BYTE>(blue), Green(sequence), static_cast<BYTE>(red), 255};
}

class Surface {
public:
    void Create(const Scene& scene, int phase) {
        dc_ = CreateCompatibleDC(nullptr);
        Require(dc_ != nullptr, "fixture_dc", 2);
        BITMAPINFO format{};
        format.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
        format.bmiHeader.biWidth = scene.source.width;
        format.bmiHeader.biHeight = -scene.source.height;
        format.bmiHeader.biPlanes = 1;
        format.bmiHeader.biBitCount = 32;
        format.bmiHeader.biCompression = BI_RGB;
        void* memory{};
        bitmap_ = CreateDIBSection(dc_, &format, DIB_RGB_COLORS, &memory, nullptr, 0);
        Require(bitmap_ && memory, "fixture_dib", 2);
        previous_ = SelectObject(dc_, bitmap_);
        Require(previous_ && previous_ != HGDI_ERROR, "fixture_select_dib", 2);
        auto* pixel = static_cast<Pixel*>(memory);
        for (int y = 0; y < scene.source.height; ++y) {
            for (int x = 0; x < scene.source.width; ++x) {
                *pixel++ = Pattern(scene, x, y, scene.firstSequence + phase);
            }
        }
    }

    bool Present(HWND window, Size size) const {
        POINT origin{};
        SIZE extent{size.width, size.height};
        BLENDFUNCTION blend{AC_SRC_OVER, 0, 255, AC_SRC_ALPHA};
        return UpdateLayeredWindow(window, nullptr, nullptr, &extent, dc_, &origin, 0, &blend, ULW_ALPHA) != FALSE;
    }

    ~Surface() {
        if (previous_ && previous_ != HGDI_ERROR) SelectObject(dc_, previous_);
        if (bitmap_) DeleteObject(bitmap_);
        if (dc_) DeleteDC(dc_);
    }

private:
    HDC dc_{};
    HBITMAP bitmap_{};
    HGDIOBJ previous_{};
};

class Fixture {
public:
    static constexpr int Alternate = 2;

    Fixture() {
        std::promise<HWND> ready;
        auto result = ready.get_future();
        thread_ = std::thread([this, ready = std::move(ready)]() mutable { Ui(ready); });
        try { window_ = result.get(); }
        catch (...) { thread_.join(); throw; }
    }
    ~Fixture() { Stop(); }

    HWND Window() const { return window_; }

    // Submission times for the fixture's own two cards, distinct from capture time.
    using Stamps = std::array<Microseconds, 2>;
    Stamps Submissions(size_t scene) const noexcept {
        return {submitted_[scene][0].load(), submitted_[scene][1].load()};
    }

    bool Owns() const {
        DWORD process{};
        return window_ && GetWindowThreadProcessId(window_, &process) == uiThread_ &&
            process == GetCurrentProcessId() &&
            GetWindowLongPtrW(window_, GWLP_USERDATA) == reinterpret_cast<LONG_PTR>(this);
    }

    bool Valid(const Scene& scene) const {
        if (!Owns() || !OnInputDesktop() || activated_ || paintFailed_) return false;
        const auto ex = GetWindowLongPtrW(window_, GWL_EXSTYLE);
        constexpr auto required = WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_TRANSPARENT;
        RECT client{}, outer{};
        DWORD affinity{};
        return (ex & required) == required && !(ex & WS_EX_TOPMOST) && !IsWindowEnabled(window_) &&
            GetAncestor(window_, GA_ROOT) == window_ &&
            IsWindowVisible(window_) && !IsIconic(window_) &&
            GetWindowDisplayAffinity(window_, &affinity) && affinity == WDA_NONE &&
            GetClientRect(window_, &client) && GetWindowRect(window_, &outer) &&
            client.right == scene.source.width && client.bottom == scene.source.height &&
            outer.right - outer.left == scene.source.width && outer.bottom - outer.top == scene.source.height;
    }

    void Set(size_t scene, int mode) const {
        Require(Owns() && OnInputDesktop(), "fixture_authorization", 2);
        DWORD_PTR result{};
        Require(SendMessageTimeoutW(window_, Change, scene, mode, SMTO_BLOCK | SMTO_ABORTIFHUNG, 1500, &result) &&
            result, "fixture_present_or_resize", 2);
        Require(Valid(Scenes[scene]), "fixture_state_after_present", 2);
    }

    bool Stop() {
        if (!thread_.joinable()) return destroyed_;
        if (Owns() && !PostMessageW(window_, Finish, 0, 0)) PostThreadMessageW(uiThread_, WM_QUIT, 0, 0);
        thread_.join();
        return destroyed_;
    }

private:
    static constexpr wchar_t ClassName[] = L"RcgPlaneTestFixture";
    static constexpr UINT Change = WM_APP + 1, Finish = WM_APP + 2;
    static constexpr UINT_PTR Refresh = 1;

    static LRESULT CALLBACK Procedure(HWND window, UINT message, WPARAM w, LPARAM l) {
        if (message == WM_NCCREATE) {
            const auto* create = reinterpret_cast<const CREATESTRUCTW*>(l);
            SetWindowLongPtrW(window, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(create->lpCreateParams));
        }
        auto* self = reinterpret_cast<Fixture*>(GetWindowLongPtrW(window, GWLP_USERDATA));
        if (!self) return DefWindowProcW(window, message, w, l);
        switch (message) {
            case WM_ACTIVATE:
                if (LOWORD(w) != WA_INACTIVE) self->activated_ = true;
                return 0;
            case WM_SETFOCUS: self->activated_ = true; return 0;
            case WM_NCHITTEST: return HTTRANSPARENT;
            case WM_MOUSEACTIVATE: return MA_NOACTIVATEANDEAT;
            case WM_POINTERACTIVATE: return PA_NOACTIVATE;
            case WM_GETMINMAXINFO: {
                auto& limit = *reinterpret_cast<MINMAXINFO*>(l);
                limit.ptMaxTrackSize.x = (std::max)(limit.ptMaxTrackSize.x, LONG(Scenes[0].source.width));
                limit.ptMaxTrackSize.y = (std::max)(limit.ptMaxTrackSize.y, LONG(Scenes[0].source.height));
                return 0;
            }
            case Change:
                if (w >= Scenes.size() || l < 0 || l > Alternate) return 0;
                self->scene_ = w;
                self->alternate_ = l == Alternate;
                self->phase_ = self->alternate_ ? 0 : static_cast<int>(l);
                KillTimer(window, Refresh);
                return self->Present(window) && self->Place(window) && SetTimer(window, Refresh, 71, nullptr);
            case WM_TIMER:
                if (w == Refresh) {
                    if (self->alternate_) self->phase_ ^= 1;
                    self->Present(window);
                }
                return 0;
            case WM_CLOSE: return 0;
            case Finish: PostQuitMessage(0); return 0;
        }
        return DefWindowProcW(window, message, w, l);
    }

    bool Present(HWND window) {
        const bool ok = surfaces_[scene_][phase_].Present(window, Scenes[scene_].source);
        if (ok) submitted_[scene_][phase_] = Us(Clock::now().time_since_epoch());
        else paintFailed_ = true;
        return ok;
    }

    static bool Place(HWND window) {
        return SetWindowPos(window, HWND_BOTTOM, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW) != FALSE;
    }

    void Ui(std::promise<HWND>& ready) {
        uiThread_ = GetCurrentThreadId();
        const auto instance = GetModuleHandleW(nullptr);
        WNDCLASSW wc{};
        wc.lpfnWndProc = Procedure;
        wc.hInstance = instance;
        wc.lpszClassName = ClassName;
        ATOM registered{};
        HWND window{};
        try {
            Require(OnInputDesktop(), "fixture_input_desktop", 2);
            for (size_t scene = 0; scene < Scenes.size(); ++scene) {
                for (int phase = 0; phase < 2; ++phase) surfaces_[scene][phase].Create(Scenes[scene], phase);
            }
            registered = RegisterClassW(&wc);
            Require(registered != 0, "fixture_register", 2);
            window = CreateWindowExW(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_TRANSPARENT,
                ClassName, L"RCG Plane Test", WS_POPUP | WS_DISABLED, 0, 0, Scenes[0].source.width,
                Scenes[0].source.height, nullptr, nullptr, instance, this);
            Require(window && Present(window) && Place(window), "fixture_create", 2);
            ready.set_value(window);
        } catch (...) {
            if (window) DestroyWindow(window);
            if (registered) UnregisterClassW(ClassName, instance);
            ready.set_exception(std::current_exception());
            return;
        }
        MSG message{};
        while (GetMessageW(&message, window, 0, 0) > 0) DispatchMessageW(&message);
        KillTimer(window, Refresh);
        destroyed_ = DestroyWindow(window) != FALSE;
        UnregisterClassW(ClassName, instance);
    }

    std::array<std::array<Surface, 2>, Scenes.size()> surfaces_;
    std::array<std::array<std::atomic<Microseconds>, 2>, Scenes.size()> submitted_{};
    std::thread thread_;
    HWND window_{};
    DWORD uiThread_{};
    size_t scene_{};
    int phase_{};
    bool alternate_{};
    std::atomic<bool> activated_{false}, paintFailed_{false};
    bool destroyed_{};
};
} // namespace plane
