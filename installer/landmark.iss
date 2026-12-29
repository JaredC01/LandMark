; LandMark installer (Inno Setup 6). Built by build.bat, which passes the version and paths.
; Per-user install, no administrator prompt.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef FileVersion
  #define FileVersion "0.0.0.0"
#endif
#ifndef SourceExe
  #define SourceExe "..\publish\LandMark.exe"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

[Setup]
; Never change AppId: Windows uses it to recognize upgrades of the same app.
AppId={{F809CEEC-9401-4A33-AF9E-B5D24192A35D}
AppName=LandMark
AppVersion={#AppVersion}
AppVerName=LandMark {#AppVersion}
AppPublisher=JaredC01
AppPublisherURL=https://github.com/JaredC01
AppSupportURL=https://github.com/JaredC01/LandMark
AppComments=Bookmark your clients. Land at zero every launch.
VersionInfoVersion={#FileVersion}
VersionInfoProductVersion={#FileVersion}
VersionInfoDescription=LandMark Setup
DefaultDirName={autopf}\LandMark
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
MinVersion=10.0.17763
OutputDir={#OutputDir}
OutputBaseFilename=LandMark-{#AppVersion}-setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\assets\LandMark.ico
WizardSmallImageFile=wizard-small-55.bmp,wizard-small-64.bmp,wizard-small-69.bmp,wizard-small-83.bmp,wizard-small-92.bmp,wizard-small-110.bmp,wizard-small-119.bmp,wizard-small-138.bmp
WizardImageFile=wizard-large-164.bmp,wizard-large-246.bmp,wizard-large-328.bmp
UninstallDisplayName=LandMark
UninstallDisplayIcon={app}\LandMark.exe
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
; Both are checked by default.
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"
Name: "startup"; Description: "Start LandMark when Windows starts"; GroupDescription: "Startup:"

[Files]
Source: "{#SourceExe}"; DestDir: "{app}"; DestName: "LandMark.exe"; Flags: ignoreversion
; SoundTouch (pitch for client audio, LGPL 2.1) stays a separate, replaceable file beside LandMark.exe.
Source: "{#SourceDir}\SoundTouchDLL_x64.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\native\soundtouch\COPYING.TXT"; DestDir: "{app}\licenses"; DestName: "SoundTouch-COPYING.txt"; Flags: ignoreversion
Source: "..\native\soundtouch\README.md"; DestDir: "{app}\licenses"; DestName: "SoundTouch-README.md"; Flags: ignoreversion
; The full user guide, installed as README.md, and the changelog. Neither is in the public repository (they live in
; the maintainer's working folder). tools/release.py copies them into release-docs\ when it stages a release, so a
; build from the public repository alone skips them.
Source: "..\release-docs\README.md"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist
Source: "..\release-docs\CHANGELOG.md"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist
; A private copy Setup runs to ask an already-running LandMark to close before upgrading.
Source: "{#SourceExe}"; DestName: "LandMark-close-helper.exe"; Flags: dontcopy

[Icons]
Name: "{autoprograms}\LandMark"; Filename: "{app}\LandMark.exe"; Comment: "Bookmark your clients. Land at zero every launch."
Name: "{autodesktop}\LandMark"; Filename: "{app}\LandMark.exe"; Comment: "Bookmark your clients. Land at zero every launch."; Tasks: desktopicon

[Registry]
; Start with Windows: written or removed to match the checkbox.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "LandMark"; ValueData: """{app}\LandMark.exe"" --tray"; Tasks: startup
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "LandMark"; Flags: deletevalue; Tasks: not startup
; LandMark reads this once at its next start so its own "Start with Windows" setting matches.
Root: HKCU; Subkey: "Software\LandMark"; ValueType: dword; ValueName: "InstallerStartWithWindows"; ValueData: 1; Flags: uninsdeletekey; Tasks: startup
Root: HKCU; Subkey: "Software\LandMark"; ValueType: dword; ValueName: "InstallerStartWithWindows"; ValueData: 0; Flags: uninsdeletekey; Tasks: not startup

[Run]
Filename: "{app}\LandMark.exe"; Description: "Launch LandMark"; Flags: nowait postinstall skipifsilent
; An update LandMark started itself (/RELAUNCH=1): open it again, since Setup shows no pages to ask on.
Filename: "{app}\LandMark.exe"; Flags: nowait; Check: Relaunch

[Code]
const
  LandMarkMutex = 'Local\LandMark.SingleInstance';
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';

var
  ClosedExe: String;
  Installed: Boolean;

// LandMark started this Setup to update itself.
function Relaunch: Boolean;
begin
  Result := ExpandConstant('{param:RELAUNCH|0}') = '1';
end;

function WaitForLandMarkToClose(Seconds: Integer): Boolean;
var
  I: Integer;
begin
  for I := 1 to Seconds * 4 do
  begin
    if not CheckForMutexes(LandMarkMutex) then
    begin
      Result := True;
      Exit;
    end;
    Sleep(250);
  end;
  Result := not CheckForMutexes(LandMarkMutex);
end;

procedure AskLandMarkToClose(Exe: String);
var
  ResultCode: Integer;
begin
  if FileExists(Exe) then
    Exec(Exe, '--exit', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

// Before installing: close a running LandMark (any copy) so its file can be replaced.
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if CheckForMutexes(LandMarkMutex) then
  begin
    ExtractTemporaryFile('LandMark-close-helper.exe');
    AskLandMarkToClose(ExpandConstant('{tmp}\LandMark-close-helper.exe'));
    if WaitForLandMarkToClose(10) then
      ClosedExe := ExpandConstant('{app}\LandMark.exe')
    else
      Result := 'LandMark is still running. Right-click its tray icon, choose Quit, then run Setup again.';
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    Installed := True;
end;

// An update that failed after closing LandMark: open the version that's still there.
procedure DeinitializeSetup();
var
  ResultCode: Integer;
begin
  if Relaunch and (ClosedExe <> '') and (not Installed) and FileExists(ClosedExe) then
    Exec(ClosedExe, '', '', SW_SHOWNORMAL, ewNoWait, ResultCode);
end;

// Before uninstalling: close LandMark so its file can be removed.
function InitializeUninstall(): Boolean;
begin
  Result := True;
  if CheckForMutexes(LandMarkMutex) then
  begin
    AskLandMarkToClose(ExpandConstant('{app}\LandMark.exe'));
    if not WaitForLandMarkToClose(10) then
    begin
      MsgBox('LandMark is still running. Right-click its tray icon, choose Quit, then try again.', mbError, MB_OK);
      Result := False;
    end;
  end;
end;

// After uninstalling: remove Start with Windows, and offer to delete layouts and settings (default: keep).
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  SettingsDir: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    RegDeleteValue(HKEY_CURRENT_USER, RunKey, 'LandMark');
    SettingsDir := ExpandConstant('{userappdata}\LandMark');
    if (not UninstallSilent) and DirExists(SettingsDir) then
      if MsgBox('Also delete your LandMark layouts and settings?' + #13#10#13#10 +
                'Choose No to keep them for a future install.', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        DelTree(SettingsDir, True, True, True);
  end;
end;
