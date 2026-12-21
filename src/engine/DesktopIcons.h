// Vanta engine - shows and hides the desktop icons the same way
// right-click > View > "Show desktop icons" does, so files never move.
#pragma once
#include "Common.h"

namespace vanta::desktop
{
    bool IconsVisible();
    void SetIconsVisible(bool visible);

    // True when a point is on the empty desktop (wallpaper), used for Peek double-click.
    bool IsDesktopAt(POINT pt);
}
