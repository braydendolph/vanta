// Shared between VantaEngine.exe and Vanta.Tap.dll.
#pragma once
#include <guiddef.h>

// {0E15754A-6F20-4452-993D-498537079DED}
inline constexpr CLSID CLSID_VantaTap =
    { 0x0e15754a, 0x6f20, 0x4452, { 0x99, 0x3d, 0x49, 0x85, 0x37, 0x07, 0x9d, 0xed } };

// Held by the engine while effects are on. When it is released (pause, quit or crash)
// the TAP restores the taskbar's own background.
inline constexpr wchar_t kTapHoldMutex[] = L"Local\\Vanta.Tap.Hold";
// Set by the engine to ask an already-loaded TAP to hide the background again.
inline constexpr wchar_t kTapRehide[] = L"Local\\Vanta.Tap.Rehide";
// Exists while the TAP is loaded in Explorer.
inline constexpr wchar_t kTapLoaded[] = L"Local\\Vanta.Tap.Loaded";
