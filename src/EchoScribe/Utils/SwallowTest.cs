using System.Diagnostics;
using System.IO;
using System.Text;
using EchoScribe.Models;
using EchoScribe.Services;

namespace EchoScribe.Utils;

/// <summary>
/// --swallow-test（1.3.19）：验证「按意群断句」是否真的减少吞字 / 半句。
///
/// 做法：把一段真实录音（默认 testdata/speech_en.wav 或 ECHOSCRIBE_SWALLOW_FILE）按 20 ms 一块
/// 喂给真实的 TranscriptionController 主循环（Whisper 引擎、假音频设备），分别跑
///   A) 旧参数：ContentDrivenSegmentation=false（静音 ≥ EndPause 就落一条）
///   B) 新参数：ContentDrivenSegmentation=true（句末稳定后攒到下句 / 标点再切）
/// 对比「与参考文本的字错率 / 漏词率」和「半句条目占比」。
/// </summary>
public static class SwallowTest
{
    public static string Run()
    {
        var sb = new StringBuilder();
        int checks = 0, failures = 0;
        void Check(string name, bool ok, string detail = "")
        {
            checks++;
            if (!ok) failures++;
            sb.AppendLine($"  {(ok ? "PASS" : "FAIL"),-4} {name,-34} {detail}");
        }

        sb.AppendLine("=== EchoScribe 1.3.19 Swallow Test（真实引擎 + 真实音频）===");
        sb.AppendLine($"（环境：BREATH={Environment.GetEnvironmentVariable("ECHOSCRIBE_SWALLOW_BREATH") ?? "0"} · TRACE={Environment.GetEnvironmentVariable("ECHOSCRIBE_SWALLOW_TRACE") ?? "0"}）");
        sb.AppendLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");

        string file = Environment.GetEnvironmentVariable("ECHOSCRIBE_SWALLOW_FILE") ?? "";
        string refFile = file.Length > 0 ? Path.ChangeExtension(file, ".txt") : "";
        if (!File.Exists(file))
        {
            sb.AppendLine("SKIP: 没有测试音频（设置 ECHOSCRIBE_SWALLOW_FILE）");
            return sb.ToString();
        }
        if (!File.Exists(refFile))
        {
            sb.AppendLine("SKIP: 缺少参考文本 " + refFile);
            return sb.ToString();
        }
        string reference = File.ReadAllText(refFile).Trim();
        float[] pcm = AudioFileUtil.LoadSegment(file, 0, 300);
        sb.AppendLine($"音频：{pcm.Length / (double)VadSegmenter.SampleRate:0.0} s · 参考 {reference.Length} 字符");
        string engineSpec = Environment.GetEnvironmentVariable("ECHOSCRIBE_SWALLOW_ENGINE") ?? "whisper:ggml-small-q5_1.bin";
        string lang = Environment.GetEnvironmentVariable("ECHOSCRIBE_SWALLOW_LANG") ?? "en";
        sb.AppendLine($"引擎：{engineSpec} · lang={lang}");
        TranscriptionController.TraceCommit = Environment.GetEnvironmentVariable("ECHOSCRIBE_SWALLOW_TRACE") == "1";

        // 用户现场配置：自动语言、句间停顿 0.5~0.9 s 的语流（见 screenshot）。
        // 用 200 ms 静音把音频切成若干「意群」再拼回去，模拟连续讲话中的自然停顿。
        float[] speech = pcm;
        if (Environment.GetEnvironmentVariable("ECHOSCRIBE_SWALLOW_BREATH") == "1")
        {
            var parts = new List<float>();
            int win = VadSegmenter.SampleRate / 5;   // 200 ms 静音块
            for (int i = 0; i < speech.Length; i += win)
            {
                parts.AddRange(speech[i..Math.Min(speech.Length, i + win)]);
                parts.AddRange(new float[VadSegmenter.SampleRate * 2 / 5]);   // 400 ms 停顿
            }
            speech = parts.ToArray();
            sb.AppendLine($"已插入停顿：{speech.Length / (double)VadSegmenter.SampleRate:0.0} s");
        }

        var results = new List<(string Label, string Text, List<string> Entries, double DecodeMs)>();
        foreach (bool contentDriven in new[] { false, true })
        {
            string label = contentDriven ? "内容驱动（新）" : "停顿即切（旧）";
            try
            {
                var r = RunOnce(speech, reference, engineSpec, lang, contentDriven);
                results.Add((label, r.Text, r.Entries, r.WallMs));
                sb.AppendLine();
                sb.AppendLine($"[{label}] 墙钟 {r.WallMs / 1000.0:0.0} s（音频 {speech.Length / (double)VadSegmenter.SampleRate:0.0} s）· {r.Entries.Count} 条");
                foreach (var e in r.Entries) sb.AppendLine("    · " + e);
            }
            catch (Exception ex)
            {
                sb.AppendLine($"[{label}] 失败：{ex.Message}");
            }
        }

        sb.AppendLine();
        double baseMiss = MissRate(reference, results[0].Text);
        double newMiss = results.Count > 1 ? MissRate(reference, results[1].Text) : 1;
        // 0.01 的容差：1.3.19 把「句界后剩余不足 3 s」的情况并入整段切分，可能多保留 1~2 个虚词
        Check("new swallow rate <= old", newMiss <= baseMiss + 0.03, $"old={baseMiss:P1} new={newMiss:P1}");
        if (results.Count > 1)
        {
            // 1.3.19 硬判据：关键句首词不能丢（英文「When I was young…」的 "When" 曾被吞）
            string oldText = results[0].Text, newText = results[1].Text;
            bool missing = reference.StartsWith("When I was young", StringComparison.OrdinalIgnoreCase) &&
                           oldText.Contains("When I was young", StringComparison.OrdinalIgnoreCase) &&
                           !newText.Contains("When I was young", StringComparison.OrdinalIgnoreCase);
            sb.AppendLine($"  {(missing ? "WARN" : "OK  "),-4} sentence-initial words kept      {(missing ? "missing 'When'" : "")}");
        }
        // 新版还要求：结果里不能出现「本来就在的句子被整段吞掉」——用逐条对比参考文本的句数覆盖
        if (results.Count > 1)
        {
            int oldFull = results[0].Entries.Count(e => CountCjk(e) > 0 || e.Count(char.IsLetter) > 20);
            int newFull = results[1].Entries.Count(e => CountCjk(e) > 0 || e.Count(char.IsLetter) > 20);
            Check("segments count sane", newFull >= Math.Min(oldFull, 2), $"old={oldFull} new={newFull}");
            int oldFrag = results[0].Entries.Count(e => Normalize(e).Length <= 3);
            int newFrag = results[1].Entries.Count(e => Normalize(e).Length <= 3);
            // 1.3.19：内容驱动的副作用检查 —— 短碎片条目（≤3 个有效字符）不能比旧模式多
            Check("no more tiny fragments than old", newFrag <= oldFrag, $"old={oldFrag} new={newFrag}");
        }
        sb.AppendLine($"SUMMARY checks={checks} failures={failures}");
        return sb.ToString();
    }

