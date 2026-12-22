#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include "FrameApi.h"
#include <objbase.h>
#include <psapi.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <barrier>
#include <bit>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <cwchar>
#include <exception>
#include <filesystem>
#include <memory>
#include <stdexcept>
#include <string>
#include <string_view>
#include <thread>
#include <type_traits>
#include <utility>
#include <vector>

namespace {

using Clock = std::chrono::steady_clock;
using namespace std::chrono_literals;
static_assert(sizeof(void*) == 8);
static_assert(sizeof(RcFrameRequest) == 32 && sizeof(RcFrameResult) == 48);
static_assert(sizeof(RcgRequest) == 56 && sizeof(RcgInfo) == 24);
static_assert(RcgWatchPlane == 512);

void Require(bool condition, const std::string& message) {
    if (!condition) throw std::runtime_error(message);
}

std::string Hr(HRESULT hr) {
    char buffer[16]{};
    std::snprintf(buffer, sizeof(buffer), "0x%08lX", static_cast<unsigned long>(hr));
    return buffer;
}

void RequireSuccess(HRESULT hr, const char* operation) {
    Require(SUCCEEDED(hr), std::string(operation) + " 返回 " + Hr(hr));
}

long long ElapsedUs(Clock::time_point start, Clock::time_point end = Clock::now()) {
    return std::chrono::duration_cast<std::chrono::microseconds>(end - start).count();
}

class Event {
public:
    explicit Event(BOOL manualReset = TRUE, BOOL initiallySignaled = FALSE)
        : handle(CreateEventW(nullptr, manualReset, initiallySignaled, nullptr)) {
        Require(handle != nullptr, "创建测试事件失败");
    }
    ~Event() { CloseHandle(handle); }
    Event(const Event&) = delete;
    Event& operator=(const Event&) = delete;
    const HANDLE handle;
};

class ComApartment {
public:
    ComApartment() { RequireSuccess(CoInitializeEx(nullptr, COINIT_MULTITHREADED), "CoInitializeEx"); }
    ~ComApartment() { CoUninitialize(); }
};

template <class Function>
Function Export(HMODULE module, const char* name) {
    auto address = GetProcAddress(module, name);
    Require(address != nullptr, std::string("找不到公开入口 ") + name);
    return std::bit_cast<Function>(address);
}

class Api {
public:
    Api() {
        std::array<wchar_t, 32768> path{};
        DWORD length = GetModuleFileNameW(nullptr, path.data(), static_cast<DWORD>(path.size()));
        Require(length > 0 && length < path.size(), "读取测试程序路径失败");
        auto dll = std::filesystem::path(path.data()).replace_filename(L"RCEasyControl.Graphics.dll");
        module_ = LoadLibraryExW(dll.c_str(), nullptr,
            LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
        Require(module_ != nullptr, "加载测试 DLL 失败，Win32 " + std::to_string(GetLastError()));
        try {
            readV1 = Export<RcFrameReadV1Fn>(module_, "RcFrameReadV1");
            query = Export<RcgQueryV2Fn>(module_, "RcgQueryV2");
            read = Export<RcgReadV2Fn>(module_, "RcgReadV2");
            visit = Export<RcgVisitV2Fn>(module_, "RcgVisitV2");
            pair = Export<RcgPairV2Fn>(module_, "RcgPairV2");
            watch = Export<RcgWatchV2Fn>(module_, "RcgWatchV2");
            watchBox = Export<RcgWatchBoxV2Fn>(module_, "RcgWatchBoxV2");
            watchPlane = Export<RcgWatchPlaneV2Fn>(module_, "RcgWatchPlaneV2");
            close = Export<RcgCloseV2Fn>(module_, "RcgCloseV2");
            shutdown = Export<RcgShutdownV2Fn>(module_, "RcgShutdownV2");
        } catch (...) {
            FreeLibrary(module_);
            throw;
        }
    }

    ~Api() {
        shutdown();
        FreeLibrary(module_);
    }
    Api(const Api&) = delete;
    Api& operator=(const Api&) = delete;

    RcFrameReadV1Fn readV1{};
    RcgQueryV2Fn query{};
    RcgReadV2Fn read{};
    RcgVisitV2Fn visit{};
    RcgPairV2Fn pair{};
    RcgWatchV2Fn watch{};
    RcgWatchBoxV2Fn watchBox{};
    RcgWatchPlaneV2Fn watchPlane{};
    RcgCloseV2Fn close{};
    RcgShutdownV2Fn shutdown{};

private:
    HMODULE module_{};
};

constexpr int kTargetCount = 3;
constexpr UINT kResize = WM_APP + 1;
constexpr UINT kPaintPhase = WM_APP + 2;
constexpr wchar_t kFixtureClass[] = L"RCG-V2-Test-ColorChart";
constexpr std::array<COLORREF, 8> kPalette{
    RGB(213, 37, 53), RGB(39, 196, 69), RGB(42, 83, 218), RGB(222, 166, 26),
    RGB(183, 55, 202), RGB(29, 187, 189), RGB(238, 107, 39), RGB(85, 47, 131),
};
constexpr COLORREF kTop = RGB(251, 230, 214);
constexpr COLORREF kBottom = RGB(27, 39, 55);
constexpr COLORREF kLeft = RGB(238, 237, 69);
constexpr COLORREF kRight = RGB(224, 70, 143);

struct View {
    HWND window{};
    DWORD process{};
    int width{}, height{};
    int index{}, phase{};
};

View InitialView(int index, DWORD process) {
    return {nullptr, process, 320 - index * 16, 240 - index * 24, index, 0};
}

COLORREF Tile(int column, int row, int index, int phase) {
    return kPalette[(column + 3 * row + 2 * index + phase) % kPalette.size()];
}

COLORREF Expected(const View& view, int x, int y) {
    if (y == 0) return kTop;
    if (y == view.height - 1) return kBottom;
    if (x == 0) return kLeft;
    if (x == view.width - 1) return kRight;
    return Tile(x * 4 / view.width, y * 3 / view.height, view.index, view.phase);
}

void Paint(HWND window, const View& view) {
    PAINTSTRUCT paint{};
    HDC dc = BeginPaint(window, &paint);
    RECT bounds{};
    GetClientRect(window, &bounds);
    auto fill = [dc](RECT rect, COLORREF color) {
        SetDCBrushColor(dc, color);
        FillRect(dc, &rect, static_cast<HBRUSH>(GetStockObject(DC_BRUSH)));
    };
    for (int row = 0; row < 3; ++row) {
        for (int col = 0; col < 4; ++col) {
            fill({col * bounds.right / 4, row * bounds.bottom / 3,
                (col + 1) * bounds.right / 4, (row + 1) * bounds.bottom / 3},
                Tile(col, row, view.index, view.phase));
        }
    }
    fill({0, 0, 1, bounds.bottom}, kLeft);
    fill({bounds.right - 1, 0, bounds.right, bounds.bottom}, kRight);
    fill({0, 0, bounds.right, 1}, kTop);
    fill({0, bounds.bottom - 1, bounds.right, bounds.bottom}, kBottom);
    EndPaint(window, &paint);
}

LRESULT CALLBACK FixtureProc(HWND window, UINT message, WPARAM wParam, LPARAM lParam) {
    if (message == WM_NCCREATE) {
        auto create = reinterpret_cast<const CREATESTRUCTW*>(lParam);
        SetWindowLongPtrW(window, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(create->lpCreateParams));
    }
    auto view = reinterpret_cast<View*>(GetWindowLongPtrW(window, GWLP_USERDATA));
    if (message == WM_NCCALCSIZE) return 0;  // 色块覆盖完整窗口，包括四条边界。
    if (message == WM_MOUSEACTIVATE) return MA_NOACTIVATEANDEAT;
    if (message == WM_NCHITTEST) return HTTRANSPARENT;
    if (message == WM_PAINT && view) {
        Paint(window, *view);
        return 0;
    }
    if (message == kResize && view) {
        if (!SetWindowPos(window, nullptr, 0, 0, LOWORD(lParam), HIWORD(lParam),
                SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE)) return 0;
        return RedrawWindow(window, nullptr, nullptr, RDW_INVALIDATE | RDW_UPDATENOW);
    }
    if (message == kPaintPhase && view) {
        view->phase = static_cast<int>(wParam);
        return RedrawWindow(window, nullptr, nullptr, RDW_INVALIDATE | RDW_UPDATENOW);
    }
    return DefWindowProcW(window, message, wParam, lParam);
}

std::wstring DesktopName(HDESK desktop) {
    std::array<wchar_t, 128> name{};
    if (!GetUserObjectInformationW(desktop, UOI_NAME,
            name.data(), static_cast<DWORD>(sizeof(name)), nullptr)) return {};
    return name.data();
}

void CheckDesktop(bool inputDesktop) {
    const auto name = DesktopName(GetThreadDesktop(GetCurrentThreadId()));
    if (!inputDesktop) {
        Require(name.starts_with(L"RCEasyControl-RangeChecks-"),
            "请通过 tests/PrivateRun.cs 启动，必须使用隔离桌面");
        return;
    }
    HDESK input = OpenInputDesktop(0, FALSE, DESKTOP_READOBJECTS);
    Require(input != nullptr, "无法确认当前输入桌面");
    const auto inputName = DesktopName(input);
    CloseDesktop(input);
    Require(!name.empty() && name == inputName, "测试线程未位于当前输入桌面");
}

void CheckOwner(const View& view) {
    DWORD owner{};
    Require(view.window && GetWindowThreadProcessId(view.window, &owner) && owner == view.process,
        "测试窗已失效或所有权变化");
}

void CheckSize(const View& view) {
    RECT client{};
    Require(GetClientRect(view.window, &client) && client.right == view.width && client.bottom == view.height,
        "测试窗的物理像素尺寸与设定不符");
}

class FixtureWindows {
public:
    explicit FixtureWindows(bool inputDesktop) : worker_([this, inputDesktop] { Run(inputDesktop); }) {
        WaitForSingleObject(ready_.handle, INFINITE);
        if (failure_) {
            worker_.join();
            std::rethrow_exception(failure_);
        }
        views = painting_;
        std::this_thread::sleep_for(250ms);
    }

