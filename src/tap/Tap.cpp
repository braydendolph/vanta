// Vanta.Tap.dll - runs inside Explorer.
//
// On the Windows 11 XAML taskbar, Explorer draws its own background (rectangles named
// "BackgroundFill" and "BackgroundStroke" inside Taskbar.TaskbarBackground). The engine
// loads this DLL through Windows' XAML diagnostics interface (InitializeXamlDiagnosticsEx).
// We watch the taskbar's visual tree and repaint those rectangles ourselves:
//   Clear  -> fully transparent
//   Glass  -> transparent; the engine's DWM acrylic accent gives the faint blur
//   Blur   -> transparent; the engine's DWM acrylic accent carries blur + tint
//   Tint   -> plain colour
// and show or hide the thin border line. Each taskbar gets the look the engine picked for
// its monitor (shared memory "Vanta.Tap.State").
//
// While VantaEngine holds the "Vanta.Tap.Hold" mutex we stay in charge. The moment the
// engine pauses, quits or crashes we put Explorer's own brushes back, so the taskbar
// never gets stuck looking broken.
//
// This is an independent implementation of the technique popularised by TranslucentTB.

#include <functional>
#include <unknwn.h>
#include <windows.h>
#include <ocidl.h>
#include <xamlOM.h>
#include <dwmapi.h>
#include <shlobj.h>
#undef GetCurrentTime  // clashes with C++/WinRT

#include <winrt/base.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.Foundation.Numerics.h>
#include <winrt/Windows.System.h>
#include <winrt/Windows.UI.h>
#include <winrt/Windows.UI.Input.h>
#include <winrt/Windows.UI.Xaml.h>
#include <winrt/Windows.Storage.Streams.h>
#include <winrt/Windows.UI.Xaml.Automation.h>
#include <winrt/Windows.UI.Xaml.Automation.Peers.h>
#include <winrt/Windows.UI.Xaml.Controls.h>
#include <winrt/Windows.UI.Xaml.Data.h>
#include <winrt/Windows.UI.Xaml.Media.Imaging.h>
#include <winrt/Windows.UI.Xaml.Input.h>
#include <winrt/Windows.UI.Xaml.Media.h>
#include <winrt/Windows.UI.Xaml.Media.Animation.h>
#include <winrt/Windows.UI.Xaml.Shapes.h>
#include <winrt/Windows.UI.Xaml.Hosting.h>
#include <winrt/Windows.UI.Composition.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <limits>
#include <memory>
#include <mutex>
#include <string>
#include <unordered_map>
#include <utility>
#include <vector>

#include "TapShared.h"

#pragma comment(lib, "windowsapp")
#pragma comment(lib, "dwmapi")

namespace
{
    namespace wux = winrt::Windows::UI::Xaml;
    using winrt::Windows::UI::Xaml::UIElement;
    using winrt::Windows::UI::Xaml::Shapes::Shape;

    // ---------------------------------------------------------------- log