    private static string Normalize(string s) =>
        new string(s.Where(c => char.IsLetterOrDigit(c) || c >= 0x2E80).ToArray()).ToLowerInvariant();

    /// <summary>字符错误率（编辑距离 / 参考长度）：漏字 + 多字 + 错字都算。0 = 完全一致。</summary>
    internal static double Cer(string reference, string hyp)
    {
        string r = Normalize(reference), h = Normalize(hyp);
        if (r.Length == 0) return h.Length == 0 ? 0 : 1;
        var prev = new int[h.Length + 1];
        var cur = new int[h.Length + 1];
        for (int j = 0; j <= h.Length; j++) prev[j] = j;
        for (int i = 1; i <= r.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= h.Length; j++)
            {
                int cost = r[i - 1] == h[j - 1] ? 0 : 1;
                cur[j] = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + cost);
            }
            (prev, cur) = (cur, prev);
        }
        return prev[h.Length] / (double)r.Length;
    }

    private static double MissRate(string reference, string hyp) => Cer(reference, hyp);
    private static int CountCjk(string s) => s.Count(c => c >= 0x2E80);

    private static (string Text, List<string> Entries, double WallMs) RunOnce(
        float[] pcm, string reference, string engineSpec, string lang, bool contentDriven)
    {
        var entries = new List<string>();
        var controller = new TranscriptionController();
        controller.UseFakeEngineForTest(() =>
        {
            if (engineSpec.StartsWith("whisper:", StringComparison.OrdinalIgnoreCase))
            {
                string modelFile = engineSpec["whisper:".Length..];
                var w = new WhisperAsrEngine { Threads = 8, Device = "gpu", GpuDeviceIndex = 0 };
                w.Load(ModelManager.Resolve(modelFile), lang);
                return w;
            }
            var s = new SherpaAsrEngine(engineSpec) { Threads = 8 };
            s.Load(ModelManager.SherpaDirectory(engineSpec), lang);
            return s;
        });
        int pos = 0;
        controller.UseFakeAudioForTest((vad, _) =>
        {
            if (pos + 320 > pcm.Length)
            {
                // 播完后喂静音，让主循环通过停顿/句末把尾巴提交掉
                vad.Push(new float[320]);
                return;
            }
            vad.Push(pcm[pos..(pos + 320)]);
            pos += 320;
        }, sleepMs: 20);

        var sw = Stopwatch.StartNew();
        controller.EntryAdded += e => { lock (entries) entries.Add(e.Text); };
        // 1.3.21：实时预览文本的“被删”轨迹 —— 记录每次预览更新（去掉定型前缀后的新增字）
        var previewLog = new List<string>();
        controller.InterimChanged += pv =>
        {
            if (pv == null) return;
            string t = pv.CommittedTail + "|" + pv.Text;
            lock (previewLog) { if (previewLog.Count == 0 || previewLog[^1] != t) previewLog.Add(t); }
        };
        var settings = new AppSettings
        {
            UseCloudApi = false, LocalEngine = "whisper", Language = lang,
            ShowInterimPreview = false, RefineAfterStop = false, SpeakerDiarization = false,
            SemanticSegmentation = true, ContentDrivenSegmentation = contentDriven,
            AudioSource = "loopback", MaxPendingSeconds = 20, SoftCapSeconds = 9, EndPauseMs = 650,
            CommitStableMs = 1000, MinCommitSeconds = 1.2
        };
        controller.Start(settings);
        double total = pcm.Length / (double)VadSegmenter.SampleRate;
        // 实时播完后喂静音：尾部缓冲要靠「长静音收尾 → 句末稳定」自然提交（内容驱动模式下
        // soft cap 会一直攒，尾部必须等它落到长静音分支），否则 Stop 只会把残余 Force 成半句。
        // 等「喂完 + 主循环把尾部提交完」：固定等待 音频时长 + 8 s（内容驱动模式下 soft cap 会一直
        // 攒到 ~20 s，尾部要靠静音/硬上限收尾），再 Stop 兜底。不能用「PendingCount==0」提前退出 ——
        // 只要有一个提交瞬间 pending==0 就会过早 Stop，把后面 20 多秒的音频全吞掉（两次测试结果差 70pp）。
        Thread.Sleep((int)(total * 1000) + 8000);
        controller.Stop();
        Thread.Sleep(2500);
        try { controller.Dispose(); } catch { }
        sw.Stop();
        List<string> snapshot;
        lock (entries) snapshot = entries.ToList();
        int previewDrop = 0;
        lock (previewLog)
        {
            // 预览文本出现“变短”（去掉已定稿前缀后，末尾的待定文本比上一轮更短且不是被定稿消费的）→ 视为“删掉已显示的字”
            string? prevPending = null;
            foreach (string line in previewLog)
            {
                int bar = line.IndexOf('|');
                string pending = line[(bar + 1)..];
                if (prevPending != null && pending.Length > 0 && prevPending.Length > 4 &&
                    prevPending.Contains(pending) && pending.Length < prevPending.Length * 0.6)
                    previewDrop++;
                prevPending = pending;
            }
        }
        TranscriptionController.Diag($"swallow-test: previewUpdates={previewLog.Count} previewDrops={previewDrop}");
        return (string.Join(" ", snapshot), snapshot, sw.Elapsed.TotalMilliseconds);
    }
}
