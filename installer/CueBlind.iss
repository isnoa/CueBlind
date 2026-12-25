; Builds the CueBlind installer. Run scripts\build-installer.ps1, which passes AppVersion and SourceDir.
; /DTestBuild gives an installer with its own names, so that it can be tried next to an installed CueBlind.

#ifndef AppVersion
  #error Run scripts\build-installer.ps1
#endif

#ifdef TestBuild
  #define AppName "CueBlind Test"
  #define AppGuid "7D0E4C52-3B86-4B43-9A57-5E4B0F6A2C11"
  #define HostsKey "Software\CueBlind Test\NativeMessagingHosts"
  #define EdgeHostsKey "Software\CueBlind Test\Edge\NativeMessagingHosts"
  #define FirefoxHostsKey "Software\CueBlind Test\Mozilla\NativeMessagingHosts"
  #define RunKey "Software\CueBlind Test\Run"
  #define FormerName "KeyShield Test"
  #define FormerHostsKey "Software\KeyShield Test\NativeMessagingHosts"
  #define FormerRunKey "Software\KeyShield Test\Run"
  #define FormerApprovedKey "Software\KeyShield Test\StartupApproved\Run"
#else
  #define AppName "CueBlind"
  #define AppGuid "B0B1B7C4-52B7-4B0C-8E2F-6C0C5E1D9A34"
  ; Also read by Brave, Opera, Vivaldi and whoever else does not change this part of Chromium. scripts\BROWSERS.md
  #define HostsKey "Software\Google\Chrome\NativeMessagingHosts"
  #define EdgeHostsKey "Software\Microsoft\Edge\NativeMessagingHosts"
  #define FirefoxHostsKey "Software\Mozilla\NativeMessagingHosts"
  #define RunKey "Software\Microsoft\Windows\CurrentVersion\Run"
  ; Up to version 0.9.6. The GUID is still the same, so that Windows lists only one of the two.
  #define FormerName "KeyShield"
  #define FormerHostsKey HostsKey
  #define FormerRunKey RunKey
  #define FormerApprovedKey "Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"
#endif

