// Shared between VantaEngine.exe and Vanta.Tap.dll.
// VANTA_TAP_ID is a fingerprint of the hook's source, worked out by CMake. Whenever the hook
// changes, an update gets new names, so the engine loads the new hook into Explorer while the
// older one, still listening on its old names, simply stays out of the way. No restart needed.
#pragma once
#include <windows.h>
#include <guiddef.h>

#ifndef VANTA_TAP_ID
#define VANTA_TAP_ID "Tap8"
#endif
#define VANTA_TAP_W2(x) L##x
#define VANTA_TAP_W(x) VANTA_TAP_W2(x)
#define VANTA_TAP_NAME(suffix) L"Local\\Vanta." VANTA_TAP_W(VANTA_TAP_ID) L"." suffix

// {0E15754A-6F20-4452-993D-498537079DED}
inline constexpr CLSID CLSID_VantaTap =
    { 0x0e15754a, 0x6f20, 0x4452, { 0x99, 0x3d, 0x49, 0x85, 0x37, 0x07, 0x9d, 0xed } };

// Held by the engine while effects are on. When it is released (pause, quit or crash)
// the TAP restores the taskbar's own background.
inline constexpr wchar_t kTapHoldMutex[] = VANTA_TAP_NAME(L"Hold");
// Set by the engine to ask an already-loaded TAP to take over again.
inline constexpr wchar_t kTapRehide[] = VANTA_TAP_NAME(L"Rehide");
// Exists while the TAP is loaded in Explorer.
inline constexpr wchar_t kTapLoaded[] = VANTA_TAP_NAME(L"Loaded");
// Shared memory with what each taskbar should look like, and the event that says it changed.
inline constexpr wchar_t kTapStateMap[] = VANTA_TAP_NAME(L"State");
inline constexpr wchar_t kTapApply[] = VANTA_TAP_NAME(L"Apply");

// Same numbers as vanta::LookMode.
enum TapMode : int { TapClear = 0, TapBlur = 1, TapTint = 2, TapNormal = 3, TapGlass = 4 };

struct TapBar
{
    RECT monitor;   // screen rectangle of the monitor this taskbar is on
    int mode;       // TapMode
    DWORD argb;     // tint, 0xAARRGGBB
};

struct TapState
{
    volatile LONG version;
    int border;     // 1 = keep the thin line along the taskbar's top edge
    int count;
    TapBar bars[8];
    // Added in 0.2.2 (kept at the end so an older hook still reads the fields above unchanged).
    int dock;       // 1 = Dock-style hover: app icons grow under the pointer instead of the highlight
    int dockScale;  // size of the hovered icon in percent, 110..140
    // Added in 0.5 (Tap8).
    int slideMs;    // auto-hide reveal slides up over this many ms; 0 = off
    // Added in 0.5.1 (Tap8).
    int followWindows; // 1 = skip effects while Windows' "Animation effects" is off
};