    ~FixtureWindows() {
        PostThreadMessageW(thread_, WM_QUIT, 0, 0);
        worker_.join();
    }

    std::array<View, kTargetCount> views{};

private:
    void Run(bool inputDesktop) {
        HINSTANCE instance = GetModuleHandleW(nullptr);
        ATOM registered{};
        try {
            CheckDesktop(inputDesktop);
            thread_ = GetCurrentThreadId();
            WNDCLASSW klass{};
            klass.lpfnWndProc = FixtureProc;
            klass.hInstance = instance;
            klass.lpszClassName = kFixtureClass;
            registered = RegisterClassW(&klass);
            Require(registered != 0, "注册测试窗失败");
            for (int i = 0; i < kTargetCount; ++i) {
                auto& view = painting_[i];
                view = InitialView(i, GetCurrentProcessId());
                view.window = CreateWindowExW(WS_EX_NOACTIVATE, kFixtureClass,
                    L"RCG 像素测试窗", WS_OVERLAPPEDWINDOW, 12 + (i % 2) * 388, 12 + (i / 2) * 276,
                    view.width, view.height, nullptr, nullptr, instance, &view);
                CheckOwner(view);
                Require(SetWindowPos(view.window, HWND_BOTTOM, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW), "显示置底测试窗失败");
                CheckSize(view);
                Require(RedrawWindow(view.window, nullptr, nullptr, RDW_INVALIDATE | RDW_UPDATENOW),
                    "首次绘制测试窗失败");
            }
        } catch (...) {
            failure_ = std::current_exception();
        }
        SetEvent(ready_.handle);
        if (!failure_) {
            MSG message{};
            while (GetMessageW(&message, nullptr, 0, 0) > 0) DispatchMessageW(&message);
        }
        for (auto& view : painting_) if (view.window) DestroyWindow(view.window);
        if (registered) UnregisterClassW(kFixtureClass, instance);
    }

    std::array<View, kTargetCount> painting_{};
    DWORD thread_{};
    Event ready_;
    std::exception_ptr failure_;
    std::thread worker_;
};

class Handle {
public:
    Handle() = default;
    explicit Handle(HANDLE value) : value_(value) {}
    ~Handle() { Reset(); }
    Handle(const Handle&) = delete;
    Handle& operator=(const Handle&) = delete;
    HANDLE Get() const { return value_; }
    void Reset(HANDLE value = nullptr) {
        if (value_) CloseHandle(value_);
        value_ = value;
    }
private:
    HANDLE value_{};
};

struct Pipe {
    Handle read, write;
    explicit Pipe(bool childReads) {
        SECURITY_ATTRIBUTES inherit{sizeof(SECURITY_ATTRIBUTES), nullptr, TRUE};
        HANDLE reader{}, writer{};
        Require(CreatePipe(&reader, &writer, &inherit, 0), "创建测试窗进程管道失败");
        read.Reset(reader);
        write.Reset(writer);
        Require(SetHandleInformation(childReads ? writer : reader, HANDLE_FLAG_INHERIT, 0),
            "限制测试窗管道继承失败");
    }
};

using WindowIds = std::array<HWND, kTargetCount>;

void SetPixelMode() {
    Require(SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2),
        "设置测试进程的物理像素坐标模式失败");
}

int RunFixture(bool inputDesktop) {
    const HANDLE input = GetStdHandle(STD_INPUT_HANDLE);
    const HANDLE output = GetStdHandle(STD_OUTPUT_HANDLE);
    Require(GetFileType(input) == FILE_TYPE_PIPE && GetFileType(output) == FILE_TYPE_PIPE,
        "测试窗子进程需要启动器提供的管道");
    SetPixelMode();
    FixtureWindows fixtures(inputDesktop);
    WindowIds ids{};
    for (int i = 0; i < kTargetCount; ++i) ids[i] = fixtures.views[i].window;
    DWORD transferred{};
    Require(WriteFile(output, ids.data(), sizeof(ids), &transferred, nullptr) && transferred == sizeof(ids),
        "向测试进程返回自建窗口失败");
    char stop{};
    ReadFile(input, &stop, sizeof(stop), &transferred, nullptr);
    return 0;
}

class Fixtures {
public:
    explicit Fixtures(bool inputDesktop) : control_(true) {
        Pipe response(false);
        std::array<HANDLE, 2> inherited{control_.read.Get(), response.write.Get()};
        SIZE_T size{};
        InitializeProcThreadAttributeList(nullptr, 1, 0, &size);
        Require(size > 0, "读取测试窗继承清单大小失败");
        std::vector<BYTE> storage(size);
        auto list = reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(storage.data());
        Require(InitializeProcThreadAttributeList(list, 1, 0, &size), "初始化测试窗继承清单失败");
        std::unique_ptr<std::remove_pointer_t<LPPROC_THREAD_ATTRIBUTE_LIST>,
            decltype(&DeleteProcThreadAttributeList)> attributes(list, DeleteProcThreadAttributeList);
        Require(UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
            inherited.data(), sizeof(inherited), nullptr, nullptr), "设置测试窗句柄继承清单失败");

        job_.Reset(CreateJobObjectW(nullptr, nullptr));
        Require(job_.Get() != nullptr, "创建测试窗进程作业失败");
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        Require(SetInformationJobObject(job_.Get(), JobObjectExtendedLimitInformation, &limits, sizeof(limits)),
            "设置测试窗进程清理失败");

        std::array<wchar_t, 32768> exe{};
        DWORD length = GetModuleFileNameW(nullptr, exe.data(), static_cast<DWORD>(exe.size()));
        Require(length > 0 && length < exe.size(), "读取测试窗子进程路径失败");
        std::wstring cmd = std::wstring(L"\"") + exe.data() + L"\" --fixture " + (inputDesktop ? L"input" : L"private");
        STARTUPINFOEXW startup{};
        startup.StartupInfo.cb = sizeof(startup);
        startup.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
        startup.StartupInfo.hStdInput = inherited[0];
        startup.StartupInfo.hStdOutput = inherited[1];
        startup.StartupInfo.hStdError = inherited[1];
        startup.lpAttributeList = list;
        PROCESS_INFORMATION child{};
        constexpr DWORD flags = CREATE_SUSPENDED | CREATE_NO_WINDOW | EXTENDED_STARTUPINFO_PRESENT;
        Require(CreateProcessW(exe.data(), cmd.data(), nullptr, nullptr, TRUE, flags,
            nullptr, nullptr, &startup.StartupInfo, &child), "启动自建测试窗进程失败");
        process_.Reset(child.hProcess);
        Handle thread(child.hThread);
        if (!AssignProcessToJobObject(job_.Get(), process_.Get())) {
            TerminateProcess(process_.Get(), 2);
            throw std::runtime_error("加入测试窗进程作业失败");
        }
        Require(ResumeThread(thread.Get()) != DWORD(-1), "恢复测试窗进程失败");
        control_.read.Reset();
        response.write.Reset();

