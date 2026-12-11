# BiliDesk 发布脚本
#
# 只产出安装器载荷(2026-11-29 定):
#   框架依赖(只含 app + libmpv) —— 配仓库根的 installer.iss 打 Inno 安装包,
#   .NET 桌面运行时(10+)由安装器检测、全无时引导下载 .NET 10(见 installer.iss 的 [Code];
#   程序在 csproj 配了 RollForward=Major, 只有 .NET 10+ 也能跑)。
#   从 2026-11-29 起不再提供便携版 zip。
#
# 产物统一落在仓库根的 Publish\ (纯产物目录, 可整体清空; installer.iss 在仓库根):
#   Publish\BiliDesk-安装器-files\
# (2026-10-03 由 "Pulish" 更正为 "Publish" —— 这是拼写错误, 目录、脚本、.gitignore、.iss 一起改。)
#
# 用法(在仓库根目录):
#   powershell -ExecutionPolicy Bypass -File 发布.ps1 [-Version 1.9.4] [-FixIntegrity] [-SkipLibMpvFetch]
#
# 注意: 这里的默认版本号要跟 App.AppVersion / csproj 的 <Version> / installer.iss 的
# MyAppVersion 一起改 —— 它只用于版本一致性检查, 不参与文件名。
#
# ★★★ libmpv **默认就取 shinchiro 的最新稳定版**(x86_64-v3), 不需要额外开关 ——
#   "发版用最新稳定版"是硬约定, 靠"记得加参数"是守不住的。
#   取包逻辑与 CI 共用 .github/scripts/fetch-libmpv.ps1, 结果记在
#   libmpv\win-x64\libmpv-provenance.json; 本脚本只**读**那份记录校验 DLL 与生成 Release 附件。
#   只有离线/自制构建才用 -SkipLibMpvFetch 跳过(此时没有 provenance, 会告警)。
param(
    [string]$Version = "1.9.5",
    [switch]$FixIntegrity,
    [switch]$SkipLibMpvFetch
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Out = Join-Path $Root "Publish"
$InstallerDir = Join-Path $Out "BiliDesk-安装器-files"

# 独立开关: 只给 Publish\ 下全部文件补一次 Medium 完整性, 然后退出。
# setup.exe 是 ISCC 在发布脚本跑完之后才生成的, 正常流程覆盖不到它。
if ($FixIntegrity) {
    if (-not (Test-Path $Out)) { throw "Publish 目录不存在, 没有可修复的产物" }
    Write-Host "== 补完整性标签(Publish\ 下全部文件) =="
    icacls $Out /setintegritylevel Medium /T /C | Out-Null
    foreach ($f in Get-ChildItem $Out -Filter *.exe) {
        icacls $f.FullName /setintegritylevel Medium | Out-Null
        Write-Host ("  {0}" -f $f.Name)
    }
    Write-Host "完成。"
    return
}

# 版本号单一来源校验: 发布前就把 tag/程序/安装器/脚本四处不一致挡下来。
$appSource = Get-Content (Join-Path $Root "App.xaml.cs") -Raw
if ($appSource -notmatch 'AppVersion\s*=\s*"([^"]+)"') { throw "无法从 App.xaml.cs 读取 AppVersion" }
$appVersion = $Matches[1]
$csprojXml = [xml](Get-Content (Join-Path $Root "BiliDesk.csproj") -Raw)
$csprojVersion = @($csprojXml.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ }) | Select-Object -First 1
$issSource = Get-Content (Join-Path $Root "installer.iss") -Raw
if ($issSource -notmatch '#define\s+MyAppVersion\s+"([^"]+)"') { throw "无法从 installer.iss 读取 MyAppVersion" }
$issVersion = $Matches[1]
if ($Version -ne $appVersion -or $Version -ne $csprojVersion -or $Version -ne $issVersion) {
    throw "版本号不一致: 脚本=$Version, App=$appVersion, csproj=$csprojVersion, 安装器=$issVersion"
}
Write-Host "  版本号校验通过: $Version"

# 取最新稳定版 libmpv(与 CI 同一个脚本)。
# 放在版本校验**之后**: 版本号不一致这种几秒就能发现的问题, 不该先花几十秒下 116MB。
if (-not $SkipLibMpvFetch) {
    Write-Host "== 0/4 获取最新稳定版 libmpv =="
    & (Join-Path $Root ".github\scripts\fetch-libmpv.ps1") -RepoRoot $Root
}

