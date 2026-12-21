// Vanta engine - "Open desktop folders as app grids".
// While on, a double-click on a folder icon on the desktop opens Vanta's small
// folder popup (Vanta.exe --folder "<path>") instead of a File Explorer window.
// Lives on its own thread with its own mouse hook, so it never waits on, or
// slows down, the main engine thread or the Peek hook.
#pragma once
#include "Common.h"

namespace vanta::folders
{
    // Starts or stops watching. Cheap to call on every config reload.
    void Apply(bool enabled);
}