        WindowIds ids{};
        DWORD transferred{};
        Require(ReadFile(response.read.Get(), ids.data(), sizeof(ids), &transferred, nullptr) &&
            transferred == sizeof(ids), "自建测试窗进程未返回窗口");
        for (int i = 0; i < kTargetCount; ++i) {
            views[i] = InitialView(i, child.dwProcessId);
            views[i].window = ids[i];
            CheckOwner(views[i]);
            CheckSize(views[i]);
        }
    }

    ~Fixtures() {
        control_.write.Reset();
        WaitForSingleObject(process_.Get(), 3000);
    }

    void Resize(int index, int width, int height) {
        auto& view = views[index];
        Update(view, kResize, 0, MAKELPARAM(width, height), "改变测试窗尺寸失败");
        view.width = width;
        view.height = height;
        CheckSize(view);
    }

    void SetPhase(int index, int phase) {
        auto& view = views[index];
        Update(view, kPaintPhase, phase, 0, "重绘测试窗失败");
        view.phase = phase;
    }

    std::array<View, kTargetCount> views{};

private:
    static void Update(const View& view, UINT message, WPARAM wParam, LPARAM lParam, const char* failure) {
        CheckOwner(view);
        DWORD_PTR result{};
        Require(SendMessageTimeoutW(view.window, message, wParam, lParam,
            SMTO_ABORTIFHUNG | SMTO_BLOCK, 2000, &result) && result, failure);
        CheckOwner(view);
        std::this_thread::sleep_for(150ms);
    }

    Pipe control_;
    Handle job_, process_;
};

struct Rect {
    int left, top, width, height;
};

Rect Whole(const View& view) { return {0, 0, view.width, view.height}; }

Rect Corner(const View& view) {
    const int left = view.width / 2 + 1;
    const int top = view.height / 2 + 1;
    return {left, top, view.width - left, view.height - top};
}

RcgRequest Request(const View& view, UINT flags, UINT maxSide = 0, HANDLE cancelled = nullptr) {
    RcgRequest request{};
    const UINT cap = maxSide ? maxSide : static_cast<UINT>(std::max(view.width, view.height));
    request.frame = {sizeof(RcgRequest), flags, view.window, view.process, cap, cancelled};
    return request;
}

RcgRequest Region(const View& view, Rect rect, UINT flags, UINT maxSide = 0) {
    auto request = Request(view, flags, maxSide);
    request.expectedWidth = view.width;
    request.expectedHeight = view.height;
    request.left = rect.left;
    request.top = rect.top;
    request.width = rect.width;
    request.height = rect.height;
    return request;
}

struct Frame {
    RcFrameResult result{sizeof(RcFrameResult), 0, 0, 0, 0, 0, nullptr, 0, 0, 0, 0};
    HRESULT hr{E_UNEXPECTED};
    Frame() = default;
    Frame(const Frame&) = delete;
    Frame& operator=(const Frame&) = delete;
    ~Frame() { if (SUCCEEDED(hr)) CoTaskMemFree(result.pixels); }
};

bool Near(const BYTE* pixel, COLORREF expected, int tolerance) {
    return std::abs(pixel[0] - GetBValue(expected)) <= tolerance &&
        std::abs(pixel[1] - GetGValue(expected)) <= tolerance &&
        std::abs(pixel[2] - GetRValue(expected)) <= tolerance;
}

void VerifyPixels(const RcFrameResult& result, const View& view, Rect rect, UINT maxSide) {
    Require(result.sourceWidth == view.width && result.sourceHeight == view.height,
        "源尺寸不符，实际 " + std::to_string(result.sourceWidth) + "×" + std::to_string(result.sourceHeight));
    Require(result.pixels && result.width > 0 && result.height > 0, "成功返回缺少像素平面");
    if (maxSide == 0) {
        Require(result.width == rect.width && result.height == rect.height, "精确输出尺寸不符");
    } else {
        Require(result.width <= rect.width && result.height <= rect.height &&
            std::max(result.width, result.height) == static_cast<int>(maxSide), "缩放输出的长边不符");
        Require(std::abs(result.width * rect.height - result.height * rect.width) <=
            std::max(rect.width, rect.height), "缩放输出的宽高比偏差超过一个像素");
    }

    int sampled = 0;
    const int marginX = maxSide ? (rect.width + result.width - 1) / result.width + 1 : 0;
    const int marginY = maxSide ? (rect.height + result.height - 1) / result.height + 1 : 0;
    for (int y = 0; y < result.height; ++y) {
        for (int x = 0; x < result.width; ++x) {
            const int sx = rect.left + (2 * x + 1) * rect.width / (2 * result.width);
            const int sy = rect.top + (2 * y + 1) * rect.height / (2 * result.height);
            const COLORREF expected = Expected(view, sx, sy);
            if (maxSide) {
                // 只比较远离滤波过渡区的色块内部，包含靠近裁切边的区域。
                if (sx - marginX <= 0 || sx + marginX >= view.width - 1 ||
                    sy - marginY <= 0 || sy + marginY >= view.height - 1 ||
                    Expected(view, sx - marginX, sy - marginY) != expected ||
                    Expected(view, sx + marginX, sy - marginY) != expected ||
                    Expected(view, sx - marginX, sy + marginY) != expected ||
                    Expected(view, sx + marginX, sy + marginY) != expected) continue;
            }
            const BYTE* pixel = result.pixels + 4 * (y * result.width + x);
            if (!Near(pixel, expected, maxSide ? 6 : 0)) {
                char detail[192]{};
                std::snprintf(detail, sizeof(detail),
                    "目标 %d 像素 (%d,%d) 对应源 (%d,%d) 实际 RGB(%u,%u,%u)，预期 RGB(%u,%u,%u)，路径 %u",
                    view.index + 1, x, y, sx, sy, pixel[2], pixel[1], pixel[0],
                    GetRValue(expected), GetGValue(expected), GetBValue(expected), result.route);
                throw std::runtime_error(detail);
            }
            ++sampled;
        }
    }
    Require(sampled >= result.width * result.height / 3, "缩放后可判定的像素过少");
}

struct Timing {
    Clock::time_point start, end;
    long long wallUs{};
    UINT route{}, setupUs{}, frameUs{}, copyUs{};
};

Timing Read(const Api& api, const View& view, const RcgRequest& request, Rect rect, bool v1 = false) {
    Frame frame;
    CheckOwner(view);
    const auto start = Clock::now();
    if (v1) {
        auto legacy = request.frame;
        legacy.bytes = sizeof(RcFrameRequest);
        frame.hr = api.readV1(&legacy, &frame.result);
    } else {
        frame.hr = api.read(&request, &frame.result);
    }
    const auto end = Clock::now();
    CheckOwner(view);
    RequireSuccess(frame.hr, v1 ? "RcFrameReadV1" : "RcgReadV2");
    const UINT scale = request.frame.maxSide < static_cast<UINT>(std::max(rect.width, rect.height))
        ? request.frame.maxSide : 0;
    VerifyPixels(frame.result, view, rect, scale);
    return {start, end, ElapsedUs(start, end), frame.result.route,
        frame.result.setupUs, frame.result.frameUs, frame.result.copyUs};
}

void PrintTiming(const char* name, Timing timing) {
    std::printf("  %s 路径 %u，调用 %lld 微秒，建立/取帧/回读 %u/%u/%u 微秒\n",
        name, timing.route, timing.wallUs, timing.setupUs, timing.frameUs, timing.copyUs);
}

// Copy in the visitor. No native pointer may be retained after the call returns.
struct VisitData {
    int calls{};
    UINT pitch{};
    DWORD thread{GetCurrentThreadId()};
    HANDLE revoke{};
    HRESULT disposition{S_OK};
    RcFrameResult seen{};
    std::vector<BYTE> copy;
};

