// VantaEngine.exe - the tiny always-on part of Vanta.
//
// It has no visible window. It reacts to Windows events (a window being maximized,
// Start opening, Explorer restarting...) instead of polling, paints the taskbar,
// and hides the desktop icons. Everything it does is driven by config.ini, which the
// settings app (Vanta.exe) edits.

#include "Common.h"
#include "Config.h"
#include "DesktopFolders.h"
#include "DesktopIcons.h"
#include "TapInjector.h"
#include "Taskbar.h"
#include "Tray.h"
#include <cstdlib>

using namespace vanta;

namespace
{
    constexpr UINT_PTR kTimerRecompute = 1;   // debounced state check after window events
    constexpr UINT_PTR kTimerReapply = 2;     // re-assert the accent (Explorer can reset it)
    constexpr UINT_PTR kTimerTapRetry = 3;    // Explorer's XAML may not be ready yet
    constexpr UINT_PTR kTimerPeekHide = 4;    // hide the icons again after a peek
    constexpr UINT_PTR kTimerExplorer = 5;    // settle time after Explorer restarts
    constexpr UINT_PTR kTimerReapplySoon = 6; // the taskbar was just activated: re-assert right away
    constexpr int kHotkeyPeek = 1;
    constexpr UINT kMsgPeek = WM_APP + 2;     // posted by the mouse hook on a desktop double-click
    constexpr UINT kMsgOpenFolder = WM_APP + 3; // posted by the mouse hook on a folder double-click
    constexpr UINT kMsgWarmFolder = WM_APP + 4; // posted by the mouse hook when a folder icon is clicked once
    constexpr UINT kMsgFolderLog = WM_APP + 5;  // what the hook did with a desktop double-click (logged on the main thread)

    HINSTANCE g_inst = nullptr;
    HWND g_wnd = nullptr;
    UINT g_taskbarCreated = 0;
    Config g_cfg;
    Taskbars g_bars;
    bool g_effectsOn = false;
    bool g_recomputePending = false;
    int g_tapTries = 0;
    bool g_hotkeyRegistered = false;
    bool g_vantaHidIcons = false;
    HANDLE g_mouseThread = nullptr;
    DWORD g_mouseThreadId = 0;
    std::vector<HWINEVENTHOOK> g_eventHooks;

    void ScheduleRecompute()
    {
        if (g_recomputePending || !g_effectsOn) return;
        g_recomputePending = true;
        SetTimer(g_wnd, kTimerRecompute, 40, nullptr);
    }

    void CALLBACK OnWinEvent(HWINEVENTHOOK, DWORD event, HWND hwnd, LONG idObject, LONG idChild, DWORD, DWORD)
    {
        if (event == EVENT_OBJECT_LOCATIONCHANGE || event == EVENT_OBJECT_DESTROY ||
            event == EVENT_OBJECT_CLOAKED || event == EVENT_OBJECT_UNCLOAKED ||
            event == EVENT_OBJECT_SHOW || event == EVENT_OBJECT_HIDE)
        {
            if (idObject != OBJID_WINDOW || idChild != CHILDID_SELF || !hwnd) return;
            if (event != EVENT_OBJECT_DESTROY && GetAncestor(hwnd, GA_ROOT) != hwnd) return;
        }
        if (event == EVENT_SYSTEM_FOREGROUND && hwnd && g_effectsOn)
        {
            // Clicking the taskbar activates it and Explorer may reset its accent then.
            const auto cls = ClassNameOf(hwnd);
            if (cls == L"Shell_TrayWnd" || cls == L"Shell_SecondaryTrayWnd")
                SetTimer(g_wnd, kTimerReapplySoon, 120, nullptr);
        }
        ScheduleRecompute();
    }

    void InstallEventHooks()
    {
        if (!g_eventHooks.empty()) return;
        const DWORD flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
        const DWORD ranges[][2] = {
            { EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND },
            { EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND },
            { EVENT_OBJECT_DESTROY, EVENT_OBJECT_HIDE },          // destroy, show, hide
            { EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE },
            { EVENT_OBJECT_CLOAKED, EVENT_OBJECT_UNCLOAKED },
        };
        for (const auto& r : ranges)
            if (HWINEVENTHOOK h = SetWinEventHook(r[0], r[1], nullptr, OnWinEvent, 0, 0, flags))
                g_eventHooks.push_back(h);
    }

