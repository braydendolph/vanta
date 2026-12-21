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
#include <winrt/Windows.System.h>
#include <winrt/Windows.UI.h>
#include <winrt/Windows.UI.Input.h>
#include <winrt/Windows.UI.Xaml.h>
#include <winrt/Windows.UI.Xaml.Automation.Peers.h>
#include <winrt/Windows.UI.Xaml.Input.h>
#include <winrt/Windows.UI.Xaml.Media.h>
#include <winrt/Windows.UI.Xaml.Media.Animation.h>
#include <winrt/Windows.UI.Xaml.Shapes.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <unordered_map>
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
    wux::Media::Brush MakeBrush(int mode, DWORD argb)
    {
        using namespace wux::Media;
        switch (mode)
        {
        case TapTint:
            return SolidColorBrush(ColorOf(argb));
        case TapGlass:
        case TapBlur:   // tint is applied by the DWM accent, not here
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
                    POINT center{ static_cast<LONG>(r.X + r.Width / 2), static_cast<LONG>(r.Y + r.Height / 2) };
                    for (int i = 0; i < state.count; ++i)
                        if (PtInRect(&state.bars[i].monitor, center)) return &state.bars[i];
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

    void ApplyAll();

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
        if (!reapply) return;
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

        static std::atomic<int> logged{ 0 };
        if (++logged <= 10) TapLog(L"Explorer replaced the taskbar background; painting it again");
        // Not from inside Explorer's own property change: queue it on the UI thread.
        if (!dq || !dq.TryEnqueue([] { ApplyAll(); })) ApplyAll();
    }

    // ---------------------------------------------------------------- dock-style hover
    //
    // Optional: taskbar app buttons (Taskbar.TaskListButton) grow under the pointer like the
    // macOS Dock instead of showing Windows' hover highlight. Per button we scale its "Icon"
    // element with a ScaleTransform (origin bottom-centre, so it rises out of the bar) animated
    // by a short storyboard, and fade out its "BackgroundElement" (the highlight) while hovered.
    // Neighbours grow a little less. Everything is put back when the setting goes off or the
    // engine lets go. All of a button's state is touched only on its own UI thread.

    struct DockButton
    {
        InstanceHandle handle = 0;
        winrt::weak_ref<wux::FrameworkElement> button;
        winrt::weak_ref<wux::FrameworkElement> frame;           // TaskbarFrame: buttons on one taskbar
        winrt::Windows::System::DispatcherQueue dq{ nullptr };

        // Only while the dock is on.
        bool hooked = false;
        // Boxed once, so RemoveHandler gets the very object AddHandler did.
        winrt::Windows::Foundation::IInspectable onEnter{ nullptr }, onLeave{ nullptr };
        bool hovered = false;
        double current = 1.0;
        winrt::weak_ref<wux::UIElement> target;                // element we scale
        wux::Media::ScaleTransform scale{ nullptr };
        wux::Media::Transform applied{ nullptr };               // what we set: scale, or group(original, scale)
        wux::Media::Transform originalTransform{ nullptr };
        winrt::Windows::Foundation::Point originalOrigin{};
        wux::Media::Animation::Storyboard story{ nullptr };      // one per button, retargeted
        wux::Media::Animation::DoubleAnimation animX{ nullptr }, animY{ nullptr };
        winrt::weak_ref<wux::UIElement> highlight;
        winrt::Windows::Foundation::IInspectable highlightLocal{ nullptr };   // its local Opacity (or UnsetValue)
        bool highlightHidden = false;
        winrt::Windows::System::DispatcherQueueTimer restoreTimer{ nullptr };
    };

    std::vector<std::shared_ptr<DockButton>> g_dock;   // guarded by g_lock
    std::atomic<bool> g_dockOn{ false };
    std::atomic<int> g_dockScale{ 125 };
    std::atomic<int> g_dockDumps{ 0 };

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

    // Finds the icon and puts our ScaleTransform on it (once per element).
    bool EnsureTransform(DockButton& b, const wux::FrameworkElement& button)
    {
        if (auto t = b.target.get())
            if (b.applied && t.RenderTransform() == b.applied) return true;

        // The old target is gone (template re-applied) or not set up yet.
        if (g_dockDumps.fetch_add(1) < 1) DumpTree(button, 0, 7);

        wux::UIElement target{ nullptr };
        auto icon = FindNamed(button, L"Icon", 8);
        if (icon) target = icon.try_as<wux::UIElement>();
        if (!target)
        {
            TapLog(L"dock: no \"Icon\" element in this button, scaling the button's content");
            if (wux::Media::VisualTreeHelper::GetChildrenCount(button) > 0)
                target = wux::Media::VisualTreeHelper::GetChild(button, 0).try_as<wux::UIElement>();
        }
        if (!target) return false;

        // Explorer already puts its own transform on the icon (build 26300), so we never replace
        // it: ours goes after it in a TransformGroup. We scale around the icon's bottom centre via
        // CenterX/CenterY (adjusted for whatever RenderTransformOrigin Explorer set) and leave the
        // origin alone, so Explorer's own transform keeps behaving exactly as before.
        b.scale = wux::Media::ScaleTransform();
        b.originalTransform = target.RenderTransform();
        b.originalOrigin = target.RenderTransformOrigin();
        if (auto fe = target.try_as<wux::FrameworkElement>())
        {
            const double w = fe.ActualWidth(), h = fe.ActualHeight();
            b.scale.CenterX(w / 2 - b.originalOrigin.X * w);
            b.scale.CenterY(h - b.originalOrigin.Y * h);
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
        b.animX = nullptr;
        b.animY = nullptr;
        return true;
    }

    void Animate(DockButton& b, const wux::FrameworkElement& button, double to)
    {
        using namespace wux::Media::Animation;
        if (!EnsureTransform(b, button)) return;
        if (std::fabs(to - b.current) < 0.001) return;
        b.current = to;

        if (!b.story)
        {
            b.story = Storyboard();
            for (auto* slot : { &b.animX, &b.animY })
            {
                DoubleAnimation anim;
                anim.Duration(wux::DurationHelper::FromTimeSpan(std::chrono::milliseconds(120)));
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
            // Retarget mid-way: start from where the icon is now, not from the old base value.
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
        if (b.restoreTimer) b.restoreTimer.Stop();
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
        if (b.restoreTimer) b.restoreTimer.Stop();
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

    // Recompute the scale of every button on the same taskbar as `anchor`.
    void Retarget(const std::shared_ptr<DockButton>& anchor)
    {
        auto frame = anchor->frame.get();
        const double peak = g_dockScale.load() / 100.0;
        const auto all = DockSnapshot();

        // Which button on this taskbar is under the pointer, and where is it?
        wux::FrameworkElement focus{ nullptr };
        double focusX = 0, focusW = 1;
        for (auto& b : all)
        {
            if (!b->hooked || !b->hovered || b->frame.get() != frame) continue;
            if (auto el = b->button.get())
            {
                auto p = el.TransformToVisual(frame).TransformPoint({ 0, 0 });
                focus = el;
                focusW = (std::max)(1.0, el.ActualWidth());
                focusX = p.X + focusW / 2;
                break;
            }
        }

        for (auto& b : all)
        {
            if (!b->hooked || b->frame.get() != frame || !b->dq || !b->dq.HasThreadAccess()) continue;
            auto el = b->button.get();
            if (!el) continue;
            double to = 1.0;
            if (focus)
            {
                double d = 0;
                if (el != focus)
                {
                    auto p = el.TransformToVisual(frame).TransformPoint({ 0, 0 });
                    d = std::fabs(p.X + el.ActualWidth() / 2 - focusX) / focusW;
                }
                // Hovered: full size. Next door: 40 % of the growth. Two away: nothing.
                const double share = d < 0.5 ? 1.0 : (std::max)(0.0, 1.0 - d * 0.6);
                to = 1.0 + (peak - 1.0) * share;
            }
            try { Animate(*b, el, to); } catch (...) {}
        }
    }

    void OnDockEnter(const std::shared_ptr<DockButton>& b)
    {
        b->hovered = true;
        if (!b->hooked) return;
        try
        {
            // One pointer: if another button on this taskbar missed its exit, it isn't hovered any more.
            auto frame = b->frame.get();
            for (auto& other : DockSnapshot())
            {
                if (other == b || !other->hovered || other->frame.get() != frame || !other->dq || !other->dq.HasThreadAccess()) continue;
                other->hovered = false;
                ShowHighlight(*other);
            }
            if (auto el = b->button.get()) HideHighlight(*b, el);
            Retarget(b);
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
        // Let the highlight's own fade-out finish unseen before showing it again.
        try
        {
            if (!b->restoreTimer)
            {
                b->restoreTimer = b->dq.CreateTimer();
                b->restoreTimer.Interval(std::chrono::milliseconds(250));
                b->restoreTimer.IsRepeating(false);
                std::weak_ptr<DockButton> weak = b;
                b->restoreTimer.Tick([weak](auto&&, auto&&) {
                    if (auto self = weak.lock()) { try { if (!self->hovered) ShowHighlight(*self); } catch (...) {} }
                });
            }
            b->restoreTimer.Start();
        }
        catch (...) {}
        // Moving straight onto the next button fires its Enter right after this Exit; retarget a
        // moment later so the icons flow over instead of dipping back to normal in between.
        std::weak_ptr<DockButton> weak = b;
        b->dq.TryEnqueue(winrt::Windows::System::DispatcherQueuePriority::Low, [weak] {
            if (auto self = weak.lock()) { try { if (self->hooked) Retarget(self); } catch (...) {} }
        });
    }

    void HookButton(const std::shared_ptr<DockButton>& b)
    {
        if (b->hooked) return;
        auto el = b->button.get();
        if (!el) return;
        std::weak_ptr<DockButton> weak = b;
        b->onEnter = winrt::box_value(wux::Input::PointerEventHandler(
            [weak](auto&&, auto&&) { if (auto self = weak.lock()) OnDockEnter(self); }));
        b->onLeave = winrt::box_value(wux::Input::PointerEventHandler(
            [weak](auto&&, wux::Input::PointerRoutedEventArgs const& args) { if (auto self = weak.lock()) OnDockExit(self, args); }));
        // handledEventsToo: the button's own template may mark pointer events handled.
        el.AddHandler(wux::UIElement::PointerEnteredEvent(), b->onEnter, true);
        el.AddHandler(wux::UIElement::PointerExitedEvent(), b->onLeave, true);
        el.AddHandler(wux::UIElement::PointerCanceledEvent(), b->onLeave, true);
        el.AddHandler(wux::UIElement::PointerCaptureLostEvent(), b->onLeave, true);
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
                el.RemoveHandler(wux::UIElement::PointerExitedEvent(), b.onLeave);
                el.RemoveHandler(wux::UIElement::PointerCanceledEvent(), b.onLeave);
                el.RemoveHandler(wux::UIElement::PointerCaptureLostEvent(), b.onLeave);
            }
            catch (...) {}
        }
        b.onEnter = nullptr;
        b.onLeave = nullptr;
        try { if (b.story) b.story.Stop(); } catch (...) {}
        b.story = nullptr;
        b.animX = nullptr;
        b.animY = nullptr;
        if (auto t = b.target.get())
        {
            try
            {
                if (t.RenderTransform() == b.applied)
                {
                    // Take Explorer's transform out of our group before handing it back.
                    if (auto g = b.applied.try_as<wux::Media::TransformGroup>()) g.Children().Clear();
                    t.RenderTransform(b.originalTransform);
                    t.RenderTransformOrigin(b.originalOrigin);
                }
            }
            catch (...) {}
        }
        b.target = nullptr;
        b.scale = nullptr;
        b.applied = nullptr;
        b.originalTransform = nullptr;
        b.current = 1.0;
        try { ShowHighlight(b); } catch (...) {}
        b.restoreTimer = nullptr;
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

    void TrackDockButton(InstanceHandle handle, const wux::FrameworkElement& button, const wux::FrameworkElement& frame)
    {
        auto b = std::make_shared<DockButton>();
        b->handle = handle;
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
        if (logged.fetch_add(1) < 3) TapLog(L"dock: tracking taskbar app button (%zu so far)", count);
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
                if (auto e = st.element.get()) { try { e.Opacity(1.0); } catch (...) {} }
            EnumWindows(SetTaskbarBorder, 1);
            { BackdropArgs a{ nullptr, true }; EnumWindows(SetTaskbarBackdrop, reinterpret_cast<LPARAM>(&a)); }
            ApplyDock(false, g_dockScale.load());
            return;
        }

        const TapState state = ReadState();
        { BackdropArgs a{ &state, false }; EnumWindows(SetTaskbarBackdrop, reinterpret_cast<LPARAM>(&a)); }
        ApplyDock(state.dock != 0, (std::clamp)(state.dockScale ? state.dockScale : 125, 110, 140));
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
        for (auto& st : strokes)
            if (auto e = st.element.get()) { try { e.Opacity(border ? 1.0 : 0.0); } catch (...) {} }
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
                    else if (type == L"Taskbar.TaskListButton")
                    {
                        InstanceHandle frame = FrameAbove(relation.Parent);
                        if (frame) TrackButton(element.Handle, frame);
                    }
                }
                else if (mutation == Remove)
                {
                    auto it = m_nodes.find(element.Handle);
                    if (it != m_nodes.end() && it->second.type == L"Taskbar.TaskListButton") UntrackDockButton(element.Handle);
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
        InstanceHandle FrameAbove(InstanceHandle handle)
        {
            static std::atomic<int> logged{ 0 };
            const bool log = logged.fetch_add(1) < 1;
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
            if (log) TapLog(L"dock: Taskbar.TaskListButton%s%s", chain.substr(0, 400).c_str(), found ? L"" : L" (no TaskbarFrame above)");
            return found;
        }

        void TrackButton(InstanceHandle handle, InstanceHandle frameHandle)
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
            TrackDockButton(handle, button, frame);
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
                    if (auto fe = frameObj.try_as<wux::FrameworkElement>()) f.frame = winrt::make_weak(fe);
                std::lock_guard lock(g_lock);
                g_fills.push_back(std::move(f));
            }
            else
            {
                auto el = obj.try_as<UIElement>();
                if (!el) return;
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
