#include "DeskLiteFlyHighApi.h"
#include "WgcCapture.h"
#include "OverlayWindow.h"
#include "FlyHighBridge.h"

#include <d3d12.h>
#include <dxgi1_6.h>
#include <d3dcompiler.h>
#include <mmsystem.h>
#include <wrl/client.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstring>
#include <mutex>
#include <string>
#include <thread>

using Microsoft::WRL::ComPtr;

namespace
{
    static const char* kShaderBlitFps = R"HLSL(
cbuffer BlitCB : register(b0)
{
    uint  OutWidth;
    uint  OutHeight;
    uint  DrawFps;
    uint  BaseFpsInt;
    uint  OutFpsInt;
    uint  IsGpuInterop;
    uint  Pad0;
    uint  Pad1;
    float AccentR;
    float AccentG;
    float AccentB;
    float Pad2;
};

Texture2D<float4>   SrcTex : register(t0);
RWTexture2D<float4> DstTex : register(u0);

static const uint kDigits[11] = {
    0x7B6F, // 0
    0x2492, // 1
    0x73E7, // 2
    0x73CF, // 3
    0x5BC9, // 4
    0x79CF, // 5
    0x79EF, // 6
    0x7249, // 7
    0x7BEF, // 8
    0x7BCF, // 9
    0x1248  // / (10)
};

bool SampleDigit(uint glyph, int gx, int gy)
{
    if (gx < 0 || gx >= 3 || gy < 0 || gy >= 5 || glyph > 10) return false;
    uint bit = (uint)(14 - (gy * 3 + gx));
    return ((kDigits[glyph] >> bit) & 1u) != 0u;
}

float3 DrawFpsOverlay(int2 px, float3 bg)
{
    // Compact pill at (14, 14): "BBB / OOO"
    int ox = 14, oy = 14;
    int scale = 2;
    int padX = 10, padY = 6;
    int charW = 4 * scale; // 3px glyph + 1px gap
    int charH = 5 * scale;

    uint b = min(BaseFpsInt, 999u);
    uint o = min(OutFpsInt,  999u);
    uint chars[9];
    uint n = 0;
    if (b >= 100u) chars[n++] = (b / 100u) % 10u;
    if (b >= 10u)  chars[n++] = (b / 10u)  % 10u;
    chars[n++] = b % 10u;
    chars[n++] = 10u; // '/'
    if (o >= 100u) chars[n++] = (o / 100u) % 10u;
    if (o >= 10u)  chars[n++] = (o / 10u)  % 10u;
    chars[n++] = o % 10u;

    int boxW = padX * 2 + (int)n * charW - scale;
    int boxH = padY * 2 + charH;

    int lx = px.x - ox;
    int ly = px.y - oy;
    if (lx < 0 || ly < 0 || lx >= boxW || ly >= boxH)
        return bg;

    // Rounded corner clip (4px)
    int cx = min(lx, boxW - 1 - lx);
    int cy = min(ly, boxH - 1 - ly);
    if (cx + cy < 3) return bg;

    float3 col = lerp(bg, float3(0.05, 0.06, 0.08), 0.78);
    // Subtle top/border highlight
    if (lx == 0 || ly == 0 || lx == boxW - 1 || ly == boxH - 1)
        col = lerp(col, float3(AccentR, AccentG, AccentB), 0.35);

    int tx = lx - padX;
    int ty = ly - padY;
    if (tx >= 0 && ty >= 0 && ty < charH)
    {
        int ci = tx / charW;
        int rx = (tx % charW) / scale;
        int ry = ty / scale;
        if (ci >= 0 && ci < (int)n && rx < 3)
        {
            if (SampleDigit(chars[ci], rx, ry))
            {
                bool isSlash = (chars[ci] == 10u);
                bool isOut = false;
                // Find slash index
                for (uint k = 0; k < n; ++k)
                {
                    if (chars[k] == 10u && (uint)ci > k) { isOut = true; break; }
                }
                if (isSlash) col = float3(0.55, 0.60, 0.68);
                else if (isOut) col = float3(AccentR, AccentG, AccentB);
                else col = float3(0.95, 0.97, 0.99);
            }
        }
    }
    return col;
}

[numthreads(8, 8, 1)]
void CS_BlitFps(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= OutWidth || tid.y >= OutHeight) return;
    float4 c = SrcTex.Load(int3(tid.xy, 0));
    float3 rgb = c.rgb;
    if (DrawFps != 0u && tid.x < 180u && tid.y < 60u)
    {
        rgb = DrawFpsOverlay(int2(tid.xy), rgb);
    }
    DstTex[tid.xy] = float4(rgb, 1.0f);
}
)HLSL";

    struct alignas(256) BlitCB
    {
        uint32_t OutWidth;
        uint32_t OutHeight;
        uint32_t DrawFps;
        uint32_t BaseFpsInt;
        uint32_t OutFpsInt;
        uint32_t IsGpuInterop;
        uint32_t Pad0;
        uint32_t Pad1;
        float    AccentR;
        float    AccentG;
        float    AccentB;
        float    Pad2;
    };

    inline uint32_t AlignUp(uint32_t v, uint32_t a) { return (v + a - 1u) & ~(a - 1u); }

    inline D3D12_HEAP_PROPERTIES MakeHeapProps(D3D12_HEAP_TYPE type)
    {
        D3D12_HEAP_PROPERTIES hp{};
        hp.Type = type;
        return hp;
    }

    inline D3D12_RESOURCE_DESC MakeBufDesc(uint64_t bytes)
    {
        D3D12_RESOURCE_DESC d{};
        d.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
        d.Width = bytes;
        d.Height = 1;
        d.DepthOrArraySize = 1;
        d.MipLevels = 1;
        d.Format = DXGI_FORMAT_UNKNOWN;
        d.SampleDesc.Count = 1;
        d.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
        return d;
    }

    inline D3D12_RESOURCE_DESC MakeTex2DDesc(uint32_t w, uint32_t h, DXGI_FORMAT fmt, D3D12_RESOURCE_FLAGS flags)
    {
        D3D12_RESOURCE_DESC d{};
        d.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
        d.Width = w;
        d.Height = h;
        d.DepthOrArraySize = 1;
        d.MipLevels = 1;
        d.Format = fmt;
        d.SampleDesc.Count = 1;
        d.Layout = D3D12_TEXTURE_LAYOUT_UNKNOWN;
        d.Flags = flags;
        return d;
    }

    inline double NowMs()
    {
        using clk = std::chrono::steady_clock;
        static const auto t0 = clk::now();
        return std::chrono::duration<double, std::milli>(clk::now() - t0).count();
    }
}

