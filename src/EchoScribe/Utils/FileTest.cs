using System.Diagnostics;
using System.IO;
using System.Text;
using EchoScribe.Models;
using EchoScribe.Services;

namespace EchoScribe.Utils;

/// <summary>
/// --file-test：用 OneDrive/Music 里的真实 FLAC 歌曲验证核心识别算法。
/// 完整走 解码 → 16 kHz mono → VAD（含音乐段判别/软切）→ Whisper ASR
/// （no_speech + 逐段概率过滤）→ 标点整理 → 幻觉文本过滤，
/// 逐段输出耗时、实时率 RTF、模型置信度与过滤前后文本。
/// </summary>
public static class FileTest
{
    private sealed record Case(string Label, string Pattern, string Kind, string Lang, double[] Starts);

    private sealed class Row
    {
        public string Song = "", Kind = "", Raw = "", Formatted = "", Final = "", Diag = "";
        public double ClipStart, Offset, Duration, QuietRatio, RmsCv, MeanZcr, Rtf;
        public bool Skipped, Hallucination;
        public long Ms;
        public int DroppedSegments;
    }

    private const double ClipSeconds = 14.0;
    private static readonly string MusicDir = @"C:\Users\Jasson Han\OneDrive\Music";

    private static string Trim(string? s, int max)
    {
        s ??= "";
        s = s.Replace('\r', ' ').Replace('\n', ' ');
        return s.Length <= max ? s : s[..max] + "…";
    }

    private static bool HasHallucinationMark(string s) =>
        s.Contains("字幕君", StringComparison.OrdinalIgnoreCase) ||
        s.Contains("字幕里的词") || s.Contains("字幕由") || s.Contains("字幕组") ||
        s.Contains("词：") || s.Contains("曲：") ||
        s.Contains("HELLO HELLO", StringComparison.OrdinalIgnoreCase) ||
        s.Contains("请使用汉字并加上") || s.Contains("以下是简体中文普通话的转写") ||
        s.Contains("(音乐)") || s.Contains("（音乐）") ||
        s.Contains("(听不懂)") || s.Contains("（听不懂）");

    public static string Run()
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== EchoScribe Real-Audio File Test (1.2.1) ===");
        sb.AppendLine($"Time       : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Music dir  : {MusicDir}");
        sb.AppendLine($"Clip       : {ClipSeconds:0.0} s x 10, decoded to 16 kHz mono via Media Foundation");
        var settings = new AppSettings();
        sb.AppendLine($"VAD        : threshold={settings.VadThreshold}, silence={settings.SilenceMs} ms, " +
                      $"max={settings.MaxSegmentSeconds} s, filterMusic={settings.FilterMusicSegments}");
        sb.AppendLine($"ASR        : {ModelManager.BundledModel}, lang=zh（中文/器乐） + en（英文歌）, " +
                      "no_speech=0.50 / entropy=2.40 / logprob=-1.0 / probabilities=on");
        sb.AppendLine();

        if (!Directory.Exists(MusicDir))
            return sb.AppendLine("FATAL: 音乐目录不存在").ToString();

        string modelPath = ModelManager.Resolve(ModelManager.BundledModel);
        if (!File.Exists(modelPath))
            return sb.AppendLine($"FATAL: 模型不存在 {modelPath}").ToString();

        var cases = new[]
        {
            new Case("人世间·雷佳", "人世间 - 雷佳.flac", "voice", "zh", new[] { 60.0, 120.0 }),
            new Case("璀璨冒险人·周深", "璀璨冒险人 - 周深.flac", "voice", "zh", new[] { 55.0, 115.0 }),
            new Case("春节序曲·纯器乐", "春节序曲 - 中国国家交响乐团.flac", "music", "zh", new[] { 45.0, 100.0 }),
            new Case("DAMIDAMI·复杂音轨", "*DAMIDAMI*.flac", "complex", "zh", new[] { 40.0, 95.0 }),
            new Case("Aal Izz Well·英文人声", "*Aal Izz Well*.flac", "voice", "en", new[] { 50.0, 110.0 })
        };

