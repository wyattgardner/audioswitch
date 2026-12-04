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
Source: "gencode.ps1"; Flags: dontcopy

[Icons]
; Opening AudioSwitch while it runs shows its status window.
Name: "{userprograms}\AudioSwitch"; Filename: "{app}\AudioSwitch.exe"; WorkingDir: "{app}"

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
  PairPage: TWizardPage;
  RbNew, RbEnter, RbKeep: TNewRadioButton;
  EdNew, EdEnter, EdKeep, EdHotkey: TNewEdit;
  BtnCopyNew, BtnCopyKeep: TNewButton;
  NewCode, ExistingCode: String;
  PairPageReady: Boolean;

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

function Normalize(const S: String): String;
var
  I: Integer;
  C: Char;
begin
  Result := '';
  for I := 1 to Length(S) do
  begin
    C := Uppercase(S[I])[1];
    if ((C >= 'A') and (C <= 'Z')) or ((C >= '2') and (C <= '7')) then
      Result := Result + C;
  end;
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

function GenerateCode(): String;
var
  Code: Integer;
  Output: TExecOutput;
begin
  Result := '';
  ExtractTemporaryFile('gencode.ps1');
  if ExecAndCaptureOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
       '-NoProfile -ExecutionPolicy Bypass -File "' + ExpandConstant('{tmp}\gencode.ps1') + '"',
       '', SW_HIDE, ewWaitUntilTerminated, Code, Output) and (Code = 0) and (GetArrayLength(Output.StdOut) > 0) then
    Result := Normalize(Output.StdOut[0]);
end;

procedure CopyText(const S: String);
var
  Code: Integer;
