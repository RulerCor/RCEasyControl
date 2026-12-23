#define NOMINMAX
#include <windows.h>
#include <roapi.h>
#include <d3d11_4.h>
#include <dxgi.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <cstring>
#include <memory>
#include <mutex>
#include "CaptureRuntime.h"

using namespace winrt;
using namespace winrt::Windows::Graphics::Capture;
using namespace winrt::Windows::Graphics::DirectX;
using namespace winrt::Windows::Graphics::DirectX::Direct3D11;
using winrt::Windows::Graphics::SizeInt32;

namespace standard_capture {
constexpr DWORD FrameTimeoutMs = 2000;
constexpr size_t MaxPixels = 32000000;
constexpr size_t MaxCachedReadbackBytes = 32 * 1024 * 1024;
constexpr DXGI_FORMAT CaptureFormat = DXGI_FORMAT_B8G8R8A8_UNORM;
using PixelBuffer = std::unique_ptr<BYTE, decltype(&CoTaskMemFree)>;

bool ValidSize(SizeInt32 size) {
    return size.Width > 0 && size.Height > 0 &&
        size.Width <= D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION &&
        size.Height <= D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION &&
        static_cast<size_t>(size.Width) * size.Height <= MaxPixels;
}

struct CaptureRegion {
    SizeInt32 expected;
    int left, top, width, height;

    bool IsValid() const {
        return ValidSize(expected) && left >= 0 && top >= 0 && width > 0 && height > 0 &&
            left <= expected.Width - width && top <= expected.Height - height;
    }

    D3D11_BOX Box() const {
        return {static_cast<UINT>(left), static_cast<UINT>(top), 0,
            static_cast<UINT>(left + width), static_cast<UINT>(top + height), 1};
    }
};

DWORD WindowIdentity(HWND window, DWORD& process) {
    return IsWindowVisible(window) && !IsIconic(window) && GetAncestor(window, GA_ROOT) == window
        ? GetWindowThreadProcessId(window, &process) : 0;
}

struct RuntimeCleanup {
    ~RuntimeCleanup() { RoUninitialize(); }
};

template <typename T>
struct Closing {
    T value;
    ~Closing() {
        if (value) {
            try { value.Close(); } catch (...) {}
        }
    }
};

handle MakeEvent(bool manualReset) {
    handle event{CreateEventW(nullptr, manualReset, FALSE, nullptr)};
    if (!event) throw_last_error();
    return event;
}

struct CaptureTarget {
    HWND window;
    DWORD thread;
    DWORD process;
    GraphicsCaptureItem item{nullptr};
    std::shared_ptr<handle> closed = std::make_shared<handle>(MakeEvent(true));
    GraphicsCaptureItem::Closed_revoker itemClosed;

    CaptureTarget(HWND hwnd, DWORD threadId, DWORD processId)
        : window(hwnd), thread(threadId), process(processId) {
        local_capture::Runtime::Instance().prime();
        auto factory = get_activation_factory<GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
        check_hresult(factory->CreateForWindow(hwnd, guid_of<GraphicsCaptureItem>(), put_abi(item)));
        const std::weak_ptr<handle> weakClosed = closed;
        itemClosed = item.Closed(auto_revoke, [weakClosed](auto const&, auto const&) noexcept {
            if (auto event = weakClosed.lock()) SetEvent(event->get());
        });
    }

    bool IsCurrent() const {
        DWORD currentProcess = 0;
        return WaitForSingleObject(closed->get(), 0) == WAIT_TIMEOUT &&
            WindowIdentity(window, currentProcess) == thread && currentProcess == process;
    }
};

// Release COM-backed resources explicitly while the runtime is active. DLL detach runs under
// the loader lock and must never wait for an external capture server or a callback thread.
template<class T> struct Cache {
    std::mutex gate;
    std::shared_ptr<T> value;
    static Cache& Instance(){ static auto* cache = new Cache; return *cache; }
    static void Reset(){
        auto& cache=Instance();
        std::shared_ptr<T> old;
        { const std::lock_guard lock(cache.gate); old.swap(cache.value); }
    }
};
std::shared_ptr<CaptureTarget> GetTarget(HWND window, DWORD thread, DWORD process) {
    auto& store=Cache<CaptureTarget>::Instance();
    const std::lock_guard lock(store.gate);
    auto& cached=store.value;
    if (!cached || cached->window != window || cached->thread != thread ||
        cached->process != process || WaitForSingleObject(cached->closed->get(), 0) != WAIT_TIMEOUT) {
        cached = std::make_shared<CaptureTarget>(window, thread, process);
    }
    return cached;
}

struct CaptureDevice {
    com_ptr<ID3D11Device> device;
    com_ptr<ID3D11DeviceContext> context;
    com_ptr<ID3D11Texture2D> staging;
    std::mutex readback;

