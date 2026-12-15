#include "FlyHighBridge.h"
#include <algorithm>
#include <cstring>

namespace
{
    // ==================== FlyHigh C ABI ====================
    struct FhEngineOptions
    {
        uint32_t    backend;
        uint32_t    tensor_cores;
        uint32_t    autotune;
        const char* adapter;
        uint32_t    precision;
        const char* tune_cache;
        uint32_t    compact_memory;
        const char* dxc_path;
    };

    struct FhSessionOptions
    {
        uint32_t    width, height;
        uint32_t    internal_w, internal_h;
        uint32_t    k;
        uint32_t    repair;
        uint32_t    render;
        uint32_t    keep_static;
        uint32_t    static_frames;
        uint32_t    static_tolerance;
        uint32_t    fast_render;
        uint32_t    linear_t;
        uint32_t    keep_maps;
        uint32_t    protection_mask;
        const char* tune;
    };

    struct FhVkMemory
    {
        intptr_t handle;
        uint64_t allocation_size;
        uint32_t memory_type_index;
    };

    using PFN_fh_last_error              = const char* (*)(void);
    using PFN_fh_engine_options_default  = FhEngineOptions (*)(void);
    using PFN_fh_engine_create           = FhEngine* (*)(const FhEngineOptions*);
    using PFN_fh_engine_destroy          = void (*)(FhEngine*);
    using PFN_fh_engine_info             = int (*)(const FhEngine*, char*, size_t);
    using PFN_fh_engine_vulkan_interop   = int (*)(const FhEngine*, uint8_t*);
    using PFN_fh_vk_row_pitch            = uint32_t (*)(uint32_t);
    using PFN_fh_vk_buffer_import        = FhVkBuffer* (*)(const FhEngine*, const FhVkMemory*, uint64_t);
    using PFN_fh_vk_buffer_destroy       = void (*)(FhVkBuffer*);
    using PFN_fh_vk_semaphore_import     = FhVkSemaphore* (*)(const FhEngine*, intptr_t, uint32_t);
    using PFN_fh_vk_semaphore_destroy    = void (*)(FhVkSemaphore*);
    using PFN_fh_model_load              = FhModel* (*)(const char*);
    using PFN_fh_model_destroy           = void (*)(FhModel*);
    using PFN_fh_session_options_default = FhSessionOptions (*)(uint32_t, uint32_t);
    using PFN_fh_session_create          = FhSession* (*)(const FhEngine*, const FhModel*, const FhSessionOptions*);
    using PFN_fh_session_destroy         = void (*)(FhSession*);
    using PFN_fh_session_add_output      = int (*)(FhSession*);
    using PFN_fh_session_import_d3d11    = int (*)(FhSession*, const FhEngine*, intptr_t, uint32_t, uint32_t);
    using PFN_fh_session_write_mask      = int (*)(const FhSession*, const uint8_t*, size_t);
    using PFN_fh_session_pair            = int (*)(const FhSession*, uint32_t, uint32_t);
    using PFN_fh_session_mid             = int (*)(const FhSession*, float, uint32_t);
    using PFN_fh_session_read_rgba       = int (*)(const FhSession*, uint32_t, uint8_t*, size_t);
    using PFN_fh_session_copy_out        = int (*)(FhSession*, const FhEngine*, uint32_t, const FhVkBuffer*, uint32_t, const FhVkSemaphore*, uint64_t);
    using PFN_fh_session_warm_up         = int (*)(FhSession*);

    struct FhApiTable
    {
        PFN_fh_last_error              last_error = nullptr;
        PFN_fh_engine_options_default  engine_options_default = nullptr;
        PFN_fh_engine_create           engine_create = nullptr;
        PFN_fh_engine_destroy          engine_destroy = nullptr;
        PFN_fh_engine_info             engine_info = nullptr;
        PFN_fh_engine_vulkan_interop   engine_vulkan_interop = nullptr;
        PFN_fh_vk_row_pitch            vk_row_pitch = nullptr;
        PFN_fh_vk_buffer_import        vk_buffer_import = nullptr;
        PFN_fh_vk_buffer_destroy       vk_buffer_destroy = nullptr;
        PFN_fh_vk_semaphore_import     vk_semaphore_import = nullptr;
        PFN_fh_vk_semaphore_destroy    vk_semaphore_destroy = nullptr;
        PFN_fh_model_load              model_load = nullptr;
        PFN_fh_model_destroy           model_destroy = nullptr;
        PFN_fh_session_options_default session_options_default = nullptr;
        PFN_fh_session_create          session_create = nullptr;
        PFN_fh_session_destroy         session_destroy = nullptr;
        PFN_fh_session_add_output      session_add_output = nullptr;
        PFN_fh_session_import_d3d11    session_import_d3d11 = nullptr;
        PFN_fh_session_write_mask      session_write_mask = nullptr;
        PFN_fh_session_pair            session_pair = nullptr;
        PFN_fh_session_mid             session_mid = nullptr;
        PFN_fh_session_read_rgba       session_read_rgba = nullptr;
        PFN_fh_session_copy_out        session_copy_out = nullptr;
        PFN_fh_session_warm_up         session_warm_up = nullptr;
    };

    static FhApiTable g_fh{};

    // ==================== Minimal Self-Contained Vulkan 1.2 Win32 Interop ABI ====================
    using VkResult = int32_t;
    using VkFlags  = uint32_t;
    using VkBool32 = uint32_t;

    constexpr VkResult VK_SUCCESS = 0;
    constexpr uint32_t VK_API_VERSION_1_2 = (1u << 22) | (2u << 12);

    constexpr uint32_t VK_STYPE_APPLICATION_INFO                         = 0;
    constexpr uint32_t VK_STYPE_INSTANCE_CREATE_INFO                     = 1;
    constexpr uint32_t VK_STYPE_DEVICE_QUEUE_CREATE_INFO                 = 2;
    constexpr uint32_t VK_STYPE_DEVICE_CREATE_INFO                       = 3;
    constexpr uint32_t VK_STYPE_SUBMIT_INFO                              = 4;
    constexpr uint32_t VK_STYPE_MEMORY_ALLOCATE_INFO                     = 5;
    constexpr uint32_t VK_STYPE_FENCE_CREATE_INFO                        = 8;
    constexpr uint32_t VK_STYPE_SEMAPHORE_CREATE_INFO                    = 9;
    constexpr uint32_t VK_STYPE_BUFFER_CREATE_INFO                       = 12;
    constexpr uint32_t VK_STYPE_COMMAND_POOL_CREATE_INFO                 = 39;
    constexpr uint32_t VK_STYPE_COMMAND_BUFFER_ALLOCATE_INFO             = 40;
    constexpr uint32_t VK_STYPE_COMMAND_BUFFER_BEGIN_INFO                = 42;
    constexpr uint32_t VK_STYPE_PHYSICAL_DEVICE_PROPERTIES_2             = 1000059001;
    constexpr uint32_t VK_STYPE_PHYSICAL_DEVICE_ID_PROPERTIES            = 1000071004;
    constexpr uint32_t VK_STYPE_EXTERNAL_MEMORY_BUFFER_CREATE_INFO       = 1000072000;
    constexpr uint32_t VK_STYPE_EXPORT_MEMORY_ALLOCATE_INFO              = 1000072002;
    constexpr uint32_t VK_STYPE_IMPORT_MEMORY_WIN32_HANDLE_INFO_KHR      = 1000073000;
    constexpr uint32_t VK_STYPE_MEMORY_GET_WIN32_HANDLE_INFO_KHR         = 1000073002;
    constexpr uint32_t VK_STYPE_MEMORY_WIN32_HANDLE_PROPERTIES_KHR       = 1000073003;
    constexpr uint32_t VK_STYPE_EXPORT_SEMAPHORE_CREATE_INFO             = 1000077000;
    constexpr uint32_t VK_STYPE_IMPORT_SEMAPHORE_WIN32_HANDLE_INFO_KHR   = 1000078000;
    constexpr uint32_t VK_STYPE_SEMAPHORE_GET_WIN32_HANDLE_INFO_KHR      = 1000078002;
    constexpr uint32_t VK_STYPE_MEMORY_DEDICATED_ALLOCATE_INFO           = 1000127001;
    constexpr uint32_t VK_STYPE_PHYSICAL_DEVICE_TIMELINE_SEM_FEATURES    = 1000207000;
    constexpr uint32_t VK_STYPE_SEMAPHORE_TYPE_CREATE_INFO               = 1000207002;
    constexpr uint32_t VK_STYPE_TIMELINE_SEMAPHORE_SUBMIT_INFO           = 1000207003;

    constexpr uint32_t VK_EXT_MEM_OPAQUE_WIN32_BIT    = 0x00000002;
    constexpr uint32_t VK_EXT_MEM_D3D12_RESOURCE_BIT  = 0x00000020;
    constexpr uint32_t VK_EXT_SEM_OPAQUE_WIN32_BIT    = 0x00000002;
    constexpr uint32_t VK_EXT_SEM_D3D12_FENCE_BIT     = 0x00000010;
    constexpr uint32_t VK_SEMAPHORE_TYPE_TIMELINE     = 1;
    constexpr uint32_t VK_BUFFER_USAGE_TRANSFER_SRC   = 0x00000001;
    constexpr uint32_t VK_BUFFER_USAGE_TRANSFER_DST   = 0x00000002;
    constexpr uint32_t VK_MEMORY_PROPERTY_DEVICE_LOCAL = 0x00000001;
    constexpr uint32_t VK_QUEUE_GRAPHICS_BIT          = 0x00000001;
    constexpr uint32_t VK_QUEUE_COMPUTE_BIT           = 0x00000002;
    constexpr uint32_t VK_QUEUE_TRANSFER_BIT          = 0x00000004;
    constexpr uint32_t VK_PIPELINE_STAGE_TRANSFER_BIT = 0x00001000;
    constexpr uint32_t VK_CMD_POOL_CREATE_TRANSIENT   = 0x00000001;
    constexpr uint32_t VK_CMD_BUF_USAGE_ONE_TIME      = 0x00000001;

