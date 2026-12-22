#include "Taskbar.h"
#include "../tap/TapShared.h"

namespace vanta
{
    namespace
    {
        // Undocumented but long-standing user32 API used by the shell itself.
        enum AccentState
        {
            ACCENT_DISABLED = 0,
            ACCENT_ENABLE_GRADIENT = 1,
            ACCENT_ENABLE_TRANSPARENTGRADIENT = 2,
            ACCENT_ENABLE_BLURBEHIND = 3,
            ACCENT_ENABLE_ACRYLICBLURBEHIND = 4,
        };

        struct AccentPolicy
        {
            int state;
            int flags;
            DWORD gradientColor;  // 0xAABBGGRR
            int animationId;
        };

        struct CompositionData
        {
            int attribute;   // WCA_ACCENT_POLICY = 19
            void* data;
            SIZE_T size;
        };

        using SetWindowCompositionAttributeFn = BOOL(WINAPI*)(HWND, CompositionData*);

        SetWindowCompositionAttributeFn Swca()
        {
            static auto fn = reinterpret_cast<SetWindowCompositionAttributeFn>(
                GetProcAddress(GetModuleHandleW(L"user32.dll"), "SetWindowCompositionAttribute"));
            return fn;
        }

        DWORD ToAbgr(DWORD argb)
        {
            const DWORD a = (argb >> 24) & 0xFF, r = (argb >> 16) & 0xFF, g = (argb >> 8) & 0xFF, b = argb & 0xFF;
            return (a << 24) | (b << 16) | (g << 8) | r;
        }

        bool IsCloaked(HWND hwnd)
        {
            DWORD cloaked = 0;
            return SUCCEEDED(DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, &cloaked, sizeof(cloaked))) && cloaked;
        }

        bool IsShellWindow(HWND hwnd)
        {
            const auto cls = ClassNameOf(hwnd);
            return cls == L"Shell_TrayWnd" || cls == L"Shell_SecondaryTrayWnd" || cls == L"Progman" ||
                   cls == L"WorkerW" || cls == L"NotifyIconOverflowWindow" || cls == L"TopLevelWindowForOverflowXamlIsland";
        }

