// Vanta.Tap.dll - runs inside Explorer.
//
// On the Windows 11 XAML taskbar, Explorer draws its own background (two rectangles
// named "BackgroundFill" and "BackgroundStroke" inside Taskbar.TaskbarBackground)
// above the window. The engine loads this DLL through Windows' XAML diagnostics
// interface (InitializeXamlDiagnosticsEx). We watch the taskbar's visual tree and set
// those two rectangles' opacity to 0, so the engine's DWM effect (clear or blur) shows.
//
// While VantaEngine holds the "Vanta.Tap.Hold" mutex the background stays hidden.
// The moment the engine pauses, quits or crashes, the mutex is released and we put the
// background back, so the taskbar never gets stuck looking broken.
//
// This is an independent implementation of the technique popularised by TranslucentTB.

#include <unknwn.h>
#include <windows.h>
#include <ocidl.h>
#include <xamlOM.h>
#undef GetCurrentTime  // clashes with C++/WinRT

#include <winrt/base.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.System.h>
#include <winrt/Windows.UI.Xaml.h>

#include <atomic>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

#include "TapShared.h"
#include <cstdarg>
#include <cstdio>
#include <shlobj.h>

#pragma comment(lib, "windowsapp")

namespace
{
    using winrt::Windows::UI::Xaml::UIElement;

    std::atomic<ULONG> g_objects{ 0 };

    // Diagnostic log: %LOCALAPPDATA%\Vanta\tap.log (capped).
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

    // --- shared state (touched from the UI thread, plus the watcher thread via the dispatcher) ---
    std::mutex g_lock;
    std::vector<winrt::weak_ref<UIElement>> g_targets;
    winrt::Windows::System::DispatcherQueue g_dispatcher{ nullptr };
    bool g_hidden = true;
    HANDLE g_loadedEvent = nullptr;
    HANDLE g_rehideEvent = nullptr;
    bool g_watcherStarted = false;

    void SetTargetsHidden(bool hidden)
    {
        std::vector<winrt::weak_ref<UIElement>> targets;
        {
            std::lock_guard lock(g_lock);
            g_hidden = hidden;
            targets = g_targets;
        }
        for (auto& weak : targets)
        {
            if (auto el = weak.get())
            {
                try { el.Opacity(hidden ? 0.0 : 1.0); }
                catch (...) {}
            }
        }
    }

    void PostHidden(bool hidden)
    {
        winrt::Windows::System::DispatcherQueue dq{ nullptr };
        {
            std::lock_guard lock(g_lock);
            dq = g_dispatcher;
        }
        if (dq) dq.TryEnqueue([hidden] { SetTargetsHidden(hidden); });
    }

    // Waits on the engine's hold mutex. Released or abandoned = engine paused/quit/crashed.
    DWORD WINAPI Watcher(void*)
    {
        for (;;)
        {
            HANDLE hold = OpenMutexW(SYNCHRONIZE, FALSE, kTapHoldMutex);
            if (hold)
            {
                DWORD r = WaitForSingleObject(hold, INFINITE);
                if (r == WAIT_OBJECT_0 || r == WAIT_ABANDONED) ReleaseMutex(hold);
                CloseHandle(hold);
            }
            TapLog(L"engine released the hold: restoring the taskbar background");
            PostHidden(false);

            // Sleep until the engine comes back and asks us to hide again.
            WaitForSingleObject(g_rehideEvent, INFINITE);
            Sleep(50);
            PostHidden(true);
        }
    }

    void StartWatcher()
    {
        std::lock_guard lock(g_lock);
        if (g_watcherStarted) return;
        g_watcherStarted = true;
        g_loadedEvent = CreateEventW(nullptr, TRUE, TRUE, kTapLoaded);
        g_rehideEvent = CreateEventW(nullptr, FALSE, FALSE, kTapRehide);
        if (HANDLE t = CreateThread(nullptr, 0, Watcher, nullptr, 0, nullptr)) CloseHandle(t);
    }

    std::wstring TakeBstr(BSTR s)
    {
        std::wstring out = s ? std::wstring(s, SysStringLen(s)) : std::wstring();
        if (s) SysFreeString(s);
        return out;
    }

