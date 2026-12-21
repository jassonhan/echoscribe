using System.Diagnostics;
using System.IO;
using System.Text;
using EchoScribe.Models;
using EchoScribe.Services;

namespace EchoScribe.Utils;

/// <summary>
/// --engine-test：用 OneDrive\Music 里的真实 FLAC 做本地引擎 A/B。
/// 目的：客观回答「换模型能不能降低错误率」「人声分离能不能改善带伴奏歌曲」。
/// 不联网、不改配置；结果如实打印，不为凑 PASS 而放宽断言。
/// </summary>
public static class EngineTest
{
    private const string MusicDir = @"C:\Users\Jasson Han\OneDrive\Music";
    private const double ClipSeconds = 8.0;

    public static string Run()
    {
        var sb = new StringBuilder();
        int failures = 0;
        int checks = 0;
        void Check(string name, bool ok, string detail = "")
        {
            checks++;
            if (!ok) failures++;
            sb.AppendLine($"  {(ok ? "PASS" : "FAIL"),-4} {name,-38} {detail}");
        }

        sb.AppendLine("=== EchoScribe 1.3.0 Local Engine A/B (real FLAC) ===");
        sb.AppendLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Music dir: {MusicDir}");
        sb.AppendLine("说明：每段取 8 秒原始音频，不经 VAD，直接对比「原音频 / 人声分离后」×「Whisper / SenseVoice」。");

        if (!Directory.Exists(MusicDir))
        {
            sb.AppendLine("FATAL: 音乐目录不存在");
            return sb.ToString();
        }

        // ---- 模型在位 ----
        sb.AppendLine();
        sb.AppendLine("[1] 模型文件");
        bool svReady = ModelManager.SherpaReady(ModelManager.SenseVoiceDir);
        bool sepReady = ModelManager.SeparatorReady;
        bool whisperReady = ModelManager.IsPresent(ModelManager.BundledModel);
        Check("Whisper small-q5_1 在位", whisperReady, ModelManager.BundledModel);
        Check("SenseVoice model.int8.onnx + tokens.txt 在位", svReady,
              ModelManager.SherpaDirectory(ModelManager.SenseVoiceDir));
        Check("Spleeter vocals/accompaniment 在位", sepReady,
              ModelManager.SherpaDirectory(ModelManager.SpleeterDir));

        // ---- 引擎加载 ----
        sb.AppendLine();
        sb.AppendLine("[2] 引擎加载");
        WhisperAsrEngine? whisper = null;
        SherpaAsrEngine? sense = null;
        VocalSeparator? separator = null;
        double whisperLoadMs = 0, senseLoadMs = 0, sepLoadMs = 0;
        try
        {
            var sw = Stopwatch.StartNew();
            whisper = new WhisperAsrEngine();
            whisper.Load(ModelManager.Resolve(ModelManager.BundledModel), "zh");
            sw.Stop(); whisperLoadMs = sw.Elapsed.TotalMilliseconds;
            Check("Whisper.cpp 加载", true, $"{whisperLoadMs:0} ms");
            sb.AppendLine($"      whisper runtime: {whisper.RuntimeInfo}");
        }
        catch (Exception ex) { Check("Whisper.cpp 加载", false, ex.Message); }

        // 1.3.4：运行中切换「识别语言」必须就地重建解码器（旧实现根本不动解码器）。
        if (whisper != null)
        {
            try
            {
                var sw = Stopwatch.StartNew();
                whisper.SetLanguage("en");
                sw.Stop();
                Check("Whisper 热切换语言 zh → en", whisper.LoadedLanguage == "en",
                      $"{sw.Elapsed.TotalMilliseconds:0} ms · LoadedLanguage = {whisper.LoadedLanguage}");
                whisper.SetLanguage("zh");
                Check("Whisper 热切换回 zh", whisper.LoadedLanguage == "zh",
                      $"LoadedLanguage = {whisper.LoadedLanguage}");
            }
            catch (Exception ex) { Check("Whisper 热切换语言", false, ex.Message); }
        }
        try
        {
            var sw = Stopwatch.StartNew();
            sense = new SherpaAsrEngine("sensevoice");
            sense.Load(ModelManager.SherpaDirectory(ModelManager.SenseVoiceDir), "zh");
            sw.Stop(); senseLoadMs = sw.Elapsed.TotalMilliseconds;
            Check("SenseVoice (sherpa-onnx) 加载", true, $"{senseLoadMs:0} ms");
        }
        catch (Exception ex) { Check("SenseVoice (sherpa-onnx) 加载", false, ex.Message); }
        try
        {
            var sw = Stopwatch.StartNew();
            separator = new VocalSeparator();
            // 必须显式指定 Spleeter：Load() 无参时会优先挑 UVR（1.3.2 起 UVR 优先），
            // 那样「Spleeter vs UVR」就变成 UVR 自比自，数据会一模一样。
            separator.Load("spleeter");
            sw.Stop(); sepLoadMs = sw.Elapsed.TotalMilliseconds;
            Check("Spleeter 人声分离加载", true, $"{sepLoadMs:0} ms · {separator.BackendName}");
        }
        catch (Exception ex) { Check("Spleeter 人声分离加载", false, ex.Message); }

        // ---- 分离器对比：Spleeter vs UVR（同一批真实片段）----
        VocalSeparator? uvrSep = null;
        double uvrLoadMs = 0;
        try
        {
            var sw = Stopwatch.StartNew();
            uvrSep = new VocalSeparator();
            uvrSep.Load("uvr");
            sw.Stop(); uvrLoadMs = sw.Elapsed.TotalMilliseconds;
            bool reallyUvr = uvrSep.Kind == SeparationKind.Uvr;
            Check("UVR 人声分离加载", reallyUvr,
                  $"{uvrLoadMs:0} ms · {uvrSep.BackendName}" +
                  (reallyUvr ? "" : "（模型缺失，回退到 Spleeter）"));
        }
        catch (Exception ex) { Check("UVR 人声分离加载", false, ex.Message); }

        sb.AppendLine();
        sb.AppendLine("[2b] 分离器对比：Spleeter vs UVR（真实片段，各 8 s）");
        sb.AppendLine("     说明：corr = 人声轨与伴奏轨的相关系数。UVR 的伴奏轨是按");
        sb.AppendLine("           「原混音 − 人声」算出来的，两者天然线性相关，所以 corr 只能当参考，");
        sb.AppendLine("           不能当「残留多少」的判据（曾据此写过错误断言，已改）。");
        sb.AppendLine("           真正的判据：① 纯器乐段的人声轨应接近静音；② 真实歌曲上 ASR 能出多少可用歌词。");
        sb.AppendLine($"     {"片段",-18}{"Spl corr",10}{"UVR corr",10}" +
                      $"{"Spl 人声比",12}{"UVR 人声比",12}{"Spl ms/s",10}{"UVR ms/s",10}");
        var sepPairs = new (string Label, string Pattern, string Kind, double Start)[]
        {
            ("人世间·雷佳", "人世间 - 雷佳.flac", "voice", 60),
            ("DAMIDAMI·复杂", "*DAMIDAMI*.flac", "voice", 40),
            ("春节序曲·器乐", "春节序曲 - 中国国家交响乐团.flac", "music", 45)
        };
        var splRatio = new List<(string Kind, double Ratio)>();
        var uvrRatio = new List<(string Kind, double Ratio)>();
        double splMsPerSec = 0, uvrMsPerSec = 0;
        int speedSamples = 0;
        foreach (var (label, pattern, kind, start) in sepPairs)
        {
            string? path = AudioFileUtil.Find(MusicDir, pattern);
            if (path == null) { sb.AppendLine($"     MISS {label}"); continue; }
            float[] pcm;
            try { pcm = AudioFileUtil.LoadSegment(path, start, ClipSeconds); }
            catch { continue; }
            if (pcm.Length < 16000) continue;

            (double corr, double ratio, double msPerSec) Measure(VocalSeparator? sep)
            {
                if (sep == null) return (double.NaN, double.NaN, double.NaN);
                var sw = Stopwatch.StartNew();
                var (v, a) = sep.SeparateBoth(pcm);
                sw.Stop();
                double ms = sw.Elapsed.TotalMilliseconds / (pcm.Length / 16000.0);
                double rmsPcm = AudioFileUtil.Rms(pcm);
                return (Correlation(v, a), rmsPcm > 1e-9 ? AudioFileUtil.Rms(v) / rmsPcm : 0, ms);
            }

            var sp = Measure(separator);
            var uv = Measure(uvrSep);
            if (!double.IsNaN(sp.ratio)) splRatio.Add((kind, sp.ratio));
            if (!double.IsNaN(uv.ratio))
            {
                uvrRatio.Add((kind, uv.ratio));
                splMsPerSec += sp.msPerSec; uvrMsPerSec += uv.msPerSec; speedSamples++;
            }
            sb.AppendLine($"     {label,-18}{sp.corr,10:0.000}{uv.corr,10:0.000}" +
                          $"{sp.ratio,12:0.00}{uv.ratio,12:0.00}{sp.msPerSec,10:0}{uv.msPerSec,10:0}");
        }

        if (uvrRatio.Count > 0 && splRatio.Count > 0)
        {
            var uvrMusic = uvrRatio.Where(x => x.Kind == "music").Select(x => x.Ratio).ToList();
            var splMusic = splRatio.Where(x => x.Kind == "music").Select(x => x.Ratio).ToList();
            var uvrVoice = uvrRatio.Where(x => x.Kind == "voice").Select(x => x.Ratio).ToList();

            Check("纯器乐段 UVR 人声轨接近静音（残留 ≤ 5%）",
                  uvrMusic.Count > 0 && uvrMusic.All(r => r <= 0.05),
                  uvrMusic.Count > 0 ? $"UVR {uvrMusic.Average():0.000}" : "无器乐片段");
            Check("纯器乐段 Spleeter 人声轨也接近静音",
                  splMusic.Count > 0 && splMusic.All(r => r <= 0.05),
                  splMusic.Count > 0 ? $"Spleeter {splMusic.Average():0.000}" : "无器乐片段");
            Check("UVR 人声轨不会把人声整体压没（RMS 比 0.3~1.6）",
                  uvrVoice.Count > 0 && uvrVoice.All(r => r >= 0.3 && r <= 1.6),
                  string.Join(", ", uvrVoice.Select(r => r.ToString("0.00"))));
            if (speedSamples > 0)
            {
                double splAvg = splMsPerSec / speedSamples, uvrAvg = uvrMsPerSec / speedSamples;
                sb.AppendLine($"     速度：Spleeter {splAvg:0} ms/s，UVR {uvrAvg:0} ms/s" +
                              $"（UVR 约为 {uvrAvg / Math.Max(1, splAvg):0.0}×）");
            }
        }
        else
        {
            sb.AppendLine("     SKIP 缺少可用片段，跳过分离器对比");
        }

        // ---- 真实片段 A/B ----
        var cases = new (string Label, string Pattern, string Kind, double Start)[]
        {
            ("人世间·雷佳", "人世间 - 雷佳.flac", "voice", 60),
            ("璀璨冒险人·周深", "璀璨冒险人 - 周深.flac", "voice", 55),
            ("DAMIDAMI·复杂音轨", "*DAMIDAMI*.flac", "complex", 40),
            ("春节序曲·纯器乐", "春节序曲 - 中国国家交响乐团.flac", "music", 45)
        };

        var rows = new List<Row>();
        // 分离效果按 (clip 类型, RMS 比, 相关系数, 峰值, 波形是否改变) 记录。
        // 注意：归一后 RMS 本来就应该与输入相等，所以「是否改变」必须用波形相关性
        // 判断，不能再用 RMS 差值（1.3.0 曾因此把 4 段全判成未改变）。
        var sepStats = new List<(string Kind, double Ratio, double Corr, float Peak, bool Changed)>();
        sb.AppendLine();
        sb.AppendLine("[3] 真实音频 A/B（每段 8 s）");
        foreach (var c in cases)
        {
            string? path = AudioFileUtil.Find(MusicDir, c.Pattern);
            if (path == null) { sb.AppendLine($"  MISS  {c.Label} -> 找不到文件"); continue; }
            float[] pcm;
            try { pcm = AudioFileUtil.LoadSegment(path, c.Start, ClipSeconds); }
            catch (Exception ex) { sb.AppendLine($"  ERR   {c.Label} 解码失败: {ex.Message}"); continue; }
            if (pcm.Length < 16000) { sb.AppendLine($"  MISS  {c.Label} 片段过短"); continue; }

            sb.AppendLine();
            sb.AppendLine($"  --- {c.Label} [{c.Kind}] @{c.Start:0}s  rms={AudioFileUtil.Rms(pcm):0.0000} ---");

            float[] vocals = separator?.Separate(pcm) ?? pcm;
            double rmsBefore = AudioFileUtil.Rms(pcm), rmsAfter = AudioFileUtil.Rms(vocals);
            double ratio = rmsBefore > 1e-9 ? rmsAfter / rmsBefore : 0;
            float peak = 0f;
            foreach (float v in vocals) peak = Math.Max(peak, Math.Abs(v));
            double corr = Correlation(pcm, vocals);
            bool changed = !ReferenceEquals(vocals, pcm) && vocals.Length > 0 && corr < 0.999;
            sepStats.Add((c.Kind, ratio, corr, peak, changed));
            sb.AppendLine($"      人声分离: len {pcm.Length} -> {vocals.Length}, " +
                          $"rms {rmsBefore:0.0000} -> {rmsAfter:0.0000} (x{ratio:0.00}), " +
                          $"peak={peak:0.000}, corr={corr:0.000}, changed={changed}");
            rows.Add(new Row(c.Label, c.Kind, "separator", changed, rmsBefore, rmsAfter));

            foreach (var (engineName, engine) in new (string, ILocalAsrEngine?)[]
                     { ("whisper", whisper), ("sensevoice", sense) })
            {
                if (engine == null) continue;
                foreach (bool separated in new[] { false, true })
                {
                    float[] input = separated ? vocals : pcm;
                    var sw = Stopwatch.StartNew();
                    string raw;
                    try { raw = engine.TranscribeAsync(input, CancellationToken.None).GetAwaiter().GetResult(); }
                    catch (Exception ex) { raw = "ERROR: " + ex.Message; }
                    sw.Stop();
                    string formatted = TextFormatter.Format(raw, "zh", true);
                    bool hallucination = TextFormatter.IsHallucination(formatted);
                    bool usable = formatted.Length > 0 && !hallucination;
                    string tag = engineName + (separated ? "+sep" : "+raw");
                    sb.AppendLine($"      {tag,-18} {sw.ElapsedMilliseconds,6} ms  " +
                                  $"{(hallucination ? "HALLUCINATION" : usable ? "TEXT" : "empty")}  " +
                                  $"\"{Trim(formatted, 60)}\"");
                    rows.Add(new Row(c.Label, c.Kind, tag, usable,
                                     sw.Elapsed.TotalSeconds / ClipSeconds, 0));
                }
            }
        }

        // ---- 断言 ----
        sb.AppendLine();
        sb.AppendLine("=== 汇总 ===");
        int voiceRows = rows.Count(r => r.Kind == "voice");
        int voiceText = rows.Count(r => r.Kind == "voice" && r.Tag.Contains("raw") && r.Ok);
        int musicText = rows.Count(r => r.Kind == "music" && r.Tag.Contains("raw") && r.Ok);
        int sepChanged = rows.Count(r => r.Tag == "separator" && r.Ok);
        double whisperRtf = rows.Count(r => r.Tag == "whisper+raw") > 0
            ? rows.Where(r => r.Tag == "whisper+raw").Average(r => r.A) : 0;
        double senseRtf = rows.Count(r => r.Tag == "sensevoice+raw") > 0
            ? rows.Where(r => r.Tag == "sensevoice+raw").Average(r => r.A) : 0;
        sb.AppendLine($"  中文人声段出字      : {voiceText} / {voiceRows * 2} 引擎×片段");
        sb.AppendLine($"  纯器乐段出字(应为0) : {musicText}");
        sb.AppendLine($"  人声分离确实改变波形: {sepChanged} 段");
        sb.AppendLine($"  平均 RTF            : whisper {whisperRtf:0.000} / sensevoice {senseRtf:0.000}");
        sb.AppendLine();
        sb.AppendLine("=== 断言 ===");

        Check("真实歌曲片段全部解码", rows.Count(r => r.Tag == "separator") >= 3,
              $"clips = {rows.Count(r => r.Tag == "separator")}");
        Check("三个本地引擎组件均可加载",
              whisper != null && sense != null && separator != null);
        var voiced = sepStats.Where(s => s.Kind != "music").ToList();
        var instrumental = sepStats.Where(s => s.Kind == "music").ToList();
        Check("人声分离确实改变了波形", sepChanged >= 3, $"changed = {sepChanged}");
        Check("人声/复杂段响度对齐（RMS 比 0.5~2.0）",
              voiced.Count >= 3 && voiced.All(s => s.Ratio >= 0.5 && s.Ratio <= 2.0),
              "ratios = " + string.Join(", ", voiced.Select(s => s.Ratio.ToString("0.00"))));
        Check("纯器乐段人声轨接近静音（RMS 比 <= 0.2）",
              instrumental.Count >= 1 && instrumental.All(s => s.Ratio <= 0.2),
              "ratios = " + string.Join(", ", instrumental.Select(s => s.Ratio.ToString("0.00"))));
        Check("分离输出不削波（peak < 0.99）",
              sepStats.Count >= 3 && sepStats.All(s => s.Peak < 0.99f),
              "peaks = " + string.Join(", ", sepStats.Select(s => s.Peak.ToString("0.000"))));
        Check("人声段输出不是噪声（corr > 0.3）",
              voiced.Count >= 3 && voiced.All(s => s.Corr > 0.3),
              "corr = " + string.Join(", ", voiced.Select(s => s.Corr.ToString("0.000"))));
        Check("分离结果不是原音频拷贝（corr < 0.999）",
              sepStats.Count >= 3 && sepStats.All(s => s.Corr < 0.999),
              "corr = " + string.Join(", ", sepStats.Select(s => s.Corr.ToString("0.000"))));
        Check("中文人声至少有引擎出字", voiceText >= 2, $"usable = {voiceText}");
        Check("纯器乐段不出幻觉文字", musicText == 0, $"music text = {musicText}");

        // ---- 1.3.9：长段切块的一致性 ----
        // 峰值内存封顶靠「每 8 s 换一个新会话」，代价是接缝与重复加载。
        // 这里用 20 s 合成音（>2 个块）把代价钉成断言：长度不变、不削波、接缝不断崖。
        try
        {
            // UVR 才是吃内存的那个（8 s 实测 3.3 GB），切块断言必须针对它；
            // 没装 UVR 时退到 Spleeter，至少保证接缝逻辑有覆盖。
            var longSep = uvrSep ?? separator;
            if (longSep != null)
            {
                const int Rate = 16000;
                int n = Rate * 20;
                var longPcm = new float[n];
                for (int i = 0; i < n; i++)
                {
                    double t = (double)i / Rate;
                    longPcm[i] = (float)(0.20 * Math.Sin(2 * Math.PI * 220 * t) +
                                         0.10 * Math.Sin(2 * Math.PI * 660 * t) +
                                         0.05 * Math.Sin(2 * Math.PI * 1320 * t));
                }

                var swLong = Stopwatch.StartNew();
                float[] longVoc = longSep.Separate(longPcm);
                swLong.Stop();

                float longPeak = 0f;
                foreach (float v in longVoc) longPeak = Math.Max(longPeak, Math.Abs(v));
                double wholeRms = AudioFileUtil.Rms(longVoc);

                // 在每条块边界附近取 ±0.25 s，若接缝处理不当会在这里出现能量断崖
                double minSeam = double.MaxValue;
                int blockSamples = Rate * VocalSeparator.MaxSinglePassSeconds;
                for (int c = blockSamples; c + Rate / 4 < n; c += blockSamples)
                {
                    int from = Math.Max(0, c - Rate / 4), to = Math.Min(n, c + Rate / 4);
                    var win = new float[to - from];
                    Array.Copy(longVoc, from, win, 0, win.Length);
                    minSeam = Math.Min(minSeam, AudioFileUtil.Rms(win));
                }
                double seamRatio = minSeam == double.MaxValue
                    ? 1.0 : minSeam / Math.Max(1e-9, wholeRms);

                sb.AppendLine($"      长段切块: 20 s -> {longVoc.Length} 采样, {swLong.ElapsedMilliseconds} ms, " +
                              $"peak={longPeak:0.000}, 接缝/整体 RMS={seamRatio:0.00}");
                Check("长段切块输出长度一致", longVoc.Length == longPcm.Length,
                      $"{longVoc.Length} vs {longPcm.Length}");
                Check("长段切块不削波（peak < 0.99）", longPeak < 0.99f, $"peak = {longPeak:0.000}");
                Check("长段切块接缝无断崖（接缝 RMS >= 整段 15%）", seamRatio >= 0.15,
                      $"seam/whole = {seamRatio:0.00}");
            }
        }
        catch (Exception ex) { Check("长段切块", false, ex.Message); }

        Check("SenseVoice 推理快于 Whisper",
              senseRtf > 0 && whisperRtf > 0 && senseRtf < whisperRtf,
              $"{senseRtf:0.000} < {whisperRtf:0.000}");

        whisper?.Dispose();
        sense?.Dispose();
        separator?.Dispose();
        uvrSep?.Dispose();

        sb.AppendLine();
        sb.AppendLine($"=== TOTAL {checks} checks, failures = {failures} ===");
        sb.AppendLine(failures == 0 ? "RESULT: ALL PASS" : "RESULT: FAILED");
        return sb.ToString();
    }

    private sealed record Row(string Label, string Kind, string Tag, bool Ok, double A, double B);

    /// <summary>零均值皮尔逊相关，按较短长度对齐；用于判断分离结果是不是变成了噪声。</summary>
    private static double Correlation(float[] a, float[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        if (n < 1600) return 0;
        double ma = 0, mb = 0;
        for (int i = 0; i < n; i++) { ma += a[i]; mb += b[i]; }
        ma /= n; mb /= n;
        double num = 0, da = 0, db = 0;
        for (int i = 0; i < n; i++)
        {
            double x = a[i] - ma, y = b[i] - mb;
            num += x * y; da += x * x; db += y * y;
        }
        return da > 0 && db > 0 ? num / Math.Sqrt(da * db) : 0;
    }

    private static string Trim(string s, int max)
    {
        s = s.Replace("\r", " ").Replace("\n", " ");
        return s.Length <= max ? s : s[..max] + "…";
    }
}
