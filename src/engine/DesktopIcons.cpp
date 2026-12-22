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

    // ---- Peek cascade ----------------------------------------------------------------------

    namespace
    {
        constexpr UINT kTickMs = 15;
        constexpr int kMaxItems = 400;      // beyond this, just switch instantly
        constexpr int kTotalMs = 300;       // whole wave, however many icons

        struct Cascade
        {
            HWND list = nullptr;
            std::vector<RECT> items;        // window coordinates, in reveal order
            bool showing = false;
            ULONGLONG start = 0;
            int stagger = 15;
            size_t done = SIZE_MAX;         // items currently revealed (showing) / still shown (hiding)
            UINT_PTR timer = 0;
        };
        Cascade g_cascade;

        bool AnimationsOn()
        {
            BOOL on = TRUE;
            SystemParametersInfoW(SPI_GETCLIENTAREAANIMATION, 0, &on, 0);
            return on != FALSE;
        }

        // Bounds of every icon (icon + label) through Active Accessibility, in the list's window
        // coordinates. Read-only; nothing is written into Explorer.
        std::vector<RECT> ItemRects(HWND list)
        {
            std::vector<RECT> out;
            RECT wr{};
            if (!GetWindowRect(list, &wr)) return out;
            IAccessible* acc = nullptr;
            if (FAILED(AccessibleObjectFromWindow(list, static_cast<DWORD>(OBJID_CLIENT), IID_IAccessible, reinterpret_cast<void**>(&acc))) || !acc)
                return out;
            long count = 0;
            if (SUCCEEDED(acc->get_accChildCount(&count)) && count > 0 && count <= kMaxItems)
            {
                for (long i = 1; i <= count; ++i)
                {
                    VARIANT child;
                    VariantInit(&child);
                    child.vt = VT_I4;
                    child.lVal = i;
                    long x = 0, y = 0, w = 0, h = 0;
                    if (SUCCEEDED(acc->accLocation(&x, &y, &w, &h, child)) && w > 0 && h > 0)
                    {
                        RECT r{ x - wr.left - 4, y - wr.top - 4, x - wr.left + w + 4, y - wr.top + h + 4 };
                        out.push_back(r);
                    }
                }
            }
            acc->Release();
            return out;
        }

        void SetRegion(HWND list, const std::vector<RECT>& items, size_t from, size_t to)
        {
            HRGN rgn = CreateRectRgn(0, 0, 0, 0);
            for (size_t i = from; i < to && i < items.size(); ++i)
            {
                HRGN one = CreateRectRgnIndirect(&items[i]);
                CombineRgn(rgn, rgn, one, RGN_OR);
                DeleteObject(one);
            }
            if (!SetWindowRgn(list, rgn, TRUE)) DeleteObject(rgn);  // on success the system owns it
        }

        void Finish()
        {
            Cascade c = g_cascade;
            if (c.timer) KillTimer(nullptr, c.timer);
            g_cascade = Cascade{};
            if (!c.list || !IsWindow(c.list)) return;
            if (!c.showing) SetIconsVisible(false);
            SetWindowRgn(c.list, nullptr, TRUE);
        }

        void CALLBACK Tick(HWND, UINT, UINT_PTR, DWORD)
        {
            Cascade& c = g_cascade;
            if (!c.list || !IsWindow(c.list)) { Finish(); return; }
            const size_t n = c.items.size();
            const size_t k = (std::min)(n, static_cast<size_t>((GetTickCount64() - c.start) / c.stagger) + 1);
            if (k >= n) { Finish(); return; }
            if (k == c.done) return;
            c.done = k;
            if (c.showing) SetRegion(c.list, c.items, 0, k);   // first k revealed
            else SetRegion(c.list, c.items, k, n);             // first k gone
        }
    }

    void ResetIconRegion()
    {
        if (g_cascade.timer) Finish();
        if (HWND list = ListView(DefView())) SetWindowRgn(list, nullptr, TRUE);
    }

    void SetIconsVisibleAnimated(bool visible, bool followWindows)
    {
        if (g_cascade.timer) Finish();   // a new peek cuts the running one short, cleanly
        HWND list = ListView(DefView());
        if (!list || (IsWindowVisible(list) != FALSE) == visible || (followWindows && !AnimationsOn()))
        {
            SetIconsVisible(visible);
            return;
        }

        if (visible)
        {
            // Show the list with nothing in its region, then read where the icons are.
            HRGN none = CreateRectRgn(0, 0, 0, 0);
            if (!SetWindowRgn(list, none, FALSE)) { DeleteObject(none); SetIconsVisible(true); return; }
            SetIconsVisible(true);
        }
        auto items = ItemRects(list);
        if (items.empty())
        {
            if (!visible) SetIconsVisible(false);
            SetWindowRgn(list, nullptr, TRUE);
            return;
        }
        // A wave from the top-left corner; hiding runs it backwards.
        std::stable_sort(items.begin(), items.end(), [](const RECT& a, const RECT& b) {
            return a.left + a.top < b.left + b.top;
        });
        if (!visible) std::reverse(items.begin(), items.end());

        Cascade c;
        c.list = list;
        c.showing = visible;
        c.stagger = (std::clamp)(kTotalMs / static_cast<int>(items.size()), 4, 15);
        c.items = std::move(items);
        c.start = GetTickCount64();
        c.done = 0;
        g_cascade = std::move(c);
        if (!visible) SetRegion(list, g_cascade.items, 0, g_cascade.items.size());  // just the icons, before the first goes
        g_cascade.timer = SetTimer(nullptr, 0, kTickMs, Tick);
        if (!g_cascade.timer) Finish();
        else Tick(nullptr, 0, 0, 0);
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
