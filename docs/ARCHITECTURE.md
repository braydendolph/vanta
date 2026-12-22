# How Vanta works

## The pieces

```
 Vanta.exe (settings, only while open)
     │  writes %LOCALAPPDATA%\Vanta\config.ini
     │  signals  Local\Vanta.Engine.Reload
     ▼
 VantaEngine.exe (always on, ~1–3 MB)
     │  SetWindowCompositionAttribute on Shell_TrayWnd / Shell_SecondaryTrayWnd
     │  WM_COMMAND 0x7402 to the desktop view (show/hide icons)
     │  InitializeXamlDiagnosticsEx → loads Vanta.Tap.dll into Explorer (Windows 11 22H2+)
     ▼
 Vanta.Tap.dll (inside explorer.exe)
        hides Taskbar.TaskbarBackground › BackgroundFill / BackgroundStroke
        while the engine holds Local\Vanta.Tap.Hold
```

## Engine

- **No polling.** It listens with `SetWinEventHook` for:
  - foreground changes
  - minimize and restore
  - show, hide, destroy, cloak and uncloak
  - window moves

  Each event schedules one state check 40 ms later, so a burst of events costs one check.
- **State per taskbar.** For each taskbar's monitor:
  - If Start or Search is in front, the state is *Start*.
  - Otherwise, if any visible, uncloaked app window is maximized or covers the whole monitor, the state is *Maximized*.
  - Otherwise the state is *Desktop*.
