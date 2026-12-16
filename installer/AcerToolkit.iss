; Acer Toolkit's Setup.exe, built with Inno Setup 7 (https://jrsoftware.org/isinfo.php).
;
; Publish the self-contained app and its service first, then compile this script (from the repository root):
;   dotnet publish src\AcerToolkit.WPF -c Release -o out\portable -p:SelfContained=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
;   dotnet publish src\AcerToolkit.Service -c Release -o out\portable -p:SelfContained=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
;   iscc installer\AcerToolkit.iss /DVersion=1.2.3
; It writes installer\bin\AcerToolkit-Setup.exe. /DAppDir=<folder> takes the two exes from another folder.
;
; /DService=rust installs the Rust service instead of the C# one (still being tested; C# stays the default). Build it
; first with "cargo build --release" in rust\; /DRustDir=<folder> takes it from another folder. It is installed as
; AcerToolkit.Service.exe, with the same name, folders and pipe, so either service replaces the other.
;
; Pages: licence, folder (first install only; updates keep the folder), shortcuts (Start menu on, desktop off), ready,
; progress, and "Run Acer Toolkit now" at the end. Silent installs (the updater runs /SILENT) keep the folder and
; shortcuts chosen last time. The updater finds the folder through this installer's entry in Settings > Apps.
;
; Setup installs and starts the Acer Toolkit service (AcerToolkit.Service.exe, LocalSystem, started at boot), which drives
; the hardware; the app runs as the user and talks to it. The service's settings and logs are in ProgramData\AcerToolkit.

#ifndef Version
  #define Version "1.0.0"
#endif
#ifndef AppDir
  #define AppDir "..\out\portable"
#endif
#ifndef Service
  #define Service "csharp"
#endif
#if Service != "csharp" && Service != "rust"
  #error Service must be csharp or rust
#endif
#ifndef RustDir
  #define RustDir "..\rust\target\release"
#endif
; Windows file versions are numbers only: 1.2.3-beta.1 is 1.2.3.
#if Pos("-", Version) > 0
  #define NumericVersion Copy(Version, 1, Pos("-", Version) - 1)
#else
  #define NumericVersion Version
#endif