HRESULT WINAPI CopyPlane(const RcFrameResult* plane, UINT pitch, void* param) noexcept {
    if (!param) return E_POINTER;
    auto& data = *static_cast<VisitData*>(param);
    if (++data.calls != 1 || GetCurrentThreadId() != data.thread || !plane ||
        plane->bytes != sizeof(RcFrameResult) || !plane->pixels || plane->width <= 0 ||
        plane->height <= 0 || plane->width > 16384 || plane->height > 16384 ||
        1LL * plane->width * plane->height > 32000000 || pitch > 131072 ||
        pitch < 4U * static_cast<UINT>(plane->width)) return E_INVALIDARG;
    data.seen = *plane;
    data.seen.pixels = nullptr;
    data.pitch = pitch;
    const auto row = 4ULL * plane->width;
    try {
        data.copy.resize(row * plane->height);
        for (int y = 0; y < plane->height; ++y)
            std::copy_n(plane->pixels + static_cast<size_t>(y) * pitch, row, data.copy.data() + row * y);
    } catch (...) { return E_OUTOFMEMORY; }
    if (data.revoke && !SetEvent(data.revoke)) return E_FAIL;
    return data.disposition;
}

void Visit(const Api& api, const View& view, const RcgRequest& request, Rect rect, UINT cap = 0) {
    VisitData data;
    Frame meta;
    CheckOwner(view);
    auto hr = api.visit(&request, &meta.result, CopyPlane, &data);
    auto& m = meta.result;
    Require(hr == S_OK && m.pixels == nullptr && m.bytes == sizeof(m) && data.calls == 1,
        "同步传递或所有权错误 " + Hr(hr));
    Require(m.width == data.seen.width && m.height == data.seen.height &&
        m.sourceWidth == data.seen.sourceWidth && m.sourceHeight == data.seen.sourceHeight &&
        m.route == data.seen.route, "返回的尺寸或路径与回调不符");
    if (!cap) Require(m.route == (request.width ? RcgRegion : RcgFull), "精确读取路径不符");
    // A subsequent read may recycle the staging texture. The copy must stay valid.
    Read(api, view, Request(view, RcFrameExact), Whole(view));
    data.seen.pixels = data.copy.data();
    VerifyPixels(data.seen, view, rect, cap);
    std::printf("  %d × %d，有效行 %d 字节，实际行距 %u 字节，路径 %u\n",
        m.width, m.height, m.width * 4, data.pitch, m.route);
}

void RejectVisit(const Api& api, const View& view, HRESULT disposition, bool before, bool during) {
    Event stop;
    auto q = Request(view, RcFrameExact, 0, stop.handle);
    if (before) Require(SetEvent(stop.handle) != FALSE, "预置取消失败");
    VisitData data;
    data.revoke = during ? stop.handle : nullptr;
    data.disposition = disposition;
    Frame meta;
    auto hr = api.visit(&q, &meta.result, CopyPlane, &data);
    Require(FAILED(hr) && meta.result.pixels == nullptr && !meta.result.width && !meta.result.height &&
        data.calls == (before ? 0 : 1) && (disposition != E_ACCESSDENIED || hr == E_ACCESSDENIED),
        "错误被吞掉、取消后仍回调或泄漏视图 " + Hr(hr));
}

struct Paired {
    VisitData full{}, thumbnail{};
    int calls{};
};

HRESULT WINAPI CopyBoth(const RcFrameResult* plane, UINT pitch, void* context) noexcept {
    if (!context || !plane) return E_POINTER;
    auto& data = *static_cast<Paired*>(context);
    switch (++data.calls) {
    case 1:
        if (plane->route != RcgFull) return E_UNEXPECTED;
        return CopyPlane(plane, pitch, &data.full);
    case 2:
        if (plane->route != RcgDirect && plane->route != RcgScaled) return E_UNEXPECTED;
        return CopyPlane(plane, pitch, &data.thumbnail);
    default:
        return E_UNEXPECTED;
    }
}

void ReadPair(const Api& api, const View& view, UINT cap) {
    auto q = Request(view, RcFrameExact, cap);
    Paired data;
    Frame meta;
    CheckOwner(view);
    auto hr = api.pair(&q, &meta.result, CopyBoth, &data);
    CheckOwner(view);
    const auto& m = meta.result;
    const bool scaled = static_cast<UINT>(std::max(view.width, view.height)) > cap;
    Require(hr == S_OK && !m.pixels && m.bytes == sizeof(m) && m.route == RcgFull &&
        m.width == view.width && m.height == view.height && m.sourceWidth == view.width &&
        m.sourceHeight == view.height && data.calls == (scaled ? 2 : 1),
        "双平面结果、顺序或所有权错误 " + Hr(hr));
    data.full.seen.pixels = data.full.copy.data();
    VerifyPixels(data.full.seen, view, Whole(view), 0);
    if (scaled) {
        data.thumbnail.seen.pixels = data.thumbnail.copy.data();
        VerifyPixels(data.thumbnail.seen, view, Whole(view), cap);
    }
}

void RejectPair(const Api& api, const RcgRequest& q, int calls, HRESULT disposition,
    HANDLE signal = nullptr) {
    Paired data;
    auto& last = calls == 2 ? data.thumbnail : data.full;
    last.revoke = signal;
    last.disposition = disposition;
    Frame meta;
    meta.result.width = 7;
    auto hr = api.pair(&q, &meta.result, CopyBoth, &data);
    Require(FAILED(hr) && data.calls == calls && !meta.result.pixels && !meta.result.width &&
        !meta.result.height && !meta.result.route && (disposition != E_ACCESSDENIED || hr == disposition),
        "双平面失败后仍返回结果、错误回调或忽略取消 " + Hr(hr));
}

void RejectRead(const Api& api, const View& view, const RcgRequest& request, const char* name) {
    CheckOwner(view);
    Frame frame;
    frame.hr = api.read(&request, &frame.result);
    CheckOwner(view);
    std::printf("  %s返回 %s\n", name, Hr(frame.hr).c_str());
    Require(FAILED(frame.hr), std::string(name) + "仍然成功");
}

RcFrameResult SentinelResult(BYTE& pixel) {
    return {sizeof(RcFrameResult), 7, 13, 17, 19, 23, &pixel, 29, 31, 37, 41};
}

void RequireClearedResult(const RcFrameResult& result, const std::string& operation) {
    Require(result.bytes == sizeof(RcFrameResult), operation + "：输出结构大小变化");
    Require(!result.pixels && !result.route && !result.width && !result.height &&
        !result.sourceWidth && !result.sourceHeight, operation + "：仍有像素、路径或尺寸");
    Require(!result.setupUs && !result.frameUs && !result.copyUs && !result.reserved,
        operation + "：仍有计时或保留字段");
}

template <class ReadFn, class RequestType>
void RejectReadWithSentinel(ReadFn read, const RequestType* request, const std::string& operation) {
    BYTE sentinel = 0xA5;
    Frame frame;
    frame.result = SentinelResult(sentinel);
    const HRESULT hr = read(request, &frame.result);
    // Free an unexpectedly successful allocation without freeing the caller's sentinel.
    if (hr == S_OK && frame.result.pixels != &sentinel) frame.hr = hr;
    Require(FAILED(hr), operation + "：预期失败，实际返回 " + Hr(hr));
    RequireClearedResult(frame.result, operation);
}

void RejectInvalidReads(const Api& api, const View& view) {
    CheckOwner(view);
    auto request = Request(view, RcFrameExact);
    auto legacy = request.frame;
    legacy.bytes = sizeof(RcFrameRequest) - 1;
    RejectReadWithSentinel(api.readV1, static_cast<const RcFrameRequest*>(nullptr), "V1 空请求");
    RejectReadWithSentinel(api.readV1, &legacy, "V1 请求结构过短");
    RejectReadWithSentinel(api.read, static_cast<const RcgRequest*>(nullptr), "V2 空请求");
    --request.frame.bytes;
    RejectReadWithSentinel(api.read, &request, "V2 请求结构过短");
    request.frame.bytes = sizeof(RcgRequest);
    request.left = 1;
    RejectReadWithSentinel(api.read, &request, "V2 不完整的源像素区域");
}