        int failures = 0;
        void Check(string name, bool ok, string detail)
        {
            if (!ok) failures++;
            sb.AppendLine($"  {(ok ? "PASS" : "FAIL"),-4} {name,-34} {detail}");
        }

        // 把用户 1.1.1 截图里实际出现的两段异常输出做成永久回归断言
        sb.AppendLine("[用户反馈原文回放 / 1.1.1 截图]");
        string[] reported =
        {
            "(字幕里的词：小小小詞：陳宇曲：陳宇宇。",
            "(字幕君: HELLO HELLO)(字幕君: HELLO HELLO)。",
            "请使用汉字并加上逗号、句号、问号等中文标点符号。",
            "(听不懂)"
        };
        foreach (string raw in reported)
        {
            string formatted = TextFormatter.Format(raw, "zh", true);
            bool filtered = TextFormatter.IsHallucination(formatted);
            if (!filtered) failures++;
            sb.AppendLine($"  {(filtered ? "FILTERED" : "KEPT"),-8} raw=\"{raw}\"  formatted=\"{formatted}\"");
        }
        sb.AppendLine();

        // 歌曲模式 A/B：
        //   ECHOSCRIBE_FILETEST_SEP=uvr      → UVR MDX-Net 分离
        //   ECHOSCRIBE_FILETEST_SEP=spleeter → Spleeter 2-stem 分离
        //   ECHOSCRIBE_FILETEST_SONG=1       → 等价于 auto（有 UVR 用 UVR），兼容旧脚本
        string sepKind = (Environment.GetEnvironmentVariable("ECHOSCRIBE_FILETEST_SEP") ?? "").Trim().ToLowerInvariant();
        if (sepKind.Length == 0 && Environment.GetEnvironmentVariable("ECHOSCRIBE_FILETEST_SONG") == "1")
            sepKind = "auto";
        bool songMode = sepKind.Length > 0;
        VocalSeparator? separator = null;
        if (songMode)
        {
            try
            {
                separator = new VocalSeparator();
                separator.Load(sepKind);
            }
            catch (Exception ex)
            {
                sb.AppendLine("WARN 歌曲模式不可用：" + ex.Message);
                songMode = false;
            }
        }
        sb.AppendLine($"模式：{(songMode ? $"歌曲模式 · {separator!.BackendName}（人声分离 + 放宽重复判定）" : "原始音频（默认）")}");
        sb.AppendLine();

        var rows = new List<Row>();
        var clipFingerprints = new List<string>();
        int clipCount = 0;
        var engine = new WhisperAsrEngine { CollectDiagnostics = true };
        engine.Load(modelPath, "zh");
        // 英文歌曲单独用英文解码器，避免用中文模型硬套英文歌词得出误导性结论
        var enEngine = new WhisperAsrEngine { CollectDiagnostics = true };
        enEngine.Load(modelPath, "en");

