; SPDX-License-Identifier: GPL-3.0-or-later
;
; The Windows installer (TODO 5.7f, Inno Setup 6: the owner's choice, 2026-12-31), from the same folder as the zip.
; Compiled by build-setup.sh on CI's Windows only. For one user and without an administrator: the programs go to
; %LOCALAPPDATA%\Programs\BitBook, and the user's BitBook folder (posts, photos, keys) is never touched, not even when
; BitBook is uninstalled.
;
;   ISCC /DAppVersion=0.0.0-test7 /DFileVersion=0.0.0.7 /DSource=<the zip's folder> /DOutput=<folder> /DName=<file name> BitBook.iss

#ifndef AppVersion
  #error Run build-setup.sh, which names the version, the source folder and the output.
#endif

[Setup]
; Never change this: it's how Windows knows that a newer installer replaces an older BitBook.
AppId={{7B7B4B3B-00E5-4F80-8986-B933D21D0A81}
AppName=BitBook
AppVersion={#AppVersion}
AppVerName=BitBook {#AppVersion}
AppPublisher=The BitBook project
AppPublisherURL=https://github.com/magnacore/BitBook
AppSupportURL=https://github.com/magnacore/BitBook/issues
VersionInfoVersion={#FileVersion}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
DefaultDirName={autopf}\BitBook
; Not asked: someone could choose their BitBook folder. (/DIR= still works, for the smoke test.)
DisableDirPage=yes
DisableProgramGroupPage=yes
LicenseFile={#Source}\doc\LICENSE
SetupIconFile=..\icons\bitbook.ico
UninstallDisplayIcon={app}\app\BitBook.Desktop.exe
UninstallDisplayName=BitBook
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
OutputDir={#Output}
OutputBaseFilename={#Name}
; What still runs from the old version is closed: the wizard names it and asks first.
CloseApplications=force
RestartApplications=no

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[InstallDelete]
; The old version's programs and documents, so none is left over that the new one no longer has.
Type: filesandordirs; Name: "{app}\app"
Type: filesandordirs; Name: "{app}\doc"

[Files]
Source: "{#Source}\app\*"; DestDir: "{app}\app"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#Source}\doc\*"; DestDir: "{app}\doc"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\BitBook"; Filename: "{app}\app\BitBook.Desktop.exe"
Name: "{autodesktop}\BitBook"; Filename: "{app}\app\BitBook.Desktop.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\app\BitBook.Desktop.exe"; Description: "{cm:LaunchProgram,BitBook}"; Flags: nowait postinstall skipifsilent; Check: HasRuntime

[Messages]
ConfirmUninstall=Remove %1 from this computer?%n%nYour BitBook folder, with your posts, photos and keys, stays where it is.

[Code]
const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  RuntimeAddress = 'https://aka.ms/vs/17/release/vc_redist.x64.exe';

// Microsoft's C++ runtime, which libsodium needs and the GPL doesn't let us ship (packaging/AGENTS.md).
function HasRuntime: Boolean;
begin
  Result := FileExists(ExpandConstant('{sys}\vcruntime140.dll'));
end;

// Asks the usual folder's background service to stop, which it does cleanly. With none running this ends at once.
procedure AskToStop;
var
  Cli: String;
  Code: Integer;
begin
  Cli := ExpandConstant('{app}\app\bitbook.exe');
  if FileExists(Cli) then
    if Exec(Cli, 'shutdown', '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0) then
      Sleep(3000);
end;

// Ends what still runs from this installation, and only that: a program is known by its full path. The service keeps
// its folder whole however it ends.
procedure EndPrograms;
var
  Locator, Services, Found, Item: Variant;
  I: Integer;
  Folder, Path: String;
begin
  Folder := Lowercase(ExpandConstant('{app}\app\'));
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Services := Locator.ConnectServer('.', 'root\cimv2');
    Found := Services.ExecQuery('SELECT * FROM Win32_Process WHERE Name = ''BitBook.Desktop.exe'' OR Name = ''bitbookd.exe'' OR Name = ''bitbook-net.exe'' OR Name = ''bitbook.exe'' OR Name = ''dotnet.exe''');
    for I := 0 to Found.Count - 1 do
    begin
      Item := Found.ItemIndex(I);
      if not VarIsNull(Item.ExecutablePath) then
      begin
        Path := Item.ExecutablePath;
        if Pos(Folder, Lowercase(Path)) = 1 then
          Item.Terminate(0);
      end;
    end;
    Sleep(1000);
  except
    Log('Looking for running programs: ' + GetExceptionMessage);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  AskToStop;
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
begin
  if (CurStep = ssPostInstall) and not HasRuntime then
    if SuppressibleMsgBox('BitBook needs a free component from Microsoft that this computer doesn''t have: the Visual C++ Redistributable.'#13#10#13#10
      + 'Download it from Microsoft now? Install it, then start BitBook from the Start menu.', mbConfirmation, MB_YESNO, IDNO) = IDYES then
      ShellExec('open', RuntimeAddress, '', '', SW_SHOWNORMAL, ewNoWait, Code);
end;

// "Start when I sign in to this computer" (StartAtSignIn.cs) writes one value per BitBook folder. The ones that start
// this installation go with it; another BitBook's stay.
procedure RemoveSignInEntries;
var
  Names: TArrayOfString;
  I: Integer;
  Command: String;
begin
  if RegGetValueNames(HKCU, RunKey, Names) then
    for I := 0 to GetArrayLength(Names) - 1 do
      if (Pos('BitBook', Names[I]) = 1) and RegQueryStringValue(HKCU, RunKey, Names[I], Command) then
        if Pos(Lowercase(ExpandConstant('"{app}\app\')), Lowercase(Command)) = 1 then
          RegDeleteValue(HKCU, RunKey, Names[I]);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    AskToStop;
    EndPrograms;
    RemoveSignInEntries;
  end;
end;
