<p align="center">
  <img src="assets/vanta.png" width="96" alt="Vanta logo">
</p>

<h1 align="center">Vanta</h1>

<p align="center">A clear taskbar and a clean desktop for Windows 11, with almost no memory use.</p>

---

## What it does

**Taskbar**
- Fully clear over your desktop.
- **Glass** behind maximized and full-screen apps: practically see-through, with just enough blur to set the taskbar apart.
- An optional look of its own while Start or Search is open.
- Each look can be Clear, Glass, Blur or Tint. Blur and Tint come with your choice of color and strength.
- Works with auto-hide.
- Windows' own taskbar options in one place: auto-hide, alignment, search, Task view, widgets, button combining and multiple displays.

**Desktop**: four ways to keep icons off your wallpaper:

| Method | What happens | Files move? |
|---|---|---|
| Quick hide | Same as turning off *Show desktop icons* | No |
| Peek | Hidden until you double-click the desktop or press **Ctrl + Alt + Z**, then they hide again (after a timer, or when you peek again) | No |
| Stash | Everything moves into a *Desktop Stash* folder next to your Desktop (OneDrive-aware) | Yes, and one click puts it all back |
| Pick and hide | Choose single items to hide | No |

**Start menu**: layout, what Start recommends, transparency and accent color, and a one-click Start restart.

## Why it's light

Vanta is two programs:

- **VantaEngine.exe** is a tiny C++ background process, around 1–3 MB of RAM. It reacts to Windows events (a window maximizing, Start opening) instead of constantly checking, so it sits at 0% CPU.
- **Vanta.exe** is the settings app (WinUI 3). It only runs while its window is open and uses nothing once you close it.

## Install

1. Download `Vanta-portable-x64.zip` from [Releases](https://github.com/braydendolph/vanta/releases) and extract it.
2. Double-click `Install.cmd`. It copies Vanta to `%LOCALAPPDATA%\Programs\Vanta` (no admin needed), adds a *Vanta* Start menu shortcut you can pin, offers a desktop shortcut, and starts the engine.

To uninstall, use *Settings > Apps > Installed apps > Vanta > Uninstall*. Your settings stay in `%LOCALAPPDATA%\Vanta` unless you run `install.ps1 -Uninstall -RemoveSettings`.

Prefer portable? Skip the installer and run `Vanta.exe` from wherever you extracted it; it adds the Start menu shortcut itself.

## How the taskbar effect works

The taskbar look comes from Windows' `SetWindowCompositionAttribute` accent API (clear, blur, acrylic). On the modern Windows 11 taskbar, Explorer also draws its own background in XAML, which would cover that effect. `Vanta.Tap.dll` is loaded into Explorer through Windows' XAML diagnostics interface and hides just those background layers.

The moment the engine pauses, quits or crashes, the hook puts the taskbar background back, so the taskbar never gets stuck looking broken. This is the same approach TranslucentTB uses; Vanta's implementation is written from scratch.

More detail is in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Repository layout

```
vanta/
├── src/
│   ├── CMakeLists.txt        builds the engine and the hook
│   ├── engine/               VantaEngine.exe (C++, Win32)
│   │   ├── main.cpp          message loop, Windows event hooks, Peek
│   │   ├── Config.*          reads %LOCALAPPDATA%\Vanta\config.ini
│   │   ├── Taskbar.*         finds taskbars, decides their state, applies the look
│   │   ├── TapInjector.*     loads the hook into Explorer on Windows 11
│   │   ├── DesktopIcons.*    show / hide desktop icons
│   │   └── Tray.*            tray icon, Start with Windows
│   ├── tap/                  Vanta.Tap.dll (C++/WinRT, runs inside Explorer)
│   └── settings/             Vanta.exe (C#, WinUI 3)
│       ├── Pages/            Home, Taskbar, Desktop, Start menu, Behavior, About
│       ├── Services/         config file, engine control, Windows settings, desktop files
│       └── Controls/         shared styles, settings row, look editor
├── assets/                   logo and icons
├── docs/                     how it works
└── .github/workflows/        builds every push; tags publish a release
```

## Building

Every push is built on GitHub Actions (`.github/workflows/build.yml`). A commit on `main` whose message contains `[release]` publishes a release, tagged with the `<Version>` in `src/settings/Vanta.Settings.csproj`.

To build locally you need Visual Studio 2022 with *Desktop development with C++*, the Windows SDK, CMake and the .NET 8 SDK:

```powershell
cmake -S src -B build -A x64
cmake --build build --config Release
msbuild src/settings/Vanta.Settings.csproj /restore /t:Publish /p:Configuration=Release /p:Platform=x64 /p:RuntimeIdentifier=win-x64 /p:SelfContained=true /p:PublishDir=dist\Vanta\
copy build\Release\VantaEngine.exe, build\Release\Vanta.Tap.dll dist\Vanta\
```

## License

MIT. Free for anyone to use, change and share.