    void RemoveEventHooks()
    {
        for (auto h : g_eventHooks) UnhookWinEvent(h);
        g_eventHooks.clear();
    }

    // ---- Peek: double-click the empty desktop to show icons for a while ----

    // The low-level mouse hook lives on its own thread with its own message loop. Windows
    // silently removes a low-level hook whose thread is too slow to answer (for example while
    // the main thread waits on Explorer during a restart or while attaching the hook), which is
    // why double-click could stop working for good. This thread does nothing else.
    // The hook itself only does cheap, local checks; the real test (is there an icon under
    // the cursor?) runs on the main thread after kMsgPeek arrives.
    LRESULT CALLBACK OnMouse(int code, WPARAM wp, LPARAM lp)
    {
        static DWORD lastTime = 0;
        static POINT lastPt{};
        static bool swallowUp = false;     // eat the button-up of a click we ate
        static DWORD swallowedAt = 0;      // after a folder double-click, a quick third click is eaten too
        static POINT swallowedPt{};
        if (code != HC_ACTION) return CallNextHookEx(nullptr, code, wp, lp);

        const auto* info = reinterpret_cast<const MSLLHOOKSTRUCT*>(lp);
        if (wp == WM_LBUTTONUP && swallowUp)
        {
            swallowUp = false;
            return 1;
        }
        if (wp != WM_LBUTTONDOWN) return CallNextHookEx(nullptr, code, wp, lp);

        const DWORD now = info->time;
        const DWORD dbl = GetDoubleClickTime();
        auto closeTo = [](POINT a, POINT b) {
            return std::abs(a.x - b.x) <= GetSystemMetrics(SM_CXDOUBLECLK) &&
                   std::abs(a.y - b.y) <= GetSystemMetrics(SM_CYDOUBLECLK);
        };

        // Explorer saw only the first click of the folder double-click. Another quick click
        // would complete a double-click for Explorer and open the folder there too.
        if (swallowedAt && now - swallowedAt <= dbl && closeTo(info->pt, swallowedPt))
        {
            swallowedAt = now;
            swallowUp = true;
            return 1;
        }
        swallowedAt = 0;

        const bool quick = lastTime != 0 && now - lastTime <= dbl;
        if (quick && closeTo(info->pt, lastPt))
        {
            lastTime = 0;
            // Folder first: a double-click on a folder icon opens Vanta's popup instead.
            folders::Decision why = folders::Decision::Off;
            const bool hit = folders::FolderAt(info->pt, &why);
            if (why != folders::Decision::Off && why != folders::Decision::NotOnIcons)
                PostMessageW(g_wnd, kMsgFolderLog, static_cast<WPARAM>(why), 0);
            if (hit)
            {
                swallowUp = true;
                swallowedAt = now;
                swallowedPt = info->pt;
                PostMessageW(g_wnd, kMsgOpenFolder, 0, 0);
                return 1;
            }
            if (desktop::IsDesktopWindowAt(info->pt))
                PostMessageW(g_wnd, kMsgPeek, static_cast<WPARAM>(static_cast<LONG>(info->pt.x)),
                             static_cast<LPARAM>(static_cast<LONG>(info->pt.y)));
        }
        else
        {
            lastTime = now;
            lastPt = info->pt;
            if (folders::NoteClick(info->pt)) PostMessageW(g_wnd, kMsgWarmFolder, 0, 0);
        }
        return CallNextHookEx(nullptr, code, wp, lp);
    }

    // One long-lived thread owns the hook; the main thread only asks it to install or remove
    // it. There is never more than one hook, and no message can be lost: the thread creates its
    // queue before it signals that it is ready.
    constexpr UINT kMsgHookOn = WM_APP + 10;
    constexpr UINT kMsgHookOff = WM_APP + 11;