    struct VkApplicationInfo
    {
        uint32_t    sType;
        const void* pNext;
        const char* pApplicationName;
        uint32_t    applicationVersion;
        const char* pEngineName;
        uint32_t    engineVersion;
        uint32_t    apiVersion;
    };

    struct VkInstanceCreateInfo
    {
        uint32_t                 sType;
        const void*              pNext;
        VkFlags                  flags;
        const VkApplicationInfo* pApplicationInfo;
        uint32_t                 enabledLayerCount;
        const char* const*       ppEnabledLayerNames;
        uint32_t                 enabledExtensionCount;
        const char* const*       ppEnabledExtensionNames;
    };

    struct VkPhysicalDeviceIDProperties
    {
        uint32_t sType;
        void*    pNext;
        uint8_t  deviceUUID[16];
        uint8_t  driverUUID[16];
        uint8_t  deviceLUID[8];
        uint32_t deviceNodeMask;
        VkBool32 deviceLUIDValid;
    };

    struct VkPhysicalDeviceProperties2
    {
        uint32_t sType;
        void*    pNext;
        uint8_t  propertiesPad[1024];
    };

    struct VkExtent3D { uint32_t width, height, depth; };
    struct VkQueueFamilyProperties
    {
        VkFlags    queueFlags;
        uint32_t   queueCount;
        uint32_t   timestampValidBits;
        VkExtent3D minImageTransferGranularity;
    };

    struct VkMemoryType { VkFlags propertyFlags; uint32_t heapIndex; };
    struct VkMemoryHeap { uint64_t size; VkFlags flags; };
    struct VkPhysicalDeviceMemoryProperties
    {
        uint32_t     memoryTypeCount;
        VkMemoryType memoryTypes[32];
        uint32_t     memoryHeapCount;
        VkMemoryHeap memoryHeaps[16];
    };

    struct VkDeviceQueueCreateInfo
    {
        uint32_t     sType;
        const void*  pNext;
        VkFlags      flags;
        uint32_t     queueFamilyIndex;
        uint32_t     queueCount;
        const float* pQueuePriorities;
    };

    struct VkPhysicalDeviceTimelineSemaphoreFeatures
    {
        uint32_t sType;
        void*    pNext;
        VkBool32 timelineSemaphore;
    };

    struct VkDeviceCreateInfo
    {
        uint32_t                       sType;
        const void*                    pNext;
        VkFlags                        flags;
        uint32_t                       queueCreateInfoCount;
        const VkDeviceQueueCreateInfo* pQueueCreateInfos;
        uint32_t                       enabledLayerCount;
        const char* const*             ppEnabledLayerNames;
        uint32_t                       enabledExtensionCount;
        const char* const*             ppEnabledExtensionNames;
        const void*                    pEnabledFeatures;
    };

    struct VkExternalMemoryBufferCreateInfo
    {
        uint32_t    sType;
        const void* pNext;
        VkFlags     handleTypes;
    };

    struct VkBufferCreateInfo
    {
        uint32_t        sType;
        const void*     pNext;
        VkFlags         flags;
        uint64_t        size;
        VkFlags         usage;
        uint32_t        sharingMode;
        uint32_t        queueFamilyIndexCount;
        const uint32_t* pQueueFamilyIndices;
    };

    struct VkMemoryRequirements
    {
        uint64_t size;
        uint64_t alignment;
        uint32_t memoryTypeBits;
    };

    struct VkMemoryDedicatedAllocateInfo
    {
        uint32_t    sType;
        const void* pNext;
        uint64_t    image;
        uint64_t    buffer;
    };

    struct VkExportMemoryAllocateInfo
    {
        uint32_t    sType;
        const void* pNext;
        VkFlags     handleTypes;
    };

    struct VkImportMemoryWin32HandleInfoKHR
    {
        uint32_t    sType;
        const void* pNext;
        uint32_t    handleType;
        HANDLE      handle;
        LPCWSTR     name;
    };

    struct VkMemoryAllocateInfo
    {
        uint32_t    sType;
        const void* pNext;
        uint64_t    allocationSize;
        uint32_t    memoryTypeIndex;
    };

    struct VkMemoryGetWin32HandleInfoKHR
    {
        uint32_t    sType;
        const void* pNext;
        uint64_t    memory;
        uint32_t    handleType;
    };

    struct VkMemoryWin32HandlePropertiesKHR
    {
        uint32_t sType;
        void*    pNext;
        uint32_t memoryTypeBits;
    };

    struct VkSemaphoreTypeCreateInfo
    {
        uint32_t    sType;
        const void* pNext;
        uint32_t    semaphoreType;
        uint64_t    initialValue;
    };

    struct VkExportSemaphoreCreateInfo
    {
        uint32_t    sType;
        const void* pNext;
        VkFlags     handleTypes;
    };

    struct VkSemaphoreCreateInfo
    {
        uint32_t    sType;
        const void* pNext;
        VkFlags     flags;
    };

    struct VkSemaphoreGetWin32HandleInfoKHR
    {
        uint32_t    sType;
        const void* pNext;
        uint64_t    semaphore;
        uint32_t    handleType;
    };

    struct VkImportSemaphoreWin32HandleInfoKHR
    {
        uint32_t    sType;
        const void* pNext;
        uint64_t    semaphore;
        VkFlags     flags;
        uint32_t    handleType;
        HANDLE      handle;
        LPCWSTR     name;
    };

    struct VkCommandPoolCreateInfo
    {
        uint32_t    sType;
        const void* pNext;
        VkFlags     flags;
        uint32_t    queueFamilyIndex;
    };

    struct VkCommandBufferAllocateInfo
    {
        uint32_t    sType;
        const void* pNext;
        uint64_t    commandPool;
        uint32_t    level;
        uint32_t    commandBufferCount;
    };

    struct VkCommandBufferBeginInfo
    {
        uint32_t    sType;
        const void* pNext;
        VkFlags     flags;
        const void* pInheritanceInfo;
    };

    struct VkFenceCreateInfo
    {
        uint32_t    sType;
        const void* pNext;
        VkFlags     flags;
    };

    struct VkBufferCopy
    {
        uint64_t srcOffset;
        uint64_t dstOffset;
        uint64_t size;
    };

    struct VkTimelineSemaphoreSubmitInfo
    {
        uint32_t        sType;
        const void*     pNext;
        uint32_t        waitSemaphoreValueCount;
        const uint64_t* pWaitSemaphoreValues;
        uint32_t        signalSemaphoreValueCount;
        const uint64_t* pSignalSemaphoreValues;
    };

    struct VkSubmitInfo
    {
        uint32_t        sType;
        const void*     pNext;
        uint32_t        waitSemaphoreCount;
        const uint64_t* pWaitSemaphores;
        const VkFlags*  pWaitDstStageMask;
        uint32_t        commandBufferCount;
        void* const*    pCommandBuffers;
        uint32_t        signalSemaphoreCount;
        const uint64_t* pSignalSemaphores;
    };