    CaptureDevice() {
        check_hresult(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0, D3D11_SDK_VERSION,
            device.put(), nullptr, context.put()));
        // The capture worker can also use the immediate context.
        context.as<ID3D11Multithread>()->SetMultithreadProtected(TRUE);
    }

    com_ptr<ID3D11Texture2D> StagingTexture(UINT width, UINT height, size_t bytes) {
        const bool cache = bytes <= MaxCachedReadbackBytes;
        if (cache && staging) {
            D3D11_TEXTURE2D_DESC previous{};
            staging->GetDesc(&previous);
            if (width == previous.Width && height == previous.Height) return staging;
            staging = nullptr;
        }
        const D3D11_TEXTURE2D_DESC desc{width, height, 1, 1, CaptureFormat, {1, 0},
            D3D11_USAGE_STAGING, 0, D3D11_CPU_ACCESS_READ, 0};
        com_ptr<ID3D11Texture2D> texture;
        check_hresult(device->CreateTexture2D(&desc, nullptr, texture.put()));
        if (cache) staging = texture;
        return texture;
    }
};

std::shared_ptr<CaptureDevice> GetDevice() {
    auto& store=Cache<CaptureDevice>::Instance();
    const std::lock_guard lock(store.gate);
    auto& cached=store.value;
    if (!cached || FAILED(cached->device->GetDeviceRemovedReason())) {
        cached.reset();
        cached = std::make_shared<CaptureDevice>();
    }
    return cached;
}

PixelBuffer Readback(CaptureDevice& capture, const Direct3D11CaptureFrame& frame,
    SizeInt32 size, const D3D11_BOX& region) {
    auto access = frame.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
    com_ptr<ID3D11Texture2D> gpu;
    check_hresult(access->GetInterface(__uuidof(ID3D11Texture2D), gpu.put_void()));
    D3D11_TEXTURE2D_DESC source{};
    gpu->GetDesc(&source);
    if (source.Width < static_cast<UINT>(size.Width) || source.Height < static_cast<UINT>(size.Height) ||
        source.Format != CaptureFormat || source.SampleDesc.Count != 1) {
        throw_hresult(E_BOUNDS);
    }

    const UINT width = region.right - region.left;
    const UINT height = region.bottom - region.top;
    const size_t stride = static_cast<size_t>(width) * 4;
    const size_t bytes = stride * height;
    PixelBuffer pixels{static_cast<BYTE*>(CoTaskMemAlloc(bytes)), CoTaskMemFree};
    if (!pixels) throw_hresult(E_OUTOFMEMORY);

    const std::lock_guard lock(capture.readback);
    auto cpu = capture.StagingTexture(width, height, bytes);
    capture.context->CopySubresourceRegion(cpu.get(), 0, 0, 0, 0, gpu.get(), 0, &region);
    D3D11_MAPPED_SUBRESOURCE mapped{};
    check_hresult(capture.context->Map(cpu.get(), 0, D3D11_MAP_READ, 0, &mapped));
    struct Unmap {
        ID3D11DeviceContext* context;
        ID3D11Texture2D* texture;
        ~Unmap() { context->Unmap(texture, 0); }
    } unmap{capture.context.get(), cpu.get()};
    if (!mapped.pData || mapped.RowPitch < stride) throw_hresult(E_UNEXPECTED);

    const auto data = static_cast<const BYTE*>(mapped.pData);
    if (mapped.RowPitch == stride) {
        std::memcpy(pixels.get(), data, bytes);
    } else {
        for (UINT y = 0; y < height; ++y) {
            std::memcpy(pixels.get() + y * stride, data + y * static_cast<size_t>(mapped.RowPitch), stride);
        }
    }
    return pixels;
}

