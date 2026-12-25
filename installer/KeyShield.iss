; Builds the KeyShield installer. Run scripts\build-installer.ps1, which passes AppVersion and SourceDir.
; /DTestBuild gives an installer with its own names, so that it can be tried next to an installed KeyShield.

#ifndef AppVersion
  #error Run scripts\build-installer.ps1
#endif

#ifdef TestBuild
  #define AppName "KeyShield Test"
  #define AppGuid "7D0E4C52-3B86-4B43-9A57-5E4B0F6A2C11"
  #define HostsKey "Software\KeyShield Test\NativeMessagingHosts"
  #define RunKey "Software\KeyShield Test\Run"
#else
  #define AppName "KeyShield"
  #define AppGuid "B0B1B7C4-52B7-4B0C-8E2F-6C0C5E1D9A34"
  #define HostsKey "Software\Google\Chrome\NativeMessagingHosts"
  #define RunKey "Software\Microsoft\Windows\CurrentVersion\Run"
#endif

[Setup]
AppId={{{#AppGuid}}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=KeyShield
VersionInfoVersion={#AppVersion}
; Everything belongs to the current user, so no administrator rights are needed.
PrivilegesRequired=lowest
DefaultDirName={autopf}\{#AppName}
DisableDirPage=yes
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; An update closes the running KeyShield. OBS stays as it is, and protection is checked again after the start.
CloseApplications=force
RestartApplications=no
SetupIconFile={#SourcePath}\..\src\KeyShield.Agent\KeyShield.ico
UninstallDisplayIcon={app}\KeyShield.Agent.exe
UninstallDisplayName={#AppName}
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
OutputBaseFilename={#StringChange(AppName, " ", "-")}-Setup-{#AppVersion}

[Languages]
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"

[Files]
; The extension updates itself when it sees another version in its manifest, so that file comes last.
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "\extension\manifest.json"; Flags: ignoreversion recursesubdirs
Source: "{#SourceDir}\extension\manifest.json"; DestDir: "{app}\extension"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\KeyShield.Agent.exe"
Name: "{autoprograms}\{#AppName} Chrome 연결 안내"; Filename: "{app}\chrome-guide.html"

[Registry]
Root: HKCU; Subkey: "{#HostsKey}\com.keyshield.native_host"; ValueType: string; ValueData: "{app}\com.keyshield.native_host.json"; Flags: uninsdeletekey

[Run]
; KeyShield runs its own update with /SILENT /RELAUNCH=1.
Filename: "{app}\KeyShield.Agent.exe"; Flags: nowait; Check: IsRelaunch
Filename: "{app}\KeyShield.Agent.exe"; Description: "KeyShield 실행"; Flags: nowait postinstall skipifsilent
Filename: "{app}\chrome-guide.html"; Description: "Chrome 연결 방법 보기"; Flags: shellexec nowait postinstall skipifsilent; Check: IsFirstInstall

[Code]
const
  HostKey = '{#HostsKey}\com.keyshield.native_host';

var
  FirstInstall: Boolean;
  // What Chrome used before this setup removed it for the time of the installation.
  PreviousHost: String;

function CredDelete(Target: String; Kind, Flags: Cardinal): Boolean;
  external 'CredDeleteW@advapi32.dll stdcall uninstallonly';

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
  FirstInstall := not RegKeyExists(HKCU,
    'Software\Microsoft\Windows\CurrentVersion\Uninstall\{' + '{#AppGuid}' + '}_is1');
  Result := True;
end;

// Ends a program of this folder only, not of another copy of KeyShield.
procedure EndProgram(Name: String);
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
        if CompareText(Process.ExecutablePath, ExpandConstant('{app}\') + Name) = 0 then
        begin
          Process.Terminate;
          Sleep(500);
        end;
    end;
  except
    Log('Could not end ' + Name + ': ' + GetExceptionMessage);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  // Chrome starts the host again at once while the extension is in use, and the running host would block
  // the files. Without the entry it cannot; [Registry] writes it again after the files.
  if RegQueryStringValue(HKCU, HostKey, '', PreviousHost) then
  begin
    RegDeleteKeyIncludingSubkeys(HKCU, HostKey);
    // For a start that was already under way.
    Sleep(500);
  end;
  // Holds no state, and Windows would wait 30 seconds for it.
  EndProgram('KeyShield.NativeHost.exe');
  Result := '';
end;

procedure DeinitializeSetup;
var
  Code: Integer;
begin
  // The installation did not get as far as [Registry].
  if (PreviousHost <> '') and not RegKeyExists(HKCU, HostKey) then
  begin
    RegWriteStringValue(HKCU, HostKey, '', PreviousHost);
    // An update that failed must not leave the user without KeyShield.
    if IsRelaunch then
      Exec(ExpandConstant('{app}\KeyShield.Agent.exe'), '--background', '', SW_SHOWNORMAL, ewNoWait, Code);
  end;
end;

// The guide shows the real folder. If this fails, the path with the environment variable stays, which works too.
procedure WriteFolderIntoGuide;
var
  Content: AnsiString;
  Text, Folder: String;
begin
  Folder := ExpandConstant('{app}');
  StringChangeEx(Folder, '&', '&amp;', True);
  if LoadStringFromFile(ExpandConstant('{app}\chrome-guide.html'), Content) then
  begin
    Text := Utf8Decode(Content);
    if (StringChangeEx(Text, '%LOCALAPPDATA%\Programs\KeyShield', Folder, True) = 0)
      or not SaveStringToFile(ExpandConstant('{app}\chrome-guide.html'), Utf8Encode(Text), False) then
      Log('Could not write the folder into the guide.');
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Command: String;
begin
  if CurStep = ssPostInstall then
    WriteFolderIntoGuide;

  // Keep the user's choice to start with Windows when KeyShield was in another folder. Never turn it on.
  if (CurStep = ssPostInstall) and RegQueryStringValue(HKCU, '{#RunKey}', 'KeyShield', Command) then
    RegWriteStringValue(HKCU, '{#RunKey}', 'KeyShield',
      '"' + ExpandConstant('{app}\KeyShield.Agent.exe') + '" --background');
end;

function InitializeUninstall: Boolean;
begin
  // Only KeyShield knows what it hid or muted in OBS.
  Result := not FileExists(DataFile('obs-restore.json'));
  if not Result then
    SuppressibleMsgBox('KeyShield가 OBS에서 숨기거나 음소거한 것이 아직 남아 있습니다.' + #13#10 + #13#10 +
      'KeyShield를 열어 보호를 끈 뒤 다시 제거해 주세요. 지금 제거하면 원래대로 되돌릴 수 없습니다.',
      mbError, MB_OK, IDOK);
end;

procedure DeleteUserData;
begin
  DeleteFile(DataFile('settings.json'));
  DeleteFile(DataFile('preferences.json'));
  DeleteFile(DataFile('automatic.json'));
  DeleteFile(DataFile('obs.json'));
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
    EndProgram('KeyShield.Agent.exe');
    EndProgram('KeyShield.NativeHost.exe');
    if RegQueryStringValue(HKCU, '{#RunKey}', 'KeyShield', Command)
      and (Pos(Lowercase(ExpandConstant('"{app}\')), Lowercase(Command)) = 1) then
      RegDeleteValue(HKCU, '{#RunKey}', 'KeyShield');
  end;

  if (CurUninstallStep = usPostUninstall)
    and (SuppressibleMsgBox('KeyShield 설정과 저장된 OBS 비밀번호도 지울까요?' + #13#10 + #13#10 +
      '다시 설치할 계획이면 ''아니요''를 누르세요.', mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES) then
    DeleteUserData;
end;
