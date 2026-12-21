// Vanta engine - finds the taskbars, works out what state each one is in
// (desktop / maximized app / Start open) and paints them with DWM accents.
#pragma once
#include "Config.h"

namespace vanta
{
    enum class BarState { Desktop, Maximized, Start };

    class Taskbars
    {
    public:
        // Re-scan Shell_TrayWnd + Shell_SecondaryTrayWnd (after Explorer restarts, monitors change...).
        void Refresh();

        // Work out each taskbar's state from the windows on its monitor and apply the configured look.
        void Update(const Config& cfg);

        // Re-apply the last looks without recomputing (Explorer sometimes resets them).
        void Reapply();

        // Hand the taskbars back to Windows.
        void Restore();

        bool Empty() const { return m_bars.empty(); }
        HWND Primary() const;

    private:
        struct Bar
        {
            HWND hwnd = nullptr;
            HMONITOR monitor = nullptr;
            Look look{};
            bool applied = false;
        };
        std::vector<Bar> m_bars;
    };

    void ApplyAccent(HWND hwnd, const Look& look);
    void ResetAccent(HWND hwnd);
}