    void TapLog(const wchar_t* fmt, ...)
    {
        static std::atomic<int> lines{ 0 };
        if (++lines > 300) return;
        wchar_t msg[512];
        va_list args;
        va_start(args, fmt);
        _vsnwprintf_s(msg, _TRUNCATE, fmt, args);
        va_end(args);
        PWSTR local = nullptr;
        if (FAILED(SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &local))) return;
        std::wstring path = std::wstring(local) + L"\\Vanta\\tap.log";
        CoTaskMemFree(local);
        SYSTEMTIME t;
        GetLocalTime(&t);
        wchar_t line[600];
        swprintf_s(line, L"%02d:%02d:%02d.%03d  %s\r\n", t.wHour, t.wMinute, t.wSecond, t.wMilliseconds, msg);
        HANDLE f = CreateFileW(path.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_ALWAYS, 0, nullptr);
        if (f == INVALID_HANDLE_VALUE) return;
        char utf8[1200];
        int n = WideCharToMultiByte(CP_UTF8, 0, line, -1, utf8, sizeof(utf8), nullptr, nullptr);
        DWORD written = 0;
        if (n > 1) WriteFile(f, utf8, n - 1, &written, nullptr);
        CloseHandle(f);
    }

    // ---------------------------------------------------------------- state

    struct Fill
    {
        winrt::weak_ref<Shape> shape;
        winrt::weak_ref<wux::FrameworkElement> frame;   // the TaskbarFrame it sits in, for locating its monitor
        wux::Media::Brush original{ nullptr };
        wux::Media::Brush ours{ nullptr };          // the brush we assigned last (UI thread only)
    };

    struct Stroke
    {
        winrt::weak_ref<UIElement> element;
    };

    std::mutex g_lock;
    std::vector<Fill> g_fills;
    std::vector<Stroke> g_strokes;
    winrt::Windows::System::DispatcherQueue g_dispatcher{ nullptr };
    bool g_active = true;            // false once the engine lets go
    HANDLE g_loadedEvent = nullptr;
    HANDLE g_rehideEvent = nullptr;
    HANDLE g_applyEvent = nullptr;
    bool g_watcherStarted = false;
    bool g_painting = false;         // UI thread: we are assigning Fill ourselves
    std::vector<winrt::Windows::System::DispatcherQueueTimer> g_dumpTimers; // kept alive until they fire
    bool g_borderOn = false;         // UI thread: what ApplyAll last did with the border line

    TapState ReadState()
    {
        TapState copy{};
        if (HANDLE map = OpenFileMappingW(FILE_MAP_READ, FALSE, kTapStateMap))
        {
            // Map the whole section: an engine from an older build may have made it smaller
            // than today's TapState. Fields it doesn't have stay zero.
            if (auto* view = MapViewOfFile(map, FILE_MAP_READ, 0, 0, 0))
            {
                MEMORY_BASIC_INFORMATION mbi{};
                size_t size = VirtualQuery(view, &mbi, sizeof(mbi)) ? mbi.RegionSize : 0;
                memcpy(&copy, view, (std::min)(size, sizeof(TapState)));
                UnmapViewOfFile(view);
            }
            CloseHandle(map);
        }
        if (copy.count < 0 || copy.count > 8) copy.count = 0;
        return copy;
    }

    winrt::Windows::UI::Color ColorOf(DWORD argb)
    {
        return winrt::Windows::UI::ColorHelper::FromArgb(
            static_cast<uint8_t>(argb >> 24), static_cast<uint8_t>(argb >> 16),
            static_cast<uint8_t>(argb >> 8), static_cast<uint8_t>(argb));
    }

    // Why Glass/Blur are NOT painted with a XAML AcrylicBrush any more:
    // AcrylicBrush(HostBackdrop) samples the "host backdrop" DWM hands to the window. That
    // backdrop only exists while Explorer's own system backdrop is on; with our Clear accent it
    // is gone, and the moment the taskbar window gets activated (a click on it) XAML re-renders
    // the brush against an empty backdrop -> solid black, and it stays black.
    // So for Glass/Blur the blur comes from DWM instead: the engine gives those taskbars an
    // ACCENT_ENABLE_ACRYLICBLURBEHIND accent (re-asserted on activation and every second),
    // and here we just make Explorer's XAML fill see-through so that blur shows. A transparent
    // SolidColorBrush can never turn black, whatever happens to focus.
    // Blur's colour and strength: on current builds the blur itself comes from DWM's system
    // backdrop, which ignores the accent's tint colour. So the tint is painted here, as a
    // see-through SolidColorBrush (the chosen colour at the chosen strength) on top of the blur.
    // A SolidColorBrush never depends on the host backdrop, so it can't turn black either.
    wux::Media::Brush MakeBrush(int mode, DWORD argb)
    {
        using namespace wux::Media;
        switch (mode)
        {
        case TapTint:
        case TapBlur:
            return SolidColorBrush(ColorOf(argb));
        case TapGlass:
        case TapClear:
        default:
            return SolidColorBrush(winrt::Windows::UI::Colors::Transparent());
        }
    }

    // What we last painted, so a Fill change we did not make can be spotted and undone.
    struct Painted
    {
        int mode = -1;
        DWORD argb = 0;
    };

    // Which monitor's look applies to this taskbar? Find where it is on screen.
    const TapBar* BarFor(const Fill& fill, const TapState& state)
    {
        if (state.count <= 0) return nullptr;
        if (state.count == 1) return &state.bars[0];
        try
        {
            if (auto frame = fill.frame.get())
            {
                if (auto peer = wux::Automation::Peers::FrameworkElementAutomationPeer::CreatePeerForElement(frame))
                {
                    auto r = peer.GetBoundingRectangle();
                    // Match on the horizontal centre only: an auto-hidden taskbar slides down off
                    // its monitor, so its vertical centre is outside every monitor rectangle and
                    // the old point test fell back to the first taskbar's look.
                    const LONG cx = static_cast<LONG>(r.X + r.Width / 2);
                    const LONG cy = static_cast<LONG>(r.Y + r.Height / 2);
                    const TapBar* best = nullptr;
                    LONG bestDy = LONG_MAX;
                    for (int i = 0; i < state.count; ++i)
                    {
                        const RECT& m = state.bars[i].monitor;
                        if (cx < m.left || cx >= m.right) continue;
                        const LONG dy = cy < m.top ? m.top - cy : cy >= m.bottom ? cy - m.bottom + 1 : 0;
                        if (dy < bestDy) { bestDy = dy; best = &state.bars[i]; }
                    }
                    if (best) return best;
                }
            }
        }
        catch (...) {}
        return &state.bars[0];
    }

    BOOL CALLBACK SetTaskbarBorder(HWND hwnd, LPARAM lp)
    {
        wchar_t cls[64]{};
        GetClassNameW(hwnd, cls, 64);
        DWORD pid = 0;
        GetWindowThreadProcessId(hwnd, &pid);
        if (pid == GetCurrentProcessId() && (wcscmp(cls, L"Shell_TrayWnd") == 0 || wcscmp(cls, L"Shell_SecondaryTrayWnd") == 0))
        {
            // DWMWA_BORDER_COLOR (34): DWMWA_COLOR_NONE hides the window outline, DEFAULT restores it.
            COLORREF color = lp ? 0xFFFFFFFF : 0xFFFFFFFE;
            DwmSetWindowAttribute(hwnd, 34, &color, sizeof(color));
        }
        return TRUE;
    }

    // Glass/Blur blur: ask DWM for the acrylic "transient window" backdrop from inside Explorer,
    // since DWM may refuse this attribute when another process (the engine) sets it.
    struct BackdropArgs { const TapState* state; bool release; };
    BOOL CALLBACK SetTaskbarBackdrop(HWND hwnd, LPARAM lp)
    {
        wchar_t cls[64]{};
        GetClassNameW(hwnd, cls, 64);
        DWORD pid = 0;
        GetWindowThreadProcessId(hwnd, &pid);
        if (pid != GetCurrentProcessId() || (wcscmp(cls, L"Shell_TrayWnd") != 0 && wcscmp(cls, L"Shell_SecondaryTrayWnd") != 0))
            return TRUE;
        const auto* a = reinterpret_cast<const BackdropArgs*>(lp);
        int value = 0; // DWMSBT_AUTO
        if (!a->release && a->state)
        {
            MONITORINFO mi{ sizeof(mi) };
            GetMonitorInfoW(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), &mi);
            for (int i = 0; i < a->state->count && i < 8; ++i)
            {
                const TapBar& b = a->state->bars[i];
                if (EqualRect(&b.monitor, &mi.rcMonitor))
                {
                    if (b.mode == TapGlass || b.mode == TapBlur) value = 3; // DWMSBT_TRANSIENTWINDOW
                    break;
                }
            }
        }
        const HRESULT hr = DwmSetWindowAttribute(hwnd, 38 /* DWMWA_SYSTEMBACKDROP_TYPE */, &value, sizeof(value));
        static int logged = 0;
        if (logged < 12) { ++logged; TapLog(L"backdrop hwnd=%p type=%d hr=0x%08X", hwnd, value, static_cast<unsigned>(hr)); }
        return TRUE;
    }

    void RememberOurs(const Shape& shape, const wux::Media::Brush& brush)
    {
        std::lock_guard lock(g_lock);
        for (auto& f : g_fills)
            if (auto s = f.shape.get(); s && s == shape) f.ours = brush;
    }

    // Diagnostics: one dump per taskbar frame of what sits in its top few pixels (type, name,
    // position, size, opacity, colour), so a stray line can be traced to the element drawing it.
    void DumpFrameTop(const wux::FrameworkElement& frame)
    {
        using namespace wux::Media;
        int count = 0;
        std::function<void(const wux::DependencyObject&, int)> walk = [&](const wux::DependencyObject& node, int depth)
        {
            if (count > 120 || depth > 9) return;
            const int n = VisualTreeHelper::GetChildrenCount(node);
            for (int i = 0; i < n && count <= 120; ++i)
            {
                auto child = VisualTreeHelper::GetChild(node, i);
                auto fe = child.try_as<wux::FrameworkElement>();
                if (!fe) { walk(child, depth + 1); continue; }
                try
                {
                    auto p = fe.TransformToVisual(frame).TransformPoint({ 0, 0 });
                    const double h = fe.ActualHeight(), w = fe.ActualWidth();
                    // Only what reaches into the top 4 px of the frame and is wide (a line candidate).
                    if (p.Y <= 4 && w >= 200 && fe.Visibility() == wux::Visibility::Visible)
                    {
                        std::wstring color;
                        Brush brush{ nullptr };
                        if (auto sh = fe.try_as<Shape>()) brush = sh.Fill();
                        else if (auto b = fe.try_as<wux::Controls::Border>()) brush = b.Background();
                        else if (auto pn = fe.try_as<wux::Controls::Panel>()) brush = pn.Background();
                        if (auto sc = brush.try_as<SolidColorBrush>())
                        {
                            auto c = sc.Color();
                            wchar_t buf[24];
                            swprintf_s(buf, L"#%02X%02X%02X%02X", c.A, c.R, c.G, c.B);
                            color = buf;
                        }
                        else if (brush) color = std::wstring(winrt::get_class_name(brush));
                        ++count;
                        TapLog(L"  top: d=%d %s '%s' y=%.1f h=%.1f w=%.0f opacity=%.2f fill=%s", depth,
                               std::wstring(winrt::get_class_name(fe)).c_str(), std::wstring(fe.Name()).c_str(),
                               p.Y, h, w, fe.Opacity(), color.empty() ? L"-" : color.c_str());
                    }
                }
                catch (...) {}
                walk(child, depth + 1);
            }
        };
        try
        {
            TapLog(L"taskbar frame %.0fx%.0f - elements along its top edge:", frame.ActualWidth(), frame.ActualHeight());
            walk(frame, 0);
        }
        catch (...) {}
    }

    void ApplyAll();
    void QueueReapply();

    // Explorer re-assigns BackgroundFill on some state changes (activation, theme, hover).
    // When that happens while we are in charge, keep its new brush as the one to restore
    // later and put ours straight back.
    void OnFillChanged(const wux::DependencyObject& sender, const wux::DependencyProperty&)
    {
        if (g_painting) return;
        auto shape = sender.try_as<Shape>();
        if (!shape) return;
        bool reapply = false;
        {
            std::lock_guard lock(g_lock);
            if (!g_active) return;
            for (auto& f : g_fills)
            {
                auto s = f.shape.get();
                if (!s || s != shape || !f.ours) continue;
                auto current = shape.Fill();
                if (current == f.ours) continue;
                f.original = current;
                reapply = true;
            }
        }
        if (reapply)
        {
            static std::atomic<int> logged{ 0 };
            if (++logged <= 10) TapLog(L"Explorer replaced the taskbar background; painting it again");
        }
        if (!reapply) return;
        QueueReapply();
    }

    // Explorer's visual states can show the border line again (Opacity / Visibility) when a
    // window is maximized or the taskbar is activated. Hide it again while Border is off.
    void OnStrokeChanged(const wux::DependencyObject& sender, const wux::DependencyProperty&)
    {
        if (g_painting || g_borderOn) return;
        {
            std::lock_guard lock(g_lock);
            if (!g_active) return;
        }
        auto el = sender.try_as<UIElement>();
        if (!el) return;
        try
        {
            if (el.Visibility() == wux::Visibility::Collapsed && el.Opacity() == 0.0) return;
        }
        catch (...) { return; }
        static std::atomic<int> logged{ 0 };
        if (++logged <= 10) TapLog(L"Explorer showed the border line again; hiding it");
        QueueReapply();
    }

    // Re-applies our looks on the UI thread, at most 10 times a second (no tug-of-war with Explorer).
    void QueueReapply()
    {
        winrt::Windows::System::DispatcherQueue dq{ nullptr };
        {
            std::lock_guard lock(g_lock);
            dq = g_dispatcher;
        }

        // Guard against a tug-of-war with Explorer: at most 10 repaints per second. Changes
        // dropped by the limit are not lost: one trailing repaint runs when the window ends.
        static ULONGLONG windowStart = 0;
        static int inWindow = 0;
        // Leaked on purpose: no WinRT release from a static destructor while Explorer exits.
        struct TimerBox { winrt::Windows::System::DispatcherQueueTimer timer{ nullptr }; };
        static auto& trailing = (new TimerBox)->timer;
        const ULONGLONG now = GetTickCount64();
        if (now - windowStart > 1000) { windowStart = now; inWindow = 0; }
        if (++inWindow > 10)
        {
            try
            {
                if (dq && dq.HasThreadAccess())
                {
                    if (!trailing)
                    {
                        trailing = dq.CreateTimer();
                        trailing.IsRepeating(false);
                        trailing.Tick([](auto&&, auto&&) { ApplyAll(); });
                    }
                    if (!trailing.IsRunning())
                    {
                        trailing.Interval(std::chrono::milliseconds(static_cast<int64_t>(1000 - (std::min)(now - windowStart, 1000ULL)) + 50));
                        trailing.Start();
                    }
                }
            }
            catch (...) {}
            return;
        }

        // Not from inside Explorer's own property change: queue it on the UI thread.
        if (!dq || !dq.TryEnqueue([] { ApplyAll(); })) ApplyAll();
    }

    // ---------------------------------------------------------------- dock-style hover
    //
    // Optional: the taskbar's buttons (apps, plus Start / Task View / Search / Widgets) grow
    // under the pointer like the macOS Dock instead of showing Windows' hover highlight.
    //
    // - Magnification follows the pointer continuously: each icon's size comes from its distance
    //   to the pointer (raised-cosine falloff over two buttons), so neighbours swell smoothly.
    // - Scaling uses the UIElement.Scale facade with a ScaleTransition: XAML's own implicit
    //   animation, which retargets from wherever the icon is mid-flight, so moving across icons
    //   never jitters. If an element refuses the facade we fall back to a storyboard on a
    //   ScaleTransform added after Explorer's own transform.
    // - App icons are small bitmaps; scaled up they'd blur. While an icon is magnified we swap
    //   in a bitmap of the same app icon rendered at the magnified pixel size (shell:AppsFolder
    //   item -> IShellItemImageFactory, on a worker thread, cached per app and size).
    // - The hover highlight ("BackgroundElement") is faded out while hovered.
    // Everything is put back when the setting goes off or the engine lets go. A button's state
    // is touched only on its own UI thread.

    bool IsDockType(const std::wstring& type)
    {
        return type == L"Taskbar.TaskListButton" || type == L"Taskbar.ExperienceToggleButton" ||
               type == L"Taskbar.AugmentedEntryPointButton" || type == L"Taskbar.SearchBoxButton";
    }

    struct DockButton
    {
        InstanceHandle handle = 0;
        std::wstring type;
        winrt::weak_ref<wux::FrameworkElement> button;
        winrt::weak_ref<wux::FrameworkElement> frame;           // TaskbarFrame: buttons on one taskbar
        winrt::Windows::System::DispatcherQueue dq{ nullptr };

        // Only while the dock is on.
        bool hooked = false;
        // Boxed once, so RemoveHandler gets the very object AddHandler did.
        winrt::Windows::Foundation::IInspectable onEnter{ nullptr }, onMove{ nullptr }, onLeave{ nullptr };
        bool hovered = false;
        double current = 1.0;
        double centerX = 0;                                      // in frame coordinates, refreshed on entering the row

        winrt::weak_ref<wux::UIElement> target;                // element we scale
        bool facade = false;                                     // UIElement.Scale + ScaleTransition
        winrt::Windows::Foundation::Numerics::float3 originalScale{ 1, 1, 1 };
        winrt::Windows::Foundation::Numerics::float3 originalCenter{ 0, 0, 0 };
        wux::Vector3Transition originalTransition{ nullptr };
        // Storyboard fallback.
        wux::Media::ScaleTransform scale{ nullptr };
        wux::Media::Transform applied{ nullptr };               // scale, or group(original, scale)
        wux::Media::Transform originalTransform{ nullptr };
        wux::Media::Animation::Storyboard story{ nullptr };
        wux::Media::Animation::DoubleAnimation animX{ nullptr }, animY{ nullptr };

        // Crisp icon while magnified.
        std::wstring appId;                                      // from the button's AutomationId
        winrt::weak_ref<wux::Controls::Image> image;
        wux::Media::ImageSource ourSource{ nullptr };
        int ourPixels = 0;
        winrt::Windows::Foundation::IInspectable savedSource{ nullptr }, savedWidth{ nullptr }, savedHeight{ nullptr };
        wux::Data::BindingBase savedBinding{ nullptr };

        winrt::weak_ref<wux::UIElement> highlight;
        winrt::Windows::Foundation::IInspectable highlightLocal{ nullptr };   // its local Opacity (or UnsetValue)
        bool highlightHidden = false;
        winrt::Windows::System::DispatcherQueueTimer settleTimer{ nullptr };  // highlight + icon source back
    };

    std::vector<std::shared_ptr<DockButton>> g_dock;   // guarded by g_lock
    std::atomic<bool> g_dockOn{ false };
    std::atomic<int> g_dockScale{ 125 };

    // Hi-res icons, per app id and pixel size. UI thread only.
    std::unordered_map<std::wstring, wux::Media::ImageSource> g_iconCache;
    std::unordered_map<std::wstring, bool> g_iconPending;   // key -> fetch in flight (false = failed, don't retry)

    std::vector<std::shared_ptr<DockButton>> DockSnapshot()
    {
        std::lock_guard lock(g_lock);
        return g_dock;
    }

    wux::FrameworkElement FindNamed(const wux::DependencyObject& root, const wchar_t* name, int depth)
    {
        if (!root || depth < 0) return nullptr;
        const int n = wux::Media::VisualTreeHelper::GetChildrenCount(root);
        for (int i = 0; i < n; ++i)
        {
            auto child = wux::Media::VisualTreeHelper::GetChild(root, i);
            if (auto fe = child.try_as<wux::FrameworkElement>())
                if (fe.Name() == name) return fe;
        }
        for (int i = 0; i < n; ++i)
            if (auto found = FindNamed(wux::Media::VisualTreeHelper::GetChild(root, i), name, depth - 1)) return found;
        return nullptr;
    }

    // For system buttons without an "Icon" element: the first thing that looks like an icon.
    wux::UIElement FindIconLike(const wux::DependencyObject& root, int depth)
    {
        if (!root || depth < 0) return nullptr;
        const int n = wux::Media::VisualTreeHelper::GetChildrenCount(root);
        for (int i = 0; i < n; ++i)
        {
            auto child = wux::Media::VisualTreeHelper::GetChild(root, i);
            if (auto fe = child.try_as<wux::FrameworkElement>())
            {
                if (fe.Name() == L"BackgroundElement") continue;
                const std::wstring cls(winrt::get_class_name(fe));
                if (cls.find(L"AnimatedVisualPlayer") != std::wstring::npos || cls.find(L"AnimatedIcon") != std::wstring::npos ||
                    cls == L"Windows.UI.Xaml.Controls.Image" || cls == L"Windows.UI.Xaml.Controls.FontIcon" ||
                    cls == L"Windows.UI.Xaml.Controls.BitmapIcon" || cls == L"Windows.UI.Xaml.Controls.ImageIcon" ||
                    cls == L"Windows.UI.Xaml.Controls.PathIcon" || cls == L"Windows.UI.Xaml.Controls.Viewbox")
                    return fe;
            }
        }
        for (int i = 0; i < n; ++i)
        {
            auto child = wux::Media::VisualTreeHelper::GetChild(root, i);
            if (auto fe = child.try_as<wux::FrameworkElement>(); fe && fe.Name() == L"BackgroundElement") continue;
            if (auto found = FindIconLike(child, depth - 1)) return found;
        }
        return nullptr;
    }

    // For debugging on new Windows builds: what's inside a taskbar button.
    void DumpTree(const wux::DependencyObject& node, int depth, int maxDepth)
    {
        if (!node || depth > maxDepth) return;
        std::wstring type(winrt::get_class_name(node));
        std::wstring name;
        if (auto fe = node.try_as<wux::FrameworkElement>()) name = fe.Name();
        TapLog(L"  dock tree %*s%s \"%s\"", depth * 2, L"", type.c_str(), name.c_str());
        const int n = wux::Media::VisualTreeHelper::GetChildrenCount(node);
        for (int i = 0; i < n; ++i) DumpTree(wux::Media::VisualTreeHelper::GetChild(node, i), depth + 1, maxDepth);
    }

    void DumpOncePerType(const DockButton& b, const wux::FrameworkElement& button)
    {
        static std::vector<std::wstring> dumped;   // UI thread
        if (std::find(dumped.begin(), dumped.end(), b.type) != dumped.end() || dumped.size() > 8) return;
        dumped.push_back(b.type);
        TapLog(L"dock: %s \"%s\" automationId=\"%s\" %.0fx%.0f", b.type.c_str(),
               std::wstring(wux::Automation::AutomationProperties::GetName(button)).c_str(),
               std::wstring(wux::Automation::AutomationProperties::GetAutomationId(button)).c_str(),
               button.ActualWidth(), button.ActualHeight());
        DumpTree(button, 0, 7);
    }

    // ---- crisp icons ----

    std::wstring IconKey(const std::wstring& appId, int pixels)
    {
        return appId + L"|" + std::to_wstring(pixels);
    }

    struct IconJob
    {
        std::wstring appId;
        int pixels;
        winrt::Windows::System::DispatcherQueue dq{ nullptr };
    };

    void OnIconReady(const std::wstring& appId, int pixels, std::vector<uint8_t> bgra, int w, int h, HRESULT hr);

    // Worker thread: render the app's icon at `pixels` through the shell (same icon Start shows).
    void CALLBACK FetchIcon(PTP_CALLBACK_INSTANCE, void* ctx)
    {
        std::unique_ptr<IconJob> job(static_cast<IconJob*>(ctx));
        const HRESULT init = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        std::vector<uint8_t> bgra;
        int w = 0, h = 0;
        HRESULT hr = E_FAIL;
        const std::wstring path = L"shell:AppsFolder\\" + job->appId;
        IShellItemImageFactory* factory = nullptr;
        hr = SHCreateItemFromParsingName(path.c_str(), nullptr, IID_PPV_ARGS(&factory));
        if (SUCCEEDED(hr))
        {
            HBITMAP bmp = nullptr;
            hr = factory->GetImage(SIZE{ job->pixels, job->pixels }, SIIGBF_ICONONLY, &bmp);
            if (SUCCEEDED(hr) && bmp)
            {
                BITMAP bm{};
                GetObjectW(bmp, sizeof(bm), &bm);
                w = bm.bmWidth;
                h = bm.bmHeight;
                if (w > 0 && h > 0 && w <= 512 && h <= 512)
                {
                    BITMAPINFO bi{};
                    bi.bmiHeader.biSize = sizeof(bi.bmiHeader);
                    bi.bmiHeader.biWidth = w;
                    bi.bmiHeader.biHeight = -h;   // top-down
                    bi.bmiHeader.biPlanes = 1;
                    bi.bmiHeader.biBitCount = 32;
                    bi.bmiHeader.biCompression = BI_RGB;
                    bgra.resize(static_cast<size_t>(w) * h * 4);
                    HDC dc = GetDC(nullptr);
                    const int rows = GetDIBits(dc, bmp, 0, h, bgra.data(), &bi, DIB_RGB_COLORS);
                    ReleaseDC(nullptr, dc);
                    if (rows != h) { bgra.clear(); hr = E_FAIL; }
                }
                else hr = E_UNEXPECTED;
                DeleteObject(bmp);
            }
            factory->Release();
        }
        if (SUCCEEDED(init)) CoUninitialize();

        if (!bgra.empty())
        {
            // XAML wants premultiplied BGRA. Icons without alpha come back with alpha 0: make them
            // opaque. Straight-alpha data (a colour above its alpha) gets premultiplied.
            bool anyAlpha = false, straight = false;
            for (size_t i = 0; i < bgra.size(); i += 4)
            {
                const uint8_t a = bgra[i + 3];
                if (a) anyAlpha = true;
                if (bgra[i] > a || bgra[i + 1] > a || bgra[i + 2] > a) straight = true;
            }
            for (size_t i = 0; i < bgra.size(); i += 4)
            {
                if (!anyAlpha) { bgra[i + 3] = 255; continue; }
                if (straight)
                {
                    const unsigned a = bgra[i + 3];
                    for (int c = 0; c < 3; ++c) bgra[i + c] = static_cast<uint8_t>((bgra[i + c] * a + 127) / 255);
                }
            }
        }
        auto dq = job->dq;
        auto appId = job->appId;
        const int pixels = job->pixels;
        dq.TryEnqueue([appId, pixels, bgra = std::move(bgra), w, h, hr]() mutable {
            try { OnIconReady(appId, pixels, std::move(bgra), w, h, hr); } catch (...) {}
        });
    }

    // The pixel size an icon needs at full magnification (rounded up so sizes share cache entries).
    int WantedPixels(const wux::FrameworkElement& image)
    {
        double raster = 1.0;
        try { if (auto root = image.XamlRoot()) raster = root.RasterizationScale(); } catch (...) {}
        const double want = (std::max)(16.0, image.ActualWidth()) * raster * (g_dockScale.load() / 100.0);
        int px = static_cast<int>(std::ceil(want / 16.0)) * 16;
        return (std::clamp)(px, 32, 256);
    }

    void RequestIcon(const DockButton& b, int pixels)
    {
        if (b.appId.empty() || !b.dq) return;
        const auto key = IconKey(b.appId, pixels);
        if (g_iconCache.count(key) || g_iconPending.count(key)) return;
        g_iconPending[key] = true;
        auto* job = new IconJob{ b.appId, pixels, b.dq };
        if (!TrySubmitThreadpoolCallback(FetchIcon, job, nullptr)) { delete job; g_iconPending.erase(key); }
    }

    void RestoreSource(DockButton& b)
    {
        auto img = b.image.get();
        if (img && b.ourSource && img.Source() == b.ourSource)
        {
            if (b.savedBinding) img.SetBinding(wux::Controls::Image::SourceProperty(), b.savedBinding);
            else if (!b.savedSource || b.savedSource == wux::DependencyProperty::UnsetValue())
                img.ClearValue(wux::Controls::Image::SourceProperty());
            else img.SetValue(wux::Controls::Image::SourceProperty(), b.savedSource);

            for (auto [prop, saved] : { std::pair{ wux::FrameworkElement::WidthProperty(), b.savedWidth },
                                        std::pair{ wux::FrameworkElement::HeightProperty(), b.savedHeight } })
            {
                if (!saved || saved == wux::DependencyProperty::UnsetValue()) img.ClearValue(prop);
                else img.SetValue(prop, saved);
            }
        }
        // If Explorer put a new icon in meanwhile, that one stays: nothing to restore.
        b.ourSource = nullptr;
        b.ourPixels = 0;
        b.savedSource = b.savedWidth = b.savedHeight = nullptr;
        b.savedBinding = nullptr;
    }

    void ApplySource(DockButton& b, const wux::Media::ImageSource& source, int pixels)
    {
        auto img = b.image.get();
        if (!img || !source) return;
        if (b.ourSource && img.Source() == b.ourSource)
        {
            if (b.ourPixels >= pixels) return;
            img.Source(source);   // a sharper one for the same slot
            b.ourSource = source;
            b.ourPixels = pixels;
            return;
        }
        const double w = img.ActualWidth(), h = img.ActualHeight();
        if (w <= 0 || h <= 0) return;
        if (img.Stretch() == wux::Media::Stretch::None)
        {
            // A bigger bitmap would be drawn at its own size, not fitted: keep Explorer's.
            static int logged = 0;
            if (logged++ < 1) TapLog(L"dock: icon Image has Stretch=None, keeping Explorer's bitmap");
            return;
        }
        b.savedBinding = nullptr;
        b.savedSource = img.ReadLocalValue(wux::Controls::Image::SourceProperty());
        if (auto expr = b.savedSource.try_as<wux::Data::BindingExpression>()) b.savedBinding = expr.ParentBinding();
        // Pin the layout size first, so a bigger bitmap can't make the icon itself bigger.
        b.savedWidth = img.ReadLocalValue(wux::FrameworkElement::WidthProperty());
        b.savedHeight = img.ReadLocalValue(wux::FrameworkElement::HeightProperty());
        img.Width(w);
        img.Height(h);
        img.Source(source);
        b.ourSource = source;
        b.ourPixels = pixels;
    }

    // Before magnifying: make sure the icon has (or soon gets) a bitmap big enough to stay sharp.
    void EnsureCrisp(DockButton& b)
    {
        auto img = b.image.get();
        if (!img || b.appId.empty()) return;
        const int pixels = WantedPixels(img);
        if (b.ourSource && img.Source() == b.ourSource && b.ourPixels >= pixels) return;
        auto it = g_iconCache.find(IconKey(b.appId, pixels));
        if (it != g_iconCache.end()) ApplySource(b, it->second, pixels);
        else RequestIcon(b, pixels);
    }

    void OnIconReady(const std::wstring& appId, int pixels, std::vector<uint8_t> bgra, int w, int h, HRESULT hr)
    {
        const auto key = IconKey(appId, pixels);
        if (bgra.empty())
        {
            g_iconPending[key] = false;   // remembered as failed: no retry storm
            static int logged = 0;
            if (logged++ < 6) TapLog(L"dock: no hi-res icon for \"%s\" (0x%08X); it keeps Explorer's bitmap", appId.c_str(), static_cast<unsigned>(hr));
            return;
        }
        wux::Media::Imaging::WriteableBitmap bmp(w, h);
        auto buffer = bmp.PixelBuffer();
        if (buffer.Capacity() < bgra.size()) return;
        memcpy(buffer.data(), bgra.data(), bgra.size());
        buffer.Length(static_cast<uint32_t>(bgra.size()));
        bmp.Invalidate();
        g_iconCache.insert_or_assign(key, bmp);
        g_iconPending.erase(key);
        static int logged = 0;
        if (logged++ < 6) TapLog(L"dock: hi-res icon %dx%d for \"%s\"", w, h, appId.c_str());

        // Anyone already magnified gets it straight away.
        for (auto& b : DockSnapshot())
        {
            if (!b->hooked || b->appId != appId || b->current <= 1.001 || !b->dq || !b->dq.HasThreadAccess()) continue;
            if (auto img = b->image.get(); img && WantedPixels(img) <= pixels) ApplySource(*b, bmp, pixels);
        }
    }

    // ---- scaling ----

    // Finds what to scale and gets it ready (once per element).
    bool EnsureTarget(DockButton& b, const wux::FrameworkElement& button)
    {
        if (auto t = b.target.get())
        {
            if (b.facade) return true;
            if (b.applied && t.RenderTransform() == b.applied) return true;
        }
        DumpOncePerType(b, button);

        wux::UIElement target{ nullptr };
        auto icon = FindNamed(button, L"Icon", 8);
        if (icon) target = icon.try_as<wux::UIElement>();
        if (!target) target = FindIconLike(button, 8);
        if (!target)
        {
            if (auto panel = FindNamed(button, L"ExperienceToggleButtonRootPanel", 3)) target = panel;
            else if (wux::Media::VisualTreeHelper::GetChildrenCount(button) > 0)
                target = wux::Media::VisualTreeHelper::GetChild(button, 0).try_as<wux::UIElement>();
        }
        if (!target) return false;
        b.image = nullptr;
        if (auto img = target.try_as<wux::Controls::Image>()) b.image = winrt::make_weak(img);

        static int describe = 0;
        if (describe++ < 4)
        {
            const auto s = target.Scale();
            const auto rt = target.RenderTransform();
            TapLog(L"dock: %s scales %s (scale %.2f, transform %s, transition %s)", b.type.c_str(),
                   std::wstring(winrt::get_class_name(target)).c_str(), s.x,
                   rt ? std::wstring(winrt::get_class_name(rt)).c_str() : L"none",
                   target.ScaleTransition() ? L"yes" : L"no");
        }

        // Preferred: the Scale facade with XAML's implicit ScaleTransition.
        try
        {
            b.originalScale = target.Scale();
            b.originalCenter = target.CenterPoint();
            b.originalTransition = target.ScaleTransition();
            wux::Vector3Transition transition;
            transition.Duration(std::chrono::milliseconds(170));
            target.ScaleTransition(transition);
            b.target = winrt::make_weak(target);
            b.facade = true;
            b.current = 1.0;
            return true;
        }
        catch (...)
        {
            static int logged = 0;
            if (logged++ < 2) TapLog(L"dock: Scale facade refused (0x%08X), using a storyboard", static_cast<unsigned>(winrt::to_hresult()));
            try { if (b.originalTransition || target.ScaleTransition()) target.ScaleTransition(b.originalTransition); } catch (...) {}
        }

        // Fallback: a ScaleTransform after Explorer's own transform, around the bottom centre.
        b.facade = false;
        b.scale = wux::Media::ScaleTransform();
        b.originalTransform = target.RenderTransform();
        const auto origin = target.RenderTransformOrigin();
        if (auto fe = target.try_as<wux::FrameworkElement>())
        {
            const double w = fe.ActualWidth(), h = fe.ActualHeight();
            b.scale.CenterX(w / 2 - origin.X * w);
            b.scale.CenterY(h - origin.Y * h);
        }
        if (b.originalTransform)
        {
            wux::Media::TransformGroup group;
            group.Children().Append(b.originalTransform);
            group.Children().Append(b.scale);
            b.applied = group;
        }
        else b.applied = b.scale;
        target.RenderTransform(b.applied);
        b.target = winrt::make_weak(target);
        b.current = 1.0;
        b.story = nullptr;
        b.animX = b.animY = nullptr;
        return true;
    }

    void StartSettle(const std::shared_ptr<DockButton>& b);

    void Animate(const std::shared_ptr<DockButton>& bp, const wux::FrameworkElement& button, double to)
    {
        using namespace wux::Media::Animation;
        DockButton& b = *bp;
        if (std::fabs(to - b.current) < 0.004) return;
        if (!EnsureTarget(b, button)) return;
        b.current = to;
        if (to > 1.001) EnsureCrisp(b);
        else StartSettle(bp);   // back to normal size: Explorer's own bitmap returns once it has shrunk

        auto target = b.target.get();
        if (!target) return;
        if (b.facade)
        {
            // Bottom centre, so the icon rises out of the bar. Cheap to refresh every time.
            if (auto fe = target.try_as<wux::FrameworkElement>())
                target.CenterPoint({ static_cast<float>(fe.ActualWidth() / 2), static_cast<float>(fe.ActualHeight()), 0.0f });
            const float s = static_cast<float>(to);
            target.Scale({ b.originalScale.x * s, b.originalScale.y * s, b.originalScale.z });
            return;
        }

        if (!b.story)
        {
            b.story = Storyboard();
            for (auto* slot : { &b.animX, &b.animY })
            {
                DoubleAnimation anim;
                anim.Duration(wux::DurationHelper::FromTimeSpan(std::chrono::milliseconds(170)));
                CubicEase ease;
                ease.EasingMode(EasingMode::EaseOut);
                anim.EasingFunction(ease);
                Storyboard::SetTarget(anim, b.scale);
                Storyboard::SetTargetProperty(anim, slot == &b.animX ? L"ScaleX" : L"ScaleY");
                b.story.Children().Append(anim);
                *slot = anim;
            }
        }
        else
        {
            const double x = b.scale.ScaleX(), y = b.scale.ScaleY();
            b.story.Stop();
            b.scale.ScaleX(x);
            b.scale.ScaleY(y);
        }
        b.animX.To(winrt::Windows::Foundation::IReference<double>(to));
        b.animY.To(winrt::Windows::Foundation::IReference<double>(to));
        b.story.Begin();
    }

    void HideHighlight(DockButton& b, const wux::FrameworkElement& button)
    {
        if (b.highlightHidden) return;
        auto hl = b.highlight.get();
        if (!hl)
        {
            hl = FindNamed(button, L"BackgroundElement", 8);
            if (!hl) return;
            b.highlight = winrt::make_weak(hl);
        }
        b.highlightLocal = hl.ReadLocalValue(wux::UIElement::OpacityProperty());
        hl.Opacity(0.0);
        b.highlightHidden = true;
    }

    void ShowHighlight(DockButton& b)
    {
        if (!b.highlightHidden) return;
        b.highlightHidden = false;
        if (auto hl = b.highlight.get())
        {
            // Put back exactly what was there: no local value, or the one Explorer had set.
            if (!b.highlightLocal || b.highlightLocal == wux::DependencyProperty::UnsetValue())
                hl.ClearValue(wux::UIElement::OpacityProperty());
            else
                hl.SetValue(wux::UIElement::OpacityProperty(), b.highlightLocal);
        }
        b.highlightLocal = nullptr;
    }

    // A moment after a button is left / shrinks: show its highlight again and hand the icon
    // bitmap back, once the highlight's own fade-out and our shrink have finished unseen.
    void StartSettle(const std::shared_ptr<DockButton>& b)
    {
        try
        {
            if (!b->settleTimer)
            {
                b->settleTimer = b->dq.CreateTimer();
                b->settleTimer.Interval(std::chrono::milliseconds(260));
                b->settleTimer.IsRepeating(false);
                std::weak_ptr<DockButton> weak = b;
                b->settleTimer.Tick([weak](auto&&, auto&&) {
                    auto self = weak.lock();
                    if (!self) return;
                    try
                    {
                        if (!self->hovered) ShowHighlight(*self);
                        if (self->current <= 1.001) RestoreSource(*self);
                    }
                    catch (...) {}
                });
            }
            b->settleTimer.Stop();
            b->settleTimer.Start();
        }
        catch (...) {}
    }

    // Every button on one taskbar takes its size from its distance to the pointer
    // (pointerX in frame coordinates; NaN = the pointer has left the row).
    void UpdateRow(const wux::FrameworkElement& frame, double pointerX, double unit)
    {
        const double peak = g_dockScale.load() / 100.0;
        constexpr double kReach = 2.0;           // buttons: the swell fades out two icons away
        constexpr double kPi = 3.14159265358979;
        for (auto& b : DockSnapshot())
        {
            if (!b->hooked || b->frame.get() != frame || !b->dq || !b->dq.HasThreadAccess()) continue;
            auto el = b->button.get();
            if (!el) continue;
            double to = 1.0;
            const double w = el.ActualWidth(), h = el.ActualHeight();
            // Wide buttons (search box, widgets with text) keep their size.
            if (!std::isnan(pointerX) && w > 0 && h > 0 && w <= h * 1.6)
            {
                const double d = std::fabs(pointerX - b->centerX) / (std::max)(1.0, unit);
                if (d < kReach) to = 1.0 + (peak - 1.0) * 0.5 * (1.0 + std::cos(kPi * d / kReach));
            }
            try { Animate(b, el, to); } catch (...) {}
        }
    }

    // Row geometry, measured once when the pointer comes onto a taskbar (not on every move).
    double MeasureRow(const wux::FrameworkElement& frame, const std::shared_ptr<DockButton>& under)
    {
        double unit = 44;
        for (auto& b : DockSnapshot())
        {
            if (!b->hooked || b->frame.get() != frame || !b->dq || !b->dq.HasThreadAccess()) continue;
            auto el = b->button.get();
            if (!el) continue;
            try
            {
                b->centerX = el.TransformToVisual(frame).TransformPoint({ static_cast<float>(el.ActualWidth() / 2), 0 }).X;
                if (b == under) unit = el.ActualWidth();
                // Warm the hi-res icon cache before anything is magnified.
                if (auto img = b->image.get()) RequestIcon(*b, WantedPixels(img));
            }
            catch (...) {}
        }
        return unit;
    }

    struct RowPointer
    {
        winrt::weak_ref<wux::FrameworkElement> frame;
        double x = 0;
        double unit = 44;
    };
    RowPointer t_row;   // the pointer on the taskbar row (UI thread only)

    double PointerX(const wux::FrameworkElement& frame, const wux::Input::PointerRoutedEventArgs& args)
    {
        return args.GetCurrentPoint(frame).Position().X;
    }

    void OnDockEnter(const std::shared_ptr<DockButton>& b, const wux::Input::PointerRoutedEventArgs& args)
    {
        if (!b->hooked) return;
        try
        {
            auto frame = b->frame.get();
            auto el = b->button.get();
            if (!el) return;
            const bool wasHovered = b->hovered;
            b->hovered = true;
            // One pointer: if another button on this taskbar missed its exit, it isn't hovered any more.
            bool rowActive = false;
            for (auto& other : DockSnapshot())
            {
                if (other == b || other->frame.get() != frame || !other->dq || !other->dq.HasThreadAccess()) continue;
                if (other->current > 1.001) rowActive = true;
                if (!other->hovered) continue;
                other->hovered = false;
                StartSettle(other);
            }
            if (!wasHovered && b->settleTimer) b->settleTimer.Stop();
            HideHighlight(*b, el);
            if (!rowActive || t_row.frame.get() != frame) t_row.unit = MeasureRow(frame, b);
            t_row.frame = frame ? winrt::make_weak(frame) : winrt::weak_ref<wux::FrameworkElement>{};
            t_row.x = PointerX(frame, args);
            UpdateRow(frame, t_row.x, t_row.unit);
        }
        catch (...) {}
    }

    void OnDockMove(const std::shared_ptr<DockButton>& b, const wux::Input::PointerRoutedEventArgs& args)
    {
        if (!b->hooked) return;
        if (!b->hovered) { OnDockEnter(b, args); return; }
        try
        {
            auto frame = b->frame.get();
            const double x = PointerX(frame, args);
            if (std::fabs(x - t_row.x) < 1.0) return;   // sub-pixel jiggle: nothing to do
            t_row.x = x;
            UpdateRow(frame, x, t_row.unit);
        }
        catch (...) {}
    }

    void OnDockExit(const std::shared_ptr<DockButton>& b, const wux::Input::PointerRoutedEventArgs& args)
    {
        if (!b->hovered) return;
        // Exits bubble up from the icon and other parts inside the button, and capture is lost on
        // every click: only count it as leaving when the pointer is really outside the button.
        try
        {
            if (auto el = b->button.get())
            {
                auto p = args.GetCurrentPoint(el).Position();
                if (p.X > 0.5f && p.Y > 0.5f && p.X < el.ActualWidth() - 0.5 && p.Y < el.ActualHeight() - 0.5) return;
            }
        }
        catch (...) {}
        b->hovered = false;
        if (!b->hooked) return;
        StartSettle(b);
        // Moving straight onto the next button fires its Enter right after this Exit; only when no
        // button on the taskbar is under the pointer any more does the row settle back.
        std::weak_ptr<DockButton> weak = b;
        b->dq.TryEnqueue(winrt::Windows::System::DispatcherQueuePriority::Low, [weak] {
            auto self = weak.lock();
            if (!self || !self->hooked) return;
            try
            {
                auto frame = self->frame.get();
                for (auto& other : DockSnapshot())
                    if (other->hovered && other->frame.get() == frame) return;
                UpdateRow(frame, std::numeric_limits<double>::quiet_NaN(), t_row.unit);
            }
            catch (...) {}
        });
    }

    void HookButton(const std::shared_ptr<DockButton>& b)
    {
        if (b->hooked) return;
        auto el = b->button.get();
        if (!el) return;
        std::weak_ptr<DockButton> weak = b;
        using Args = wux::Input::PointerRoutedEventArgs;
        b->onEnter = winrt::box_value(wux::Input::PointerEventHandler(
            [weak](auto&&, Args const& args) { if (auto self = weak.lock()) OnDockEnter(self, args); }));
        b->onMove = winrt::box_value(wux::Input::PointerEventHandler(
            [weak](auto&&, Args const& args) { if (auto self = weak.lock()) OnDockMove(self, args); }));
        b->onLeave = winrt::box_value(wux::Input::PointerEventHandler(
            [weak](auto&&, Args const& args) { if (auto self = weak.lock()) OnDockExit(self, args); }));
        // handledEventsToo: the button's own template may mark pointer events handled.
        el.AddHandler(wux::UIElement::PointerEnteredEvent(), b->onEnter, true);
        el.AddHandler(wux::UIElement::PointerMovedEvent(), b->onMove, true);
        el.AddHandler(wux::UIElement::PointerExitedEvent(), b->onLeave, true);
        el.AddHandler(wux::UIElement::PointerCanceledEvent(), b->onLeave, true);
        el.AddHandler(wux::UIElement::PointerCaptureLostEvent(), b->onLeave, true);
        if (b->appId.empty())
        {
            // Windows 11 names taskbar app buttons "Appid: <AppUserModelID>" for UI Automation.
            std::wstring id(wux::Automation::AutomationProperties::GetAutomationId(el));
            if (id.rfind(L"Appid: ", 0) == 0) b->appId = id.substr(7);
            static int logged = 0;
            if (b->type == L"Taskbar.TaskListButton" && logged++ < 4)
                TapLog(L"dock: app button automationId=\"%s\"%s", id.c_str(), b->appId.empty() ? L" (no app id: icon stays Explorer's bitmap)" : L"");
        }
        b->hooked = true;
        b->hovered = false;
    }

    void UnhookButton(DockButton& b)
    {
        if (!b.hooked) return;
        b.hooked = false;
        b.hovered = false;
        if (auto el = b.button.get())
        {
            try
            {
                el.RemoveHandler(wux::UIElement::PointerEnteredEvent(), b.onEnter);
                el.RemoveHandler(wux::UIElement::PointerMovedEvent(), b.onMove);
                el.RemoveHandler(wux::UIElement::PointerExitedEvent(), b.onLeave);
                el.RemoveHandler(wux::UIElement::PointerCanceledEvent(), b.onLeave);
                el.RemoveHandler(wux::UIElement::PointerCaptureLostEvent(), b.onLeave);
            }
            catch (...) {}
        }
        b.onEnter = b.onMove = b.onLeave = nullptr;
        try { if (b.settleTimer) b.settleTimer.Stop(); } catch (...) {}
        b.settleTimer = nullptr;
        try { if (b.story) b.story.Stop(); } catch (...) {}
        b.story = nullptr;
        b.animX = b.animY = nullptr;
        if (auto t = b.target.get())
        {
            try
            {
                if (b.facade)
                {
                    t.ScaleTransition(b.originalTransition);   // no animation on the way out
                    t.Scale(b.originalScale);
                    t.CenterPoint(b.originalCenter);
                }
                else if (t.RenderTransform() == b.applied)
                {
                    // Take Explorer's transform out of our group before handing it back.
                    if (auto g = b.applied.try_as<wux::Media::TransformGroup>()) g.Children().Clear();
                    t.RenderTransform(b.originalTransform);
                }
            }
            catch (...) {}
        }
        try { RestoreSource(b); } catch (...) {}
        b.target = nullptr;
        b.facade = false;
        b.originalTransition = nullptr;
        b.scale = nullptr;
        b.applied = nullptr;
        b.originalTransform = nullptr;
        b.current = 1.0;
        try { ShowHighlight(b); } catch (...) {}
    }

    // On the button's own thread: hook or unhook it to match the setting.
    void SyncButton(const std::shared_ptr<DockButton>& b)
    {
        try
        {
            if (g_dockOn.load()) HookButton(b);
            else UnhookButton(*b);
        }
        catch (...) {}
    }

    void ApplyDock(bool on, int scale)
    {
        const bool was = g_dockOn.exchange(on);
        g_dockScale.store(scale);   // a new size applies from the next hover
        if (was != on) TapLog(L"dock-style hover %s (%d%%)", on ? L"on" : L"off", scale);
        for (auto& b : DockSnapshot())
        {
            if (!b->dq) continue;
            if (b->dq.HasThreadAccess()) SyncButton(b);
            else b->dq.TryEnqueue([b] { SyncButton(b); });
        }
    }

    void TrackDockButton(InstanceHandle handle, const std::wstring& type, const wux::FrameworkElement& button, const wux::FrameworkElement& frame)
    {
        auto b = std::make_shared<DockButton>();
        b->handle = handle;
        b->type = type;
        b->button = winrt::make_weak(button);
        if (frame) b->frame = winrt::make_weak(frame);
        b->dq = winrt::Windows::System::DispatcherQueue::GetForCurrentThread();
        size_t count;
        {
            std::lock_guard lock(g_lock);
            // Forget buttons that have been destroyed.
            g_dock.erase(std::remove_if(g_dock.begin(), g_dock.end(),
                [](const std::shared_ptr<DockButton>& d) { return !d->button.get(); }), g_dock.end());
            g_dock.push_back(b);
            count = g_dock.size();
        }
        static std::atomic<int> logged{ 0 };
        if (type != L"Taskbar.TaskListButton" || logged.fetch_add(1) < 3)
            TapLog(L"dock: tracking %s (%zu so far)", type.c_str(), count);
        SyncButton(b);
    }

    void UntrackDockButton(InstanceHandle handle)
    {
        std::shared_ptr<DockButton> gone;
        {
            std::lock_guard lock(g_lock);
            for (auto it = g_dock.begin(); it != g_dock.end(); ++it)
                if ((*it)->handle == handle) { gone = *it; g_dock.erase(it); break; }
        }
        if (!gone || !gone->dq) return;
        if (gone->dq.HasThreadAccess()) { try { UnhookButton(*gone); } catch (...) {} }
        else gone->dq.TryEnqueue([gone] { try { UnhookButton(*gone); } catch (...) {} });
    }

    // ---------------------------------------------------------------- auto-hide slide-up
    //
    // With auto-hide, Explorer moves the taskbar window up in one jump when the pointer reaches
    // the screen edge. We watch that move (a WinEvent for Explorer's own windows, delivered on
    // this UI thread - no polling) and slide the taskbar's XAML content, stepped once per rendered frame: it starts pushed down by the distance the window jumped and eases to 0. The end
    // value is always 0, so nothing can stay offset; the window itself is never moved by us.
    // Skipped when Windows' animation effects are off (only if "Follow Windows" is on), or when Windows already moved the window
    // in small steps (then it is animated already).

    std::atomic<int> g_slideMs{ 0 };
    std::atomic<bool> g_slideFollowWindows{ false };   // skip while Windows' animation effects are off
    HWINEVENTHOOK g_moveHook = nullptr;          // UI thread only
    std::unordered_map<HWND, RECT> g_barRects;   // UI thread only

    bool IsTaskbarWindow(HWND hwnd)
    {
        wchar_t cls[40]{};
        GetClassNameW(hwnd, cls, 40);
        return wcscmp(cls, L"Shell_TrayWnd") == 0 || wcscmp(cls, L"Shell_SecondaryTrayWnd") == 0;
    }

    // Every distinct taskbar frame we know about (several fills can share one frame).
    std::vector<wux::FrameworkElement> KnownFrames()
    {
        std::vector<Fill> fills;
        {
            std::lock_guard lock(g_lock);
            fills = g_fills;
        }
        std::vector<wux::FrameworkElement> frames;
        for (auto& f : fills)
        {
            wux::FrameworkElement fr{ nullptr };
            try
            {
                fr = f.frame.get();
                if (!fr)
                {
                    // No frame recorded: walk up from the fill to Taskbar.TaskbarFrame (or the
                    // topmost element of that XAML island).
                    if (auto shape = f.shape.get())
                    {
                        wux::DependencyObject node = shape;
                        while (node)
                        {
                            if (auto fe = node.try_as<wux::FrameworkElement>())
                            {
                                fr = fe;
                                if (std::wstring(winrt::get_class_name(fe)).find(L"TaskbarFrame") != std::wstring::npos) break;
                            }
                            node = wux::Media::VisualTreeHelper::GetParent(node);
                        }
                    }
                }
            }
            catch (...) {}
            if (fr && std::find(frames.begin(), frames.end(), fr) == frames.end()) frames.push_back(fr);
        }
        return frames;
    }

    // The slide is stepped by hand, once per rendered frame (XAML's CompositionTarget.Rendering
    // on this UI thread): Windows skips composition key-frame animations entirely while its
    // "Animation effects" setting is off, and many people have it off. Each step writes
    // Translation.Y directly; the last step always writes 0, so nothing can stay offset.
    struct Slide
    {
        winrt::Windows::UI::Composition::Visual visual{ nullptr };
        float from = 0;
        ULONGLONG t0 = 0;
        int ms = 0;
    };
    std::vector<Slide> g_slides;                     // UI thread only
    winrt::event_token g_renderingToken{};           // set while g_slides is not empty

    void SetOffset(const winrt::Windows::UI::Composition::Visual& visual, float y)
    {
        visual.Properties().InsertVector3(L"Translation", { 0.0f, y, 0.0f });
    }

    void StopStepping()
    {
        if (g_renderingToken.value)
        {
            try { wux::Media::CompositionTarget::Rendering(g_renderingToken); } catch (...) {}
            g_renderingToken = {};
        }
    }

    void StepSlides()
    {
        const ULONGLONG now = GetTickCount64();
        for (auto it = g_slides.begin(); it != g_slides.end();)
        {
            const double t = it->ms > 0 ? static_cast<double>(now - it->t0) / it->ms : 1.0;
            try
            {
                if (t >= 1.0)
                {
                    SetOffset(it->visual, 0.0f);
                    static int logged = 0;
                    if (++logged <= 20) TapLog(L"slide-up: animation finished after %llu ms", now - it->t0);
                    it = g_slides.erase(it);
                    continue;
                }
                const double k = 1.0 - t;
                SetOffset(it->visual, static_cast<float>(it->from * k * k * k));   // cubic ease-out
                ++it;
            }
            catch (...) { it = g_slides.erase(it); }
        }
        if (g_slides.empty()) StopStepping();
    }

    bool StartSlide(const wux::FrameworkElement& frame, float fromDip, int ms)
    {
        wux::Hosting::ElementCompositionPreview::SetIsTranslationEnabled(frame, true);
        auto visual = wux::Hosting::ElementCompositionPreview::GetElementVisual(frame);
        visual.StopAnimation(L"Translation.Y");
        std::erase_if(g_slides, [&](const Slide& s) { return s.visual == visual; });
        g_slides.push_back({ visual, fromDip, GetTickCount64(), ms });
        SetOffset(visual, fromDip);   // first frame: still where Explorer's jump started
        if (!g_renderingToken.value)
            g_renderingToken = wux::Media::CompositionTarget::Rendering([](auto&&, auto&&) { StepSlides(); });
        return true;
    }

    // Puts every frame back at offset 0 (effect turned off, engine let go, or a failed start).
    void ResetSlides()
    {
        g_slides.clear();
        StopStepping();
        for (auto& frame : KnownFrames())
        {
            try
            {
                auto visual = wux::Hosting::ElementCompositionPreview::GetElementVisual(frame);
                visual.StopAnimation(L"Translation.Y");
                visual.Properties().InsertVector3(L"Translation", { 0.0f, 0.0f, 0.0f });
            }
            catch (...) {}
        }
    }

    void SlideFrames(const RECT& window, LONG jumpPx, int ms)
    {
        const auto frames = KnownFrames();
        // Find the frame on the taskbar that moved, by horizontal centre. UI Automation reports
        // screen pixels; if it doesn't (or a frame can't be measured) we try DIP-scaled values too.
        std::vector<wux::FrameworkElement> targets;
        std::wstring seen;
        for (auto& frame : frames)
        {
            double scale = 1.0;
            try { if (auto root = frame.XamlRoot()) scale = root.RasterizationScale(); } catch (...) {}
            if (scale <= 0) scale = 1.0;
            try
            {
                auto peer = wux::Automation::Peers::FrameworkElementAutomationPeer::CreatePeerForElement(frame);
                if (!peer) continue;
                auto r = peer.GetBoundingRectangle();
                const double cx = r.X + r.Width / 2;
                wchar_t buf[64];
                swprintf_s(buf, L" [x=%.0f w=%.0f]", r.X, r.Width);
                seen += buf;
                const bool hit = (cx >= window.left && cx < window.right) ||
                                 (cx * scale >= window.left && cx * scale < window.right);
                if (hit) targets.push_back(frame);
            }
            catch (...) {}
        }
        const bool fallback = targets.empty();
        if (fallback) targets = frames;   // couldn't tell which: a hidden taskbar sliding is invisible anyway

        int started = 0;
        HRESULT lastError = S_OK;
        for (auto& frame : targets)
        {
            try
            {
                double scale = 1.0;
                try { if (auto root = frame.XamlRoot()) scale = root.RasterizationScale(); } catch (...) {}
                if (scale <= 0) scale = 1.0;
                if (StartSlide(frame, static_cast<float>(jumpPx / scale), ms)) ++started;
            }
            catch (...) { lastError = winrt::to_hresult(); }
        }
        if (started == 0) ResetSlides();
        static int logged = 0;
        if (logged < 20)
        {
            ++logged;
            TapLog(L"slide-up: jumped %ld px; %zu frame(s) known%s, window x %ld..%ld%s; started %d over %d ms (error 0x%08X)",
                   jumpPx, frames.size(), seen.c_str(), window.left, window.right, fallback ? L" (no match, all frames)" : L"",
                   started, ms, static_cast<unsigned>(lastError));
        }
    }

    void CALLBACK OnTaskbarMoved(HWINEVENTHOOK, DWORD, HWND hwnd, LONG idObject, LONG idChild, DWORD, DWORD)
    {
        if (idObject != OBJID_WINDOW || idChild != CHILDID_SELF || !hwnd || !IsTaskbarWindow(hwnd)) return;
        RECT rc{};
        if (!GetWindowRect(hwnd, &rc)) return;
        auto it = g_barRects.find(hwnd);
        const RECT old = it == g_barRects.end() ? rc : it->second;
        g_barRects[hwnd] = rc;

        const int ms = g_slideMs.load();
        if (ms <= 0) return;
        static int seen = 0;   // diagnostics: how Explorer moves the taskbar on this build
        if (seen < 12 && old.top != rc.top) { ++seen; TapLog(L"slide-up: taskbar %p moved top %ld -> %ld", hwnd, old.top, rc.top); }
        {
            std::lock_guard lock(g_lock);
            if (!g_active) return;
        }
        const LONG h = rc.bottom - rc.top;
        const LONG jump = old.top - rc.top;   // > 0: moved up (a bottom taskbar appearing)
        if (old.left != rc.left || old.right != rc.right || old.bottom - old.top != h || h <= 0) return;
        if (jump < h * 6 / 10) return;        // not a reveal, or Windows animated it in steps itself
        if (g_slideFollowWindows.load())
        {
            BOOL animations = TRUE;
            SystemParametersInfoW(SPI_GETCLIENTAREAANIMATION, 0, &animations, 0);
            if (!animations) return;
        }
        SlideFrames(rc, (std::min)(jump, h), ms);
    }

    BOOL CALLBACK RememberBarRect(HWND hwnd, LPARAM)
    {
        DWORD pid = 0;
        GetWindowThreadProcessId(hwnd, &pid);
        RECT rc{};
        if (pid == GetCurrentProcessId() && IsTaskbarWindow(hwnd) && GetWindowRect(hwnd, &rc)) g_barRects[hwnd] = rc;
        return TRUE;
    }

    // UI thread: turn the slide-up watcher on or off.
    void UpdateSlide(int ms)
    {
        g_slideMs.store(ms);
        if (ms > 0 && !g_moveHook)
        {
            g_barRects.clear();
            EnumWindows(RememberBarRect, 0);
            g_moveHook = SetWinEventHook(EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE, nullptr,
                                         OnTaskbarMoved, GetCurrentProcessId(), 0, WINEVENT_OUTOFCONTEXT);
            TapLog(L"slide-up: %s (%d ms)", g_moveHook ? L"watching the taskbar" : L"could not watch the taskbar", ms);
        }
        else if (ms <= 0 && g_moveHook)
        {
            UnhookWinEvent(g_moveHook);
            g_moveHook = nullptr;
            ResetSlides();
            TapLog(L"slide-up: off");
        }
    }

    // Runs on Explorer's UI thread.
    void ApplyAll()
    {
        std::vector<Fill> fills;
        std::vector<Stroke> strokes;
        bool active;
        {
            std::lock_guard lock(g_lock);
            fills = g_fills;
            strokes = g_strokes;
            active = g_active;
        }

        if (!active)
        {
            for (auto& f : fills)
                if (auto s = f.shape.get()) { try { s.Fill(f.original); s.Opacity(1.0); RememberOurs(s, nullptr); } catch (...) {} }
            for (auto& st : strokes)
                if (auto e = st.element.get()) { try { e.Opacity(1.0); e.Visibility(wux::Visibility::Visible); } catch (...) {} }
            EnumWindows(SetTaskbarBorder, 1);
            { BackdropArgs a{ nullptr, true }; EnumWindows(SetTaskbarBackdrop, reinterpret_cast<LPARAM>(&a)); }
            ApplyDock(false, g_dockScale.load());
            UpdateSlide(0);
            return;
        }

        const TapState state = ReadState();
        { BackdropArgs a{ &state, false }; EnumWindows(SetTaskbarBackdrop, reinterpret_cast<LPARAM>(&a)); }
        ApplyDock(state.dock != 0, (std::clamp)(state.dockScale ? state.dockScale : 125, 110, 140));
        g_slideFollowWindows.store(state.followWindows != 0);
        UpdateSlide(state.slideMs > 0 ? (std::clamp)(state.slideMs, 80, 600) : 0);
        const bool border = state.border != 0;
        g_painting = true;
        for (auto& f : fills)
        {
            auto s = f.shape.get();
            if (!s) continue;
            try
            {
                const TapBar* bar = BarFor(f, state);
                wux::Media::Brush brush = (!bar || bar->mode == TapNormal) ? f.original : MakeBrush(bar->mode, bar->argb);
                s.Fill(brush);
                s.Opacity(1.0);
                RememberOurs(s, (!bar || bar->mode == TapNormal) ? nullptr : brush);
            }
            catch (...) {}
        }
        g_painting = false;
        g_painting = true;
        g_borderOn = border;
        for (auto& st : strokes)
            if (auto e = st.element.get())
            {
                try
                {
                    e.Opacity(border ? 1.0 : 0.0);
                    e.Visibility(border ? wux::Visibility::Visible : wux::Visibility::Collapsed);
                }
                catch (...) {}
            }
        g_painting = false;
        EnumWindows(SetTaskbarBorder, border ? 1 : 0);
    }

    void PostApply(bool active)
    {
        winrt::Windows::System::DispatcherQueue dq{ nullptr };
        {
            std::lock_guard lock(g_lock);
            g_active = active;
            dq = g_dispatcher;
        }
        if (dq) dq.TryEnqueue([] { ApplyAll(); });
    }

    // Follows the engine: new looks (apply event), let go (mutex released/abandoned), come back (rehide).
    DWORD WINAPI Watcher(void*)
    {
        for (;;)
        {
            HANDLE hold = OpenMutexW(SYNCHRONIZE, FALSE, kTapHoldMutex);
            if (hold)
            {
                HANDLE waits[] = { hold, g_applyEvent };
                for (;;)
                {
                    DWORD r = WaitForMultipleObjects(2, waits, FALSE, INFINITE);
                    if (r == WAIT_OBJECT_0 + 1) { PostApply(true); continue; }
                    if (r == WAIT_OBJECT_0 || r == WAIT_ABANDONED_0) ReleaseMutex(hold);
                    break;
                }
                CloseHandle(hold);
            }
            TapLog(L"engine let go: restoring Explorer's own taskbar look");
            PostApply(false);

            WaitForSingleObject(g_rehideEvent, INFINITE);
            Sleep(50);
            TapLog(L"engine is back: taking over the taskbar look again");
            PostApply(true);
        }
    }

    void StartWatcher()
    {
        std::lock_guard lock(g_lock);
        if (g_watcherStarted) return;
        g_watcherStarted = true;
        g_loadedEvent = CreateEventW(nullptr, TRUE, TRUE, kTapLoaded);
        g_rehideEvent = CreateEventW(nullptr, FALSE, FALSE, kTapRehide);
        g_applyEvent = CreateEventW(nullptr, FALSE, FALSE, kTapApply);
        if (HANDLE t = CreateThread(nullptr, 0, Watcher, nullptr, 0, nullptr)) CloseHandle(t);
    }

    std::wstring TakeBstr(BSTR s)
    {
        std::wstring out = s ? std::wstring(s, SysStringLen(s)) : std::wstring();
        if (s) SysFreeString(s);
        return out;
    }

    // ---------------------------------------------------------------- visual tree

    struct TreeWatcher : winrt::implements<TreeWatcher, IVisualTreeServiceCallback2, winrt::non_agile>
    {
        explicit TreeWatcher(winrt::com_ptr<IXamlDiagnostics> diag) : m_diag(std::move(diag)) {}

        void Advise()
        {
            // AdviseVisualTreeChange must not run on the UI thread or it can hang Explorer.
            auto self = get_strong();
            HANDLE t = CreateThread(nullptr, 0, [](void* p) -> DWORD {
                winrt::com_ptr<TreeWatcher> keep;
                keep.attach(static_cast<TreeWatcher*>(p));
                try
                {
                    HRESULT hr = keep->m_diag.as<IVisualTreeService3>()->AdviseVisualTreeChange(keep.get());
                    TapLog(L"AdviseVisualTreeChange = 0x%08X", static_cast<unsigned>(hr));
                }
                catch (...) { TapLog(L"AdviseVisualTreeChange threw 0x%08X", static_cast<unsigned>(winrt::to_hresult())); }
                return 0;
            }, self.detach(), 0, nullptr);
            if (t) CloseHandle(t);
        }

        HRESULT STDMETHODCALLTYPE OnVisualTreeChange(ParentChildRelation relation, VisualElement element,
                                                     VisualMutationType mutation) noexcept override
        {
            const std::wstring type = TakeBstr(element.Type);
            const std::wstring name = TakeBstr(element.Name);
            TakeBstr(element.SrcInfo.FileName);
            TakeBstr(element.SrcInfo.Hash);
            try
            {
                if (mutation == Add)
                {
                    m_nodes[element.Handle] = Node{ relation.Parent, type };
                    if (name == L"BackgroundFill" || name == L"BackgroundStroke")
                    {
                        InstanceHandle frame = 0;
                        if (UnderTaskbarBackground(relation.Parent, frame))
                            Track(element.Handle, name == L"BackgroundFill", frame);
                    }
                    else if (IsDockType(type))
                    {
                        InstanceHandle frame = FrameAbove(relation.Parent, type);
                        if (frame) TrackButton(element.Handle, type, frame);
                    }
                }
                else if (mutation == Remove)
                {
                    auto it = m_nodes.find(element.Handle);
                    if (it != m_nodes.end() && IsDockType(it->second.type)) UntrackDockButton(element.Handle);
                    m_nodes.erase(element.Handle);
                }
            }
            catch (...) {}
            return S_OK;
        }

        HRESULT STDMETHODCALLTYPE OnElementStateChanged(InstanceHandle, VisualElementState, LPCWSTR) noexcept override
        {
            return S_OK;
        }

    private:
        struct Node
        {
            InstanceHandle parent;
            std::wstring type;
        };

        // Main taskbar background only (not the hover flyouts); also returns the TaskbarFrame above it.
        bool UnderTaskbarBackground(InstanceHandle handle, InstanceHandle& frame) const
        {
            bool background = false;
            for (int depth = 0; depth < 16 && handle; ++depth)
            {
                auto it = m_nodes.find(handle);
                if (it == m_nodes.end()) break;
                if (it->second.type == L"Taskbar.TaskbarBackground") background = true;
                if (it->second.type == L"Taskbar.TaskbarFrame") { frame = handle; return background; }
                handle = it->second.parent;
            }
            return false;
        }

        // The TaskbarFrame a taskbar app button sits in (0 if it isn't on a taskbar, e.g. a flyout).
        InstanceHandle FrameAbove(InstanceHandle handle, const std::wstring& type)
        {
            // Log the ancestry once per button type, for debugging new Windows builds.
            static std::vector<std::wstring> logged;   // UI thread
            const bool log = std::find(logged.begin(), logged.end(), type) == logged.end() && logged.size() < 8;
            if (log) logged.push_back(type);
            std::wstring chain;
            InstanceHandle found = 0;
            for (int depth = 0; depth < 40 && handle; ++depth)
            {
                auto it = m_nodes.find(handle);
                if (it == m_nodes.end()) break;
                if (log) chain += L" < " + it->second.type;
                if (it->second.type == L"Taskbar.TaskbarFrame") { found = handle; break; }
                handle = it->second.parent;
            }
            if (log) TapLog(L"dock: %s%s%s", type.c_str(), chain.substr(0, 400).c_str(), found ? L"" : L" (no TaskbarFrame above)");
            return found;
        }

        void TrackButton(InstanceHandle handle, const std::wstring& type, InstanceHandle frameHandle)
        {
            auto obj = FromHandle(handle);
            auto button = obj ? obj.try_as<wux::FrameworkElement>() : nullptr;
            if (!button) return;
            wux::FrameworkElement frame{ nullptr };
            if (auto frameObj = FromHandle(frameHandle)) frame = frameObj.try_as<wux::FrameworkElement>();
            {
                std::lock_guard lock(g_lock);
                if (!g_dispatcher) g_dispatcher = winrt::Windows::System::DispatcherQueue::GetForCurrentThread();
            }
            TrackDockButton(handle, type, button, frame);
        }

        winrt::Windows::Foundation::IInspectable FromHandle(InstanceHandle handle)
        {
            winrt::Windows::Foundation::IInspectable obj;
            if (FAILED(m_diag->GetIInspectableFromHandle(handle, reinterpret_cast<::IInspectable**>(winrt::put_abi(obj)))))
                return nullptr;
            return obj;
        }

        void Track(InstanceHandle handle, bool isFill, InstanceHandle frameHandle)
        {
            auto obj = FromHandle(handle);
            if (!obj) return;
            {
                std::lock_guard lock(g_lock);
                if (!g_dispatcher) g_dispatcher = winrt::Windows::System::DispatcherQueue::GetForCurrentThread();
            }
            if (isFill)
            {
                auto shape = obj.try_as<Shape>();
                if (!shape) return;
                Fill f;
                f.shape = winrt::make_weak(shape);
                f.original = shape.Fill();
                // Intentionally never unregistered: the callback holds no reference to the shape,
                // checks g_active itself, and this DLL stays loaded for the life of Explorer.
                try { shape.RegisterPropertyChangedCallback(Shape::FillProperty(), &OnFillChanged); }
                catch (...) {}
                if (auto frameObj = FromHandle(frameHandle))
                    if (auto fe = frameObj.try_as<wux::FrameworkElement>())
                    {
                        f.frame = winrt::make_weak(fe);
                        // Once laid out, log what sits along the frame's top edge (diagnostics).
                        auto weak = winrt::make_weak(fe);
                        if (auto dq = winrt::Windows::System::DispatcherQueue::GetForCurrentThread())
                        {
                            auto timer = dq.CreateTimer();
                            timer.Interval(std::chrono::seconds(3));
                            timer.IsRepeating(false);
                            timer.Tick([weak](auto&& t, auto&&) {
                                if (auto frame = weak.get()) DumpFrameTop(frame);
                                try { t.Stop(); } catch (...) {}
                            });
                            timer.Start();
                            std::lock_guard lock(g_lock);
                            g_dumpTimers.push_back(timer);
                        }
                    }
                std::lock_guard lock(g_lock);
                g_fills.push_back(std::move(f));
            }
            else
            {
                auto el = obj.try_as<UIElement>();
                if (!el) return;
                try
                {
                    el.RegisterPropertyChangedCallback(UIElement::OpacityProperty(), &OnStrokeChanged);
                    el.RegisterPropertyChangedCallback(UIElement::VisibilityProperty(), &OnStrokeChanged);
                }
                catch (...) {}
                std::lock_guard lock(g_lock);
                g_strokes.push_back(Stroke{ winrt::make_weak(el) });
            }
            TapLog(L"tracking taskbar %s", isFill ? L"background" : L"border line");
            ApplyAll();
        }

        winrt::com_ptr<IXamlDiagnostics> m_diag;
        std::unordered_map<InstanceHandle, Node> m_nodes;
    };

    // ---------------------------------------------------------------- COM entry

    struct Tap : winrt::implements<Tap, IObjectWithSite, winrt::non_agile>
    {
        HRESULT STDMETHODCALLTYPE SetSite(IUnknown* site) noexcept override
        {
            try
            {
                m_site = nullptr;
                m_watcher = nullptr;
                if (!site) return S_OK;
                m_site.copy_from(site);
                TapLog(L"SetSite called in explorer pid %lu", GetCurrentProcessId());
                auto diag = m_site.as<IXamlDiagnostics>();
                StartWatcher();
                {
                    std::lock_guard lock(g_lock);
                    g_active = true;
                }
                m_watcher = winrt::make_self<TreeWatcher>(diag);
                m_watcher->Advise();
                return S_OK;
            }
            catch (...)
            {
                return winrt::to_hresult();
            }
        }

        HRESULT STDMETHODCALLTYPE GetSite(REFIID riid, void** out) noexcept override
        {
            if (!out) return E_POINTER;
            *out = nullptr;
            return m_site ? m_site->QueryInterface(riid, out) : E_FAIL;
        }

    private:
        winrt::com_ptr<IUnknown> m_site;
        winrt::com_ptr<TreeWatcher> m_watcher;
    };

    struct Factory : winrt::implements<Factory, IClassFactory, winrt::non_agile>
    {
        HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* outer, REFIID riid, void** out) noexcept override
        {
            if (!out) return E_POINTER;
            *out = nullptr;
            if (outer) return CLASS_E_NOAGGREGATION;
            try { return winrt::make_self<Tap>()->QueryInterface(riid, out); }
            catch (...) { return winrt::to_hresult(); }
        }

        HRESULT STDMETHODCALLTYPE LockServer(BOOL) noexcept override { return S_OK; }
    };
}

extern "C" HRESULT STDAPICALLTYPE DllGetClassObject(REFCLSID clsid, REFIID riid, void** out)
{
    if (!out) return E_POINTER;
    *out = nullptr;
    if (clsid != CLSID_VantaTap) return CLASS_E_CLASSNOTAVAILABLE;
    try { return winrt::make_self<Factory>()->QueryInterface(riid, out); }
    catch (...) { return winrt::to_hresult(); }
}

extern "C" HRESULT STDAPICALLTYPE DllCanUnloadNow()
{
    // The watcher thread lives for the life of Explorer, so we never unload.
    return S_FALSE;
}

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH) DisableThreadLibraryCalls(module);
    return TRUE;
}
