#include "../FrameApi.h"
#include <objbase.h>
#include <roapi.h>

#include <array>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cwchar>
#include <stdexcept>
#include <thread>
#include <vector>

namespace {
constexpr int Width = 383;
constexpr int Height = 241;
constexpr UINT PreviewSide = 192;
constexpr UINT ChangePattern = WM_APP + 1;
constexpr UINT Finish = WM_APP + 2;
constexpr COLORREF Palette[2][4] = {
    {RGB(216, 48, 32), RGB(48, 184, 72), RGB(56, 88, 216), RGB(216, 192, 40)},
    {RGB(40, 192, 216), RGB(192, 48, 168), RGB(200, 152, 40), RGB(80, 56, 184)}
};

void Require(bool ok, const char* message)
{
    if (!ok) throw std::runtime_error(message);
}

void CheckHr(HRESULT hr, const char* operation)
{
    if (hr == S_OK) return;
    std::fprintf(stderr, "%s: HRESULT 0x%08lX\n", operation, static_cast<unsigned long>(hr));
    throw std::runtime_error(operation);
}

void RequirePrivateDesktop()
{
    wchar_t name[128]{};
    DWORD size = 0;
    constexpr wchar_t Prefix[] = L"RCEasyControl-RangeChecks-";
    Require(GetUserObjectInformationW(GetThreadDesktop(GetCurrentThreadId()), UOI_NAME,
        name, sizeof(name), &size) &&
        std::wcsncmp(name, Prefix, _countof(Prefix) - 1) == 0 &&
        std::wcslen(name) == _countof(Prefix) - 1 + 32, "请通过 examples/test-rcg.ps1 在隔离桌面启动。");
}

// The script holds the verified DLL open until the child exits.
struct Module {
    HMODULE handle;
    Module() : handle(Open()) {}
    ~Module() { FreeLibrary(handle); }

    template<class Function>
    Function Find(const char* name) const
    {
        return reinterpret_cast<Function>(GetProcAddress(handle, name));
    }

