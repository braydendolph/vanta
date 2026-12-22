cmake_minimum_required(VERSION 3.24)
project(Vanta LANGUAGES CXX RC)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
# Static C runtime: no Visual C++ redistributable needed on the user's PC.
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")

add_compile_definitions(UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX _WIN32_WINNT=0x0A00)
add_compile_options(/W4 /permissive- /utf-8 /EHsc /O1 /GL /Gy)
add_link_options(/LTCG /OPT:REF /OPT:ICF)

# C++/WinRT headers ship with the Windows SDK; the build script passes their folder in.
set(CPPWINRT_INCLUDE "" CACHE PATH "Windows SDK cppwinrt include folder")

# Fingerprint of the hook's source: engine and hook both use it in their shared names, so a
# changed hook is always loaded fresh after an update (see tap/TapShared.h).
file(SHA1 "${CMAKE_CURRENT_SOURCE_DIR}/tap/Tap.cpp" _tap_cpp)
file(SHA1 "${CMAKE_CURRENT_SOURCE_DIR}/tap/TapShared.h" _tap_h)
string(SHA1 _tap_all "${_tap_cpp}${_tap_h}")
string(SUBSTRING "${_tap_all}" 0 8 VANTA_TAP_ID)
message(STATUS "Taskbar hook id: Tap-${VANTA_TAP_ID}")
add_compile_definitions(VANTA_TAP_ID="Tap-${VANTA_TAP_ID}")

# ---- VantaEngine.exe: tiny background process ----
add_executable(VantaEngine WIN32
    engine/main.cpp
    engine/Common.cpp
    engine/Config.cpp
    engine/Taskbar.cpp
    engine/DesktopIcons.cpp
    engine/DesktopFolders.cpp
    engine/TapInjector.cpp
    engine/Tray.cpp
    engine/engine.rc)
target_link_libraries(VantaEngine PRIVATE dwmapi shell32 user32 gdi32 advapi32 ole32 oleaut32)
# The manifest is embedded from engine.rc.
target_link_options(VantaEngine PRIVATE /MANIFEST:NO)

# ---- Vanta.Tap.dll: loaded into Explorer to hide the Windows 11 taskbar background ----
add_library(Vanta.Tap SHARED tap/Tap.cpp tap/Tap.def)
if(CPPWINRT_INCLUDE)
    target_include_directories(Vanta.Tap PRIVATE "${CPPWINRT_INCLUDE}")
endif()
target_link_libraries(Vanta.Tap PRIVATE windowsapp ole32 oleaut32)