        foreach (var c in cases)
        {
            var asr = c.Lang == "en" ? enEngine : engine;
            string? path = AudioFileUtil.Find(MusicDir, c.Pattern);
            if (path == null) { sb.AppendLine($"SKIP 找不到文件: {c.Pattern}"); continue; }
            var probe = AudioFileUtil.Probe(path);
            sb.AppendLine($"[SONG] {c.Label}  kind={c.Kind}  file={Path.GetFileName(path)}");
            sb.AppendLine($"       format={probe.Format}  duration={probe.Duration}");

            foreach (double start in c.Starts)
            {
                clipCount++;
                float[] pcm = AudioFileUtil.LoadSegment(path, start, ClipSeconds);
                string fp = AudioFileUtil.Fingerprint(pcm);
                clipFingerprints.Add(fp);
                sb.AppendLine($"  clip @{start:0}s  samples={pcm.Length}  rms={AudioFileUtil.Rms(pcm):0.0000}  fp={fp}");
                if (pcm.Length < 16000) { sb.AppendLine("    !! 片段过短，跳过"); continue; }

                var vad = new VadSegmenter();
                var segs = new List<VadSegment>();
                vad.SegmentReady += s => segs.Add(s);
                vad.Configure(settings.VadThreshold, settings.SilenceMs,
                              settings.MaxSegmentSeconds, settings.FilterMusicSegments);
                for (int i = 0; i + 320 <= pcm.Length; i += 320)
                    vad.Push(pcm.AsSpan(i, 320).ToArray());
                vad.Flush();
                sb.AppendLine($"    VAD: {segs.Count} 段, 判定为音乐/噪声 {vad.SkippedMusicSegments} 段");

                foreach (var seg in segs)
                {
                    var row = new Row
                    {
                        Song = c.Label, Kind = c.Kind, ClipStart = start,
                        Offset = start + seg.Offset.TotalSeconds,
                        Duration = seg.Duration.TotalSeconds,
                        Skipped = !seg.LikelySpeech
                    };
                    if (seg.Stats != null)
                    {
                        row.QuietRatio = seg.Stats.QuietRatio;
                        row.RmsCv = seg.Stats.RmsCv;
                        row.MeanZcr = seg.Stats.MeanZcr;
                    }

                    if (!seg.LikelySpeech)
                    {
                        rows.Add(row);
                        sb.AppendLine($"    SKIP 音乐/噪声 @{row.Offset:0.0}s dur={row.Duration:0.00}s " +
                                      $"quiet={row.QuietRatio:0.000} cv={row.RmsCv:0.000} zcr={row.MeanZcr:0.000}");
                        continue;
                    }

                    var sw = Stopwatch.StartNew();
                    string raw;
                    float[] asrInput = separator?.Separate(seg.Samples) ?? seg.Samples;
                    try { raw = asr.TranscribeAsync(asrInput, CancellationToken.None).GetAwaiter().GetResult(); }
                    catch (Exception ex) { raw = ""; sb.AppendLine($"    ASR ERROR: {ex.Message}"); }
                    sw.Stop();

                    row.Ms = sw.ElapsedMilliseconds;
                    row.Rtf = row.Duration > 0 ? sw.Elapsed.TotalSeconds / row.Duration : 0;
                    row.Raw = raw;
                    row.Formatted = TextFormatter.Format(raw, c.Lang, settings.RestorePunctuation);
                    row.Hallucination = TextFormatter.IsHallucination(row.Formatted, songMode);
                    row.Final = row.Hallucination ? "" : row.Formatted;
                    row.DroppedSegments = asr.LastSegments.Count(d => !d.Kept);
                    row.Diag = string.Join(" | ", asr.LastSegments.Select(d =>
                        $"\"{Trim(d.Text, 24)}\" ns={d.NoSpeech:0.00} p={d.Probability:0.00} " +
                        $"min={d.MinProbability:0.00} keep={d.Kept}"));
                    rows.Add(row);

                    sb.AppendLine($"    ASR  @{row.Offset:0.0}s dur={row.Duration:0.00}s {row.Ms} ms " +
                                  $"RTF={row.Rtf:0.00} lang={c.Lang} quiet={row.QuietRatio:0.000} " +
                                  $"cv={row.RmsCv:0.000} zcr={row.MeanZcr:0.000} " +
                                  $"modelDropped={row.DroppedSegments} " +
                                  $"{(row.Hallucination ? "TEXT-FILTERED" : "kept")}");
                    sb.AppendLine($"         raw   : \"{Trim(row.Raw, 110)}\"");
                    sb.AppendLine($"         final : \"{Trim(row.Final, 110)}\"");
                    if (row.Diag.Length > 0) sb.AppendLine($"         seg   : {Trim(row.Diag, 300)}");
                }
            }
            sb.AppendLine();
        }

        var sent = rows.Where(r => !r.Skipped).ToList();
        var outputs = sent.Where(r => r.Final.Length > 0).ToList();
        int hallucinationOutputs = outputs.Count(r => HasHallucinationMark(r.Final));
        int textFiltered = sent.Count(r => r.Hallucination);
        int skipped = rows.Count(r => r.Skipped);
        int voiceOutputs = outputs.Count(r => r.Kind == "voice");
        int musicHallucinations = outputs.Count(r => r.Kind == "music" && HasHallucinationMark(r.Final));
        int promptLeaks = outputs.Count(r => r.Final.Contains("请使用汉字并加上") ||
                                             r.Final.Contains("以下是简体中文普通话的转写"));
        int bracketLeaks = outputs.Count(r => r.Final.Contains("(听不懂)") ||
                                              r.Final.Contains("（听不懂）"));
        double avgRtf = sent.Count > 0 ? sent.Average(r => r.Rtf) : 0;
        long maxMs = sent.Count > 0 ? sent.Max(r => r.Ms) : 0;
        double maxDur = rows.Count > 0 ? rows.Max(r => r.Duration) : 0;
        int droppedByModel = sent.Sum(r => r.DroppedSegments);

