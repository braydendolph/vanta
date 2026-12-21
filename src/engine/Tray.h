// Vanta engine - the small tray icon (open Vanta, pause, quit).
#pragma once
#include "Common.h"

namespace vanta::tray
{
    inline constexpr UINT kCallbackMessage = WM_APP + 1;
    inline constexpr UINT kCmdOpen = 100;
    inline constexpr UINT kCmdPause = 101;
    inline constexpr UINT kCmdQuit = 102;

    void Show(HWND owner, HINSTANCE inst, bool paused);
    void Hide(HWND owner);
    void UpdateTooltip(HWND owner, bool paused);

    // Shows the right-click menu and returns the chosen command (0 for none).
    UINT ShowMenu(HWND owner, bool paused);

    // Starts Vanta.exe (the settings app) next to the engine.
    void OpenSettings();
}

namespace vanta::startup
{
    // Adds or removes VantaEngine.exe from HKCU\...\Run.
    void Apply(bool enabled);
}
