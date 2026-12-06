#include "WgcCapture.h"
#include <roapi.h>
#include <winstring.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <algorithm>

using Microsoft::WRL::ComPtr;
namespace WGC = ABI::Windows::Graphics::Capture;
namespace WGD = ABI::Windows::Graphics::DirectX;
namespace WGD3D = ABI::Windows::Graphics::DirectX::Direct3D11;

typedef HRESULT (WINAPI* PFN_CreateDirect3D11DeviceFromDXGIDevice)(IDXGIDevice* dxgiDevice, IInspectable** graphicsDevice);

static HRESULT MakeHStringRef(const wchar_t* str, HSTRING_HEADER* hdr, HSTRING* outStr)
{
    return WindowsCreateStringReference(str, static_cast<UINT32>(wcslen(str)), hdr, outStr);
}

WgcCapture::~WgcCapture()
{
    Shutdown();
}

void WgcCapture::Shutdown()
{
    if (m_session)
    {
        ComPtr<ABI::Windows::Foundation::IClosable> c;
        if (SUCCEEDED(m_session.As(&c))) c->Close();
        m_session.Reset();
    }
    if (m_framePool)
    {
        ComPtr<ABI::Windows::Foundation::IClosable> c;
        if (SUCCEEDED(m_framePool.As(&c))) c->Close();
        m_framePool.Reset();
    }
    m_item.Reset();
    m_winrtDevice.Reset();

    for (int i = 0; i < 2; ++i)
    {
        m_d3d12SharedTex[i].Reset();
        m_d3d11SharedTex[i].Reset();
        if (m_sharedTexHandle[i]) { CloseHandle(m_sharedTexHandle[i]); m_sharedTexHandle[i] = nullptr; }
    }
    m_nextSlot = 0;
    m_lastSlot = 0;

    m_d3d12Fence.Reset();
    m_d3d11Fence.Reset();
    if (m_sharedFenceHandle) { CloseHandle(m_sharedFenceHandle); m_sharedFenceHandle = nullptr; }

    m_d3d11Ctx4.Reset();
    m_d3d11Ctx.Reset();
    m_d3d11Device5.Reset();
    m_d3d11Device.Reset();
    m_d3d12Device.Reset();

    if (m_roInit)
    {
        RoUninitialize();
        m_roInit = false;
    }
    m_width = 0;
    m_height = 0;
}