    static HMODULE Open()
    {
        wchar_t path[32768];
        const DWORD length = GetEnvironmentVariableW(L"RCG_SDK_VERIFIED_DLL", path, _countof(path));
        Require(length > 3 && length < _countof(path) && path[1] == L':' && path[2] == L'\\',
            "请通过 examples/test-rcg.ps1 提供本地 DLL。");
        HMODULE module = LoadLibraryExW(path, nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!module) std::fprintf(stderr, "LoadLibraryExW 返回 Win32 错误 %lu\n", GetLastError());
        Require(module != nullptr, "无法加载 RCG DLL。");
        return module;
    }
};

struct Session {
    RcgCloseV2Fn close;
    RcgShutdownV2Fn shutdown;
    ~Session()
    {
        close(nullptr);
        if (shutdown) shutdown();
    }
};

struct Apartment {
    Apartment()
    {
        const HRESULT hr = RoInitialize(RO_INIT_MULTITHREADED);
        if (FAILED(hr)) CheckHr(hr, "RoInitialize");
    }
    ~Apartment() { RoUninitialize(); }
};

// Only S_OK from a Read function transfers ownership.
struct OwnedFrame {
    RcFrameResult plane{sizeof(RcFrameResult)};
    HRESULT status = E_FAIL;
    ~OwnedFrame() { if (status == S_OK) CoTaskMemFree(plane.pixels); }
    OwnedFrame() = default;
    OwnedFrame(const OwnedFrame&) = delete;
    OwnedFrame& operator=(const OwnedFrame&) = delete;
};

LRESULT CALLBACK PaintFixture(HWND window, UINT message, WPARAM wparam, LPARAM lparam)
{
    if (message == ChangePattern) {
        SetWindowLongPtrW(window, GWLP_USERDATA, 1);
        RedrawWindow(window, nullptr, nullptr, RDW_INVALIDATE | RDW_UPDATENOW);
        return 1;
    }
    if (message == WM_PAINT) {
        PAINTSTRUCT paint{};
        HDC dc = BeginPaint(window, &paint);
        const auto generation = GetWindowLongPtrW(window, GWLP_USERDATA);
        for (int i = 0; i < 4; ++i) {
            const int x = i % 2, y = i / 2;
            const RECT block{x ? Width / 2 : 0, y ? Height / 2 : 0,
                x ? Width : Width / 2, y ? Height : Height / 2};
            SetDCBrushColor(dc, Palette[generation][i]);
            FillRect(dc, &block, static_cast<HBRUSH>(GetStockObject(DC_BRUSH)));
        }
        EndPaint(window, &paint);
        return 0;
    }
    if (message == Finish) {
        PostQuitMessage(0);
        return 0;
    }
    return DefWindowProcW(window, message, wparam, lparam);
}

void CheckFixture(HWND window)
{
    DWORD pid = 0, affinity = 0;
    RECT client{};
    Require(GetWindowThreadProcessId(window, &pid) && pid == GetCurrentProcessId() &&
        GetAncestor(window, GA_ROOT) == window && IsWindowVisible(window) && !IsIconic(window) &&
        (GetWindowLongPtrW(window, GWL_EXSTYLE) & WS_EX_NOACTIVATE) &&
        GetWindowDisplayAffinity(window, &affinity) && affinity == WDA_NONE &&
        GetClientRect(window, &client) && client.right == Width && client.bottom == Height,
        "测试窗口的身份、显示保护状态或尺寸已变化。");
}

void CheckShape(const RcFrameResult& plane, UINT route, int width, int height)
{
    Require(plane.bytes == sizeof(plane) && plane.route == route &&
        plane.sourceWidth == Width && plane.sourceHeight == Height &&
        plane.width == width && plane.height == height, "帧路线或尺寸与预期不符。");
}

void CheckColor(const BYTE* bgra, COLORREF expected)
{
    auto matches = [](BYTE observed, BYTE wanted) { return std::abs(int(observed) - int(wanted)) <= 8; };
    Require(matches(bgra[0], GetBValue(expected)) && matches(bgra[1], GetGValue(expected)) &&
        matches(bgra[2], GetRValue(expected)), "帧中的测试图案与预期不符。");
}

void CheckPattern(const BYTE* bytes, int width, int height, unsigned generation)
{
    Require(bytes != nullptr, "帧缺少像素。");
    for (int i = 0; i < 4; ++i) {
        const int x = (1 + 2 * (i % 2)) * width / 4;
        const int y = (1 + 2 * (i / 2)) * height / 4;
        CheckColor(bytes + (static_cast<size_t>(y) * width + x) * 4, Palette[generation][i]);
    }
}

struct PairCopy {
    struct Image {
        UINT route = 0, pitch = 0;
        int width = 0, height = 0;
        std::vector<BYTE> bytes;
    };
    HWND fixture;
    HANDLE cancelled;
    bool changePattern = false;
    bool cancelFirst = false;
    unsigned count = 0;
    std::array<Image, 2> images{};
};

HRESULT WINAPI CopyPair(const RcFrameResult* borrowed, UINT pitch, void* context)
{
    auto& pair = *static_cast<PairCopy*>(context);
    const auto index = pair.count++;
    try {
        CheckFixture(pair.fixture);
        Require(borrowed && borrowed->pixels && index < pair.images.size(), "借用平面无效。");
        const auto& plane = *borrowed;
        const UINT route = index == 0 ? RcgFull : plane.route;
        Require(index == 0 || route == RcgScaled || route == RcgDirect, "缩图路线与预期不符。");
        if (index == 0) {
            CheckShape(plane, RcgFull, Width, Height);
        } else {
            CheckShape(plane, route, PreviewSide, plane.height);
            Require(plane.height > 0 && plane.height < Height &&
                std::abs(plane.height * Width - Height * static_cast<int>(PreviewSide)) < Width,
                "缩图宽高比与预期不符。");
        }
        const UINT rowBytes = static_cast<UINT>(plane.width) * 4;
        Require(pitch >= rowBytes && pitch <= SIZE_MAX / static_cast<size_t>(plane.height),
            "行距超出有效范围。");
        auto& image = pair.images[index];
        image.route = route;
        image.pitch = pitch;
        image.width = plane.width;
        image.height = plane.height;
        image.bytes.resize(static_cast<size_t>(rowBytes) * plane.height);
        for (int y = 0; y < plane.height; ++y)
            std::memcpy(image.bytes.data() + static_cast<size_t>(y) * rowBytes,
                plane.pixels + static_cast<size_t>(y) * pitch, rowBytes);

        if (index == 0 && pair.changePattern) {
            DWORD_PTR painted = 0;
            Require(SendMessageTimeoutW(pair.fixture, ChangePattern, 0, 0,
                SMTO_BLOCK | SMTO_ABORTIFHUNG, 1000, &painted) && painted == 1,
                "测试窗口未在原图回调期间重绘。");
        }
        if (index == 0 && pair.cancelFirst) {
            Require(SetEvent(pair.cancelled), "无法置位取消事件。");
        }
        return S_OK;
    } catch (const std::exception& error) {
        std::fprintf(stderr, "%s\n", error.what());
        return E_FAIL;
    }
}

void Run(HWND fixture, HANDLE cancelled)
{
    Apartment apartment;
    Module module;
    const auto query = module.Find<RcgQueryV2Fn>("RcgQueryV2");
    const auto read = module.Find<RcgReadV2Fn>("RcgReadV2");
    const auto pair = module.Find<RcgPairV2Fn>("RcgPairV2");
    const auto close = module.Find<RcgCloseV2Fn>("RcgCloseV2");
    Require(query && read && close, "缺少 RCG V2 入口。");
    Session session{close, module.Find<RcgShutdownV2Fn>("RcgShutdownV2")};
    RcgInfo info{sizeof(RcgInfo)};
    CheckHr(query(&info), "RcgQueryV2");
    constexpr UINT required = RcgScale | RcgCrop | RcgCancel | RcgPerWindow | RcgPair;
    Require(info.bytes == sizeof(info) && info.abi == 2 && (info.features & required) == required &&
        info.maxSide >= Width && info.maxPixels >= Width * Height && info.maxTargets >= 1 && pair,
        "DLL 缺少示例需要的同帧或裁剪能力。");
    std::printf("通过 ABI V%u，能力位 0x%X\n", info.abi, info.features);

    RcgRequest request{{sizeof(RcgRequest), RcFrameExact, fixture,
        GetCurrentProcessId(), PreviewSide, cancelled}};
    CheckFixture(fixture);
    OwnedFrame initial;
    initial.status = read(&request, &initial.plane);
    CheckHr(initial.status, "RcgReadV2 原图");
    CheckFixture(fixture);
    CheckShape(initial.plane, RcgFull, Width, Height);
    CheckPattern(initial.plane.pixels, Width, Height, 0);
    std::printf("通过 原图来源及紧密 BGRA8（各阶段 %u/%u/%u 微秒）\n",
        initial.plane.setupUs, initial.plane.frameUs, initial.plane.copyUs);

    RcgRequest wrongProcess = request;
    ++wrongProcess.frame.process;
    OwnedFrame denied;
    Require((denied.status = read(&wrongProcess, &denied.plane)) != S_OK && !denied.plane.pixels,
        "读取接受了不匹配的 PID。");
    CheckFixture(fixture);
    std::puts("通过 拒绝不匹配的 PID");

    Require(SetEvent(cancelled), "无法预先置位取消事件。");
    RcFrameResult metadata{sizeof(RcFrameResult)};
    PairCopy preCancelled{fixture, cancelled};
    Require(pair(&request, &metadata, CopyPair, &preCancelled) != S_OK &&
        !metadata.pixels && preCancelled.count == 0, "预先取消的读取仍交付了平面。");
    CheckFixture(fixture);
    Require(ResetEvent(cancelled), "无法复位取消事件。");

    PairCopy interrupted{fixture, cancelled};
    interrupted.cancelFirst = true;
    metadata = {sizeof(RcFrameResult)};
    Require(pair(&request, &metadata, CopyPair, &interrupted) != S_OK &&
        !metadata.pixels && interrupted.count == 1 && WaitForSingleObject(cancelled, 0) == WAIT_OBJECT_0,
        "未能在两个平面之间取消。");
    CheckFixture(fixture);
    Require(ResetEvent(cancelled), "无法复位取消事件。");
    std::puts("通过 调用前及两次回调之间取消");

    PairCopy sameFrame{fixture, cancelled};
    sameFrame.changePattern = true;
    metadata = {sizeof(RcFrameResult)};
    CheckHr(pair(&request, &metadata, CopyPair, &sameFrame), "RcgPairV2");
    CheckFixture(fixture);
    Require(WaitForSingleObject(cancelled, 0) == WAIT_TIMEOUT, "测试授权已撤销。");
    CheckShape(metadata, RcgFull, Width, Height);
    Require(!metadata.pixels && sameFrame.count == 2, "同帧平面的所有权或数量与预期不符。");
    for (const auto& image : sameFrame.images)
        CheckPattern(image.bytes.data(), image.width, image.height, 0);
    const auto& exact = sameFrame.images[0];
    const auto& preview = sameFrame.images[1];
    std::printf("通过 同帧路线 %u/%u，%dx%d 行距 %u，%dx%d 行距 %u\n",
        exact.route, preview.route, exact.width, exact.height, exact.pitch,
        preview.width, preview.height, preview.pitch);

    session.close(fixture);
    CheckPattern(initial.plane.pixels, Width, Height, 0);
    constexpr int CropWidth = 113, CropHeight = 73;
    request.expectedWidth = Width;
    request.expectedHeight = Height;
    request.left = 32;
    request.top = 32;
    request.width = CropWidth;
    request.height = CropHeight;
    OwnedFrame cropped;
    CheckFixture(fixture);
    cropped.status = read(&request, &cropped.plane);
    CheckHr(cropped.status, "RcgReadV2 关闭后重新裁剪");
    CheckFixture(fixture);
    CheckShape(cropped.plane, RcgRegion, CropWidth, CropHeight);
    CheckColor(cropped.plane.pixels, Palette[1][0]);
    CheckColor(cropped.plane.pixels + (CropWidth * CropHeight - 1) * 4, Palette[1][0]);
    --request.expectedWidth;
    OwnedFrame resized;
    Require((resized.status = read(&request, &resized.plane)) != S_OK && !resized.plane.pixels,
        "读取接受了不匹配的预期源尺寸。");
    CheckFixture(fixture);
    std::puts("通过 单窗关闭与重读、独立缓冲区、裁剪、拒绝过期源尺寸");

    const auto readV1 = module.Find<RcFrameReadV1Fn>("RcFrameReadV1");
    const auto closeV1 = module.Find<RcFrameCloseV1Fn>("RcFrameCloseV1");
    Require(readV1 && closeV1, "缺少 V1 兼容入口。");
    request.frame.bytes = sizeof(RcFrameRequest);
    OwnedFrame legacy;
    legacy.status = readV1(&request.frame, &legacy.plane);
    CheckHr(legacy.status, "RcFrameReadV1 原图");
    CheckFixture(fixture);
    CheckShape(legacy.plane, RcgFull, Width, Height);
    CheckPattern(legacy.plane.pixels, Width, Height, 1);
    closeV1(fixture);
    std::puts("通过 V1 原图读取及关闭");
}
} // namespace