    using PFN_vkGetInstanceProcAddr  = void* (*)(void*, const char*);
    using PFN_vkGetDeviceProcAddr    = void* (*)(void*, const char*);
    using PFN_vkCreateInstance       = VkResult (*)(const VkInstanceCreateInfo*, const void*, void**);
    using PFN_vkDestroyInstance      = void (*)(void*, const void*);
    using PFN_vkEnumeratePhysicalDevices = VkResult (*)(void*, uint32_t*, void**);
    using PFN_vkGetPhysicalDeviceProperties2 = void (*)(void*, VkPhysicalDeviceProperties2*);
    using PFN_vkGetPhysicalDeviceQueueFamilyProperties = void (*)(void*, uint32_t*, VkQueueFamilyProperties*);
    using PFN_vkGetPhysicalDeviceMemoryProperties = void (*)(void*, VkPhysicalDeviceMemoryProperties*);
    using PFN_vkCreateDevice         = VkResult (*)(void*, const VkDeviceCreateInfo*, const void*, void**);
    using PFN_vkDestroyDevice        = void (*)(void*, const void*);
    using PFN_vkGetDeviceQueue       = void (*)(void*, uint32_t, uint32_t, void**);
    using PFN_vkDeviceWaitIdle       = VkResult (*)(void*);
    using PFN_vkCreateBuffer         = VkResult (*)(void*, const VkBufferCreateInfo*, const void*, uint64_t*);
    using PFN_vkDestroyBuffer        = void (*)(void*, uint64_t, const void*);
    using PFN_vkGetBufferMemoryRequirements = void (*)(void*, uint64_t, VkMemoryRequirements*);
    using PFN_vkAllocateMemory       = VkResult (*)(void*, const VkMemoryAllocateInfo*, const void*, uint64_t*);
    using PFN_vkFreeMemory           = void (*)(void*, uint64_t, const void*);
    using PFN_vkBindBufferMemory     = VkResult (*)(void*, uint64_t, uint64_t, uint64_t);
    using PFN_vkGetMemoryWin32HandleKHR = VkResult (*)(void*, const VkMemoryGetWin32HandleInfoKHR*, HANDLE*);
    using PFN_vkGetMemoryWin32HandlePropertiesKHR = VkResult (*)(void*, uint32_t, HANDLE, VkMemoryWin32HandlePropertiesKHR*);
    using PFN_vkCreateSemaphore      = VkResult (*)(void*, const VkSemaphoreCreateInfo*, const void*, uint64_t*);
    using PFN_vkDestroySemaphore     = void (*)(void*, uint64_t, const void*);
    using PFN_vkGetSemaphoreWin32HandleKHR = VkResult (*)(void*, const VkSemaphoreGetWin32HandleInfoKHR*, HANDLE*);
    using PFN_vkImportSemaphoreWin32HandleKHR = VkResult (*)(void*, const VkImportSemaphoreWin32HandleInfoKHR*);
    using PFN_vkCreateCommandPool    = VkResult (*)(void*, const VkCommandPoolCreateInfo*, const void*, uint64_t*);
    using PFN_vkDestroyCommandPool   = void (*)(void*, uint64_t, const void*);
    using PFN_vkResetCommandPool     = VkResult (*)(void*, uint64_t, VkFlags);
    using PFN_vkAllocateCommandBuffers = VkResult (*)(void*, const VkCommandBufferAllocateInfo*, void**);
    using PFN_vkBeginCommandBuffer   = VkResult (*)(void*, const VkCommandBufferBeginInfo*);
    using PFN_vkEndCommandBuffer     = VkResult (*)(void*);
    using PFN_vkCmdCopyBuffer        = void (*)(void*, uint64_t, uint64_t, uint32_t, const VkBufferCopy*);
    using PFN_vkCreateFence          = VkResult (*)(void*, const VkFenceCreateInfo*, const void*, uint64_t*);
    using PFN_vkDestroyFence         = void (*)(void*, uint64_t, const void*);
    using PFN_vkWaitForFences        = VkResult (*)(void*, uint32_t, const uint64_t*, VkBool32, uint64_t);
    using PFN_vkResetFences          = VkResult (*)(void*, uint32_t, const uint64_t*);
    using PFN_vkQueueSubmit          = VkResult (*)(void*, uint32_t, const VkSubmitInfo*, uint64_t);

    struct VkApiTable
    {
        PFN_vkGetInstanceProcAddr  GetInstanceProcAddr = nullptr;
        PFN_vkGetDeviceProcAddr    GetDeviceProcAddr = nullptr;
        PFN_vkCreateInstance       CreateInstance = nullptr;
        PFN_vkDestroyInstance      DestroyInstance = nullptr;
        PFN_vkEnumeratePhysicalDevices EnumeratePhysicalDevices = nullptr;
        PFN_vkGetPhysicalDeviceProperties2 GetPhysicalDeviceProperties2 = nullptr;
        PFN_vkGetPhysicalDeviceQueueFamilyProperties GetPhysicalDeviceQueueFamilyProperties = nullptr;
        PFN_vkGetPhysicalDeviceMemoryProperties GetPhysicalDeviceMemoryProperties = nullptr;
        PFN_vkCreateDevice         CreateDevice = nullptr;
        PFN_vkDestroyDevice        DestroyDevice = nullptr;
        PFN_vkGetDeviceQueue       GetDeviceQueue = nullptr;
        PFN_vkDeviceWaitIdle       DeviceWaitIdle = nullptr;
        PFN_vkCreateBuffer         CreateBuffer = nullptr;
        PFN_vkDestroyBuffer        DestroyBuffer = nullptr;
        PFN_vkGetBufferMemoryRequirements GetBufferMemoryRequirements = nullptr;
        PFN_vkAllocateMemory       AllocateMemory = nullptr;
        PFN_vkFreeMemory           FreeMemory = nullptr;
        PFN_vkBindBufferMemory     BindBufferMemory = nullptr;
        PFN_vkGetMemoryWin32HandleKHR GetMemoryWin32HandleKHR = nullptr;
        PFN_vkGetMemoryWin32HandlePropertiesKHR GetMemoryWin32HandlePropertiesKHR = nullptr;
        PFN_vkCreateSemaphore      CreateSemaphore = nullptr;
        PFN_vkDestroySemaphore     DestroySemaphore = nullptr;
        PFN_vkGetSemaphoreWin32HandleKHR GetSemaphoreWin32HandleKHR = nullptr;
        PFN_vkImportSemaphoreWin32HandleKHR ImportSemaphoreWin32HandleKHR = nullptr;
        PFN_vkCreateCommandPool    CreateCommandPool = nullptr;
        PFN_vkDestroyCommandPool   DestroyCommandPool = nullptr;
        PFN_vkResetCommandPool     ResetCommandPool = nullptr;
        PFN_vkAllocateCommandBuffers AllocateCommandBuffers = nullptr;
        PFN_vkBeginCommandBuffer   BeginCommandBuffer = nullptr;
        PFN_vkEndCommandBuffer     EndCommandBuffer = nullptr;
        PFN_vkCmdCopyBuffer        CmdCopyBuffer = nullptr;
        PFN_vkCreateFence          CreateFence = nullptr;
        PFN_vkDestroyFence         DestroyFence = nullptr;
        PFN_vkWaitForFences        WaitForFences = nullptr;
        PFN_vkResetFences          ResetFences = nullptr;
        PFN_vkQueueSubmit          QueueSubmit = nullptr;
    };

    static VkApiTable g_vk{};

    static std::string WideToUtf8Local(const std::wstring& ws)
    {
        if (ws.empty()) return {};
        int n = WideCharToMultiByte(CP_UTF8, 0, ws.c_str(), -1, nullptr, 0, nullptr, nullptr);
        if (n <= 1) return {};
        std::string s(n - 1, '\0');
        WideCharToMultiByte(CP_UTF8, 0, ws.c_str(), -1, s.data(), n, nullptr, nullptr);
        return s;
    }

    static bool FileExistsW(const std::wstring& path)
    {
        DWORD a = GetFileAttributesW(path.c_str());
        return (a != INVALID_FILE_ATTRIBUTES) && ((a & FILE_ATTRIBUTE_DIRECTORY) == 0);
    }

    static std::string ExtractJsonField(const std::string& json, const char* key)
    {
        std::string pat = std::string("\"") + key + "\":\"";
        size_t pos = json.find(pat);
        if (pos == std::string::npos) return {};
        pos += pat.size();
        size_t end = json.find('"', pos);
        if (end == std::string::npos) return {};
        return json.substr(pos, end - pos);
    }

    static int FindMemoryType(const VkPhysicalDeviceMemoryProperties& props, uint32_t typeBits, VkFlags reqFlags)
    {
        for (uint32_t i = 0; i < props.memoryTypeCount; ++i)
        {
            if ((typeBits & (1u << i)) && ((props.memoryTypes[i].propertyFlags & reqFlags) == reqFlags))
                return static_cast<int>(i);
        }
        return -1;
    }
}

FlyHighBridge::~FlyHighBridge()
{
    ShutdownAll();
}

std::wstring FlyHighBridge::GetRuntimeDirWide()
{
    wchar_t buf[MAX_PATH]{};
    DWORD n = GetEnvironmentVariableW(L"LOCALAPPDATA", buf, MAX_PATH);
    if (n == 0 || n >= MAX_PATH) return L"";
    return std::wstring(buf) + L"\\DeskLite\\flyhigh";
}

std::string FlyHighBridge::GetRuntimeDirUtf8()
{
    return WideToUtf8Local(GetRuntimeDirWide());
}

bool FlyHighBridge::IsRuntimePresent()
{
    std::wstring dir = GetRuntimeDirWide();
    if (dir.empty()) return false;
    return FileExistsW(dir + L"\\flyhigh.dll") &&
           FileExistsW(dir + L"\\models\\flyhighfg.bin") &&
           FileExistsW(dir + L"\\models\\flyhighfg.json") &&
           FileExistsW(dir + L"\\models\\graph.json");
}