bool WgcCapture::Initialize(IDXGIAdapter1* adapter, ID3D12Device* d3d12Device, HWND targetHwnd, bool captureCursor, std::string& outError)
{
    Shutdown();
    m_targetHwnd = targetHwnd;
    m_d3d12Device = d3d12Device;

    HRESULT hr = RoInitialize(RO_INIT_MULTITHREADED);
    if (SUCCEEDED(hr)) m_roInit = true;
    else if (hr != RPC_E_CHANGED_MODE && hr != S_FALSE)
    {
        outError = "RoInitialize failed";
        return false;
    }

    // 1. Create D3D11 device on the exact same adapter as D3D12 for zero-copy VRAM sharing
    D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_1;
    UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT;
    hr = D3D11CreateDevice(
        adapter,
        adapter ? D3D_DRIVER_TYPE_UNKNOWN : D3D_DRIVER_TYPE_HARDWARE,
        nullptr,
        flags,
        &fl, 1,
        D3D11_SDK_VERSION,
        &m_d3d11Device,
        nullptr,
        &m_d3d11Ctx);
    if (FAILED(hr))
    {
        outError = "D3D11CreateDevice for WGC failed";
        return false;
    }

    if (FAILED(m_d3d11Device.As(&m_d3d11Device5)) || FAILED(m_d3d11Ctx.As(&m_d3d11Ctx4)))
    {
        outError = "ID3D11Device5/Context4 not available";
        return false;
    }

    // 2. Create shared D3D11 <-> D3D12 GPU fence
    hr = m_d3d11Device5->CreateFence(0, D3D11_FENCE_FLAG_SHARED, IID_PPV_ARGS(&m_d3d11Fence));
    if (FAILED(hr))
    {
        outError = "D3D11 CreateFence(SHARED) failed";
        return false;
    }
    hr = m_d3d11Fence->CreateSharedHandle(nullptr, GENERIC_ALL, nullptr, &m_sharedFenceHandle);
    if (FAILED(hr))
    {
        outError = "D3D11 Fence CreateSharedHandle failed";
        return false;
    }
    hr = m_d3d12Device->OpenSharedHandle(m_sharedFenceHandle, IID_PPV_ARGS(&m_d3d12Fence));
    if (FAILED(hr))
    {
        outError = "D3D12 OpenSharedHandle(Fence) failed";
        return false;
    }

    // 3. Wrap IDXGIDevice -> WinRT IDirect3DDevice
    ComPtr<IDXGIDevice> dxgiDev;
    if (FAILED(m_d3d11Device.As(&dxgiDev)))
    {
        outError = "QI IDXGIDevice failed";
        return false;
    }

    HMODULE hD3D11 = GetModuleHandleW(L"d3d11.dll");
    auto pfnCreate = hD3D11 ? reinterpret_cast<PFN_CreateDirect3D11DeviceFromDXGIDevice>(
        GetProcAddress(hD3D11, "CreateDirect3D11DeviceFromDXGIDevice")) : nullptr;
    if (!pfnCreate)
    {
        outError = "CreateDirect3D11DeviceFromDXGIDevice not found";
        return false;
    }

    ComPtr<IInspectable> inspDev;
    hr = pfnCreate(dxgiDev.Get(), &inspDev);
    if (FAILED(hr) || FAILED(inspDev.As(&m_winrtDevice)))
    {
        outError = "CreateDirect3D11DeviceFromDXGIDevice failed";
        return false;
    }

    // 4. Create IGraphicsCaptureItem for target HWND
    HSTRING_HEADER hsHdr;
    HSTRING hsClass = nullptr;
    MakeHStringRef(RuntimeClass_Windows_Graphics_Capture_GraphicsCaptureItem, &hsHdr, &hsClass);

    ComPtr<IGraphicsCaptureItemInterop> interop;
    hr = RoGetActivationFactory(hsClass, IID_PPV_ARGS(&interop));
    if (FAILED(hr))
    {
        outError = "RoGetActivationFactory(GraphicsCaptureItem) failed";
        return false;
    }

    hr = interop->CreateForWindow(
        targetHwnd,
        __uuidof(WGC::IGraphicsCaptureItem),
        reinterpret_cast<void**>(m_item.GetAddressOf()));
    if (FAILED(hr) || !m_item)
    {
        outError = "WGC CreateForWindow failed (invalid/protected window)";
        return false;
    }

    ABI::Windows::Graphics::SizeInt32 sz{};
    m_item->get_Size(&sz);
    if (sz.Width <= 0 || sz.Height <= 0)
    {
        RECT rc{};
        GetClientRect(targetHwnd, &rc);
        sz.Width = std::max<int>(64, rc.right - rc.left);
        sz.Height = std::max<int>(64, rc.bottom - rc.top);
    }

    // 5. Create FreeThreaded FramePool (works on our dedicated render thread with zero DispatcherQueue!)
    MakeHStringRef(RuntimeClass_Windows_Graphics_Capture_Direct3D11CaptureFramePool, &hsHdr, &hsClass);
    ComPtr<WGC::IDirect3D11CaptureFramePoolStatics2> poolStatics2;
    hr = RoGetActivationFactory(hsClass, IID_PPV_ARGS(&poolStatics2));
    if (FAILED(hr))
    {
        outError = "RoGetActivationFactory(FramePoolStatics2) failed";
        return false;
    }

    hr = poolStatics2->CreateFreeThreaded(
        m_winrtDevice.Get(),
        WGD::DirectXPixelFormat_B8G8R8A8UIntNormalized,
        2,
        sz,
        &m_framePool);
    if (FAILED(hr) || !m_framePool)
    {
        outError = "WGC CreateFreeThreaded failed";
        return false;
    }

    hr = m_framePool->CreateCaptureSession(m_item.Get(), &m_session);
    if (FAILED(hr) || !m_session)
    {
        outError = "WGC CreateCaptureSession failed";
        return false;
    }

    // Remove yellow WGC border on Windows 11
#ifdef __x_ABI_CWindows_CGraphics_CCapture_CIGraphicsCaptureSession3_INTERFACE_DEFINED__
    {
        ComPtr<WGC::IGraphicsCaptureSession3> sess3;
        if (SUCCEEDED(m_session.As(&sess3)))
            sess3->put_IsBorderRequired(false);
    }
#endif
    SetCursorCapture(captureCursor);

    if (!EnsureSharedSurface(static_cast<uint32_t>(sz.Width), static_cast<uint32_t>(sz.Height), DXGI_FORMAT_B8G8R8A8_UNORM, outError))
        return false;

    hr = m_session->StartCapture();
    if (FAILED(hr))
    {
        outError = "WGC StartCapture failed";
        return false;
    }

    return true;
}