# libmpv 是必需载荷: 缺失直接失败, 避免打出"没有播放内核"的包。
#
# 哈希校验的依据是 fetch-libmpv.ps1 写下的 libmpv\win-x64\libmpv-provenance.json,
# **不是**脚本里写死的常量 —— 写死过一次, 结果是本地校验通过、CI 换成新构建后必然对不上。
# 手工按 README 放的 DLL 没有 provenance 时只告警(仍然要求文件存在), 这样
# "自己编译一份 mpv 塞进去"这条开发路径不被堵死; CI 与默认流程永远有 provenance。
$LibMpvPath = Join-Path $Root "libmpv\win-x64\libmpv-2.dll"
$LibMpvProvPath = Join-Path $Root "libmpv\win-x64\libmpv-provenance.json"
if (-not (Test-Path $LibMpvPath)) {
    throw "缺少 libmpv-2.dll: 直接跑 发布.ps1(默认会取最新稳定版), 或按 docs/libmpv-build.md 手工放置"
}
$libMpvActual = (Get-FileHash $LibMpvPath -Algorithm SHA256).Hash.ToLowerInvariant()
$libMpvProv = $null
if (Test-Path $LibMpvProvPath) {
    $libMpvProv = Get-Content $LibMpvProvPath -Raw | ConvertFrom-Json
    if ($libMpvProv.dll_sha256 -ne $libMpvActual) {
        throw "libmpv-2.dll 与 libmpv-provenance.json 记录的哈希不一致: 实际 $libMpvActual, 记录 $($libMpvProv.dll_sha256); 重新跑 发布.ps1 或 .github/scripts/fetch-libmpv.ps1"
    }
    Write-Host "  libmpv 校验通过: $libMpvActual ($($libMpvProv.asset))"
} else {
    Write-Host "  ⚠ 没有 libmpv-provenance.json, 跳过哈希校验(本地自制构建); Release 附件里的来源信息将不完整" -ForegroundColor Yellow
}

# Publish 是纯产物目录(installer.iss 已移到仓库根), 每次发布前整体清空。

# ============================================================
# ★★★ **产物目录**必须先清空 —— 2026-11-02 的事故就是漏了这一步
#
# dotnet publish -o 不是"干净输出": 它在原有目录上增量复制, 判据是"源文件更新才覆盖"。
# .NET 8 → .NET 10 升级后, 目录里留着 .NET 8 的 WPF 原生库
# (wpfgfx_cor3.dll / PresentationNative_cor3.dll / PenImc_cor3.dll, 文件版本 8.0.x),
# 它们的修改时间恰好比 .NET 10 运行时包里那几份**更晚** ⇒ 复制一直被跳过, 于是一直留在原地。
# 而单文件发布**不打包 WPF 原生库**(它们就是散在 exe 旁边的), 于是 .NET 10 的托管代码去调
# .NET 8 的 PresentationNative_cor3.dll 里根本不存在的导出 LsDisableSpecialCharacterLigature:
#     System.EntryPointNotFoundException: Entry point was not found.
#     at MS.Internal.WindowsBase.NativeMethodsSetLastError.LsDisableSpecialCharacterLigature(...)
#     at System.Windows.Interop.HwndTarget..ctor(...)   ← 首个窗口一显示就炸
# 1.5.1 便携版就是这么发出去的(1.5.0 同样中招)。清目录, 再配合下面第 2 步的版本校验。
# ============================================================
if (Test-Path $Out) { Remove-Item $Out -Recurse -Force }
New-Item -ItemType Directory -Path $Out -Force | Out-Null

Write-Host "== 1/4 安装器载荷(依赖 .NET 10+ 桌面运行时) =="
dotnet publish (Join-Path $Root "BiliDesk.csproj") -c Release -r win-x64 `
    --self-contained false -p:PublishSingleFile=false `
    -o $InstallerDir
if ($LASTEXITCODE -ne 0) { throw "安装器载荷发布失败" }

