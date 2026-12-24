#define MyAppName "KeyStep 键步"
#define MyAppVersion "1.8.2"
#define MyAppPublisher "@Autumn"
#define MyAppExeName "KeyStep.exe"
#define MyAppId "{{A7C3E9B2-4D6F-4A21-9C8E-7B5D2F6A1E04}"

[Setup]
AppId={#MyAppId}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppCopyright=Copyright (C) 2026 {#MyAppPublisher}
DefaultDirName={autopf}\KeyStep
DefaultGroupName=KeyStep 键步
DisableProgramGroupPage=yes
OutputDir=C:\Users\Administrator\Desktop\榴莲少爷\program
OutputBaseFilename=KeyStep键步安装包-v1.8.2
SetupIconFile=Assets\app.ico
UninstallDisplayIcon={app}\Assets\app.ico
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
CloseApplications=yes
CloseApplicationsFilter=KeyStep.exe
RestartApplications=no
Uninstallable=yes
CreateUninstallRegKey=yes

[Languages]
Name: "chinesesimp"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加选项："
Name: "startup"; Description: "开机自动启动 KeyStep（登录后在托盘后台运行）"; GroupDescription: "附加选项："

[Files]
Source: "publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\KeyStep 键步"; Filename: "{app}\KeyStep.exe"; IconFilename: "{app}\Assets\app.ico"
Name: "{group}\卸载 KeyStep 键步"; Filename: "{uninstallexe}"
Name: "{autodesktop}\KeyStep 键步"; Filename: "{app}\KeyStep.exe"; IconFilename: "{app}\Assets\app.ico"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "KeyStep"; ValueData: """{app}\KeyStep.exe"""; Flags: uninsdeletevalue; Tasks: startup; Check: ShouldWriteAutoStart

[Run]
; 交互式安装：完成页勾选后，以原始普通用户身份启动（避免安装器提权导致主程序长期高权限运行）。
Filename: "{app}\KeyStep.exe"; Description: "立即启动 KeyStep 键步"; Flags: nowait postinstall skipifsilent runasoriginaluser
; 在线静默升级：没有完成页，仅在静默安装时执行，结束后自动以原始用户身份重启 KeyStep。
Filename: "{app}\KeyStep.exe"; Flags: nowait runasoriginaluser skipifnotsilent

[Code]
// 强制结束仍在托盘运行的 KeyStep，避免 exe/dll 被占用而要求重启系统。
procedure KillRunningKeyStep();
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM KeyStep.exe',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(600);
end;

// 覆盖安装：在复制文件前结束旧进程。
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  KillRunningKeyStep();
end;

// 卸载：删除文件前同样结束进程。
function InitializeUninstall(): Boolean;
begin
  KillRunningKeyStep();
  Result := True;
end;

// 用户已在应用内明确关闭开机自启（settings.json 中 AutoStart=false）时，
// 安装包不再借向导任务把 Run 键写回，避免升级后自启“复活”。
function ShouldWriteAutoStart(): Boolean;
var
  SettingsPath, Line: String;
  Lines: TArrayOfString;
  I: Integer;
begin
  Result := True;
  SettingsPath := ExpandConstant('{userappdata}\KeyStep\settings.json');
  if (not FileExists(SettingsPath)) or
     (not LoadStringsFromFile(SettingsPath, Lines)) then
    Exit;

  for I := 0 to GetArrayLength(Lines) - 1 do
  begin
    // 去掉空格后精确匹配该布尔字段，兼容 "AutoStart": false 的缩进格式。
    Line := Lines[I];
    StringChangeEx(Line, ' ', '', True);
    if Pos('"AutoStart":false', Line) > 0 then
    begin
      Result := False;
      Exit;
    end;
  end;
end;