void WgcCapture::SetCursorCapture(bool enabled)
{
#ifdef __x_ABI_CWindows_CGraphics_CCapture_CIGraphicsCaptureSession2_INTERFACE_DEFINED__
    if (m_session)
    {
        ComPtr<WGC::IGraphicsCaptureSession2> sess2;
        if (SUCCEEDED(m_session.As(&sess2)))
            sess2->put_IsCursorCaptureEnabled(enabled ? TRUE : FALSE);
    }
#else
    (void)enabled;
#endif
}

bool WgcCapture::EnsureSharedSurface(uint32_t w, uint32_t h, DXGI_FORMAT fmt, std::string& outError)
{
    if (m_d3d11SharedTex[0] && m_d3d12SharedTex[0] && m_d3d11SharedTex[1] && m_d3d12SharedTex[1] &&
        m_width == w && m_height == h && m_format == fmt)
        return true;

    for (int i = 0; i < 2; ++i)
    {
        m_d3d12SharedTex[i].Reset();
        m_d3d11SharedTex[i].Reset();
        if (m_sharedTexHandle[i]) { CloseHandle(m_sharedTexHandle[i]); m_sharedTexHandle[i] = nullptr; }
    }

    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = w;
    desc.Height = h;
    desc.MipLevels = 1;
    desc.ArraySize = 1;
    desc.Format = fmt;
    desc.SampleDesc.Count = 1;
    desc.Usage = D3D11_USAGE_DEFAULT;
    desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    desc.MiscFlags = D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED;

    for (int i = 0; i < 2; ++i)
    {
        HRESULT hr = m_d3d11Device->CreateTexture2D(&desc, nullptr, &m_d3d11SharedTex[i]);
        if (FAILED(hr))
        {
            outError = "D3D11 CreateTexture2D(SHARED_NTHANDLE) failed";
            return false;
        }

        ComPtr<IDXGIResource1> dxgiRes;
        if (FAILED(m_d3d11SharedTex[i].As(&dxgiRes)))
        {
            outError = "QI IDXGIResource1 failed";
            return false;
        }

        hr = dxgiRes->CreateSharedHandle(nullptr, DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE, nullptr, &m_sharedTexHandle[i]);
        if (FAILED(hr))
        {
            outError = "IDXGIResource1::CreateSharedHandle failed";
            return false;
        }

        hr = m_d3d12Device->OpenSharedHandle(m_sharedTexHandle[i], IID_PPV_ARGS(&m_d3d12SharedTex[i]));
        if (FAILED(hr))
        {
            outError = "D3D12 OpenSharedHandle(Texture) failed";
            return false;
        }
    }

    m_width = w;
    m_height = h;
    m_format = fmt;
    m_nextSlot = 0;
    m_lastSlot = 0;
    ++m_surfaceGen;
    return true;
}

