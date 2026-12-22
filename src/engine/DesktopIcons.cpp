#include "DesktopIcons.h"
#include <ole2.h>
#include <algorithm>
#include <oleacc.h>
#pragma comment(lib, "oleacc")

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

    void ResetIconRegion()
    {
        if (HWND list = ListView(DefView())) SetWindowRgn(list, nullptr, TRUE);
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

        // Ask the list through Active Accessibility (the same thing screen readers use): it
        // reports a list item when an icon is under the point, or the list itself for empty
        // space. Nothing is written into Explorer's memory. If anything fails we say "not
        // empty", so a double-click on an icon never hides the desktop by mistake.
        bool empty = false;
        IAccessible* acc = nullptr;
        VARIANT child;
        VariantInit(&child);
        if (SUCCEEDED(AccessibleObjectFromPoint(pt, &acc, &child)) && acc)
        {
            VARIANT role;
            VariantInit(&role);
            if (SUCCEEDED(acc->get_accRole(child, &role)) && role.vt == VT_I4)
                empty = role.lVal != ROLE_SYSTEM_LISTITEM && role.lVal != ROLE_SYSTEM_OUTLINEITEM &&
                        role.lVal != ROLE_SYSTEM_TEXT;   // TEXT: an icon's label
            VariantClear(&role);
            acc->Release();
        }
        VariantClear(&child);
        return empty;
    }
}
