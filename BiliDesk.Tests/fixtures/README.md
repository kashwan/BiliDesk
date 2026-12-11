# 测试夹具

`*.m4s` 是 ffmpeg 生成的**真实分片 MP4**, 用来测 `DashRemuxer.TryMerge`
(它是仓库里唯一产出二进制文件的路径, 纯靠手搓字节无法验证样本表翻译)。

刻意做成两份**不同的 tfhd 基准形状**, 因为在 ISO/IEC 14496-12 里这两者含义不同,
算错偏移会静默产出坏 mp4:

| 文件 | tfhd flags | 形状 |
| --- | --- | --- |
| `v-moof.m4s` | `0x020038` | default-base-is-moof（B 站片源就是这一种） |
| `v-base.m4s`  | `0x000039` | 显式写 `base_data_offset`（部分 muxer 的形状） |
| `a.m4s`       | `0x020038` | AAC 音轨 |

生成命令（ffmpeg 7.x，共 21KB）:

```bash
ffmpeg -f lavfi -i testsrc=size=160x120:rate=10:duration=1 -c:v libx264 -g 10 \
       -pix_fmt yuv420p -f mp4 -movflags frag_keyframe+empty_moov+default_base_moof v-moof.m4s
ffmpeg -f lavfi -i testsrc=size=160x120:rate=10:duration=1 -c:v libx264 -g 10 \
       -pix_fmt yuv420p -f mp4 -movflags frag_keyframe+empty_moov            v-base.m4s
ffmpeg -f lavfi -i sine=frequency=440:duration=1 -c:a aac -ar 44100 -ac 1 \
       -f mp4 -movflags frag_keyframe+empty_moov+default_base_moof            a.m4s
```

不要求 ffmpeg 版本可复现字节：用例断言的是**结构与样本数**（视频 10 / 音频 45），
不是固定哈希。换了夹具就要同步改 `DashRemuxerMergeTests` 里的这两个常数。
