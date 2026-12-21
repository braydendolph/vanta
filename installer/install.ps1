<#
  Vanta installer / uninstaller (per user, no admin needed).

  Install:    run Install.cmd from the unzipped folder (or: powershell -ExecutionPolicy Bypass -File install.ps1)
  Options:    -DesktopShortcut / -NoDesktopShortcut   skip the question about a desktop shortcut
              -Quiet                                  no questions, no window at the end
  Uninstall:  Settings > Apps > Installed apps > Vanta > Uninstall
              (or: install.ps1 -Uninstall [-RemoveSettings])
#>
[CmdletBinding()]
param(
    [switch]$Uninstall,
    [switch]$DesktopShortcut,
    [switch]$NoDesktopShortcut,
    [switch]$RemoveSettings,
    [switch]$Quiet
)

$ErrorActionPreference = 'Stop'
$AppName   = 'Vanta'
$Dest      = Join-Path $env:LOCALAPPDATA 'Programs\Vanta'
$UninstKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Vanta'
# Known-folder lookups follow OneDrive redirection of the Desktop.
$StartMenu = Join-Path ([Environment]::GetFolderPath('Programs')) 'Vanta.lnk'
$DesktopLnk = Join-Path ([Environment]::GetFolderPath('Desktop')) 'Vanta.lnk'

function Say($text) { if (-not $Quiet) { Write-Host $text } }

