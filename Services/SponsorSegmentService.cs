using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>
/// 空降片段的只读数据源(B 站社区众筹标注, 协议沿用 SponsorBlock 的 HTTP API)。
///
/// ## 数据从哪来
/// 内置两个节点 —— 主站 <see cref="PrimaryServer"/> 与镜像 <see cref="BackupServer"/>,
/// 都来自社区维护的服务器目录(<c>BilibiliSponsorBlock/server_list</c> 的
/// <c>data/servers.json</c>, 每条的可用性由 CI 打 <c>/api/ready</c> 守着)。
/// 用户也可以在设置里填自定义服务器(<c>SettingsStore.SponsorBlockServerUrl</c>),
/// 自建节点的部署方式见 <c>BilibiliSponsorBlock/server</c> 的 <c>doc/</c>。
///
/// ## 隐私(与 2026-12 那次"删功能"直接相关)
/// 内置节点走**隐私哈希端点** <c>GET /api/skipSegments/{sha256(bvid) 前 4 位}</c>:
/// 服务端只知道一个 4 位十六进制前缀(1/65536 精度), **拿不到 BV 号** ——
/// 这也正是上游 SponsorBlock 在 YouTube 上用的那套设计。响应用的是"整个前缀下所有视频"
/// 的集合, 由客户端按 videoID + cid 自己筛(见 <see cref="SponsorSkipPolicy.Select"/>)。
/// 自定义服务器只保证老协议, 所以那一路退回明文 <c>?videoID=&amp;cid=</c> 查询。
///
/// ★ 全程**只读**: 不投票、不提交、不带任何账号信息(独立 HttpClient, 不共享 Cookie 容器)。
///
/// ## 失败语义(照抄旧实现的三条硬约束)
///   1. 任何失败(超时/网络/5xx/畸形响应)都静默降级成"这个视频没有片段", 不抛异常 ——
///      这是锦上添花的功能, 绝不允许它影响播放;
///   2. 结果缓存只存**成功**(含"确实没有片段"的空结果), 失败不缓存(下次还能再试);
///   3. 3 秒硬超时曾经坑过整个功能(服务端首包就要 2.6 秒, 等于每次都等满还拿不到数据),
///      现在给 8 秒 —— 查询与取流并行、**不挡起播**, 慢不该演变成"永远没有数据"。
/// </summary>
public sealed class SponsorSegmentService
{
    /// <summary>主站(社区目录里的 primary, SG 节点)</summary>
    public const string PrimaryServer = "https://bsb.prts.cc";

    /// <summary>备用节点(社区目录里的第二个 primary, Cloudflare)</summary>
    public const string BackupServer = "https://bsb.mugendaimewtype.com";

    /// <summary>
    /// 查询硬超时。
    /// ★ 必须是 const 而不是 static readonly: <see cref="Instance"/> 的初始化按字段声明顺序执行,
    ///   static readonly 排在后面时构造单例读到的是 default(0) —— 旧代码就踩过
    ///   `HttpClient.Timeout = 0` 抛 ArgumentOutOfRangeException、整个类型初始化失败的坑。
    /// </summary>
    private const int QueryTimeoutMs = 8000;

    /// <summary>设置页「测试连接」的硬超时。比查询短 —— 点按钮的人是在等即时反馈。</summary>
    private const int CheckTimeoutMs = 5000;

    /// <summary>单次响应体上限: 正常一段视频的标注是几 KB, 512KB 只用来挡住跑飞的响应</summary>
    private const int MaxBodyBytes = 512 * 1024;

    /// <summary>缓存条目上限(一条 = 一个视频的一个分P)。够连着看一晚上的量</summary>
    private const int CacheCap = 64;

    private const int CooldownMinSeconds = 10;
    private const int CooldownMaxSeconds = 300;
    private const int CooldownDefaultSeconds = 60;

    public static SponsorSegmentService Instance { get; } = new();

    private readonly HttpClient _http;

    /// <summary>成功结果的缓存(键 = 服务器 + 查询身份), 空结果也缓存</summary>
    private readonly Dictionary<string, IReadOnlyList<SponsorSegment>> _cache = new(StringComparer.Ordinal);