bool FlyHighBridge::LoadDll(std::string& outError)
{
    if (m_dll && g_fh.engine_create) return true;
    if (!IsRuntimePresent())
    {
        outError = "FlyHigh runtime not installed in %LOCALAPPDATA%\\DeskLite\\flyhigh";
        return false;
    }

    std::wstring dllPath = GetRuntimeDirWide() + L"\\flyhigh.dll";
    m_dll = LoadLibraryExW(dllPath.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
    if (!m_dll)
    {
        outError = "LoadLibraryExW(flyhigh.dll) failed";
        return false;
    }

    auto sym = [&](const char* name) -> FARPROC { return GetProcAddress(m_dll, name); };
    g_fh.last_error              = reinterpret_cast<PFN_fh_last_error>(sym("fh_last_error"));
    g_fh.engine_options_default  = reinterpret_cast<PFN_fh_engine_options_default>(sym("fh_engine_options_default"));
    g_fh.engine_create           = reinterpret_cast<PFN_fh_engine_create>(sym("fh_engine_create"));
    g_fh.engine_destroy          = reinterpret_cast<PFN_fh_engine_destroy>(sym("fh_engine_destroy"));
    g_fh.engine_info             = reinterpret_cast<PFN_fh_engine_info>(sym("fh_engine_info"));
    g_fh.engine_vulkan_interop   = reinterpret_cast<PFN_fh_engine_vulkan_interop>(sym("fh_engine_vulkan_interop"));
    g_fh.vk_row_pitch            = reinterpret_cast<PFN_fh_vk_row_pitch>(sym("fh_vk_row_pitch"));
    g_fh.vk_buffer_import        = reinterpret_cast<PFN_fh_vk_buffer_import>(sym("fh_vk_buffer_import"));
    g_fh.vk_buffer_destroy       = reinterpret_cast<PFN_fh_vk_buffer_destroy>(sym("fh_vk_buffer_destroy"));
    g_fh.vk_semaphore_import     = reinterpret_cast<PFN_fh_vk_semaphore_import>(sym("fh_vk_semaphore_import"));
    g_fh.vk_semaphore_destroy    = reinterpret_cast<PFN_fh_vk_semaphore_destroy>(sym("fh_vk_semaphore_destroy"));
    g_fh.model_load              = reinterpret_cast<PFN_fh_model_load>(sym("fh_model_load"));
    g_fh.model_destroy           = reinterpret_cast<PFN_fh_model_destroy>(sym("fh_model_destroy"));
    g_fh.session_options_default = reinterpret_cast<PFN_fh_session_options_default>(sym("fh_session_options_default"));
    g_fh.session_create          = reinterpret_cast<PFN_fh_session_create>(sym("fh_session_create"));
    g_fh.session_destroy         = reinterpret_cast<PFN_fh_session_destroy>(sym("fh_session_destroy"));
    g_fh.session_add_output      = reinterpret_cast<PFN_fh_session_add_output>(sym("fh_session_add_output"));
    g_fh.session_import_d3d11    = reinterpret_cast<PFN_fh_session_import_d3d11>(sym("fh_session_import_d3d11"));
    g_fh.session_write_mask      = reinterpret_cast<PFN_fh_session_write_mask>(sym("fh_session_write_mask"));
    g_fh.session_pair            = reinterpret_cast<PFN_fh_session_pair>(sym("fh_session_pair"));
    g_fh.session_mid             = reinterpret_cast<PFN_fh_session_mid>(sym("fh_session_mid"));
    g_fh.session_read_rgba       = reinterpret_cast<PFN_fh_session_read_rgba>(sym("fh_session_read_rgba"));
    g_fh.session_copy_out        = reinterpret_cast<PFN_fh_session_copy_out>(sym("fh_session_copy_out"));
    g_fh.session_warm_up         = reinterpret_cast<PFN_fh_session_warm_up>(sym("fh_session_warm_up"));

    if (!g_fh.engine_options_default || !g_fh.engine_create || !g_fh.model_load ||
        !g_fh.session_options_default || !g_fh.session_create || !g_fh.session_import_d3d11 ||
        !g_fh.session_pair || !g_fh.session_mid || !g_fh.session_read_rgba)
    {
        outError = "flyhigh.dll missing required C API exports";
        return false;
    }
    return true;
}

std::string FlyHighBridge::LastErrorText() const
{
    if (!g_fh.last_error) return {};
    const char* s = g_fh.last_error();
    return s ? std::string(s) : std::string();
}

bool FlyHighBridge::InitVulkanDevice(const uint8_t targetUuid[16], std::string& outError)
{
    if (m_vkDevice && m_vkQueue) return true;

    if (!m_vkDll)
        m_vkDll = LoadLibraryW(L"vulkan-1.dll");
    if (!m_vkDll)
    {
        outError = "vulkan-1.dll not available";
        return false;
    }

    g_vk.GetInstanceProcAddr = reinterpret_cast<PFN_vkGetInstanceProcAddr>(GetProcAddress(m_vkDll, "vkGetInstanceProcAddr"));
    if (!g_vk.GetInstanceProcAddr)
    {
        outError = "vkGetInstanceProcAddr missing";
        return false;
    }

    auto loadInst = [&](void* inst, const char* n) -> void* { return g_vk.GetInstanceProcAddr(inst, n); };
    g_vk.CreateInstance = reinterpret_cast<PFN_vkCreateInstance>(loadInst(nullptr, "vkCreateInstance"));
    if (!g_vk.CreateInstance)
    {
        outError = "vkCreateInstance missing";
        return false;
    }

    VkApplicationInfo app{};
    app.sType = VK_STYPE_APPLICATION_INFO;
    app.pApplicationName = "DeskLiteFlyHighInterop";
    app.apiVersion = VK_API_VERSION_1_2;

    VkInstanceCreateInfo ici{};
    ici.sType = VK_STYPE_INSTANCE_CREATE_INFO;
    ici.pApplicationInfo = &app;

    if (g_vk.CreateInstance(&ici, nullptr, &m_vkInstance) != VK_SUCCESS || !m_vkInstance)
    {
        outError = "vkCreateInstance(1.2) failed";
        return false;
    }

    g_vk.DestroyInstance = reinterpret_cast<PFN_vkDestroyInstance>(loadInst(m_vkInstance, "vkDestroyInstance"));
    g_vk.EnumeratePhysicalDevices = reinterpret_cast<PFN_vkEnumeratePhysicalDevices>(loadInst(m_vkInstance, "vkEnumeratePhysicalDevices"));
    g_vk.GetPhysicalDeviceProperties2 = reinterpret_cast<PFN_vkGetPhysicalDeviceProperties2>(loadInst(m_vkInstance, "vkGetPhysicalDeviceProperties2"));
    g_vk.GetPhysicalDeviceQueueFamilyProperties = reinterpret_cast<PFN_vkGetPhysicalDeviceQueueFamilyProperties>(loadInst(m_vkInstance, "vkGetPhysicalDeviceQueueFamilyProperties"));
    g_vk.GetPhysicalDeviceMemoryProperties = reinterpret_cast<PFN_vkGetPhysicalDeviceMemoryProperties>(loadInst(m_vkInstance, "vkGetPhysicalDeviceMemoryProperties"));
    g_vk.CreateDevice = reinterpret_cast<PFN_vkCreateDevice>(loadInst(m_vkInstance, "vkCreateDevice"));
    g_vk.GetDeviceProcAddr = reinterpret_cast<PFN_vkGetDeviceProcAddr>(loadInst(m_vkInstance, "vkGetDeviceProcAddr"));

    uint32_t devCount = 0;
    if (!g_vk.EnumeratePhysicalDevices || g_vk.EnumeratePhysicalDevices(m_vkInstance, &devCount, nullptr) != VK_SUCCESS || devCount == 0)
    {
        outError = "No Vulkan physical devices";
        ShutdownVulkanDevice();
        return false;
    }

    std::vector<void*> physDevs(devCount, nullptr);
    g_vk.EnumeratePhysicalDevices(m_vkInstance, &devCount, physDevs.data());

    m_vkPhysDev = nullptr;
    for (void* pd : physDevs)
    {
        VkPhysicalDeviceIDProperties idProps{};
        idProps.sType = VK_STYPE_PHYSICAL_DEVICE_ID_PROPERTIES;
        VkPhysicalDeviceProperties2 props2{};
        props2.sType = VK_STYPE_PHYSICAL_DEVICE_PROPERTIES_2;
        props2.pNext = &idProps;
        g_vk.GetPhysicalDeviceProperties2(pd, &props2);
        if (memcmp(idProps.deviceUUID, targetUuid, 16) == 0)
        {
            m_vkPhysDev = pd;
            break;
        }
    }
    if (!m_vkPhysDev)
    {
        outError = "Matching Vulkan GPU UUID not found";
        ShutdownVulkanDevice();
        return false;
    }

    uint32_t qfCount = 0;
    g_vk.GetPhysicalDeviceQueueFamilyProperties(m_vkPhysDev, &qfCount, nullptr);
    std::vector<VkQueueFamilyProperties> qfs(qfCount);
    g_vk.GetPhysicalDeviceQueueFamilyProperties(m_vkPhysDev, &qfCount, qfs.data());

    int chosenQf = -1;
    for (uint32_t i = 0; i < qfCount; ++i)
    {
        // Prefer pure transfer or compute queue so we don't contend with game's graphics queue
        if ((qfs[i].queueFlags & VK_QUEUE_TRANSFER_BIT) && !(qfs[i].queueFlags & VK_QUEUE_GRAPHICS_BIT))
        {
            chosenQf = static_cast<int>(i);
            break;
        }
    }
    if (chosenQf < 0)
    {
        for (uint32_t i = 0; i < qfCount; ++i)
        {
            if (qfs[i].queueFlags & (VK_QUEUE_TRANSFER_BIT | VK_QUEUE_GRAPHICS_BIT | VK_QUEUE_COMPUTE_BIT))
            {
                chosenQf = static_cast<int>(i);
                break;
            }
        }
    }
    if (chosenQf < 0)
    {
        outError = "No transfer-capable Vulkan queue family";
        ShutdownVulkanDevice();
        return false;
    }
    m_vkQueueFamily = static_cast<uint32_t>(chosenQf);

    float prio = 1.0f;
    VkDeviceQueueCreateInfo qci{};
    qci.sType = VK_STYPE_DEVICE_QUEUE_CREATE_INFO;
    qci.queueFamilyIndex = m_vkQueueFamily;
    qci.queueCount = 1;
    qci.pQueuePriorities = &prio;

    VkPhysicalDeviceTimelineSemaphoreFeatures tsFeat{};
    tsFeat.sType = VK_STYPE_PHYSICAL_DEVICE_TIMELINE_SEM_FEATURES;
    tsFeat.timelineSemaphore = 1;

    const char* exts[] = {
        "VK_KHR_external_memory_win32",
        "VK_KHR_external_semaphore_win32"
    };

    VkDeviceCreateInfo dci{};
    dci.sType = VK_STYPE_DEVICE_CREATE_INFO;
    dci.pNext = &tsFeat;
    dci.queueCreateInfoCount = 1;
    dci.pQueueCreateInfos = &qci;
    dci.enabledExtensionCount = 2;
    dci.ppEnabledExtensionNames = exts;

    if (g_vk.CreateDevice(m_vkPhysDev, &dci, nullptr, &m_vkDevice) != VK_SUCCESS || !m_vkDevice)
    {
        outError = "vkCreateDevice(external_memory_win32 + timeline_semaphore) failed";
        ShutdownVulkanDevice();
        return false;
    }

    auto loadDev = [&](const char* n) -> void* { return g_vk.GetDeviceProcAddr(m_vkDevice, n); };
    g_vk.DestroyDevice                   = reinterpret_cast<PFN_vkDestroyDevice>(loadDev("vkDestroyDevice"));
    g_vk.GetDeviceQueue                  = reinterpret_cast<PFN_vkGetDeviceQueue>(loadDev("vkGetDeviceQueue"));
    g_vk.DeviceWaitIdle                  = reinterpret_cast<PFN_vkDeviceWaitIdle>(loadDev("vkDeviceWaitIdle"));
    g_vk.CreateBuffer                    = reinterpret_cast<PFN_vkCreateBuffer>(loadDev("vkCreateBuffer"));
    g_vk.DestroyBuffer                   = reinterpret_cast<PFN_vkDestroyBuffer>(loadDev("vkDestroyBuffer"));
    g_vk.GetBufferMemoryRequirements     = reinterpret_cast<PFN_vkGetBufferMemoryRequirements>(loadDev("vkGetBufferMemoryRequirements"));
    g_vk.AllocateMemory                  = reinterpret_cast<PFN_vkAllocateMemory>(loadDev("vkAllocateMemory"));
    g_vk.FreeMemory                      = reinterpret_cast<PFN_vkFreeMemory>(loadDev("vkFreeMemory"));
    g_vk.BindBufferMemory                = reinterpret_cast<PFN_vkBindBufferMemory>(loadDev("vkBindBufferMemory"));
    g_vk.GetMemoryWin32HandleKHR         = reinterpret_cast<PFN_vkGetMemoryWin32HandleKHR>(loadDev("vkGetMemoryWin32HandleKHR"));
    g_vk.GetMemoryWin32HandlePropertiesKHR = reinterpret_cast<PFN_vkGetMemoryWin32HandlePropertiesKHR>(loadDev("vkGetMemoryWin32HandlePropertiesKHR"));
    g_vk.CreateSemaphore                 = reinterpret_cast<PFN_vkCreateSemaphore>(loadDev("vkCreateSemaphore"));
    g_vk.DestroySemaphore                = reinterpret_cast<PFN_vkDestroySemaphore>(loadDev("vkDestroySemaphore"));
    g_vk.GetSemaphoreWin32HandleKHR      = reinterpret_cast<PFN_vkGetSemaphoreWin32HandleKHR>(loadDev("vkGetSemaphoreWin32HandleKHR"));
    g_vk.ImportSemaphoreWin32HandleKHR   = reinterpret_cast<PFN_vkImportSemaphoreWin32HandleKHR>(loadDev("vkImportSemaphoreWin32HandleKHR"));
    g_vk.CreateCommandPool               = reinterpret_cast<PFN_vkCreateCommandPool>(loadDev("vkCreateCommandPool"));
    g_vk.DestroyCommandPool              = reinterpret_cast<PFN_vkDestroyCommandPool>(loadDev("vkDestroyCommandPool"));
    g_vk.ResetCommandPool                = reinterpret_cast<PFN_vkResetCommandPool>(loadDev("vkResetCommandPool"));
    g_vk.AllocateCommandBuffers          = reinterpret_cast<PFN_vkAllocateCommandBuffers>(loadDev("vkAllocateCommandBuffers"));
    g_vk.BeginCommandBuffer              = reinterpret_cast<PFN_vkBeginCommandBuffer>(loadDev("vkBeginCommandBuffer"));
    g_vk.EndCommandBuffer                = reinterpret_cast<PFN_vkEndCommandBuffer>(loadDev("vkEndCommandBuffer"));
    g_vk.CmdCopyBuffer                   = reinterpret_cast<PFN_vkCmdCopyBuffer>(loadDev("vkCmdCopyBuffer"));
    g_vk.CreateFence                     = reinterpret_cast<PFN_vkCreateFence>(loadDev("vkCreateFence"));
    g_vk.DestroyFence                    = reinterpret_cast<PFN_vkDestroyFence>(loadDev("vkDestroyFence"));
    g_vk.WaitForFences                   = reinterpret_cast<PFN_vkWaitForFences>(loadDev("vkWaitForFences"));
    g_vk.ResetFences                     = reinterpret_cast<PFN_vkResetFences>(loadDev("vkResetFences"));
    g_vk.QueueSubmit                     = reinterpret_cast<PFN_vkQueueSubmit>(loadDev("vkQueueSubmit"));

    if (!g_vk.GetDeviceQueue || !g_vk.CreateBuffer || !g_vk.GetMemoryWin32HandleKHR ||
        !g_vk.GetMemoryWin32HandlePropertiesKHR || !g_vk.GetSemaphoreWin32HandleKHR ||
        !g_vk.ImportSemaphoreWin32HandleKHR || !g_vk.QueueSubmit)
    {
        outError = "Vulkan device missing external Win32 entrypoints";
        ShutdownVulkanDevice();
        return false;
    }

    g_vk.GetDeviceQueue(m_vkDevice, m_vkQueueFamily, 0, &m_vkQueue);
    return m_vkQueue != nullptr;
}

bool FlyHighBridge::InitGpuInterop(ID3D12Device* d3d12Device, uint32_t width, uint32_t height, std::string& outError)
{
    DestroyGpuInterop();
    if (!d3d12Device || !m_engine || !g_fh.engine_vulkan_interop || !g_fh.vk_row_pitch ||
        !g_fh.vk_buffer_import || !g_fh.vk_semaphore_import || !g_fh.session_copy_out)
    {
        outError = "FlyHigh Vulkan interop API unavailable";
        return false;
    }

    uint8_t uuid[16]{};
    if (g_fh.engine_vulkan_interop(m_engine, uuid) != 1)
    {
        outError = "FlyHigh engine does not expose Vulkan interop";
        return false;
    }

    uint32_t pitch = g_fh.vk_row_pitch(width);
    if (pitch < width * 4u || (pitch % 256u) != 0)
    {
        outError = "FlyHigh row pitch not 256B aligned";
        return false;
    }

    if (!InitVulkanDevice(uuid, outError))
        return false;

    m_rowPitch = pitch;
    m_bufBytes = static_cast<uint64_t>(pitch) * static_cast<uint64_t>(height);
    m_timelineVal = 0;

    VkPhysicalDeviceMemoryProperties memProps{};
    g_vk.GetPhysicalDeviceMemoryProperties(m_vkPhysDev, &memProps);

    // 1. Create exportable timeline VkSemaphore -> import into FlyHigh
    {
        VkSemaphoreTypeCreateInfo stci{};
        stci.sType = VK_STYPE_SEMAPHORE_TYPE_CREATE_INFO;
        stci.semaphoreType = VK_SEMAPHORE_TYPE_TIMELINE;
        stci.initialValue = 0;

        VkExportSemaphoreCreateInfo esci{};
        esci.sType = VK_STYPE_EXPORT_SEMAPHORE_CREATE_INFO;
        esci.pNext = &stci;
        esci.handleTypes = VK_EXT_SEM_OPAQUE_WIN32_BIT;

        VkSemaphoreCreateInfo sci{};
        sci.sType = VK_STYPE_SEMAPHORE_CREATE_INFO;
        sci.pNext = &esci;

        if (g_vk.CreateSemaphore(m_vkDevice, &sci, nullptr, &m_vkFhSem) != VK_SUCCESS)
        {
            outError = "vkCreateSemaphore(fhSem) failed";
            DestroyGpuInterop();
            return false;
        }

        VkSemaphoreGetWin32HandleInfoKHR ghi{};
        ghi.sType = VK_STYPE_SEMAPHORE_GET_WIN32_HANDLE_INFO_KHR;
        ghi.semaphore = m_vkFhSem;
        ghi.handleType = VK_EXT_SEM_OPAQUE_WIN32_BIT;
        if (g_vk.GetSemaphoreWin32HandleKHR(m_vkDevice, &ghi, &m_vkFhSemHandle) != VK_SUCCESS || !m_vkFhSemHandle)
        {
            outError = "vkGetSemaphoreWin32HandleKHR failed";
            DestroyGpuInterop();
            return false;
        }

        m_fhVkSem = g_fh.vk_semaphore_import(m_engine, reinterpret_cast<intptr_t>(m_vkFhSemHandle), 1);
        if (!m_fhVkSem)
        {
            outError = "fh_vk_semaphore_import failed: " + LastErrorText();
            DestroyGpuInterop();
            return false;
        }
    }

    // 2. Create D3D12 shared fence -> import into Vulkan as timeline semaphore (D3D12_FENCE_BIT)
    {
        if (FAILED(d3d12Device->CreateFence(0, D3D12_FENCE_FLAG_SHARED, IID_PPV_ARGS(&m_d3d12Fence))) ||
            FAILED(d3d12Device->CreateSharedHandle(m_d3d12Fence.Get(), nullptr, GENERIC_ALL, nullptr, &m_d3d12FenceHandle)))
        {
            outError = "D3D12 CreateFence(SHARED) failed";
            DestroyGpuInterop();
            return false;
        }

        VkSemaphoreTypeCreateInfo stci{};
        stci.sType = VK_STYPE_SEMAPHORE_TYPE_CREATE_INFO;
        stci.semaphoreType = VK_SEMAPHORE_TYPE_TIMELINE;
        stci.initialValue = 0;

        VkSemaphoreCreateInfo sci{};
        sci.sType = VK_STYPE_SEMAPHORE_CREATE_INFO;
        sci.pNext = &stci;

        if (g_vk.CreateSemaphore(m_vkDevice, &sci, nullptr, &m_vkD3d12Sem) != VK_SUCCESS)
        {
            outError = "vkCreateSemaphore(d3d12Sem) failed";
            DestroyGpuInterop();
            return false;
        }

        VkImportSemaphoreWin32HandleInfoKHR imp{};
        imp.sType = VK_STYPE_IMPORT_SEMAPHORE_WIN32_HANDLE_INFO_KHR;
        imp.semaphore = m_vkD3d12Sem;
        imp.handleType = VK_EXT_SEM_D3D12_FENCE_BIT;
        imp.handle = m_d3d12FenceHandle;
        if (g_vk.ImportSemaphoreWin32HandleKHR(m_vkDevice, &imp) != VK_SUCCESS)
        {
            outError = "vkImportSemaphoreWin32HandleKHR(D3D12_FENCE) failed";
            DestroyGpuInterop();
            return false;
        }
    }

    // 3. Create 2 ping-pong GPU-to-GPU buffer pairs + command pools/fences
    for (int i = 0; i < 2; ++i)
    {
        // 3a. Source Vulkan buffer (OPAQUE_WIN32) exported to FlyHigh
        VkExternalMemoryBufferCreateInfo embSrc{};
        embSrc.sType = VK_STYPE_EXTERNAL_MEMORY_BUFFER_CREATE_INFO;
        embSrc.handleTypes = VK_EXT_MEM_OPAQUE_WIN32_BIT;

        VkBufferCreateInfo bciSrc{};
        bciSrc.sType = VK_STYPE_BUFFER_CREATE_INFO;
        bciSrc.pNext = &embSrc;
        bciSrc.size = m_bufBytes;
        bciSrc.usage = VK_BUFFER_USAGE_TRANSFER_SRC | VK_BUFFER_USAGE_TRANSFER_DST;
        bciSrc.sharingMode = 0; // EXCLUSIVE

        if (g_vk.CreateBuffer(m_vkDevice, &bciSrc, nullptr, &m_vkSrcBuf[i]) != VK_SUCCESS)
        {
            outError = "vkCreateBuffer(src) failed";
            DestroyGpuInterop();
            return false;
        }

        VkMemoryRequirements reqSrc{};
        g_vk.GetBufferMemoryRequirements(m_vkDevice, m_vkSrcBuf[i], &reqSrc);
        int mtSrc = FindMemoryType(memProps, reqSrc.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL);
        if (mtSrc < 0) mtSrc = FindMemoryType(memProps, reqSrc.memoryTypeBits, 0);
        if (mtSrc < 0)
        {
            outError = "No suitable Vulkan memory type for src buffer";
            DestroyGpuInterop();
            return false;
        }

        VkMemoryDedicatedAllocateInfo dedSrc{};
        dedSrc.sType = VK_STYPE_MEMORY_DEDICATED_ALLOCATE_INFO;
        dedSrc.buffer = m_vkSrcBuf[i];

        VkExportMemoryAllocateInfo expSrc{};
        expSrc.sType = VK_STYPE_EXPORT_MEMORY_ALLOCATE_INFO;
        expSrc.pNext = &dedSrc;
        expSrc.handleTypes = VK_EXT_MEM_OPAQUE_WIN32_BIT;

        VkMemoryAllocateInfo maiSrc{};
        maiSrc.sType = VK_STYPE_MEMORY_ALLOCATE_INFO;
        maiSrc.pNext = &expSrc;
        maiSrc.allocationSize = reqSrc.size;
        maiSrc.memoryTypeIndex = static_cast<uint32_t>(mtSrc);

        if (g_vk.AllocateMemory(m_vkDevice, &maiSrc, nullptr, &m_vkSrcMem[i]) != VK_SUCCESS ||
            g_vk.BindBufferMemory(m_vkDevice, m_vkSrcBuf[i], m_vkSrcMem[i], 0) != VK_SUCCESS)
        {
            outError = "vkAllocateMemory/Bind(src) failed";
            DestroyGpuInterop();
            return false;
        }

        VkMemoryGetWin32HandleInfoKHR mghi{};
        mghi.sType = VK_STYPE_MEMORY_GET_WIN32_HANDLE_INFO_KHR;
        mghi.memory = m_vkSrcMem[i];
        mghi.handleType = VK_EXT_MEM_OPAQUE_WIN32_BIT;
        if (g_vk.GetMemoryWin32HandleKHR(m_vkDevice, &mghi, &m_vkSrcHandle[i]) != VK_SUCCESS || !m_vkSrcHandle[i])
        {
            outError = "vkGetMemoryWin32HandleKHR(src) failed";
            DestroyGpuInterop();
            return false;
        }

        FhVkMemory fhMem{};
        fhMem.handle = reinterpret_cast<intptr_t>(m_vkSrcHandle[i]);
        fhMem.allocation_size = reqSrc.size;
        fhMem.memory_type_index = static_cast<uint32_t>(mtSrc);
        m_fhVkBuf[i] = g_fh.vk_buffer_import(m_engine, &fhMem, m_bufBytes);
        if (!m_fhVkBuf[i])
        {
            outError = "fh_vk_buffer_import failed: " + LastErrorText();
            DestroyGpuInterop();
            return false;
        }

        // 3b. Dest D3D12 DEFAULT-heap SHARED buffer -> imported into Vulkan (D3D12_RESOURCE_BIT)
        D3D12_HEAP_PROPERTIES hp{};
        hp.Type = D3D12_HEAP_TYPE_DEFAULT;
        D3D12_RESOURCE_DESC rd{};
        rd.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
        rd.Width = m_bufBytes;
        rd.Height = 1;
        rd.DepthOrArraySize = 1;
        rd.MipLevels = 1;
        rd.Format = DXGI_FORMAT_UNKNOWN;
        rd.SampleDesc.Count = 1;
        rd.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
        rd.Flags = D3D12_RESOURCE_FLAG_NONE;

        if (FAILED(d3d12Device->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_SHARED, &rd, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&m_d3d12OutBuf[i]))) ||
            FAILED(d3d12Device->CreateSharedHandle(m_d3d12OutBuf[i].Get(), nullptr, GENERIC_ALL, nullptr, &m_d3d12BufHandle[i])))
        {
            outError = "D3D12 CreateCommittedResource(SHARED buffer) failed";
            DestroyGpuInterop();
            return false;
        }

        VkExternalMemoryBufferCreateInfo embDst{};
        embDst.sType = VK_STYPE_EXTERNAL_MEMORY_BUFFER_CREATE_INFO;
        embDst.handleTypes = VK_EXT_MEM_D3D12_RESOURCE_BIT;

        VkBufferCreateInfo bciDst{};
        bciDst.sType = VK_STYPE_BUFFER_CREATE_INFO;
        bciDst.pNext = &embDst;
        bciDst.size = m_bufBytes;
        bciDst.usage = VK_BUFFER_USAGE_TRANSFER_DST;
        bciDst.sharingMode = 0;

        if (g_vk.CreateBuffer(m_vkDevice, &bciDst, nullptr, &m_vkDstBuf[i]) != VK_SUCCESS)
        {
            outError = "vkCreateBuffer(dst D3D12) failed";
            DestroyGpuInterop();
            return false;
        }

        VkMemoryWin32HandlePropertiesKHR hProps{};
        hProps.sType = VK_STYPE_MEMORY_WIN32_HANDLE_PROPERTIES_KHR;
        if (g_vk.GetMemoryWin32HandlePropertiesKHR(m_vkDevice, VK_EXT_MEM_D3D12_RESOURCE_BIT, m_d3d12BufHandle[i], &hProps) != VK_SUCCESS)
        {
            outError = "vkGetMemoryWin32HandlePropertiesKHR(D3D12_RESOURCE) failed";
            DestroyGpuInterop();
            return false;
        }

        VkMemoryRequirements reqDst{};
        g_vk.GetBufferMemoryRequirements(m_vkDevice, m_vkDstBuf[i], &reqDst);
        int mtDst = FindMemoryType(memProps, reqDst.memoryTypeBits & hProps.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL);
        if (mtDst < 0) mtDst = FindMemoryType(memProps, reqDst.memoryTypeBits & hProps.memoryTypeBits, 0);
        if (mtDst < 0)
        {
            outError = "No compatible Vulkan memory type for D3D12 shared buffer";
            DestroyGpuInterop();
            return false;
        }

        VkMemoryDedicatedAllocateInfo dedDst{};
        dedDst.sType = VK_STYPE_MEMORY_DEDICATED_ALLOCATE_INFO;
        dedDst.buffer = m_vkDstBuf[i];

        VkImportMemoryWin32HandleInfoKHR impDst{};
        impDst.sType = VK_STYPE_IMPORT_MEMORY_WIN32_HANDLE_INFO_KHR;
        impDst.pNext = &dedDst;
        impDst.handleType = VK_EXT_MEM_D3D12_RESOURCE_BIT;
        impDst.handle = m_d3d12BufHandle[i];

        VkMemoryAllocateInfo maiDst{};
        maiDst.sType = VK_STYPE_MEMORY_ALLOCATE_INFO;
        maiDst.pNext = &impDst;
        maiDst.allocationSize = reqDst.size;
        maiDst.memoryTypeIndex = static_cast<uint32_t>(mtDst);

        if (g_vk.AllocateMemory(m_vkDevice, &maiDst, nullptr, &m_vkDstMem[i]) != VK_SUCCESS ||
            g_vk.BindBufferMemory(m_vkDevice, m_vkDstBuf[i], m_vkDstMem[i], 0) != VK_SUCCESS)
        {
            outError = "vkAllocateMemory/Bind(dst D3D12) failed";
            DestroyGpuInterop();
            return false;
        }

        // 3c. Command pool, buffer & fence
        VkCommandPoolCreateInfo cpci{};
        cpci.sType = VK_STYPE_COMMAND_POOL_CREATE_INFO;
        cpci.flags = VK_CMD_POOL_CREATE_TRANSIENT;
        cpci.queueFamilyIndex = m_vkQueueFamily;
        if (g_vk.CreateCommandPool(m_vkDevice, &cpci, nullptr, &m_vkCmdPool[i]) != VK_SUCCESS)
        {
            outError = "vkCreateCommandPool failed";
            DestroyGpuInterop();
            return false;
        }

        VkCommandBufferAllocateInfo cbai{};
        cbai.sType = VK_STYPE_COMMAND_BUFFER_ALLOCATE_INFO;
        cbai.commandPool = m_vkCmdPool[i];
        cbai.level = 0;
        cbai.commandBufferCount = 1;
        if (g_vk.AllocateCommandBuffers(m_vkDevice, &cbai, &m_vkCmdBuf[i]) != VK_SUCCESS)
        {
            outError = "vkAllocateCommandBuffers failed";
            DestroyGpuInterop();
            return false;
        }

        VkFenceCreateInfo fci{};
        fci.sType = VK_STYPE_FENCE_CREATE_INFO;
        if (g_vk.CreateFence(m_vkDevice, &fci, nullptr, &m_vkCmdFence[i]) != VK_SUCCESS)
        {
            outError = "vkCreateFence failed";
            DestroyGpuInterop();
            return false;
        }
        m_vkFenceSubmitted[i] = false;
    }

    m_gpuInteropReady = true;
    return true;
}

