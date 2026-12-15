#pragma once
#include <windows.h>
#include <d3d12.h>
#include <wrl/client.h>
#include <cstdint>
#include <string>
#include <vector>
struct FgHudMaskRect { float x, y, w, h; };

struct FhEngine;
struct FhModel;
struct FhSession;
struct FhVkBuffer;
struct FhVkSemaphore;

// Dynamic runtime bridge to the shared %LOCALAPPDATA%\DeskLite\flyhigh\flyhigh.dll (v0.8.2+).
// 100% GPU-to-GPU zero-copy pipeline:
//   Input : WGC D3D11 SHARED_NTHANDLE textures -> fh_session_import_d3d11 (zero copy)
//   Output: fh_session_copy_out -> Vulkan OPAQUE_WIN32 VkBuffer -> vkCmdCopyBuffer -> D3D12 SHARED Default Buffer
//           synchronized via Vulkan Timeline Semaphore -> D3D12 Shared Fence (zero CPU readback!)
class FlyHighBridge
{
public:
    FlyHighBridge() = default;
    ~FlyHighBridge();

    static bool IsRuntimePresent();
    static std::string GetRuntimeDirUtf8();
    static std::wstring GetRuntimeDirWide();

    bool InitializeEngine(std::string& outInfo, std::string& outError);
    bool CreateSession(
        uint32_t width, uint32_t height,
        HANDLE d3d11Handle0, HANDLE d3d11Handle1,
        int qualityK, int repairMode, bool keepStatic, bool useProtectionMask,
        ID3D12Device* d3d12Device,
        std::string& outError);
    void UpdateHudMasks(const std::vector<FgHudMaskRect>& masks);

    bool Pair(int prevSlot, int currSlot);

    // 100% GPU-to-GPU path: generates alpha frame into D3D12 DEFAULT-heap buffer[ring] and signals GetD3D12Fence() = outFenceVal
    bool MidGpu(float alpha, int ring, uint64_t& outFenceVal);

    // CPU fallback path (only used if Vulkan->D3D12 interop is unavailable on an exotic GPU/driver)
    bool MidAndRead(float alpha, uint8_t* dstMapped, uint32_t dstRowPitch);

    void DestroySession();
    void ShutdownAll();
    void DetachForExit();

    bool IsEngineReady() const { return m_engine != nullptr && m_model != nullptr; }
    bool IsSessionReady() const { return m_session != nullptr && m_inSlot[0] >= 0 && m_inSlot[1] >= 0 && m_outSlot >= 0; }
    bool IsGpuInteropReady() const { return m_gpuInteropReady; }
    ID3D12Resource* GetD3D12Buffer(int ring) const { return m_d3d12OutBuf[ring & 1].Get(); }
    ID3D12Fence*    GetD3D12Fence() const { return m_d3d12Fence.Get(); }
    uint32_t        GetRowPitch() const { return m_rowPitch; }
    const std::string& GetEngineSummary() const { return m_engineSummary; }

private:
    bool LoadDll(std::string& outError);
    bool InitVulkanDevice(const uint8_t targetUuid[16], std::string& outError);
    bool InitGpuInterop(ID3D12Device* d3d12Device, uint32_t width, uint32_t height, std::string& outError);
    void DestroyGpuInterop();
    void ShutdownVulkanDevice();
    std::string LastErrorText() const;

    HMODULE    m_dll = nullptr;
    FhEngine*  m_engine = nullptr;
    FhModel*   m_model = nullptr;
    FhSession* m_session = nullptr;

    int        m_inSlot[2]{ -1, -1 };
    int        m_outSlot = -1;
    uint32_t   m_width = 0;
    uint32_t   m_height = 0;
    uint32_t   m_rowPitch = 0;
    uint64_t   m_bufBytes = 0;
    bool       m_gpuInteropReady = false;
    uint64_t   m_timelineVal = 0;

    // Vulkan interop device (persistent across session resizes)
    HMODULE    m_vkDll = nullptr;
    void*      m_vkInstance = nullptr;
    void*      m_vkPhysDev = nullptr;
    void*      m_vkDevice = nullptr;
    void*      m_vkQueue = nullptr;
    uint32_t   m_vkQueueFamily = 0;

    // Per-session GPU-to-GPU interop resources (2 ping-pong slots)
    uint64_t       m_vkSrcBuf[2]{ 0, 0 };
    uint64_t       m_vkSrcMem[2]{ 0, 0 };
    HANDLE         m_vkSrcHandle[2]{ nullptr, nullptr };
    FhVkBuffer*    m_fhVkBuf[2]{ nullptr, nullptr };

    Microsoft::WRL::ComPtr<ID3D12Resource> m_d3d12OutBuf[2];
    HANDLE         m_d3d12BufHandle[2]{ nullptr, nullptr };
    uint64_t       m_vkDstBuf[2]{ 0, 0 };
    uint64_t       m_vkDstMem[2]{ 0, 0 };

    uint64_t       m_vkCmdPool[2]{ 0, 0 };
    void*          m_vkCmdBuf[2]{ nullptr, nullptr };
    uint64_t       m_vkCmdFence[2]{ 0, 0 };
    bool           m_vkFenceSubmitted[2]{ false, false };

    uint64_t       m_vkFhSem = 0;
    HANDLE         m_vkFhSemHandle = nullptr;
    FhVkSemaphore* m_fhVkSem = nullptr;

    Microsoft::WRL::ComPtr<ID3D12Fence> m_d3d12Fence;
    HANDLE         m_d3d12FenceHandle = nullptr;
    uint64_t       m_vkD3d12Sem = 0;

    std::string          m_engineSummary;
    std::vector<uint8_t> m_rowStaging;
    std::vector<uint8_t> m_maskBuf;
};
