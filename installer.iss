; ============================================================
; BiliDesk 安装器 (Inno Setup 6)
;
; 前提: 先跑 发布.ps1 生成 "Publish\BiliDesk-安装器-files" (框架依赖版, 不含 .NET)。
; 本脚本把它打包成安装器, 并在安装前检测 .NET 桌面运行时 —— 10 及以上任何大版本
; 都可以(程序在 csproj 里配了 RollForward=Major, 没有运行时 10 时可直接跑在 11+ 上),
; 一个都没有才引导下载 .NET 10 桌面运行时(所以安装器本体能保持 ~30MB,
; 而不是把 55MB 的运行时硬塞进去)。
;
; 用 Inno Setup 打开本文件编译即可。
; ============================================================
#define MyAppName "BiliDesk"
#define MyAppVersion "1.9.5"
#define MyAppPublisher "ABing"
#define MyAppExeName "BiliDesk.exe"
; 指向发布脚本生成的框架依赖目录(相对仓库根)
#define MySourceDir "Publish\BiliDesk-安装器-files"

[Setup]
; AppId 的字面 "{" 必须写成 "{{"(Inno 常量转义), 否则编译报 Unknown constant
AppId={{B3C9A1E4-2E6B-4A11-8B11-9F0D1C2E3A4B}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
VersionInfoVersion={#MyAppVersion}.0
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
OutputDir=Publish
; 文件名用纯 ASCII: GitHub 会把非 ASCII 的资产名截掉(1.2.0 的 zip 在下载页显示成 "BiliDesk-1.2.0-.zip")
OutputBaseFilename=BiliDesk-{#MyAppVersion}-setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
; 写 x64os 而不是已弃用的 x64 —— Inno 6.3+ 对 x64 会打弃用警告并自动替换成 x64os,
; 两者语义完全一致(都要求 OS 为 x64), 直接写 x64os 让编译输出干净。
; 别改成 x64compatible: 那个会允许在 ARM64 上以模拟方式安装, 而本包内含 x64 原生
; libmpv 原生库, 没在 ARM64 上验证过。
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
; 应用是 x64-only
PrivilegesRequired=admin

; ★★★ 运行中的实例必须被识别(安装与卸载都会在动文件之前检查):
;   应用启动时持有同名 Mutex(见 Services/SingleInstance.cs 的 MutexName)。
;   ★ 名字必须与那里**完全一致**(Windows 的 mutex 名比较区分大小写)。
;   ★ 没有这一行的后果(2026-12-09 用户报"不退出程序就卸载、卸不干净"):
;     BiliDesk.exe / libmpv-2.dll 被占用删不掉, 而安装目录里其它文件已经删了 ——
;     留下一个半残目录, 用户看到的就是"卸不干净"。
AppMutex=Local\BiliDesk.SingleInstance.Mutex
; 安装时若检测到程序正在占用要替换的文件, 由 Setup 走 Restart Manager 询问是否关闭;
; 装完不自动重启 —— 托盘常驻的程序被"复活"会让人以为卸载/安装没生效。
CloseApplications=yes
RestartApplications=no
SetupIconFile=Assets\app.ico
UninstallDisplayIcon={app}\{#MyAppExeName}

; 安装向导语言。Inno 默认不带简体中文语言包 —— 想要中文向导的话：
; 从 https://jrsoftware.org/files/istrans/ 下载 ChineseSimplified.isl 放到
; "C:\Program Files (x86)\Inno Setup 6\Languages\" 后，把下面这行解开即可。
; [Languages]
; Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Files]
; 框架依赖发布目录(不含 .NET 运行时、含 libmpv/win-x64)
Source: "{#MySourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务:"

; 安装完成后允许用户勾选立即运行。软件渲染/VEH 都只是缓解与诊断手段,
; 不再假设安装器拉起一定不会碰到 WPF/CoreCLR 崩溃; 保留 postinstall 便捷入口。
[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "立即运行 {#MyAppName}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; ★ 兜底: 程序默认"关窗即收进托盘"(CloseToTray 默认 true)。上面的 AppMutex 只是提示
;   "请关闭程序" —— 用户点了 OK 却没真的退出时, 文件仍被占用, 卸载照样会剩下
;   BiliDesk.exe / libmpv-2.dll。[UninstallRun] 在"删文件之前"执行(见 Inno 文档的卸载顺序),
;   这里直接把进程结束掉。taskkill 找不到进程时返回 128, Inno 只记日志, 不会中止卸载。
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM {#MyAppExeName}"; Flags: runhidden; RunOnceId: "StopRunningApp"

[UninstallDelete]
; ★ Inno 默认只删"自己记录过的"文件 —— 运行期被应用写进 {app} 的任何东西都会留下,
;   卸载后目录还在。这里整体删掉安装目录, 不依赖那份记录。
Type: filesandordirs; Name: "{app}"

[Registry]
; WER 的 LocalDumps 仍保留作兜底: 进程内 VEH 现在把 0x80131506 纳入白名单, 但 CoreCLR
; fail-fast 路径不一定给 VEH 机会。安装器有管理员权限, 在这里登记; DumpType=1 是 minidump,
; DumpCount=10 防止磁盘被占满。
Root: HKLM; Subkey: "SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps\BiliDesk.exe"; ValueType: expandsz; ValueName: "DumpFolder"; ValueData: "%LOCALAPPDATA%\CrashDumps"; Flags: uninsdeletekey
Root: HKLM; Subkey: "SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps\BiliDesk.exe"; ValueType: dword; ValueName: "DumpType"; ValueData: "1"; Flags: uninsdeletekey
Root: HKLM; Subkey: "SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps\BiliDesk.exe"; ValueType: dword; ValueName: "DumpCount"; ValueData: "10"; Flags: uninsdeletekey

[Code]
// ---- 卸载: 可选清除用户数据 / 崩溃转储 / 播放器调试日志 ----
//
// ★ 为什么放在 CurUninstallStepChanged 而不是 InitializeUninstall:
//   InitializeUninstall 在"确认卸载"对话框**之前**触发 —— 用户在那儿点取消的话,
//   数据已经删了。usUninstall 在确认之后、删文件之前; usPostUninstall 在全部删完之后
//   (此时进程已被 [UninstallRun] 结束, 缓存/转储不会被占用)。
var
  RemoveUserData: Boolean;

procedure DeleteOwnCrashDumps();
var
  Rec: TFindRec;
  Dir: String;
begin
  // ★ 只删本程序的转储: %LOCALAPPDATA%\CrashDumps 是 WER 的**共享**目录,
  //   别的程序的 dump 也在里面, 不能整目录删。
  Dir := ExpandConstant('{localappdata}\CrashDumps');
  if FindFirst(Dir + '\BiliDesk-crash-*.dmp', Rec) then
  begin
    try
      repeat
        DeleteFile(Dir + '\' + Rec.Name);
      until not FindNext(Rec);
    finally
      FindClose(Rec);
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    // ★ 默认「否」: 配置/缓存是用户数据, 重装后还能接着用, 不能默认清掉。
    RemoveUserData :=
      MsgBox('是否同时删除本程序的配置、缓存与崩溃转储（%LOCALAPPDATA%\BiliDesk）？' + #13#10 +
             '选择「否」将保留它们，重新安装后可继续使用。',
             mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
  end
  else if (CurUninstallStep = usPostUninstall) and RemoveUserData then
  begin
    DelTree(ExpandConstant('{localappdata}\BiliDesk'), True, True, True);
    DeleteOwnCrashDumps();
    DeleteFile(ExpandConstant('{%TEMP}\player-debug.txt'));
  end;
end;

// ---- 检测 .NET 桌面运行时(Microsoft.WindowsDesktop.App 主版本 >= 10) ----
// 运行时安装在 {pf}\dotnet\shared\Microsoft.WindowsDesktop.App\<主版本>.x.y。
// 10 及以上都算可用: 程序在 csproj 里配了 RollForward=Major, 机器上只有更高大版本
// (如 .NET 11)时程序直接跑在上面。检测语义必须与那个 rollForward 一致 ——
// 用户装了 .NET 11 而没装 10 时程序照样能跑, 没理由拦着。
function HasWindowsDesktopAtLeast10(baseDir: String): Boolean;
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

function IsDesktopRuntimeInstalled(): Boolean;
begin
  Result := HasWindowsDesktopAtLeast10(ExpandConstant('{pf}\dotnet\shared\Microsoft.WindowsDesktop.App'))
         or HasWindowsDesktopAtLeast10(ExpandConstant('{pf32}\dotnet\shared\Microsoft.WindowsDesktop.App'));
end;

function InitializeSetup(): Boolean;
var
  Url: String;
  Code: Integer;
begin
  Result := True;
  if IsDesktopRuntimeInstalled() then Exit;

  // 引导装 .NET 10(当前 LTS): .NET 8 桌面运行时 2026-11 就停止支持了, 别把新用户往 8 上引。
  // aka.ms 常链始终指向该大版本的最新补丁, 不会像"thank-you 页"URL 那样随版本下线失效。
  Url := 'https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe';
  if MsgBox('检测到尚未安装 .NET 桌面运行时（.NET 10 或更高版本），它是本应用运行所必需的。' + #13#10 +
            '点击「是」将下载 .NET 10 桌面运行时（约 55MB），安装完成后重新运行本安装程序。',
            mbConfirmation, MB_YESNO) = IDYES then
  begin
    ShellExec('open', Url, '', '', SW_SHOW, ewNoWait, Code);
  end;
  Result := False;   // 中止安装, 等运行时装好再来
end;
