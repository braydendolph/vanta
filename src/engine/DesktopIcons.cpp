#include "DesktopIcons.h"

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

    bool IsDesktopAt(POINT pt)
    {
        HWND hit = WindowFromPoint(pt);
        if (!hit) return false;
        HWND root = GetAncestor(hit, GA_ROOT);
        const auto rootClass = ClassNameOf(root);
        if (rootClass != L"Progman" && rootClass != L"WorkerW") return false;
        // With icons hidden the click lands on the view itself, not on an icon.
        const auto cls = ClassNameOf(hit);
        return cls == L"SHELLDLL_DefView" || cls == L"Progman" || cls == L"WorkerW" ||
               (cls == L"SysListView32" && !IsWindowVisible(hit));
    }
}
