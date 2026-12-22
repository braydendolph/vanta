// Vanta engine - shows and hides the desktop icons the same way
// right-click > View > "Show desktop icons" does, so files never move.
#pragma once
#include "Common.h"

namespace vanta::desktop
{
    bool IconsVisible();
    void SetIconsVisible(bool visible);

    // Removes any region an older version's Peek animation left on the icon list (start-up, shutdown).
    void ResetIconRegion();

    // True when a point is on the desktop itself (wallpaper or icon area), not another window.
    // Cheap: safe to call from the low-level mouse hook.
    bool IsDesktopWindowAt(POINT pt);

    // True when no icon sits under a point on the desktop. Talks to Explorer, so call it from
    // the main thread only, never from the mouse hook.
    bool IsEmptyDesktopAt(POINT pt);
}