    DWORD WINAPI MouseThread(void* ready)
    {
        MSG msg;
        PeekMessageW(&msg, nullptr, WM_USER, WM_USER, PM_NOREMOVE);   // make sure the queue exists
        SetEvent(static_cast<HANDLE>(ready));
        HHOOK hook = nullptr;
        while (GetMessageW(&msg, nullptr, 0, 0) > 0)
        {
            if (msg.message == kMsgHookOn && !hook)
            {
                hook = SetWindowsHookExW(WH_MOUSE_LL, OnMouse, g_inst, 0);
                if (!hook) Log(L"peek: mouse hook failed: %lu", GetLastError());
            }
            else if (msg.message == kMsgHookOff && hook)
            {
                UnhookWindowsHookEx(hook);
                hook = nullptr;
            }
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
        if (hook) UnhookWindowsHookEx(hook);
        return 0;
    }

    void SetMouseHook(bool on)
    {
        if (!g_mouseThread)
        {
            if (!on) return;
            HANDLE ready = CreateEventW(nullptr, TRUE, FALSE, nullptr);
            if (!ready) return;
            g_mouseThread = CreateThread(nullptr, 64 * 1024, MouseThread, ready, STACK_SIZE_PARAM_IS_A_RESERVATION, &g_mouseThreadId);
            if (g_mouseThread) WaitForSingleObject(ready, 2000);
            CloseHandle(ready);
            if (!g_mouseThread) return;
        }
        PostThreadMessageW(g_mouseThreadId, on ? kMsgHookOn : kMsgHookOff, 0, 0);
    }

    void StopMouseHook() { SetMouseHook(false); }

    void StopPeek()
    {
        if (g_hotkeyRegistered) { UnregisterHotKey(g_wnd, kHotkeyPeek); g_hotkeyRegistered = false; }
        KillTimer(g_wnd, kTimerPeekHide);
    }

    void StartPeek()
    {
        StopPeek();
        if (g_cfg.peekKey)
            g_hotkeyRegistered = RegisterHotKey(g_wnd, kHotkeyPeek, g_cfg.peekModifiers | MOD_NOREPEAT, g_cfg.peekKey) != FALSE;
    }

    // Peek shows and hides with the cascade effect when it's on.
    void PeekSetIcons(bool visible)
    {
        if (g_cfg.peekCascade) desktop::SetIconsVisibleAnimated(visible, g_cfg.followWindows);
        else desktop::SetIconsVisible(visible);
    }

    void Peek()
    {
        if (desktop::IconsVisible())
        {
            KillTimer(g_wnd, kTimerPeekHide);
            PeekSetIcons(false);
            return;
        }
        PeekSetIcons(true);
        folders::Invalidate(400);   // the icons are back: read the folder positions again
        if (g_cfg.peekSeconds > 0)
            SetTimer(g_wnd, kTimerPeekHide, static_cast<UINT>(g_cfg.peekSeconds) * 1000, nullptr);
    }

    void RememberIconsHidden(bool hidden)
    {
        g_vantaHidIcons = hidden;
        WritePrivateProfileStringW(L"State", L"VantaHidIcons", hidden ? L"1" : L"0", Config::Path().c_str());
    }

    void ApplyIcons()
    {
        StopPeek();
        switch (g_cfg.icons)
        {
        case IconMode::QuickHide:
            desktop::SetIconsVisible(false);
            if (!g_vantaHidIcons) RememberIconsHidden(true);
            break;
        case IconMode::Peek:
            desktop::SetIconsVisible(false);
            if (!g_vantaHidIcons) RememberIconsHidden(true);
            StartPeek();
            break;
        case IconMode::Show:
        default:
            // Only bring icons back if Vanta was the one hiding them, so a choice
            // made in Windows itself is left alone.
            if (g_vantaHidIcons)
            {
                desktop::SetIconsVisible(true);
                RememberIconsHidden(false);
            }
            break;
        }
    }

    // ---- Taskbar effects ----

    void TryAttachTap()
    {
        if (!tap::Needed()) return;
        HRESULT hr = tap::Attach();
        if (FAILED(hr)) Log(L"TAP attach try %d failed: 0x%08X", g_tapTries + 1, static_cast<unsigned>(hr));
        if (FAILED(hr) && ++g_tapTries < 15)
            SetTimer(g_wnd, kTimerTapRetry, 3000, nullptr);
        else
            KillTimer(g_wnd, kTimerTapRetry);
        if (SUCCEEDED(hr)) Log(L"TAP attached");
    }

    void EffectsOn()
    {
        if (!g_effectsOn)
        {
            g_effectsOn = true;
            g_tapTries = 0;
            tap::Hold();
            TryAttachTap();
            InstallEventHooks();
            SetTimer(g_wnd, kTimerReapply, 1000, nullptr);
        }
        g_bars.Refresh();
        g_bars.Update(g_cfg, tap::Needed());
    }

    void EffectsOff()
    {
        if (!g_effectsOn) return;
        g_effectsOn = false;
        KillTimer(g_wnd, kTimerReapply);
        KillTimer(g_wnd, kTimerRecompute);
        KillTimer(g_wnd, kTimerTapRetry);
        RemoveEventHooks();
        tap::Release();
        g_bars.Restore();
    }

    void ApplyConfig()
    {
        g_cfg.Load();
        startup::Apply(g_cfg.startWithWindows);

        if (g_cfg.trayIcon) tray::Show(g_wnd, g_inst, g_cfg.paused);
        else tray::Hide(g_wnd);

        if (!g_cfg.paused && g_cfg.taskbarEnabled) EffectsOn();
        else EffectsOff();

        ApplyIcons();
        folders::SetEnabled(g_cfg.folderGrids);
        folders::SetIconStyle(g_cfg.folderGrids, g_cfg.folderStyle);
        folders::Invalidate(600);   // icon mode may have changed: read the folder icons again
        // One mouse hook serves both Peek's double-click and the folder popups.
        // Re-installed on every reload: Windows can drop a low-level hook without telling us.
        StopMouseHook();
        if ((g_cfg.icons == IconMode::Peek && g_cfg.peekDoubleClick) || g_cfg.folderGrids) SetMouseHook(true);
    }

    void SetPaused(bool paused)
    {
        WritePrivateProfileStringW(L"General", L"Paused", paused ? L"1" : L"0", Config::Path().c_str());
        ApplyConfig();
    }

    void Shutdown(bool restoreIcons)
    {
        desktop::ResetIconRegion();   // never leave a half-finished Peek wave behind
        EffectsOff();
        StopPeek();
        StopMouseHook();
        folders::SetEnabled(false);
        folders::StopIconWatch();
        if (restoreIcons && g_vantaHidIcons)
        {
            desktop::SetIconsVisible(true);
            RememberIconsHidden(false);
        }
        tray::Hide(g_wnd);
    }

    LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
    {
        if (msg == g_taskbarCreated && g_taskbarCreated)
        {
            // Explorer restarted: wait for it to settle, then redo everything (the desktop
            // windows are looked up fresh each time and ApplyConfig re-creates the Peek hook).
            SetTimer(hwnd, kTimerExplorer, 1500, nullptr);
            return 0;
        }

        switch (msg)
        {
        case WM_TIMER:
            switch (wp)
            {
            case kTimerRecompute:
                KillTimer(hwnd, kTimerRecompute);
                g_recomputePending = false;
                if (g_effectsOn) g_bars.Update(g_cfg, tap::Needed());
                return 0;
            case kTimerReapply:
                if (g_effectsOn) g_bars.Reapply();
                return 0;
            case kTimerReapplySoon:
                KillTimer(hwnd, kTimerReapplySoon);
                if (g_effectsOn) g_bars.Reapply();
                return 0;
            case kTimerTapRetry:
                KillTimer(hwnd, kTimerTapRetry);
                if (g_effectsOn) TryAttachTap();
                return 0;
            case kTimerPeekHide:
                KillTimer(hwnd, kTimerPeekHide);
                if (g_cfg.icons == IconMode::Peek) PeekSetIcons(false);
                return 0;
            case kTimerExplorer:
                KillTimer(hwnd, kTimerExplorer);
                if (g_effectsOn) { tap::Release(); g_effectsOn = false; RemoveEventHooks(); }
                ApplyConfig();
                folders::Invalidate();
                return 0;
            }
            break;

        case WM_HOTKEY:
            if (wp == kHotkeyPeek) Peek();
            return 0;

        case kMsgFolderLog:
            Log(L"Desktop double-click: %s (cache: %zu folders)", folders::DecisionName(static_cast<folders::Decision>(wp)), folders::CacheSize());
            return 0;

        case kMsgWarmFolder:
            folders::Prewarm();
            return 0;

        case kMsgOpenFolder:
            folders::OpenPending();
            return 0;

        case kMsgPeek:
        {
            // Double-click on the desktop. With icons showing, only empty space counts, so
            // double-clicking an icon still just opens it.
            if (g_cfg.icons != IconMode::Peek || !g_cfg.peekDoubleClick) return 0;
            const POINT pt{ static_cast<LONG>(wp), static_cast<LONG>(lp) };
            if (desktop::IconsVisible() && !desktop::IsEmptyDesktopAt(pt)) return 0;
            Peek();
            return 0;
        }

        case tray::kCallbackMessage:
            switch (LOWORD(lp))
            {
            case WM_LBUTTONUP:
            case NIN_SELECT:
            case NIN_KEYSELECT:
                tray::OpenSettings();
                break;
            case WM_CONTEXTMENU:
            case WM_RBUTTONUP:
                switch (tray::ShowMenu(hwnd, g_cfg.paused))
                {
                case tray::kCmdOpen: tray::OpenSettings(); break;
                case tray::kCmdPause: SetPaused(!g_cfg.paused); break;
                case tray::kCmdQuit: Shutdown(true); Log(L"VantaEngine exiting (tray)"); ExitProcess(0); break;
                }
                break;
            }
            return 0;

        case WM_DISPLAYCHANGE:
        case WM_SETTINGCHANGE:
        case WM_DPICHANGED:
            if (g_effectsOn) { g_bars.Refresh(); ScheduleRecompute(); }
            break;

        case WM_QUERYENDSESSION:
            return TRUE;

        case WM_ENDSESSION:
            if (wp) Shutdown(false);
            return 0;
        }
        return DefWindowProcW(hwnd, msg, wp, lp);
    }
}

int WINAPI wWinMain(HINSTANCE inst, HINSTANCE, PWSTR, int)
{
    g_inst = inst;

    // One engine per user session. A second launch just asks the first to reload.
    HANDLE instance = CreateMutexW(nullptr, FALSE, kInstanceMutex);
    if (GetLastError() == ERROR_ALREADY_EXISTS)
    {
        if (HANDLE reload = OpenEventW(EVENT_MODIFY_STATE, FALSE, kReloadEvent)) { SetEvent(reload); CloseHandle(reload); }
        return 0;
    }

    ResetLog();
    Log(L"VantaEngine starting, Windows build %lu", WindowsBuild());
    CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);

