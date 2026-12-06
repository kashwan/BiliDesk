# 取 shinchiro 的**最新稳定版** libmpv（x86_64-v3 / AVX2），校验后落地到 libmpv\win-x64\。
#
# 为什么单独一个脚本:
#   CI（build-package.yml）与本地发布（发布.ps1，默认就走）必须走**同一条**取包逻辑。
#   分成两处写，迟早出现"本地发的包和 CI 发的包来自不同构建"或 provenance 对不上。
#
# "稳定版"的判定: GitHub 的 /releases/latest —— 它只返回**非 prerelease、非 draft** 的最新
#   release。shinchiro 每次构建发一个按日期命名的 release（20261204 这种），这里再显式断言
#   一次 prerelease/draft 为假，避免 API 语义变化后静默取到测试构建。
#
# 产物:
#   libmpv\win-x64\libmpv-2.dll
#   libmpv\win-x64\libmpv-provenance.json   ← 发布脚本据此校验 DLL 并生成 Release 附件
#
# 用法:
#   pwsh -File .github/scripts/fetch-libmpv.ps1
#   pwsh -File .github/scripts/fetch-libmpv.ps1 -RepoRoot D:\src\BiliDesk
param([string]$RepoRoot = "")

$ErrorActionPreference = "Stop"
# Windows PowerShell 5.1 的 Invoke-WebRequest 会为每块数据重绘进度条，下载 30MB 的归档
# 能慢十倍以上。这个开关对它没有功能影响，只是关掉绘制。
$ProgressPreference = "SilentlyContinue"

if (-not $RepoRoot) {
    $RepoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
}
if (-not (Test-Path (Join-Path $RepoRoot "BiliDesk.sln"))) {
    throw "RepoRoot 不像仓库根（找不到 BiliDesk.sln）: $RepoRoot"
}

$api = "https://api.github.com/repos/shinchiro/mpv-winbuild-cmake/releases/latest"
# Windows PowerShell 5.1 默认可能仍协商 TLS 1.0/1.1，GitHub 只接受 1.2+。
# （CI 用 pwsh 7 不需要，但本地发布脚本是用 powershell.exe 调过来的。）
try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
} catch { }
$headers = @{
    "User-Agent" = "BiliDesk-libmpv-fetch"
    "Accept"     = "application/vnd.github+json"
}
# CI 里 github.token 够读公共仓库的 release，能把匿名 60 次/小时的配额让开。
if ($env:GH_TOKEN) { $headers["Authorization"] = "Bearer $env:GH_TOKEN" }

$release = Invoke-RestMethod -Uri $api -Headers $headers
if ($release.prerelease -or $release.draft) {
    throw "shinchiro 的 latest release（$($release.tag_name)）被标记为 prerelease/draft，不用于发布"
}

# 同一次 release 里有 i686 / aarch64 / 非 v3 的包，只认 x86_64-v3；再按包名里的日期倒序取最新的
# （API 不保证 assets 顺序）。
$asset = $release.assets |
    Where-Object {
        $_.name -match '^mpv-dev-x86_64-v3-(\d{8})-git-([0-9a-f]+)\.7z$' -and
        $_.digest -match '^sha256:'
    } |
    Sort-Object -Property @{
        Expression = { if ($_.name -match '^mpv-dev-x86_64-v3-(\d{8})-') { [int]$Matches[1] } else { 0 } }
    } -Descending |
    Select-Object -First 1
if (-not $asset) {
    throw "latest release（$($release.tag_name)）里没有带 sha256 digest 的 mpv-dev-x86_64-v3 包"
}

$expectedArchive = $asset.digest.Substring(7).ToLowerInvariant()
$assetCommit = [regex]::Match($asset.name, '-git-([0-9a-f]+)\.7z$').Groups[1].Value
Write-Host "使用 $($asset.name)（release $($release.tag_name)）"

$temp = Join-Path ([System.IO.Path]::GetTempPath()) ("biliDesk-libmpv-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $temp -Force | Out-Null
try {
    $archive = Join-Path $temp "mpv-dev.7z"
    Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $archive
    $actualArchive = (Get-FileHash $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualArchive -ne $expectedArchive) {
        throw "libmpv 归档哈希不匹配: 实际 $actualArchive, release 声明 $expectedArchive"
    }

    $sevenZip = Get-Command 7z -ErrorAction SilentlyContinue
    if (-not $sevenZip) {
        throw "找不到 7z（7-Zip）。安装 7-Zip 后重试；CI 的 windows-latest 自带。"
    }
    $extracted = Join-Path $temp "out"
    & $sevenZip.Source x $archive "-o$extracted" "libmpv-2.dll" -y | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "7z 解压失败（exit $LASTEXITCODE）" }

    $source = Join-Path $extracted "libmpv-2.dll"
    if (-not (Test-Path $source)) { throw "归档里没有 libmpv-2.dll" }

    $destDir = Join-Path $RepoRoot "libmpv\win-x64"
    New-Item -ItemType Directory -Path $destDir -Force | Out-Null
    $dest = Join-Path $destDir "libmpv-2.dll"
    Copy-Item $source $dest -Force

    $dllHash = (Get-FileHash $dest -Algorithm SHA256).Hash.ToLowerInvariant()

    # 包名里的 commit 与 DLL 里内嵌的版本必须对得上 —— 这是"取错文件 / 归档被替换"的唯一硬证据。
    $dllText = [System.Text.Encoding]::ASCII.GetString([System.IO.File]::ReadAllBytes($dest))
    $mpvVer = [regex]::Match($dllText, 'mpv v[0-9.]+-[0-9]+-g[0-9a-f]+').Value
    $ffVer = [regex]::Match($dllText, 'N-[0-9]+-g[0-9a-f]+').Value
    if (-not $mpvVer -or -not $ffVer) {
        throw "无法从 libmpv-2.dll 读取 mpv / FFmpeg 版本，归档内容不是预期的构建"
    }
    $dllCommit = [regex]::Match($mpvVer, '-g([0-9a-f]+)$').Groups[1].Value
    if (-not ($assetCommit.StartsWith($dllCommit) -or $dllCommit.StartsWith($assetCommit))) {
        throw "DLL 内嵌的 mpv commit（$dllCommit）与包名（$assetCommit）对不上"
    }

    $provenance = [ordered]@{
        release_tag     = $release.tag_name
        asset           = $asset.name
        archive_sha256  = $actualArchive
        dll_sha256      = $dllHash
        dll_size        = (Get-Item $dest).Length
        mpv             = $mpvVer
        ffmpeg          = $ffVer
        mpv_commit      = $dllCommit
        fetched_at      = [DateTimeOffset]::UtcNow.ToString("o")
    } | ConvertTo-Json -Depth 3

    $provPath = Join-Path $destDir "libmpv-provenance.json"
    [System.IO.File]::WriteAllText($provPath, $provenance, (New-Object System.Text.UTF8Encoding($false)))

    Write-Host "  mpv    : $mpvVer"
    Write-Host "  FFmpeg : $ffVer"
    Write-Host "  DLL    : $dllHash"
    Write-Host "  记录   : $provPath"
}
finally {
    Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue
}