bool WgcCapture::TryAcquireFrame(uint64_t& outFenceValue, uint32_t& outWidth, uint32_t& outHeight)
{
    if (!m_framePool) return false;

    // Drain queue to always get the freshest game frame (minimum input latency!)
    ComPtr<WGC::IDirect3D11CaptureFrame> latest;
    for (;;)
    {
        ComPtr<WGC::IDirect3D11CaptureFrame> f;
        HRESULT hr = m_framePool->TryGetNextFrame(&f);
        if (FAILED(hr) || !f) break;
        if (latest)
        {
            ComPtr<ABI::Windows::Foundation::IClosable> c;
            if (SUCCEEDED(latest.As(&c))) c->Close();
        }
        latest = f;
    }

    if (!latest) return false;

    ABI::Windows::Graphics::SizeInt32 sz{};
    latest->get_ContentSize(&sz);

    ComPtr<WGD3D::IDirect3DSurface> surf;
    HRESULT hr = latest->get_Surface(&surf);
    if (FAILED(hr) || !surf)
    {
        ComPtr<ABI::Windows::Foundation::IClosable> c;
        if (SUCCEEDED(latest.As(&c))) c->Close();
        return false;
    }

    ComPtr<Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess> access;
    ComPtr<ID3D11Texture2D> srcTex;
    if (FAILED(surf.As(&access)) || FAILED(access->GetInterface(IID_PPV_ARGS(&srcTex))) || !srcTex)
    {
        ComPtr<ABI::Windows::Foundation::IClosable> c;
        if (SUCCEEDED(latest.As(&c))) c->Close();
        return false;
    }

    D3D11_TEXTURE2D_DESC sdesc{};
    srcTex->GetDesc(&sdesc);

    uint32_t w = (sz.Width > 0 && static_cast<uint32_t>(sz.Width) <= sdesc.Width) ? static_cast<uint32_t>(sz.Width) : sdesc.Width;
    uint32_t h = (sz.Height > 0 && static_cast<uint32_t>(sz.Height) <= sdesc.Height) ? static_cast<uint32_t>(sz.Height) : sdesc.Height;

    // Handle window resize smoothly
    if (w != m_width || h != m_height)
    {
        std::string err;
        if (w >= 64 && h >= 64)
        {
            ABI::Windows::Graphics::SizeInt32 newSz{ static_cast<INT32>(w), static_cast<INT32>(h) };
            m_framePool->Recreate(m_winrtDevice.Get(), WGD::DirectXPixelFormat_B8G8R8A8UIntNormalized, 2, newSz);
            EnsureSharedSurface(w, h, DXGI_FORMAT_B8G8R8A8_UNORM, err);
        }
    }

    int slot = m_nextSlot & 1;
    if (!m_d3d11SharedTex[slot])
    {
        ComPtr<ABI::Windows::Foundation::IClosable> c;
        if (SUCCEEDED(latest.As(&c))) c->Close();
        return false;
    }

    D3D11_BOX box{};
    box.left = 0; box.top = 0; box.front = 0;
    box.right = std::min(m_width, sdesc.Width);
    box.bottom = std::min(m_height, sdesc.Height);
    box.back = 1;

    m_d3d11Ctx->CopySubresourceRegion(m_d3d11SharedTex[slot].Get(), 0, 0, 0, 0, srcTex.Get(), 0, &box);
    ++m_fenceValue;
    m_d3d11Ctx4->Signal(m_d3d11Fence.Get(), m_fenceValue);
    m_d3d11Ctx->Flush();
    m_lastSlot = slot;
    m_nextSlot = 1 - slot;

    ComPtr<ABI::Windows::Foundation::IClosable> c;
    if (SUCCEEDED(latest.As(&c))) c->Close();

    outFenceValue = m_fenceValue;
    outWidth = m_width;
    outHeight = m_height;
    return true;
}
