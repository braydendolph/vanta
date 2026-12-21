// Vanta engine - "Open desktop folders as app grids".
// While on, a double-click on a folder icon on the desktop opens Vanta's small folder
// popup instead of a File Explorer window. The engine's single mouse hook (main.cpp) asks
// FolderAt() on a double-click; everything that talks to Explorer runs elsewhere.
#pragma once
#include "Common.h"

namespace vanta::folders
{
    // Main thread. Turning it on builds the cache of folder icon rectangles in the background.
    void SetEnabled(bool on);
    bool Enabled();                    // any thread

    // Explorer restarted or the icons were just shown (Peek): read the icon positions again,
    // after delayMs. Until then double-clicks go to Explorer.
    void Invalidate(DWORD delayMs = 0);

    // What the hook decided for a double-click, for the log.
    enum class Decision { Off, NotOnIcons, NoCache, Miss, Hit };
    const wchar_t* DecisionName(Decision d);
    size_t CacheSize();

    // Mouse hook thread, first click of a possible double-click. Cheap: if the click is on the
    // desktop icons and the cache is older than 2 s, a thread-pool refresh is queued.
    // Returns true when the click is on a (cached) folder icon.
    bool NoteClick(POINT pt);

    // Main thread. Keeps the desktop folders' icons in line with the setting: runs
    // "Vanta.exe --folder-icons" now if the setting changed (or at start-up), and again whenever
    // something on the desktop changes (watched with a change notification, debounced).
    void SetIconStyle(bool enabled, wchar_t style);
    void StopIconWatch();

    // Main thread: start a hidden popup process ahead of time (Vanta.exe --folder-warm) if none
    // is waiting, so opening a folder is instant.
    void Prewarm();

    // Mouse hook thread, second click. Lock-free-ish and local only: true when a folder icon
    // (icon + label, not the gap around it) is under pt; that folder is kept for OpenPending.
    bool FolderAt(POINT pt, Decision* why = nullptr);

    // Main thread: show the popup for the folder found by FolderAt. Reuses a running popup
    // process when there is one, otherwise starts Vanta.exe --folder.
    void OpenPending();
}