    // Receives the taskbar's visual tree, element by element.
    struct TreeWatcher : winrt::implements<TreeWatcher, IVisualTreeServiceCallback2, winrt::non_agile>
    {
        explicit TreeWatcher(winrt::com_ptr<IXamlDiagnostics> diag) : m_diag(std::move(diag)) { ++g_objects; }
        ~TreeWatcher() { --g_objects; }

        void Advise()
        {
            // AdviseVisualTreeChange must not run on the UI thread or it can hang Explorer.
            auto self = get_strong();
            HANDLE t = CreateThread(nullptr, 0, [](void* p) -> DWORD {
                auto* raw = static_cast<TreeWatcher*>(p);
                winrt::com_ptr<TreeWatcher> keep;
                keep.attach(raw);
                try
                {
                    auto service = keep->m_diag.as<IVisualTreeService3>();
                    HRESULT hr = service->AdviseVisualTreeChange(keep.get());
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

                    // Note distinct taskbar/background elements so we can see this build's layout.
                    if (m_seen < 120 && (type.find(L"Taskbar") != std::wstring::npos || name.find(L"Background") != std::wstring::npos ||
                                         name.find(L"Fill") != std::wstring::npos || name.find(L"Stroke") != std::wstring::npos))
                    {
                        ++m_seen;
                        auto parent = m_nodes.find(relation.Parent);
                        TapLog(L"el type=%s name=%s parent=%s", type.c_str(), name.c_str(),
                               parent != m_nodes.end() ? parent->second.type.c_str() : L"?");
                    }

                    if ((name == L"BackgroundFill" || name == L"BackgroundStroke") && UnderTaskbarBackground(relation.Parent))
                        Track(element.Handle);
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

        bool UnderTaskbarBackground(InstanceHandle handle) const
        {
            for (int depth = 0; depth < 12 && handle; ++depth)
            {
                auto it = m_nodes.find(handle);
                if (it == m_nodes.end()) return false;
                if (it->second.type.find(L"TaskbarBackground") != std::wstring::npos) return true;
                handle = it->second.parent;
            }
            return false;
        }

        void Track(InstanceHandle handle)
        {
            winrt::Windows::Foundation::IInspectable obj;
            if (FAILED(m_diag->GetIInspectableFromHandle(handle, reinterpret_cast<::IInspectable**>(winrt::put_abi(obj)))))
                return;
            auto el = obj.try_as<UIElement>();
            if (!el) { TapLog(L"Track: not a UIElement"); return; }
            TapLog(L"Track: hiding a taskbar background element");

            bool hidden;
            {
                std::lock_guard lock(g_lock);
                if (!g_dispatcher) g_dispatcher = winrt::Windows::System::DispatcherQueue::GetForCurrentThread();
                g_targets.push_back(winrt::make_weak(el));
                hidden = g_hidden;
            }
            el.Opacity(hidden ? 0.0 : 1.0);
        }

        winrt::com_ptr<IXamlDiagnostics> m_diag;
        std::unordered_map<InstanceHandle, Node> m_nodes;
        int m_seen = 0;
    };

    // The object Windows creates inside Explorer. It is handed the diagnostics site.
    struct Tap : winrt::implements<Tap, IObjectWithSite, winrt::non_agile>
    {
        Tap() { ++g_objects; }
        ~Tap() { --g_objects; }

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
                    g_hidden = true;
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
            try
            {
                return winrt::make_self<Tap>()->QueryInterface(riid, out);
            }
            catch (...)
            {
                return winrt::to_hresult();
            }
        }

        HRESULT STDMETHODCALLTYPE LockServer(BOOL) noexcept override { return S_OK; }
    };
}

extern "C" HRESULT STDAPICALLTYPE DllGetClassObject(REFCLSID clsid, REFIID riid, void** out)
{
    if (!out) return E_POINTER;
    *out = nullptr;
    if (clsid != CLSID_VantaTap) return CLASS_E_CLASSNOTAVAILABLE;
    try
    {
        return winrt::make_self<Factory>()->QueryInterface(riid, out);
    }
    catch (...)
    {
        return winrt::to_hresult();
    }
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
