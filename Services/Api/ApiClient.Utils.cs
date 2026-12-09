using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>
/// 哔哩哔哩 API 客户端: 带浏览器 UA、Cookie、WBI 签名与风控降级逻辑。
/// ★ 2026-11-07 由单文件拆成 17 个 partial 分片(纯移动、零逻辑改动),
///   分片清单与动机见 ApiClient.Core.cs 头部说明。
/// </summary>
public partial class ApiClient
{
    // ---------------------------------------------------------------- 工具

    /// <summary>
    /// 同一档清晰度下, 各编码的优先级(数字越大越优先)。
    ///
    /// hevc 排最前是有实测依据的: 同一档 qn 下 hevc 的码率约为 avc 的一半
    /// (4K 档 7.03 vs 12.60 Mbps), 而 VLC 的硬解对两者一视同仁 —— 同样的画质少搬一半数据,
    /// 起播与跳转的缓冲自然短。
    /// av01 放最后: 体积更小, 但硬解支持面窄(软解 4K AV1 基本跑不动), 不主动选。
    /// </summary>
    private static int CodecRank(string codec)
    {
        if (codec.StartsWith("hev", StringComparison.OrdinalIgnoreCase) ||
            codec.StartsWith("hvc", StringComparison.OrdinalIgnoreCase)) return 3;   // hev1 / hvc1
        if (codec.StartsWith("avc", StringComparison.OrdinalIgnoreCase)) return 2;   // avc1
        if (codec.StartsWith("av01", StringComparison.OrdinalIgnoreCase)) return 1;  // av01
        return 0;
    }

    /// <summary>
    /// 线路选择已迁到 <see cref="CdnService"/>(2026-10-03)。
    ///
    /// 以前这里是两个静态方法(IsPcdnHost / PickFastestHost): 只按"域名里有没有 mcdn"
    /// 换一下顺序。现在换成 CdnService, 因为它要额外负责:
    ///   · 手动指定 / 跟随服务端两种策略(★ 2026-11-21 起"自动测速"已删除);
    ///   · 认出**伪装域名**的 PCDN(实测 `mv0bz14m.edge.mountaintoys.cn` 带 os=mcdn,
    ///     只看域名会漏 —— 旧规则的漏洞);
    ///   · 候选全被过滤时的回退。
    /// 逻辑集中在一处, 设置页改设置 -> 下次取流生效, 不需要动这里。
    /// </summary>

    private static string GetStr(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) &&
           (v.ValueKind == JsonValueKind.String || v.ValueKind == JsonValueKind.Number)
            ? v.ToString() : "";

    private static int GetInt(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? ToInt32(v) : 0;

    private static long GetLong(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? ToInt64(v) : 0;

    /// <summary>
    /// JsonElement 数字 → int: 先按整型取, 取不到再按 double 截断。
    ///
    /// ★★★ 为什么不直接 GetInt32(): 服务端会把某些"整数字段"下发成**小数**
    ///   (实测评论 like = 12.0), GetInt32() 对浮点会抛
    ///   "One of the identified items was in an invalid format"; 而列表解析外层往往只有
    ///   一个 try —— 一条坏数据就是**整页结果丢失**(2026-10-31 修过一次, 当时只修了评论)。
    ///   现在所有数值字段都走这里。
    /// </summary>
    private static int ToInt32(JsonElement v) =>
        v.TryGetInt32(out var i) ? i : (int)v.GetDouble();

    private static long ToInt64(JsonElement v) =>
        v.TryGetInt64(out var l) ? l : (long)v.GetDouble();

    /// <summary>
    /// 读布尔标志: 同一个字段服务端有 <c>true</c>、数字 <c>1</c>、以及小数 <c>1.0</c> 三种下发形态。
    ///
    /// ★★ 为什么不直接判 <c>ValueKind == True</c>: 全仓曾有四套写法, 只认 True 的那几条链
    ///   (私信历史 / 收藏夹 / 订阅合集 / 转发列表)遇上数字 1 就会**静默停止翻页** ——
    ///   用户看到的是"没有更多了", 没有任何报错。
    /// ★ 小数形式是单独一条: `TryGetInt32` 对 `1.0` 返回 false(实测), 只试整型就会把 `1.0`
    ///   判成 false —— 退化成另一种静默停翻页。
    /// </summary>
    private static bool GetFlag(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return false;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => v.TryGetInt32(out var i)
                ? i != 0
                : v.TryGetDouble(out var d) && d != 0,
            _ => false,
        };
    }

    /// <summary>
    /// 数字**或数字字符串**都能取(动态接口把 mid/rid 当字符串下发: "mid": "1255510247")。
    ///
    /// ★ 为什么必须单独有一个: 动态接口里 `author.mid` 实测是**字符串**,
    ///   走 GetLong 会得 0 —— 表现为"点头像进不了主页""左栏未读角标永远不亮"(都按 mid 匹配)。
    ///   只给确认会用字符串下发的字段用它, 别的字段继续用 GetLong, 免得把"脏字符串当数字"
    ///   这种本该暴露的问题也一并咽下去。
    /// </summary>
    private static long GetLongLoose(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number) return ToInt64(v);
        if (v.ValueKind == JsonValueKind.String &&
            long.TryParse(v.GetString(), out var n)) return n;
        return 0;
    }

    /// <summary>
    /// 这个收藏夹是不是账号的「默认收藏夹」。
    ///
    /// ★ 只按**标题**判断: 默认夹的名字固定是「默认收藏夹」, 且 B 站不允许改名/删除它。
    ///   不用 attr 位掩码是因为文档对 bit0 的语义有两种说法(0=默认 / 1=默认),
    ///   押错一边的后果是"要么默认夹能被删, 要么所有夹都不能删", 两种都不能接受。
    /// ★ 默认夹不允许删除(服务端也会拒绝), 界面据此隐藏/禁用删除入口。
    /// </summary>
    private static bool IsDefaultFavFolder(string title)
        => string.Equals(title, "默认收藏夹", StringComparison.Ordinal);

}