HRESULT WINAPI UnexpectedPlane(const RcFrameResult*, UINT, void* context) noexcept {
    ++*static_cast<std::atomic<unsigned>*>(context);
    return E_UNEXPECTED;
}

HRESULT WINAPI UnexpectedPreview(const RcFrameResult* plane, void* context) noexcept {
    return UnexpectedPlane(plane, 0, context);
}

void RequireCancelledBorrow(RcgVisitV2Fn borrow, const View& view, UINT flags,
    const std::string& operation) {
    Event cancel(FALSE, TRUE);
    const auto request = Request(view, flags, 160, cancel.handle);
    BYTE sentinel = 0xA5;
    auto metadata = SentinelResult(sentinel);
    std::atomic<unsigned> callbacks{0};
    const HRESULT hr = borrow(&request, &metadata, UnexpectedPlane, &callbacks);
    Require(FAILED(hr) && callbacks == 0, operation + "：取消后未失败或仍有回调，返回 " + Hr(hr));
    RequireClearedResult(metadata, operation);
}

void CheckScaledForms(const Api& api, const View& view, UINT features) {
    if (!(features & RcgScaledForms)) return;
    Require((features & (RcgScale | RcgNativeForms)) == (RcgScale | RcgNativeForms),
        "缩放表单缺少前置能力");
    constexpr UINT flags = RcFrameClassic | RcFrameScaleForm;
    auto q = Request(view, flags, 160);
    auto v1 = q.frame;
    v1.bytes = sizeof(RcFrameRequest);
    RejectReadWithSentinel(api.readV1, &v1, "V1 不接受 V2 的新标志");
    auto noForm = Request(view, RcFrameScaleForm, 160);
    RejectReadWithSentinel(api.read, &noForm, "缺少表单许可");
    auto invalid = Request(view, flags | RcFrameExact, 160);
    RejectReadWithSentinel(api.read, &invalid, "精确像素不能走表单缩放");
    auto big = Request(view, flags, 1441);
    RejectReadWithSentinel(api.read, &big, "超长预览");
    auto crop = Region(view, Whole(view), flags, 160);
    RejectReadWithSentinel(api.read, &crop, "源像素区域不能走表单缩放");

    BYTE sentinel = 0xA5;
    std::atomic<unsigned> callbacks{0};
    auto meta = SentinelResult(sentinel);
    Require(api.visit(&crop, &meta, UnexpectedPlane, &callbacks) == E_INVALIDARG &&
        callbacks == 0, "Visit 接受了带区域的表单缩放");
    RequireClearedResult(meta, "Visit 拒绝区域");
    meta = SentinelResult(sentinel);
    Require(api.pair(&invalid, &meta, UnexpectedPlane, &callbacks) == E_INVALIDARG &&
        callbacks == 0, "Pair 接受了缩放标志");
    RequireClearedResult(meta, "Pair 拒绝缩放");
    Event cancel;
    auto watch = Request(view, flags | RcFrameBurst, 160, cancel.handle);
    Require(api.watch(&watch, 33, 100, UnexpectedPreview, &callbacks) == E_INVALIDARG &&
        callbacks == 0, "Watch 接受了缩放标志");
    RequireCancelledBorrow(api.visit, view, flags, "Visit 缩放表单预取消");
    Event stopped(FALSE, TRUE);
    auto aborted = Request(view, flags, 160, stopped.handle);
    RejectReadWithSentinel(api.read, &aborted, "Read 缩放表单预取消");

    // The fixture is a plain Win32 window. Even a host hint cannot make
    // it eligible for a classic-form result. Expect a normal fresh capture.
    auto normal = Read(api, view, q, Whole(view));
    Require(normal.route == RcgScaled || normal.route == RcgDirect, "非表单没有走标准缩放");
    PrintTiming("V2 非表单回退", normal);
}

void CancelReadsAndBorrows(const Api& api, const View& view, UINT features) {
    CheckOwner(view);
    for (const UINT flags : {UINT{RcFrameExact}, UINT{RcFrameExact | RcFrameClassic}}) {
        if ((flags & RcFrameClassic) && !(features & RcgNativeForms)) continue;
        const std::string mode = (flags & RcFrameClassic) ? "，RcFrameClassic" : "";
        Event cancelV1(FALSE, TRUE);
        auto legacy = Request(view, flags, 160, cancelV1.handle).frame;
        legacy.bytes = sizeof(RcFrameRequest);
        RejectReadWithSentinel(api.readV1, &legacy, "V1 预置自动重置取消事件" + mode);

        Event cancelV2(FALSE, TRUE);
        const auto request = Request(view, flags, 160, cancelV2.handle);
        RejectReadWithSentinel(api.read, &request, "V2 预置自动重置取消事件" + mode);
        RequireCancelledBorrow(api.visit, view, flags, "Visit 预置自动重置取消事件" + mode);
    }
    RequireCancelledBorrow(api.pair, view, RcFrameExact, "Pair 预置自动重置取消事件");
}

void ReadConcurrently(const Api& api, const Fixtures& fixtures, int count) {
    constexpr int rounds = 12;
    std::array<std::array<Timing, rounds>, kTargetCount> timings{};
    std::array<std::exception_ptr, kTargetCount> failures{};
    std::barrier nextRound(count);
    std::vector<std::jthread> threads;
    threads.reserve(count);
    try {
        for (int lane = 0; lane < count; ++lane) {
            threads.emplace_back([&, lane] {
                try {
                    ComApartment com;
                    for (int round = 0; round < rounds; ++round) {
                        nextRound.arrive_and_wait();
                        const auto& view = fixtures.views[(lane + round) % count];
                        auto rect = Whole(view);
                        auto request = Request(view, RcFrameExact);
                        if ((lane + round / count) % 3 == 1) {
                            rect = Corner(view);
                            request = Region(view, rect, RcFrameExact);
                        }
                        if ((lane + round / count) % 3 == 2) request = Request(view, 0, 144);
                        timings[lane][round] = Read(api, view, request, rect);
                    }
                } catch (...) {
                    failures[lane] = std::current_exception();
                    nextRound.arrive_and_drop();
                }
            });
        }
    } catch (...) {
        for (int missing = static_cast<int>(threads.size()); missing < count; ++missing) nextRound.arrive_and_drop();
        throw;
    }
    for (auto& thread : threads) thread.join();
    for (const auto& failure : failures) if (failure) std::rethrow_exception(failure);
    int peak = 0;
    std::vector<long long> wall;
    for (int lane = 0; lane < count; ++lane) {
        for (int round = 0; round < rounds; ++round) {
            const auto& timing = timings[lane][round];
            int simultaneous = 0;
            for (int other = 0; other < count; ++other) {
                const auto& interval = timings[other][round];
                if (interval.start <= timing.start && timing.start < interval.end) ++simultaneous;
            }
            peak = std::max(peak, simultaneous);
            wall.push_back(timing.wallUs);
        }
    }
    std::sort(wall.begin(), wall.end());
    const size_t p95 = (95 * wall.size() + 99) / 100 - 1;
    std::printf("  %d 个目标，%zu 次读，最多 %d 个调用重叠，调用 P50/P95/最大 %lld/%lld/%lld 微秒\n",
        count, wall.size(), peak, wall[wall.size() / 2], wall[p95], wall.back());
    Require(peak >= 2, "未观察到读任务重叠");
}

enum class WatchMode { Stop, Revoke, Reject };
constexpr UINT kWatchSide = 160;

struct WatchState {
    const View& view;
    const WatchMode mode;
    const Event firstPlane;
    const DWORD caller{GetCurrentThreadId()};
    std::atomic<unsigned> checks{0}, planes{0}, late{0}, wrongThread{0};
    std::atomic<bool> returned{false};
    std::exception_ptr failure;

    WatchState(const View& view, WatchMode mode) : view(view), mode(mode) {}
};

HRESULT WINAPI Preview(const RcFrameResult* borrowed, void* context) noexcept {
    auto& watch = *static_cast<WatchState*>(context);
    if (watch.returned) {
        ++watch.late;
        return E_ABORT;
    }
    if (GetCurrentThreadId() != watch.caller) {
        ++watch.wrongThread;
        return E_UNEXPECTED;
    }
    try {
        CheckOwner(watch.view);
        if (!borrowed) {
            ++watch.checks;
            return watch.mode == WatchMode::Reject ? E_ABORT : S_OK;
        }
        ++watch.planes;
        VerifyPixels(*borrowed, watch.view, Whole(watch.view), kWatchSide);
        SetEvent(watch.firstPlane.handle);
        if (watch.mode == WatchMode::Reject) return E_ABORT;
        return watch.mode == WatchMode::Stop ? S_FALSE : S_OK;
    } catch (...) {
        watch.failure = std::current_exception();
        return E_UNEXPECTED;
    }
}

