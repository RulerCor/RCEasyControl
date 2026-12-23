#define NOMINMAX
#include <windows.h>
#include <dwmapi.h>
#include <objbase.h>
#include <roapi.h>
#include <algorithm>
#include <chrono>
#include <climits>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <future>
#include <memory>
#include <stdexcept>
#include <thread>
#include <utility>
#include <vector>

extern "C" __declspec(dllimport) HRESULT WINAPI Take(HWND, BYTE**, int*, int*) noexcept;
extern "C" __declspec(dllimport) HRESULT WINAPI TakeRegion(HWND, int, int, int, int, int, int, BYTE**) noexcept;
extern "C" __declspec(dllimport) void WINAPI RcReleaseCapture() noexcept;
extern "C" __declspec(dllimport) void WINAPI RcShutdownCapture() noexcept;

using Pixels = std::unique_ptr<BYTE, decltype(&CoTaskMemFree)>;
struct Box { int left, top, width, height; };
struct Frame { Pixels pixels; int width, height; };

void Check(bool ok, const char* label) {
    if (!ok) throw std::runtime_error(label);
}

void Expect(HRESULT expected, HRESULT actual, const char* label) {
    if (expected == actual) return;
    std::fprintf(stderr, "%s: expected 0x%08lX, got 0x%08lX\n", label,
        static_cast<unsigned long>(expected), static_cast<unsigned long>(actual));
    throw std::runtime_error(label);
}

DWORD Color(int x, int y, int revision) {
    const DWORD blue = (x * 13 + y * 3 + revision * 29) & 255;
    const DWORD green = (x * 7 + y * 11 + revision * 17) & 255;
    const DWORD red = (x * 5 + y * 31 + revision * 67) & 255;
    return blue | (green << 8) | (red << 16) | 0xFF000000;
}

struct Scene {
    int width = 1, height = 1;
    std::vector<DWORD> colors{0xFF000000};
};

class FixtureWindow {
    static constexpr UINT ShowScene = WM_APP + 1;
    static constexpr wchar_t ClassName[] = L"RCEasyControl.TakeRegionChecks";
    HWND window = nullptr;
    Scene scene;
    std::thread worker;

    static LRESULT CALLBACK OnMessage(HWND hwnd, UINT message, WPARAM w, LPARAM l) {
        if (message == WM_NCCREATE) {
            const auto create = reinterpret_cast<const CREATESTRUCTW*>(l);
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(create->lpCreateParams));
        }
        const auto self = reinterpret_cast<FixtureWindow*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
        if (message == ShowScene) {
            self->scene = std::move(*reinterpret_cast<Scene*>(l));
            const auto& scene = self->scene;
            if (!SetWindowPos(hwnd, HWND_TOPMOST, 16, 16, scene.width, scene.height,
                SWP_NOACTIVATE | SWP_SHOWWINDOW)) return FALSE;
            return RedrawWindow(hwnd, nullptr, nullptr, RDW_INVALIDATE | RDW_UPDATENOW) && GdiFlush();
        }
        if (message == WM_PAINT) {
            PAINTSTRUCT paint{};
            const HDC dc = BeginPaint(hwnd, &paint);
            const auto& scene = self->scene;
            BITMAPINFO bitmap{};
            bitmap.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
            bitmap.bmiHeader.biWidth = scene.width;
            bitmap.bmiHeader.biHeight = -scene.height;
            bitmap.bmiHeader.biPlanes = 1;
            bitmap.bmiHeader.biBitCount = 32;
            SetDIBitsToDevice(dc, 0, 0, scene.width, scene.height, 0, 0, 0, scene.height,
                scene.colors.data(), &bitmap, DIB_RGB_COLORS);
            EndPaint(hwnd, &paint);
            return 0;
        }
        if (message == WM_DESTROY) PostQuitMessage(0);
        return DefWindowProcW(hwnd, message, w, l);
    }

public:
    FixtureWindow() {
        WNDCLASSW type{};
        type.lpfnWndProc = OnMessage;
        type.hInstance = GetModuleHandleW(nullptr);
        type.lpszClassName = ClassName;
        Check(RegisterClassW(&type) || GetLastError() == ERROR_CLASS_ALREADY_EXISTS, "register fixture class");
        std::promise<HWND> created;
        auto result = created.get_future();
        worker = std::thread([this, instance = type.hInstance, created = std::move(created)]() mutable {
            const HWND hwnd = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, ClassName,
                L"TakeRegion deterministic test pattern", WS_POPUP, 16, 16, 1, 1,
                nullptr, nullptr, instance, this);
            created.set_value(hwnd);
            if (!hwnd) return;
            MSG msg{};
            while (GetMessageW(&msg, nullptr, 0, 0) > 0) DispatchMessageW(&msg);
        });
        window = result.get();
        if (!window) {
            worker.join();
            Check(false, "create fixture window");
        }
    }

    ~FixtureWindow() { Close(); }
    HWND Get() const { return window; }

    void Close() {
        if (!window) return;
        SendMessageW(window, WM_CLOSE, 0, 0);
        worker.join();
        window = nullptr;
    }

    void Present(int width, int height, int revision) {
        Scene next{width, height, std::vector<DWORD>(static_cast<size_t>(width) * height)};
        for (int y = 0; y < height; ++y) {
            for (int x = 0; x < width; ++x) next.colors[static_cast<size_t>(y) * width + x] = Color(x, y, revision);
        }
        Check(SendMessageW(window, ShowScene, 0, reinterpret_cast<LPARAM>(&next)) != 0, "present fixture");
        Expect(S_OK, DwmFlush(), "flush composition");
    }
};