# 产物必须带上播放内核与许可/第三方说明, 缺一即失败
foreach ($dir in @($InstallerDir)) {
    foreach ($rel in @("libmpv\win-x64\libmpv-2.dll", "THIRD-PARTY-NOTICES.txt", "licenses\GPL-2.0.txt", "LICENSE.txt")) {
        if (-not (Test-Path (Join-Path $dir $rel))) {
            throw "发布产物缺少 $rel : $dir"
        }
    }
}
Write-Host "  载荷校验通过: libmpv + 许可/第三方说明齐全"

# 安装包里的第三方说明必须对应当前 DLL 的实际版本。
# shinchiro 每次构建的版本号会变, 而仓库里的文本是上次的记录 —— 发布前按 DLL 内的字符串回填,
# 这样 CI 使用最新构建时, 安装包里的 mpv / FFmpeg 版本与源码 commit 不会漂移。
$dllText = [System.Text.Encoding]::ASCII.GetString([System.IO.File]::ReadAllBytes($LibMpvPath))
$mpvVer = [regex]::Match($dllText, 'mpv v[0-9.]+-[0-9]+-g[0-9a-f]+').Value
$ffVer = [regex]::Match($dllText, 'N-[0-9]+-g[0-9a-f]+').Value
$mpvCommit = [regex]::Match($mpvVer, '-g([0-9a-f]+)$').Groups[1].Value
if (-not $mpvVer -or -not $ffVer -or -not $mpvCommit) {
    throw "无法从 libmpv-2.dll 读取 mpv / FFmpeg 版本, 不能生成准确的第三方说明"
}
$noticesPath = Join-Path $InstallerDir "THIRD-PARTY-NOTICES.txt"
$notices = [System.IO.File]::ReadAllText($noticesPath)
$notices = [regex]::Replace($notices, 'mpv v[0-9.]+-[0-9]+-g[0-9a-f]+', $mpvVer)
$notices = [regex]::Replace($notices, 'N-[0-9]+-g[0-9a-f]+', $ffVer)
$notices = [regex]::Replace($notices, 'commit [0-9a-f]{7,40}', "commit $mpvCommit")
$notices = [regex]::Replace($notices, '\(shinchiro 构建 [^)]+\)', '(shinchiro Windows 构建)')
[System.IO.File]::WriteAllText($noticesPath, $notices, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "  第三方说明已按实际 DLL 回填: $mpvVer / $ffVer"

# libmpv 来源快照: 随 Release 附件/安装包发布, 供审计与复现。
# 内容直接来自 fetch-libmpv.ps1 的记录(archive 哈希 / release tag / 资产名都是取包时实测的),
# 这里只补上"这次发布用的 DLL 是哪个哈希"——两者必须一致, 上面已经校验过。
$provenancePath = Join-Path $Out "libmpv-provenance.json"
# ★ 先算成变量再放进哈希表: Windows PowerShell 5.1 不接受 `key = if (...) {...}`
#   （CI 用的是 powershell.exe 5.1，不是 pwsh 7）。
$provAsset = "local libmpv-2.dll (no provenance)"
$provRelease = ""
$provArchive = ""
if ($libMpvProv) {
    $provAsset = $libMpvProv.asset
    $provRelease = $libMpvProv.release_tag
    $provArchive = $libMpvProv.archive_sha256
}
$provenance = [ordered]@{
    generated_at = [DateTimeOffset]::UtcNow.ToString("o")
    asset        = $provAsset
    release_tag  = $provRelease
    archive_sha256 = $provArchive
    dll_sha256   = $libMpvActual
    dll_size     = (Get-Item $LibMpvPath).Length
    mpv          = $mpvVer
    ffmpeg       = $ffVer
    mpv_commit   = $mpvCommit
} | ConvertTo-Json -Depth 3
[System.IO.File]::WriteAllText($provenancePath, $provenance, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "  libmpv 来源快照: $provenancePath"

Write-Host "== 2/4 校验 WPF 原生库版本(防旧 .NET 残留混进包) =="
# 只查 WPF 那三个 dll: 它们的文件版本大版本号必须等于 app 目标框架的大版本(net10.0 → 10)。
# D3DCompiler_47_cor3.dll 是 Windows SDK 的、vcruntime140_cor3.dll 是 VC 运行时的,
# 版本号与 .NET 无关, 排除在外。
$tfm = ([xml](Get-Content (Join-Path $Root "BiliDesk.csproj") -Raw)).Project.PropertyGroup |
       ForEach-Object { $_.TargetFramework } | Where-Object { $_ } | Select-Object -First 1
if (-not ($tfm -match '^net(\d+)\..*$')) { throw "无法从 csproj 读出 TargetFramework: $tfm" }
$expectedMajor = [int]$Matches[1]
$wpfNative = @("wpfgfx_cor3.dll", "PresentationNative_cor3.dll", "PenImc_cor3.dll")
foreach ($dll in Get-ChildItem (Join-Path $InstallerDir "*_cor3.dll") | Where-Object { $_.Name -in $wpfNative }) {
    $major = 0
    if ($dll.VersionInfo.FileVersion -match '^\s*(\d+)') { $major = [int]$Matches[1] }
    if ($major -ne $expectedMajor) {
        $msg = "安装器载荷里 $($dll.Name) 是 $($dll.VersionInfo.FileVersion), 与 $tfm 不符 —— " +
               "输出目录混进了旧 .NET 的残留, 这种包发出去会启动即报 EntryPointNotFoundException。"
        throw $msg
    }
    Write-Host ("  {0,-28} {1}" -f $dll.Name, $dll.VersionInfo.FileVersion)
}

# ============================================================
# ★★★ 3/4 把产物从 Low 完整性提回 Medium —— **不做这一步, 发出去的包全是坏的**
#
# 为什么需要: 本机(DSH 沙箱)会给**工作区内**新建的文件打 Low 完整性标签
# (`Mandatory Label\Low Mandatory Level`)。带这个标签的 exe 一旦被跑起来,
# 进程就以**低完整性**运行, 于是:
#   ① 读不了机器级证书存储 ⇒ 原生 HTTP 栈无法校验 B 站证书 ⇒ **视频一帧都放不出**
#      (表现:"视频播放出错, 请检查网络或尝试其他清晰度")。
#   ② Inno 安装包更直接: 它以低完整性运行, 连在 %TEMP% 下建自己的工作目录都被拒
#      ⇒ 报 `Setup was unable to create the directory "...\Temp\is-XXXX.tmp". Error 5: 拒绝访问。`
#
# 少了它, 本地怎么测都是好的, 只有用户拿到包才会炸 —— 2026-10-17 一次性踩掉
# "便携版放不出视频 + 安装包打不开"两件事, 就是这个原因。
#
# ★ 必须对**目录**递归设(-T), 不能只设文件: 目录本身带 Low 时, 之后新写进去的文件
#   (紧接着 ISCC 生成的 setup.exe)会**继承 Low**, 于是又白干了。
# ★ 顺序必须在"编译安装器"**之前**, 否则后一步产出的文件又变成 Low。
# ★ 这条在 CI 或别的机器上跑是无害的空操作(那些文件本来就不是 Low)。
# ============================================================
Write-Host "== 3/4 提回 Medium 完整性(修 Low 标签导致的放不出视频 / 安装包打不开) =="
icacls $Out /setintegritylevel Medium /T /C | Out-Null

# ★★★ 注意: 这一步**管不到**稍后由 ISCC 生成的 setup.exe。
#   ISCC 在 Publish\ 下新建的 exe 没有显式完整性标签(只继承目录的 ACE),
#   而 `icacls <文件>` 查不到标签行时看起来像"没问题", 实际要靠父目录兜底。
#   2026-11-07 连续两次发布都发现 setup.exe 缺标签, 所以这里在脚本末尾**再补一次**
#   (见脚本开头的 -FixIntegrity)。宁可多跑一条无害的命令, 也不要发一个可能打不开的安装包。

Write-Host ""
Write-Host "完成:"
Write-Host "  安装器载荷 : $InstallerDir"
Write-Host "  下一步     : 用 Inno Setup 编译仓库根的 installer.iss"
Write-Host ""
Write-Host "★ 编译完安装器后, 记得再跑一次(ISCC 新建的 setup.exe 不带完整性标签):"
Write-Host "    powershell -ExecutionPolicy Bypass -File 发布.ps1 -FixIntegrity"
Write-Host ""
