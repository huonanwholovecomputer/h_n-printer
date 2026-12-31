; HN打印工具 C# 桌面版 Inno Setup 安装脚本（W5 / 方案 A）
; 语义对齐 local_print_tool/installer/HN打印工具.iss（只读参考）：同一 AppId、默认目录 {autopf}\h_n printer、
; 快捷方式、覆盖安装先结束旧进程、卸载/升级保留 %APPDATA%\HN打印工具 用户数据；本脚本从不打包或删除用户数据。
; 构建：pwsh -NoProfile -File desktop_dotnet/tools/build-installer.ps1 [-Version 3.0.0] [-IsccPath <ISCC.exe>] [-- 可选代码签名参数]
; 或 ISCC.exe /DMyAppVersion=3.0.0 /DMyPublishDir=<publish> /DMyOutputDir=<dist> HN打印工具.iss
;
; 打包源码 = C# Release 发布目录（自包含 .NET 运行时 + Hn.Desktop.exe + native pdfium.dll + finance 静态资源）。
; 绝不包含 Python 运行时/engine_cli.py/SumatraPDF/源码/测试/私钥/本机配置/日志/缓存。build-installer.ps1 在调用 ISCC 前
; 对发布目录与最终 staging 做独立排除自检（对照 other/tests/verify_installer_excludes.py 的用户数据全集）。

#ifndef MyAppVersion
  #define MyAppVersion "5.0.0"
#endif
#ifndef MyPublishDir
  #define MyPublishDir "..\artifacts\installer\publish"
#endif
#ifndef MyOutputDir
  #define MyOutputDir "..\artifacts\installer\dist"
#endif

[Setup]
AppId={{6F2C8A91-4D7E-4B2A-9E3C-1F0D5B8A7C66}
AppName=HN打印工具
AppVersion={#MyAppVersion}
AppPublisher=HN-Print
VersionInfoVersion={#MyAppVersion}.0
VersionInfoCopyright=GitHub © huonanwholovecomputer 2027
VersionInfoCompany=HN-Print
VersionInfoProductName=HN打印工具
VersionInfoProductVersion={#MyAppVersion}
DefaultDirName={autopf}\h_n printer
DefaultGroupName=HN打印工具
UninstallDisplayIcon={app}\Hn.Desktop.exe
OutputDir={#MyOutputDir}
OutputBaseFilename=h_n-printer_setup_v{#MyAppVersion}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableProgramGroupPage=yes
; 升级/覆盖安装：Inno 先请求关闭正在运行的应用；Code 区再兜底结束旧 C# 与旧 Python 版进程。
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "chinesesimp"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加图标:"; Flags: unchecked

[Files]
; 第二道防线：即使发布目录误混入开发机数据/源码/测试资产也不安装。用户数据全集 = APPDATA/HN打印工具 各项 +
; 旧版 exe 同目录遗留文件 + finance 运行时密钥/数据。实际发布目录还由 build-installer.ps1 的白名单/排除自检先行拦截。
Source: "{#MyPublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; \
  Excludes: "print_config.json,print_config.json.bak,theme_settings.json,theme_settings.json.bak,user_bindings.json,printer-local.db,.processed_tasks.json,print_data.json,printer_profiles.json,logs,pdf_cache,file_cache,duplex_stack,.client_id,finance\print_data.json,finance\finance_hmac.key,finance\*.hmac,finance\*.sealed,agent_api.json,updates,*.pdb,*.cs,*.csproj,*.sln,*.user,*.log,*.tmp,*.py,*.pyc,__pycache__,local_print_tool,tests,other,docs,.git,.agents,.github"

[InstallDelete]
; 只清理旧程序文件；绝不触碰 {app} 下可能遗留的用户数据（由 Excludes 保护）与 %APPDATA%\HN打印工具。
Type: filesandordirs; Name: "{app}\_internal"
Type: files; Name: "{app}\HN打印工具.exe"
Type: filesandordirs; Name: "{app}\api"

[Icons]
Name: "{group}\HN打印工具"; Filename: "{app}\Hn.Desktop.exe"
Name: "{autodesktop}\HN打印工具"; Filename: "{app}\Hn.Desktop.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Hn.Desktop.exe"; Description: "立即运行 HN 打印工具"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; 不删除 %APPDATA%\HN打印工具（用户数据必须保留）；仅让 Inno 按安装清单卸载程序文件。

[Code]
procedure StopProcesses();
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM Hn.Desktop.exe /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM "HN打印工具.exe" /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopProcesses();
  Result := '';
end;
