#define MyAppName "TrustSP"
; 版本号可由命令行 /DAppVersion=x.y.z 覆盖（CI 发布时传入 tag 版本），默认与 csproj 保持一致
#ifndef AppVersion
#define AppVersion "1.1.0"
#endif
#define MyAppVersion AppVersion
#define MyAppExeName "TrustSP.exe"
#define MyAppIcon "Assets\titlelogo.ico"

[Setup]
AppId={{8F3C1A2E-6B7D-4E5A-9C0F-1D2E3F4A5B6C}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
DefaultDirName={localappdata}\{#MyAppName}
DisableProgramGroupPage=yes
OutputBaseFilename=TrustSP-setup
OutputDir=installer
; 安装包图标
SetupIconFile={#MyAppIcon}
; 卸载程序图标
UninstallIconFile={#MyAppIcon}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName} v{#MyAppVersion} (白银之城自动化工具)
PrivilegesRequired=admin

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加图标:"

[Files]
; 安装包已经直接带上最新更新器，不需要自更新占位文件 TrustSP.update.exe.new，排除掉避免安装包白胖几十 MB
Source: "publish\*"; DestDir: "{app}"; Excludes: "TrustSP.update.exe.new"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autoprograms}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "运行 {#MyAppName}"; Flags: nowait postinstall skipifsilent runascurrentuser

; 卸载时不能删除整个 {app}：UserData / Data / Logs 是用户数据。
; Inno Setup 会自动删除 [Files] 安装的程序文件，这里不再递归清空目录。
