using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// "发版永远用最新稳定版 libmpv"这条约定的契约测试。
///
/// 为什么需要它: 这条约定完全靠脚本之间的约定成立, 编译期看不出任何问题。
/// 而它历史上**已经被破坏过两次**:
///   ① `发布.ps1` 里写死一个 DLL 哈希 —— CI 每次换成新构建后必然对不上,
///      于是要么 CI 红, 要么有人把 CI 里的"重写哈希"那一步当成常态(等于哈希失去意义);
///   ② 取包逻辑写在 `build-package.yml` 里 —— 本地发版走的是另一条路,
///      两边可以发出不同内核的包, 而安装包里的版本说明只跟着 DLL 走, 事后无法分辨。
///
/// 这里钉住三件事:
///   · 取包只有一处(`.github/scripts/fetch-libmpv.ps1`), 且它只认稳定版;
///   · `发布.ps1` 默认调它(不是"记得加参数才调"), 且不含写死的 SHA-256;
///   · CI 的打包工作流调的也是它, 不再内联一套下载逻辑。
///
/// 本测试只读仓库文本, 不联网 —— 网络请求与真实构建由 CI 的 package 工作流覆盖。
/// </summary>
public class LibMpvReleaseTests
{
    private static string RepoRoot { get; } = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "BiliDesk.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("找不到 BiliDesk.sln, 无法定位仓库根");
    }

    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Combine(parts));

    private static string FetchScript => Read(RepoRoot, ".github", "scripts", "fetch-libmpv.ps1");
    private static string ReleaseScript => Read(RepoRoot, "发布.ps1");
    private static string PackageWorkflow =>
        Read(RepoRoot, ".github", "workflows", "build-package.yml");

    [Fact]
    public void 取包脚本存在且只认稳定版()
    {
        var script = FetchScript;
        // /releases/latest 只返回非 prerelease、非 draft；脚本还要显式断言一次，
        // 防止 GitHub 改语义后静默取到测试构建。
        Assert.Contains("releases/latest", script);
        Assert.Matches(@"prerelease[^\n]*\)\s*\{\s*throw", script.Replace("\r\n", "\n"));
        Assert.Contains("draft", script);
        // 只认 x86_64-v3（AVX2），同一 release 里还有 i686 / aarch64 / 非 v3。
        Assert.Contains("mpv-dev-x86_64-v3-", script);
    }

    [Fact]
    public void 取包脚本会校验归档哈希并核对DLL内嵌commit()
    {
        var script = FetchScript;
        // release asset 的 digest → 归档 SHA-256 校验
        Assert.Contains("digest", script);
        Assert.Contains("Get-FileHash", script);
        // DLL 内嵌版本与包名里的 commit 必须一致（"取错文件/归档被替换"的唯一硬证据）
        Assert.Contains("mpv v[0-9.]+-[0-9]+-g[0-9a-f]+", script);
        Assert.Contains("mpv_commit", script);
    }

    [Fact]
    public void 取包脚本写出provenance供发布脚本校验()
    {
        var script = FetchScript;
        Assert.Contains("libmpv-provenance.json", script);
        foreach (var key in new[] { "release_tag", "asset", "archive_sha256", "dll_sha256", "mpv", "ffmpeg" })
        {
            Assert.Contains(key, script);
        }
    }

    [Fact]
    public void 发布脚本默认就取最新版且不含写死的哈希()
    {
        var script = ReleaseScript;

        // 默认路径必须调取包脚本 —— "记得加参数"守不住约定。
        Assert.Contains("fetch-libmpv.ps1", script);
        Assert.Matches(@"if\s*\(\s*-not\s+\$SkipLibMpvFetch\s*\)", script);

        // 不允许再出现"变量 = 64 位十六进制"这种写死的哈希常量
        // （历史上就是它导致 CI 每次换新构建必然对不上）。
        Assert.DoesNotMatch(@"\$\w+\s*=\s*""[0-9A-Fa-f]{64}""", script);

        // 校验依据必须是 provenance。
        Assert.Contains("libmpv-provenance.json", script);
        Assert.Contains("dll_sha256", script);
    }

    [Fact]
    public void 打包工作流复用同一个取包脚本而不是内联下载()
    {
        var workflow = PackageWorkflow.Replace("\r\n", "\n");
        Assert.Contains("fetch-libmpv.ps1", workflow);

        // 内联的下载/改哈希逻辑不允许回来：
        //   · 直接打 GitHub API 取 latest release
        //   · 用正则改写发布脚本里的哈希常量
        Assert.DoesNotContain("api.github.com/repos/shinchiro", workflow);
        Assert.DoesNotMatch(@"\$\w+\s*=\s*""[0-9A-Fa-f]{64}""", workflow);

        // 取过一次之后，发布那一步不能再下第二遍 116MB。
        Assert.Contains("发布.ps1 -SkipLibMpvFetch", workflow);
    }

    [Fact]
    public void 打包工作流用WindowsPowerShell51跑取包脚本()
    {
        // 本地 `发布.ps1` 是用 powershell.exe(5.1) 调取包脚本的。CI 若用 pwsh(7) 跑，
        // 5.1 才有的坑（哈希表里写 if 表达式、TLS 默认协商、进度条重绘）就永远测不到 ——
        // 那正是"本地发版挂掉、CI 全绿"的来源。
        var workflow = PackageWorkflow.Replace("\r\n", "\n");
        var idx = workflow.IndexOf("fetch-libmpv.ps1", StringComparison.Ordinal);
        Assert.True(idx > 0, "工作流里没有调用 fetch-libmpv.ps1");
        var stepStart = workflow.LastIndexOf("- name:", idx, StringComparison.Ordinal);
        var step = workflow.Substring(stepStart, idx - stepStart);
        Assert.Contains("shell: powershell", step);
        Assert.DoesNotContain("shell: pwsh", step);
    }

    [Fact]
    public void 取包脚本兼容WindowsPowerShell51()
    {
        var script = FetchScript;
        // [ordered]@{ key = if(...) {...} } 在 5.1 会语法报错（CI 的 Publish payload
        // 用的是 powershell.exe 而不是 pwsh）。
        Assert.DoesNotMatch(@"=\s*if\s*\([^\n]*\)\s*\{", script);
        // GitHub 只接受 TLS 1.2+，5.1 的默认协商可能仍是 1.0。
        Assert.Contains("Tls12", script);
    }

    [Fact]
    public void 含中文的脚本必须带UTF8BOM()
    {
        // Windows PowerShell 5.1 在没有 BOM 时按 CP1252 解码文件。
        // 中文的 UTF-8 字节里含 0x91~0x94，会被当成 ‘’“” 智能引号 —— 整个脚本解析失败
        // （实机表现: "Missing closing '}' in statement block"，指向一行完全正常的代码）。
        // 这是 2026-12-06 CI 用 powershell 5.1 跑取包脚本时踩到的，之前用 pwsh 7 测不出来。
        foreach (var rel in new[]
                 {
                     new[] { ".github", "scripts", "fetch-libmpv.ps1" },
                     new[] { "发布.ps1" },
                 })
        {
            var path = Path.Combine(RepoRoot, Path.Combine(rel));
            var bytes = File.ReadAllBytes(path);
            var hasNonAscii = bytes.Any(b => b >= 0x80);
            if (!hasNonAscii) continue;

            var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            Assert.True(hasBom, $"{string.Join("/", rel)} 含非 ASCII 字符但没有 UTF-8 BOM，PowerShell 5.1 会解析失败");
        }
    }
}
