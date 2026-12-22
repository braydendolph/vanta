// Vanta engine - settings stored in %LOCALAPPDATA%\Vanta\config.ini.
// The settings app writes this file and then signals the engine to reload.
#pragma once
#include "Common.h"

namespace vanta
{
    enum class LookMode { Clear = 0, Blur = 1, Tint = 2, Normal = 3, Glass = 4 };

    struct Look
    {
        LookMode mode = LookMode::Clear;
        DWORD argb = 0x00000000;   // tint colour, 0xAARRGGBB
    };

    enum class IconMode { Show = 0, QuickHide = 1, Peek = 2 };

    struct Config
    {
        // [General]
        bool paused = false;
        bool startWithWindows = true;
        bool trayIcon = true;

        // [Taskbar]
        bool taskbarEnabled = true;
        Look desktop{ LookMode::Clear, 0x00000000 };
        // Fresh installs: Clear everywhere except behind maximized apps (soft blur, 15 % tint).
        // Keep in step with src/settings/Services/VantaConfig.cs.
        Look maximized{ LookMode::Blur, 0x26101418 };
        bool startState = true;
        bool border = false;          // thin line along the taskbar's top edge
        Look start{ LookMode::Clear, 0x00000000 };
        bool dock = false;            // Dock-style hover: icons grow under the pointer
        int dockScale = 125;          // percent, 110..140

        // [Desktop]
        IconMode icons = IconMode::Show;
        UINT peekModifiers = MOD_CONTROL | MOD_ALT;
        UINT peekKey = 'Z';
        bool peekDoubleClick = true;
        int peekSeconds = 10;          // 0 = stay shown until the next double-click / hotkey
        bool folderGrids = true;       // "Vanta folders": double-click a desktop folder opens Vanta's folder window
        wchar_t folderStyle = L'b';    // [Folders] Style: b glass tile, a Mac folder, c Windows folder

        // [Effects] (each can be turned off; FollowWindows makes them respect Windows' "Animation effects")
        bool taskbarSlide = true;      // auto-hide taskbar slides up when it appears
        int taskbarSlideMs = 150;      // 80..600
        bool peekCascade = true;       // Peek: icons appear / leave one after another
        bool followWindows = false;    // skip effects when Windows' "Animation effects" is off

        static std::wstring Dir();
        static std::wstring Path();

        // Loads the file; writes a default file first if it does not exist.
        void Load();
        void WriteDefaults() const;
    };
}
