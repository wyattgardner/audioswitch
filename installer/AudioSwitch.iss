; Inno Setup script for AudioSwitch. Built by build-release.ps1, which stages the files and passes AppVersion and Stage.
; Silent install: AudioSwitch-Setup-x.y.z.exe /VERYSILENT /SUPPRESSMSGBOXES [/PairingCode=XXXX-...] [/Hotkey=F13] [/NoFirewall] [/PeerHost=fallback]
; [UninstallDelete] also covers the discovery cache and instance id under {app}\local.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef Stage
  #define Stage "..\obj\stage"
#endif

[Setup]
AppId={{7B6C3E2A-5F1D-4C8E-9A2B-3D4E5F6A7B8C}
AppName=AudioSwitch
AppVersion={#AppVersion}
AppVerName=AudioSwitch {#AppVersion}
AppPublisher=wyattgardner
AppPublisherURL=https://github.com/wyattgardner/audioswitch
AppSupportURL=https://github.com/wyattgardner/audioswitch/issues
VersionInfoVersion={#AppVersion}.0
; Per-user, no admin. Not under %LOCALAPPDATA%, which Claude desktop redirects when it runs installers.
DefaultDirName={%USERPROFILE}\Tools\AudioSwitch
PrivilegesRequired=lowest
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputBaseFilename=AudioSwitch-Setup-{#AppVersion}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
LicenseFile=..\LICENSE
UninstallDisplayName=AudioSwitch {#AppVersion}
UninstallDisplayIcon={app}\AudioSwitch.exe
CloseApplications=no

[Files]
Source: "{#Stage}\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion
; Extracted to {tmp} first so an upgrade can stop the running copies before their files are replaced.
Source: "{#Stage}\configure.ps1"; Flags: dontcopy

[UninstallDelete]
Type: files; Name: "{app}\state.txt"
Type: files; Name: "{app}\events.log"
Type: files; Name: "{app}\prefs.txt"
Type: files; Name: "{app}\hotkey.txt"
Type: files; Name: "{app}\rx-muted.txt"
Type: files; Name: "{app}\endpoint-muted.txt"
Type: files; Name: "{app}\install.log"
Type: filesandordirs; Name: "{app}\local"

[Code]
var
  PeerPage: TInputQueryWizardPage;
  FirewallPage: TInputOptionWizardPage;

function HasParam(const Name: String): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), Name) = 0 then
      Result := True;
end;

function RunPowerShell(const Args: String): Integer;
var
  Code: Integer;
begin
  if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
              '-NoProfile -ExecutionPolicy Bypass ' + Args, '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Code := -1;
  Result := Code;
end;

function ParamOrPrevious(const Name, Default: String): String;
begin
  Result := ExpandConstant('{param:' + Name + '|}');
  if Result = '' then
    Result := GetPreviousData(Name, Default);
end;

procedure InitializeWizard;
begin
  PeerPage := CreateInputQueryPage(wpSelectDir,
    'Pairing', 'Pair this machine with the other one',
    'The two machines find each other on your network by themselves. They only need the same pairing code. ' +
    'Pick this machine''s hotkey too: it sends this machine''s audio to the other one, and Shift plus it pulls the other machine''s audio here.');
  PeerPage.Add('Pairing code from the other machine (leave blank on the first machine, or to keep the current code):', False);
  PeerPage.Add('Hotkey on this machine (for example F13 or Ctrl+Alt+F9):', False);
  // Not stored with the other answers: it's a secret.
  PeerPage.Values[0] := ExpandConstant('{param:PairingCode|}');
  PeerPage.Values[1] := ParamOrPrevious('Hotkey', 'F13');

  FirewallPage := CreateInputOptionPage(PeerPage.ID,
    'Windows Firewall', 'Let the other machine connect?',
    'AudioSwitch uses TCP 8080 (audio), TCP 8091 (switching) and UDP 8092 (finding the other machine). ' +
    'The rules allow your local network only; everything on them is encrypted or signed with the pairing code. Adding them asks for admin rights once.',
    False, False);
  FirewallPage.Add('Allow AudioSwitch through Windows Firewall on the local network');
  FirewallPage.Values[0] := not HasParam('/NoFirewall');
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  SetPreviousData(PreviousDataKey, 'Hotkey', Trim(PeerPage.Values[1]));
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  ExtractTemporaryFile('configure.ps1');
  RunPowerShell('-File "' + ExpandConstant('{tmp}\configure.ps1') + '" -InstallDir "' + ExpandConstant('{app}') + '" -Stop');
  Result := '';
end;

function GroupedCode(const Code: String): String;
var
  I: Integer;
begin
  Result := '';
  for I := 1 to Length(Code) do
  begin
    if (I > 1) and ((I - 1) mod 4 = 0) then
      Result := Result + '-';
    Result := Result + Code[I];
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Args: String;
  HadKey: Boolean;
  Code: AnsiString;
begin
  if CurStep <> ssPostInstall then
    exit;
  HadKey := FileExists(ExpandConstant('{app}\local\key.txt'));
  Args := '-File "' + ExpandConstant('{app}\configure.ps1') + '" -InstallDir "' + ExpandConstant('{app}') + '"';
  // Optional fixed fallback peer, for scripted installs only.
  if ExpandConstant('{param:PeerHost|}') <> '' then
    Args := Args + ' -PeerHost "' + ExpandConstant('{param:PeerHost|}') + '"';
  if Trim(PeerPage.Values[1]) <> '' then
    Args := Args + ' -Hotkey "' + Trim(PeerPage.Values[1]) + '"';
  if Trim(PeerPage.Values[0]) <> '' then
    Args := Args + ' -PairingCode "' + Trim(PeerPage.Values[0]) + '"';
  if FirewallPage.Values[0] then
    Args := Args + ' -Firewall';
  if RunPowerShell(Args) <> 0 then
  begin
    SuppressibleMsgBox('AudioSwitch was installed, but setting it up failed. Details are in ' +
      ExpandConstant('{app}\install.log') + '.', mbError, MB_OK, IDOK);
    exit;
  end;
  if (not HadKey) and (Trim(PeerPage.Values[0]) = '') and
     LoadStringFromFile(ExpandConstant('{app}\local\key.txt'), Code) then
    SuppressibleMsgBox('This machine''s new pairing code:' + #13#10#13#10 + GroupedCode(Trim(String(Code))) + #13#10#13#10 +
      'Enter it when you install AudioSwitch on the other machine. You can show it again any time from the tray icon: Preferences > Show pairing code.',
      mbInformation, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    RunPowerShell('-File "' + ExpandConstant('{app}\configure.ps1') + '" -InstallDir "' + ExpandConstant('{app}') + '" -Uninstall');
end;
