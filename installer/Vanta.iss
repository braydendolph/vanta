; Vanta setup (Inno Setup 6). Built in CI: iscc /DAppVersion=x.y.z /DSourceDir=..\dist\Vanta installer\Vanta.iss
; Per-user install, no admin prompt: %LOCALAPPDATA%\Programs\Vanta

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\Vanta"
#endif

[Setup]
AppId={{6B0E5A47-1C9B-4E0B-9D2E-5A1B7C3D9E11}
AppName=Vanta
AppVersion={#AppVersion}
AppVerName=Vanta {#AppVersion}
AppPublisher=Brayden Dolph
AppPublisherURL=https://github.com/braydendolph/vanta
AppSupportURL=https://github.com/braydendolph/vanta/issues
DefaultDirName={localappdata}\Programs\Vanta
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
DisableWelcomePage=no
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
OutputDir=..\out
OutputBaseFilename=VantaSetup
SetupIconFile=..\assets\vanta.ico
UninstallDisplayIcon={app}\Vanta.exe
UninstallDisplayName=Vanta
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
CloseApplications=no
LicenseFile=..\LICENSE

[Messages]
WelcomeLabel2=This installs Vanta {#AppVersion}: a clear taskbar and a clean desktop for Windows 11.%n%nIt installs for your account only and doesn't need admin rights.

[Tasks]
Name: "desktopicon"; Description: "Add a desktop shortcut"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "install.ps1,Install.cmd"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\Vanta"; Filename: "{app}\Vanta.exe"; WorkingDir: "{app}"
Name: "{userdesktop}\Vanta"; Filename: "{app}\Vanta.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\VantaEngine.exe"; Flags: nowait runasoriginaluser
Filename: "{app}\Vanta.exe"; Description: "Open Vanta"; Flags: nowait postinstall skipifsilent runasoriginaluser
; In-app updates run setup silently with /UPDATE=1: open Vanta again afterwards.
Filename: "{app}\Vanta.exe"; Flags: nowait runasoriginaluser; Check: IsAppUpdate

[UninstallRun]
Filename: "{cmd}"; Parameters: "/c taskkill /f /im Vanta.exe & taskkill /f /im VantaEngine.exe"; Flags: runhidden waituntilterminated; RunOnceId: "StopVanta"
; Put desktop folders back to their own Windows icons (engine stopped first so it cannot re-apply them).
Filename: "{app}\Vanta.exe"; Parameters: "--folder-icons --restore"; Flags: runhidden waituntilterminated; RunOnceId: "RestoreFolders"

[UninstallDelete]
Type: files; Name: "{userprograms}\Vanta Apps.lnk"
Type: filesandordirs; Name: "{app}"

[Code]
function IsAppUpdate(): Boolean;
begin
  Result := ExpandConstant('{param:UPDATE|0}') = '1';
end;

procedure StopVanta();
var
  Code: Integer;
begin
  { Close the settings window and quit the engine so their files can be replaced.
    The taskbar hook Explorer has loaded is a separate copy under %LOCALAPPDATA%\Vanta\hook, so it never blocks this. }
  Exec(ExpandConstant('{cmd}'), '/c taskkill /f /im Vanta.exe & taskkill /f /im VantaEngine.exe', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Sleep(800);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopVanta();
  Result := '';
end;