    /// <summary>缓存键的插入顺序, 用于按"最早进来的先淘汰"收缩到 <see cref="CacheCap"/></summary>
    private readonly Queue<string> _order = new();

    /// <summary>同一次查询的并发合并: 同一个分P被两个入口同时要, 只发一个请求</summary>
    private readonly Dictionary<string, Task<IReadOnlyList<SponsorSegment>?>> _inflight = new(StringComparer.Ordinal);

    /// <summary>服务端限流(429)后的全局冷却截止时刻(Environment.TickCount64 轴), 0 = 没在冷却</summary>
    private long _cooldownUntil;

    private readonly object _gate = new();

    private SponsorSegmentService()
    {
        // 独立于 B 站接口的 HttpClient: 不共享 Cookie 容器, 因此不可能把登录态带给第三方。
        // ★ 关掉自动 Cookie: HttpWebRequest 默认不存 Cookie, 这里显式再关一次, 意图写明白。
        _http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            UseCookies = false,
        })
        {
            Timeout = TimeSpan.FromMilliseconds(QueryTimeoutMs),
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "BiliDesk");
    }

    /// <summary>
    /// 取某个分 P 的**原始**片段列表(未按开关/类别过滤, 含所有类别与 actionType)。
    ///
    /// 刻意返回未过滤的: 过滤规则(开关 / 勾了哪些类别)属于**设置**, 与数据无关。
    /// 这样用户改类别时可以用缓存里的原始数据立刻重算, 不必再问一次第三方。
    /// 失败 / 超时 / 取消一律返回空列表, **不抛异常** —— 调用方不该为它写错误分支。
    /// </summary>
    /// <param name="serverUrl">设置里的自定义服务器; 空/非法 = 用内置节点</param>
    public async Task<IReadOnlyList<SponsorSegment>> GetRawAsync(
        string bvid, long cid, string? serverUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(bvid) || cid <= 0) return Array.Empty<SponsorSegment>();

        var custom = TryNormalizeServer(serverUrl);
        var hashMode = custom == null;
        // 哈希端点的响应覆盖"整个前缀 + 所有分P", 所以缓存键只按 bvid;
        // 明文端点按 cid 查询, 缓存键必须带 cid。服务器也要进键 —— 换服务器不能读到旧节点的数据。
        var key = (custom ?? "") + "\n" + (hashMode ? bvid : bvid + "|" + cid.ToString(CultureInfo.InvariantCulture));

        Task<IReadOnlyList<SponsorSegment>?> task;
        var owner = false;
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var cached)) return cached;
            if (_inflight.TryGetValue(key, out var running))
            {
                task = running;      // 复用在跑的那次查询(由它负责清理登记)
            }
            else
            {
                // ★ 在飞查询**不能**绑到第一个调用方的 token: 第二个调用方只会 await 这个 task,
                //   而前者一取消(换片/关窗)它就跟着作废 —— 结果就是"同一部片子第二次要片段
                //   永远拿不到", 空降助手静默失效。共享的那一次用 None(HTTP 自己有 8s 超时),
                //   各自的 token 只用来等自己那一段(见下面的 WaitAsync)。
                task = QueryWithFailoverAsync(bvid, cid, custom, CancellationToken.None);
                _inflight[key] = task;
                owner = true;
            }
        }

        IReadOnlyList<SponsorSegment>? list;
        try
        {
            // 只对自己这一段等: 调方取消时立刻返回, 共享查询继续跑完给别的调用方用。
            list = await task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            list = null;             // 取消(换片/关窗)与网络失败走同一条路
        }

        if (owner)
        {
            lock (_gate) _inflight.Remove(key);
        }

        if (list == null) return Array.Empty<SponsorSegment>();   // 失败不进缓存, 下次还能再试

        lock (_gate)
        {
            if (!_cache.ContainsKey(key))
            {
                _cache[key] = list;
                _order.Enqueue(key);
                while (_order.Count > CacheCap) _cache.Remove(_order.Dequeue());
            }
        }
        return list;
    }

    /// <summary>
    /// 清空结果缓存。
    /// ★ 换数据源时必须调: 缓存里"这个视频没有片段"是**旧节点**的答案,
    ///   新节点很可能有 —— 不清会让用户以为"换了服务器还是没数据"(要等重启才好转)。
    /// </summary>
    public void ClearCache()
    {
        lock (_gate)
        {
            _cache.Clear();
            _order.Clear();
        }
    }

    /// <summary>
    /// 设置页「测试连接」: 只探测节点可达性, 不发 BV 号、不写缓存、不改播放状态。
    ///
    /// ★ 与取片段共用同一个独立 HttpClient(不带 Cookie), 但走的是 <c>/api/status/uptime</c>
    ///   而非哈希端点 —— 这里没有视频可查, 也不该凭空造一个 BV 号发过去。
    /// ★ 留空(用内置节点)时会把主站和镜像都测一遍再合并: 主站挂了但镜像还活着,
    ///   实际播放仍然可用, 只报主站失败会误导用户。
    /// </summary>
    public async Task<SponsorServerCheckResult> CheckServerAsync(
        string? serverUrl, CancellationToken ct = default)
    {
        var raw = serverUrl?.Trim() ?? "";
        if (raw.Length == 0) return await CheckBuiltInAsync(ct).ConfigureAwait(false);
        if (TryNormalizeServer(raw) is not { } custom)
            return new SponsorServerCheckResult(false, "地址无效（必须是 https:// 开头的完整地址）");
        return await CheckNodeAsync(custom, ct).ConfigureAwait(false);
    }

    private async Task<SponsorServerCheckResult> CheckBuiltInAsync(CancellationToken ct)
    {
        var primary = await CheckNodeAsync(PrimaryServer, ct).ConfigureAwait(false);
        if (primary.Reachable || ct.IsCancellationRequested) return primary;

        var backup = await CheckNodeAsync(BackupServer, ct).ConfigureAwait(false);
        return backup.Reachable
            ? new SponsorServerCheckResult(true, $"主站不可用（{primary.Message}），备用节点正常")
            : new SponsorServerCheckResult(false, $"主站：{primary.Message}；备用节点：{backup.Message}");
    }

    private async Task<SponsorServerCheckResult> CheckNodeAsync(string server, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(CheckTimeoutMs);
            using var resp = await _http.GetAsync(BuildStatusUrl(server),
                HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            return CheckResultFromStatus((int)resp.StatusCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // 调用方取消 ≠ 节点不可用, 交回给上层处理
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException)
        {
            // 超时(上面那个 CTS) / DNS / TLS / 连接重置都算"连不上", 不把异常甩给界面。
            return new SponsorServerCheckResult(false, "无法连接");
        }
    }

    /// <summary>HTTP 状态 → 展示文案。纯函数, 单测钉住 2xx 才算正常。</summary>
    internal static SponsorServerCheckResult CheckResultFromStatus(int statusCode)
        => statusCode is >= 200 and < 300
            ? new SponsorServerCheckResult(true, "服务正常")
            : new SponsorServerCheckResult(false, $"HTTP {statusCode}");

    /// <summary>
    /// 自定义服务器地址归一化。空串/非法一律返回 null(= 用内置节点)。
    /// ★ 只接受 https: 明文 http 会把 BV 号裸露在链路上, 与"内置节点走哈希端点"自相矛盾。
    ///   自建节点要能用就得配 HTTPS —— 这与社区目录对节点的要求一致。
    /// </summary>
    internal static string? TryNormalizeServer(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim().TrimEnd('/');
        if (text.Length == 0 || text.Length > 200) return null;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttps) return null;
        if (string.IsNullOrEmpty(uri.Host)) return null;
        // 丢掉 query/fragment: 服务器地址就应该是 origin(+ 可能的部署前缀)
        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    /// <summary>bvid 的隐私哈希前缀: sha256 十六进制前 4 位(与上游协议一致)</summary>
    internal static string HashPrefix(string bvid)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(bvid));
        return Convert.ToHexString(bytes)[..4].ToLowerInvariant();
    }

    /// <summary>片段端点与健康端点共用的 /api 前缀(用户填了 /api 就不重复拼)</summary>
    private static string ApiRoot(string server)
        => server.EndsWith("/api", StringComparison.OrdinalIgnoreCase) ? server : server + "/api";

    /// <summary>拼出片段查询 URL(不含域名时是绝对地址)</summary>
    internal static string BuildUrl(string server, bool hashMode, string bvid, long cid)
    {
        var api = ApiRoot(server);
        return hashMode
            ? api + "/skipSegments/" + HashPrefix(bvid)
            : api + "/skipSegments?videoID=" + Uri.EscapeDataString(bvid) +
              "&cid=" + cid.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>测试连接用的健康检查端点。与片段查询共用同一套 /api 前缀规则。</summary>
    internal static string BuildStatusUrl(string server)
        => ApiRoot(server) + "/status/uptime";

    private async Task<IReadOnlyList<SponsorSegment>?> QueryWithFailoverAsync(
        string bvid, long cid, string? custom, CancellationToken ct)
    {
        if (InCooldown()) return null;

        var primary = custom ?? PrimaryServer;
        var hashMode = custom == null;
        var first = await QueryAsync(primary, hashMode, bvid, cid, ct).ConfigureAwait(false);
        if (first != null || custom != null) return first;

        // 主站失败: 已经进冷却(429)就别再打备用节点, 那是同一个后端
        if (InCooldown() || ct.IsCancellationRequested) return null;
        return await QueryAsync(BackupServer, true, bvid, cid, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 向一个节点发一次查询。
    /// 返回 null = 这次查询**失败**(超时/网络/限流/畸形响应), 与"没有片段"(空列表)区分开。
    /// </summary>
    private async Task<IReadOnlyList<SponsorSegment>?> QueryAsync(
        string server, bool hashMode, string bvid, long cid, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync(
                BuildUrl(server, hashMode, bvid, cid), HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (resp.StatusCode == HttpStatusCode.NotFound) return Array.Empty<SponsorSegment>();
            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                NoteCooldown(resp);
                return null;
            }
            if (!resp.IsSuccessStatusCode) return null;

            if (resp.Content.Headers.ContentLength is > MaxBodyBytes) return null;
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (body.Length > MaxBodyBytes) return null;

            return hashMode ? ParseGrouped(body, bvid) : ParseFlat(body, cid);
        }
        catch
        {
            // 超时 / 取消 / DNS / TLS / 连接被重置 —— 全部按"没有片段"处理
            return null;
        }
    }

    /// <summary>
    /// 解析哈希端点返回的**分组**数组:
    /// <code>
    /// [{"videoID":"BV1bY4y1v7Mb","segments":[{...}]}, {...}]
    /// </code>
    /// ★ 必须按 videoID 过滤: 返回的是"整个 4 位前缀下所有视频"的集合(实测 4 条),
    ///   不过滤就会拿着别人的标注在自己的视频上跳。
    /// 畸形响应返回 null(算失败, 不进缓存) —— 不能把"服务端改格式了"缓存成
    /// "这个视频没有片段", 那会一直错到重启。
    /// </summary>
    internal static IReadOnlyList<SponsorSegment>? ParseGrouped(string json, string bvid)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

            var result = new List<SponsorSegment>();
            foreach (var group in doc.RootElement.EnumerateArray())
            {
                if (group.ValueKind != JsonValueKind.Object) continue;
                if (Str(group, "videoID") != bvid) continue;
                if (!group.TryGetProperty("segments", out var segs) ||
                    segs.ValueKind != JsonValueKind.Array) continue;
                AppendSegments(segs, result);
            }
            return result;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 解析明文端点返回的**裸数组**(老协议):
    /// <code>
    /// [{"cid":"564881041","category":"sponsor","actionType":"skip","segment":[18.9,32.8],...}]
    /// </code>
    /// 服务端已按 cid 过滤过, 但这里仍按 cid 再筛一遍 —— 有的实现会忽略 cid 参数。
    /// </summary>
    internal static IReadOnlyList<SponsorSegment>? ParseFlat(string json, long cid)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

            var result = new List<SponsorSegment>();
            AppendSegments(doc.RootElement, result);
            if (cid <= 0) return result;

            var filtered = new List<SponsorSegment>(result.Count);
            foreach (var s in result)
                if (s.Cid == cid) filtered.Add(s);
            return filtered;
        }
        catch
        {
            return null;
        }
    }

    private static void AppendSegments(JsonElement array, List<SponsorSegment> result)
    {
        foreach (var e in array.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            if (!e.TryGetProperty("segment", out var seg) || seg.ValueKind != JsonValueKind.Array) continue;

            double start = 0, end = 0;
            var i = 0;
            foreach (var part in seg.EnumerateArray())
            {
                if (i == 0) part.TryGetDouble(out start);
                else if (i == 1) part.TryGetDouble(out end);
                i++;
            }
            if (i < 2) continue;
            if (!double.IsFinite(start) || !double.IsFinite(end)) continue;

            // cid 是**字符串**型(不是数字), 和 UUID 一样得自己转
            _ = long.TryParse(Str(e, "cid"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var segCid);

            result.Add(new SponsorSegment
            {
                Cid = segCid,
                Category = Str(e, "category"),
                ActionType = Str(e, "actionType"),
                StartSec = start,
                EndSec = end,
                Uuid = Str(e, "UUID"),
                Votes = Int(e, "votes"),
            });
        }
    }

    private static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) &&
           (v.ValueKind == JsonValueKind.String || v.ValueKind == JsonValueKind.Number)
            ? v.ToString() : "";

    private static int Int(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number &&
           v.TryGetInt32(out var n)
            ? n : 0;

    private bool InCooldown()
    {
        lock (_gate)
        {
            return _cooldownUntil != 0 && Environment.TickCount64 < _cooldownUntil;
        }
    }

    /// <summary>
    /// 记一次限流冷却。按 <c>Retry-After</c>(秒或 HTTP 日期)来, 缺省 60 秒,
    /// 并夹在 [10s, 300s] 内 —— 服务端给个离谱值时不能把功能永久关掉。
    ///
    /// ★ 必须读**结构化字段**(`Delta` / `Date`), 不能过 `ToString()`:
    ///   `RetryConditionHeaderValue.ToString()` 对秒数走的是 `TimeSpan.ToString()`,
    ///   产出 `"00:02:00"` 这种 hh:mm:ss —— `int.TryParse` 必失败, 再被当成日期解析成
    ///   “今天的 00:02”⇒ delta ≤ 0 ⇒ 永远只冷却 10 秒(在限流窗口里反复重试)。
    /// </summary>
    private void NoteCooldown(HttpResponseMessage resp)
    {
        var seconds = RetryAfterSeconds(resp, DateTimeOffset.UtcNow);
        var wait = TimeSpan.FromSeconds(Math.Clamp(seconds, CooldownMinSeconds, CooldownMaxSeconds));
        lock (_gate)
        {
            _cooldownUntil = Environment.TickCount64 + (long)wait.TotalMilliseconds;
        }
    }

    /// <summary>
    /// 从 429 响应里取出该冷却多少秒。
    /// ★ 必须读**结构化字段**(`Delta` / `Date`), 不能过 `ToString()`:
    ///   `RetryConditionHeaderValue.ToString()` 对秒数走的是 `TimeSpan.ToString()`,
    ///   产出 `"00:02:00"` 这种 hh:mm:ss —— `int.TryParse` 必失败, 再被当成日期解析成
    ///   “今天的 00:02”⇒ delta ≤ 0 ⇒ 永远只冷却 10 秒(在限流窗口里反复重试)。
    /// </summary>
    internal static int RetryAfterSeconds(HttpResponseMessage resp, DateTimeOffset now)
    {
        var retryAfter = resp.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta) return (int)Math.Ceiling(delta.TotalSeconds);

        var dateHeader = retryAfter?.Date?.ToString("r", CultureInfo.InvariantCulture);
        return ParseRetryAfterDate(dateHeader, resp.Headers.Date, now);
    }

    /// <summary>解析 Retry-After 的**HTTP 日期**形式; 缺失或解析不出来就按默认值</summary>
    internal static int ParseRetryAfterDate(string? httpDate, DateTimeOffset? serverDate, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(httpDate)) return CooldownDefaultSeconds;
        if (DateTimeOffset.TryParse(httpDate, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var deadline))
        {
            // 用服务端自己的时钟做差, 避免客户端时钟漂移把冷却算出负数/几十年
            var reference = serverDate ?? now;
            var delta = (deadline - reference).TotalSeconds;
            return delta <= 0 ? CooldownMinSeconds : (int)Math.Ceiling(delta);
        }
        return CooldownDefaultSeconds;
    }
}
