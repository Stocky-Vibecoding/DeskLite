#include "OverlayWindow.h"
#include <dwmapi.h>
#include <algorithm>

using Microsoft::WRL::ComPtr;

static const wchar_t* kOverlayClass = L"DeskLiteFlyHighOverlayWnd";
static bool g_classRegistered = false;

LRESULT CALLBACK OverlayWindow::WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
{
    switch (msg)
    {
    case WM_NCHITTEST:
        return HTTRANSPARENT;
    case WM_MOUSEACTIVATE:
        return MA_NOACTIVATE;
    case WM_ERASEBKGND:
        return 1;
    default:
        return DefWindowProcW(hwnd, msg, wp, lp);
    }
}

OverlayWindow::~OverlayWindow()
{
    Destroy();
}

void OverlayWindow::HideImmediate()
{
    if (m_hwnd && m_visible)
    {
        ShowWindow(m_hwnd, SW_HIDE);
        m_visible = false;
    }
}

void OverlayWindow::Destroy()
{
    for (auto& bb : m_backBuffers) bb.Reset();
    m_swapChain.Reset();
    if (m_hwnd)
    {
        DestroyWindow(m_hwnd);
        m_hwnd = nullptr;
    }
    m_visible = false;
    m_width = 0;
    m_height = 0;
}

bool OverlayWindow::Create(IDXGIFactory4* factory, ID3D12CommandQueue* cmdQueue, HWND targetHwnd, bool allowTearing, std::string& outError)
{
    Destroy();
    m_targetHwnd = targetHwnd;
    m_allowTearing = allowTearing;

    // Check tearing support
    ComPtr<IDXGIFactory5> f5;
    BOOL tearing = FALSE;
    if (SUCCEEDED(factory->QueryInterface(IID_PPV_ARGS(&f5))))
    {
        if (SUCCEEDED(f5->CheckFeatureSupport(DXGI_FEATURE_PRESENT_ALLOW_TEARING, &tearing, sizeof(tearing))))
            m_tearingSupported = (tearing == TRUE);
    }

    if (!g_classRegistered)
    {
        WNDCLASSEXW wc{};
        wc.cbSize = sizeof(wc);
        wc.style = CS_HREDRAW | CS_VREDRAW;
        wc.lpfnWndProc = WndProc;
        wc.hInstance = GetModuleHandleW(nullptr);
        wc.lpszClassName = kOverlayClass;
        RegisterClassExW(&wc);
        g_classRegistered = true;
    }

    RECT rc{};
    GetClientRect(targetHwnd, &rc);
    POINT pt{ rc.left, rc.top };
    ClientToScreen(targetHwnd, &pt);
    m_width = static_cast<uint32_t>(std::max<LONG>(64, rc.right - rc.left));
    m_height = static_cast<uint32_t>(std::max<LONG>(64, rc.bottom - rc.top));
    m_lastX = pt.x;
    m_lastY = pt.y;

    // WS_EX_LAYERED | WS_EX_TRANSPARENT = 100% click-through; WS_EX_NOREDIRECTIONBITMAP = direct DX12 DWM composition
    // (avoids GDI layered redirection which swaps R<->B channels and kills DirectFlip performance!)
    DWORD exStyle = WS_EX_TOPMOST | WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_NOREDIRECTIONBITMAP;
    m_hwnd = CreateWindowExW(
        exStyle,
        kOverlayClass,
        L"DeskLite FlyHigh Overlay",
        WS_POPUP,
        m_lastX, m_lastY,
        static_cast<int>(m_width), static_cast<int>(m_height),
        nullptr, nullptr, GetModuleHandleW(nullptr), nullptr);
    if (!m_hwnd)
    {
        outError = "CreateWindowExW for overlay failed";
        return false;
    }

    // Critical: exclude our own overlay from WGC capture so there is ZERO feedback loop!
    // WDA_EXCLUDEFROMCAPTURE = 0x00000011 (Windows 10 2004+)
    SetWindowDisplayAffinity(m_hwnd, 0x00000011);

    // Disable DWM window animations on the overlay
    BOOL disableTrans = TRUE;
    DwmSetWindowAttribute(m_hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, &disableTrans, sizeof(disableTrans));

    DXGI_SWAP_CHAIN_DESC1 scd{};
    scd.Width = m_width;
    scd.Height = m_height;
    scd.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    scd.Stereo = FALSE;
    scd.SampleDesc.Count = 1;
    scd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    scd.BufferCount = kBufferCount;
    scd.Scaling = DXGI_SCALING_STRETCH;
    scd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
    scd.AlphaMode = DXGI_ALPHA_MODE_IGNORE;
    scd.Flags = (m_allowTearing && m_tearingSupported) ? DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING : 0;

    ComPtr<IDXGISwapChain1> sc1;
    HRESULT hr = factory->CreateSwapChainForHwnd(cmdQueue, m_hwnd, &scd, nullptr, nullptr, &sc1);
    if (FAILED(hr) || FAILED(sc1.As(&m_swapChain)))
    {
        outError = "CreateSwapChainForHwnd (DX12 FLIP_DISCARD) failed";
        Destroy();
        return false;
    }

    factory->MakeWindowAssociation(m_hwnd, DXGI_MWA_NO_ALT_ENTER);
    UpdateBackBuffers();

    ShowWindow(m_hwnd, SW_SHOWNOACTIVATE);
    m_visible = true;
    return true;
}

