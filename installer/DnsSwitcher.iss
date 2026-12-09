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

[Messages]
russian.ConfirmUninstall=Удалить %1, включая списки DNS, сайтов и настройки?
english.ConfirmUninstall=Remove %1, including its DNS and site lists and settings?

[CustomMessages]
russian.LaunchDnsSwitcher=Запустить DnsSwitcher
english.LaunchDnsSwitcher=Launch DnsSwitcher

[Files]
Source: "{#PublishDirectory}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\LICENSE"; DestDir: "{app}"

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

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  Result := '';
  if CompareText(ExpandConstant('{app}'), ExpandConstant('{autopf}\DnsSwitcher')) <> 0 then
  begin
    Result := 'Install DnsSwitcher in its default Program Files directory to protect its DNS service.';
    Exit;
  end;

  if RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\DnsSwitcher') then
    if not Exec(ExpandConstant('{app}\DnsSwitcher.Admin.exe'), 'stop-service', ExpandConstant('{app}'),
                SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
      Result := 'Unable to stop the DnsSwitcher service for the update.';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  if CurStep <> ssPostInstall then
    Exit;

  if not Exec(ExpandConstant('{app}\DnsSwitcher.Admin.exe'), 'install-service', ExpandConstant('{app}'),
              SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
    RaiseException('Unable to install or start the DnsSwitcher service.');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
begin
  if CurUninstallStep <> usAppMutexCheck then
    Exit;

  if not Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM DnsSwitcher.App.exe /F', '',
              SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    RaiseException('Unable to stop DnsSwitcher. Close it from the notification area and try again.');

  if not Exec(ExpandConstant('{app}\DnsSwitcher.Admin.exe'), 'remove-service', ExpandConstant('{app}'),
              SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    RaiseException('Unable to start the DNS cleanup operation. DnsSwitcher is still installed.');

  if ResultCode <> 0 then
    RaiseException(Format('DNS cleanup failed (code %d). DnsSwitcher is still installed.', [ResultCode]));
end;
