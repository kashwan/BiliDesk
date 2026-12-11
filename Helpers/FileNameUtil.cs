using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace BiliDesk.Helpers;

/// <summary>
/// 面向用户的下载文件名规则。
///
/// 为什么和 CoverLoader 的命名不同: 缓存是"给界面喂图", 按 MD5 存、文件名对用户无意义;
/// 下载是面向用户的, 要可读、要避开重名、要落在用户找得到的地方。
/// 但"图片下载"和"视频下载"面对的是**同一套**规则(sanitize → 截长 → 查重加序号),
/// 所以规则本身只该有一份。
/// </summary>
public static class FileNameUtil
{
    /// <summary>标题过长时的截断长度(留着扩展名, 避免路径超长)</summary>
    internal const int MaxBaseNameLength = 80;

    /// <summary>重名后缀 " (n)" 的上限, 纯防御: 正常不会走到</summary>
    private const int UniqueSuffixLimit = 999;

    /// <summary>
    /// Windows 保留设备名(不区分大小写)。这些名字**不能**用作文件名:
    /// 不拦的话 `CON.mp4` 要么创建失败, 要么写到控制台设备上, 用户只看到"下载失败"。
    /// </summary>
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// 清理成合法文件名: 非法字符换成 '_', 去掉首尾空白与结尾的点/空格, 超长截断,
    /// 避开 Windows 保留设备名。清完变成空串时(标题全是非法字符的极端情况)用
    /// <paramref name="fallback"/> 兜底。
    /// </summary>
    public static string Sanitize(string name, string fallback, int maxLength = MaxBaseNameLength)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
            sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
        var s = sb.ToString().Trim();

        // ★ Windows 会静默去掉结尾的点与空格: "标题..." 与 "标题" 实际落到同一个文件,
        //   "绝不覆盖"的承诺在这类标题上就失效了(而且尾点还会让部分 API 直接失败)。这里先裁掉。
        s = s.TrimEnd('.', ' ');

        if (s.Length > maxLength)
        {
            // ★ 别把 emoji 的代理对切成两半: 半个代理对是非法文件名(Win32 直接拒绝),
            //   表现为"这条视频怎么都存不下来"。
            var cut = maxLength;
            if (cut > 0 && char.IsHighSurrogate(s[cut - 1])) cut--;
            s = s[..cut].TrimEnd('.', ' ');
        }

        // ★ 保留设备名按"第一个点之前的部分"判: Windows 对 `CON.txt` 同样拒绝。
        var dot = s.IndexOf('.');
        var stem = dot >= 0 ? s[..dot] : s;
        if (ReservedNames.Contains(stem)) s = "_" + s;

        return s.Length == 0 ? fallback : s;
    }

    /// <summary>
    /// 生成不重名的完整路径: 已存在就追加 " (1)"、" (2)"… 而不是覆盖用户的旧文件。
    /// <paramref name="baseName"/> 会先过一遍 <see cref="Sanitize"/>。
    /// 调用方负责保证目录存在。
    /// </summary>
    public static string UniquePath(string dir, string baseName, string extension, string fallback)
    {
        var safe = Sanitize(baseName, fallback);
        var candidate = Path.Combine(dir, safe + extension);
        var i = 1;
        while (File.Exists(candidate))
        {
            // ★ 序号用尽(同名文件超过 999 个): 宁可给一个怪名字, 也**不能**返回一个已存在的路径 ——
            //   旧写法在这里 break, 把当轮那个"已存在"的 candidate 返回给调用方, 直接覆盖用户文件。
            if (i > UniqueSuffixLimit)
                return Path.Combine(dir, $"{safe} {Guid.NewGuid():N}{extension}");

            candidate = Path.Combine(dir, $"{safe} ({i}){extension}");
            i++;
        }
        return candidate;
    }
}