class FlyHighNativeEngine
{
public:
    FlyHighNativeEngine()
    {
        m_cfg.multiplier = 2;
        m_cfg.qualityK = 1;
        m_cfg.repairMode = 1;
        m_cfg.keepStatic = 1;
        m_cfg.drawFps = 1;
        m_cfg.vsync = 0;
        m_cfg.allowTearing = 1;
        m_cfg.accentR = 0.46f;
        m_cfg.accentG = 0.88f;
        m_cfg.accentB = 0.36f;
        memset(&m_stats, 0, sizeof(m_stats));
    }

    ~FlyHighNativeEngine()
    {
        Stop();
        if (m_flyHigh.IsEngineReady())
        {
            // Avoid hanging inside NVIDIA Vulkan driver teardown during DLL unload
            m_flyHigh.DetachForExit();
        }
        ShutdownD3D12();
    }

    bool Start(HWND targetHwnd, const DlfhConfig& cfg)
    {
        Stop();
        if (!targetHwnd || !IsWindow(targetHwnd)) return false;

        {
            std::lock_guard<std::mutex> lk(m_cfgMutex);
            m_cfg = cfg;
        }
        {
            std::lock_guard<std::mutex> lk(m_statsMutex);
            memset(&m_stats, 0, sizeof(m_stats));
        }

        m_stopRequested.store(false);
        m_running.store(true);
        m_thread = std::thread(&FlyHighNativeEngine::WorkerThread, this, targetHwnd);
        return true;
    }

    void Stop()
    {
        m_stopRequested.store(true);
        if (m_thread.joinable())
            m_thread.join();
        m_running.store(false);
    }

    void UpdateConfig(const DlfhConfig& cfg)
    {
        std::lock_guard<std::mutex> lk(m_cfgMutex);
        m_cfg = cfg;
    }

