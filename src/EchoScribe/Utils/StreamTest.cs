using System.Diagnostics;
using System.IO;
using System.Text;
using EchoScribe.Models;
using EchoScribe.Services;

namespace EchoScribe.Utils;

/// <summary>
/// --stream-test：把真实音频文件当「正在播放的系统声音」灌进完整定稿链路，
/// 用**音频时钟**代替墙钟（可复现、和机器快慢无关），输出客观指标。
///
/// 与生产代码共用：VadSegmenter（连续模式）+ CommitPolicy + CleanPreviewText + StripOverlap，
/// 所以这里的数字能代表用户在 B 站 / 播放器里看到的结果。
///
/// 环境变量：
///   ECHOSCRIBE_TEST_FILE     音频文件（flac/wav/mp3）
///   ECHOSCRIBE_TEST_ENGINE   sensevoice | paraformer | whisper:ggml-xxx.bin
///   ECHOSCRIBE_TEST_LANG     zh | en | auto
///   ECHOSCRIBE_TEST_START    起始秒（默认 0）
///   ECHOSCRIBE_TEST_DURATION 取多长（默认 60）
///   ECHOSCRIBE_TEST_SEPARATE 1 = 先做人声分离（歌曲模式）
///   ECHOSCRIBE_TEST_REF      参考文本文件（utf-8，用于算召回/CER）
/// </summary>
public static class StreamTest
{
    private const int Rate = VadSegmenter.SampleRate;

    private sealed record Rec(string Text, double StartSec, double DurationSec);

    public static string Run()
    {
        var sb = new StringBuilder();
        var env = Environment.GetEnvironmentVariables();
        string Env(string key, string fallback = "") =>
            env[key]?.ToString() ?? fallback;

        string file = Env("ECHOSCRIBE_TEST_FILE");
        string engineSpec = Env("ECHOSCRIBE_TEST_ENGINE", "sensevoice");
        string lang = Env("ECHOSCRIBE_TEST_LANG", "zh");
        double start = double.TryParse(Env("ECHOSCRIBE_TEST_START", "0"), out double s0) ? s0 : 0;
        double dur = double.TryParse(Env("ECHOSCRIBE_TEST_DURATION", "60"), out double d0) ? d0 : 60;
        bool separate = Env("ECHOSCRIBE_TEST_SEPARATE") == "1";
        string refFile = Env("ECHOSCRIBE_TEST_REF");

        sb.AppendLine("=== EchoScribe 1.3.5 Stream Test（真实音频 → 真实定稿链路）===");
        sb.AppendLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"File: {file}");
        sb.AppendLine($"Engine: {engineSpec} · lang={lang} · start={start:0}s · dur={dur:0}s · separate={separate}");
        if (!File.Exists(file))
        {
            sb.AppendLine("FATAL: 文件不存在");
            return sb.ToString();
        }

        float[] pcm;
        try { pcm = AudioFileUtil.LoadSegment(file, start, dur); }
        catch (Exception ex) { sb.AppendLine("FATAL: 解码失败 " + ex.Message); return sb.ToString(); }
        double audioSec = pcm.Length / (double)Rate;
        sb.AppendLine($"音频：{audioSec:0.0} s");

