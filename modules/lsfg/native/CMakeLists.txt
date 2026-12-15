cmake_minimum_required(VERSION 3.22)
project(DeskLiteFlyHigh LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

add_library(DeskLiteFlyHigh SHARED
    src/WgcCapture.cpp
    src/OverlayWindow.cpp
    src/FlyHighBridge.cpp
    src/FlyHighNativeEngine.cpp
)

target_compile_definitions(DeskLiteFlyHigh PRIVATE
    DESKLITE_FH_EXPORTS
    WIN32_LEAN_AND_MEAN
    NOMINMAX
    UNICODE
    _UNICODE
)

target_include_directories(DeskLiteFlyHigh PRIVATE
    "${CMAKE_CURRENT_SOURCE_DIR}/include"
    "${CMAKE_CURRENT_SOURCE_DIR}/src"
)

if(MSVC)
    target_compile_options(DeskLiteFlyHigh PRIVATE /O2 /Oi /GL /W3 /EHsc /utf-8 /permissive-)
    target_link_options(DeskLiteFlyHigh PRIVATE /LTCG /OPT:REF /OPT:ICF)
endif()

target_link_libraries(DeskLiteFlyHigh PRIVATE
    d3d12
    dxgi
    d3d11
    d3dcompiler
    dxguid
    dwmapi
    winmm
    runtimeobject
    user32
    gdi32
)
