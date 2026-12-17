; CCMonitor V4 安装包（Inno Setup 6）
; 仅中文界面，无语言选择。
;
; 安装本身写成「申请管理员」：安装包启动时就弹 UAC，{autopf} 落在
; C:\Program Files\CCMonitor，快捷方式、卸载项对所有用户可见。
; 程序运行时仍是普通权限（用户态托盘/悬浮条不需要提权），
; 安装器只负责安装文件，用户级选项由当前用户启动后应用。

#define MyAppName "CCMonitor"
; 版本号单一来源：v4_fluid\VERSION.txt（csproj 读同一个文件）
#define MyAppVersion Trim(FileRead(FileOpen("..\..\VERSION.txt")))
#define MyAppPublisher "CCMonitor"
#define MyAppExeName "CCMonitor.V4.Prototype.exe"

[Setup]
; AppId 从 4.1.7 起换新 GUID。
; 原因：4.1.1~4.1.6 的旧 AppId 已经以「按用户模式」写进 HKCU，
; Inno Setup 一旦发现同 AppId 的既有安装，就会沿用当时的安装模式，
; 于是 PrivilegesRequired=admin 与 UsePreviousPrivileges=no 都被忽略，
; 既不弹 UAC 也装回 %LOCALAPPDATA%。换 GUID 让新版与旧记录彻底解耦，
; 首次运行必然按 PrivilegesRequired=admin 提权安装。
; 保留旧的按用户安装记录，用户可自行从原卸载入口移除。
AppId={{C4E8B7A1-3D52-4F96-9A1E-8B2C5D7F6E03}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
; 安装包 exe 自身的文件版本（资源管理器「属性 → 详细信息」），之前为空。
VersionInfoVersion={#MyAppVersion}
AppVerName={#MyAppName} V4
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\CCMonitor
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
; 安装需要管理员：UAC 提示在向导启动前出现
PrivilegesRequired=admin
; 关键：默认 UsePreviousPrivileges=yes 会让安装器「继承上次的安装模式」。
; 4.1.1 曾以 {localappdata} 按用户安装，于是后续版本即使写了 PrivilegesRequired=admin
; 也会被静默降级成按用户安装（不弹 UAC、装回 %LOCALAPPDATA%\Programs\CCMonitor）。
; 这是 4.1.2~4.1.6 一直没提权、也没进 Program Files 的根本原因。
; 设为 no：每次都严格按 PrivilegesRequired=admin 执行，启动即请求管理员。
UsePreviousPrivileges=no
; PrivilegesRequired 保持 admin：决定「装到 Program Files + 写 HKLM」。
;
; 关于 UAC 弹窗时机（2026-12-03 实测修正，之前结论是错的）：
;   Inno Setup 6.7 的 SetupLdr.e32 / Setup.e32 自带清单**本身就是 asInvoker**，
;   与本 .iss 怎么写无关；提权靠装载器运行时再重新拉起自己。所以：
;     · exe 没有 UAC 盾牌，资源管理器双击不提示 → 用户以为「没请求管理员」；
;     · 装载器必须先解压到 %TEMP%\is-XXXX.tmp，普通权限下若残留属主为
;       BUILTIN\Administrators 的 is-*.tmp，就报「错误 5: 拒绝访问」直接退出，
;       连提权的机会都没有。
;
;   现在由 build-installer.ps1 在 ISCC 之后调用 v4_fluid\tools\set-manifest.exe，
;   把清单里的 level="asInvoker" 等长改成 level="requireAdministrator"
;   （必须等长：EndUpdateResource 会重写 PE 并丢掉 Inno 追加在文件尾的载荷）。
;   Windows 于是会在进程创建时就弹 UAC。
;
;   不要为了「支持 /CURRENTUSER」把 PrivilegesRequiredOverridesAllowed 加回来 ——
;   那不是清单变成 asInvoker 的原因，加了也只会让人误判。
OutputDir=..\dist
; 输出名也带版本，同样来自 VERSION.txt
OutputBaseFilename=CCMonitor-Setup-{#MyAppVersion}
; 4.6.28：最大压缩 + 固实压缩。同内容比 lzma2/fast 小 8~12%，
; 代价只是编译和安装各多十几秒（180 MB 级载荷仍在 1 分钟内）。
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ShowLanguageDialog=no
; 始终写安装日志（%TEMP%\Setup Log*.txt），便于定位运行期脚本错误。
SetupLogging=yes
SetupIconFile=..\Assets\CCMonitor.ico
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName} V4
CloseApplications=yes
RestartApplications=no
AllowNoIcons=yes

[Languages]
; build-installer.ps1 会把 prototype\build\ChineseSimplified.isl 复制到编译器 Languages 目录
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务："; Flags: checkedonce

[Files]
Source: "close-old.exe"; Flags: dontcopy
Source: "..\dist\CCMonitor.V4\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName} V4"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\卸载 {#MyAppName} V4"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName} V4"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

; 屏保注册由应用根据用户设置完成。不要覆盖恢复登录选项和其他屏保。

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "立即运行 {#MyAppName} V4"; Flags: nowait postinstall skipifsilent

[Code]
{ Use Inno's Restart Manager for files belonging to this installation.
  Do not terminate portable copies, remove unrelated setup folders or purge older installs. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  SaverScr, BackupDir, Stamp, Target: String;
  Code: Integer;
begin
  Result := '';
  Target := ExpandConstant('{app}\{#MyAppExeName}');
  if FileExists(Target) then
  begin
    Result := '旧版尚未退出。请从托盘退出 CCMonitor 后重试。';
    ExtractTemporaryFile('close-old.exe');
    if not Exec(ExpandConstant('{tmp}\close-old.exe'), '"' + Target + '" request', '', SW_HIDE, ewWaitUntilTerminated, Code) then Exit;
    if Code = 1 then
    begin
      if WizardSilent then Exit;
      if MsgBox('该目录中的旧版仍在运行。强制关闭可能丢失未保存的数据。是否强制关闭并继续？', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) <> IDYES then Exit;
      if not Exec(ExpandConstant('{tmp}\close-old.exe'), '"' + Target + '" confirmed', '', SW_HIDE, ewWaitUntilTerminated, Code) then Exit;
    end;
    if Code <> 0 then Exit;
    Result := '';
  end;
  SaverScr := ExpandConstant('{app}') + '\CCMonitor.scr';
  if FileExists(SaverScr) then
  begin
    Stamp := GetDateTimeString('yyyymmddhhnnss', '-', ':');
    BackupDir := ExpandConstant('{app}') + '\backup';
    ForceDirectories(BackupDir);
    CopyFile(SaverScr, BackupDir + '\CCMonitor-' + Stamp + '.scr', False);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir, ActiveSaver: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    { 4.5.0：卸载时询问是否连同用户数据一起删除。
      %APPDATA%\CCMonitor 里有 ui-settings.json、routers.json、
      battery-devices.json、vault.json、providers（含 API Key 和插件）、
      backups、ccmonitor.conf。默认保留，只有用户明确点「是」才删。 }
    DataDir := ExpandConstant('{userappdata}\CCMonitor');
    if DirExists(DataDir) and (not UninstallSilent) then
    begin
      if MsgBox('是否删除全部本地数据？' + #13#10 + #13#10 +
                '包括设置、路由器资料、外设电量记录、密码本、供应商插件/API Key、备份和明文配置快照。' + #13#10 +
                '选择「否」将保留这些数据，便于重新安装后继续使用。',
                mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      begin
        DelTree(DataDir, True, True, True);
      end;
    end;
  end;

  if (CurUninstallStep = usPostUninstall) and
     RegQueryStringValue(HKCU, 'Control Panel\Desktop', 'SCRNSAVE.EXE', ActiveSaver) and
     (CompareText(ActiveSaver, ExpandConstant('{app}\CCMonitor.scr')) = 0) then
  begin
    RegWriteStringValue(HKCU, 'Control Panel\Desktop', 'ScreenSaveActive', '0');
    RegDeleteValue(HKCU, 'Control Panel\Desktop', 'SCRNSAVE.EXE');
  end;
end;



