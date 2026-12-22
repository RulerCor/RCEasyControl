#include <d3dcompiler.h>
#include <shobjidl_core.h>
#include <vector>

namespace picker_detail {
constexpr auto PickedMaxSide = 1440u;
constexpr auto PickedMaxPixels = 32ull * 1024 * 1024;
constexpr auto ScaledFormat = DXGI_FORMAT_R8G8B8A8_UNORM;
constexpr size_t BytesPerPixel = 4;

struct PickedReadback {
    com_ptr<ID3D11Texture2D> sampled;
    com_ptr<ID3D11ShaderResourceView> sampledView;
    com_ptr<ID3D11Texture2D> scaled;
    com_ptr<ID3D11UnorderedAccessView> scaledView;
    com_ptr<ID3D11Texture2D> staging;
    std::vector<BYTE> pixels;
    UINT inWidth = 0, inHeight = 0, width = 0, height = 0;
};

struct PickedGpu {
    com_ptr<ID3D11Device> device;
    com_ptr<ID3D11DeviceContext> context;
    com_ptr<ID3D11Multithread> multithread;
    com_ptr<ID3D11ComputeShader> shader;
    com_ptr<ID3D11SamplerState> sampler;
    PickedReadback read;

    explicit PickedGpu(D3D_DRIVER_TYPE driver = D3D_DRIVER_TYPE_HARDWARE) {
        constexpr D3D_FEATURE_LEVEL level = D3D_FEATURE_LEVEL_11_0;
        check_hresult(D3D11CreateDevice(nullptr, driver, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            &level, 1, D3D11_SDK_VERSION, device.put(), nullptr, context.put()));
        multithread = context.as<ID3D11Multithread>();
        multithread->SetMultithreadProtected(TRUE);
    }

