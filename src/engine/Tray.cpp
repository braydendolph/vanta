#include "Tray.h"
#include "resource.h"

namespace vanta::tray
{
    namespace
    {
        constexpr UINT kIconId = 1;
        bool g_shown = false;

        NOTIFYICONDATAW Base(HWND owner)
        {
            NOTIFYICONDATAW nid{ sizeof(nid) };
            nid.hWnd = owner;
            nid.uID = kIconId;
            return nid;
        }

        void SetTip(NOTIFYICONDATAW& nid, bool paused)
        {
            wcscpy_s(nid.szTip, paused ? L"Vanta (paused)" : L"Vanta");
        }
    }

    void Show(HWND owner, HINSTANCE inst, bool paused)
    {
        auto nid = Base(owner);
        nid.uFlags = NIF_ICON | NIF_MESSAGE | NIF_TIP | NIF_SHOWTIP;
        nid.uCallbackMessage = kCallbackMessage;
        const int cx = GetSystemMetrics(SM_CXSMICON), cy = GetSystemMetrics(SM_CYSMICON);
        nid.hIcon = static_cast<HICON>(LoadImageW(inst, MAKEINTRESOURCEW(IDI_TRAY), IMAGE_ICON, cx, cy, 0));
        SetTip(nid, paused);
        if (g_shown) Shell_NotifyIconW(NIM_DELETE, &nid);
        g_shown = Shell_NotifyIconW(NIM_ADD, &nid) != FALSE;
        nid.uVersion = NOTIFYICON_VERSION_4;
        Shell_NotifyIconW(NIM_SETVERSION, &nid);
    }

    void Hide(HWND owner)
    {
        if (!g_shown) return;
        auto nid = Base(owner);
        Shell_NotifyIconW(NIM_DELETE, &nid);
        g_shown = false;
    }

    void UpdateTooltip(HWND owner, bool paused)
    {
        if (!g_shown) return;
        auto nid = Base(owner);
        nid.uFlags = NIF_TIP | NIF_SHOWTIP;
        SetTip(nid, paused);
        Shell_NotifyIconW(NIM_MODIFY, &nid);
    }

    UINT ShowMenu(HWND owner, bool paused)
    {
        HMENU menu = CreatePopupMenu();
        AppendMenuW(menu, MF_STRING, kCmdOpen, L"Open Vanta");
        AppendMenuW(menu, MF_STRING, kCmdPause, paused ? L"Resume effects" : L"Pause effects");
        AppendMenuW(menu, MF_SEPARATOR, 0, nullptr);
        AppendMenuW(menu, MF_STRING, kCmdQuit, L"Quit Vanta");
        SetMenuDefaultItem(menu, kCmdOpen, FALSE);

        POINT pt{};
        GetCursorPos(&pt);
        SetForegroundWindow(owner);
        UINT cmd = TrackPopupMenuEx(menu, TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON | TPM_BOTTOMALIGN,
                                    pt.x, pt.y, owner, nullptr);
        DestroyMenu(menu);
        PostMessageW(owner, WM_NULL, 0, 0);
        return cmd;
    }

    void OpenSettings()
    {
        const std::wstring exe = ExeDir() + L"Vanta.exe";
        ShellExecuteW(nullptr, L"open", exe.c_str(), nullptr, ExeDir().c_str(), SW_SHOWNORMAL);
    }
}

namespace vanta::startup
{
    void Apply(bool enabled)
    {
        HKEY key = nullptr;
        if (RegOpenKeyExW(HKEY_CURRENT_USER, L"Software\\Microsoft\\Windows\\CurrentVersion\\Run", 0,
                          KEY_SET_VALUE | KEY_QUERY_VALUE, &key) != ERROR_SUCCESS)
            return;

        if (enabled)
        {
            wchar_t path[MAX_PATH]{};
            GetModuleFileNameW(nullptr, path, MAX_PATH);
            std::wstring value = L"\"" + std::wstring(path) + L"\"";
            RegSetValueExW(key, L"Vanta", 0, REG_SZ, reinterpret_cast<const BYTE*>(value.c_str()),
                           static_cast<DWORD>((value.size() + 1) * sizeof(wchar_t)));
        }
        else
        {
            RegDeleteValueW(key, L"Vanta");
        }
        RegCloseKey(key);
    }
}