function Stop-Vanta {
    # Ask the engine to quit cleanly (it puts the taskbar and desktop icons back), then make sure.
    try {
        $ev = [System.Threading.EventWaitHandle]::OpenExisting('Local\Vanta.Engine.Quit')
        [void]$ev.Set(); $ev.Dispose()
        for ($i = 0; $i -lt 30 -and (Get-Process VantaEngine -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 100 }
    } catch { }
    Get-Process VantaEngine, Vanta -ErrorAction SilentlyContinue | Where-Object { $_.Id -ne $PID } |
        ForEach-Object { try { $_.Kill(); $_.WaitForExit(3000) } catch { } }
}

function New-Shortcut($path, $target) {
    $shell = New-Object -ComObject WScript.Shell
    $lnk = $shell.CreateShortcut($path)
    $lnk.TargetPath = $target
    $lnk.WorkingDirectory = Split-Path $target
    $lnk.IconLocation = "$target,0"
    $lnk.Description = 'Vanta - taskbar and desktop customization'
    $lnk.Save()
    [void][Runtime.InteropServices.Marshal]::ReleaseComObject($shell)
}

if ($Uninstall) {
    Say 'Removing Vanta...'
    Stop-Vanta
    # Give the desktop folders their Windows icons back (Vanta points their desktop.ini at its own).
    $vexe = Join-Path $Dest 'Vanta.exe'
    if (Test-Path $vexe) { try { Start-Process $vexe -ArgumentList '--folder-icons', '--restore' -Wait -WindowStyle Hidden } catch { } }
    Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name Vanta -ErrorAction SilentlyContinue
    Remove-Item $StartMenu, $DesktopLnk, (Join-Path (Split-Path $StartMenu) 'Vanta Apps.lnk') -Force -ErrorAction SilentlyContinue
    Remove-Item $UninstKey -Recurse -Force -ErrorAction SilentlyContinue
    Set-Location $env:TEMP
    Remove-Item $Dest -Recurse -Force -ErrorAction SilentlyContinue
    if ($RemoveSettings) {
        # The hook copy Explorer has loaded stays locked until Explorer restarts; skip what can't go.
        Get-ChildItem (Join-Path $env:LOCALAPPDATA 'Vanta') -Recurse -File -ErrorAction SilentlyContinue |
            ForEach-Object { Remove-Item $_.FullName -Force -ErrorAction SilentlyContinue }
    }
    Say 'Vanta is uninstalled.'
    exit 0
}

$Source = $PSScriptRoot
if (-not (Test-Path (Join-Path $Source 'Vanta.exe')) -or -not (Test-Path (Join-Path $Source 'VantaEngine.exe'))) {
    throw "Run this from the unzipped Vanta folder (Vanta.exe and VantaEngine.exe must be next to install.ps1)."
}

Say "Installing Vanta to $Dest"
Stop-Vanta

$same = (Resolve-Path $Source).Path.TrimEnd('\') -ieq $Dest.TrimEnd('\')
if (-not $same) {
    if (Test-Path $Dest) {
        # Replace the old files but keep the folder (and anything the user put there) in place.
        # A file still in use (e.g. an old Vanta.Tap.dll that Explorer has loaded) can't be deleted,
        # but Windows allows renaming it, so move it aside and the new copy can take its place.
        Get-ChildItem $Dest -Recurse -File -Force | ForEach-Object {
            try { Remove-Item $_.FullName -Force -ErrorAction Stop }
            catch { try { Rename-Item $_.FullName ($_.Name + '.old' + [DateTime]::Now.Ticks) -ErrorAction Stop } catch { } }
        }
        Get-ChildItem $Dest -Directory -Force | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    }
    New-Item -ItemType Directory -Force $Dest | Out-Null
    $tries = 0
    while ($true) {
        try { Copy-Item (Join-Path $Source '*') $Dest -Recurse -Force -ErrorAction Stop; break }
        catch { if (++$tries -ge 5) { throw "Couldn't copy Vanta's files (something is still using them). Close Vanta and try again. $_" }; Stop-Vanta; Start-Sleep -Milliseconds 800 }
    }
}
# Files from a downloaded zip carry the "came from the internet" mark; clear it so Windows doesn't nag.
Get-ChildItem $Dest -Recurse -File | Unblock-File -ErrorAction SilentlyContinue

$exe = Join-Path $Dest 'Vanta.exe'
$engine = Join-Path $Dest 'VantaEngine.exe'

New-Shortcut $StartMenu $exe
Say '  Start menu shortcut added (right-click it to pin to Start or the taskbar).'

$wantDesktop = $DesktopShortcut
if (-not $DesktopShortcut -and -not $NoDesktopShortcut -and -not $Quiet) {
    $wantDesktop = (Read-Host '  Add a desktop shortcut too? (y/N)') -match '^(y|yes)$'
}
if ($wantDesktop) { New-Shortcut $DesktopLnk $exe; Say '  Desktop shortcut added.' }

$version = (Get-Item $exe).VersionInfo.ProductVersion
if ($version) { $version = ($version -split '\+')[0] }
$sizeKB = [int]((Get-ChildItem $Dest -Recurse -File | Measure-Object Length -Sum).Sum / 1KB)
$uninstallCmd = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$Dest\install.ps1`" -Uninstall"
New-Item $UninstKey -Force | Out-Null
$props = @{
    DisplayName          = $AppName
    DisplayVersion       = "$version"
    Publisher            = 'Brayden Dolph'
    DisplayIcon          = "$exe,0"
    InstallLocation      = $Dest
    UninstallString      = $uninstallCmd
    QuietUninstallString = "$uninstallCmd -Quiet"
    URLInfoAbout         = 'https://github.com/braydendolph/vanta'
    HelpLink             = 'https://github.com/braydendolph/vanta/issues'
}
foreach ($k in $props.Keys) { Set-ItemProperty $UninstKey -Name $k -Value $props[$k] }
foreach ($k in 'NoModify', 'NoRepair') { New-ItemProperty $UninstKey -Name $k -Value 1 -PropertyType DWord -Force | Out-Null }
New-ItemProperty $UninstKey -Name EstimatedSize -Value $sizeKB -PropertyType DWord -Force | Out-Null
Say '  Added to Settings > Apps so it can be uninstalled like any other app.'

Start-Process $engine -WorkingDirectory $Dest
Say '  Engine started.'
if (-not $Quiet) { Start-Process $exe -WorkingDirectory $Dest }
Say 'Done. Vanta is installed.'
