#pragma once
#include <windows.h>
#include <wrl/client.h>
#include <d3d11_4.h>
#include <d3d12.h>
#include <dxgi1_6.h>
#include <cstdint>
#include <string>

#include <windows.graphics.capture.h>
#include <windows.graphics.directx.direct3d11.h>

class WgcCapture
{
public:
    WgcCapture() = default;
    ~WgcCapture();

    bool Initialize(IDXGIAdapter1* adapter, ID3D12Device* d3d12Device, HWND targetHwnd, bool captureCursor, std::string& outError);
    void Shutdown();

    // Polls the latest captured frame. If a new frame arrived, copies it to the next ping-pong shared D3D11->D3D12 texture
    // and signals the shared fence. Returns true if a new frame was acquired.
    bool TryAcquireFrame(uint64_t& outFenceValue, uint32_t& outWidth, uint32_t& outHeight);

    void SetCursorCapture(bool enabled);

    ID3D12Resource* GetSharedD3D12Resource() const { return m_d3d12SharedTex[m_lastSlot].Get(); }
    ID3D12Resource* GetSharedD3D12Resource(int slot) const { return m_d3d12SharedTex[slot & 1].Get(); }
    HANDLE          GetSharedNtHandle(int slot) const { return m_sharedTexHandle[slot & 1]; }
    int             GetLastWriteSlot() const { return m_lastSlot; }
    uint32_t        GetSurfaceGeneration() const { return m_surfaceGen; }
    ID3D12Fence*    GetSharedD3D12Fence()    const { return m_d3d12Fence.Get(); }
    uint32_t        GetWidth()               const { return m_width; }
    uint32_t        GetHeight()              const { return m_height; }

private:
    bool EnsureSharedSurface(uint32_t w, uint32_t h, DXGI_FORMAT fmt, std::string& outError);

    HWND                                                         m_targetHwnd = nullptr;
    Microsoft::WRL::ComPtr<ID3D12Device>                         m_d3d12Device;
    Microsoft::WRL::ComPtr<ID3D11Device>                         m_d3d11Device;
    Microsoft::WRL::ComPtr<ID3D11Device5>                        m_d3d11Device5;
    Microsoft::WRL::ComPtr<ID3D11DeviceContext>                  m_d3d11Ctx;
    Microsoft::WRL::ComPtr<ID3D11DeviceContext4>                 m_d3d11Ctx4;

    Microsoft::WRL::ComPtr<ABI::Windows::Graphics::DirectX::Direct3D11::IDirect3DDevice>        m_winrtDevice;
    Microsoft::WRL::ComPtr<ABI::Windows::Graphics::Capture::IGraphicsCaptureItem>               m_item;
    Microsoft::WRL::ComPtr<ABI::Windows::Graphics::Capture::IDirect3D11CaptureFramePool>        m_framePool;
    Microsoft::WRL::ComPtr<ABI::Windows::Graphics::Capture::IGraphicsCaptureSession>            m_session;

    Microsoft::WRL::ComPtr<ID3D11Texture2D>                      m_d3d11SharedTex[2];
    Microsoft::WRL::ComPtr<ID3D12Resource>                       m_d3d12SharedTex[2];
    HANDLE                                                       m_sharedTexHandle[2]{ nullptr, nullptr };
    int                                                          m_nextSlot = 0;
    int                                                          m_lastSlot = 0;
    uint32_t                                                     m_surfaceGen = 0;

    Microsoft::WRL::ComPtr<ID3D11Fence>                          m_d3d11Fence;
    Microsoft::WRL::ComPtr<ID3D12Fence>                          m_d3d12Fence;
    HANDLE                                                       m_sharedFenceHandle = nullptr;

    uint64_t m_fenceValue = 0;
    uint32_t m_width = 0;
    uint32_t m_height = 0;
    DXGI_FORMAT m_format = DXGI_FORMAT_B8G8R8A8_UNORM;
    bool m_roInit = false;
};
