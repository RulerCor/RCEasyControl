#pragma once
#include <windows.h>
#include <mutex>
#include <roapi.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <windows.graphics.capture.interop.h>

// On some Windows builds repeatedly destroying the last GraphicsCaptureItem
// grows the caller's handle count even without Direct3D or a frame pool.
// Hold a single inert item until explicit shutdown. Its source is our own
// empty tool window. The window is created below all other windows and beyond
// the virtual desktop, never activated and immediately destroyed. It has no
// capture session, framebuffer, display source or reference to a user HWND.
namespace local_capture {
class Runtime {
    using Item = winrt::Windows::Graphics::Capture::GraphicsCaptureItem;
    Item inert{nullptr};
    std::once_flag once;
    std::mutex gate;
    bool stopped=false;
public:
    static Runtime& Instance() {
        // Never invoke WinRT while the loader lock is held. The object has
        // constant size and its COM reference is released by shutdown().
        static auto* runtime=new Runtime;
        return *runtime;
    }
    void prime() noexcept {
        try {
            std::call_once(once,[this]{
                const auto x=GetSystemMetrics(SM_XVIRTUALSCREEN);
                const auto y=GetSystemMetrics(SM_YVIRTUALSCREEN);
                if(x < -32746 || y < -32746) return;
                HWND window=CreateWindowExW(WS_EX_TOOLWINDOW|WS_EX_NOACTIVATE,L"STATIC",L"",
                    WS_POPUP|WS_DISABLED,x-16,y-16,2,2,nullptr,nullptr,GetModuleHandleW(nullptr),nullptr);
                if(!window)return;
                struct Guard {
                    HWND value;
                    ~Guard(){DestroyWindow(value);}
                } guard{window};
                if(!SetWindowPos(window,HWND_BOTTOM,0,0,0,0,
                    SWP_NOACTIVATE|SWP_NOSIZE|SWP_NOMOVE|SWP_SHOWWINDOW))return;
                auto factory=winrt::get_activation_factory<Item, IGraphicsCaptureItemInterop>();
                Item temp{nullptr};
                if(SUCCEEDED(factory->CreateForWindow(window,winrt::guid_of<Item>(),winrt::put_abi(temp)))) {
                    const std::lock_guard lock(gate);
                    if(!stopped)inert=std::move(temp);
                }
            });
        } catch(...) {}
    }
    void shutdown() noexcept {
        HRESULT hr=RoInitialize(RO_INIT_MULTITHREADED);
        if(hr==RPC_E_CHANGED_MODE) hr=RoInitialize(RO_INIT_SINGLETHREADED);
        if(FAILED(hr))return;
        try {
            Item old{nullptr};
            { const std::lock_guard lock(gate); stopped=true;old=std::move(inert); }
        }catch(...){}
        RoUninitialize();
    }
};
}