- **Looks.**
  - *Clear* is `ACCENT_ENABLE_TRANSPARENTGRADIENT` with zero alpha.
  - *Glass* is acrylic with a near-zero tint: practically clear, with a faint blur.
  - *Tint* is the same accent as *Clear*, with a color.
  - *Blur* is `ACCENT_ENABLE_ACRYLICBLURBEHIND` (Windows 10 and build 22000: `ACCENT_ENABLE_BLURBEHIND`) plus, from 22H2, DWM's transient-window system backdrop. That backdrop ignores the accent's tint, so with the hook loaded the tint (color and strength) is painted by the hook as a see-through XAML layer over the blur, and the accent carries none.
  - *Border off* hides `BackgroundStroke` (opacity 0 and collapsed, put back if Explorer's visual states show it again) and the DWM window outline.
- **Self-healing.**
  - Explorer can reset the accent, so the last look is re-applied every second. That's one cheap call per taskbar.
  - On `TaskbarCreated` (Explorer restarted), the engine reloads everything.
- **Memory.** Static C runtime, no frameworks. The working set is trimmed after startup.

## Taskbar hook (TAP)

On the XAML taskbar, Explorer paints its own background above the DWM effect. The engine calls `InitializeXamlDiagnosticsEx` with Explorer's process ID and the path to `Vanta.Tap.dll`. Windows loads the DLL into Explorer and hands it an `IXamlDiagnostics` site.

The hook then subscribes to the visual tree, finds the two background rectangles under `Taskbar.TaskbarBackground`, and sets their opacity to 0.

A watcher thread waits on the engine's `Local\Vanta.Tap.Hold` mutex. When the mutex is released (pause or quit) or abandoned (crash), the hook restores the rectangles. When the engine comes back it signals `Local\Vanta.Tap.Rehide`.

## Desktop

- **Quick hide** and **Peek** use the shell's own *Show desktop icons* command, so nothing moves.
- **Peek** uses:
  - a `RegisterHotKey` hotkey
  - a low-level mouse hook, installed only while Peek is on, to spot a double-click on the empty desktop
- **Stash** and **Pick and hide** live in the settings app:
  - **Stash** moves items to a `Desktop Stash` folder beside the real Desktop folder. It uses the known-folder path, so a Desktop moved into OneDrive keeps syncing. A small manifest remembers original names.
  - **Pick and hide** toggles the Hidden attribute on chosen items.

## Vanta Apps and folder popups

- `Vanta.exe --launcher` opens **Vanta Apps**, a Launchpad-style overlay listing `shell:AppsFolder` (Start's All apps) plus desktop shortcuts, with search. It is its own short-lived process; a Start menu shortcut `Vanta Apps` (own icon and AppUserModelID, so it can be pinned) is kept in sync by the settings app.
- **Folders as app grids:** the engine's single low-level mouse hook (the same one Peek uses) handles it. On a first click on the desktop icons, if the cache is older than 2 s, a thread-pool job reads every icon's name and exact bounds (icon + label) through Active Accessibility and keeps the real folders. If the second click of a double-click lands inside a cached folder rect, the hook swallows it (plus a quick third click, so Explorer never sees a double-click) and posts to the main thread. The main thread hands the request to a waiting popup process by `WM_COPYDATA`, or starts `Vanta.exe --folder "<path>" --at l,t,r,b`. A popup hides when dismissed (memory trimmed) and exits after 10 minutes idle; a single click on a folder icon pre-starts one hidden (`--folder-warm`) so the double-click opens instantly.
- **Glass look:** popup windows are per-pixel transparent (a transparent system backdrop); the card is a rounded (26 px) XAML shape holding a snapshot of the screen behind it under an in-app acrylic brush, so corners are smooth at any radius. `Program.Main` hands a new `--folder` / `--launcher` launch to the waiting window over `WM_COPYDATA` before the UI framework even starts.

## Folders (0.5)

- **Folder window:** double-clicking a desktop folder opens a small rounded pop-out window (`Vanta.exe --folder`, reused while warm). The window is cut to its 26 px card shape and its bottom layer is a capture of the desktop behind it; looks are *Clear* (default, sharp), *Glass* and *Blur* (the capture blurred in-process, so there is no edge halo). While the window is dragged it is excluded from screen capture so the glass can follow. Click the title to rename the real folder.
- **Folder style:** `Vanta.exe --folder-icons` (headless) points each desktop folder's `desktop.ini` `IconResource` at an icon in `%LOCALAPPDATA%\Vanta\folder-icons`: B renders a glass tile with the first four apps, A uses the bundled Mac folder, C (or Vanta folders off, or `--restore` on uninstall) puts back what was there before (saved in `folders.ini`). The engine runs it at start-up, when the setting changes, and when the desktop changes (change notification, debounced 4 s).

## Config file

`%LOCALAPPDATA%\Vanta\config.ini`:

```ini
[General]
Paused=0
StartWithWindows=1
TrayIcon=1

[Taskbar]
Enabled=1
DesktopMode=clear      ; clear | glass | blur | tint
DesktopColor=#00000000 ; #AARRGGBB
MaximizedMode=blur
MaximizedColor=#26101418
StartState=1
StartMode=clear
StartColor=#00000000
DockHover=0            ; app icons grow under the pointer (hook)
DockScale=125          ; hovered icon size in percent, 110..140

[Effects]              ; all on by default
TaskbarSlide=1         ; auto-hide reveal: the hook eases the taskbar content up (composition Translation.Y)
TaskbarSlideMs=150     ; 80..600
PeekCascade=1          ; Peek: icons appear/leave in a wave (engine grows/shrinks the icon list window region)
FollowWindows=0        ; 1 = skip the effects while Windows' Animation effects is off

[Desktop]
Icons=0                ; 0 show, 1 quick hide, 2 peek
PeekModifiers=3        ; Ctrl + Alt
PeekKey=72             ; H
PeekDoubleClick=1
PeekSeconds=10
FolderGrids=1          ; "Vanta folders": double-click a desktop folder opens Vanta's folder window

[Folders]
Style=b                ; b glass tile with previews | a Mac folder | c Windows folder
Look=clear             ; clear | glass | blur (folder window and Vanta Apps)
Rename=1

[Launcher]
StartMenuShortcut=1
```