Frame Full(HWND window) {
    BYTE* data = nullptr;
    int width = 0, height = 0;
    const HRESULT hr = Take(window, &data, &width, &height);
    Frame frame{Pixels(data, CoTaskMemFree), width, height};
    Expect(S_OK, hr, "Take");
    Check(data && width > 0 && height > 0, "valid Take output");
    return frame;
}

Pixels Region(HWND window, int width, int height, Box box) {
    BYTE* data = nullptr;
    const HRESULT hr = TakeRegion(window, width, height, box.left, box.top, box.width, box.height, &data);
    Pixels pixels(data, CoTaskMemFree);
    Expect(S_OK, hr, "TakeRegion");
    Check(data != nullptr, "valid region output");
    return pixels;
}

void Reject(HWND window, int width, int height, Box box, HRESULT expected, const char* label) {
    BYTE sentinel = 0;
    BYTE* data = &sentinel;
    const HRESULT hr = TakeRegion(window, width, height, box.left, box.top, box.width, box.height, &data);
    if (data && data != &sentinel) CoTaskMemFree(data);
    Expect(expected, hr, label);
    Check(data == nullptr, "region failure clears output");
}

void CompareCrop(const Frame& full, const BYTE* pixels, Box box) {
    const size_t rowBytes = static_cast<size_t>(box.width) * 4;
    for (int y = 0; y < box.height; ++y) {
        const size_t offset = (static_cast<size_t>(box.top + y) * full.width + box.left) * 4;
        Check(std::memcmp(full.pixels.get() + offset, pixels + y * rowBytes, rowBytes) == 0,
            "region matches original BGRA row");
    }
}

void CheckPattern(const BYTE* pixels, Box box, int revision) {
    for (int y = 0; y < box.height; ++y) {
        for (int x = 0; x < box.width; ++x) {
            DWORD pixel{};
            std::memcpy(&pixel, pixels + (static_cast<size_t>(y) * box.width + x) * 4, sizeof pixel);
            Check((pixel & 0xFFFFFF) == (Color(box.left + x, box.top + y, revision) & 0xFFFFFF),
                "capture matches the presented fixture pattern");
        }
    }
}