    HANDLE reloadEvent = CreateEventW(nullptr, FALSE, FALSE, kReloadEvent);
    HANDLE quitEvent = CreateEventW(nullptr, FALSE, FALSE, kQuitEvent);

    WNDCLASSEXW wc{ sizeof(wc) };
    wc.lpfnWndProc = WndProc;
    wc.hInstance = inst;
    wc.lpszClassName = L"VantaEngineWindow";
    RegisterClassExW(&wc);
    // A hidden top-level window: it can receive Explorer's broadcasts, unlike a message-only window.
    g_wnd = CreateWindowExW(WS_EX_TOOLWINDOW, wc.lpszClassName, L"Vanta", WS_POPUP, 0, 0, 0, 0, nullptr, nullptr, inst, nullptr);
    g_taskbarCreated = RegisterWindowMessageW(L"TaskbarCreated");
    ChangeWindowMessageFilterEx(g_wnd, g_taskbarCreated, MSGFLT_ALLOW, nullptr);

    g_vantaHidIcons = GetPrivateProfileIntW(L"State", L"VantaHidIcons", 0, Config::Path().c_str()) != 0;
    desktop::ResetIconRegion();   // a crash mid-Peek-wave could have left part of the icon list clipped
    ApplyConfig();

    // The engine keeps almost nothing in memory once it is idle.
    SetProcessWorkingSetSize(GetCurrentProcess(), static_cast<SIZE_T>(-1), static_cast<SIZE_T>(-1));

    HANDLE waits[] = { reloadEvent, quitEvent };
    bool running = true;
    while (running)
    {
        DWORD r = MsgWaitForMultipleObjectsEx(2, waits, INFINITE, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
        if (r == WAIT_OBJECT_0)
        {
            ApplyConfig();
        }
        else if (r == WAIT_OBJECT_0 + 1)
        {
            Shutdown(true);
            running = false;
        }
        else
        {
            MSG msg;
            while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE))
            {
                if (msg.message == WM_QUIT) { running = false; break; }
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        }
    }

    Log(L"VantaEngine exiting");
    // Leave straight away: XAML diagnostics threads loaded for the hook can keep a
    // normal shutdown (CoUninitialize) waiting forever.
    CloseHandle(instance);
    ExitProcess(0);
}