void OverlayWindow::UpdateBackBuffers()
{
    for (uint32_t i = 0; i < kBufferCount; ++i)
    {
        m_backBuffers[i].Reset();
        if (m_swapChain)
            m_swapChain->GetBuffer(i, IID_PPV_ARGS(&m_backBuffers[i]));
    }
}

bool OverlayWindow::ResizeSwapChain(uint32_t w, uint32_t h)
{
    if (!m_swapChain || w < 64 || h < 64) return false;
    for (auto& bb : m_backBuffers) bb.Reset();

    UINT flags = (m_allowTearing && m_tearingSupported) ? DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING : 0;
    HRESULT hr = m_swapChain->ResizeBuffers(kBufferCount, w, h, DXGI_FORMAT_R8G8B8A8_UNORM, flags);
    if (FAILED(hr)) return false;

    m_width = w;
    m_height = h;
    UpdateBackBuffers();
    return true;
}

bool OverlayWindow::SyncToTarget(bool& outVisible, bool& outResized, uint32_t& outW, uint32_t& outH)
{
    outResized = false;
    outW = m_width;
    outH = m_height;

    MSG msg{};
    while (PeekMessageW(&msg, m_hwnd, 0, 0, PM_REMOVE))
    {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }

    if (!IsWindow(m_targetHwnd))
    {
        outVisible = false;
        return false;
    }

    HWND fg = GetForegroundWindow();
    bool minimized = IsIconic(m_targetHwnd) != FALSE;
    bool targetFocused = (fg == m_targetHwnd || fg == m_hwnd);
    bool shouldShow = !minimized && targetFocused && IsWindowVisible(m_targetHwnd);

    if (!shouldShow)
    {
        if (m_visible)
        {
            ShowWindow(m_hwnd, SW_HIDE);
            m_visible = false;
        }
        outVisible = false;
        return true;
    }

    RECT rc{};
    GetClientRect(m_targetHwnd, &rc);
    POINT pt{ rc.left, rc.top };
    ClientToScreen(m_targetHwnd, &pt);
    uint32_t w = static_cast<uint32_t>(std::max<LONG>(0, rc.right - rc.left));
    uint32_t h = static_cast<uint32_t>(std::max<LONG>(0, rc.bottom - rc.top));

    if (w < 64 || h < 64)
    {
        if (m_visible) { ShowWindow(m_hwnd, SW_HIDE); m_visible = false; }
        outVisible = false;
        return true;
    }

    if (pt.x != m_lastX || pt.y != m_lastY || w != m_width || h != m_height || !m_visible)
    {
        m_lastX = pt.x;
        m_lastY = pt.y;
        SetWindowPos(m_hwnd, HWND_TOPMOST, pt.x, pt.y, static_cast<int>(w), static_cast<int>(h),
            SWP_NOACTIVATE | SWP_SHOWWINDOW);
        m_visible = true;
        if (w != m_width || h != m_height)
        {
            outResized = true;
            outW = w;
            outH = h;
        }
    }

    outVisible = true;
    return true;
}

ID3D12Resource* OverlayWindow::GetCurrentBackBuffer() const
{
    if (!m_swapChain) return nullptr;
    return m_backBuffers[m_swapChain->GetCurrentBackBufferIndex()].Get();
}

uint32_t OverlayWindow::GetCurrentBackBufferIndex() const
{
    return m_swapChain ? m_swapChain->GetCurrentBackBufferIndex() : 0;
}

void OverlayWindow::Present(bool vsync)
{
    if (!m_swapChain) return;
    UINT syncInterval = vsync ? 1u : 0u;
    UINT flags = (!vsync && m_allowTearing && m_tearingSupported) ? DXGI_PRESENT_ALLOW_TEARING : 0u;
    m_swapChain->Present(syncInterval, flags);
}