        // ---- 引擎 ----
        ILocalAsrEngine? engine = null;
        double loadMs;
        var swLoad = Stopwatch.StartNew();
        try
        {
            if (engineSpec.StartsWith("whisper:", StringComparison.OrdinalIgnoreCase))
            {
                string modelFile = engineSpec["whisper:".Length..];
                var w = new WhisperAsrEngine { Threads = 8 };
                w.Load(ModelManager.Resolve(modelFile), lang);
                engine = w;
            }
            else
            {
                var sherpa = new SherpaAsrEngine(engineSpec) { Threads = 8 };
                sherpa.Load(ModelManager.SherpaDirectory(engineSpec), lang);
                engine = sherpa;
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine("FATAL: 引擎加载失败 " + ex.Message);
            return sb.ToString();
        }
        swLoad.Stop(); loadMs = swLoad.Elapsed.TotalMilliseconds;
        sb.AppendLine($"引擎加载：{loadMs:0} ms · {engine.DisplayName}");

        VocalSeparator? sep = null;
        if (separate)
        {
            try
            {
                sep = new VocalSeparator();
                sep.Load();
                sb.AppendLine($"人声分离：{sep.BackendName}");
            }
            catch (Exception ex) { sb.AppendLine("人声分离不可用：" + ex.Message); }
        }

        // ---- 灌流 + 定稿 ----
        var recs = new List<Rec>();
        var vad = new VadSegmenter { ContinuousMode = true };
        vad.Configure(0.012, 700, 12, false);
        var policy = new CommitPolicy();
        var sw = Stopwatch.StartNew();
        double decodeMsTotal = 0;
        int decodes = 0, commits = 0;
        double clock = 0, lastDecoded = -1;
        string emitTail = "";
        var chunked = sep != null ? new ChunkedSeparator(sep) : null;
        bool trace = Environment.GetEnvironmentVariable("ECHOSCRIBE_STREAM_TRACE") == "1";

        for (int offset = 0; offset + 320 <= pcm.Length; offset += 320)
        {
            vad.Push(pcm.AsSpan(offset, 320).ToArray());
            clock += 20;

            if (vad.PendingSeconds < 0.6) continue;
            double minGap = sep != null ? 3.0 : (engine is WhisperAsrEngine ? 2.0 : 0.45);
            if (vad.PendingSeconds - lastDecoded < minGap) continue;

            var snap = vad.SnapshotPending();
            if (snap == null) continue;
            lastDecoded = vad.PendingSeconds;

            var swDec = Stopwatch.StartNew();
            string raw;
            try
            {
                float[] input = sep != null
                    ? chunked.Get(vad.TotalWritten - snap.Length, snap)
                    : snap;
                raw = engine.TranscribeAsync(input, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (Exception ex) { sb.AppendLine("解码失败：" + ex.Message); continue; }
            swDec.Stop();
            decodeMsTotal += swDec.Elapsed.TotalMilliseconds;
            decodes++;

            string clean = TranscriptionController.CleanDecodedText(raw);
            if (clean.Length == 0)
            {
                if (vad.PendingSeconds >= policy.HardCapSeconds) { vad.DiscardPending(); policy.Reset(); }
                continue;
            }

            double decodedSec = snap.Length / (double)Rate;
            var v = policy.Evaluate(clean, decodedSec, vad.PendingSeconds, vad.TailSilenceMs, (long)clock);
            if (!v.Commit) continue;

            double takeSec = Math.Clamp(v.TakeSeconds, 0.2, Math.Max(0.2, decodedSec));
            var seg = vad.TakePending(takeSec);
            if (seg == null) continue;

            string emit = v.Chars < clean.Length ? clean[..v.Chars] : clean;
            string stitched = TextStitcher.Strip(emit, ref emitTail);
            // 与生产 EmitText 一致：补标点 + 幻觉过滤，测试指标才等于用户看到的文本
            stitched = TextFormatter.Format(stitched, lang, true);
            if (stitched.Length == 0 || TextFormatter.IsHallucination(stitched)) { lastDecoded = -1; continue; }
            var sentences = TextFormatter.MergeShortSentences(TextFormatter.SplitSentences(stitched));
            if (sentences.Count == 0) continue;

            int total = Math.Max(1, sentences.Sum(x => x.Length));
            double cursor = 0;
            foreach (string sentence in sentences)
            {
                double st = seg.Offset.TotalSeconds + seg.Duration.TotalSeconds * (cursor / total);
                double len = seg.Duration.TotalSeconds * (sentence.Length / (double)total);
                recs.Add(new Rec(sentence, st, len));
                cursor += sentence.Length;
            }
            commits++;

            if (trace)
                sb.AppendLine($"    [commit] @{seg.Offset.TotalSeconds:0.0}s take={takeSec:0.0}s " +
                              $"chars={v.Chars}/{clean.Length} {v.Reason} → {Trim(stitched, 70)}");

            policy.Rebase(v.Chars < clean.Length ? clean[v.Chars..].Trim() : "", (long)clock);
            lastDecoded = -1;
        }

        // 收尾
        if (vad.PendingSeconds >= 0.3)
        {
            var seg = vad.TakePending();
            if (seg != null)
            {
                string text = TranscriptionController.CleanDecodedText(
                    engine.TranscribeAsync(seg.Samples, CancellationToken.None).GetAwaiter().GetResult());
                if (text.Length > 0) recs.Add(new Rec(text, seg.Offset.TotalSeconds, seg.Duration.TotalSeconds));
            }
        }
        sw.Stop();

        // ---- 指标 ----
        double wallMs = sw.Elapsed.TotalMilliseconds;
        sb.AppendLine();
        sb.AppendLine($"[性能] 解码 {decodes} 次 · 平均 {decodeMsTotal / Math.Max(1, decodes):0} ms/次 · " +
                      $"RTF {decodeMsTotal / 1000.0 / Math.Max(0.001, audioSec):0.000} · " +
                      $"整轮墙钟 {wallMs / 1000.0:0.0} s（音频 {audioSec:0.0} s）");
        sb.AppendLine($"[定稿] {commits} 次提交 → {recs.Count} 条记录" +
                      (chunked != null ? $" · 人声分离 {chunked.SeparateCalls} 次 / {chunked.SamplesSeparated / (double)Rate:0.0} s 音频" : ""));

        var texts = recs.Select(r => r.Text).ToList();
        int fragments = recs.Count(r => ContentChars(r.Text) <= 2 || r.DurationSec < 0.9);
        int halfSent = recs.Count(r => !TextFormatter.EndsSentence(r.Text));
        double covered = recs.Sum(r => r.DurationSec);
        var lens = recs.Select(r => r.Text.Length).ToList();

        sb.AppendLine($"[结构] 碎片率 {fragments}/{recs.Count}（{Pct(fragments, recs.Count)}）· " +
                      $"半句率 {Pct(halfSent, recs.Count)} · " +
                      $"最长 {lens.DefaultIfEmpty(0).Max()} 字 · 平均 {lens.DefaultIfEmpty(0).Average():0.0} 字 · " +
                      $"覆盖 {covered:0.0}s / {audioSec:0.0}s");
        int dup = 0;
        for (int i = 1; i < recs.Count; i++)
            if (CommitPolicy.Normalize(recs[i].Text) == CommitPolicy.Normalize(recs[i - 1].Text)) dup++;
        sb.AppendLine($"[重复] 相邻完全重复 {dup} 条");

        // ---- 对照参考文本 ----
        string hyp = string.Join(" ", texts);
        if (File.Exists(refFile))
        {
            string reference = File.ReadAllText(refFile).Trim();
            sb.AppendLine();
            sb.AppendLine("[参考文本对照]");
            if (reference.Any(IsCjk))
            {
                double cer = Cer(reference, hyp.Replace(" ", ""));
                sb.AppendLine($"  CER（字错率）      : {cer:P1}");
            }
            var refWords = WordSet(reference);
            var hypWords = WordSet(hyp);
            int hit = refWords.Count(w => hypWords.Contains(w));
            sb.AppendLine($"  关键词召回         : {hit}/{refWords.Count} = {Pct(hit, refWords.Count)}");
            int lines = 0, lineHit = 0;
            foreach (string line in reference.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var lw = WordSet(line);
                if (lw.Count == 0) continue;
                lines++;
                if (lw.Count(w => hypWords.Contains(w)) >= Math.Max(1, (int)(lw.Count * 0.6))) lineHit++;
            }
            if (lines > 0)
                sb.AppendLine($"  整行命中（≥60% 词）: {lineHit}/{lines} = {Pct(lineHit, lines)}");
        }

        sb.AppendLine();
        sb.AppendLine("[逐条记录]");
        foreach (var r in recs)
            sb.AppendLine($"  @{r.StartSec,6:0.0}s {r.DurationSec,5:0.0}s  {(TextFormatter.EndsSentence(r.Text) ? "。" : "…")} {Trim(r.Text, 90)}");

        if (engine is IDisposable d) { try { d.Dispose(); } catch { } }
        sep?.Dispose();
        return sb.ToString();
    }

    private static bool IsCjk(char c) => c is >= '\u4e00' and <= '\u9fff';

    private static int ContentChars(string s) => s.Count(char.IsLetterOrDigit);

    private static string Pct(int a, int b) => b <= 0 ? "0%" : $"{a * 100.0 / b:0}%";

    private static string Trim(string s, int max)
    {
        s = s.Replace('\r', ' ').Replace('\n', ' ');
        return s.Length <= max ? s : s[..max] + "…";
    }

    private static HashSet<string> WordSet(string text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder();
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            else
            {
                if (sb.Length >= 3) set.Add(sb.ToString());
                sb.Clear();
            }
        }
        if (sb.Length >= 3) set.Add(sb.ToString());
        return set;
    }

    private static string Norm(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s) if (char.IsLetterOrDigit(c)) sb.Append(c);
        return sb.ToString();
    }

