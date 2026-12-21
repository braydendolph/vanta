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
#include <winrt/Windows.System.h>
#include <winrt/Windows.UI.h>
#include <winrt/Windows.UI.Xaml.h>
#include <winrt/Windows.UI.Xaml.Automation.Peers.h>
#include <winrt/Windows.UI.Xaml.Media.h>
#include <winrt/Windows.UI.Xaml.Shapes.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdarg>
#include <cstdio>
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
            if (auto* view = static_cast<const TapState*>(MapViewOfFile(map, FILE_MAP_READ, 0, 0, sizeof(TapState))))
            {
                copy.version = view->version;
                copy.border = view->border;
                copy.count = view->count;
                for (int i = 0; i < 8; ++i) copy.bars[i] = view->bars[i];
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
            return;
        }

        const TapState state = ReadState();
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
                }
                else if (mutation == Remove)
                {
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
