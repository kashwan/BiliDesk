using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BiliDesk.Models;

namespace BiliDesk.Services;

public partial class ApiClient
{
    /// <summary>一条 DASH 音轨候选(普通 AAC / 杜比 / Hi-Res 无损)。</summary>
    internal sealed class AudioCandidate
    {
        public int Id { get; init; }
        public long Bandwidth { get; init; }
        public string Codecs { get; init; } = "";
        public bool FromFlac { get; init; }
        public bool FromDolby { get; init; }
        public JsonElement Json { get; init; }
        public List<string> Urls { get; init; } = new();
    }

    /// <summary>
    /// playurl 的纯选择逻辑: DASH 视频流、音轨、清晰度菜单。
    /// 不碰网络、不碰 UI; 网络请求与 CDN 选择仍留在 GetPlayUrlAsync。
    /// </summary>
    internal static class PlayUrlSelection
    {
        internal static (JsonElement best, int bestId, List<(int qn, string label)> qualities)
            SelectDashVideo(JsonElement videos, int requestedQn)
        {
            var qualities = new List<(int qn, string label)>();
            var seen = new HashSet<int>();
            foreach (var v in videos.EnumerateArray())
            {
                var id = GetInt(v, "id");
                if (id > 0 && seen.Add(id))
                    qualities.Add((id, QnToLabel(id)));
            }
            qualities.Sort((a, b) => b.qn.CompareTo(a.qn));
            FilterPlayableQualities(qualities);

            JsonElement best = default;
            var bestId = 0;
            var bestRank = -1;
            foreach (var v in videos.EnumerateArray())
            {
                var id = GetInt(v, "id");
                var codec = GetStr(v, "codecs");
                if (id <= 0 || id > requestedQn) continue;
                var rank = CodecRank(codec);
                if (bestId == 0 || id > bestId || (id == bestId && rank > bestRank))
                {
                    best = v;
                    bestId = id;
                    bestRank = rank;
                }
            }

            // 请求的 qn 不可用时取最高档(同档仍按编码优先级挑)。
            // 兜底也要守住"自动不落进杜比视界/HDR/8K"这条规则。
            if (bestId == 0 && videos.GetArrayLength() > 0)
            {
                var foundRegular = false;
                foreach (var v in videos.EnumerateArray())
                {
                    var id = GetInt(v, "id");
                    if (id <= 0 || QualityPreference.IsUnsupportedTier(id)) continue;
                    var rank = CodecRank(GetStr(v, "codecs"));
                    if (!foundRegular || id > bestId || (id == bestId && rank > bestRank))
                    {
                        best = v;
                        bestId = id;
                        bestRank = rank;
                        foundRegular = true;
                    }
                }
                if (!foundRegular)
                {
                    foreach (var v in videos.EnumerateArray())
                    {
                        var id = GetInt(v, "id");
                        var rank = CodecRank(GetStr(v, "codecs"));
                        if (id > bestId || (id == bestId && rank > bestRank))
                        {
                            best = v;
                            bestId = id;
                            bestRank = rank;
                        }
                    }
                }
            }

            return (best, bestId, qualities);
        }

        internal static List<(int qn, string label)> MergeMenu(
            List<(int qn, string label)>? catalog,
            List<(int qn, string label)> fallback,
            int actualQn)
        {
            var menu = catalog is { Count: > 0 }
                ? catalog
                : FilterPlayableQualities(new List<(int qn, string label)>(fallback));
            if (menu.Count == 0 && fallback.Count > 0)
                menu = FilterPlayableQualities(new List<(int qn, string label)>(fallback));

            // durl 实际拿到的档位必须在菜单里(目录偶尔可能漏掉这一档)
            if (actualQn > 0 && !menu.Any(q => q.qn == actualQn))
            {
                menu.Add((actualQn, QnToLabel(actualQn)));
                menu.Sort((a, b) => b.qn.CompareTo(a.qn));
            }
            return menu;
        }

        internal static void CollectAudioCandidates(List<AudioCandidate> into, JsonElement node,
            bool fromFlac, bool fromDolby)
        {
            if (node.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in node.EnumerateArray())
                    CollectAudioCandidates(into, a, fromFlac, fromDolby);
                return;
            }
            if (node.ValueKind != JsonValueKind.Object) return;

            var urls = new List<string>();
            var baseUrl = GetStr(node, "baseUrl");
            if (baseUrl.Length == 0) baseUrl = GetStr(node, "base_url");
            if (baseUrl.Length > 0) urls.Add(baseUrl);

            var backup = node.TryGetProperty("backupUrl", out var bu) ? bu : default;
            if (backup.ValueKind != JsonValueKind.Array && node.TryGetProperty("backup_url", out var bu2))
                backup = bu2;
            if (backup.ValueKind == JsonValueKind.Array)
            {
                foreach (var u in backup.EnumerateArray())
                {
                    var s = u.GetString();
                    if (!string.IsNullOrEmpty(s) && !urls.Contains(s)) urls.Add(s);
                }
            }
            if (urls.Count == 0) return;

            into.Add(new AudioCandidate
            {
                Id = GetInt(node, "id"),
                Bandwidth = GetLong(node, "bandwidth"),
                Codecs = GetStr(node, "codecs"),
                FromFlac = fromFlac,
                FromDolby = fromDolby,
                Json = node,
                Urls = urls,
            });
        }

        internal static AudioCandidate? SelectAudio(IReadOnlyList<AudioCandidate> candidates,
            AudioTier wanted)
        {
            AudioCandidate? best = null;
            var bestRank = int.MinValue;
            foreach (var a in candidates)
            {
                var rank = AudioRank(a, wanted);
                if (rank == int.MinValue) continue;      // 这一档被用户的指定档位排除了
                if (best == null || rank > bestRank ||
                    (rank == bestRank && a.Bandwidth > best.Bandwidth))
                {
                    best = a;
                    bestRank = rank;
                }
            }

            // 指定档位一个都没命中(比如选了无损但这条视频没有无损): 退回到带宽最高的可用档,
            // 绝不让用户落到"没有音轨"这条路上。
            if (best == null)
            {
                foreach (var a in candidates)
                    if (best == null || a.Bandwidth > best.Bandwidth)
                        best = a;
            }
            return best;
        }

        private static int AudioRank(AudioCandidate a)
        {
            if (a.FromFlac) return 400;
            if (a.FromDolby) return 300;
            return a.Id switch
            {
                30280 => 200,   // 192K
                30232 => 180,   // 132K
                30216 => 160,   // 64K
                _ => 100
            };
        }

        private static int AudioRank(AudioCandidate a, AudioTier wanted)
        {
            if (wanted == AudioTier.Auto) return AudioRank(a);
            var wantLevel = AudioPreference.LevelOf((int)wanted);
            var level = AudioPreference.LevelOf(a.Id);
            // flac/dolby 节点里的 id 实测就是 30251/30250, 但兜底按来源再确认一次
            if (a.FromFlac && level < AudioPreference.LevelOf(30251)) level = AudioPreference.LevelOf(30251);
            if (a.FromDolby && level < AudioPreference.LevelOf(30250)) level = AudioPreference.LevelOf(30250);

            if (level == wantLevel) return 1000 + level;
            if (level < wantLevel) return 500 + level;
            return 100 + level;
        }
    }
}
