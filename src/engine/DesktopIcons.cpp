#include "DesktopIcons.h"
#include <commctrl.h>

namespace vanta::desktop
{
    namespace
    {
        constexpr WPARAM kToggleDesktopIcons = 0x7402;  // the shell's own "Show desktop icons" command

        BOOL CALLBACK FindDefViewInWorkerW(HWND hwnd, LPARAM lp)
        {
            if (ClassNameOf(hwnd) == L"WorkerW")
            {
                if (HWND view = FindWindowExW(hwnd, nullptr, L"SHELLDLL_DefView", nullptr))
                {
                    *reinterpret_cast<HWND*>(lp) = view;
                    return FALSE;
                }
            }
            return TRUE;
        }

        HWND DefView()
        {
            HWND view = nullptr;
            if (HWND progman = FindWindowW(L"Progman", nullptr))
                view = FindWindowExW(progman, nullptr, L"SHELLDLL_DefView", nullptr);
            if (!view) EnumWindows(FindDefViewInWorkerW, reinterpret_cast<LPARAM>(&view));
            return view;
        }

        HWND ListView(HWND defView)
        {
            return defView ? FindWindowExW(defView, nullptr, L"SysListView32", nullptr) : nullptr;
        }
    }

    bool IconsVisible()
    {
        HWND list = ListView(DefView());
        return list ? IsWindowVisible(list) != FALSE : true;
    }

    void SetIconsVisible(bool visible)
    {
        HWND view = DefView();
        HWND list = ListView(view);
        if (!view || !list) return;
        if ((IsWindowVisible(list) != FALSE) != visible)
            SendMessageTimeoutW(view, WM_COMMAND, kToggleDesktopIcons, 0, SMTO_ABORTIFHUNG, 500, nullptr);
    }

    bool IsDesktopWindowAt(POINT pt)
    {
        // Cheap enough for the mouse hook: no messages to Explorer, just window lookups.
        HWND hit = WindowFromPoint(pt);
        if (!hit) return false;
        HWND root = GetAncestor(hit, GA_ROOT);
        const auto rootClass = ClassNameOf(root);
        if (rootClass != L"Progman" && rootClass != L"WorkerW") return false;
        // Icons hidden: the click lands on the view (or the wallpaper window).
        // Icons shown: it lands on the icon list; the main thread then checks for an icon.
        const auto cls = ClassNameOf(hit);
        return cls == L"SHELLDLL_DefView" || cls == L"Progman" || cls == L"WorkerW" || cls == L"SysListView32";
    }

    bool IsEmptyDesktopAt(POINT pt)
    {
        HWND list = ListView(DefView());
        if (!list || !IsWindowVisible(list)) return true;   // no visible icons at all
        HWND hit = WindowFromPoint(pt);
        if (hit != list) return IsDesktopWindowAt(pt);   // e.g. the view around the list

        // LVM_HITTEST across processes: the LVHITTESTINFO has to live in Explorer's memory.
        // Explorer runs as the same user, so this needs no extra rights. If anything fails we
        // say "not empty", so a double-click on an icon never hides the desktop by mistake.
        DWORD pid = 0;
        GetWindowThreadProcessId(list, &pid);
        HANDLE proc = OpenProcess(PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE, FALSE, pid);
        if (!proc) return false;
        bool empty = false;
        LVHITTESTINFO info{};
        info.pt = pt;
        ScreenToClient(list, &info.pt);
        if (void* remote = VirtualAllocEx(proc, nullptr, sizeof(info), MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE))
        {
            DWORD_PTR index = static_cast<DWORD_PTR>(-1);
            if (WriteProcessMemory(proc, remote, &info, sizeof(info), nullptr) &&
                SendMessageTimeoutW(list, LVM_HITTEST, 0, reinterpret_cast<LPARAM>(remote), SMTO_ABORTIFHUNG, 300, &index))
            {
                empty = static_cast<int>(index) < 0;
            }
            VirtualFreeEx(proc, remote, 0, MEM_RELEASE);
        }
        CloseHandle(proc);
        return empty;
    }
}
