; TYChat 安装器（Inno Setup 7）
;
; 免管理员：装到 %LOCALAPPDATA%\Programs\TYChat
; 卸载保留 %APPDATA%\TYChat（聊天记录与配置）

#define MyAppName "TYChat"
#define MyAppVersion "0.1.0"
#define MyAppPublisher "TYChat"
#define MyAppExeName "tychat.exe"

[Setup]
AppId={{8F3C1D2A-4B5E-4C7D-9A10-2E3F4B5C6D7E}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\TYChat
DefaultGroupName=TYChat
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=..\dist
OutputBaseFilename=TYChat-Setup-{#MyAppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
ArchitecturesInstallIn64BitMode=x64compatible

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务:"; Flags: checkedonce

[Files]
Source: "..\dist\TYChat\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion

[Icons]
Name: "{group}\TYChat"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{group}\启动服务端"; Filename: "{app}\TYChat-backend.exe"; WorkingDir: "{app}"
Name: "{group}\卸载 TYChat"; Filename: "{uninstallexe}"
Name: "{autodesktop}\TYChat"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "立即启动 TYChat"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: filesandordirs; Name: "{app}"
