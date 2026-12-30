#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif
#ifndef MyFileVersion
  #define MyFileVersion "1.0.0.0"
#endif
#ifndef MyArch
  #define MyArch "x64"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish\win-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

[Setup]
AppId=WinomaUpdate
AppName=Winoma Update
AppVersion={#MyAppVersion}
AppVerName=Winoma Update {#MyAppVersion}
AppPublisher=Winoma Update
AppPublisherURL=https://github.com/winomaupdate/winoma-update
AppSupportURL=https://github.com/winomaupdate/winoma-update/issues
AppUpdatesURL=https://github.com/winomaupdate/winoma-update/releases
VersionInfoVersion={#MyFileVersion}
VersionInfoProductName=Winoma Update
VersionInfoProductVersion={#MyFileVersion}
VersionInfoProductTextVersion={#MyAppVersion}
VersionInfoCompany=Winoma Update
VersionInfoDescription=Winoma Update Installer
DefaultDirName={localappdata}\Programs\winoma-update
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=lowest
OutputDir={#OutputDir}
OutputBaseFilename=WinomaUpdate-{#MyAppVersion}-{#MyArch}-setup
SetupIconFile=..\assets\icon.ico
WizardImageFile=wizard-large.bmp
WizardSmallImageFile=wizard-small.bmp
UninstallDisplayIcon={app}\winoma-update.exe
UninstallDisplayName=Winoma Update
LicenseFile=..\LICENSE
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
MinVersion=10.0.22000
CloseApplications=no
#if MyArch == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Messages]
LicenseLabel=MIT License
LicenseLabel3=Winoma Update is free, open-source software licensed under the MIT License.
SelectTasksDesc=All optional features are off by default.
SelectTasksLabel2=Tick any optional features you want to enable (you can also change them later in settings.json):

[Tasks]
Name: "prefetch"; Description: "Pre-fetch: check for updates and download app installers in the background"; GroupDescription: "Background:"; Flags: unchecked
Name: "optional_wu"; Description: "Preview releases: monthly Windows preview updates"; GroupDescription: "Windows Update:"; Flags: unchecked
Name: "drivers"; Description: "Optional updates: hardware drivers and firmware from Windows Update"; GroupDescription: "Windows Update:"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\Winoma Update"; Filename: "{sys}\conhost.exe"; Parameters: """{app}\winoma-update.exe"" --hosted"; WorkingDir: "{app}"; IconFilename: "{app}\winoma-update.exe"; Comment: "Update Windows and every winget app"

[Run]
Filename: "{app}\winoma-update.exe"; Parameters: "{code:InstallSetupArgs}"; Flags: runhidden waituntilterminated
Filename: "{sys}\conhost.exe"; Parameters: """{app}\winoma-update.exe"" --hosted"; Description: "Launch Winoma Update"; Flags: nowait postinstall skipifsilent unchecked

[UninstallRun]
Filename: "{app}\winoma-update.exe"; Parameters: "--uninstall-cleanup"; RunOnceId: "WinomaUpdateCleanup"; Flags: runhidden waituntilterminated

[Code]
const
  EVENT_MODIFY_STATE = $0002;
  SYNCHRONIZE = $00100000;

function OpenEventW(dwDesiredAccess: DWORD; bInheritHandle: BOOL; lpName: string): THandle;
  external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(hEvent: THandle): BOOL;
  external 'SetEvent@kernel32.dll stdcall';
function OpenMutexW(dwDesiredAccess: DWORD; bInheritHandle: BOOL; lpName: string): THandle;
  external 'OpenMutexW@kernel32.dll stdcall';
function CloseHandle(hObject: THandle): BOOL;
  external 'CloseHandle@kernel32.dll stdcall';

function MutexHeld(Name: string): Boolean;
var
  H: THandle;
begin
  H := OpenMutexW(SYNCHRONIZE, False, Name);
  Result := H <> 0;
  if Result then
    CloseHandle(H);
end;

procedure SignalStop(Name: string);
var
  H: THandle;
begin
  H := OpenEventW(EVENT_MODIFY_STATE, False, Name);
  if H <> 0 then
  begin
    SetEvent(H);
    CloseHandle(H);
  end;
end;

function EnsureNotRunning(): Boolean;
var
  I, ResultCode: Integer;
begin
  if MutexHeld('Local\winoma-update') then
  begin
    SuppressibleMsgBox('Winoma Update is currently running. Close its window first, then try again.', mbError, MB_OK, IDOK);
    Result := False;
    Exit;
  end;

  SignalStop('Local\winoma-update-later-stop');
  SignalStop('Local\winoma-update-prepare-stop');
  Exec(ExpandConstant('{sys}\schtasks.exe'), '/End /TN "Winoma Update Prepare"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

  for I := 1 to 40 do
  begin
    if (not MutexHeld('Local\winoma-update-later')) and (not MutexHeld('Local\winoma-update-prepare')) then
      Break;
    Sleep(250);
  end;

  if MutexHeld('Local\winoma-update-later') or MutexHeld('Local\winoma-update-prepare') then
  begin
    SuppressibleMsgBox('Winoma Update is still finishing a background task. Try again in a minute.', mbError, MB_OK, IDOK);
    Result := False;
    Exit;
  end;

  Result := True;
end;

function InstallSetupArgs(Param: string): string;
begin
  Result := '--install-setup';
  if WizardIsTaskSelected('prefetch') then
    Result := Result + ' --task'
  else
    Result := Result + ' --no-task';
  if WizardIsTaskSelected('optional_wu') then
    Result := Result + ' --optional';
  if WizardIsTaskSelected('drivers') then
    Result := Result + ' --drivers';
end;

function InitializeSetup(): Boolean;
begin
  Result := EnsureNotRunning();
end;

function InitializeUninstall(): Boolean;
begin
  Result := EnsureNotRunning();
end;
