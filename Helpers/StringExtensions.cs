namespace BiliDesk.Helpers;

/// <summary>字符串工具扩展。</summary>
///
/// ★ 2026-12-06: 原先是定义在 <c>Services/Api/ApiClient.Download.cs</c> 末尾的一个
///   <c>public static class</c> —— 一个 ApiClient 的 partial 文件里寄生着与番剧接口
///   毫无关系的通用字符串扩展，查 StripHtml 的定义会跳进一个 760 行的接口文件。
///   移到 Helpers 后所有 ApiClient.* 分部本来就有 <c>using BiliDesk.Helpers</c>，调用点零改动。
public static class StringExtensions
{
    /// <summary>去除搜索标题里的高亮标签（B 站把命中关键词包成 &lt;em class="keyword"&gt;）。</summary>
    public static string StripHtml(this string s)
        => string.IsNullOrEmpty(s)
            ? s
            : s.Replace("<em class=\"keyword\">", "").Replace("</em>", "");
}
