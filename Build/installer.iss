; Inno Setup Script for FastExplorer
#define MyAppName "FastExplorer"

#ifndef MyAppVersion
#define MyAppVersion "1.0.0"
#endif

#define MyAppPublisher "FastExplorer"
#define MyAppExeName "FastExplorer.exe"

#ifndef AppArch
#define AppArch "x64"
#endif

#ifndef OutputBaseFilename
#define OutputBaseFilename "FastExplorer_Setup_v" + MyAppVersion
#endif

[Setup]
AppId={{D8C9A3F1-5274-4C2E-9C8F-7C91B4C72E60}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
OutputDir=..\dist
OutputBaseFilename={#OutputBaseFilename}
SetupIconFile=..\Assets\icon.ico
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesInstallIn64BitMode=x64compatible arm64
PrivilegesRequired=admin
UsedUserAreasWarning=no
VersionInfoVersion={#MyAppVersion}
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription=FastExplorer Installer
VersionInfoCopyright=Copyright (C) 2026 FastExplorer
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}

[Languages]
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\bin\Release\net10.0-windows10.0.19041.0\win-{#AppArch}\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\icon.ico"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\icon.ico"; Tasks: desktopicon

[Registry]
; システム全体 (HKLM) への既定エクスプローラー登録
Root: HKLM; Subkey: "SOFTWARE\FastExplorer"; ValueType: string; ValueName: "InstallPath"; ValueData: "{app}\{#MyAppExeName}"; Flags: uninsdeletekey
Root: HKLM; Subkey: "SOFTWARE\FastExplorer"; ValueType: dword; ValueName: "ReplaceDefaultExplorer"; ValueData: 1; Flags: uninsdeletekey
Root: HKLM; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{#MyAppExeName}"; ValueType: string; ValueData: "{app}\{#MyAppExeName}"; Flags: uninsdeletekey
Root: HKLM; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{#MyAppExeName}"; ValueType: string; ValueName: "Path"; ValueData: "{app}"; Flags: uninsdeletekey

; Directory (フォルダーのダブルクリック / 開く / 探索) - HKLM
Root: HKLM; Subkey: "SOFTWARE\Classes\Directory\shell"; ValueType: string; ValueData: "open"; Flags: uninsdeletekeyifempty
Root: HKLM; Subkey: "SOFTWARE\Classes\Directory\shell\open\command"; ValueType: string; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Flags: uninsdeletekeyifempty
Root: HKLM; Subkey: "SOFTWARE\Classes\Directory\shell\open\command"; ValueType: string; ValueName: "DelegateExecute"; ValueData: "{{11dbb47c-a525-400b-9e80-a54615a090c0}"; Flags: uninsdeletekeyifempty
Root: HKLM; Subkey: "SOFTWARE\Classes\Directory\shell\explore\command"; ValueType: string; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Flags: uninsdeletekeyifempty
Root: HKLM; Subkey: "SOFTWARE\Classes\Directory\shell\explore\command"; ValueType: string; ValueName: "DelegateExecute"; ValueData: "{{11dbb47c-a525-400b-9e80-a54615a090c0}"; Flags: uninsdeletekeyifempty

; Drive (ドライブのダブルクリック / 開く / 探索) - HKLM
Root: HKLM; Subkey: "SOFTWARE\Classes\Drive\shell"; ValueType: string; ValueData: "open"; Flags: uninsdeletekeyifempty
Root: HKLM; Subkey: "SOFTWARE\Classes\Drive\shell\open\command"; ValueType: string; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Flags: uninsdeletekeyifempty
Root: HKLM; Subkey: "SOFTWARE\Classes\Drive\shell\open\command"; ValueType: string; ValueName: "DelegateExecute"; ValueData: "{{11dbb47c-a525-400b-9e80-a54615a090c0}"; Flags: uninsdeletekeyifempty
Root: HKLM; Subkey: "SOFTWARE\Classes\Drive\shell\explore\command"; ValueType: string; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Flags: uninsdeletekeyifempty
Root: HKLM; Subkey: "SOFTWARE\Classes\Drive\shell\explore\command"; ValueType: string; ValueName: "DelegateExecute"; ValueData: "{{11dbb47c-a525-400b-9e80-a54615a090c0}"; Flags: uninsdeletekeyifempty

; ユーザー個別 (HKCU) への既定エクスプローラー登録
Root: HKCU; Subkey: "Software\FastExplorer"; ValueType: string; ValueName: "InstallPath"; ValueData: "{app}\{#MyAppExeName}"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\FastExplorer"; ValueType: dword; ValueName: "ReplaceDefaultExplorer"; ValueData: 1; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\App Paths\{#MyAppExeName}"; ValueType: string; ValueData: "{app}\{#MyAppExeName}"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\App Paths\{#MyAppExeName}"; ValueType: string; ValueName: "Path"; ValueData: "{app}"; Flags: uninsdeletekey

; Directory (フォルダーのダブルクリック / 開く / 探索) - HKCU
Root: HKCU; Subkey: "Software\Classes\Directory\shell"; ValueType: string; ValueData: "open"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\Directory\shell\open\command"; ValueType: string; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\Directory\shell\open\command"; ValueType: string; ValueName: "DelegateExecute"; ValueData: "{{11dbb47c-a525-400b-9e80-a54615a090c0}"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\Directory\shell\explore\command"; ValueType: string; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\Directory\shell\explore\command"; ValueType: string; ValueName: "DelegateExecute"; ValueData: "{{11dbb47c-a525-400b-9e80-a54615a090c0}"; Flags: uninsdeletekey

; Drive (ドライブのダブルクリック / 開く / 探索) - HKCU
Root: HKCU; Subkey: "Software\Classes\Drive\shell"; ValueType: string; ValueData: "open"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\Drive\shell\open\command"; ValueType: string; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\Drive\shell\open\command"; ValueType: string; ValueName: "DelegateExecute"; ValueData: "{{11dbb47c-a525-400b-9e80-a54615a090c0}"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\Drive\shell\explore\command"; ValueType: string; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\Drive\shell\explore\command"; ValueType: string; ValueName: "DelegateExecute"; ValueData: "{{11dbb47c-a525-400b-9e80-a54615a090c0}"; Flags: uninsdeletekey

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall runasoriginaluser

[Code]
procedure KillRunningProcesses();
var
  ResultCode: Integer;
begin
  Exec('schtasks.exe', '/end /tn "FastExplorer_Background"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  // 注意: /t フラグを付けると、FastExplorer から起動されたインストーラー自身まで子プロセスとして強制終了されてしまうため /t は使用しない
  Exec('cmd.exe', '/c taskkill.exe /f /im FastExplorer.exe /im FastExplorerWatcher.exe >nul 2>&1', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('powershell.exe', '-NoProfile -NonInteractive -Command "Get-Process -Name FastExplorer,FastExplorerWatcher -ErrorAction SilentlyContinue | Stop-Process -Force"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(300);
end;

procedure CleanStartupShortcuts();
var
  StartupLnk: String;
begin
  StartupLnk := ExpandConstant('{userstartup}\FastExplorer.lnk');
  if FileExists(StartupLnk) then
    DeleteFile(StartupLnk);
  StartupLnk := ExpandConstant('{userstartup}\FastExplorerWatcher.lnk');
  if FileExists(StartupLnk) then
    DeleteFile(StartupLnk);
  StartupLnk := ExpandConstant('{commonstartup}\FastExplorer.lnk');
  if FileExists(StartupLnk) then
    DeleteFile(StartupLnk);
  StartupLnk := ExpandConstant('{commonstartup}\FastExplorerWatcher.lnk');
  if FileExists(StartupLnk) then
    DeleteFile(StartupLnk);
end;

procedure CleanDefaultExplorerRegistrations();
begin
  // 既定のファイルマネージャー関連キーの完全削除
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\Classes\Directory\shell\open');
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\Classes\Directory\shell\explore');
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\Classes\Folder\shell\open');
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\Classes\Folder\shell\explore');
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\Classes\Drive\shell\open');
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\Classes\Drive\shell\explore');
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\Classes\CLSID\{645FF040-5081-101B-9F08-00AA002F954E}\shell\open');
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\Classes\CLSID\{645FF040-5081-101B-9F08-00AA002F954E}\shell\explore');

  // shell の (既定) 値を削除
  RegDeleteValue(HKEY_CURRENT_USER, 'Software\Classes\Directory\shell', '');
  RegDeleteValue(HKEY_CURRENT_USER, 'Software\Classes\Folder\shell', '');
  RegDeleteValue(HKEY_CURRENT_USER, 'Software\Classes\Drive\shell', '');

  // 右クリックコンテキストメニュー関連キーの完全削除
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\Classes\Directory\shell\FastExplorer');
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\Classes\Directory\Background\shell\FastExplorer');
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\Classes\Drive\shell\FastExplorer');
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\Classes\Folder\shell\FastExplorer');

  // アプリケーション情報およびスタートアップ登録の完全削除
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\FastExplorer');
  RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\App Paths\FastExplorer.exe');
  RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'FastExplorerWatcher');
  RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'FastExplorer');
end;

procedure RestartWindowsExplorer();
var
  ResultCode: Integer;
begin
  // explorer.exe を再起動してシェル関連付けキャッシュを即座にリフレッシュ
  Exec('taskkill.exe', '/f /im explorer.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(800);
  Exec('cmd.exe', '/c start explorer.exe', '', SW_HIDE, ewNoWait, ResultCode);
end;

procedure DeleteRootMatchingFiles(const AppDir, Pattern: String);
var
  FindRec: TFindRec;
  FilePath: String;
begin
  if FindFirst(AppDir + '\' + Pattern, FindRec) then
  begin
    try
      repeat
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) = 0 then
        begin
          FilePath := AppDir + '\' + FindRec.Name;
          DeleteFile(FilePath);
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

procedure CleanLegacyAppFolders();
var
  FindRec: TFindRec;
  AppDir, SubDirName, FullSubPath: String;
begin
  // {app} 直下は lib\ のみ残し、旧バージョンのルート展開フォルダー・DLL・ランタイム残骸を整理
  AppDir := ExpandConstant('{app}');
  if (AppDir <> '') and DirExists(AppDir) then
  begin
    if FindFirst(AppDir + '\*', FindRec) then
    begin
      try
        repeat
          if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY <> 0) and
             (FindRec.Name <> '.') and (FindRec.Name <> '..') then
          begin
            SubDirName := Lowercase(FindRec.Name);
            if SubDirName <> 'lib' then
            begin
              FullSubPath := AppDir + '\' + FindRec.Name;
              DelTree(FullSubPath, True, True, True);
            end;
          end;
        until not FindNext(FindRec);
      finally
        FindClose(FindRec);
      end;
    end;

    DeleteRootMatchingFiles(AppDir, '*.dll');
    DeleteRootMatchingFiles(AppDir, '*.pri');
    DeleteRootMatchingFiles(AppDir, '*.pdb');
    DeleteRootMatchingFiles(AppDir, '*.winmd');
    DeleteRootMatchingFiles(AppDir, 'workloads.*.json');
    if FileExists(AppDir + '\FastExplorer.deps.json') then DeleteFile(AppDir + '\FastExplorer.deps.json');
    if FileExists(AppDir + '\FastExplorer.runtimeconfig.json') then DeleteFile(AppDir + '\FastExplorer.runtimeconfig.json');
    if FileExists(AppDir + '\workloads.json') then DeleteFile(AppDir + '\workloads.json');
    if FileExists(AppDir + '\RestartAgent.exe') then DeleteFile(AppDir + '\RestartAgent.exe');
    if FileExists(AppDir + '\createdump.exe') then DeleteFile(AppDir + '\createdump.exe');
  end;
end;

function InitializeSetup(): Boolean;
begin
  KillRunningProcesses();
  CleanStartupShortcuts();
  Result := True;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  KillRunningProcesses();
  CleanStartupShortcuts();
  Result := '';
end;

function InitializeUninstall(): Boolean;
begin
  KillRunningProcesses();
  CleanStartupShortcuts();
  Result := True;
end;

procedure RegisterScheduledTask();
var
  ResultCode: Integer;
  WatcherPath, XmlPath, XmlContent: String;
begin
  WatcherPath := ExpandConstant('{app}\FastExplorerWatcher.exe');
  XmlPath := ExpandConstant('{tmp}\FastExplorer_Task.xml');

  XmlContent := 
    '<?xml version="1.0" encoding="UTF-16"?>' + #13#10 +
    '<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">' + #13#10 +
    '  <RegistrationInfo>' + #13#10 +
    '    <Description>FastExplorer Background Resident for Instant Launch</Description>' + #13#10 +
    '  </RegistrationInfo>' + #13#10 +
    '  <Triggers>' + #13#10 +
    '    <LogonTrigger>' + #13#10 +
    '      <Enabled>true</Enabled>' + #13#10 +
    '    </LogonTrigger>' + #13#10 +
    '  </Triggers>' + #13#10 +
    '  <Principals>' + #13#10 +
    '    <Principal id="Author">' + #13#10 +
    '      <LogonType>InteractiveToken</LogonType>' + #13#10 +
    '      <RunLevel>LeastPrivilege</RunLevel>' + #13#10 +
    '    </Principal>' + #13#10 +
    '  </Principals>' + #13#10 +
    '  <Settings>' + #13#10 +
    '    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>' + #13#10 +
    '    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>' + #13#10 +
    '    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>' + #13#10 +
    '    <AllowHardTerminate>true</AllowHardTerminate>' + #13#10 +
    '    <StartWhenAvailable>false</StartWhenAvailable>' + #13#10 +
    '    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>' + #13#10 +
    '    <IdleSettings>' + #13#10 +
    '      <StopOnIdleEnd>false</StopOnIdleEnd>' + #13#10 +
    '      <RestartOnIdle>false</RestartOnIdle>' + #13#10 +
    '    </IdleSettings>' + #13#10 +
    '    <AllowStartOnDemand>true</AllowStartOnDemand>' + #13#10 +
    '    <Enabled>true</Enabled>' + #13#10 +
    '    <Hidden>false</Hidden>' + #13#10 +
    '    <RunOnlyIfIdle>false</RunOnlyIfIdle>' + #13#10 +
    '    <WakeToRun>false</WakeToRun>' + #13#10 +
    '    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>' + #13#10 +
    '    <Priority>7</Priority>' + #13#10 +
    '  </Settings>' + #13#10 +
    '  <Actions Context="Author">' + #13#10 +
    '    <Exec>' + #13#10 +
    '      <Command>' + WatcherPath + '</Command>' + #13#10 +
    '    </Exec>' + #13#10 +
    '  </Actions>' + #13#10 +
    '</Task>';

  SaveStringToFile(XmlPath, XmlContent, False);
  Exec('schtasks.exe', '/create /tn "FastExplorer_Background" /xml "' + XmlPath + '" /f', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  DeleteFile(XmlPath);

  // インストール完了直後に Watcher を非昇格ユーザー権限で起動して Win+E 即応開始
  // (管理者権限で直接 Exec すると、Watcher から起動される FastExplorer.exe まで昇格状態になり
  //  通常権限からの Named Pipe 接続が拒否されて再起動できなくなる)
  if not ExecAsOriginalUser(WatcherPath, '', '', SW_HIDE, ewNoWait, ResultCode) then
  begin
    Exec('schtasks.exe', '/run /tn "FastExplorer_Background"', '', SW_HIDE, ewNoWait, ResultCode);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
  begin
    KillRunningProcesses();
    CleanStartupShortcuts();
    CleanLegacyAppFolders();
  end
  else if CurStep = ssPostInstall then
  begin
    CleanLegacyAppFolders();
    RegisterScheduledTask();
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
begin
  if CurUninstallStep = usUninstall then
  begin
    KillRunningProcesses();
    CleanStartupShortcuts();
    CleanLegacyAppFolders();
    CleanDefaultExplorerRegistrations();
    Exec('schtasks.exe', '/delete /tn "FastExplorer_Background" /f', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end
  else if CurUninstallStep = usPostUninstall then
  begin
    RestartWindowsExplorer();
  end;
end;
