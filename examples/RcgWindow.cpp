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
constexpr int CropLeft = Width / 2 - 41, CropTop = Height / 2 - 29;
constexpr int CropWidth = 113, CropHeight = 73;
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

void CheckActive(HWND window, HANDLE cancelled)
{
    CheckFixture(window);
    Require(!cancelled || WaitForSingleObject(cancelled, 0) == WAIT_TIMEOUT, "测试授权已撤销或取消事件无效。");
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

void CheckCrop(const BYTE* bytes, unsigned generation)
{
    Require(bytes != nullptr, "裁剪帧缺少像素。");
    constexpr int splitX = Width / 2 - CropLeft, splitY = Height / 2 - CropTop;
    const auto check = [&](int x, int y, unsigned color) {
        CheckColor(bytes + (static_cast<size_t>(y) * CropWidth + x) * 4, Palette[generation][color]);
    };
    check(0, 0, 0);
    check(CropWidth - 1, 0, 1);
    check(0, CropHeight - 1, 2);
    check(CropWidth - 1, CropHeight - 1, 3);
    check(splitX - 1, splitY - 1, 0);
    check(splitX, splitY - 1, 1);
    check(splitX - 1, splitY, 2);
    check(splitX, splitY, 3);
}

std::vector<BYTE> CopyPixels(const RcFrameResult& plane, size_t pitch)
{
    Require(plane.pixels && plane.width > 0 && plane.height > 0 &&
        static_cast<size_t>(plane.width) <= SIZE_MAX / 4, "借用平面的像素或尺寸无效。");
    const size_t rowBytes = static_cast<size_t>(plane.width) * 4;
    const size_t rows = static_cast<size_t>(plane.height);
    Require(pitch >= rowBytes && rows <= SIZE_MAX / rowBytes &&
        rows - 1 <= (SIZE_MAX - rowBytes) / pitch, "借用平面的行距或跨度无效。");
    std::vector<BYTE> copy(rowBytes * rows);
    for (size_t row = 0; row < rows; ++row)
        std::memcpy(copy.data() + row * rowBytes, plane.pixels + row * pitch, rowBytes);
    return copy;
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
    bool rejectSecond = false;
    unsigned count = 0;
    std::array<Image, 2> images{};
};

HRESULT WINAPI CopyPair(const RcFrameResult* borrowed, UINT pitch, void* context)
{
    auto& pair = *static_cast<PairCopy*>(context);
    const auto index = pair.count++;
    try {
        CheckActive(pair.fixture, pair.cancelled);
        Require(borrowed && index < pair.images.size(), "借用平面无效。");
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
        auto& image = pair.images[index];
        image.route = route;
        image.pitch = pitch;
        image.width = plane.width;
        image.height = plane.height;
        image.bytes = CopyPixels(plane, pitch);
        if (index == 1 && pair.rejectSecond) return S_FALSE;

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
    } catch (...) {
        return E_FAIL;
    }
}

void CheckPairTiming(RcgPairV2Fn pair, const RcgRequest& request)
{
    const HWND fixture = request.frame.window;
    const HANDLE cancelled = request.frame.cancelled;
    RcFrameResult metadata{sizeof(RcFrameResult)};
    if (cancelled) {
        Require(SetEvent(cancelled), "无法预先置位取消事件。");
        PairCopy preCancelled{fixture, cancelled};
        Require(pair(&request, &metadata, CopyPair, &preCancelled) != S_OK &&
            !metadata.pixels && preCancelled.count == 0, "预先取消的读取仍交付了平面。");
        CheckFixture(fixture);
        Require(ResetEvent(cancelled), "无法为下一项独立测试复位事件。");

        PairCopy interrupted{fixture, cancelled};
        interrupted.cancelFirst = true;
        metadata = {sizeof(RcFrameResult)};
        Require(pair(&request, &metadata, CopyPair, &interrupted) != S_OK &&
            !metadata.pixels && interrupted.count == 1 && WaitForSingleObject(cancelled, 0) == WAIT_OBJECT_0,
            "未能在两个平面之间取消。");
        CheckFixture(fixture);
        Require(ResetEvent(cancelled), "无法为下一项独立测试复位事件。");
        std::puts("通过 调用前及两次回调之间取消");
    }

    {
        PairCopy rejected{fixture, cancelled};
        rejected.rejectSecond = true;
        metadata = {sizeof(RcFrameResult)};
        CheckActive(fixture, cancelled);
        Require(pair(&request, &metadata, CopyPair, &rejected) != S_OK &&
            !metadata.pixels && rejected.count == 2, "缩图拒绝后，同帧调用应失败。");
        CheckActive(fixture, cancelled);
        // Both staged images go out of scope without being published.
    }
    std::puts("通过 缩图回调返回 S_FALSE 后丢弃整组");

    PairCopy sameFrame{fixture, cancelled};
    sameFrame.changePattern = true;
    metadata = {sizeof(RcFrameResult)};
    CheckActive(fixture, cancelled);
    CheckHr(pair(&request, &metadata, CopyPair, &sameFrame), "RcgPairV2");
    CheckActive(fixture, cancelled);
    CheckShape(metadata, RcgFull, Width, Height);
    Require(!metadata.pixels && sameFrame.count == 2, "同帧平面的所有权或数量与预期不符。");
    for (const auto& image : sameFrame.images)
        CheckPattern(image.bytes.data(), image.width, image.height, 0);
    const auto& exact = sameFrame.images[0];
    const auto& preview = sameFrame.images[1];
    std::printf("通过 同帧路线 %u/%u，%dx%d 行距 %u，%dx%d 行距 %u\n",
        exact.route, preview.route, exact.width, exact.height, exact.pitch,
        preview.width, preview.height, preview.pitch);
}

void Run(HWND fixture, HANDLE cancelled)
{
    Apartment apartment;
    Module module;
    const auto query = module.Find<RcgQueryV2Fn>("RcgQueryV2");
    const auto read = module.Find<RcgReadV2Fn>("RcgReadV2");
    const auto close = module.Find<RcgCloseV2Fn>("RcgCloseV2");
    Require(query && read && close, "缺少 RCG V2 入口。");
    RcgInfo info{sizeof(RcgInfo)};
    CheckHr(query(&info), "RcgQueryV2");
    Require(info.bytes == sizeof(info) && info.abi == 2, "DLL 返回的查询结构大小或 ABI 版本不符。");
    Session session{close, module.Find<RcgShutdownV2Fn>("RcgShutdownV2")};
    Require(info.maxSide >= Width && info.maxPixels >= Width * Height && info.maxTargets >= 1,
        "DLL 的采集上限不足以读取测试窗口。");
    std::printf("通过 ABI V%u，能力位 0x%X\n", info.abi, info.features);

    if (!(info.features & RcgCancel)) cancelled = nullptr;
    RcgRequest request{{sizeof(RcgRequest), RcFrameExact, fixture,
        GetCurrentProcessId(), PreviewSide, cancelled}};
    CheckActive(fixture, cancelled);
    OwnedFrame initial;
    initial.status = read(&request, &initial.plane);
    CheckHr(initial.status, "RcgReadV2 原图");
    CheckActive(fixture, cancelled);
    CheckShape(initial.plane, RcgFull, Width, Height);
    CheckPattern(initial.plane.pixels, Width, Height, 0);
    std::printf("通过 原图来源及紧密 BGRA8（各阶段 %u/%u/%u 微秒）\n",
        initial.plane.setupUs, initial.plane.frameUs, initial.plane.copyUs);

    RcgRequest wrongProcess = request;
    ++wrongProcess.frame.process;
    OwnedFrame denied;
    Require((denied.status = read(&wrongProcess, &denied.plane)) != S_OK && !denied.plane.pixels,
        "读取接受了不匹配的 PID。");
    CheckActive(fixture, cancelled);
    std::puts("通过 拒绝不匹配的 PID");

    if (info.features & RcgPerWindow) {
        session.close(fixture);
        CheckActive(fixture, cancelled);
        CheckPattern(initial.plane.pixels, Width, Height, 0);
        std::puts("通过 关闭单窗后，原图的自有缓冲区仍有效");
    } else {
        std::puts("跳过 单窗关闭测试：DLL 未声明按窗释放能力");
    }
    if (info.features & RcgCrop) {
        RcgRequest region = request;
        region.expectedWidth = Width;
        region.expectedHeight = Height;
        region.left = CropLeft;
        region.top = CropTop;
        region.width = CropWidth;
        region.height = CropHeight;
        OwnedFrame cropped;
        CheckActive(fixture, cancelled);
        cropped.status = read(&region, &cropped.plane);
        CheckHr(cropped.status, "RcgReadV2 原图裁剪");
        CheckActive(fixture, cancelled);
        CheckShape(cropped.plane, RcgRegion, CropWidth, CropHeight);
        CheckCrop(cropped.plane.pixels, 0);
        --region.expectedWidth;
        OwnedFrame resized;
        Require((resized.status = read(&region, &resized.plane)) != S_OK && !resized.plane.pixels,
            "读取接受了不匹配的预期源尺寸。");
        CheckActive(fixture, cancelled);
        std::puts("通过 跨四色块裁剪、拒绝过期源尺寸");
    } else {
        std::puts("跳过 裁剪测试：DLL 未声明裁剪能力");
    }

    const auto readV1 = module.Find<RcFrameReadV1Fn>("RcFrameReadV1");
    const auto closeV1 = module.Find<RcFrameCloseV1Fn>("RcFrameCloseV1");
    if (readV1 && closeV1) {
        RcFrameRequest legacyRequest = request.frame;
        legacyRequest.bytes = sizeof(RcFrameRequest);
        OwnedFrame legacy;
        CheckActive(fixture, cancelled);
        legacy.status = readV1(&legacyRequest, &legacy.plane);
        CheckHr(legacy.status, "RcFrameReadV1 原图");
        CheckActive(fixture, cancelled);
        CheckShape(legacy.plane, RcgFull, Width, Height);
        CheckPattern(legacy.plane.pixels, Width, Height, 0);
        closeV1(fixture);
        std::puts("通过 V1 原图读取及关闭");
    } else {
        std::puts("跳过 V1 兼容测试：缺少入口");
    }

    // Run the redraw last, keeping the other checks independent of repaint timing.
    const auto pair = module.Find<RcgPairV2Fn>("RcgPairV2");
    if (pair && (info.features & RcgPair)) {
        if (!cancelled) std::puts("跳过 同帧取消测试：DLL 未声明取消能力");
        CheckPairTiming(pair, request);
    } else {
        std::puts("跳过 同帧测试：缺少能力位或入口");
    }
}

template<class Check>
void ExpectRejected(Check check, const char* message)
{
    try {
        check();
    } catch (const std::runtime_error&) {
        return;
    }
    throw std::runtime_error(message);
}

void CheckOffline()
{
    // Deliberately pad rows and poison the padding to catch packed-stride reads.
    BYTE padded[]{1, 2, 3, 4, 255, 255, 5, 6, 7, 8};
    const std::vector<BYTE> expected{1, 2, 3, 4, 5, 6, 7, 8};
    RcFrameResult plane{sizeof(RcFrameResult)};
    plane.width = 1;
    plane.height = 2;
    plane.pixels = padded;
    Require(CopyPixels(plane, 6) == expected, "离线检查未能按行跳过填充。");
    ExpectRejected([&] { CopyPixels(plane, 3); }, "离线检查接受了过短的行距。");
    ExpectRejected([&] { CopyPixels(plane, SIZE_MAX); }, "离线检查接受了溢出的跨度。");

    std::vector<BYTE> crop(CropWidth * CropHeight * 4);
    const auto fillCrop = [&](int left, int top) {
        for (int y = 0; y < CropHeight; ++y) {
            for (int x = 0; x < CropWidth; ++x) {
                const int block = (x + left >= Width / 2) + 2 * (y + top >= Height / 2);
                const auto color = Palette[1][block];
                const size_t i = (static_cast<size_t>(y) * CropWidth + x) * 4;
                crop[i] = GetBValue(color);
                crop[i + 1] = GetGValue(color);
                crop[i + 2] = GetRValue(color);
                crop[i + 3] = 255;
            }
        }
    };
    fillCrop(CropLeft, CropTop);
    CheckCrop(crop.data(), 1);
    fillCrop(0, 0);
    ExpectRejected([&] { CheckCrop(crop.data(), 1); }, "离线检查未发现裁剪原点被忽略。");
    fillCrop(CropLeft + 1, CropTop);
    ExpectRejected([&] { CheckCrop(crop.data(), 1); }, "离线检查未发现水平偏移一个像素。");
    fillCrop(CropLeft, CropTop + 1);
    ExpectRejected([&] { CheckCrop(crop.data(), 1); }, "离线检查未发现垂直偏移一个像素。");
    std::puts("通过 离线行距与跨度检查、跨四色块裁剪及错误原点反例");
}
} // namespace

int wmain(int argc, wchar_t** argv)
{
    std::setvbuf(stdout, nullptr, _IONBF, 0);
    try {
        static_assert(sizeof(void*) == 8 && sizeof(RcFrameRequest) == 32 &&
            sizeof(RcgRequest) == 56 && sizeof(RcFrameResult) == 48 && sizeof(RcgInfo) == 24 &&
            sizeof(RcgPreviewBox) == 36,
            "Build with the Windows x64 ABI.");
        if (argc == 2 && std::wcscmp(argv[1], L"--offline") == 0) {
            RequirePrivateDesktop();
            CheckOffline();
            return 0;
        }
        const bool currentDesktop = argc == 2 && std::wcscmp(argv[1], L"--current-desktop") == 0;
        Require(argc == 1 || currentDesktop, "示例参数仅支持 --offline 或 --current-desktop。");
        if (!currentDesktop) RequirePrivateDesktop();
        SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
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
