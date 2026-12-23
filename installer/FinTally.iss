; FinTally Windows 离线安装包脚本 (Inno Setup 6)
; 使用前请先运行 installer\publish.ps1 生成 publish\win-x64 自包含发布目录

#define MyAppName "FinTally 财务核算与供应商对账系统"
#define MyAppShortName "FinTally"
#define MyAppVersion "1.5.1"
#define MyAppPublisher "FinTally"
#define MyAppExeName "FinTally.App.exe"
#define PublishDir "..\publish\win-x64"

[Setup]
AppId={{D9C83B4A-7F1B-4C72-9B2D-F1A7A88E1001}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppShortName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\publish\installer
OutputBaseFilename=FinTally_Setup_v{#MyAppVersion}_win-x64
SetupIconFile=..\src\FinTally.App\Assets\FinTally.ico
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=yes
AppMutex=Local\FinTally_AppRunning
UninstallDisplayIcon={app}\{#MyAppExeName}

[Languages]
; 基于内置 Default.isl 并在下方提供全中文界面文案，避免依赖外部额外下载 ChineseSimplified.isl
Name: "zh_CN"; MessagesFile: "compiler:Default.isl"

[Messages]
SetupAppTitle=安装 - {#MyAppName}
SetupWindowTitle=安装 - {#MyAppName} v{#MyAppVersion}
ButtonBack=< 上一步(&B)
ButtonNext=下一步(&N) >
ButtonInstall=立即安装(&I)
ButtonFinish=完成(&F)
ButtonCancel=取消
ButtonBrowse=浏览(&R)...
WelcomeLabel1=欢迎使用 [name] 安装向导
WelcomeLabel2=即将把 [name/ver] 安装到您的 Windows 电脑。%n%n本软件为纯本地高精度财务核算与对账桌面应用，支持程序与账套数据解耦存放（可独立存放于非系统盘并配置外部镜像备份），支持离线免联网运行。%n%n建议在继续前关闭正在运行的 FinTally 程序。
WizardSelectDir=选择安装位置
SelectDirDesc=您希望将 [name] 安装在何处？
SelectDirLabel3=安装程序将把 [name] 安装至以下文件夹。
SelectDirBrowseLabel=要继续，请单击“下一步”。如果您想选择其他文件夹，请单击“浏览”。
WizardSelectTasks=选择附加任务
SelectTasksDesc=您希望执行哪些附加任务？
SelectTasksLabel2=选择安装 [name] 时希望执行的附加任务，然后单击“下一步”。
WizardReady=准备安装
ReadyLabel1=安装程序现已准备好开始在您的电脑上安装 [name]。
ReadyLabel2a=单击“安装”继续，如果您想查看或更改设置，请单击“上一步”。
WizardInstalling=正在安装
InstallingLabel=请稍候，安装程序正在您的电脑上安装 [name]。
FinishedHeadingLabel=[name] 安装向导已完成
FinishedLabelNoIcons=安装程序已在您的电脑上完成 [name] 的安装。
FinishedLabel=安装程序已在您的电脑上完成 [name] 的安装。您可以通过桌面或开始菜单快捷方式启动本系统。
ClickFinish=单击“完成”退出安装向导。
ExitSetupTitle=退出安装
ExitSetupMessage=安装尚未完成。如果现在退出，程序将不会被安装。%n%n确定要退出安装吗？
ConfirmUninstall=确定要完全卸载 %1 及其所有组件吗？（您的本地账套数据库与备份文件将被永久保留，不会被删除。）
UninstallAppFullTitle=卸载 %1
UninstallAppTitle=卸载
UninstallStatusLabel=请稍候，正在从您的电脑卸载 %1...
UninstalledAll=已成功从您的电脑卸载 %1。
UninstalledMost=卸载 %1 已完成，部分文件未能自动删除，可稍后手动清理。
UninstallUnsupportedVer=无法识别卸载日志格式，无法继续卸载。
UninstallOpenError=无法打开卸载日志文件：%1
StatusClosingApplications=正在关闭运行中的应用程序...
StatusRestartingApplications=正在重新启动应用程序...
ButtonOK=确定
ButtonYes=是(&Y)
ButtonYesToAll=全部是(&A)
ButtonNo=否(&N)
ButtonNoToAll=全部否(&L)
ErrorCloseApplications=安装程序无法自动关闭以下正在运行的应用程序，请手动关闭（含任务栏托盘图标）后重试：

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式 (&D)"; GroupDescription: "附加任务:"; Flags: checkedonce
Name: "autostart"; Description: "开机自动启动并静默驻留任务栏托盘 (&A)"; GroupDescription: "附加任务:"; Flags: unchecked dontinheritcheck

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "FinTally"; ValueData: """{app}\{#MyAppExeName}"" --tray"; Flags: uninsdeletevalue; Tasks: autostart

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppShortName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "安装完成后立即启动 {#MyAppName}"; Flags: nowait postinstall skipifsilent

[Code]
function InitializeUninstall(): Boolean;
begin
  Result := True;
  if CheckForMutexes('Local\FinTally_AppRunning') then
  begin
    MsgBox('检测到 FinTally 正在运行（可能驻留在任务栏右下角托盘中）。' + #13#10 + #13#10 + '请先右键单击托盘图标选择「退出 FinTally」，然后再重新执行卸载。', mbError, MB_OK);
    Result := False;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'FinTally');
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run', 'FinTally');
  end;
end;

// 说明：本地账套数据库与热备份存放于用户独立数据目录（默认 %LocalAppData%\FinTally\，支持迁移至非系统盘如 D:\FinTallyData\ 及配置外部镜像备份），卸载或覆盖升级默认永久保留财务数据，绝不误删。