[Setup]
AppId={{456F75FE-04FC-40E0-838A-09E10EB1B508}
AppName=Acer Toolkit
AppVersion={#Version}
AppVerName=Acer Toolkit {#Version}
AppPublisher=AcerToolkit contributors
AppPublisherURL=https://github.com/phucho0237/AcerToolkit
AppSupportURL=https://github.com/phucho0237/AcerToolkit/issues
AppUpdatesURL=https://github.com/phucho0237/AcerToolkit/releases
AppCopyright=AcerToolkit contributors. GNU GPL v3.0.
VersionInfoVersion={#NumericVersion}
VersionInfoProductTextVersion={#Version}
VersionInfoDescription=Acer Toolkit Setup
DefaultDirName={autopf}\Acer Toolkit
DisableDirPage=auto
DisableProgramGroupPage=yes
LicenseFile=License.rtf
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
WizardImageFile=WizardImage.bmp,WizardImage@2x.bmp
WizardSmallImageFile=WizardSmall.bmp,WizardSmall@2x.bmp
#if Ver >= EncodeVer(7, 0, 0)
; Light or dark, as Windows is set (Inno Setup 7). Inno Setup 6 builds the light one.
WizardStyle=modern dynamic
WizardSmallImageFileDynamicDark=WizardSmallDark.bmp,WizardSmallDark@2x.bmp
#else
WizardStyle=modern
#endif
SetupIconFile=..\src\AcerToolkit.WPF\Assets\icon.ico
UninstallDisplayName=Acer Toolkit
UninstallDisplayIcon={app}\AcerToolkit.exe
OutputDir=bin
OutputBaseFilename=AcerToolkit-Setup
Compression=lzma2/max
SolidCompression=yes
; The running app is closed, and the service stopped (handing the fans back), by "AcerToolkit.exe --quit" below.
CloseApplications=no
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "startmenu"; Description: "Create a &Start menu shortcut"; GroupDescription: "Shortcuts:"
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Shortcuts:"; Flags: unchecked

[Files]
Source: "{#AppDir}\AcerToolkit.exe"; DestDir: "{app}"; Flags: ignoreversion
; The service, which drives the hardware: installed and started by [Run] below.
#if Service == "rust"
Source: "{#RustDir}\acertoolkit-service.exe"; DestDir: "{app}"; DestName: "AcerToolkit.Service.exe"; Flags: ignoreversion
#else
Source: "{#AppDir}\AcerToolkit.Service.exe"; DestDir: "{app}"; Flags: ignoreversion
#endif
Source: "..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion
; Checks the folders above an install folder outside Program Files (see AncestorProblem); not installed.
Source: "check-install-folder.ps1"; Flags: dontcopy

[Icons]
Name: "{autoprograms}\Acer Toolkit"; Filename: "{app}\AcerToolkit.exe"; Comment: "Fans, power modes, keyboard lighting and battery for the Nitro 5 AN515-57 and AN515-55"; Tasks: startmenu
Name: "{autodesktop}\Acer Toolkit"; Filename: "{app}\AcerToolkit.exe"; Comment: "Fans, power modes, keyboard lighting and battery for the Nitro 5 AN515-57 and AN515-55"; Tasks: desktopicon

[InstallDelete]
; Installing again with a shortcut unticked removes the one made last time.
Type: files; Name: "{autoprograms}\Acer Toolkit.lnk"; Tasks: not startmenu
Type: files; Name: "{autodesktop}\Acer Toolkit.lnk"; Tasks: not desktopicon

[Run]
; Installs the service from this folder (or points it here), removes 1.0's elevated logon tasks, and starts it.
Filename: "{app}\AcerToolkit.exe"; Parameters: "--install-service"; StatusMsg: "Starting the Acer Toolkit service..."; Flags: runhidden waituntilterminated
; The app runs as the user who started Setup, not as the administrator who answered its UAC prompt.
Filename: "{app}\AcerToolkit.exe"; Description: "Run Acer Toolkit now"; Flags: nowait postinstall skipifsilent runasoriginaluser
; An update from inside the app (/RELAUNCH=1) starts it again.
Filename: "{app}\AcerToolkit.exe"; Flags: nowait runasoriginaluser; Check: Relaunching

[UninstallRun]
; Closes the app, stops and removes the service (handing the fans back), and removes Start with Windows.
Filename: "{app}\AcerToolkit.exe"; Parameters: "--uninstall"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveAutostart"

[Code]
const
  UninstallKey = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall';
  { check-install-folder.ps1's exit code for "safe"; anything else refuses the folder. }
  FolderCheckSafe = 100;
  { Starts the line of Setup's log (/LOG) that says why it refused the folder: the app's updater reads it
    (Updater.RefusalMarker). }
  RefusalMarker = 'Acer Toolkit Setup refused the folder: ';
  FileAttributeReparsePoint = $400;
  { Setup.exe up to 1.0.2-beta.2 was a WiX bundle around an MSI. }
  OldBundleUpgradeCode = '{6F8673C9-402C-4E09-B9D2-2BA30D2EDE7B}';

function SetEnvironmentVariable(lpName, lpValue: String): BOOL;
  external 'SetEnvironmentVariableW@kernel32.dll stdcall';

function RunHidden(const FileName, Params: String): Integer;
begin
  if not Exec(FileName, Params, '', SW_HIDE, ewWaitUntilTerminated, Result) then
    Result := -1;
end;

{ The product code of Acer Toolkit installed by the old Setup.exe's MSI, or '' when there's none. }
function OldMsiProductCode: String;
var
  Keys: TArrayOfString;
  I: Integer;
  Name, Publisher: String;
  Value: Cardinal;
begin
  Result := '';
  if not RegGetSubkeyNames(HKLM64, UninstallKey, Keys) then
    Exit;
  for I := 0 to GetArrayLength(Keys) - 1 do
    if (Copy(Keys[I], 1, 1) = '{') and
       RegQueryDWordValue(HKLM64, UninstallKey + '\' + Keys[I], 'WindowsInstaller', Value) and (Value = 1) and
       RegQueryStringValue(HKLM64, UninstallKey + '\' + Keys[I], 'DisplayName', Name) and (Name = 'Acer Toolkit') and
       RegQueryStringValue(HKLM64, UninstallKey + '\' + Keys[I], 'Publisher', Publisher) and (Publisher = 'AcerToolkit contributors') then
    begin
      Result := Keys[I];
      Exit;
    end;
end;

{ An update never asks for a folder. Inno Setup skips the page itself over a copy it installed (DisableDirPage=auto,
  keeping that folder); a copy from the old Setup.exe is always in Program Files\Acer Toolkit, the default here too. }
function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := (PageID = wpSelectDir) and (OldMsiProductCode <> '');
end;

{ The old MSI, removed as its own upgrades removed it: UPGRADINGPRODUCTCODE makes it run "--quit" rather than
  "--uninstall", so Start with Windows stays as it is. }
procedure RemoveOldMsi;
var
  Code: String;
begin
  Code := OldMsiProductCode;
  if Code = '' then
    Exit;
  Log('Removing the old MSI ' + Code);
  Log('msiexec exited with ' + IntToStr(RunHidden(ExpandConstant('{sys}\msiexec.exe'),
    '/x ' + Code + ' /qn /norestart UPGRADINGPRODUCTCODE=' + Code + ' IGNOREDEPENDENCIES=ALL')));
end;

{ The old Setup.exe's entry in Settings > Apps: its own quiet uninstall, which finds its MSI already gone. }
procedure RemoveOldBundle(const RootKey: Integer);
var
  Keys: TArrayOfString;
  I: Integer;
  Codes, Command: String;
begin
  if not RegGetSubkeyNames(RootKey, UninstallKey, Keys) then
    Exit;
  for I := 0 to GetArrayLength(Keys) - 1 do
    if RegQueryMultiStringValue(RootKey, UninstallKey + '\' + Keys[I], 'BundleUpgradeCode', Codes) and
       (Pos(OldBundleUpgradeCode, Uppercase(Codes)) > 0) and
       RegQueryStringValue(RootKey, UninstallKey + '\' + Keys[I], 'QuietUninstallString', Command) then
    begin
      Log('Removing the old Setup.exe ' + Keys[I]);
      Log('It exited with ' + IntToStr(RunHidden(ExpandConstant('{sys}\cmd.exe'), '/d /s /c "' + Command + '"')));
    end;
end;

function UnderProgramFiles(const Dir: String): Boolean;
begin
  Result := Pos(Lowercase(AddBackslash(ExpandConstant('{commonpf64}'))), Lowercase(AddBackslash(Dir))) = 1;
end;

{ True when Dir has nothing in it. }
function FolderIsEmpty(const Dir: String): Boolean;
var
  FindRec: TFindRec;
begin
  Result := True;
  if FindFirst(AddBackslash(Dir) + '*', FindRec) then
  try
    repeat
      if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
      begin
        Result := False;
        Exit;
      end;
    until not FindNext(FindRec);
  finally
    FindClose(FindRec);
  end;
end;

{ True when Dir is a junction or symbolic link, which would send the files somewhere else. }
function IsReparsePoint(const Dir: String): Boolean;
var
  FindRec: TFindRec;
begin
  Result := False;
  if FindFirst(RemoveBackslashUnlessRoot(Dir), FindRec) then
  try
    Result := (FindRec.Attributes and FileAttributeReparsePoint) <> 0;
  finally
    FindClose(FindRec);
  end;
end;

{ Why Dir can't take Acer Toolkit, or '' when it can. Outside Program Files Setup limits the folder to administrators
  (see SecureFolder), so it must be new, empty, or an Acer Toolkit folder already: limiting any other folder would
  lock the files already in it too. }
{ The folder Levels above Dir (1: its parent). }
function FolderAbove(const Dir: String; Levels: Integer): String;
begin
  Result := RemoveBackslashUnlessRoot(Dir);
  while Levels > 0 do
  begin
    Result := ExtractFileDir(Result);
    Levels := Levels - 1;
  end;
end;

{ Why the folders above Dir make it unsafe for the service, or '' when they don't. Locking Dir down is not enough if a
  user can move it aside: check-install-folder.ps1 checks that no folder above it can be renamed, deleted, emptied or
  have its permissions changed by a user, and that each belongs to the administrators. Setup refuses such a place
  rather than locking those folders down too, since they hold other things. }
function AncestorProblem(const Dir: String): String;
var
  Script, Folder, Advice, OldModulePath: String;
  Code: Integer;
begin
  Result := '';
  { Not skipped when it can't run: PowerShell missing or blocked (policy, AppLocker), the script failing or answering
    anything but FolderCheckSafe all refuse the folder. Program Files never gets here. }
  Code := -1;
  try
    ExtractTemporaryFile('check-install-folder.ps1');
    Script := ExpandConstant('{tmp}\check-install-folder.ps1');
    { Windows PowerShell's own modules only: a PSModulePath listing PowerShell 7's first breaks module loading. }
    OldModulePath := GetEnv('PSModulePath');
    SetEnvironmentVariable('PSModulePath', ExpandConstant('{sys}\WindowsPowerShell\v1.0\Modules'));
    if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
        '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + Script + '" -Path "' + RemoveBackslashUnlessRoot(Dir) + '"',
        '', SW_HIDE, ewWaitUntilTerminated, Code) then
      Code := -1;
    SetEnvironmentVariable('PSModulePath', OldModulePath);
  except
    if OldModulePath <> '' then
      SetEnvironmentVariable('PSModulePath', OldModulePath);
    Log('The folder check could not start: ' + GetExceptionMessage);
    Code := -1;
  end;
  Log('Checking the folders above ' + Dir + ': ' + IntToStr(Code));
  if Code = FolderCheckSafe then
    Exit;
  Folder := FolderAbove(Dir, Code mod 1000);
  Advice := ' Acer Toolkit''s service runs as SYSTEM, so its folder must be somewhere only administrators can change.'
    + ' Choose a folder in Program Files, or a new folder directly on a drive, such as D:\Acer Toolkit.';
  if (Code >= 1001) and (Code <= 3999) and (Code mod 1000 <> 0) and (Code div 1000 = 1) then
    Result := Folder + ' is a link to another folder.' + Advice
  else if (Code >= 1001) and (Code <= 3999) and (Code mod 1000 <> 0) and (Code div 1000 = 2) then
    Result := Folder + ' belongs to a user account, not to the administrators.' + Advice
  else if (Code >= 1001) and (Code <= 3999) and (Code mod 1000 <> 0) and (Code div 1000 = 3) then
    Result := 'Users other than administrators can rename or delete ' + Folder + ', delete what is in it, or change its permissions.' + Advice
  else
    Result := 'Setup could not check who can change the folders above ' + Dir + ': PowerShell did not run the check ('
      + IntToStr(Code) + '). Outside Program Files that check is needed. Choose a folder in Program Files.';
end;

{ Why Dir can't take Acer Toolkit, or '' when it can. Outside Program Files Setup limits the folder to administrators
  (see SecureFolder), so it must be new, empty, or an Acer Toolkit folder already (an update): limiting any other folder
  would lock the files already in it too. And the folders above it must be safe (see AncestorProblem). }
function FolderProblem(const Dir: String): String;
begin
  Result := '';
  if UnderProgramFiles(Dir) then
    Exit;
  if ExtractFileDir(RemoveBackslashUnlessRoot(Dir)) = RemoveBackslashUnlessRoot(Dir) then
    Result := Dir + ' is a whole drive. Choose a folder on it, such as ' + AddBackslash(Dir) + 'Acer Toolkit.'
  else if DirExists(Dir) and IsReparsePoint(Dir) then
    Result := Dir + ' is a link to another folder. Choose an ordinary folder.'
  else if DirExists(Dir) and not FolderIsEmpty(Dir) and not FileExists(AddBackslash(Dir) + 'AcerToolkit.exe')
      and not FileExists(AddBackslash(Dir) + 'AcerToolkit.Service.exe') then
    Result := Dir + ' already has other files in it. Choose a new or empty folder, or one in Program Files.'
  else
    Result := AncestorProblem(Dir);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  Problem: String;
begin
  Result := True;
  if CurPageID <> wpSelectDir then
    Exit;
  Problem := FolderProblem(WizardDirValue);
  if Problem <> '' then
  begin
    MsgBox(Problem, mbError, MB_OK);
    Result := False;
  end;
end;

{ The service runs AcerToolkit.Service.exe as SYSTEM, so only administrators may change it, as in Program Files.
  Outside Program Files (D:\Acer Toolkit, say) every user could otherwise replace it, so Setup limits the folder to
  SYSTEM and Administrators, with users able to read and run, whether it makes the folder or it was there already.
  Administrators become the owner first, so the user who made the folder can't give themselves access back, and what
  is already in it is reset to take the folder's permissions. Returns why it couldn't, or ''. }
function SecureFolder(const Dir: String): String;
var
  Icacls: String;
  Code: Integer;
begin
  Result := FolderProblem(Dir);
  if Result <> '' then
    Exit;
  if not ForceDirectories(Dir) then
  begin
    Result := 'Setup could not create ' + Dir + '.';
    Exit;
  end;
  Icacls := ExpandConstant('{sys}\icacls.exe');
  Code := RunHidden(Icacls, '"' + Dir + '" /setowner *S-1-5-32-544 /T /C /Q');
  if Code = 0 then
    Code := RunHidden(Icacls, '"' + Dir + '" /inheritance:r /grant:r *S-1-5-18:(OI)(CI)F *S-1-5-32-544:(OI)(CI)F *S-1-5-32-545:(OI)(CI)RX /Q');
  if (Code = 0) and not FolderIsEmpty(Dir) then
    Code := RunHidden(Icacls, '"' + AddBackslash(Dir) + '*" /reset /T /C /Q');
  Log('Limiting ' + Dir + ' to administrators: icacls exited with ' + IntToStr(Code));
  if Code <> 0 then
    Result := 'Setup could not limit ' + Dir + ' to administrators (icacls exited with ' + IntToStr(Code) + '). Choose a folder in Program Files.';
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Exe: String;
begin
  { First, before anything in the folder runs as administrator. }
  if not UnderProgramFiles(ExpandConstant('{app}')) then
  begin
    Result := SecureFolder(ExpandConstant('{app}'));
    if Result <> '' then
    begin
      { Setup then exits with code 7; an update run by the app (/SILENT /SUPPRESSMSGBOXES /LOG=...) shows this line. }
      Log(RefusalMarker + Result);
      Exit;
    end;
  end;
  Result := '';
  { Closes the running app and stops the service, so their exes can be replaced. A service installed by 1.0.2-beta.2
    or beta.3 runs AcerToolkit.exe itself; "--install-service" points it at AcerToolkit.Service.exe. }
  Exe := ExpandConstant('{app}\AcerToolkit.exe');
  if FileExists(Exe) then
    Log('AcerToolkit.exe --quit exited with ' + IntToStr(RunHidden(Exe, '--quit')));
  RemoveOldMsi;
  RemoveOldBundle(HKLM32);
  RemoveOldBundle(HKLM64);
end;

{ Setup was started by the app's updater, which closed for it. }
function Relaunching: Boolean;
begin
  Result := ExpandConstant('{param:RELAUNCH|0}') = '1';
end;

{ The service's settings (fan curves, lighting, rules) and logs stay unless asked: reinstalling keeps them. }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Data: String;
begin
  if CurUninstallStep <> usPostUninstall then
    Exit;
  Data := ExpandConstant('{commonappdata}\AcerToolkit');
  if DirExists(Data) and not UninstallSilent and
     (MsgBox('Remove Acer Toolkit''s settings and logs too?' #13#10#13#10 + Data, mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES) then
    DelTree(Data, True, True, True);
end;