void FlyHighBridge::DestroyGpuInterop()
{
    m_gpuInteropReady = false;
    if (m_vkDevice && g_vk.DeviceWaitIdle)
        g_vk.DeviceWaitIdle(m_vkDevice);

    if (m_fhVkSem && g_fh.vk_semaphore_destroy) { g_fh.vk_semaphore_destroy(m_fhVkSem); m_fhVkSem = nullptr; }
    for (int i = 0; i < 2; ++i)
    {
        if (m_fhVkBuf[i] && g_fh.vk_buffer_destroy) { g_fh.vk_buffer_destroy(m_fhVkBuf[i]); m_fhVkBuf[i] = nullptr; }
        if (m_vkDevice)
        {
            if (m_vkCmdFence[i] && g_vk.DestroyFence)       { g_vk.DestroyFence(m_vkDevice, m_vkCmdFence[i], nullptr); m_vkCmdFence[i] = 0; }
            if (m_vkCmdPool[i]  && g_vk.DestroyCommandPool) { g_vk.DestroyCommandPool(m_vkDevice, m_vkCmdPool[i], nullptr); m_vkCmdPool[i] = 0; }
            m_vkCmdBuf[i] = nullptr;
            m_vkFenceSubmitted[i] = false;
            if (m_vkDstBuf[i] && g_vk.DestroyBuffer) { g_vk.DestroyBuffer(m_vkDevice, m_vkDstBuf[i], nullptr); m_vkDstBuf[i] = 0; }
            if (m_vkDstMem[i] && g_vk.FreeMemory)    { g_vk.FreeMemory(m_vkDevice, m_vkDstMem[i], nullptr); m_vkDstMem[i] = 0; }
            if (m_vkSrcBuf[i] && g_vk.DestroyBuffer) { g_vk.DestroyBuffer(m_vkDevice, m_vkSrcBuf[i], nullptr); m_vkSrcBuf[i] = 0; }
            if (m_vkSrcMem[i] && g_vk.FreeMemory)    { g_vk.FreeMemory(m_vkDevice, m_vkSrcMem[i], nullptr); m_vkSrcMem[i] = 0; }
        }
        if (m_vkSrcHandle[i])    { CloseHandle(m_vkSrcHandle[i]);    m_vkSrcHandle[i] = nullptr; }
        if (m_d3d12BufHandle[i]) { CloseHandle(m_d3d12BufHandle[i]); m_d3d12BufHandle[i] = nullptr; }
        m_d3d12OutBuf[i].Reset();
    }

    if (m_vkDevice)
    {
        if (m_vkD3d12Sem && g_vk.DestroySemaphore) { g_vk.DestroySemaphore(m_vkDevice, m_vkD3d12Sem, nullptr); m_vkD3d12Sem = 0; }
        if (m_vkFhSem    && g_vk.DestroySemaphore) { g_vk.DestroySemaphore(m_vkDevice, m_vkFhSem, nullptr); m_vkFhSem = 0; }
    }
    if (m_vkFhSemHandle)    { CloseHandle(m_vkFhSemHandle);    m_vkFhSemHandle = nullptr; }
    if (m_d3d12FenceHandle) { CloseHandle(m_d3d12FenceHandle); m_d3d12FenceHandle = nullptr; }
    m_d3d12Fence.Reset();
    m_rowPitch = 0;
    m_bufBytes = 0;
}

