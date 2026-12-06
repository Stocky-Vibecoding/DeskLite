#pragma once
#include <windows.h>
#include <cstdint>

#ifdef DESKLITE_FH_EXPORTS
#define DLFH_API __declspec(dllexport)
#else
#define DLFH_API __declspec(dllimport)
#endif

extern "C" {

#pragma pack(push, 4)
struct DlfhConfig
{
    int32_t multiplier;     // 2..4
    int32_t qualityK;       // 1..2
    int32_t repairMode;     // 0..2
    int32_t keepStatic;     // 0/1
    int32_t drawFps;        // 0/1
    int32_t vsync;          // 0/1
    int32_t allowTearing;   // 0/1
    float   accentR;
    float   accentG;
    float   accentB;
};

struct DlfhStats
{
    int32_t active;
    int32_t paused;
    int32_t gpuInterop;
    int32_t width;
    int32_t height;
    float   baseFps;
    float   outFps;
    float   gpuMs;
    char    gpuInfo[128];
    char    lastError[256];
};
#pragma pack(pop)

DLFH_API void* dlfh_create();
DLFH_API void  dlfh_destroy(void* ctx);
DLFH_API int   dlfh_start(void* ctx, HWND targetHwnd, const DlfhConfig* cfg);
DLFH_API void  dlfh_stop(void* ctx);
DLFH_API void  dlfh_update_config(void* ctx, const DlfhConfig* cfg);
DLFH_API int   dlfh_get_stats(void* ctx, DlfhStats* outStats);

}