void BoxContract(const Api& api, Fixtures& fixtures) {
    static_assert(sizeof(RcgPreviewBox)==36);
    const auto& view=fixtures.views[0];
    Event cancel;
    WatchState watch(view, WatchMode::Reject);
    auto request=Request(view,RcFrameBurst,1440,cancel.handle);
    const UINT w=static_cast<UINT>(view.width),h=static_cast<UINT>(view.height);
    RcgPreviewBox box{sizeof(RcgPreviewBox),w,h,w,h,7,11,w-7,h-11};
    const auto reject=[&](const RcgPreviewBox* data){
        auto hr=api.watchBox(&request,data,33,1000,Preview,&watch);
        Require(hr==E_INVALIDARG && !watch.checks && !watch.planes,"无效选区进入观察");
    };
    reject(nullptr);
    auto bad=box; --bad.bytes; reject(&bad);
    bad=box; bad.top=0xFFFFFFFF; reject(&bad);
    bad=box; ++bad.left; reject(&bad);
    bad=box; bad.width=0; reject(&bad);
    bad=box; bad.height=0xFFFFFFFF; reject(&bad);
    bad=box; bad.previewHeight--; bad.height--; reject(&bad);
    bad=box; bad.sourceWidth=16385; reject(&bad);
    request.left=1; reject(&box); request.left=0;
    request.frame.flags|=RcFrameExact; reject(&box); request.frame.flags=RcFrameBurst;
    Require(api.watchBox(&request,&box,33,1000,Preview,&watch)==E_ABORT &&
        watch.checks==1 && !watch.planes,"初次检查拒绝后仍交付像素");
    SetEvent(cancel.handle);
    Require(api.watchBox(&request,&box,33,1000,Preview,&watch)==E_ABORT &&
        watch.checks==1 && !watch.planes,"预先撤回后仍进入检查");
}

template <class WatchCall>
void RequireCancelledWatch(const View& view, const char* operation, WatchCall call) {
    Event cancel(FALSE, TRUE);
    const auto request = Request(view, RcFrameBurst, 1440, cancel.handle);
    std::atomic<unsigned> callbacks{0};
    const HRESULT hr = call(&request, &callbacks);
    Require(FAILED(hr) && callbacks == 0,
        std::string(operation) + "：取消后未失败或仍有回调，返回 " + Hr(hr));
}

void CancelWatches(const Api& api, const View& view) {
    CheckOwner(view);
    const UINT width = static_cast<UINT>(view.width);
    const UINT height = static_cast<UINT>(view.height);
    const RcgPreviewBox box{sizeof(RcgPreviewBox), width, height, width, height,
        width - 1, height - 1, 1, 1};
    RequireCancelledWatch(view, "Watch", [&](const RcgRequest* request, void* context) {
        return api.watch(request, 33, 1000, UnexpectedPreview, context);
    });
    RequireCancelledWatch(view, "WatchBox", [&](const RcgRequest* request, void* context) {
        return api.watchBox(request, &box, 33, 1000, UnexpectedPreview, context);
    });
    RequireCancelledWatch(view, "WatchPlane 整窗", [&](const RcgRequest* request, void* context) {
        return api.watchPlane(request, nullptr, 33, 1000, UnexpectedPlane, context);
    });
    RequireCancelledWatch(view, "WatchPlane 框选", [&](const RcgRequest* request, void* context) {
        return api.watchPlane(request, &box, 33, 1000, UnexpectedPlane, context);
    });
}

struct WatchPlaneState {
    VisitData plane;
    unsigned checks{};
    HRESULT callbackError{S_OK};
    HRESULT privacyResponse{S_OK};
};

HRESULT WINAPI CopyWatchPlane(const RcFrameResult* borrowed, UINT pitch, void* context) noexcept {
    auto& state = *static_cast<WatchPlaneState*>(context);
    if (GetCurrentThreadId() != state.plane.thread) return state.callbackError = E_UNEXPECTED;
    if (!borrowed) {
        ++state.checks;
        if (pitch != 0) return state.callbackError = E_INVALIDARG;
        return state.privacyResponse;
    }
    if (!state.checks) return state.callbackError = E_UNEXPECTED;
    const HRESULT hr = CopyPlane(borrowed, pitch, &state.plane);
    if (hr != S_OK) return state.callbackError = hr;
    return S_FALSE;
}

VisitData ObserveOnePlane(const Api& api, const View& view, const RcgRequest& request,
    const RcgPreviewBox* box, const char* operation) {
    WatchPlaneState state;
    CheckOwner(view);
    const HRESULT hr = api.watchPlane(&request, box, 33, 1000, CopyWatchPlane, &state);
    CheckOwner(view);
    RequireSuccess(hr, operation);
    Require(state.callbackError == S_OK && state.checks > 0 && state.plane.calls == 1,
        std::string(operation) + "：隐私检查、回调线程、平面数量或行距无效");
    return std::move(state.plane);
}

void WatchPlanePixels(const Api& api, const View& view) {
    Event fullCancel;
    const auto fullRequest = Request(view, RcFrameBurst, kWatchSide, fullCancel.handle);
    auto full = ObserveOnePlane(api, view, fullRequest, nullptr, "WatchPlane 整窗");
    Require(full.seen.route == RcgScaled || full.seen.route == RcgDirect,
        "WatchPlane 整窗缩放路径不符");
    full.seen.pixels = full.copy.data();
    VerifyPixels(full.seen, view, Whole(view), kWatchSide);

    const UINT previewWidth = static_cast<UINT>(full.seen.width);
    const UINT previewHeight = static_cast<UINT>(full.seen.height);
    const RcgPreviewBox box{sizeof(RcgPreviewBox),
        static_cast<UINT>(full.seen.sourceWidth), static_cast<UINT>(full.seen.sourceHeight),
        previewWidth, previewHeight, 7, 11, previewWidth - 7, previewHeight - 11};
    Event boxCancel;
    const auto boxRequest = Request(view, RcFrameBurst, kWatchSide, boxCancel.handle);
    const auto tile = ObserveOnePlane(api, view, boxRequest, &box, "WatchPlane 框选");
    Require(tile.seen.route == RcgPreviewTile && tile.seen.width == static_cast<INT>(box.width) &&
        tile.seen.height == static_cast<INT>(box.height) &&
        tile.seen.sourceWidth == full.seen.sourceWidth && tile.seen.sourceHeight == full.seen.sourceHeight,
        "WatchPlane 框选的路线、输出尺寸或完整源尺寸不符");
    const size_t rowBytes = static_cast<size_t>(box.width) * 4;
    for (UINT y = 0; y < box.height; ++y) {
        const BYTE* expected = full.copy.data() + (static_cast<size_t>(box.top + y) * previewWidth + box.left) * 4;
        const BYTE* actual = tile.copy.data() + y * rowBytes;
        Require(std::equal(actual, actual + rowBytes, expected),
            "WatchPlane 框选与整窗预览像素不符，框内行 " + std::to_string(y));
    }
}

