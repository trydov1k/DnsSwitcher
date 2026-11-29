#define AppName "DnsSwitcher"
#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif
#ifndef PublishDirectory
  #define PublishDirectory "..\artifacts\publish"
#endif
#ifndef InstallerOutput
  #define InstallerOutput "..\artifacts\installer"
#endif

[Setup]
AppId=DnsSwitcher
AppName={#AppName}
AppVersion={#AppVersion}
DefaultDirName={autopf}\DnsSwitcher
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
OutputDir={#InstallerOutput}
OutputBaseFilename=DnsSwitcher-Setup-x64
Compression=lzma2
SolidCompression=yes
CloseApplications=yes
RestartApplications=no
UninstallDisplayIcon={app}\DnsSwitcher.ico,0

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
russian.LaunchDnsSwitcher=Запустить DnsSwitcher
english.LaunchDnsSwitcher=Launch DnsSwitcher

[Files]
Source: "{#PublishDirectory}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\DnsSwitcher"; Filename: "{app}\DnsSwitcher.App.exe"; IconFilename: "{app}\DnsSwitcher.ico"; IconIndex: 0

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "DnsSwitcher"; ValueData: """{app}\DnsSwitcher.App.exe"""; Flags: uninsdeletevalue; Check: RegisterStartup

[Run]
Filename: "{app}\DnsSwitcher.App.exe"; Description: "{cm:LaunchDnsSwitcher}"; Flags: postinstall nowait skipifsilent runasoriginaluser

[UninstallDelete]
Type: filesandordirs; Name: "{localappdata}\DnsSwitcher"
Type: filesandordirs; Name: "{app}\state"

[Code]
var
  ExistingInstall: Boolean;

function InitializeSetup(): Boolean;
begin
  ExistingInstall :=
    RegKeyExists(HKLM, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\DnsSwitcher_is1') or
    RegKeyExists(HKLM64, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\DnsSwitcher_is1');
  Result := True;
end;

function RegisterStartup(): Boolean;
begin
  Result := not ExistingInstall;
end;

function InitializeUninstall(): Boolean;
var
  ResultCode: Integer;
begin
  Result := False;
  if not UninstallSilent then
    if MsgBox('DnsSwitcher will remove its DNS and site lists and all application settings. Continue?',
              mbConfirmation, MB_YESNO) <> IDYES then
      Exit;

  if not Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM DnsSwitcher.App.exe /F', '',
              SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    MsgBox('Unable to stop DnsSwitcher. Close it from the notification area and try again.', mbError, MB_OK);
    Exit;
  end;

  if not Exec(ExpandConstant('{app}\DnsSwitcher.Admin.exe'), 'uninstall', ExpandConstant('{app}'),
              SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    MsgBox('Unable to start the DNS cleanup operation. DnsSwitcher is still installed.', mbError, MB_OK);
    Exit;
  end;

  if ResultCode <> 0 then
  begin
    MsgBox(Format('DNS cleanup failed (code %d). DnsSwitcher is still installed. Try again after checking the adapter and closing any active DNS operation.', [ResultCode]), mbError, MB_OK);
    Exit;
  end;

  Result := True;
end;
