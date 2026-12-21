// Vanta engine - on the modern (XAML) Windows 11 taskbar, Explorer draws its own
// background on top of the window, so a DWM accent alone can't make it see-through.
// Vanta.Tap.dll is loaded into Explorer through the XAML diagnostics interface and
// hides that background layer. This file handles loading it and talking to it.
#pragma once
#include "Common.h"

namespace vanta::tap
{
    // True when the taskbar is the XAML one that needs the TAP.
    bool Needed();

    // Take ownership of the hold mutex. While we hold it, the TAP keeps the taskbar background hidden.
    void Hold();

    // Release the mutex: the TAP puts the taskbar background back.
    void Release();

    // Load the TAP into Explorer, or ask an already-loaded one to hide again.
    // Returns S_OK on success, or an HRESULT worth retrying later.
    HRESULT Attach();
}