    void PrepareShader() {
        if (shader) return;
        constexpr char source[] = R"hlsl(
Texture2D<float4> inputImage : register(t0);
SamplerState linearClamp : register(s0);
RWTexture2D<float4> outputImage : register(u0);

[numthreads(8, 8, 1)]
void Resize(uint3 id : SV_DispatchThreadID) {
    uint width, height;
    outputImage.GetDimensions(width, height);
    if (id.x >= width || id.y >= height) return;
    float2 uv = (float2(id.xy) + 0.5) / float2(width, height);
    float3 rgb = inputImage.SampleLevel(linearClamp, uv, 0).rgb;
    outputImage[id.xy] = float4(rgb.bgr, 1);
}
)hlsl";
        com_ptr<ID3DBlob> code;
        check_hresult(D3DCompile(source, sizeof(source) - 1, nullptr, nullptr, nullptr,
            "Resize", "cs_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, code.put(), nullptr));

        D3D11_SAMPLER_DESC desc{};
        desc.Filter = D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT;
        desc.AddressU = desc.AddressV = desc.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
        desc.MaxAnisotropy = 1;
        desc.ComparisonFunc = D3D11_COMPARISON_NEVER;
        check_hresult(device->CreateSamplerState(&desc, sampler.put()));
        check_hresult(device->CreateComputeShader(code->GetBufferPointer(), code->GetBufferSize(),
            nullptr, shader.put()));
    }

    com_ptr<ID3D11Texture2D> Texture(UINT width, UINT height, DXGI_FORMAT format,
        D3D11_USAGE usage, UINT bindFlags, UINT cpuAccess) const {
        D3D11_TEXTURE2D_DESC desc{width, height, 1, 1, format, {1, 0}, usage, bindFlags, cpuAccess, 0};
        com_ptr<ID3D11Texture2D> texture;
        check_hresult(device->CreateTexture2D(&desc, nullptr, texture.put()));
        return texture;
    }

    void Prepare(UINT inWidth, UINT inHeight, UINT width, UINT height) {
        if (read.width == width && read.height == height && read.inWidth == inWidth &&
            read.inHeight == inHeight) return;

        PickedReadback resized;
        resized.inWidth = inWidth;
        resized.inHeight = inHeight;
        resized.width = width;
        resized.height = height;
        const bool scaling = inWidth != width || inHeight != height;
        const auto format = scaling ? ScaledFormat : CaptureFormat;
        resized.staging = Texture(width, height, format, D3D11_USAGE_STAGING, 0, D3D11_CPU_ACCESS_READ);
        resized.pixels.resize(static_cast<size_t>(width) * height * BytesPerPixel);
        if (scaling) {
            PrepareShader();
            resized.scaled = Texture(width, height, format, D3D11_USAGE_DEFAULT, D3D11_BIND_UNORDERED_ACCESS, 0);
            check_hresult(device->CreateUnorderedAccessView(resized.scaled.get(), nullptr, resized.scaledView.put()));
        }
        read = std::move(resized);
    }

    void Copy(ID3D11Texture2D* source, const D3D11_TEXTURE2D_DESC& desc) {
        // WGC 与本线程可能同时调用即时上下文。内存等待在锁外。
        struct ContextLock {
            ID3D11Multithread* value;
            explicit ContextLock(ID3D11Multithread* v) : value(v) { value->Enter(); }
            ~ContextLock() { value->Leave(); }
        } lock(multithread.get());

        const D3D11_BOX box{0, 0, 0, read.inWidth, read.inHeight, 1};
        if (!read.scaled) {
            context->CopySubresourceRegion(read.staging.get(), 0, 0, 0, 0, source, 0, &box);
            return;
        }

        com_ptr<ID3D11ShaderResourceView> view;
        if ((desc.BindFlags & D3D11_BIND_SHADER_RESOURCE) && desc.Width == read.inWidth &&
            desc.Height == read.inHeight && desc.ArraySize == 1 && desc.MipLevels == 1) {
            check_hresult(device->CreateShaderResourceView(source, nullptr, view.put()));
        } else {
            if (!read.sampled) {
                read.sampled = Texture(read.inWidth, read.inHeight, CaptureFormat, D3D11_USAGE_DEFAULT,
                    D3D11_BIND_SHADER_RESOURCE, 0);
                check_hresult(device->CreateShaderResourceView(read.sampled.get(), nullptr, read.sampledView.put()));
            }
            context->CopySubresourceRegion(read.sampled.get(), 0, 0, 0, 0, source, 0, &box);
            view = read.sampledView;
        }

        ID3D11ShaderResourceView* srv = view.get();
        ID3D11UnorderedAccessView* uav = read.scaledView.get();
        ID3D11SamplerState* sample = sampler.get();
        context->CSSetShader(shader.get(), nullptr, 0);
        context->CSSetShaderResources(0, 1, &srv);
        context->CSSetSamplers(0, 1, &sample);
        context->CSSetUnorderedAccessViews(0, 1, &uav, nullptr);
        context->Dispatch((read.width + 7) / 8, (read.height + 7) / 8, 1);
        srv = nullptr;
        uav = nullptr;
        sample = nullptr;
        context->CSSetShaderResources(0, 1, &srv);
        context->CSSetUnorderedAccessViews(0, 1, &uav, nullptr);
        context->CSSetSamplers(0, 1, &sample);
        context->CSSetShader(nullptr, nullptr, 0);
        context->CopyResource(read.staging.get(), read.scaled.get());
    }

    HRESULT Map(HANDLE stopped, const BYTE** data) {
        D3D11_MAPPED_SUBRESOURCE mapped{};
        const auto until = GetTickCount64() + 80;
        while (WaitForSingleObject(stopped, 0) == WAIT_TIMEOUT) {
            const auto status = context->Map(read.staging.get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &mapped);
            if (status != DXGI_ERROR_WAS_STILL_DRAWING) {
                check_hresult(status);
                struct Unmap {
                    ID3D11DeviceContext* context;
                    ID3D11Texture2D* texture;
                    ~Unmap() { context->Unmap(texture, 0); }
                } unmap{context.get(), read.staging.get()};

                const size_t stride = read.width * BytesPerPixel;
                if (!mapped.pData || mapped.RowPitch < stride) return E_UNEXPECTED;
                auto pixels = static_cast<const BYTE*>(mapped.pData);
                for (UINT y = 0; y < read.height; y++) {
                    if (y % 32 == 0 && WaitForSingleObject(stopped, 0) != WAIT_TIMEOUT) return S_FALSE;
                    auto row = read.pixels.data() + y * stride;
                    std::memcpy(row, pixels + y * static_cast<size_t>(mapped.RowPitch), stride);
                    // 输出使用 BGRA32，不透明合成便于本地预览。
                    if (!read.scaled) {
                        for (size_t alpha = 3; alpha < stride; alpha += BytesPerPixel) row[alpha] = 255;
                    }
                }
                *data = read.pixels.data();
                return S_OK;
            }

            if (GetTickCount64() >= until || WaitForSingleObject(stopped, 2) != WAIT_TIMEOUT)
                break;
        }
        return S_FALSE;
    }
};
}

using namespace picker_detail;

extern "C" __declspec(dllexport) HRESULT __stdcall RcPickedInitPicker(IUnknown* picker, HWND owner) noexcept {
    if (!picker) return E_POINTER;
    DWORD process = 0;
    if (GetWindowThreadProcessId(owner, &process) != GetCurrentThreadId() || process != GetCurrentProcessId() ||
        GetForegroundWindow() != owner || IsIconic(owner)) return E_INVALIDARG;
    try {
        com_ptr<IInitializeWithWindow> initialize;
        check_hresult(picker->QueryInterface(IID_PPV_ARGS(initialize.put())));
        return initialize->Initialize(owner);
    } catch (...) {
        return to_hresult();
    }
}

extern "C" __declspec(dllexport) HRESULT __stdcall RcPickedSourceIdentity(IUnknown* item, HWND* window,
    HMONITOR* monitor) noexcept {
    if (!item || !window || !monitor) return E_POINTER;
    *window = nullptr;
    *monitor = nullptr;
    com_ptr<IWindowGraphicsCaptureItemInterop> windowItem;
    if (SUCCEEDED(item->QueryInterface(IID_PPV_ARGS(windowItem.put())))) {
        return windowItem->GetWindow(window);
    }
    com_ptr<IMonitorGraphicsCaptureItemInterop> monitorItem;
    if (SUCCEEDED(item->QueryInterface(IID_PPV_ARGS(monitorItem.put())))) {
        return monitorItem->GetMonitor(monitor);
    }
    // 旧系统仅提供不透明的 GraphicsCaptureItem。
    return S_FALSE;
}

extern "C" __declspec(dllexport) HRESULT __stdcall RcPickedDeviceCreate(PickedGpu** output,
    ::IInspectable** wrapped) noexcept {
    if (!output || !wrapped) return E_POINTER;
    *output = nullptr;
    *wrapped = nullptr;
    try {
        auto gpu = std::make_unique<PickedGpu>();
        check_hresult(CreateDirect3D11DeviceFromDXGIDevice(gpu->device.as<IDXGIDevice>().get(), wrapped));
        *output = gpu.release();
        return S_OK;
    } catch (...) {
        return to_hresult();
    }
}

extern "C" __declspec(dllexport) void __stdcall RcPickedDeviceRelease(PickedGpu* device) noexcept {
    delete device;
}

extern "C" __declspec(dllexport) void __stdcall RcPickedResetReadback(PickedGpu* device) noexcept {
    if (device) device->read = {};
}

namespace picker_detail {
HRESULT ReadPickedTexture(PickedGpu* device, IUnknown* surface,
    UINT inWidth, UINT inHeight, UINT width, UINT height, HANDLE stopped, const BYTE** pixels) noexcept {
    if (!device || !surface || !stopped || !pixels) return E_POINTER;
    *pixels = nullptr;
    if (!width || !height || width > PickedMaxSide || height > PickedMaxSide ||
        width > inWidth || height > inHeight || inWidth > D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION ||
        inHeight > D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION ||
        static_cast<UINT64>(inWidth) * inHeight > PickedMaxPixels) return E_BOUNDS;
    if (WaitForSingleObject(stopped, 0) != WAIT_TIMEOUT) return S_FALSE;

    try {
        com_ptr<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess> access;
        check_hresult(surface->QueryInterface(IID_PPV_ARGS(access.put())));
        com_ptr<ID3D11Texture2D> source;
        check_hresult(access->GetInterface(__uuidof(ID3D11Texture2D), source.put_void()));
        D3D11_TEXTURE2D_DESC desc{};
        source->GetDesc(&desc);
        if (desc.Width < inWidth || desc.Height < inHeight || desc.Format != CaptureFormat ||
            desc.SampleDesc.Count != 1) return E_BOUNDS;

        device->Prepare(inWidth, inHeight, width, height);
        if (WaitForSingleObject(stopped, 0) != WAIT_TIMEOUT) return S_FALSE;
        device->Copy(source.get(), desc);
        device->context->Flush();
        return device->Map(stopped, pixels);
    } catch (...) {
        return to_hresult();
    }
}
}

extern "C" __declspec(dllexport) HRESULT __stdcall RcPickedReadScaled(PickedGpu* device, IUnknown* frame,
    UINT inWidth, UINT inHeight, UINT width, UINT height, HANDLE stopped, const BYTE** pixels) noexcept {
    if (!frame || !stopped || !pixels) return E_POINTER;
    *pixels = nullptr;
    if (WaitForSingleObject(stopped, 0) != WAIT_TIMEOUT) return S_FALSE;
    try {
        Direct3D11CaptureFrame projected{nullptr};
        check_hresult(frame->QueryInterface(guid_of<Direct3D11CaptureFrame>(), put_abi(projected)));
        auto surface = projected.Surface();
        return ReadPickedTexture(device, static_cast<IUnknown*>(get_abi(surface)),
            inWidth, inHeight, width, height, stopped, pixels);
    } catch (...) {
        return to_hresult();
    }
}

#ifdef RCE_PICKED_CHECKS
// 此导出仅用于测试构建。纹理由测试代码生成，和实际画面来源无关。
extern "C" __declspec(dllexport) HRESULT __stdcall RcPickedOffscreenCheck(UINT mode, BYTE* output,
    UINT length) noexcept {
    if (!output) return E_POINTER;
    const auto ready = RoInitialize(RO_INIT_MULTITHREADED);
    if (FAILED(ready)) return ready;
    const RuntimeCleanup runtime;
    try {
        std::unique_ptr<PickedGpu> gpu;
        try { gpu = std::make_unique<PickedGpu>(); }
        catch (...) { gpu = std::make_unique<PickedGpu>(D3D_DRIVER_TYPE_WARP); }
        constexpr UINT width = 19, height = 9, pitch = width * 4;
        BYTE colors[height][pitch];
        for (UINT y = 0; y < height; y++) {
            for (UINT x = 0; x < width; x++) {
                auto pixel = colors[y] + x * 4;
                pixel[0] = static_cast<BYTE>(x * 10);
                pixel[1] = static_cast<BYTE>(y * 20);
                pixel[2] = 180;
                pixel[3] = 128;
            }
        }
        const D3D11_SUBRESOURCE_DATA initial{colors, pitch, 0};
        const UINT bind = mode == 1 ? D3D11_BIND_SHADER_RESOURCE : 0;
        const D3D11_TEXTURE2D_DESC desc{width, height, 1, 1, CaptureFormat, {1, 0}, D3D11_USAGE_DEFAULT, bind, 0, 0};
        com_ptr<ID3D11Texture2D> texture;
        check_hresult(gpu->device->CreateTexture2D(&desc, &initial, texture.put()));
        com_ptr<::IInspectable> surface;
        check_hresult(CreateDirect3D11SurfaceFromDXGISurface(texture.as<IDXGISurface>().get(), surface.put()));
        UINT w = mode == 0 ? width : 8;
        UINT h = mode == 0 ? height : 4;
        if (length != w * h * 4) return E_INVALIDARG;
        auto stopped = MakeEvent(true);
        if (mode == 3) SetEvent(stopped.get());

        const BYTE* pixels = nullptr;
        HRESULT result = ReadPickedTexture(gpu.get(), surface.get(), width, height, w, h, stopped.get(), &pixels);
        if (result == S_OK) std::memcpy(output, pixels, length);
        return result;
    } catch (...) {
        return to_hresult();
    }
}
#endif