begin
  // The code is only A-Z, 2-7 and dashes, so it's safe on a command line.
  Exec(ExpandConstant('{cmd}'), '/c echo|set /p="' + S + '"| clip', '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

procedure CopyNewClick(Sender: TObject);
begin
  CopyText(EdNew.Text);
  BtnCopyNew.Caption := 'Copied';
end;

procedure CopyKeepClick(Sender: TObject);
begin
  CopyText(EdKeep.Text);
  BtnCopyKeep.Caption := 'Copied';
end;

procedure UpdatePairControls(Sender: TObject);
begin
  EdEnter.Enabled := RbEnter.Checked;
  BtnCopyNew.Enabled := RbNew.Checked;
  EdNew.Enabled := RbNew.Checked;
end;

function AddRadio(const Caption: String; Top: Integer): TNewRadioButton;
begin
  Result := TNewRadioButton.Create(PairPage);
  Result.Parent := PairPage.Surface;
  Result.Caption := Caption;
  Result.Left := 0;
  Result.Top := Top;
  Result.Width := PairPage.SurfaceWidth;
  Result.Height := ScaleY(20);
  Result.OnClick := @UpdatePairControls;
end;

function AddEdit(Top: Integer; ReadOnly: Boolean): TNewEdit;
begin
  Result := TNewEdit.Create(PairPage);
  Result.Parent := PairPage.Surface;
  Result.Left := ScaleX(18);
  Result.Top := Top;
  Result.Width := ScaleX(300);
  Result.ReadOnly := ReadOnly;
  Result.Font.Name := 'Consolas';
  Result.Font.Size := 10;
end;

function AddCopyButton(Top: Integer; Handler: TNotifyEvent): TNewButton;
begin
  Result := TNewButton.Create(PairPage);
  Result.Parent := PairPage.Surface;
  Result.Caption := 'Copy';
  Result.Left := ScaleX(326);
  Result.Top := Top - ScaleY(1);
  Result.Width := ScaleX(75);
  Result.Height := ScaleY(25);
  Result.OnClick := Handler;
end;

procedure InitializeWizard;
var
  Info, HotLabel: TNewStaticText;
  Y: Integer;
begin
  PairPage := CreateCustomPage(wpSelectDir, 'Pairing',
    'Pair this machine with the other one');

  Info := TNewStaticText.Create(PairPage);
  Info.Parent := PairPage.Surface;
  Info.Caption := 'The two machines find each other on your network by themselves. They only need the same pairing code.';
  Info.AutoSize := False;
  Info.WordWrap := True;
  Info.Width := PairPage.SurfaceWidth;
  Info.Height := ScaleY(30);
  Info.Top := 0;

  Y := ScaleY(40);
  RbKeep := AddRadio('Keep this machine''s current pairing code', Y);
  EdKeep := AddEdit(Y + ScaleY(22), True);
  BtnCopyKeep := AddCopyButton(Y + ScaleY(22), @CopyKeepClick);

  Y := Y + ScaleY(56);
  RbNew := AddRadio('This is the first machine: use this new code, then enter it on the other machine', Y);
  EdNew := AddEdit(Y + ScaleY(22), True);
  BtnCopyNew := AddCopyButton(Y + ScaleY(22), @CopyNewClick);

  Y := Y + ScaleY(56);
  RbEnter := AddRadio('The other machine already has AudioSwitch: enter its code', Y);
  EdEnter := AddEdit(Y + ScaleY(22), False);
  EdEnter.CharCase := ecUpperCase;

  Y := Y + ScaleY(62);
  HotLabel := TNewStaticText.Create(PairPage);
  HotLabel.Parent := PairPage.Surface;
  HotLabel.Caption := 'Hotkey on this machine (Shift plus it pulls the other machine''s audio):';
  HotLabel.Top := Y;
  EdHotkey := TNewEdit.Create(PairPage);
  EdHotkey.Parent := PairPage.Surface;
  EdHotkey.Top := Y + ScaleY(18);
  EdHotkey.Width := ScaleX(160);
  EdHotkey.Text := ParamOrPrevious('Hotkey', 'F13');
end;

procedure CurPageChanged(CurPageID: Integer);
var
  Existing: AnsiString;
begin
  if (CurPageID <> PairPage.ID) or PairPageReady then
    exit;
  PairPageReady := True;
  ExistingCode := '';
  if LoadStringFromFile(AddBackslash(WizardDirValue) + 'local\key.txt', Existing) then
    ExistingCode := Normalize(String(Existing));
  NewCode := GenerateCode();

  RbKeep.Visible := ExistingCode <> '';
  EdKeep.Visible := ExistingCode <> '';
  BtnCopyKeep.Visible := ExistingCode <> '';
  EdKeep.Text := GroupedCode(ExistingCode);
  EdNew.Text := GroupedCode(NewCode);
  EdEnter.Text := ExpandConstant('{param:PairingCode|}');

  if EdEnter.Text <> '' then
    RbEnter.Checked := True
  else if ExistingCode <> '' then
    RbKeep.Checked := True
  else
    RbNew.Checked := True;
  UpdatePairControls(nil);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if CurPageID <> PairPage.ID then
    exit;
  if RbEnter.Checked and (Length(Normalize(EdEnter.Text)) < 16) then
  begin
    MsgBox('Enter the pairing code exactly as the other machine shows it (tray icon > Preferences > Show pairing code).', mbError, MB_OK);
    Result := False;
  end
  else if RbNew.Checked and (NewCode = '') then
  begin
    MsgBox('Couldn''t create a pairing code. Choose "enter its code" instead, or run setup again.', mbError, MB_OK);
    Result := False;
  end;
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  SetPreviousData(PreviousDataKey, 'Hotkey', Trim(EdHotkey.Text));
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  ExtractTemporaryFile('configure.ps1');
  RunPowerShell('-File "' + ExpandConstant('{tmp}\configure.ps1') + '" -InstallDir "' + ExpandConstant('{app}') + '" -Stop');
  Result := '';
end;

// The code to hand to configure.ps1, or '' to keep the current one (or, silently, to let it generate one).
function ChosenCode(): String;
begin
  Result := '';
  if not PairPageReady then
    Result := ExpandConstant('{param:PairingCode|}')
  else if RbEnter.Checked then
    Result := Normalize(EdEnter.Text)
  else if RbNew.Checked then
    Result := NewCode;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Args, Code, Hotkey: String;
begin
  if CurStep <> ssPostInstall then
    exit;
  Args := '-File "' + ExpandConstant('{app}\configure.ps1') + '" -InstallDir "' + ExpandConstant('{app}') + '"';
  // Optional fixed fallback peer, for scripted installs only.
  if ExpandConstant('{param:PeerHost|}') <> '' then
    Args := Args + ' -PeerHost "' + ExpandConstant('{param:PeerHost|}') + '"';
  Hotkey := Trim(EdHotkey.Text);
  if Hotkey <> '' then
    Args := Args + ' -Hotkey "' + Hotkey + '"';
  Code := ChosenCode();
  if Code <> '' then
    Args := Args + ' -PairingCode "' + Code + '"';
  // Firewall rules for the local subnet; configure.ps1 only asks for admin (UAC) when they're missing or wrong.
  if not HasParam('/NoFirewall') then
    Args := Args + ' -Firewall';
  if RunPowerShell(Args) <> 0 then
    SuppressibleMsgBox('AudioSwitch was installed, but setting it up failed. Details are in ' +
      ExpandConstant('{app}\install.log') + '.', mbError, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    RunPowerShell('-File "' + ExpandConstant('{app}\configure.ps1') + '" -InstallDir "' + ExpandConstant('{app}') + '" -Uninstall');
end;