void FlyHighBridge::ShutdownVulkanDevice()
{
    DestroyGpuInterop();
    if (m_vkDevice && g_vk.DestroyDevice)   { g_vk.DestroyDevice(m_vkDevice, nullptr); m_vkDevice = nullptr; }
    if (m_vkInstance && g_vk.DestroyInstance) { g_vk.DestroyInstance(m_vkInstance, nullptr); m_vkInstance = nullptr; }
    m_vkPhysDev = nullptr;
    m_vkQueue = nullptr;
}

bool FlyHighBridge::InitializeEngine(std::string& outInfo, std::string& outError)
{
    if (IsEngineReady())
    {
        outInfo = m_engineSummary;
        return true;
    }
    if (!LoadDll(outError)) return false;

    std::wstring dirW = GetRuntimeDirWide();
    std::wstring tuneW = dirW + L"\\tune_cache";
    CreateDirectoryW(tuneW.c_str(), nullptr);

    std::string dirUtf8   = WideToUtf8Local(dirW);
    std::string tuneUtf8  = WideToUtf8Local(tuneW);
    std::string modelUtf8 = dirUtf8 + "\\models";

    FhEngineOptions eo = g_fh.engine_options_default();
    eo.backend        = 1; // Vulkan required for VK_KHR_external_memory_win32 zero-copy D3D11 import + tc-f16 Tensor Cores
    eo.tensor_cores   = 1;
    eo.autotune       = 1;
    eo.compact_memory = 1; // ~190 MB VRAM allocator blocks
    eo.tune_cache     = tuneUtf8.c_str();
    eo.dxc_path       = dirUtf8.c_str();

    m_engine = g_fh.engine_create(&eo);
    if (!m_engine)
    {
        outError = "fh_engine_create(Vulkan) failed: " + LastErrorText();
        return false;
    }

    char infoBuf[1024]{};
    int n = g_fh.engine_info ? g_fh.engine_info(m_engine, infoBuf, sizeof(infoBuf)) : -1;
    if (n > 0)
    {
        std::string raw(infoBuf, static_cast<size_t>(std::min<int>(n, static_cast<int>(sizeof(infoBuf) - 1))));
        std::string cls = ExtractJsonField(raw, "class");
        bool tc = (raw.find("\"tensor_cores\":true") != std::string::npos);
        m_engineSummary = "FlyHigh " + (cls.empty() ? "Vulkan" : cls) + (tc ? " TC" : "");
    }
    else
    {
        m_engineSummary = "FlyHigh Vulkan";
    }

    m_model = g_fh.model_load(modelUtf8.c_str());
    if (!m_model)
    {
        outError = "fh_model_load failed: " + LastErrorText();
        g_fh.engine_destroy(m_engine);
        m_engine = nullptr;
        return false;
    }

    outInfo = m_engineSummary;
    return true;
}