void WatchPlaneRejects(const Api& api, const View& view) {
    Event cancel;
    const auto request = Request(view, RcFrameBurst, 1440, cancel.handle);
    const UINT width = static_cast<UINT>(view.width);
    const UINT height = static_cast<UINT>(view.height);
    const RcgPreviewBox box{sizeof(RcgPreviewBox), width, height, width, height, 7, 11, width - 7, height - 11};
    std::atomic<unsigned> callbacks{0};
    const auto reject = [&](const RcgPreviewBox& invalid, const char* description) {
        const HRESULT hr = api.watchPlane(&request, &invalid, 33, 1000, UnexpectedPlane, &callbacks);
        Require(hr == E_INVALIDARG && callbacks == 0,
            std::string("WatchPlane 非法框选：") + description + "，返回 " + Hr(hr));
    };
    auto invalid = box;
    --invalid.bytes;
    reject(invalid, "结构过短");
    invalid = box;
    invalid.width = 0;
    reject(invalid, "零宽");
    invalid = box;
    ++invalid.left;
    reject(invalid, "越过右边界");
    invalid = box;
    invalid.top = 0xFFFFFFFF;
    reject(invalid, "起点越界");
    invalid = box;
    invalid.height = 0xFFFFFFFF;
    reject(invalid, "终点溢出");
    invalid = box;
    --invalid.previewHeight;
    --invalid.height;
    reject(invalid, "预览网格尺寸不符");

    WatchPlaneState state;
    state.privacyResponse = E_ACCESSDENIED;
    const HRESULT hr = api.watchPlane(&request, &box, 33, 1000, CopyWatchPlane, &state);
    Require(hr == E_ACCESSDENIED && state.callbackError == S_OK && state.checks == 1 &&
        state.plane.calls == 0, "WatchPlane 初次隐私检查拒绝后仍回调或未报告错误，返回 " + Hr(hr));
}

void Observe(const Api& api, Fixtures& fixtures, WatchMode mode) {
    constexpr UINT durationMs = 750;
    const auto& view = fixtures.views[0];
    WatchState watch(view, mode);
    Event cancel;
    Clock::time_point revokeStart;
    std::jthread revoker;
    if (mode == WatchMode::Revoke) {
        revoker = std::jthread([&] {
            WaitForSingleObject(watch.firstPlane.handle, durationMs / 2);
            std::this_thread::sleep_for(80ms);
            revokeStart = Clock::now();
            SetEvent(cancel.handle);
        });
    }
    auto request = Request(view, RcFrameBurst, kWatchSide, cancel.handle);
    CheckOwner(view);
    const auto start = Clock::now();
    HRESULT hr = api.watch(&request, 50, durationMs, Preview, &watch);
    watch.returned = true;
    const auto done = Clock::now();
    const auto checks = watch.checks.load();
    const auto planes = watch.planes.load();
    if (revoker.joinable()) revoker.join();
    fixtures.SetPhase(0, view.phase + 1);
    std::this_thread::sleep_for(200ms);
    api.close(view.window);
    std::this_thread::sleep_for(100ms);
    CheckOwner(view);

    std::printf("  返回 %s，空帧检查 %u，像素回调 %u，返回后 %u，历时 %lld 毫秒\n",
        Hr(hr).c_str(), checks, planes, watch.late.load(), ElapsedUs(start, done) / 1000);
    Require(watch.late == 0 && watch.checks == checks && watch.planes == planes, "停止后仍发出回调");
    Require(watch.wrongThread == 0, "回调未运行在调用者线程");
    if (watch.failure) std::rethrow_exception(watch.failure);
    if (mode == WatchMode::Reject) {
        Require(checks + planes == 1 && FAILED(hr), "宿主拒绝后观察未失败或仍回调");
        return;
    }
    Require(planes > 0, "观察没有提供可验证的预览");
    if (mode == WatchMode::Stop) {
        RequireSuccess(hr, "观察主动停止");
        Require(planes == 1 && ElapsedUs(start, done) < (durationMs - 50) * 1000, "S_FALSE 未即时停止观察");
    } else {
        Require(done >= revokeStart && ElapsedUs(start, done) < (durationMs - 50) * 1000,
            "撤销事件未在观察期限前结束调用");
        std::printf("  设置信号至调用返回 %lld 微秒\n", ElapsedUs(revokeStart, done));
    }
}

struct Resources {
    DWORD handles{}, gdi{}, user{};
    SIZE_T privateBytes{};
};

constexpr SIZE_T kMiB = 1024 * 1024;

Resources Measure() {
    Resources result;
    HANDLE process = GetCurrentProcess();
    PROCESS_MEMORY_COUNTERS_EX memory{};
    Require(GetProcessHandleCount(process, &result.handles) &&
        GetProcessMemoryInfo(process, reinterpret_cast<PROCESS_MEMORY_COUNTERS*>(&memory), sizeof(memory)),
        "读取本进程资源计数失败");
    result.privateBytes = memory.PrivateUsage;
    result.gdi = GetGuiResources(process, GR_GDIOBJECTS);
    result.user = GetGuiResources(process, GR_USEROBJECTS);
    return result;
}

void PrintResources(const char* name, Resources from, Resources to) {
    std::printf("  %s：句柄 %lu→%lu，GDI %lu→%lu，USER %lu→%lu，私有提交 %.2f→%.2f MiB\n",
        name, from.handles, to.handles, from.gdi, to.gdi, from.user, to.user,
        static_cast<double>(from.privateBytes) / kMiB, static_cast<double>(to.privateBytes) / kMiB);
}

void CheckBound(Resources from, Resources to) {
    Require(to.handles <= from.handles + 16 && to.gdi <= from.gdi + 4 &&
        to.user <= from.user + 4 && to.privateBytes <= from.privateBytes + 32 * kMiB,
        "观察到本进程资源超过回归阈值");
}

void Idle(const Api& api, Fixtures& fixtures, unsigned idleMs) {
    auto& view = fixtures.views[0];
    PrintTiming("空闲前精确读", Read(api, view, Request(view, RcFrameExact), Whole(view)));
    auto before = Measure();
    std::printf("  %u 毫秒内不发起读或观察\n", idleMs);
    std::this_thread::sleep_for(std::chrono::milliseconds(idleMs));
    fixtures.SetPhase(0, view.phase + 1);
    PrintTiming("空闲后首个精确读", Read(api, view, Request(view, RcFrameExact), Whole(view)));
    const auto after = Measure();
    PrintResources("空闲前后", before, after);
    CheckBound(before, after);
}

void CloseAndMeasure(const Api& api, const Fixtures& fixtures, int count) {
    auto cycle = [&] {
        for (int i = 0; i < count; ++i) {
            const auto& view = fixtures.views[i];
            Read(api, view, Request(view, RcFrameExact), Whole(view));
        }
        const auto& first = fixtures.views[0];
        const auto& other = fixtures.views[1];
        api.close(first.window);
        Read(api, other, Request(other, RcFrameExact), Whole(other));
        Read(api, first, Request(first, RcFrameExact), Whole(first));
        api.close(nullptr);
    };
    cycle();
    cycle();
    std::this_thread::sleep_for(250ms);
    const auto baseline = Measure();
    for (int batch = 1; batch <= 8; ++batch) {
        cycle();
        cycle();
        std::this_thread::sleep_for(250ms);
        auto label = "第 " + std::to_string(batch * 2) + " 轮关闭后";
        PrintResources(label.c_str(), baseline, Measure());
    }
    std::this_thread::sleep_for(1500ms);
    const auto settled = Measure();
    PrintResources("末轮关闭再等 1500 毫秒", baseline, settled);
    CheckBound(baseline, settled);
}

template <class Case>
int RunCase(const char* name, Case run) {
    std::printf("[运行] %s\n", name);
    try {
        run();
        std::printf("[通过] %s\n", name);
        return 0;
    } catch (const std::exception& error) {
        std::printf("[失败] %s：%s\n", name, error.what());
        return 1;
    }
}