    /// <summary>字错率（编辑距离 / 参考长度），中文用它看整体准确度。</summary>
    private static double Cer(string reference, string hypothesis)
    {
        static bool Keep(char c) => !char.IsWhiteSpace(c) && !char.IsPunctuation(c) && !char.IsSymbol(c);
        string a = new(reference.Where(Keep).ToArray());
        string b = new(hypothesis.Where(Keep).ToArray());
        if (a.Length == 0) return b.Length == 0 ? 0 : 1;
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length] / (double)a.Length;
    }

    /// <summary>
    /// --make-test-audio：生成评测语料（系统 TTS，16 kHz 单声道 + 参考文本）。
    /// 说话/演讲类没有公开可下载的录音时（本机只能连 hf-mirror 与 github），
    /// 用系统 TTS 合成「长句、少停顿」的连续语音，专门用来压测定稿判定。
    /// </summary>
    public static string GenerateCorpora(string dir)
    {
        Directory.CreateDirectory(dir);
        var sb = new StringBuilder();
        sb.AppendLine("=== 生成评测语料 ===");

        const string En =
            "Friends, I want to tell you something that has stayed with me for a long time. " +
            "When I was young I believed that every plan I made would survive the storm, " +
            "and that nothing I had built could ever be taken away. It took years to understand how wrong I was. " +
            "The people who changed my life were not the ones with the loudest voices; " +
            "they were the ones who kept showing up, day after day, when nobody was watching. " +
            "So today I ask you to hold on to that habit of showing up, " +
            "because the future is not built in a single afternoon, " +
            "it is built in the small hours of a thousand ordinary days.";

        const string Zh =
            "今天我们聊一个很多人都会遇到的问题，就是为什么你明明很努力，" +
            "却总是觉得自己在原地打转，其实原因往往不在于努力本身，" +
            "而在于你把时间花在了那些看起来紧急但并不重要的事情上，我举个例子，" +
            "你有没有发现，很多人每天最清醒的两个小时，都用来回消息、刷推荐、处理别人的事情，" +
            "等到终于安静下来，自己已经累得不想思考了。";

        bool okEn = TrySpeak(Path.Combine(dir, "speech_en.wav"), En, "en", 0);
        bool okZh = TrySpeak(Path.Combine(dir, "speech_zh.wav"), Zh, "zh", 0);
        File.WriteAllText(Path.Combine(dir, "speech_en.txt"), En);
        File.WriteAllText(Path.Combine(dir, "speech_zh.txt"), Zh);

        sb.AppendLine($"  speech_en.wav : {(okEn ? "OK" : "SKIP（无英文 TTS 语音）")}");
        sb.AppendLine($"  speech_zh.wav : {(okZh ? "OK" : "SKIP（无中文 TTS 语音）")}");
        sb.AppendLine($"  目录：{dir}");
        return sb.ToString();
    }

    private static bool TrySpeak(string wavPath, string text, string culture, int rate)
    {
        try
        {
            using var synth = new System.Speech.Synthesis.SpeechSynthesizer();
            var voice = synth.GetInstalledVoices()
                .FirstOrDefault(v => v.Enabled &&
                    v.VoiceInfo.Culture.Name.StartsWith(culture, StringComparison.OrdinalIgnoreCase))
                ?.VoiceInfo;
            if (voice == null) return false;
            synth.SelectVoice(voice.Name);
            synth.Rate = rate;
            synth.SetOutputToWaveFile(wavPath, new System.Speech.AudioFormat.SpeechAudioFormatInfo(
                Rate, System.Speech.AudioFormat.AudioBitsPerSample.Sixteen,
                System.Speech.AudioFormat.AudioChannel.Mono));
            synth.Speak(text);
            synth.SetOutputToNull();
            return true;
        }
        catch { return false; }
    }
}
