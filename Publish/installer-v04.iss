; ============================================================
; BiliTouch 0.4.0 (WinUI 3 + libmpv) 无感升级安装器模板 (Inno Setup 6)
;
; 升级兼容不变量（保障现网 v0.3.x GitHub 自动更新一键直升 v0.4.0）：
;   1. 保留完全一致的 AppId={{F4A7C086-EF18-4BD6-B709-C75A83B62D91}} 与 {autopf}\BiliTouch；
;   2. WindowsAppSDKSelfContained=true 已内置 WinUI 3 运行库，零弹窗、零额外安装；
;   3. [InstallDelete] 自动清理旧版 v0.3.x WPF / LibVLC 残留文件，避免混装冲突；
;   4. 若机器缺失对应架构 VC++ v14 运行库（尤其 ARM64 Surface），在已有 UAC 权限下
;      静默调用内置 vc_redist.x64/arm64.exe /install /quiet /norestart 补齐，绝不中断静默升级。
; ============================================================
#define MyAppName "BiliTouch"
#ifndef MyAppVersion
#define MyAppVersion "0.4.5-fix1"
#endif
#ifndef MyFileVersion
#define MyFileVersion "0.4.5.0"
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
#define MyDotNetRuntimeUrl "https://aka.ms/dotnet/10.0/dotnet-runtime-win-arm64.exe"
#else
#define MyOutputBaseFilename "BiliTouch-" + MyAppVersion + "-setup"
#define MyArchAllowed "x64"
#define MyVcRedistFile "vc_redist.x64.exe"
#define MyVcRegKey "SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64"
#define MyDotNetRuntimeUrl "https://aka.ms/dotnet/10.0/dotnet-runtime-win-x64.exe"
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
ArchitecturesAllowed={#MyArchAllowed}
ArchitecturesInstallIn64BitMode={#MyArchAllowed}
PrivilegesRequired=admin
MinVersion=10.0.17763
SetupIconFile=..\BiliTouch\Assets\app.ico
UninstallDisplayIcon={app}\Assets\app.ico
ChangesAssociations=yes

[Languages]
Name: "chinesesimplified"; MessagesFile: "ChineseSimplified.isl"

[InstallDelete]
; 从 v0.3.x (WPF + LibVLC) 覆盖升级到 v0.4.0 (WinUI 3 + libmpv) 时彻底清除旧版残留
Type: filesandordirs; Name: "{app}\libvlc"
Type: files; Name: "{app}\LibVLCSharp*.dll"
Type: files; Name: "{app}\Vortice.Direct3D9.dll"
Type: files; Name: "{app}\BiliTouch.WinUI.*"
Type: files; Name: "{app}\BiliTouch.runtimeconfig.json"
Type: files; Name: "{app}\BiliTouch.deps.json"

[Files]
Source: "{#MySourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
#if FileExists("redist\" + MyVcRedistFile)
Source: "redist\{#MyVcRedistFile}"; DestDir: "{tmp}"; Flags: deleteafterinstall; Check: NeedsVcRedist
#endif

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\app.ico"; IconIndex: 0
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\app.ico"; IconIndex: 0; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务:"

[Run]
#if FileExists("redist\" + MyVcRedistFile)
Filename: "{tmp}\{#MyVcRedistFile}"; Parameters: "/install /quiet /norestart"; StatusMsg: "正在补齐系统 VC++ 运行组件..."; Flags: waituntilterminated; Check: NeedsVcRedist
#endif
Filename: "{app}\{#MyAppExeName}"; Description: "立即运行 {#MyAppName}"; Flags: nowait postinstall skipifsilent

[Code]
function NeedsVcRedist(): Boolean;
var
  Installed: Cardinal;
  Bld: Cardinal;
begin
  Result := True;
  if RegQueryDWordValue(HKLM, '{#MyVcRegKey}', 'Installed', Installed) and (Installed = 1) then
  begin
    if RegQueryDWordValue(HKLM, '{#MyVcRegKey}', 'Bld', Bld) and (Bld >= 32000) then
      Result := False;
  end;
end;

function HasNetCoreAtLeast10(baseDir: String): Boolean;
var
  Rec: TFindRec;
  Name: String;
  DotPos: Integer;
  Major: Integer;
begin
  Result := False;
  if not DirExists(baseDir) then Exit;
  if FindFirst(baseDir + '\*', Rec) then
  begin
    repeat
      Name := Rec.Name;
      DotPos := Pos('.', Name);
      if DotPos > 1 then
      begin
        Major := StrToIntDef(Copy(Name, 1, DotPos - 1), 0);
        if Major >= 10 then Result := True;
      end;
    until (not FindNext(Rec)) or Result;
    FindClose(Rec);
  end;
end;

function InitializeSetup(): Boolean;
var
  Url: String;
  Code: Integer;
begin
  Result := True;
  if HasNetCoreAtLeast10(ExpandConstant('{pf}\dotnet\shared\Microsoft.NETCore.App')) then Exit;

  // 若是静默更新但本机缺 .NET 10（正常老用户已有 .NET 10 Desktop Runtime），避免无提示卡死
  if WizardSilent then
  begin
    Result := False;
    Exit;
  end;

  Url := '{#MyDotNetRuntimeUrl}';
  if MsgBox('检测到尚未安装对应架构（{#MyArchAllowed}）的 .NET 10 运行时。' + #13#10 +
            '点击「是」将下载 .NET 10 运行时，安装完成后重新运行本安装程序。',
            mbConfirmation, MB_YESNO) = IDYES then
  begin
    ShellExec('open', Url, '', '', SW_SHOW, ewNoWait, Code);
  end;
  Result := False;
end;
