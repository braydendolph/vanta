// Vanta engine - shared includes and small helpers.
#pragma once

#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif

#include <windows.h>
#include <shellapi.h>
#include <shlobj.h>
#include <dwmapi.h>
#include <string>
#include <vector>

namespace vanta
{
    // Named kernel objects shared with the settings app and the taskbar hook (TAP).
    inline constexpr wchar_t kInstanceMutex[] = L"Local\\Vanta.Engine.Instance";
    inline constexpr wchar_t kReloadEvent[]   = L"Local\\Vanta.Engine.Reload";
    inline constexpr wchar_t kQuitEvent[]     = L"Local\\Vanta.Engine.Quit";
    inline constexpr wchar_t kPauseEvent[]    = L"Local\\Vanta.Engine.TogglePause";

    // Windows build number (RtlGetVersion is not affected by compatibility shims).
    DWORD WindowsBuild();

    // Folder that contains VantaEngine.exe (with trailing backslash).
    std::wstring ExeDir();

    // Lower-case file name of the process that owns a window, e.g. L"searchhost.exe".
    std::wstring ProcessNameOfWindow(HWND hwnd);

    std::wstring ClassNameOf(HWND hwnd);

    // Appends one line to %LOCALAPPDATA%\Vanta\engine.log (kept small; reset each start).
    void Log(const wchar_t* fmt, ...);
    void ResetLog();
}