int wmain(int argc, wchar_t** argv)
{
    std::setvbuf(stdout, nullptr, _IONBF, 0);
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
    try {
        static_assert(sizeof(void*) == 8 && sizeof(RcFrameRequest) == 32 &&
            sizeof(RcgRequest) == 56 && sizeof(RcFrameResult) == 48 && sizeof(RcgInfo) == 24,
            "Build with the Windows x64 ABI.");
        const bool currentDesktop = argc == 2 && std::wcscmp(argv[1], L"--current-desktop") == 0;
        Require(argc == 1 || currentDesktop, "示例参数仅支持 --current-desktop。");
        if (!currentDesktop) RequirePrivateDesktop();
        Require(SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2),
            "无法为测试进程启用物理像素坐标。");
        const HINSTANCE instance = GetModuleHandleW(nullptr);
        WNDCLASSW type{};
        type.lpfnWndProc = PaintFixture;
        type.hInstance = instance;
        type.lpszClassName = L"RcgSdkFixture";
        Require(RegisterClassW(&type), "无法注册测试窗口类。");
        const HWND window = CreateWindowExW(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW, type.lpszClassName,
            L"RCG SDK 测试窗口", WS_POPUP, 64, 64, Width, Height, nullptr, nullptr, instance, nullptr);
        Require(window && SetWindowPos(window, HWND_BOTTOM, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW), "无法显示测试窗口。");
        UpdateWindow(window);
        const HANDLE cancelled = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        Require(cancelled, "无法创建取消事件。");
        int result = 1;
        std::thread reader([&] {
            try {
                Run(window, cancelled);
                std::puts("通过 关闭所有目标、最终清理并卸载 DLL");
                result = 0;
            } catch (const std::exception& error) {
                std::fprintf(stderr, "失败：%s\n", error.what());
            }
            PostMessageW(window, Finish, 0, 0);
        });
        MSG message{};
        while (GetMessageW(&message, nullptr, 0, 0) > 0)
            DispatchMessageW(&message);
        reader.join();
        CloseHandle(cancelled);
        DestroyWindow(window);
        UnregisterClassW(type.lpszClassName, instance);
        return result;
    } catch (const std::exception& error) {
        std::fprintf(stderr, "失败：%s\n", error.what());
        return 1;
    }
}