bool FlyHighBridge::CreateSession(
    uint32_t width, uint32_t height,
    HANDLE d3d11Handle0, HANDLE d3d11Handle1,
    int qualityK, int repairMode, bool keepStatic, bool useProtectionMask,
    ID3D12Device* d3d12Device,
    std::string& outError)
{
    if (!IsEngineReady())
    {
        std::string dummy;
        if (!InitializeEngine(dummy, outError)) return false;
    }

    DestroySession();
    if (!d3d11Handle0 || !d3d11Handle1 || width < 64 || height < 64)
    {
        outError = "Invalid D3D11 shared handles or size for FlyHigh";
        return false;
    }

    FhSessionOptions so = g_fh.session_options_default(width, height);
    so.k               = static_cast<uint32_t>(std::clamp(qualityK, 1, 3));
    so.repair          = static_cast<uint32_t>(std::clamp(repairMode, 0, 2));
    so.keep_static     = keepStatic ? 1u : 0u;
    so.fast_render     = 1;
    so.linear_t        = 1;
    so.protection_mask = useProtectionMask ? 1u : 0u;

    m_session = g_fh.session_create(m_engine, m_model, &so);
    if (!m_session)
    {
        outError = "fh_session_create failed: " + LastErrorText();
        return false;
    }

    m_inSlot[0] = g_fh.session_import_d3d11(m_session, m_engine, reinterpret_cast<intptr_t>(d3d11Handle0), width, height);
    m_inSlot[1] = g_fh.session_import_d3d11(m_session, m_engine, reinterpret_cast<intptr_t>(d3d11Handle1), width, height);
    m_outSlot   = g_fh.session_add_output(m_session);

    if (m_inSlot[0] < 0 || m_inSlot[1] < 0 || m_outSlot < 0)
    {
        outError = "fh_session_import_d3d11 failed: " + LastErrorText();
        DestroySession();
        return false;
    }

    if (g_fh.session_warm_up)
        g_fh.session_warm_up(m_session);

    m_width  = width;
    m_height = height;

    // Initialize 100% GPU-to-GPU Vulkan->D3D12 interop (falls back gracefully to MidAndRead if unsupported)
    if (d3d12Device)
    {
        std::string vkErr;
        if (InitGpuInterop(d3d12Device, width, height, vkErr))
        {
            if (m_engineSummary.find("GPU-Interop") == std::string::npos)
                m_engineSummary += " GPU-Interop";
        }
    }

    return true;
}