int Run(unsigned idleMs, bool inputDesktop) {
    CheckDesktop(inputDesktop);
    std::printf("[桌面] %s\n", inputDesktop ? "当前输入桌面，仅置底测试窗" : "隔离桌面");
    SetPixelMode();
    ComApartment com;
    Fixtures fixtures(inputDesktop);
    Api api;
    RcgInfo info{sizeof(RcgInfo), 0, 0, 0, 0, 0};
    const int queryFailed = RunCase("RcgQueryV2 公开版本与范围", [&] {
        RequireSuccess(api.query(&info), "RcgQueryV2");
        std::printf("  ABI %u，能力 0x%02X，像素上限 %u，长边上限 %u，目标上限 %u\n",
            info.abi, info.features, info.maxPixels, info.maxSide, info.maxTargets);
        constexpr UINT expected = RcgScale | RcgCrop | RcgCancel | RcgPerWindow |
            RcgWatch | RcgVisit | RcgPair | RcgWatchBox | RcgWatchPlane;
        Require(info.abi == 2 && (info.features & expected) == expected, "ABI 或所需能力不符");
        Require(info.maxSide >= 352 && info.maxPixels >= 352 * 264 && info.maxTargets >= 2,
            "报告的上限无法覆盖本套测试");
    });
    if (queryFailed) return 1;

    int failures = 0;
    const auto& view = fixtures.views[0];
    int targetCount = static_cast<int>(std::min(info.maxTargets, static_cast<UINT>(kTargetCount)));
    failures += RunCase("V2 缩放表单协商、取消与非表单回退", [&] { CheckScaledForms(api, view, info.features); });
    failures += RunCase("Read V1/V2 无效请求清空已填充的输出", [&] { RejectInvalidReads(api, view); });
    failures += RunCase("Read V1/V2、Visit、Pair 预置自动重置取消事件", [&] {
        CancelReadsAndBorrows(api, view, info.features);
    });
    failures += RunCase("Watch、WatchBox、WatchPlane 预置自动重置取消事件", [&] { CancelWatches(api, view); });
    failures += RunCase("RcFrameReadV1 逐像素精确读", [&] {
        PrintTiming("V1 全帧", Read(api, view, Request(view, RcFrameExact), Whole(view), true));
    });
    failures += RunCase("RcgReadV2 全帧精确与预览色彩", [&] {
        PrintTiming("V2 全帧", Read(api, view, Request(view, RcFrameExact), Whole(view)));
        PrintTiming("V2 全窗预览", Read(api, view, Request(view, 0, 160), Whole(view)));
    });
    failures += RunCase("RcgReadV2 右下裁切、单列边界与区域预览", [&] {
        auto corner = Corner(view);
        PrintTiming("逐像素裁切", Read(api, view, Region(view, corner, RcFrameExact), corner));
        Rect edge{view.width - 1, 0, 1, view.height};
        PrintTiming("最右一列", Read(api, view, Region(view, edge, RcFrameExact), edge));
        PrintTiming("裁切后预览", Read(api, view, Region(view, corner, 0, 144), corner));
    });
    failures += RunCase("RcgVisitV2 同步借用与副本独立", [&] {
        Visit(api, view, Request(view, RcFrameExact), Whole(view));
        Visit(api, view, Request(view, 0, 160), Whole(view), 160);
    });
    failures += RunCase("RcgVisitV2 非紧凑行距、边界和缩放", [&] {
        Rect edge{view.width - 1, 0, 1, view.height};
        Visit(api, view, Region(view, edge, RcFrameExact), edge);
        auto area = Corner(view);
        Visit(api, view, Region(view, area, RcFrameExact), area);
        Visit(api, view, Region(view, area, 0, 144), area, 144);
    });
    failures += RunCase("RcgVisitV2 回调拒绝、读取前与回调中取消", [&] {
        RejectVisit(api, view, E_ACCESSDENIED, false, false);
        RejectVisit(api, view, S_FALSE, false, false);
        RejectVisit(api, view, S_OK, true, false);
        RejectVisit(api, view, S_OK, false, true);
        auto q = Request(view, RcFrameExact);
        Frame meta;
        Require(api.visit(&q, &meta.result, nullptr, nullptr) == E_INVALIDARG, "空回调未拒绝");
        Visit(api, view, q, Whole(view));
    });
    failures += RunCase("RcgPairV2 同帧原图和预览，小尺寸只回调一次", [&] {
        ReadPair(api, view, 160);
        fixtures.SetPhase(0, view.phase + 1);
        ReadPair(api, view, 144);
        ReadPair(api, view, 320);
        ReadPair(api, view, 1440);
    });
    failures += RunCase("RcgPairV2 单平面拒绝使整组失效，撤销停止回调", [&] {
        auto q = Request(view, RcFrameExact, 160);
        RejectPair(api, q, 1, E_ACCESSDENIED);
        RejectPair(api, q, 2, S_FALSE);
        RejectPair(api, q, 2, E_ACCESSDENIED);
        for (int calls : {1, 2}) {
            Event cancel;
            auto cancellable = Request(view, RcFrameExact, 144, cancel.handle);
            RejectPair(api, cancellable, calls, S_OK, cancel.handle);
            RejectPair(api, cancellable, 0, S_OK);
        }
        ReadPair(api, view, 160);
    });
    failures += RunCase("RcgPairV2 拒绝区域、非精确、越界和缺失回调", [&] {
        RejectPair(api, Region(view, Corner(view), RcFrameExact, 144), 0, S_OK);
        RejectPair(api, Request(view, 0, 160), 0, S_OK);
        RejectPair(api, Request(view, RcFrameExact, 127), 0, S_OK);
        RejectPair(api, Request(view, RcFrameExact, 1441), 0, S_OK);
        auto q = Request(view, RcFrameExact, 144);
        Frame meta;
        Require(api.pair(&q, &meta.result, nullptr, nullptr) == E_INVALIDARG, "空回调未拒绝");
    });
    failures += RunCase("RcgReadV2 尺寸改变后旧区域失效", [&] {
        auto before = Corner(view);
        auto old = Region(view, before, RcFrameExact);
        Read(api, view, old, before);
        fixtures.Resize(0, 352, 264);
        ReadPair(api, view, 160);
        RejectRead(api, view, old, "旧尺寸区域");
        auto after = Corner(view);
        PrintTiming("新尺寸全帧", Read(api, view, Request(view, RcFrameExact), Whole(view)));
        PrintTiming("新尺寸区域", Read(api, view, Region(view, after, RcFrameExact), after));
    });
    failures += RunCase("RcgReadV2 预置取消信号", [&] {
        Event cancel;
        auto request = Request(view, RcFrameExact, 0, cancel.handle);
        Read(api, view, request, Whole(view));
        Require(SetEvent(cancel.handle), "设置取消事件失败");
        RejectRead(api, view, request, "已取消读");
    });
    failures += RunCase("多目标并发交错读", [&] { ReadConcurrently(api, fixtures, targetCount); });
    failures += RunCase("RcgWatchBoxV2 边界和拒绝", [&] { BoxContract(api, fixtures); });
    failures += RunCase("RcgWatchPlaneV2 整窗行距与框选逐字节一致", [&] { WatchPlanePixels(api, view); });
    failures += RunCase("RcgWatchPlaneV2 拒绝非法框选和宿主隐私拒绝", [&] { WatchPlaneRejects(api, view); });
    failures += RunCase("RcgWatchV2 S_FALSE 停止", [&] { Observe(api, fixtures, WatchMode::Stop); });
    failures += RunCase("RcgWatchV2 事件撤销", [&] { Observe(api, fixtures, WatchMode::Revoke); });
    failures += RunCase("RcgWatchV2 宿主返回错误", [&] { Observe(api, fixtures, WatchMode::Reject); });
    failures += RunCase("长空闲后读取新色块", [&] { Idle(api, fixtures, idleMs); });
    failures += RunCase("RcgCloseV2 单目标和全关闭后重开与资源界限", [&] {
        CloseAndMeasure(api, fixtures, targetCount);
    });
    std::printf("共 24 项，%d 项通过，%d 项失败\n", 24 - failures, failures);
    return failures ? 1 : 0;
}

}  // namespace

int wmain(int argc, wchar_t** argv) {
    std::setvbuf(stdout, nullptr, _IONBF, 0);
    const bool fixtureChild = argc == 3 && std::wstring_view(argv[1]) == L"--fixture";
    try {
        if (fixtureChild) {
            const auto mode = std::wstring_view(argv[2]);
            Require(mode == L"input" || mode == L"private", "未知测试窗桌面参数");
            return RunFixture(mode == L"input");
        }
        Require(argc <= 3, "参数为空闲毫秒数，可选 --input-desktop");
        const bool inputDesktop = argc == 3 && std::wstring_view(argv[2]) == L"--input-desktop";
        Require(argc < 3 || inputDesktop, "未知桌面参数");
        unsigned idleMs = 45000;
        if (argc >= 2) {
            wchar_t* end{};
            auto value = std::wcstoul(argv[1], &end, 10);
            Require(end != argv[1] && *end == L'\0' && value >= 1000 && value <= 60000,
                "空闲毫秒数须在 1000 到 60000 之间");
            idleMs = static_cast<unsigned>(value);
        }
        return Run(idleMs, inputDesktop);
    } catch (const std::exception& error) {
        if (!fixtureChild) std::printf("[未完成] %s\n", error.what());
        return 2;
    }
}