[Setup]
AppId={{{#AppGuid}}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=CueBlind
VersionInfoVersion={#AppVersion}
; Everything belongs to the current user, so no administrator rights are needed.
PrivilegesRequired=lowest
DefaultDirName={autopf}\{#AppName}
DisableDirPage=yes
; Not the folder of KeyShield.
UsePreviousAppDir=no
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; An update closes the running CueBlind. OBS stays as it is, and protection is checked again after the start.
CloseApplications=force
RestartApplications=no
SetupIconFile={#SourcePath}\..\src\CueBlind.Agent\CueBlind.ico
UninstallDisplayIcon={app}\CueBlind.Agent.exe
UninstallDisplayName={#AppName}
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
OutputBaseFilename={#StringChange(AppName, " ", "-")}-Setup-{#AppVersion}

[Languages]
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"

[InstallDelete]
; Up to 0.11.2 there was a guide for Chrome only.
Type: files; Name: "{app}\chrome-guide.html"
Type: files; Name: "{autoprograms}\{#AppName} Chrome 연결 안내.lnk"
; The name before 0.11.2. Chrome kept running the old code after an update until the file got a new name.
Type: files; Name: "{app}\extension\background.js"

[Files]
; The extension updates itself when it sees another version in its manifest, so that file comes last.
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "\extension\manifest.json"; Flags: ignoreversion recursesubdirs
Source: "{#SourceDir}\extension\manifest.json"; DestDir: "{app}\extension"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\CueBlind.Agent.exe"
Name: "{autoprograms}\{#AppName} 브라우저 연결 안내"; Filename: "{app}\CueBlind.Agent.exe"; Parameters: "--browser-guide"

[Registry]
Root: HKCU; Subkey: "{#HostsKey}\com.cueblind.native_host"; ValueType: string; ValueData: "{app}\com.cueblind.native_host.json"; Flags: uninsdeletekey
Root: HKCU; Subkey: "{#EdgeHostsKey}\com.cueblind.native_host"; ValueType: string; ValueData: "{app}\com.cueblind.native_host.json"; Flags: uninsdeletekey
; Firefox has a key and a manifest of its own. The NativeHost accepts it only with exactly this path.
Root: HKCU; Subkey: "{#FirefoxHostsKey}\com.cueblind.native_host"; ValueType: string; ValueData: "{app}\com.cueblind.native_host.firefox.json"; Flags: uninsdeletekey

[Run]
; CueBlind runs its own update with /SILENT /RELAUNCH=1.
Filename: "{app}\CueBlind.Agent.exe"; Flags: nowait; Check: IsRelaunch
Filename: "{app}\CueBlind.Agent.exe"; Description: "CueBlind 실행"; Flags: nowait postinstall skipifsilent
Filename: "{app}\CueBlind.Agent.exe"; Parameters: "--browser-guide"; Description: "브라우저 연결 방법 보기"; Flags: nowait postinstall skipifsilent; Check: IsFirstInstall

[Code]
const
  HostKeyCount = 3;
  FormerHostKey = '{#FormerHostsKey}\com.keyshield.native_host';
  UninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{' + '{#AppGuid}' + '}_is1';

var
  FirstInstall: Boolean;
  // What the browsers used before this setup removed it for the time of the installation.
  PreviousHosts: array[0..2] of String;
  // KeyShield was removed, and it started with Windows.
  StartsWithWindows: Boolean;

function CredDelete(Target: String; Kind, Flags: Cardinal): Boolean;
  external 'CredDeleteW@advapi32.dll stdcall uninstallonly';

// Where each browser looks for the host.
function HostKey(Index: Integer): String;
begin
  case Index of
    0: Result := '{#HostsKey}';
    1: Result := '{#EdgeHostsKey}';
    2: Result := '{#FirefoxHostsKey}';
  end;
  Result := Result + '\com.cueblind.native_host';
end;

function DataFile(Name: String): String;
begin
  Result := ExpandConstant('{localappdata}\{#AppName}\') + Name;
end;

function IsFirstInstall: Boolean;
begin
  Result := FirstInstall;
end;

function IsRelaunch: Boolean;
begin
  Result := WizardSilent and (ExpandConstant('{param:RELAUNCH|0}') = '1');
end;

function InitializeSetup: Boolean;
begin
  FirstInstall := not RegKeyExists(HKCU, UninstallKey);
  Result := True;
end;

// Ends a program of this folder only, not of another copy of CueBlind.
procedure EndProgram(Folder, Name: String);
var
  Locator, Service, Processes, Process: Variant;
  Index: Integer;
begin
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Service := Locator.ConnectServer('.', 'root\CIMV2');
    Processes := Service.ExecQuery('SELECT * FROM Win32_Process WHERE Name = ''' + Name + '''');
    for Index := 0 to Processes.Count - 1 do
    begin
      Process := Processes.ItemIndex(Index);
      if not VarIsNull(Process.ExecutablePath) then
        if CompareText(Process.ExecutablePath, AddBackslash(Folder) + Name) = 0 then
        begin
          Process.Terminate;
          Sleep(500);
        end;
    end;
  except
    Log('Could not end ' + Name + ': ' + GetExceptionMessage);
  end;
end;

// The user may have turned the entry off in Task Manager, which leaves it in place.
function FormerStartsWithWindows: Boolean;
var
  Command: String;
  State: AnsiString;
begin
  Result := RegQueryStringValue(HKCU, '{#FormerRunKey}', 'KeyShield', Command);
  if Result and RegQueryBinaryValue(HKCU, '{#FormerApprovedKey}', 'KeyShield', State) and (Length(State) > 0) then
    Result := Ord(State[1]) mod 2 = 0;
end;

// Removes KeyShield with its own uninstaller, which keeps the settings. CueBlind takes them over when it starts.
// Returns what is wrong, or nothing.
function RemoveFormerProgram: String;
var
  Folder, Uninstaller, Host: String;
  Code, Wait: Integer;
  Started: Boolean;
begin
  Result := '';
  if not RegQueryStringValue(HKCU, UninstallKey, 'InstallLocation', Folder)
    or not FileExists(AddBackslash(Folder) + 'KeyShield.Agent.exe')
    or not RegQueryStringValue(HKCU, UninstallKey, 'UninstallString', Uninstaller) then
    Exit;

  if FileExists(ExpandConstant('{localappdata}\{#FormerName}\obs-restore.json')) then
  begin
    Result := 'KeyShield의 보호가 켜져 있습니다.' + #13#10 + #13#10 +
      'KeyShield를 열어 보호를 끈 뒤 다시 설치해 주세요. CueBlind는 KeyShield의 새 이름이고, 설정은 그대로 옮겨집니다.';
    Exit;
  end;

  Started := FormerStartsWithWindows;
  // Chrome would start the host again and block its files.
  if RegQueryStringValue(HKCU, FormerHostKey, '', Host) then
  begin
    RegDeleteKeyIncludingSubkeys(HKCU, FormerHostKey);
    Sleep(500);
  end;
  EndProgram(Folder, 'KeyShield.NativeHost.exe');

  // Without an answer the uninstaller keeps the settings.
  if Exec(RemoveQuotes(Uninstaller), '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART', '', SW_HIDE, ewWaitUntilTerminated, Code) then
    for Wait := 1 to 40 do
      if RegKeyExists(HKCU, UninstallKey) then
        Sleep(250);

  if RegKeyExists(HKCU, UninstallKey) then
  begin
    if Host <> '' then
      RegWriteStringValue(HKCU, FormerHostKey, '', Host);
    Result := 'KeyShield를 제거하지 못했습니다. Windows 설정의 앱에서 KeyShield를 제거한 뒤 다시 설치해 주세요. 설정을 지울지 물으면 아니요를 누르세요.';
    Exit;
  end;

  // Its uninstaller leaves an entry that names another folder.
  RegDeleteValue(HKCU, '{#FormerRunKey}', 'KeyShield');
  RegDeleteValue(HKCU, '{#FormerApprovedKey}', 'KeyShield');
  StartsWithWindows := Started;
  // Chrome needs the extension from the new folder.
  FirstInstall := True;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Index: Integer;
  Found: Boolean;
begin
  Result := RemoveFormerProgram;
  if Result <> '' then
    Exit;

  // The browser starts the host again at once while the extension is in use, and the running host would block
  // the files. Without the entry it cannot; [Registry] writes it again after the files.
  Found := False;
  for Index := 0 to HostKeyCount - 1 do
    if RegQueryStringValue(HKCU, HostKey(Index), '', PreviousHosts[Index]) then
    begin
      RegDeleteKeyIncludingSubkeys(HKCU, HostKey(Index));
      Found := True;
    end;
  // For a start that was already under way.
  if Found then
    Sleep(500);
  // Holds no state, and Windows would wait 30 seconds for it.
  EndProgram(ExpandConstant('{app}'), 'CueBlind.NativeHost.exe');
end;

procedure DeinitializeSetup;
var
  Code, Index: Integer;
  Failed: Boolean;
begin
  // The installation did not get as far as [Registry].
  Failed := False;
  for Index := 0 to HostKeyCount - 1 do
    if (PreviousHosts[Index] <> '') and not RegKeyExists(HKCU, HostKey(Index)) then
    begin
      RegWriteStringValue(HKCU, HostKey(Index), '', PreviousHosts[Index]);
      Failed := True;
    end;
  // An update that failed must not leave the user without CueBlind.
  if Failed and IsRelaunch then
    Exec(ExpandConstant('{app}\CueBlind.Agent.exe'), '--background', '', SW_SHOWNORMAL, ewNoWait, Code);
end;

// The guide shows the real folder. If this fails, the path with the environment variable stays, which works too.
procedure WriteFolderIntoGuide;
var
  Content: AnsiString;
  Text, Folder: String;
begin
  Folder := ExpandConstant('{app}');
  StringChangeEx(Folder, '&', '&amp;', True);
  if LoadStringFromFile(ExpandConstant('{app}\browser-guide.html'), Content) then
  begin
    Text := Utf8Decode(Content);
    if (StringChangeEx(Text, '%LOCALAPPDATA%\Programs\CueBlind', Folder, True) = 0)
      or not SaveStringToFile(ExpandConstant('{app}\browser-guide.html'), Utf8Encode(Text), False) then
      Log('Could not write the folder into the guide.');
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Command: String;
begin
  if CurStep = ssPostInstall then
    WriteFolderIntoGuide;

  // Keep the user's choice to start with Windows, also the one made in KeyShield. Never turn it on.
  if (CurStep = ssPostInstall)
    and (StartsWithWindows or RegQueryStringValue(HKCU, '{#RunKey}', 'CueBlind', Command)) then
    RegWriteStringValue(HKCU, '{#RunKey}', 'CueBlind',
      '"' + ExpandConstant('{app}\CueBlind.Agent.exe') + '" --background');
end;

function InitializeUninstall: Boolean;
begin
  // Only CueBlind knows what it hid or muted in OBS.
  Result := not FileExists(DataFile('obs-restore.json'));
  if not Result then
    SuppressibleMsgBox('CueBlind가 OBS에서 숨기거나 음소거한 것이 아직 남아 있습니다.' + #13#10 + #13#10 +
      'CueBlind를 열어 보호를 끈 뒤 다시 제거해 주세요. 지금 제거하면 원래대로 되돌릴 수 없습니다.',
      mbError, MB_OK, IDOK);
end;

procedure DeleteUserData;
begin
  DeleteFile(DataFile('settings.json'));
  DeleteFile(DataFile('preferences.json'));
  DeleteFile(DataFile('automatic.json'));
  DeleteFile(DataFile('obs.json'));
  DeleteFile(DataFile('browsers.json'));
  DelTree(DataFile('Logs'), True, True, True);
  DelTree(DataFile('Updates'), True, True, True);
  // Only when nothing else is left in it.
  RemoveDir(DataFile(''));
  CredDelete('{#AppName}/OBS WebSocket', 1, 0);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Command: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    EndProgram(ExpandConstant('{app}'), 'CueBlind.Agent.exe');
    EndProgram(ExpandConstant('{app}'), 'CueBlind.NativeHost.exe');
    if RegQueryStringValue(HKCU, '{#RunKey}', 'CueBlind', Command)
      and (Pos(Lowercase(ExpandConstant('"{app}\')), Lowercase(Command)) = 1) then
      RegDeleteValue(HKCU, '{#RunKey}', 'CueBlind');
  end;

  if (CurUninstallStep = usPostUninstall)
    and (SuppressibleMsgBox('CueBlind 설정과 저장된 OBS 비밀번호도 지울까요?' + #13#10 + #13#10 +
      '다시 설치할 계획이면 ''아니요''를 누르세요.', mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES) then
    DeleteUserData;
end;
