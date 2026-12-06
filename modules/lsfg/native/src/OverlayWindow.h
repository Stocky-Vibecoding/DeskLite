#pragma once
#include <windows.h>
#include <wrl/client.h>
#include <d3d12.h>
#include <dxgi1_6.h>
#include <cstdint>
#include <string>

class OverlayWindow
{
public:
    static constexpr uint32_t kBufferCount = 3;

    OverlayWindow() = default;
    ~OverlayWindow();

    bool Create(IDXGIFactory4* factory, ID3D12CommandQueue* cmdQueue, HWND targetHwnd, bool allowTearing, std::string& outError);
    void HideImmediate();
    void Destroy();

    // Pumps window messages and aligns overlay to target window's client rect.
    // Returns false if target window was destroyed. Sets outVisible = false if minimized / unfocused.
    bool SyncToTarget(bool& outVisible, bool& outResized, uint32_t& outW, uint32_t& outH);

    bool ResizeSwapChain(uint32_t w, uint32_t h);
    ID3D12Resource* GetCurrentBackBuffer() const;
    uint32_t GetCurrentBackBufferIndex() const;
    void Present(bool vsync);

    HWND     GetHwnd()   const { return m_hwnd; }
    uint32_t GetWidth()  const { return m_width; }
    uint32_t GetHeight() const { return m_height; }
    bool     IsTearingSupported() const { return m_tearingSupported; }

private:
    static LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp);
    void UpdateBackBuffers();

    HWND m_hwnd = nullptr;
    HWND m_targetHwnd = nullptr;
    Microsoft::WRL::ComPtr<IDXGISwapChain3> m_swapChain;
    Microsoft::WRL::ComPtr<ID3D12Resource>  m_backBuffers[kBufferCount];

    uint32_t m_width = 0;
    uint32_t m_height = 0;
    int32_t  m_lastX = -99999;
    int32_t  m_lastY = -99999;
    bool     m_visible = false;
    bool     m_allowTearing = true;
    bool     m_tearingSupported = false;
};
