#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif

#ifndef PublishDir
  #define PublishDir "publish\win-x64"
#endif

[Setup]
AppId={{4C7F9A21-6E3B-4D85-9A14-2B8E5C6F1D09}
AppName=GlintBox
AppVersion={#MyAppVersion}
AppVerName=GlintBox {#MyAppVersion}
AppPublisher=GlintBox
DefaultDirName={autopf}\GlintBox
DefaultGroupName=GlintBox
AllowNoIcons=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
UsePreviousAppDir=yes
UsePreviousGroup=yes
UsePreviousTasks=yes
AppMutex=Local\GlintBox_SingleInstance_Mutex
CloseApplications=yes
SetupIconFile=..\src\GlintBox.App\Assets\Icons\glintbox.ico
UninstallDisplayIcon={app}\GlintBox.exe
UninstallDisplayName=GlintBox
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
OutputDir=output
OutputBaseFilename=GlintBox-Setup-{#MyAppVersion}-win-x64

[Languages]
Name: "chinesesimplified"; MessagesFile: "ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加选项:"
Name: "autostart"; Description: "开机自动启动（最高权限静默启动至托盘，免 UAC 弹窗）"; GroupDescription: "附加选项:"; Flags: unchecked
Name: "cleanconfig"; Description: "清理已有配置与节点（全新初始化，不删除手动导出的备份）"; GroupDescription: "附加选项:"; Flags: unchecked dontinheritcheck

[InstallDelete]
Type: files; Name: "{userappdata}\GlintBox\state.json"; Tasks: cleanconfig; Check: not IsAutoUpdateMode
Type: files; Name: "{userappdata}\GlintBox\active-sing-box.json"; Tasks: cleanconfig; Check: not IsAutoUpdateMode
Type: files; Name: "{userappdata}\GlintBox\candidate-sing-box.json"; Tasks: cleanconfig; Check: not IsAutoUpdateMode
Type: files; Name: "{userappdata}\GlintBox\last-good-sing-box.json"; Tasks: cleanconfig; Check: not IsAutoUpdateMode
Type: files; Name: "{userappdata}\GlintBox\cache.db"; Tasks: cleanconfig; Check: not IsAutoUpdateMode
Type: files; Name: "{userappdata}\GlintBox\proxy-backup.json"; Tasks: cleanconfig; Check: not IsAutoUpdateMode

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\GlintBox"; Filename: "{app}\GlintBox.exe"
Name: "{group}\卸载 GlintBox"; Filename: "{uninstallexe}"
Name: "{autodesktop}\GlintBox"; Filename: "{app}\GlintBox.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\GlintBox.exe"; Parameters: "--set-autostart=true"; StatusMsg: "正在注册开机静默自启计划任务..."; Flags: runhidden waituntilterminated; Tasks: autostart
Filename: "{app}\GlintBox.exe"; Description: "立即启动 GlintBox"; Flags: nowait postinstall skipifsilent shellexec
Filename: "{app}\GlintBox.exe"; Flags: nowait shellexec; Check: IsAutoUpdateMode

[UninstallRun]
Filename: "schtasks.exe"; Parameters: "/Delete /TN ""GlintBoxAutoStart"" /F"; Flags: runhidden; RunOnceId: "RemoveGlintBoxAutoStart"

[Code]
const
  GlintBoxUninstallRegKey = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{4C7F9A21-6E3B-4D85-9A14-2B8E5C6F1D09}_is1';

function IsAutoUpdateMode(): Boolean;
begin
  Result := ExpandConstant('{param:autoupdate|0}') = '1';
end;

function TryReadInstalledFromRoot(const RootKey: Integer; var Ver, Dir: String): Boolean;
begin
  Result := False;
  if not RegKeyExists(RootKey, GlintBoxUninstallRegKey) then
    Exit;

  Ver := '';
  Dir := '';
  RegQueryStringValue(RootKey, GlintBoxUninstallRegKey, 'DisplayVersion', Ver);
  if not RegQueryStringValue(RootKey, GlintBoxUninstallRegKey, 'InstallLocation', Dir) then
    RegQueryStringValue(RootKey, GlintBoxUninstallRegKey, 'Inno Setup: App Path', Dir);

  Result := (Ver <> '') or (Dir <> '');
end;

function TryReadInstalledInfo(var Ver, Dir: String): Boolean;
begin
  Result := TryReadInstalledFromRoot(HKLM, Ver, Dir);
  if not Result then
    Result := TryReadInstalledFromRoot(HKCU, Ver, Dir);
end;

function InitializeSetup(): Boolean;
var
  OldVer, OldDir, PromptMsg: String;
  WaitTries: Integer;
begin
  Result := True;

  if IsAutoUpdateMode() then
  begin
    WaitTries := 0;
    while (WaitTries < 66) and CheckForMutexes('Local\GlintBox_SingleInstance_Mutex') do
    begin
      Sleep(300);
      WaitTries := WaitTries + 1;
    end;
    Exit;
  end;

  if (not WizardSilent()) and TryReadInstalledInfo(OldVer, OldDir) then
  begin
    if OldVer = '' then OldVer := '未知版本';
    if OldDir = '' then OldDir := ExpandConstant('{autopf}\GlintBox');

    PromptMsg := '检测到本机已安装 GlintBox v' + OldVer + '：' + #13#10 +
                 '安装路径：' + OldDir + #13#10#13#10 +
                 '是否覆盖安装为 GlintBox v{#MyAppVersion}？' + #13#10 +
                 '（默认保留现有代理节点、订阅与全部配置）';

    if MsgBox(PromptMsg, mbConfirmation, MB_YESNO) <> IDYES then
    begin
      Result := False;
    end;
  end;
end;
