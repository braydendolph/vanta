#include "TapInjector.h"
#include "../tap/TapShared.h"

namespace vanta::tap
{
    namespace
    {
        HANDLE g_hold = nullptr;

        using InitializeXamlDiagnosticsExFn = HRESULT(WINAPI*)(
            LPCWSTR endPointName, DWORD pid, LPCWSTR wszDllXamlDiagnostics,
            LPCWSTR wszTAPDllName, CLSID tapClsid, LPCWSTR wszInitializationData);

        bool TapAlreadyLoaded()
        {
            HANDLE h = OpenEventW(SYNCHRONIZE, FALSE, kTapLoaded);
            if (!h) return false;
            CloseHandle(h);
            return true;
        }
    }

    bool Needed()
    {
        if (WindowsBuild() < 22621) return false;
        HWND tray = FindWindowW(L"Shell_TrayWnd", nullptr);
        HWND bridge = tray ? FindWindowExW(tray, nullptr, L"Windows.UI.Composition.DesktopWindowContentBridge", nullptr) : nullptr;
        static bool logged = false;
        if (!logged)
        {
            logged = true;
            Log(L"tap::Needed build=%lu tray=%p bridge=%p", WindowsBuild(), tray, bridge);
            if (tray)
                for (HWND c = GetWindow(tray, GW_CHILD); c; c = GetWindow(c, GW_HWNDNEXT))
                    Log(L"  tray child: %s", ClassNameOf(c).c_str());
        }
        // Every Windows 11 build from 22621 on uses the XAML taskbar.
        return tray != nullptr;
    }

    void Hold()
    {
        if (g_hold) return;
        g_hold = CreateMutexW(nullptr, TRUE, kTapHoldMutex);
        if (g_hold && GetLastError() == ERROR_ALREADY_EXISTS)
        {
            // A loaded TAP may be holding it for a moment; take it over.
            DWORD r = WaitForSingleObject(g_hold, 3000);
            if (r != WAIT_OBJECT_0 && r != WAIT_ABANDONED)
            {
                CloseHandle(g_hold);
                g_hold = nullptr;
            }
        }
    }

    void Release()
    {
        if (!g_hold) return;
        ReleaseMutex(g_hold);
        CloseHandle(g_hold);
        g_hold = nullptr;
    }

    HRESULT Attach()
    {
        if (!g_hold) Hold();

        if (TapAlreadyLoaded())
        {
            Log(L"tap::Attach: already loaded, asking it to hide again");
            if (HANDLE rehide = OpenEventW(EVENT_MODIFY_STATE, FALSE, kTapRehide))
            {
                SetEvent(rehide);
                CloseHandle(rehide);
            }
            return S_OK;
        }

        HWND tray = FindWindowW(L"Shell_TrayWnd", nullptr);
        if (!tray) return HRESULT_FROM_WIN32(ERROR_NOT_FOUND);
        DWORD pid = 0;
        GetWindowThreadProcessId(tray, &pid);
        if (!pid) return HRESULT_FROM_WIN32(ERROR_NOT_FOUND);

        const std::wstring source = ExeDir() + L"Vanta.Tap.dll";
        WIN32_FILE_ATTRIBUTE_DATA info{};
        if (!GetFileAttributesExW(source.c_str(), GetFileExInfoStandard, &info)) return HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND);

        // Explorer keeps a loaded hook locked until it restarts. Loading a copy named after this
        // build means updates never fight that lock, and the install folder stays replaceable.
        std::wstring dir;
        PWSTR local = nullptr;
        if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &local)))
        {
            dir = std::wstring(local) + L"\\Vanta\\hook";
            CoTaskMemFree(local);
        }
        CreateDirectoryW(dir.c_str(), nullptr);
        wchar_t name[96];
        swprintf_s(name, L"\\Vanta.Tap.%08lX%08lX.dll", info.ftLastWriteTime.dwHighDateTime, info.ftLastWriteTime.dwLowDateTime);
        const std::wstring dll = dir + name;
        if (GetFileAttributesW(dll.c_str()) == INVALID_FILE_ATTRIBUTES && !CopyFileW(source.c_str(), dll.c_str(), TRUE))
            Log(L"tap::Attach: copying the hook failed (%lu)", GetLastError());

        static HMODULE xaml = LoadLibraryExW(L"Windows.UI.Xaml.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!xaml) { Log(L"tap::Attach: Windows.UI.Xaml.dll failed to load (%lu)", GetLastError()); return HRESULT_FROM_WIN32(GetLastError()); }
        auto init = reinterpret_cast<InitializeXamlDiagnosticsExFn>(GetProcAddress(xaml, "InitializeXamlDiagnosticsEx"));
        if (!init) { Log(L"tap::Attach: InitializeXamlDiagnosticsEx not found"); return HRESULT_FROM_WIN32(ERROR_PROC_NOT_FOUND); }

        // XAML only answers on its standard diagnostics endpoint name. Explorer's XAML can also
        // report "not found" for a while after it starts, so retry briefly here as well.
        HRESULT hr = E_FAIL;
        for (int i = 0; i < 10; ++i)
        {
            hr = init(L"VisualDiagConnection1", pid, L"", dll.c_str(), CLSID_VantaTap, L"");
            if (hr != HRESULT_FROM_WIN32(ERROR_NOT_FOUND)) break;
            Sleep(300);
        }
        Log(L"tap::Attach InitializeXamlDiagnosticsEx(pid=%lu, %s) = 0x%08X", pid, dll.c_str(), static_cast<unsigned>(hr));
        return hr;
    }
}
