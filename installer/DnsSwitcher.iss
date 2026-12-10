#ifdef ServerBuild
  #define AppName "DnsSwitcher Server"
  #define Edition "Server"
  #define SetupFile "DnsSwitcher-Server-Setup-x64"
#else
  #define AppName "DnsSwitcher"
  #define Edition "Desktop"
  #define SetupFile "DnsSwitcher-Setup-x64"
#endif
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
OutputBaseFilename={#SetupFile}
Compression=lzma2
SolidCompression=yes
CloseApplications=yes
RestartApplications=no
UsePreviousTasks=no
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
russian.InstallZapret=Установить или обновить Zapret 2.0.0
english.InstallZapret=Install or upgrade to Zapret 2.0.0
russian.InstallingZapret=Установка Zapret 2.0.0…
english.InstallingZapret=Installing Zapret 2.0.0…
russian.ZapretInstallFailed=Не удалось установить Zapret. Повторить установку можно на вкладке Zapret в DnsSwitcher.
english.ZapretInstallFailed=Zapret could not be installed. You can retry from the Zapret tab in DnsSwitcher.
russian.InstallWarp=Установить Cloudflare WARP
english.InstallWarp=Install Cloudflare WARP
russian.InstallingWarp=Загрузка и запуск официального установщика Cloudflare WARP…
english.InstallingWarp=Downloading and launching the official Cloudflare WARP installer…
russian.WarpInstallFailed=Установка WARP не завершилась. Повторить установку можно в настройках WARP в DnsSwitcher.
english.WarpInstallFailed=WARP setup did not complete. You can retry in the WARP settings in DnsSwitcher.

#ifndef ServerBuild
[Tasks]
Name: "zapret"; Description: "{cm:InstallZapret}"; Flags: unchecked
Name: "warp"; Description: "{cm:InstallWarp}"; Flags: unchecked
#endif

[Files]
Source: "{#PublishDirectory}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\LICENSE"; DestDir: "{app}"

#ifndef ServerBuild
[Icons]
Name: "{userprograms}\DnsSwitcher"; Filename: "{app}\DnsSwitcher.App.exe"; IconFilename: "{app}\DnsSwitcher.ico"; IconIndex: 0
#endif

[Registry]
Root: HKLM; Subkey: "Software\DnsSwitcher"; ValueType: string; ValueName: "Edition"; ValueData: "{#Edition}"; Flags: uninsdeletevalue uninsdeletekeyifempty
#ifndef ServerBuild
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "DnsSwitcher"; ValueData: """{app}\DnsSwitcher.App.exe"""; Flags: uninsdeletevalue; Check: RegisterStartup

[Run]
Filename: "{app}\DnsSwitcher.App.exe"; Description: "{cm:LaunchDnsSwitcher}"; Flags: postinstall nowait skipifsilent runasoriginaluser
#endif

[UninstallDelete]
Type: filesandordirs; Name: "{localappdata}\DnsSwitcher"
Type: filesandordirs; Name: "{app}\state"

[Code]
var
  ExistingInstall: Boolean;
#ifndef ServerBuild
  WarpRestartRequired: Boolean;

function NeedRestart(): Boolean;
begin
  Result := WarpRestartRequired;
end;
#endif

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
  ExistingEdition: String;
begin
  Result := '';
  if CompareText(ExpandConstant('{app}'), ExpandConstant('{autopf}\DnsSwitcher')) <> 0 then
  begin
    Result := 'Install DnsSwitcher in its default Program Files directory to protect its DNS service.';
    Exit;
  end;

  if ExistingInstall then
  begin
    if not RegQueryStringValue(HKLM, 'Software\DnsSwitcher', 'Edition', ExistingEdition) then
      ExistingEdition := 'Desktop';
    if CompareText(ExistingEdition, '{#Edition}') <> 0 then
    begin
      Result := 'Uninstall the existing DnsSwitcher edition before switching between Desktop and Server.';
      Exit;
    end;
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

#ifndef ServerBuild
  if WizardIsTaskSelected('zapret') then
  begin
    WizardForm.StatusLabel.Caption := CustomMessage('InstallingZapret');
    if not Exec(ExpandConstant('{app}\DnsSwitcher.App.exe'), '--setup-zapret', ExpandConstant('{app}'),
                SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
    begin
      Log('Zapret 2.0.0 installation failed.');
      if not WizardSilent then
        MsgBox(CustomMessage('ZapretInstallFailed'), mbError, MB_OK);
    end;
  end;

  if WizardIsTaskSelected('warp') then
  begin
    WizardForm.StatusLabel.Caption := CustomMessage('InstallingWarp');
    if not Exec(ExpandConstant('{app}\DnsSwitcher.App.exe'), '--setup-warp', ExpandConstant('{app}'),
                SW_HIDE, ewWaitUntilTerminated, ResultCode) then
      ResultCode := 1;
    if ResultCode = 3010 then
      WarpRestartRequired := True
    else if ResultCode <> 0 then
    begin
      Log('Cloudflare WARP installation did not complete.');
      if not WizardSilent then
        MsgBox(CustomMessage('WarpInstallFailed'), mbError, MB_OK);
    end;
  end;
#endif
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
begin
  if CurUninstallStep <> usAppMutexCheck then
    Exit;

#ifndef ServerBuild
  if not Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM DnsSwitcher.App.exe /F', '',
              SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    RaiseException('Unable to stop DnsSwitcher. Close it from the notification area and try again.');
#endif

  if not Exec(ExpandConstant('{app}\DnsSwitcher.Admin.exe'), 'remove-service', ExpandConstant('{app}'),
              SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    RaiseException('Unable to start the DNS cleanup operation. DnsSwitcher is still installed.');

  if ResultCode <> 0 then
    RaiseException(Format('DNS cleanup failed (code %d). DnsSwitcher is still installed.', [ResultCode]));
end;