        // A visible, real app window that fills its monitor (maximized or full screen).
        bool FillsMonitor(HWND hwnd, HMONITOR* outMonitor)
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || IsCloaked(hwnd) || IsShellWindow(hwnd)) return false;
            const LONG_PTR ex = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
            // Tool windows and invisible click-through overlays (NVIDIA, Discord, game bars...) don't count.
            if (ex & (WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE)) return false;
            if (ex & WS_EX_LAYERED)
            {
                BYTE alpha = 255;
                DWORD flags = 0;
                if (GetLayeredWindowAttributes(hwnd, nullptr, &alpha, &flags) && (flags & LWA_ALPHA) && alpha < 32) return false;
            }
            // Must be a window you could actually switch to: it has a title or a caption.
            const LONG_PTR style = GetWindowLongPtrW(hwnd, GWL_STYLE);
            if (GetWindowTextLengthW(hwnd) == 0 && !(style & WS_CAPTION)) return false;

            HMONITOR mon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONULL);
            if (!mon) return false;

            bool fills = IsZoomed(hwnd) != FALSE;
            if (!fills)
            {
                MONITORINFO mi{ sizeof(mi) };
                RECT rc{};
                if (GetMonitorInfoW(mon, &mi) && GetWindowRect(hwnd, &rc))
                {
                    fills = rc.left <= mi.rcMonitor.left && rc.top <= mi.rcMonitor.top &&
                            rc.right >= mi.rcMonitor.right && rc.bottom >= mi.rcMonitor.bottom;
                }
            }
            if (fills && outMonitor) *outMonitor = mon;
            return fills;
        }

        bool IsStartOrSearch(HWND hwnd)
        {
            if (!hwnd || IsCloaked(hwnd)) return false;
            const auto name = ProcessNameOfWindow(hwnd);
            return name == L"startmenuexperiencehost.exe" || name == L"searchhost.exe" ||
                   name == L"searchapp.exe" || name == L"searchui.exe";
        }

        struct ScanResult
        {
            std::vector<HMONITOR> filled;
        };

        BOOL CALLBACK CollectFilled(HWND hwnd, LPARAM lp)
        {
            auto* result = reinterpret_cast<ScanResult*>(lp);
            HMONITOR mon = nullptr;
            if (FillsMonitor(hwnd, &mon))
            {
                result->filled.push_back(mon);
                static HWND lastLogged = nullptr;
                if (hwnd != lastLogged)
                {
                    lastLogged = hwnd;
                    Log(L"fills monitor: class=%s process=%s", ClassNameOf(hwnd).c_str(), ProcessNameOfWindow(hwnd).c_str());
                }
            }
            return TRUE;
        }

        BOOL CALLBACK CollectSecondary(HWND hwnd, LPARAM lp)
        {
            if (ClassNameOf(hwnd) == L"Shell_SecondaryTrayWnd")
                reinterpret_cast<std::vector<HWND>*>(lp)->push_back(hwnd);
            return TRUE;
        }

        bool SameLook(const Look& a, const Look& b)
        {
            return a.mode == b.mode && a.argb == b.argb;
        }

        // Shared memory the hook reads: one entry per taskbar with its monitor and look.
        TapState* SharedState()
        {
            static TapState* view = nullptr;
            if (!view)
            {
                HANDLE map = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, sizeof(TapState), kTapStateMap);
                if (map) view = static_cast<TapState*>(MapViewOfFile(map, FILE_MAP_WRITE, 0, 0, sizeof(TapState)));
            }
            return view;
        }

        void SignalHook()
        {
            static HANDLE apply = CreateEventW(nullptr, FALSE, FALSE, kTapApply);
            if (apply) SetEvent(apply);
        }
    }

    // Glass/Blur: on recent Windows 11 builds the acrylic accent alone may not blur the XAML
    // taskbar, so also ask DWM for the system "transient window" backdrop (the acrylic used by
    // menus). The hook keeps the XAML fill transparent so it shows through. The accent stays as
    // a fallback for builds where the backdrop attribute does nothing. Everything else gets
    // DWMSBT_AUTO (0), Windows' default, so nothing is left behind on release.
    static void SetSystemBackdrop(HWND hwnd, bool on)
    {
        if (WindowsBuild() < 22621) return;   // DWMWA_SYSTEMBACKDROP_TYPE arrived in 22H2
        const int value = on ? 3 /* DWMSBT_TRANSIENTWINDOW */ : 0 /* DWMSBT_AUTO */;
        HRESULT hr = DwmSetWindowAttribute(hwnd, 38 /* DWMWA_SYSTEMBACKDROP_TYPE */, &value, sizeof(value));
        static int logged = 0;
        static int lastValue = -1;
        static HRESULT lastHr = S_OK;
        if (logged < 20 && (value != lastValue || hr != lastHr))
        {
            ++logged;
            lastValue = value;
            lastHr = hr;
            Log(L"system backdrop hwnd=%p type=%d hr=0x%08X", hwnd, value, static_cast<unsigned>(hr));
        }
    }

    void ApplyAccent(HWND hwnd, const Look& look)
    {
        auto fn = Swca();
        if (!fn || !hwnd) return;

        AccentPolicy policy{};
        switch (look.mode)
        {
        case LookMode::Clear:
            policy = { ACCENT_ENABLE_TRANSPARENTGRADIENT, 2, 0x00000000, 0 };
            break;
        case LookMode::Tint:
            policy = { ACCENT_ENABLE_TRANSPARENTGRADIENT, 2, ToAbgr(look.argb), 0 };
            break;
        case LookMode::Blur:
        {
            DWORD tint = ToAbgr(look.argb);
            // Acrylic with zero alpha misbehaves; keep at least a whisper of tint.
            if ((tint >> 24) == 0) tint |= 0x01000000;
            // Plain blur only exists up to Windows 11 build 22000; acrylic everywhere newer.
            const int state = WindowsBuild() <= 22000 ? ACCENT_ENABLE_BLURBEHIND : ACCENT_ENABLE_ACRYLICBLURBEHIND;
            policy = { state, 2, tint, 0 };
            break;
        }
        case LookMode::Glass:
            // Acrylic with almost no tint: practically see-through, with just enough blur
            // to set the taskbar apart from the window behind it.
            policy = { ACCENT_ENABLE_ACRYLICBLURBEHIND, 2, 0x01000000, 0 };
            break;
        case LookMode::Normal:
        default:
            policy = { ACCENT_DISABLED, 0, 0, 0 };
            break;
        }

        CompositionData data{ 19, &policy, sizeof(policy) };
        BOOL ok = fn(hwnd, &data);
        SetSystemBackdrop(hwnd, look.mode == LookMode::Glass || look.mode == LookMode::Blur);
        static int logged = 0;
        if (logged < 20)
        {
            ++logged;
            Log(L"accent hwnd=%p state=%d color=%08X ok=%d err=%lu", hwnd, policy.state, policy.gradientColor, ok, ok ? 0 : GetLastError());
        }
    }

    void ResetAccent(HWND hwnd)
    {
        ApplyAccent(hwnd, Look{ LookMode::Normal, 0 });
        // Nudge Explorer to repaint its own default look.
        SendMessageTimeoutW(hwnd, WM_DWMCOMPOSITIONCHANGED, 1, 0, SMTO_ABORTIFHUNG, 200, nullptr);
    }

    void Taskbars::Refresh()
    {
        std::vector<Bar> fresh;
        if (HWND primary = FindWindowW(L"Shell_TrayWnd", nullptr))
            fresh.push_back({ primary, MonitorFromWindow(primary, MONITOR_DEFAULTTOPRIMARY) });

        std::vector<HWND> secondary;
        EnumWindows(CollectSecondary, reinterpret_cast<LPARAM>(&secondary));
        for (HWND h : secondary)
            fresh.push_back({ h, MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST) });

        // Keep what we already know about taskbars that still exist.
        for (auto& bar : fresh)
            for (const auto& old : m_bars)
                if (old.hwnd == bar.hwnd) { bar.look = old.look; bar.applied = old.applied; }

        m_bars = std::move(fresh);
        Log(L"taskbars found: %zu", m_bars.size());
    }

    HWND Taskbars::Primary() const
    {
        return m_bars.empty() ? nullptr : m_bars.front().hwnd;
    }

    void Taskbars::Update(const Config& cfg, bool hookPaints)
    {
        // Drop taskbars that vanished (Explorer restart).
        bool stale = m_bars.empty();
        for (const auto& bar : m_bars) if (!IsWindow(bar.hwnd)) stale = true;
        if (stale) Refresh();

        ScanResult scan;
        EnumWindows(CollectFilled, reinterpret_cast<LPARAM>(&scan));

        HMONITOR startMonitor = nullptr;
        if (cfg.startState)
        {
            HWND fg = GetForegroundWindow();
            if (IsStartOrSearch(fg)) startMonitor = MonitorFromWindow(fg, MONITOR_DEFAULTTOPRIMARY);
        }

        bool changed = false;
        for (auto& bar : m_bars)
        {
            bar.monitor = MonitorFromWindow(bar.hwnd, MONITOR_DEFAULTTONEAREST);

            BarState state = BarState::Desktop;
            if (startMonitor && startMonitor == bar.monitor)
                state = BarState::Start;
            else
                for (HMONITOR m : scan.filled)
                    if (m == bar.monitor) { state = BarState::Maximized; break; }

            const Look& want = state == BarState::Start ? cfg.start
                             : state == BarState::Maximized ? cfg.maximized
                             : cfg.desktop;

            // With the hook painting, the window itself is normally kept clear. Glass and Blur
            // are the exception: their blur comes from DWM (acrylic accent) and the hook just
            // makes the XAML fill see-through. A XAML HostBackdrop acrylic turned solid black as
            // soon as the taskbar was clicked (activation drops the host backdrop), while a DWM
            // accent survives activation and is re-asserted by Reapply anyway.
            // Blur's colour and strength are painted by the hook as a see-through layer over the
            // blur (DWM's system backdrop ignores the accent tint), so the accent itself carries
            // no tint then - otherwise builds that do honour it would get the tint twice.
            const bool dwmBlur = want.mode == LookMode::Glass || want.mode == LookMode::Blur;
            const Look accent = !hookPaints ? want
                              : !dwmBlur ? Look{ LookMode::Clear, 0 }
                              : want.mode == LookMode::Blur ? Look{ LookMode::Blur, 0 }
                              : want;
            if (!bar.applied || !SameLook(want, bar.look) || !SameLook(accent, bar.accent))
            {
                static const wchar_t* names[] = { L"desktop", L"maximized", L"start" };
                Log(L"taskbar %p -> %s (mode %d, color %08X)", bar.hwnd, names[static_cast<int>(state)],
                    static_cast<int>(want.mode), static_cast<unsigned>(want.argb));
                bar.look = want;
                bar.accent = accent;
                bar.applied = true;
                ApplyAccent(bar.hwnd, accent);
                changed = true;
            }
        }

        if (hookPaints)
        {
            if (TapState* st = SharedState())
            {
                const int border = cfg.border ? 1 : 0;
                const int dock = cfg.dock ? 1 : 0;
                const int slideMs = cfg.taskbarSlide ? cfg.taskbarSlideMs : 0;
                bool differs = st->count != static_cast<int>(m_bars.size()) || st->border != border
                            || st->slideMs != slideMs || st->followWindows != (cfg.followWindows ? 1 : 0)
                            || st->dock != dock || st->dockScale != cfg.dockScale;
                int n = 0;
                for (const auto& bar : m_bars)
                {
                    if (n >= 8) break;
                    MONITORINFO mi{ sizeof(mi) };
                    GetMonitorInfoW(bar.monitor, &mi);
                    TapBar tb{ mi.rcMonitor, static_cast<int>(bar.look.mode), bar.look.argb };
                    const TapBar& old = st->bars[n];
                    if (!EqualRect(&old.monitor, &tb.monitor) || old.mode != tb.mode || old.argb != tb.argb) differs = true;
                    st->bars[n++] = tb;
                }
                st->count = n;
                st->border = border;
                st->dock = dock;
                st->dockScale = cfg.dockScale;
                st->slideMs = slideMs;
                st->followWindows = cfg.followWindows ? 1 : 0;
                if (differs || changed)
                {
                    InterlockedIncrement(&st->version);
                    SignalHook();
                }
            }
        }
    }

    void Taskbars::Reapply()
    {
        for (auto& bar : m_bars)
            if (bar.applied && IsWindow(bar.hwnd)) ApplyAccent(bar.hwnd, bar.accent);
    }

    void Taskbars::Restore()
    {
        for (auto& bar : m_bars)
        {
            if (IsWindow(bar.hwnd)) ResetAccent(bar.hwnd);
            bar.applied = false;
        }
    }
}
