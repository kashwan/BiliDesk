using System;

namespace BiliDesk.Helpers;

/// <summary>B 站风格的相对时间("刚刚"/"27分钟前"/"2小时前"/"昨天 18:45"/"09-20")。</summary>
internal static class RelativeTime
{
    public static string Format(long unixSeconds)
    {
        if (unixSeconds <= 0) return "";
        try
        {
            var t = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).LocalDateTime;
            var span = DateTime.Now - t;
            if (span.TotalMinutes < 1) return "刚刚";
            if (span.TotalHours < 1) return $"{(int)span.TotalMinutes}分钟前";
            if (span.TotalDays < 1) return $"{(int)span.TotalHours}小时前";
            if (span.TotalDays < 2) return $"昨天 {t:HH:mm}";
            return t.Year == DateTime.Now.Year ? t.ToString("MM-dd") : t.ToString("yyyy-MM-dd");
        }
        catch { return ""; }
    }
}