void FlyHighBridge::UpdateHudMasks(const std::vector<FgHudMaskRect>& masks)
{
    if (!IsSessionReady() || !g_fh.session_write_mask || m_width == 0 || m_height == 0)
        return;

    const size_t total = static_cast<size_t>(m_width) * static_cast<size_t>(m_height);
    if (m_maskBuf.size() != total) m_maskBuf.resize(total);
    memset(m_maskBuf.data(), 0, total);

    for (const auto& r : masks)
    {
        uint32_t x0 = static_cast<uint32_t>(std::clamp(r.x, 0.0f, 1.0f) * static_cast<float>(m_width));
        uint32_t y0 = static_cast<uint32_t>(std::clamp(r.y, 0.0f, 1.0f) * static_cast<float>(m_height));
        uint32_t x1 = static_cast<uint32_t>(std::clamp(r.x + r.w, 0.0f, 1.0f) * static_cast<float>(m_width));
        uint32_t y1 = static_cast<uint32_t>(std::clamp(r.y + r.h, 0.0f, 1.0f) * static_cast<float>(m_height));
        if (x1 <= x0 || y1 <= y0) continue;
        for (uint32_t y = y0; y < y1; ++y)
            memset(m_maskBuf.data() + static_cast<size_t>(y) * m_width + x0, 255, x1 - x0);
    }

    g_fh.session_write_mask(m_session, m_maskBuf.data(), m_maskBuf.size());
}

bool FlyHighBridge::Pair(int prevSlot, int currSlot)
{
    if (!IsSessionReady()) return false;
    if (prevSlot < 0 || prevSlot > 1 || currSlot < 0 || currSlot > 1) return false;
    return g_fh.session_pair(m_session, static_cast<uint32_t>(m_inSlot[prevSlot]), static_cast<uint32_t>(m_inSlot[currSlot])) == 0;
}

bool FlyHighBridge::MidGpu(float alpha, int ring, uint64_t& outFenceVal)
{
    if (!IsSessionReady() || !m_gpuInteropReady) return false;
    const int r = ring & 1;

    if (m_vkFenceSubmitted[r])
    {
        g_vk.WaitForFences(m_vkDevice, 1, &m_vkCmdFence[r], 1, 200000000ULL); // 200ms safety timeout
        g_vk.ResetFences(m_vkDevice, 1, &m_vkCmdFence[r]);
        m_vkFenceSubmitted[r] = false;
    }

    if (g_fh.session_mid(m_session, alpha, static_cast<uint32_t>(m_outSlot)) != 0)
        return false;

    const uint64_t val = ++m_timelineVal;
    if (g_fh.session_copy_out(m_session, m_engine, static_cast<uint32_t>(m_outSlot), m_fhVkBuf[r], m_rowPitch, m_fhVkSem, val) != 0)
        return false;

    g_vk.ResetCommandPool(m_vkDevice, m_vkCmdPool[r], 0);
    VkCommandBufferBeginInfo bi{};
    bi.sType = VK_STYPE_COMMAND_BUFFER_BEGIN_INFO;
    bi.flags = VK_CMD_BUF_USAGE_ONE_TIME;
    if (g_vk.BeginCommandBuffer(m_vkCmdBuf[r], &bi) != VK_SUCCESS)
        return false;

    VkBufferCopy region{ 0, 0, m_bufBytes };
    g_vk.CmdCopyBuffer(m_vkCmdBuf[r], m_vkSrcBuf[r], m_vkDstBuf[r], 1, &region);

    if (g_vk.EndCommandBuffer(m_vkCmdBuf[r]) != VK_SUCCESS)
        return false;

    VkTimelineSemaphoreSubmitInfo tsSubmit{};
    tsSubmit.sType = VK_STYPE_TIMELINE_SEMAPHORE_SUBMIT_INFO;
    tsSubmit.waitSemaphoreValueCount = 1;
    tsSubmit.pWaitSemaphoreValues = &val;
    tsSubmit.signalSemaphoreValueCount = 1;
    tsSubmit.pSignalSemaphoreValues = &val;

    VkFlags waitStage = VK_PIPELINE_STAGE_TRANSFER_BIT;
    VkSubmitInfo si{};
    si.sType = VK_STYPE_SUBMIT_INFO;
    si.pNext = &tsSubmit;
    si.waitSemaphoreCount = 1;
    si.pWaitSemaphores = &m_vkFhSem;
    si.pWaitDstStageMask = &waitStage;
    si.commandBufferCount = 1;
    si.pCommandBuffers = &m_vkCmdBuf[r];
    si.signalSemaphoreCount = 1;
    si.pSignalSemaphores = &m_vkD3d12Sem;

    if (g_vk.QueueSubmit(m_vkQueue, 1, &si, m_vkCmdFence[r]) != VK_SUCCESS)
        return false;

    m_vkFenceSubmitted[r] = true;
    outFenceVal = val;
    return true;
}

bool FlyHighBridge::MidAndRead(float alpha, uint8_t* dstMapped, uint32_t dstRowPitch)
{
    if (!IsSessionReady() || !dstMapped) return false;
    if (g_fh.session_mid(m_session, alpha, static_cast<uint32_t>(m_outSlot)) != 0)
        return false;

    const uint32_t srcRowBytes = m_width * 4u;
    const size_t tightBytes = static_cast<size_t>(srcRowBytes) * static_cast<size_t>(m_height);

    if (dstRowPitch == srcRowBytes)
    {
        return g_fh.session_read_rgba(m_session, static_cast<uint32_t>(m_outSlot), dstMapped, tightBytes) >= 0;
    }

    if (m_rowStaging.size() != tightBytes)
        m_rowStaging.resize(tightBytes);
    if (g_fh.session_read_rgba(m_session, static_cast<uint32_t>(m_outSlot), m_rowStaging.data(), tightBytes) < 0)
        return false;

    for (uint32_t y = 0; y < m_height; ++y)
    {
        memcpy(dstMapped + static_cast<size_t>(y) * dstRowPitch,
               m_rowStaging.data() + static_cast<size_t>(y) * srcRowBytes,
               srcRowBytes);
    }
    return true;
}

void FlyHighBridge::DestroySession()
{
    DestroyGpuInterop();
    if (m_session && g_fh.session_destroy)
    {
        g_fh.session_destroy(m_session);
        m_session = nullptr;
    }
    m_inSlot[0] = -1;
    m_inSlot[1] = -1;
    m_outSlot = -1;
    m_width = 0;
    m_height = 0;
    m_rowStaging.clear();
    m_maskBuf.clear();
}

void FlyHighBridge::ShutdownAll()
{
    DestroySession();
    ShutdownVulkanDevice();
    if (m_model && g_fh.model_destroy) { g_fh.model_destroy(m_model); m_model = nullptr; }
    if (m_engine && g_fh.engine_destroy) { g_fh.engine_destroy(m_engine); m_engine = nullptr; }
}

void FlyHighBridge::DetachForExit()
{
    m_gpuInteropReady = false;
    m_session = nullptr;
    m_model = nullptr;
    m_engine = nullptr;
    m_fhVkBuf[0] = m_fhVkBuf[1] = nullptr;
    m_fhVkSem = nullptr;
    m_vkDevice = nullptr;
    m_vkInstance = nullptr;
    m_d3d12OutBuf[0].Detach();
    m_d3d12OutBuf[1].Detach();
    m_d3d12Fence.Detach();
    m_inSlot[0] = m_inSlot[1] = m_outSlot = -1;
}