void RunChecks() {
    constexpr int width = 641, height = 367;
    constexpr int newWidth = 727, newHeight = 419;
    constexpr Box inner{19, 37, 113, 67};
    constexpr Box edge{width - 1, height - 1, 1, 1};
    FixtureWindow fixture;
    const HWND window = fixture.Get();

    Expect(E_POINTER, TakeRegion(window, width, height, 0, 0, 1, 1, nullptr), "null region output");
    Reject(window, width, height, inner, E_INVALIDARG, "hidden window");
    fixture.Present(width, height, 1);
    Reject(nullptr, width, height, inner, E_INVALIDARG, "null window");
    Reject(window, 0, height, inner, E_INVALIDARG, "zero expected width");
    Reject(window, width, INT_MIN, inner, E_INVALIDARG, "negative expected height");
    Reject(window, 16384, 2048, inner, E_INVALIDARG, "expected geometry exceeds pixel cap");
    for (const Box invalid : {Box{-1, 0, 1, 1}, Box{0, -1, 1, 1}, Box{0, 0, 0, 1},
        Box{0, 0, 1, -1}, Box{width, 0, 1, 1}, Box{0, height, 1, 1},
        Box{INT_MAX, 0, INT_MAX, 1}, Box{0, INT_MAX, 1, INT_MAX}}) {
        Reject(window, width, height, invalid, E_INVALIDARG, "invalid rectangle");
    }
    BYTE marker = 0;
    BYTE* data = &marker;
    int w = -1, h = -1;
    Expect(E_POINTER, Take(window, &data, nullptr, &h), "Take null width");
    Check(!data && h == 0, "Take clears remaining outputs on E_POINTER");

    Reject(window, width - 1, height, inner, E_BOUNDS, "source wider than expected");
    Reject(window, width, height + 1, inner, E_BOUNDS, "source shorter than expected");
    const auto full = Full(window);
    Check(full.width == width && full.height == height, "original Take size");
    CheckPattern(full.pixels.get(), {0, 0, width, height}, 1);
    for (const Box box : {inner, edge, Box{width - 27, height - 31, 27, 31}, Box{0, 0, width, height}, inner}) {
        CompareCrop(full, Region(window, width, height, box).get(), box);
    }
    std::puts("PASS: HRESULTs, limits, exact BGRA for odd, edge, one-pixel and full regions");

    fixture.Present(width, height, 2);
    CheckPattern(Region(window, width, height, inner).get(), inner, 2);
    fixture.Present(newWidth, newHeight, 3);
    Reject(window, width, height, inner, E_BOUNDS, "resize invalidates old expected size");
    CheckPattern(Region(window, newWidth, newHeight, inner).get(), inner, 3);
    const auto resized = Full(window);
    Check(resized.width == newWidth && resized.height == newHeight, "Take after resize");
    std::puts("PASS: fresh repaint and resize with a warm target cache");

    auto parallel = std::async(std::launch::async, [=] { return Region(window, newWidth, newHeight, inner); });
    const Box newEdge{newWidth - 1, newHeight - 1, 1, 1};
    CompareCrop(resized, Region(window, newWidth, newHeight, newEdge).get(), newEdge);
    CompareCrop(resized, parallel.get().get(), inner);
    RcReleaseCapture();
    CompareCrop(resized, Region(window, newWidth, newHeight, inner).get(), inner);
    ShowWindow(window, SW_MINIMIZE);
    Reject(window, newWidth, newHeight, inner, E_INVALIDARG, "minimized window");
    fixture.Present(newWidth, newHeight, 4);
    ShowWindow(window, SW_SHOWNOACTIVATE);
    Expect(S_OK, DwmFlush(), "flush restored fixture");
    CheckPattern(Region(window, newWidth, newHeight, inner).get(), inner, 4);

    std::promise<void> starting;
    auto started = starting.get_future();
    auto closingRead = std::async(std::launch::async, [&] {
        BYTE* pixels = nullptr;
        starting.set_value();
        const HRESULT hr = TakeRegion(window, newWidth, newHeight, inner.left, inner.top,
            inner.width, inner.height, &pixels);
        const Pixels owned(pixels, CoTaskMemFree);
        if (hr == S_OK) {
            Check(pixels != nullptr, "valid output for capture completed before close");
            CheckPattern(pixels, inner, 4);
        } else {
            Check(FAILED(hr) && !pixels, "failed capture during close clears output");
        }
        return hr;
    });
    started.get();
    Sleep(5);
    fixture.Close();
    std::printf("Close overlap capture result: 0x%08lX\n", static_cast<unsigned long>(closingRead.get()));
    Reject(window, newWidth, newHeight, inner, E_INVALIDARG, "closed window");
    data = &marker;
    Expect(E_INVALIDARG, Take(window, &data, &w, &h), "Take closed window");
    Check(!data && w == 0 && h == 0, "Take clears outputs on E_INVALIDARG");
    std::puts("PASS: concurrent region readbacks, cache release, minimized and closed window rejection");
}

void Benchmark(int count) {
    const int width = std::min(2561, GetSystemMetrics(SM_CXSCREEN) - 32);
    const int height = std::min(1441, GetSystemMetrics(SM_CYSCREEN) - 32);
    constexpr Box box{41, 53, 257, 129};
    Check(width >= box.left + box.width && height >= box.top + box.height, "benchmark display size");
    FixtureWindow fixture;
    fixture.Present(width, height, 1);
    const HWND window = fixture.Get();
    const auto full = Full(window);
    CompareCrop(full, Region(window, width, height, box).get(), box);

    using Clock = std::chrono::steady_clock;
    std::vector<double> fullMs, regionMs;
    const auto sample = [&](bool region) {
        const auto start = Clock::now();
        if (region) {
            const auto pixels = Region(window, width, height, box);
        } else {
            const auto frame = Full(window);
        }
        const std::chrono::duration<double, std::milli> elapsed = Clock::now() - start;
        (region ? regionMs : fullMs).push_back(elapsed.count());
    };
    for (int i = 0; i < count; ++i) {
        sample(i % 2 != 0);
        sample(i % 2 == 0);
    }
    std::sort(fullMs.begin(), fullMs.end());
    std::sort(regionMs.begin(), regionMs.end());
    std::printf("%d samples per path, BGRA payload %dx%d (%d bytes) vs %dx%d (%d bytes)\n",
        count, width, height, width * height * 4, box.width, box.height, box.width * box.height * 4);
    const auto median = [count](const std::vector<double>& samples) {
        return (samples[(count - 1) / 2] + samples[count / 2]) / 2;
    };
    std::printf("End-to-end call + free median: Take %.3f ms, TakeRegion %.3f ms\n",
        median(fullMs), median(regionMs));
}

int main(int argc, char** argv) {
    std::setvbuf(stdout, nullptr, _IONBF, 0);
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    // Keep the host apartment alive across RcReleaseCapture and the next call.
    const HRESULT initialized = RoInitialize(RO_INIT_MULTITHREADED);
    try {
        Check(SUCCEEDED(initialized), "initialize host WinRT apartment");
        RunChecks();
        if (argc == 2) {
            const int count = std::atoi(argv[1]);
            Check(count > 0 && count <= 1000, "benchmark count must be 1..1000");
            Benchmark(count);
        }
        RcShutdownCapture();
        RoUninitialize();
        return 0;
    } catch (const std::exception& error) {
        std::fprintf(stderr, "FAIL: %s\n", error.what());
        RcShutdownCapture();
        if (SUCCEEDED(initialized)) RoUninitialize();
        return 1;
    }
}