    bool GetStats(DlfhStats& out)
    {
        std::lock_guard<std::mutex> lk(m_statsMutex);
        out = m_stats;
        return true;
    }

private:
    bool InitD3D12(std::string& outError)
    {
        if (m_device && m_cmdQueue && m_psoBlit) return true;

        if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&m_factory))))
        {
            outError = "CreateDXGIFactory1 failed";
            return false;
        }

        // Pick best discrete hardware adapter
        ComPtr<IDXGIAdapter1> best;
        SIZE_T bestVram = 0;
        for (UINT i = 0; ; ++i)
        {
            ComPtr<IDXGIAdapter1> ad;
            if (m_factory->EnumAdapters1(i, &ad) == DXGI_ERROR_NOT_FOUND) break;
            DXGI_ADAPTER_DESC1 desc{};
            ad->GetDesc1(&desc);
            if (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) continue;
            if (!best || desc.DedicatedVideoMemory > bestVram)
            {
                best = ad;
                bestVram = desc.DedicatedVideoMemory;
            }
        }
        if (!best)
        {
            outError = "No hardware GPU adapter found";
            return false;
        }
        m_adapter = best;

        if (FAILED(D3D12CreateDevice(m_adapter.Get(), D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&m_device))))
        {
            outError = "D3D12CreateDevice failed";
            return false;
        }

        D3D12_COMMAND_QUEUE_DESC qd{};
        qd.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
        qd.Priority = D3D12_COMMAND_QUEUE_PRIORITY_HIGH;
        if (FAILED(m_device->CreateCommandQueue(&qd, IID_PPV_ARGS(&m_cmdQueue))))
        {
            qd.Priority = D3D12_COMMAND_QUEUE_PRIORITY_NORMAL;
            if (FAILED(m_device->CreateCommandQueue(&qd, IID_PPV_ARGS(&m_cmdQueue))))
            {
                outError = "CreateCommandQueue failed";
                return false;
            }
        }

        for (int i = 0; i < 2; ++i)
        {
            if (FAILED(m_device->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&m_cmdAlloc[i]))))
            {
                outError = "CreateCommandAllocator failed";
                return false;
            }
            m_slotFence[i] = 0;
        }

        if (FAILED(m_device->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, m_cmdAlloc[0].Get(), nullptr, IID_PPV_ARGS(&m_cmdList))))
        {
            outError = "CreateCommandList failed";
            return false;
        }
        m_cmdList->Close();

        if (FAILED(m_device->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&m_fence))))
        {
            outError = "CreateFence failed";
            return false;
        }
        m_fenceEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        m_capEvent   = CreateEventW(nullptr, FALSE, FALSE, nullptr);

        // Descriptor heap (8 SRV/UAV slots)
        D3D12_DESCRIPTOR_HEAP_DESC hd{};
        hd.Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV;
        hd.NumDescriptors = 8;
        hd.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
        if (FAILED(m_device->CreateDescriptorHeap(&hd, IID_PPV_ARGS(&m_heap))))
        {
            outError = "CreateDescriptorHeap failed";
            return false;
        }
        m_descInc = m_device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);

        // Root signature: b0 (CBV), t0 (SRV table), u0 (UAV table)
        D3D12_DESCRIPTOR_RANGE srvRange{};
        srvRange.RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV;
        srvRange.NumDescriptors = 1;
        srvRange.BaseShaderRegister = 0;

        D3D12_DESCRIPTOR_RANGE uavRange{};
        uavRange.RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_UAV;
        uavRange.NumDescriptors = 1;
        uavRange.BaseShaderRegister = 0;

        D3D12_ROOT_PARAMETER params[3]{};
        params[0].ParameterType = D3D12_ROOT_PARAMETER_TYPE_CBV;
        params[0].Descriptor.ShaderRegister = 0;
        params[1].ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE;
        params[1].DescriptorTable.NumDescriptorRanges = 1;
        params[1].DescriptorTable.pDescriptorRanges = &srvRange;
        params[2].ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE;
        params[2].DescriptorTable.NumDescriptorRanges = 1;
        params[2].DescriptorTable.pDescriptorRanges = &uavRange;

        D3D12_ROOT_SIGNATURE_DESC rsd{};
        rsd.NumParameters = 3;
        rsd.pParameters = params;

        ComPtr<ID3DBlob> rsBlob, errBlob;
        if (FAILED(D3D12SerializeRootSignature(&rsd, D3D_ROOT_SIGNATURE_VERSION_1, &rsBlob, &errBlob)) ||
            FAILED(m_device->CreateRootSignature(0, rsBlob->GetBufferPointer(), rsBlob->GetBufferSize(), IID_PPV_ARGS(&m_rootSig))))
        {
            outError = "CreateRootSignature failed";
            return false;
        }

        // Compile CS_BlitFps
        ComPtr<ID3DBlob> csBlob;
        if (FAILED(D3DCompile(kShaderBlitFps, strlen(kShaderBlitFps), "BlitFps.hlsl", nullptr, nullptr, "CS_BlitFps", "cs_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &csBlob, &errBlob)))
        {
            outError = "D3DCompile(CS_BlitFps) failed";
            return false;
        }

        D3D12_COMPUTE_PIPELINE_STATE_DESC psd{};
        psd.pRootSignature = m_rootSig.Get();
        psd.CS.pShaderBytecode = csBlob->GetBufferPointer();
        psd.CS.BytecodeLength = csBlob->GetBufferSize();
        if (FAILED(m_device->CreateComputePipelineState(&psd, IID_PPV_ARGS(&m_psoBlit))))
        {
            outError = "CreateComputePipelineState failed";
            return false;
        }

        // 2-slot constant buffer
        auto upHeap = MakeHeapProps(D3D12_HEAP_TYPE_UPLOAD);
        auto cbDesc = MakeBufDesc(512);
        D3D12_RANGE noRead{ 0, 0 };
        if (FAILED(m_device->CreateCommittedResource(&upHeap, D3D12_HEAP_FLAG_NONE, &cbDesc, D3D12_RESOURCE_STATE_GENERIC_READ, nullptr, IID_PPV_ARGS(&m_cbUpload))) ||
            FAILED(m_cbUpload->Map(0, &noRead, reinterpret_cast<void**>(&m_cbMapped))))
        {
            outError = "CB upload creation failed";
            return false;
        }

        return true;
    }

    void WaitForFenceValue(uint64_t val)
    {
        if (!m_fence || !m_fenceEvent || val == 0) return;
        if (m_fence->GetCompletedValue() < val)
        {
            m_fence->SetEventOnCompletion(val, m_fenceEvent);
            WaitForSingleObject(m_fenceEvent, 400);
        }
    }

    void WaitForGpu()
    {
        if (!m_cmdQueue || !m_fence || !m_fenceEvent) return;
        uint64_t v = ++m_fenceVal;
        if (SUCCEEDED(m_cmdQueue->Signal(m_fence.Get(), v)))
            WaitForFenceValue(v);
    }

    void DestroyResolutionResources()
    {
        WaitForGpu();
        m_flyHigh.DestroySession();
        for (int i = 0; i < 2; ++i)
        {
            if (m_cpuUploadBuf[i] && m_cpuUploadMapped[i])
            {
                m_cpuUploadBuf[i]->Unmap(0, nullptr);
                m_cpuUploadMapped[i] = nullptr;
            }
            m_cpuUploadBuf[i].Reset();
        }
        m_interpTex.Reset();
        m_outTex.Reset();
        m_resWidth = 0;
        m_resHeight = 0;
        m_resSurfaceGen = 0;
        m_resK = -1;
        m_resRepair = -1;
        m_resKeepStatic = -1;
    }

    bool CreateResolutionResources(uint32_t w, uint32_t h, const DlfhConfig& cfg, std::string& outError)
    {
        if (w < 64 || h < 64) return false;
        if (m_resWidth == w && m_resHeight == h &&
            m_resSurfaceGen == m_capture.GetSurfaceGeneration() &&
            m_resK == cfg.qualityK && m_resRepair == cfg.repairMode && m_resKeepStatic == cfg.keepStatic &&
            m_flyHigh.IsSessionReady())
        {
            return true;
        }

        DestroyResolutionResources();

        HANDLE h0 = m_capture.GetSharedNtHandle(0);
        HANDLE h1 = m_capture.GetSharedNtHandle(1);
        if (!h0 || !h1)
        {
            outError = "WGC shared D3D11 handles unavailable";
            return false;
        }

        if (!m_flyHigh.CreateSession(
                w, h, h0, h1,
                cfg.qualityK, cfg.repairMode, cfg.keepStatic != 0, false,
                m_device.Get(), outError))
        {
            return false;
        }

        auto defHeap = MakeHeapProps(D3D12_HEAP_TYPE_DEFAULT);
        auto interpDesc = MakeTex2DDesc(w, h, DXGI_FORMAT_R8G8B8A8_UNORM, D3D12_RESOURCE_FLAG_NONE);
        auto outDesc    = MakeTex2DDesc(w, h, DXGI_FORMAT_R8G8B8A8_UNORM, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);

        if (FAILED(m_device->CreateCommittedResource(&defHeap, D3D12_HEAP_FLAG_NONE, &interpDesc, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&m_interpTex))) ||
            FAILED(m_device->CreateCommittedResource(&defHeap, D3D12_HEAP_FLAG_NONE, &outDesc, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&m_outTex))))
        {
            outError = "CreateCommittedResource(interp/out) failed";
            DestroyResolutionResources();
            return false;
        }
        m_stInterp = D3D12_RESOURCE_STATE_COMMON;
        m_stOut    = D3D12_RESOURCE_STATE_COMMON;

        if (!m_flyHigh.IsGpuInteropReady())
        {
            m_cpuRowPitch = AlignUp(w * 4u, 256u);
            auto upHeap = MakeHeapProps(D3D12_HEAP_TYPE_UPLOAD);
            auto upDesc = MakeBufDesc(static_cast<uint64_t>(m_cpuRowPitch) * h);
            D3D12_RANGE noRead{ 0, 0 };
            for (int i = 0; i < 2; ++i)
            {
                if (FAILED(m_device->CreateCommittedResource(&upHeap, D3D12_HEAP_FLAG_NONE, &upDesc, D3D12_RESOURCE_STATE_GENERIC_READ, nullptr, IID_PPV_ARGS(&m_cpuUploadBuf[i]))) ||
                    FAILED(m_cpuUploadBuf[i]->Map(0, &noRead, reinterpret_cast<void**>(&m_cpuUploadMapped[i]))))
                {
                    outError = "Fallback upload buffer creation failed";
                    DestroyResolutionResources();
                    return false;
                }
            }
        }

        // Fill descriptors: 0=WGC0, 1=WGC1, 2=m_interpTex, 4=m_outTex UAV
        D3D12_CPU_DESCRIPTOR_HANDLE cpuBase = m_heap->GetCPUDescriptorHandleForHeapStart();
        auto cpuAt = [&](uint32_t idx) {
            D3D12_CPU_DESCRIPTOR_HANDLE hdl = cpuBase;
            hdl.ptr += static_cast<SIZE_T>(idx) * m_descInc;
            return hdl;
        };

        auto setSrv = [&](uint32_t idx, ID3D12Resource* res, DXGI_FORMAT fmt) {
            D3D12_SHADER_RESOURCE_VIEW_DESC d{};
            d.Format = fmt;
            d.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
            d.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
            d.Texture2D.MipLevels = 1;
            m_device->CreateShaderResourceView(res, &d, cpuAt(idx));
        };

        setSrv(0, m_capture.GetSharedD3D12Resource(0), DXGI_FORMAT_B8G8R8A8_UNORM);
        setSrv(1, m_capture.GetSharedD3D12Resource(1), DXGI_FORMAT_B8G8R8A8_UNORM);
        setSrv(2, m_interpTex.Get(), DXGI_FORMAT_R8G8B8A8_UNORM);

        D3D12_UNORDERED_ACCESS_VIEW_DESC uav{};
        uav.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        uav.ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D;
        m_device->CreateUnorderedAccessView(m_outTex.Get(), nullptr, &uav, cpuAt(4));

        m_resWidth      = w;
        m_resHeight     = h;
        m_resSurfaceGen = m_capture.GetSurfaceGeneration();
        m_resK          = cfg.qualityK;
        m_resRepair     = cfg.repairMode;
        m_resKeepStatic = cfg.keepStatic;
        return true;
    }

    static void Barrier(ID3D12GraphicsCommandList* cl, ID3D12Resource* res, D3D12_RESOURCE_STATES before, D3D12_RESOURCE_STATES after)
    {
        if (!res || before == after) return;
        D3D12_RESOURCE_BARRIER b{};
        b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
        b.Transition.pResource = res;
        b.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
        b.Transition.StateBefore = before;
        b.Transition.StateAfter = after;
        cl->ResourceBarrier(1, &b);
    }

    void PresentRealSlot(int slot, const DlfhConfig& cfg, uint64_t waitCapFence)
    {
        ID3D12Resource* bb = m_overlay.GetCurrentBackBuffer();
        ID3D12Resource* srcTex = m_capture.GetSharedD3D12Resource(slot);
        if (!bb || !srcTex) return;

        const uint32_t ring = m_ring & 1u;
        m_ring ^= 1u;
        WaitForFenceValue(m_slotFence[ring]);

        BlitCB cb{};
        cb.OutWidth = m_resWidth;
        cb.OutHeight = m_resHeight;
        cb.DrawFps = cfg.drawFps ? 1u : 0u;
        {
            std::lock_guard<std::mutex> lk(m_statsMutex);
            cb.BaseFpsInt = static_cast<uint32_t>(std::max(0.0f, std::round(m_stats.baseFps)));
            cb.OutFpsInt  = static_cast<uint32_t>(std::max(0.0f, std::round(m_stats.outFps)));
        }
        cb.IsGpuInterop = m_flyHigh.IsGpuInteropReady() ? 1u : 0u;
        cb.AccentR = cfg.accentR;
        cb.AccentG = cfg.accentG;
        cb.AccentB = cfg.accentB;
        memcpy(m_cbMapped + ring * 256u, &cb, sizeof(cb));

        D3D12_GPU_DESCRIPTOR_HANDLE gpuBase = m_heap->GetGPUDescriptorHandleForHeapStart();
        auto gpuAt = [&](uint32_t idx) {
            D3D12_GPU_DESCRIPTOR_HANDLE hdl = gpuBase;
            hdl.ptr += static_cast<UINT64>(idx) * m_descInc;
            return hdl;
        };

        m_cmdAlloc[ring]->Reset();
        m_cmdList->Reset(m_cmdAlloc[ring].Get(), m_psoBlit.Get());

        Barrier(m_cmdList.Get(), srcTex, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
        Barrier(m_cmdList.Get(), m_outTex.Get(), m_stOut, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        m_stOut = D3D12_RESOURCE_STATE_UNORDERED_ACCESS;

        ID3D12DescriptorHeap* heaps[] = { m_heap.Get() };
        m_cmdList->SetDescriptorHeaps(1, heaps);
        m_cmdList->SetComputeRootSignature(m_rootSig.Get());
        m_cmdList->SetComputeRootConstantBufferView(0, m_cbUpload->GetGPUVirtualAddress() + ring * 256u);
        m_cmdList->SetComputeRootDescriptorTable(1, gpuAt(static_cast<uint32_t>(slot & 1)));
        m_cmdList->SetComputeRootDescriptorTable(2, gpuAt(4));
        m_cmdList->Dispatch((m_resWidth + 7) / 8, (m_resHeight + 7) / 8, 1);

        Barrier(m_cmdList.Get(), srcTex, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON);
        Barrier(m_cmdList.Get(), m_outTex.Get(), m_stOut, D3D12_RESOURCE_STATE_COPY_SOURCE);
        m_stOut = D3D12_RESOURCE_STATE_COPY_SOURCE;
        Barrier(m_cmdList.Get(), bb, D3D12_RESOURCE_STATE_PRESENT, D3D12_RESOURCE_STATE_COPY_DEST);

        D3D12_RESOURCE_DESC bbDesc = bb->GetDesc();
        uint32_t cw = std::min<uint32_t>(m_resWidth, static_cast<uint32_t>(bbDesc.Width));
        uint32_t ch = std::min<uint32_t>(m_resHeight, bbDesc.Height);
        D3D12_TEXTURE_COPY_LOCATION sLoc{ m_outTex.Get(), D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX, { 0 } };
        D3D12_TEXTURE_COPY_LOCATION dLoc{ bb, D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX, { 0 } };
        D3D12_BOX box{ 0, 0, 0, cw, ch, 1 };
        m_cmdList->CopyTextureRegion(&dLoc, 0, 0, 0, &sLoc, &box);

        Barrier(m_cmdList.Get(), bb, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_PRESENT);
        m_cmdList->Close();

        if (waitCapFence > 0 && m_capture.GetSharedD3D12Fence())
            m_cmdQueue->Wait(m_capture.GetSharedD3D12Fence(), waitCapFence);

        ID3D12CommandList* lists[] = { m_cmdList.Get() };
        m_cmdQueue->ExecuteCommandLists(1, lists);
        m_slotFence[ring] = ++m_fenceVal;
        m_cmdQueue->Signal(m_fence.Get(), m_slotFence[ring]);

        m_overlay.Present(cfg.vsync != 0);
    }

    bool PresentMidFrame(float alpha, const DlfhConfig& cfg)
    {
        ID3D12Resource* bb = m_overlay.GetCurrentBackBuffer();
        if (!bb) return false;

        const uint32_t ring = m_ring & 1u;
        m_ring ^= 1u;
        WaitForFenceValue(m_slotFence[ring]);

        ID3D12Resource* srcBuf = nullptr;
        uint32_t srcPitch = 0;
        uint64_t fhWaitFence = 0;

        if (m_flyHigh.IsGpuInteropReady())
        {
            if (!m_flyHigh.MidGpu(alpha, static_cast<int>(ring), fhWaitFence))
                return false;
            srcBuf = m_flyHigh.GetD3D12Buffer(static_cast<int>(ring));
            srcPitch = m_flyHigh.GetRowPitch();
        }
        else if (m_cpuUploadBuf[ring] && m_cpuUploadMapped[ring])
        {
            if (!m_flyHigh.MidAndRead(alpha, m_cpuUploadMapped[ring], m_cpuRowPitch))
                return false;
            srcBuf = m_cpuUploadBuf[ring].Get();
            srcPitch = m_cpuRowPitch;
        }
        if (!srcBuf || srcPitch < m_resWidth * 4u) return false;

        m_cmdAlloc[ring]->Reset();
        m_cmdList->Reset(m_cmdAlloc[ring].Get(), nullptr);

        D3D12_RESOURCE_DESC bbDesc = bb->GetDesc();
        uint32_t cw = std::min<uint32_t>(m_resWidth, static_cast<uint32_t>(bbDesc.Width));
        uint32_t ch = std::min<uint32_t>(m_resHeight, bbDesc.Height);

        D3D12_TEXTURE_COPY_LOCATION bufLoc{};
        bufLoc.pResource = srcBuf;
        bufLoc.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT;
        bufLoc.PlacedFootprint.Offset = 0;
        bufLoc.PlacedFootprint.Footprint.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        bufLoc.PlacedFootprint.Footprint.Width = m_resWidth;
        bufLoc.PlacedFootprint.Footprint.Height = m_resHeight;
        bufLoc.PlacedFootprint.Footprint.Depth = 1;
        bufLoc.PlacedFootprint.Footprint.RowPitch = srcPitch;

        if (cfg.drawFps == 0)
        {
            // Ultra-fast direct VRAM copy straight into SwapChain BackBuffer!
            Barrier(m_cmdList.Get(), bb, D3D12_RESOURCE_STATE_PRESENT, D3D12_RESOURCE_STATE_COPY_DEST);
            D3D12_TEXTURE_COPY_LOCATION dLoc{ bb, D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX, { 0 } };
            D3D12_BOX box{ 0, 0, 0, cw, ch, 1 };
            m_cmdList->CopyTextureRegion(&dLoc, 0, 0, 0, &bufLoc, &box);
            Barrier(m_cmdList.Get(), bb, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_PRESENT);
        }
        else
        {
            // Copy into m_interpTex -> stamp crisp GPU FPS pill -> Copy to BackBuffer
            Barrier(m_cmdList.Get(), m_interpTex.Get(), m_stInterp, D3D12_RESOURCE_STATE_COPY_DEST);
            m_stInterp = D3D12_RESOURCE_STATE_COPY_DEST;
            D3D12_TEXTURE_COPY_LOCATION iLoc{ m_interpTex.Get(), D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX, { 0 } };
            m_cmdList->CopyTextureRegion(&iLoc, 0, 0, 0, &bufLoc, nullptr);

            Barrier(m_cmdList.Get(), m_interpTex.Get(), m_stInterp, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
            m_stInterp = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
            Barrier(m_cmdList.Get(), m_outTex.Get(), m_stOut, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            m_stOut = D3D12_RESOURCE_STATE_UNORDERED_ACCESS;

            BlitCB cb{};
            cb.OutWidth = m_resWidth;
            cb.OutHeight = m_resHeight;
            cb.DrawFps = 1u;
            {
                std::lock_guard<std::mutex> lk(m_statsMutex);
                cb.BaseFpsInt = static_cast<uint32_t>(std::max(0.0f, std::round(m_stats.baseFps)));
                cb.OutFpsInt  = static_cast<uint32_t>(std::max(0.0f, std::round(m_stats.outFps)));
            }
            cb.IsGpuInterop = m_flyHigh.IsGpuInteropReady() ? 1u : 0u;
            cb.AccentR = cfg.accentR;
            cb.AccentG = cfg.accentG;
            cb.AccentB = cfg.accentB;
            memcpy(m_cbMapped + ring * 256u, &cb, sizeof(cb));

            D3D12_GPU_DESCRIPTOR_HANDLE gpuBase = m_heap->GetGPUDescriptorHandleForHeapStart();
            auto gpuAt = [&](uint32_t idx) {
                D3D12_GPU_DESCRIPTOR_HANDLE hdl = gpuBase;
                hdl.ptr += static_cast<UINT64>(idx) * m_descInc;
                return hdl;
            };

            ID3D12DescriptorHeap* heaps[] = { m_heap.Get() };
            m_cmdList->SetDescriptorHeaps(1, heaps);
            m_cmdList->SetComputeRootSignature(m_rootSig.Get());
            m_cmdList->SetPipelineState(m_psoBlit.Get());
            m_cmdList->SetComputeRootConstantBufferView(0, m_cbUpload->GetGPUVirtualAddress() + ring * 256u);
            m_cmdList->SetComputeRootDescriptorTable(1, gpuAt(2));
            m_cmdList->SetComputeRootDescriptorTable(2, gpuAt(4));
            m_cmdList->Dispatch((m_resWidth + 7) / 8, (m_resHeight + 7) / 8, 1);

            Barrier(m_cmdList.Get(), m_outTex.Get(), m_stOut, D3D12_RESOURCE_STATE_COPY_SOURCE);
            m_stOut = D3D12_RESOURCE_STATE_COPY_SOURCE;
            Barrier(m_cmdList.Get(), bb, D3D12_RESOURCE_STATE_PRESENT, D3D12_RESOURCE_STATE_COPY_DEST);

            D3D12_TEXTURE_COPY_LOCATION sLoc{ m_outTex.Get(), D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX, { 0 } };
            D3D12_TEXTURE_COPY_LOCATION dLoc{ bb, D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX, { 0 } };
            D3D12_BOX box{ 0, 0, 0, cw, ch, 1 };
            m_cmdList->CopyTextureRegion(&dLoc, 0, 0, 0, &sLoc, &box);
            Barrier(m_cmdList.Get(), bb, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_PRESENT);
        }

        m_cmdList->Close();

        if (fhWaitFence > 0 && m_flyHigh.GetD3D12Fence())
            m_cmdQueue->Wait(m_flyHigh.GetD3D12Fence(), fhWaitFence);

        ID3D12CommandList* lists[] = { m_cmdList.Get() };
        m_cmdQueue->ExecuteCommandLists(1, lists);
        m_slotFence[ring] = ++m_fenceVal;
        m_cmdQueue->Signal(m_fence.Get(), m_slotFence[ring]);

        m_overlay.Present(cfg.vsync != 0);
        return true;
    }

    void ShutdownSession()
    {
        m_overlay.HideImmediate();
        WaitForGpu();
        DestroyResolutionResources();
        m_capture.Shutdown();
        m_overlay.Destroy();
    }

    void ShutdownD3D12()
    {
        ShutdownSession();
        if (m_cbUpload && m_cbMapped) { m_cbUpload->Unmap(0, nullptr); m_cbMapped = nullptr; }
        m_cbUpload.Reset();
        m_psoBlit.Reset();
        m_rootSig.Reset();
        m_heap.Reset();
        m_cmdList.Reset();
        for (int i = 0; i < 2; ++i) m_cmdAlloc[i].Reset();
        m_fence.Reset();
        if (m_fenceEvent) { CloseHandle(m_fenceEvent); m_fenceEvent = nullptr; }
        if (m_capEvent)   { CloseHandle(m_capEvent);   m_capEvent = nullptr; }
        m_cmdQueue.Reset();
        m_device.Reset();
        m_adapter.Reset();
        m_factory.Reset();
    }

    void WorkerThread(HWND targetHwnd)
    {
        timeBeginPeriod(1);
        SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL);

        DlfhConfig cfg{};
        {
            std::lock_guard<std::mutex> lk(m_cfgMutex);
            cfg = m_cfg;
        }

        std::string err;
        if (!InitD3D12(err) ||
            !m_overlay.Create(m_factory.Get(), m_cmdQueue.Get(), targetHwnd, cfg.allowTearing != 0, err) ||
            !m_capture.Initialize(m_adapter.Get(), m_device.Get(), targetHwnd, false, err) ||
            !CreateResolutionResources(m_capture.GetWidth(), m_capture.GetHeight(), cfg, err))
        {
            std::lock_guard<std::mutex> lk(m_statsMutex);
            strncpy_s(m_stats.lastError, err.c_str(), sizeof(m_stats.lastError) - 1);
            m_stats.active = 0;
            m_running.store(false);
            ShutdownSession();
            timeEndPeriod(1);
            return;
        }

        {
            std::lock_guard<std::mutex> lk(m_statsMutex);
            m_stats.active = 1;
            m_stats.gpuInterop = m_flyHigh.IsGpuInteropReady() ? 1 : 0;
            m_stats.width = static_cast<int32_t>(m_resWidth);
            m_stats.height = static_cast<int32_t>(m_resHeight);
            strncpy_s(m_stats.gpuInfo, m_flyHigh.GetEngineSummary().c_str(), sizeof(m_stats.gpuInfo) - 1);
        }

        bool hasPrev = false;
        int prevSlot = 0, currSlot = 0;
        bool paired = false;
        double lastRealMs = 0.0;
        double emaDtMs = 16.67;

        int midPending = 0;
        int midTotal = 1;
        double pairStartMs = 0.0;
        double nextMidDueMs = 0.0;

        double statWinStart = NowMs();
        int baseWin = 0, outWin = 0;
        double emaBase = 0.0, emaOut = 0.0;
        double emaGpuMs = 0.0;

        while (!m_stopRequested.load())
        {
            {
                std::lock_guard<std::mutex> lk(m_cfgMutex);
                cfg = m_cfg;
            }

            bool visible = false, resized = false;
            uint32_t ovW = 0, ovH = 0;
            if (!m_overlay.SyncToTarget(visible, resized, ovW, ovH))
                break;

            if (!visible)
            {
                std::lock_guard<std::mutex> lk(m_statsMutex);
                m_stats.paused = 1;
                Sleep(25);
                continue;
            }
            if (resized && ovW >= 64 && ovH >= 64)
            {
                WaitForGpu();
                m_overlay.ResizeSwapChain(ovW, ovH);
            }

            uint64_t capFence = 0;
            uint32_t capW = 0, capH = 0;
            if (m_capture.TryAcquireFrame(capFence, capW, capH))
            {
                double tNow = NowMs();
                if (capW != m_resWidth || capH != m_resHeight ||
                    m_capture.GetSurfaceGeneration() != m_resSurfaceGen ||
                    m_resK != cfg.qualityK || m_resRepair != cfg.repairMode || m_resKeepStatic != cfg.keepStatic)
                {
                    std::string rErr;
                    if (!CreateResolutionResources(capW, capH, cfg, rErr))
                    {
                        std::lock_guard<std::mutex> lk(m_statsMutex);
                        strncpy_s(m_stats.lastError, rErr.c_str(), sizeof(m_stats.lastError) - 1);
                        break;
                    }
                    hasPrev = false;
                    paired = false;
                    midPending = 0;
                }

                if (lastRealMs > 0.0)
                {
                    double dt = tNow - lastRealMs;
                    if (dt >= 4.0 && dt <= 80.0)
                        emaDtMs = emaDtMs * 0.75 + dt * 0.25;
                }
                lastRealMs = tNow;
                baseWin++;

                prevSlot = currSlot;
                currSlot = m_capture.GetLastWriteSlot();

                // Wait for WGC D3D11 copy into currSlot before FlyHigh Vulkan reads it (<0.2ms)
                if (m_capture.GetSharedD3D12Fence() && capFence > 0 &&
                    m_capture.GetSharedD3D12Fence()->GetCompletedValue() < capFence)
                {
                    m_capture.GetSharedD3D12Fence()->SetEventOnCompletion(capFence, m_capEvent);
                    WaitForSingleObject(m_capEvent, 16);
                }

                if (!hasPrev)
                {
                    PresentRealSlot(currSlot, cfg, capFence);
                    outWin++;
                    hasPrev = true;
                    paired = false;
                    midPending = 0;
                }
                else
                {
                    // Monotonic forward order: present anchor (prevSlot = t=0) -> Pair(prev, curr) -> pace mids (1/N .. (N-1)/N)
                    double t0 = NowMs();
                    PresentRealSlot(prevSlot, cfg, 0);
                    outWin++;

                    paired = m_flyHigh.Pair(prevSlot, currSlot);
                    double pairMs = NowMs() - t0;
                    emaGpuMs = (emaGpuMs < 0.01) ? pairMs : (emaGpuMs * 0.8 + pairMs * 0.2);

                    int mult = std::clamp(cfg.multiplier, 2, 4);
                    if (paired && mult >= 2)
                    {
                        midTotal = mult;
                        midPending = mult - 1;
                        pairStartMs = tNow;
                        nextMidDueMs = pairStartMs + (emaDtMs / static_cast<double>(mult));
                    }
                    else
                    {
                        midPending = 0;
                    }
                }
            }
            else if (paired && midPending > 0)
            {
                double tNow = NowMs();
                if (tNow >= nextMidDueMs)
                {
                    int idx = (midTotal - midPending); // 1 .. mult-1
                    float alpha = static_cast<float>(idx) / static_cast<float>(midTotal);
                    double t0 = NowMs();
                    if (PresentMidFrame(alpha, cfg))
                    {
                        outWin++;
                        double midMs = NowMs() - t0;
                        emaGpuMs = emaGpuMs * 0.8 + (midMs * 2.0) * 0.2;
                    }
                    midPending--;
                    if (midPending > 0)
                    {
                        int nextIdx = (midTotal - midPending);
                        nextMidDueMs = pairStartMs + emaDtMs * (static_cast<double>(nextIdx) / static_cast<double>(midTotal));
                    }
                }
                else
                {
                    double rem = nextMidDueMs - tNow;
                    if (rem > 1.5) Sleep(1);
                    else SwitchToThread();
                }
            }
            else
            {
                Sleep(1);
            }

            double tStat = NowMs();
            double win = tStat - statWinStart;
            if (win >= 500.0)
            {
                double sec = win / 1000.0;
                double rb = baseWin / sec;
                double ro = outWin / sec;
                emaBase = (emaBase < 0.1) ? rb : (emaBase * 0.55 + rb * 0.45);
                emaOut  = (emaOut  < 0.1) ? ro : (emaOut  * 0.55 + ro * 0.45);

                std::lock_guard<std::mutex> lk(m_statsMutex);
                m_stats.active = 1;
                m_stats.paused = 0;
                m_stats.gpuInterop = m_flyHigh.IsGpuInteropReady() ? 1 : 0;
                m_stats.width = static_cast<int32_t>(m_resWidth);
                m_stats.height = static_cast<int32_t>(m_resHeight);
                m_stats.baseFps = static_cast<float>(emaBase);
                m_stats.outFps  = static_cast<float>(emaOut);
                m_stats.gpuMs   = static_cast<float>(emaGpuMs);
                strncpy_s(m_stats.gpuInfo, m_flyHigh.GetEngineSummary().c_str(), sizeof(m_stats.gpuInfo) - 1);

                statWinStart = tStat;
                baseWin = 0;
                outWin = 0;
            }
        }

        {
            std::lock_guard<std::mutex> lk(m_statsMutex);
            m_stats.active = 0;
            m_stats.paused = 0;
        }
        ShutdownSession();
        m_running.store(false);
        timeEndPeriod(1);
    }

    ComPtr<IDXGIFactory4>        m_factory;
    ComPtr<IDXGIAdapter1>        m_adapter;
    ComPtr<ID3D12Device>         m_device;
    ComPtr<ID3D12CommandQueue>   m_cmdQueue;
    ComPtr<ID3D12CommandAllocator> m_cmdAlloc[2];
    ComPtr<ID3D12GraphicsCommandList> m_cmdList;
    ComPtr<ID3D12Fence>          m_fence;
    HANDLE                       m_fenceEvent = nullptr;
    HANDLE                       m_capEvent = nullptr;
    uint64_t                     m_fenceVal = 0;
    uint64_t                     m_slotFence[2]{ 0, 0 };
    uint32_t                     m_ring = 0;

    ComPtr<ID3D12DescriptorHeap> m_heap;
    uint32_t                     m_descInc = 0;
    ComPtr<ID3D12RootSignature>  m_rootSig;
    ComPtr<ID3D12PipelineState>  m_psoBlit;
    ComPtr<ID3D12Resource>       m_cbUpload;
    uint8_t*                     m_cbMapped = nullptr;

    ComPtr<ID3D12Resource>       m_interpTex;
    ComPtr<ID3D12Resource>       m_outTex;
    D3D12_RESOURCE_STATES        m_stInterp = D3D12_RESOURCE_STATE_COMMON;
    D3D12_RESOURCE_STATES        m_stOut    = D3D12_RESOURCE_STATE_COMMON;

    ComPtr<ID3D12Resource>       m_cpuUploadBuf[2];
    uint8_t*                     m_cpuUploadMapped[2]{ nullptr, nullptr };
    uint32_t                     m_cpuRowPitch = 0;

    uint32_t                     m_resWidth = 0;
    uint32_t                     m_resHeight = 0;
    uint32_t                     m_resSurfaceGen = 0;
    int32_t                      m_resK = -1;
    int32_t                      m_resRepair = -1;
    int32_t                      m_resKeepStatic = -1;

    WgcCapture                   m_capture;
    OverlayWindow                m_overlay;
    FlyHighBridge                m_flyHigh;

    std::mutex                   m_cfgMutex;
    DlfhConfig                   m_cfg{};
    std::mutex                   m_statsMutex;
    DlfhStats                    m_stats{};

    std::atomic<bool>            m_running{ false };
    std::atomic<bool>            m_stopRequested{ false };
    std::thread                  m_thread;
};

extern "C" {

DLFH_API void* dlfh_create()
{
    return new FlyHighNativeEngine();
}

DLFH_API void dlfh_destroy(void* ctx)
{
    delete static_cast<FlyHighNativeEngine*>(ctx);
}

DLFH_API int dlfh_start(void* ctx, HWND targetHwnd, const DlfhConfig* cfg)
{
    if (!ctx || !cfg) return 0;
    return static_cast<FlyHighNativeEngine*>(ctx)->Start(targetHwnd, *cfg) ? 1 : 0;
}

DLFH_API void dlfh_stop(void* ctx)
{
    if (ctx) static_cast<FlyHighNativeEngine*>(ctx)->Stop();
}

DLFH_API void dlfh_update_config(void* ctx, const DlfhConfig* cfg)
{
    if (ctx && cfg) static_cast<FlyHighNativeEngine*>(ctx)->UpdateConfig(*cfg);
}

DLFH_API int dlfh_get_stats(void* ctx, DlfhStats* outStats)
{
    if (!ctx || !outStats) return 0;
    return static_cast<FlyHighNativeEngine*>(ctx)->GetStats(*outStats) ? 1 : 0;
}

}
