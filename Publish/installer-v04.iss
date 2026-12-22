; WinUI 离线安装器。保持旧版 AppId 和默认目录，覆盖更新保留用户配置。
#define MyAppName "BiliTouch"
#ifndef MyAppVersion
#define MyAppVersion "0.5.1"
#endif
#ifndef MyFileVersion
#define MyFileVersion "0.5.1.0"
#endif
#define MyAppPublisher "中三"
#ifndef MyAppExeName
#define MyAppExeName "BiliTouch.exe"
#endif
#ifndef MySourceDir
#define MySourceDir "BiliTouch-v04-files"
#endif
#ifndef MyArch
#define MyArch "x64"
#endif
#if MyArch == "arm64"
#define MyOutputBaseFilename "BiliTouch-" + MyAppVersion + "-setup-arm64"
#define MyArchAllowed "arm64"
#define MyVcRedistFile "vc_redist.arm64.exe"
#define MyVcRegKey "SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\ARM64"
#else
#define MyOutputBaseFilename "BiliTouch-" + MyAppVersion + "-setup"
#define MyArchAllowed "x64"
#define MyVcRedistFile "vc_redist.x64.exe"
#define MyVcRegKey "SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64"
#endif

[Setup]
AppId={{F4A7C086-EF18-4BD6-B709-C75A83B62D91}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
VersionInfoVersion={#MyFileVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
OutputDir=.
OutputBaseFilename={#MyOutputBaseFilename}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
WizardSizePercent=110
ShowLanguageDialog=no
UsePreviousAppDir=yes
DisableDirPage=auto
DisableReadyPage=no
DisableWelcomePage=yes
CloseApplications=yes
RestartApplications=no
AppVerName=BiliTouch {#MyAppVersion} ({#MyArch})
VersionInfoDescription=BiliTouch {#MyAppVersion} 安装程序 ({#MyArch})
SetupLogging=yes
ArchitecturesAllowed={#MyArchAllowed}
ArchitecturesInstallIn64BitMode={#MyArchAllowed}
PrivilegesRequired=admin
MinVersion=10.0.17763
SetupIconFile=..\BiliTouch\Assets\app.ico
UninstallDisplayIcon={app}\Assets\app.ico
ChangesAssociations=yes

[Languages]
Name: "chinesesimplified"; MessagesFile: "ChineseSimplified.isl"

[Messages]
SetupWindowTitle=BiliTouch {#MyAppVersion} · {#MyArch}
SelectDirLabel3=选择 BiliTouch 的安装位置
ReadyLabel1=准备安装 BiliTouch {#MyAppVersion}（{#MyArch}）
ReadyLabel2a=安装包已包含 .NET 10 和播放器。需要时会自动安装 Microsoft Visual C++ 运行库。更新会保留账号和个人设置。
FinishedHeadingLabel=BiliTouch 已安装
FinishedLabel=从开始菜单打开 BiliTouch，或勾选下方选项立即开始。%n在「设置 → 使用入门」中可以调整布局、播放手势和超级岛。

[InstallDelete]
; 从 v0.3.x (WPF + LibVLC) 覆盖升级到 v0.4.0 (WinUI 3 + libmpv) 时彻底清除旧版残留
Type: filesandordirs; Name: "{app}\libvlc"
Type: files; Name: "{app}\LibVLCSharp*.dll"
Type: files; Name: "{app}\Vortice.Direct3D9.dll"
Type: files; Name: "{app}\BiliTouch.WinUI.*"
Type: files; Name: "{app}\BiliTouch.runtimeconfig.json"
Type: files; Name: "{app}\BiliTouch.deps.json"

[Files]
Source: "redist\{#MyVcRedistFile}"; Flags: dontcopy
Source: "{#MySourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\app.ico"; IconIndex: 0
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\app.ico"; IconIndex: 0; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "在桌面创建 BiliTouch 快捷方式"; GroupDescription: "快捷方式"

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "打开 BiliTouch"; WorkingDir: "{app}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
function HasVCRuntime(): Boolean;
var
  Installed, Major, Minor, Bld: Cardinal;
begin
  Result := RegQueryDWordValue(HKLM64, '{#MyVcRegKey}', 'Installed', Installed)
    and (Installed = 1)
    and RegQueryDWordValue(HKLM64, '{#MyVcRegKey}', 'Major', Major)
    and RegQueryDWordValue(HKLM64, '{#MyVcRegKey}', 'Minor', Minor)
    and RegQueryDWordValue(HKLM64, '{#MyVcRegKey}', 'Bld', Bld)
    and ((Major > 14) or ((Major = 14) and ((Minor > 44) or ((Minor = 44) and (Bld >= 35211)))));
end;

// Complete prerequisites before replacing any files in a working installation.
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  Result := '';
  if HasVCRuntime() then Exit;
  WizardForm.PreparingLabel.Caption := '正在安装 Microsoft Visual C++ 运行库…';
  ExtractTemporaryFile('{#MyVcRedistFile}');
  if not Exec(ExpandConstant('{tmp}\{#MyVcRedistFile}'), '/install /quiet /norestart',
              '', SW_HIDE, ewWaitUntilTerminated, Code) then
  begin
    Result := '无法启动 Microsoft Visual C++ 运行库安装程序。' + SysErrorMessage(Code);
    Exit;
  end;
  if (Code = 3010) or (Code = 1641) then NeedsRestart := True
  else if (Code <> 0) and not HasVCRuntime() then
    Result := 'Microsoft Visual C++ 运行库安装失败（代码 ' + IntToStr(Code) +
              '）。请重启 Windows 后重试，原有程序文件尚未替换。';
end;