HRESULT CaptureWindow(HWND hwnd, const CaptureRegion* region, BYTE** pixels, SizeInt32& capturedSize) noexcept {
    DWORD process = 0;
    const DWORD thread = WindowIdentity(hwnd, process);
    if (!thread) return E_INVALIDARG;

    HRESULT hr = RoInitialize(RO_INIT_MULTITHREADED);
    if (hr == RPC_E_CHANGED_MODE) hr = RoInitialize(RO_INIT_SINGLETHREADED);
    if (FAILED(hr)) return hr;
    const RuntimeCleanup runtime;
    try {
        if (!GraphicsCaptureSession::IsSupported()) return E_INVALIDARG;
        const auto target = GetTarget(hwnd, thread, process);
        // The cached item's size can lag a resize. A region uses the expected pool size
        // and checks the source geometry on the fresh frame before reading any pixels.
        auto size = region ? region->expected : target->item.Size();
        if (!ValidSize(size)) return E_BOUNDS;

        const auto ready = std::make_shared<handle>(MakeEvent(false));
        const std::weak_ptr<handle> weakReady = ready;
        const auto device = GetDevice();
        com_ptr<::IInspectable> inspect;
        check_hresult(CreateDirect3D11DeviceFromDXGIDevice(device->device.as<IDXGIDevice>().get(), inspect.put()));
        const auto direct3d = inspect.as<IDirect3DDevice>();
        constexpr auto format = DirectXPixelFormat::B8G8R8A8UIntNormalized;
        Closing pool{Direct3D11CaptureFramePool::CreateFreeThreaded(direct3d, format, 2, size)};
        Closing session{pool.value.CreateCaptureSession(target->item)};
        auto frameReady = pool.value.FrameArrived(auto_revoke, [weakReady](auto const&, auto const&) noexcept {
            if (auto event = weakReady.lock()) SetEvent(event->get());
        });
        session.value.IsCursorCaptureEnabled(false);

        const ULONGLONG start = GetTickCount64();
        session.value.StartCapture();
        const HANDLE events[]{target->closed->get(), ready->get()};
        while (true) {
            const auto elapsed = GetTickCount64() - start;
            if (elapsed >= FrameTimeoutMs) return E_PENDING;
            const DWORD wait = WaitForMultipleObjects(2, events, FALSE, FrameTimeoutMs - static_cast<DWORD>(elapsed));
            if (wait == WAIT_OBJECT_0) return E_INVALIDARG;
            if (wait == WAIT_TIMEOUT) return E_PENDING;
            if (wait != WAIT_OBJECT_0 + 1) throw_last_error();

            SizeInt32 resized{};
            {
                Closing frame{pool.value.TryGetNextFrame()};
                if (!frame.value) continue;
                resized = frame.value.ContentSize();
                if (resized.Width <= 0 || resized.Height <= 0) continue;
                if (resized.Width == size.Width && resized.Height == size.Height) {
                    const auto box = region ? region->Box() : D3D11_BOX{0, 0, 0,
                        static_cast<UINT>(size.Width), static_cast<UINT>(size.Height), 1};
                    auto data = Readback(*device, frame.value, size, box);
                    if (!target->IsCurrent()) return E_INVALIDARG;
                    *pixels = data.release();
                    capturedSize = size;
                    return S_OK;
                }
            }
            if (region) return target->IsCurrent() ? E_BOUNDS : E_INVALIDARG;
            if (!ValidSize(resized)) return E_BOUNDS;
            pool.value.Recreate(direct3d, format, 2, resized);
            size = resized;
        }
    } catch (...) {
        return to_hresult();
    }
}
}

using namespace standard_capture;

extern "C" __declspec(dllexport) void __stdcall RcReleaseCapture() noexcept {
    HRESULT hr=RoInitialize(RO_INIT_MULTITHREADED);
    if(hr==RPC_E_CHANGED_MODE)hr=RoInitialize(RO_INIT_SINGLETHREADED);
    if(FAILED(hr))return;
    const RuntimeCleanup runtime;
    try{
        Cache<CaptureTarget>::Reset();
        Cache<CaptureDevice>::Reset();
    }catch(...){}
}

// Both exports return tightly packed, top-down BGRA. The caller frees it with CoTaskMemFree.
extern "C" __declspec(dllexport) HRESULT __stdcall Take(HWND hwnd, BYTE** pixels, int* w, int* h) noexcept {
    if (pixels) *pixels = nullptr;
    if (w) *w = 0;
    if (h) *h = 0;
    if (!pixels || !w || !h) return E_POINTER;

    SizeInt32 size{};
    const HRESULT hr = CaptureWindow(hwnd, nullptr, pixels, size);
    *w = size.Width;
    *h = size.Height;
    return hr;
}

// The rectangle is in source pixels. A fresh frame with different dimensions returns E_BOUNDS.
extern "C" __declspec(dllexport) HRESULT __stdcall TakeRegion(HWND hwnd, int expectedWidth, int expectedHeight,
    int left, int top, int width, int height, BYTE** pixels) noexcept {
    if (!pixels) return E_POINTER;
    *pixels = nullptr;
    const CaptureRegion region{{expectedWidth, expectedHeight}, left, top, width, height};
    if (!region.IsValid()) return E_INVALIDARG;

    SizeInt32 size{};
    return CaptureWindow(hwnd, &region, pixels, size);
}

extern "C" __declspec(dllexport) void __stdcall RcShutdownCapture() noexcept {
    RcReleaseCapture();
    try { local_capture::Runtime::Instance().shutdown(); } catch(...) {}
}
#include "NativePicker.inl"