        sb.AppendLine("=== 汇总 ===");
        sb.AppendLine($"  音频片段          : {clipCount}");
        sb.AppendLine($"  VAD 段 / 音乐跳过 : {rows.Count} / {skipped}");
        sb.AppendLine($"  送 ASR / 最终出字 : {sent.Count} / {outputs.Count}");
        sb.AppendLine($"  模型层丢弃片段    : {droppedByModel}");
        sb.AppendLine($"  文本层过滤幻觉    : {textFiltered}");
        sb.AppendLine($"  中文人声出字段    : {voiceOutputs}");
        sb.AppendLine($"  平均 RTF / 最慢段 : {avgRtf:0.00} / {maxMs} ms");
        sb.AppendLine($"  最长 VAD 段       : {maxDur:0.00} s");
        sb.AppendLine();
        sb.AppendLine("  取证说明：Whisper.net 1.9.1 虽开放 WithProbabilities，");
        sb.AppendLine("  但实测 SegmentData.NoSpeechProbability 恒为 0.00（未回填），");
        sb.AppendLine("  因此逐段 no_speech 过滤在本版本不生效；音乐幻觉由 VAD 音乐段判别 +");
        sb.AppendLine("  文本层幻觉过滤（字幕标签 / 词曲元数据 / 机械重复 / 提示词复述）负责清除。");
        sb.AppendLine();

        sb.AppendLine("=== 断言 ===");
        Check("真实歌曲全部解码", clipCount >= 8, $"clips = {clipCount}");
        int uniqueClips = clipFingerprints.Distinct().Count();
        Check("不同取点确实是不同音频（seek 生效）", uniqueClips >= 8,
              $"unique fingerprints = {uniqueClips}/{clipFingerprints.Count}");
        Check("VAD 产生分段", rows.Count > 0, $"segments = {rows.Count}");
        Check("最终输出零幻觉文本", hallucinationOutputs == 0,
              $"hallucination outputs = {hallucinationOutputs}");
        Check("纯器乐段无幻觉文字", musicHallucinations == 0,
              $"music hallucination = {musicHallucinations}");
        Check("中文标点提示词未泄漏到字幕", promptLeaks == 0,
              $"prompt leaks = {promptLeaks}");
        Check("括号短标注已清除", bracketLeaks == 0,
              $"bracket leaks = {bracketLeaks}");
        Check("中文人声仍能出字（未误杀）", voiceOutputs >= 2,
              $"voice outputs = {voiceOutputs}");
        Check("平均 RTF < 1.0（快于实时）", avgRtf < 1.0, $"avg RTF = {avgRtf:0.00}");
        Check("单段耗时 < 9000 ms", maxMs < 9000, $"max = {maxMs} ms");
        Check("单段音频 ≤ 12.6 s", maxDur <= 12.6, $"max duration = {maxDur:0.00} s");
        sb.AppendLine();
        sb.AppendLine(failures == 0 ? "FILE TEST PASS" : $"FILE TEST FAIL ({failures})");

        // 三档 A/B 的汇总指标：能用的歌词段数与被字符数（去掉幻觉后）
        int usable = rows.Count(r => !r.Hallucination && !r.Skipped && r.Final.Length > 0);
        int chars = rows.Where(r => !r.Hallucination && !r.Skipped).Sum(r => r.Final.Length);
        sb.AppendLine();
        sb.AppendLine($"=== 汇总：{rows.Count} 段音频，可用歌词 {usable} 段 / {chars} 字，" +
                      $"判为幻觉 {rows.Count(r => r.Hallucination)} 段 ===");

        engine.Dispose();
        separator?.Dispose();
        enEngine.Dispose();
        return sb.ToString();
    }
}
