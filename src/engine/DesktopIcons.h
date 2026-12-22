// Vanta engine - shows and hides the desktop icons the same way
// right-click > View > "Show desktop icons" does, so files never move.
#pragma once
#include "Common.h"

namespace vanta::desktop
{
    bool IconsVisible();
    void SetIconsVisible(bool visible);

    // Peek effect: icons appear (or leave) one after another in a wave from the top-left,
    // within ~300 ms, by growing/shrinking the icon list's window region over the real icons
    // (so what you see is always Explorer's own drawing). Falls back to an instant change when
    // the icons can't be read. Main thread only.
    // followWindows: skip the wave while Windows' "Animation effects" is off.
    void SetIconsVisibleAnimated(bool visible, bool followWindows);

    // Removes any region a cut-short animation left on the icon list (start-up, shutdown).
    void ResetIconRegion();

    // True when a point is on the desktop itself (wallpaper or icon area), not another window.
    // Cheap: safe to call from the low-level mouse hook.
    bool IsDesktopWindowAt(POINT pt);

    // True when no icon sits under a point on the desktop. Talks to Explorer, so call it from
    // the main thread only, never from the mouse hook.
    bool IsEmptyDesktopAt(POINT pt);
}
