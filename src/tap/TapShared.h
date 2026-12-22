// Shared between VantaEngine.exe and Vanta.Tap.dll.
// The "Tap8" in the names is the protocol version: an older hook still loaded in Explorer
// listens on different names and simply stays out of the way.
#pragma once
#include <windows.h>
#include <guiddef.h>

// {0E15754A-6F20-4452-993D-498537079DED}
inline constexpr CLSID CLSID_VantaTap =
    { 0x0e15754a, 0x6f20, 0x4452, { 0x99, 0x3d, 0x49, 0x85, 0x37, 0x07, 0x9d, 0xed } };

// Held by the engine while effects are on. When it is released (pause, quit or crash)
// the TAP restores the taskbar's own background.
inline constexpr wchar_t kTapHoldMutex[] = L"Local\\Vanta.Tap8.Hold";
// Set by the engine to ask an already-loaded TAP to take over again.
inline constexpr wchar_t kTapRehide[] = L"Local\\Vanta.Tap8.Rehide";
// Exists while the TAP is loaded in Explorer.
inline constexpr wchar_t kTapLoaded[] = L"Local\\Vanta.Tap8.Loaded";
// Shared memory with what each taskbar should look like, and the event that says it changed.
inline constexpr wchar_t kTapStateMap[] = L"Local\\Vanta.Tap8.State";
inline constexpr wchar_t kTapApply[] = L"Local\\Vanta.Tap8.Apply";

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
