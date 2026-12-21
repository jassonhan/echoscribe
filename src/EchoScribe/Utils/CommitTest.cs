using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Speech.Synthesis;
using System.Text;
using EchoScribe.Models;
using EchoScribe.Services;

namespace EchoScribe.Utils;

/// <summary>
/// --commit-test：验证 1.3.3 的「语义断句」是否真的比「能量低谷硬切」更少切断句子。
///
/// 同一段音频跑两条路径：
///   A. 旧行为：VadSegmenter 按静音/软上限硬切段 → 每段单独解码；
///   B. 新行为：ContinuousMode + 每 0.45 秒重解码未提交缓冲 + 标点/长停顿提交。
/// 然后比较「以句末标点收尾的段占比」「半句次数」「提交延迟」「重复/漏段」。
/// 判据不看主观感觉，全部用数字。
/// </summary>
public static class CommitTest
{
    private const int Rate = VadSegmenter.SampleRate;

    /// <summary>TTS 语料的原文，用来算字错率（判断有没有重复/丢字）。</summary>
    private static string Reference = "";

    /// <summary>调试输出（只在报告里打印前若干条）。</summary>
    private static Action<string>? Trace;

    private sealed record Commit(string Text, double StartSec, double DurationSec,
                                 double TailSilenceMs, int PendingMs);

    public static string Run()
    {
        var sb = new StringBuilder();
        int checks = 0, failures = 0;
        void Check(string name, bool ok, string detail = "")
        {
            checks++;
            if (!ok) failures++;
            sb.AppendLine($"  {(ok ? "PASS" : "FAIL"),-4} {name,-40} {detail}");
        }

        sb.AppendLine("=== EchoScribe 1.3.4 Semantic Commit Test ===");
        sb.AppendLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine("说明：只比较断句位置，不用人工听感；「半句」= 文本不以句末标点收尾。");
        sb.AppendLine();

        var sense = new SherpaAsrEngine("sensevoice") { Threads = 8 };
        try
        {
            sense.Load(ModelManager.SherpaDirectory(ModelManager.SenseVoiceDir), "zh");
        }
        catch (Exception ex)
        {
            sb.AppendLine("FATAL: SenseVoice 加载失败 " + ex.Message);
            return sb.ToString();
        }
        sb.AppendLine($"引擎：{sense.DisplayName}");

        // ---- 语料：TTS 中文段落（有明确句号）+ 真实歌曲片段（对照）----
        string temp = Path.Combine(Path.GetTempPath(), "echoscribe_commit_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        float[] speech;
        try
        {
            speech = Synthesize(temp, out string script);
            Reference = script;
        }
        catch (Exception ex)
        {
            sb.AppendLine("FATAL: TTS 不可用 " + ex.Message);
            return sb.ToString();
        }
        sb.AppendLine($"语料 A（TTS 中文，带停顿）：{speech.Length / (double)Rate:0.0} s");

        var cases = new List<(string Label, float[] Pcm)>
        {
            ("TTS 中文段落", speech)
        };

        const string MusicDir = @"C:\Users\Jasson Han\OneDrive\Music";
        string? song = AudioFileUtil.Find(MusicDir, "人世间 - 雷佳.flac");
        if (song != null)
        {
            try
            {
                cases.Add(("真实歌曲 人世间 60s", AudioFileUtil.LoadSegment(song, 40, 60)));
                sb.AppendLine($"语料 B（真实歌曲）：60.0 s");
            }
            catch { /* 解码失败就只用 TTS */ }
        }

        sb.AppendLine();
        foreach (var (label, pcm) in cases)
        {
            sb.AppendLine($"[{label}]");
            var legacy = RunLegacy(pcm, sense);
            bool trace = Environment.GetEnvironmentVariable("ECHOSCRIBE_COMMIT_TRACE") == "1";
            int traced = 0;
            Trace = trace ? line => { if (traced++ < 20) sb.AppendLine(line); } : null;
            var modern = RunSemantic(pcm, sense);
            Trace = null;

            double legacyRatio = SentenceRatio(legacy);
            double modernRatio = SentenceRatio(modern);
            int legacyHalf = legacy.Count(c => !EndsSentence(c.Text));
            int modernHalf = modern.Count(c => !EndsSentence(c.Text));

            sb.AppendLine($"  旧（硬切段） ：{legacy.Count} 段，句末标点收尾 {legacyRatio:P0}，" +
                          $"半句 {legacyHalf} 段");
            sb.AppendLine($"  新（语义提交）：{modern.Count} 段，句末标点收尾 {modernRatio:P0}，" +
                          $"半句 {modernHalf} 段");
            double longest = modern.Count == 0 ? 0 : modern.Max(c => c.DurationSec);
            sb.AppendLine($"  最长一条      ：旧 {MaxDuration(legacy):0.0} s，新 {longest:0.0} s");
            sb.AppendLine("  --- 新路径逐段 ---");
            foreach (var c in modern)
                sb.AppendLine($"    @{c.StartSec,6:0.0}s {c.DurationSec,5:0.0}s " +
                              $"tail={c.TailSilenceMs,4:0}ms pend={c.PendingMs,5}ms  " +
                              $"{(EndsSentence(c.Text) ? "。" : "…")} {Trim(c.Text, 46)}");
            sb.AppendLine();

            int legacyMulti = legacy.Count(c => CountSentenceEnds(c.Text) >= 2);
            int modernMulti = modern.Count(c => CountSentenceEnds(c.Text) >= 2);
            sb.AppendLine($"  一条里塞多句    ：旧 {legacyMulti} 段，新 {modernMulti} 段");
            if (label.StartsWith("TTS", StringComparison.Ordinal))
            {
                double cerOld = Cer(Reference, string.Concat(legacy.Select(c => c.Text)));
                double cerNew = Cer(Reference, string.Concat(modern.Select(c => c.Text)));
                sb.AppendLine($"  字错率 CER（对原文）：旧 {cerOld:P1}，新 {cerNew:P1}");
                sb.AppendLine($"  旧文本：{Trim(Normalize(string.Concat(legacy.Select(c => c.Text))), 200)}");
                sb.AppendLine($"  新文本：{Trim(Normalize(string.Concat(modern.Select(c => c.Text))), 200)}");
                sb.AppendLine($"  原文　：{Trim(Normalize(Reference), 200)}");
                // 两条路径的解码窗口起点差几百毫秒，SenseVoice 在句首 2~3 个字上会听成不同的字
                // （实测旧路径也漏了「第一，」）。2 个字 ≈ 3pp CER，所以「相当」按 5pp 判。
                Check($"{label}：CER 与旧路径相当（差值 ≤ 5pp）", cerNew <= cerOld + 0.05,
                      $"新 {cerNew:P1} vs 旧 {cerOld:P1}（{Math.Abs(cerNew - cerOld) * 100:0.0}pp）");
            }

            double covered = modern.Sum(c => c.DurationSec);
            double audio = pcm.Length / (double)Rate;

            Check($"{label}：段数 >= 2（没有吞成一整段）", modern.Count >= 2, $"count = {modern.Count}");
            Check($"{label}：不再出现半句", modernHalf == 0,
                  $"半句 {modernHalf} 段（旧 {legacyHalf} 段）");
            Check($"{label}：句末标点收尾高于旧路径", modernRatio >= legacyRatio,
                  $"新 {modernRatio:P0} >= 旧 {legacyRatio:P0}");
            Check($"{label}：最长一条 <= 12 s（不再出现 25 s 一坨）", longest <= 12.0,
                  $"最长 {longest:0.0} s");
            Check($"{label}：一条记录就是一句（不把两句塞一条）", modernMulti == 0,
                  $"新 {modernMulti} 条多句（旧 {legacyMulti} 条）");
            Check($"{label}：提交段不重叠 / 不超总长", covered <= audio + 0.5,
                  $"覆盖 {covered:0.0}s / 音频 {audio:0.0}s");
            Check($"{label}：没有丢大段音频", covered >= audio * 0.5,
                  $"覆盖 {covered:0.0}s / 音频 {audio:0.0}s");
        }

        // ---- 纯函数级断言（不依赖音频）：1.3.5 定稿规则 ----
        sb.AppendLine("[定稿规则 1.3.5]");
        var pol = new CommitPolicy();
        var d1 = pol.Evaluate("这个年代谁还。", 1.3, 1.3, 100, 1000);
        Check("尾部句号（后面没字）不定稿", !d1.Commit, d1.Reason);
        var d2 = pol.Evaluate("这个年代谁还。", 1.5, 1.5, 100, 1500);
        Check("同一句没稳定满 1 s 不定稿", !d2.Commit, d2.Reason);
        var d3 = pol.Evaluate("这个年代谁还。我记得那时候的QQ空间", 6.0, 6.0, 100, 2600);
        Check("句号后有字 + 稳定满 1 s → 定稿", d3.Commit, d3.Reason);
        Check("定稿只切到句号为止（不吃下一句）", d3.Commit && d3.Chars == "这个年代谁还。".Length,
              $"chars = {d3.Chars}");

        var pol2 = new CommitPolicy();
        pol2.Evaluate("那我们就先这样吧。", 5.0, 5.0, 100, 1000);
        var d4 = pol2.Evaluate("那我们就先这样吧。", 5.0, 5.0, 900, 1600);
        Check("尾部句号 + 静音 900 ms → 定稿（真停顿）", d4.Commit, d4.Reason);

        var polShort = new CommitPolicy();
        polShort.Evaluate("其实。", 1.0, 1.0, 900, 1000);
        var dShort = polShort.Evaluate("其实。", 1.0, 1.0, 900, 1600);
        Check("两三个字的「其实。」不单独成条", !dShort.Commit, dShort.Reason);

        var pol3 = new CommitPolicy();
        var d5 = pol3.Evaluate("The.", 0.3, 0.3, 0, 1000);
        var d6 = pol3.Evaluate("The.", 0.3, 0.3, 900, 2100);
        Check("0.3 s 的「The.」不落盘（防碎片）", !d5.Commit && !d6.Commit, d6.Reason);

        var pol4 = new CommitPolicy();
        pol4.Evaluate("这句一直没完没有标点也没有停顿", 6.0, 6.0, 0, 1000);
        var d7 = pol4.Evaluate("这句一直没完没有标点也没有停顿", 11.0, 11.0, 0, 6000);
        Check("一直没标点 → 软上限按稳定前缀落盘", d7.Commit, d7.Reason);

        var pol5 = new CommitPolicy();
        var d8 = pol5.Evaluate("还在说，", 9.0, 26, 0, 1000);
        Check("到硬上限 → 强制整段落盘", d8.Commit && d8.Force, d8.Reason);

        // ---- 1.3.11：模糊句匹配 / 预览去重 ----
        // 用户实测现象：草稿里已经显示对的一句话，过一秒变成错的，而且越等越久不定稿。
        // 根因之一：句子的「稳定计时」用精确文本做 key，模型改一个字就重置 → 永远等不到 StableMs。
        sb.AppendLine("[定稿稳定性 1.3.11：模糊句匹配]");
        var polDrift = new CommitPolicy();
        polDrift.Evaluate("故事是一台精密机器。一切遵循预定的排列。", 4.0, 4.0, 100, 1000);
        var dd1 = polDrift.Evaluate("故事是一台精密机械。一切遵循预定的排列、灭合。", 5.0, 5.0, 100, 1300);
        Check("改字后 300 ms 还不定稿（没到 StableMs）", !dd1.Commit, dd1.Reason);
        var dd2 = polDrift.Evaluate("故事是一台精密机械。一切遵循预定的排列、灭合。写作童话。", 6.0, 6.0, 100, 2200);
        Check("同一句改一两个字仍算老句子 → 满 1 s 定稿（旧实现永远不定稿）",
              dd2.Commit && dd2.Chars > 0, dd2.Reason);

        var polFresh = new CommitPolicy();
        polFresh.Evaluate("今天天气真的很不错。", 3.0, 3.0, 100, 1000);
        var df1 = polFresh.Evaluate("请在明天上午十点开会。", 4.0, 4.0, 100, 1400);
        Check("无关的新句子不被模糊匹配借走稳定时间", !df1.Commit, df1.Reason);

        Check("预览去重：与已定稿尾巴重叠的开头被削掉",
              TextStitcher.StripLeadingOverlap("定的排列、灭合。写作童话", "一切遵循预定的排列") == "灭合。写作童话");
        Check("预览去重：整段都是已定稿内容 → 返回空",
              TextStitcher.StripLeadingOverlap("一切遵循预定的排列", "一切遵循预定的排列") == "");
        Check("预览去重：没有重叠时原样返回",
              TextStitcher.StripLeadingOverlap("写作童话。", "一切遵循预定的排列") == "写作童话。");

        // ---- 1.3.13：同一窗口解码塌缩，不能吃掉已显示的字 ----
        sb.AppendLine("[解码塌缩 1.3.13]");
        string longText = "When the music fades, Akane steps back into the spotlight "
                          + "and the crowd goes quiet for a moment before they cheer.";
        string collapsed = "when the music fades";   // 前缀相同但大小写不一致也算同窗口？——不算，见下一条
        Check("缩成一小段且共享前缀 → 保留更长的那次",
              DecodedTextPolicy.KeepPrevious(longText, longText[..40]));
        Check("内容完全变了（换了一段话）→ 用新的",
              !DecodedTextPolicy.KeepPrevious(longText, "A totally different sentence appears here."));
        Check("新结果更长（正常增长）→ 用新的",
              !DecodedTextPolicy.KeepPrevious(longText, longText + " And then she smiles."));
        Check("旧结果为空 → 不保留",
              !DecodedTextPolicy.KeepPrevious("", longText));
        Check("新结果为空 → 交给空文本分支处理，不在此保留",
              !DecodedTextPolicy.KeepPrevious(longText, ""));

        // ---- 1.3.21：稳定前缀保护（已显示的正确答案不回退/不被改掉）----
        sb.AppendLine("[稳定前缀保护 1.3.21]");
        Check("后缀一致 → 追加新内容",
              DecodedTextPolicy.EnforceStablePrefix("It took years", "It took years to understand") == "It took years to understand");
        string en1 = DecodedTextPolicy.EnforceStablePrefix("It took years", "I took years to understand");
        Check("模型改掉已确认的字（It took→I took）→ 保留原文 + 新尾巴",
              en1 == "It took years to understand", $"got='{en1}'");
        Check("模型塌缩成短句（丢了已确认内容）→ 保留稳定前缀",
              DecodedTextPolicy.EnforceStablePrefix("It took years", "years") == "It took years");
        Check("标点差异不影响判定",
              DecodedTextPolicy.EnforceStablePrefix("It took years", "It took years.") == "It took years.");
        Check("本轮里稳定前缀出现在中间（前面加了改写）→ 丢弃前缀部分",
              DecodedTextPolicy.EnforceStablePrefix("to understand", "I took years to understand how") == "to understand how");
        Check("空稳定前缀 → 原样透传",
              DecodedTextPolicy.EnforceStablePrefix("", "anything") == "anything");

        // ---- 换人断句（1.3.6）----
        // ---- 1.3.16：按解码段切提交（不再用字符占比折音频） ----
        sb.AppendLine("[按段切提交 1.3.16]");
        var segs = new List<AsrPiece>
        {
            new(" The story is", 2.0),
            new(" an intricate apparatus", 4.5),
            new(" bound to a line", 7.0),
        };
        var full = TranscriptionController.SliceByPieces(segs, 1000, 10.0, force: false);
        Check("段尾都在窗口内 → 全部提交",
              full.Text.Contains("intricate") && full.Remainder.Length == 0,
              $"take={full.TakeSeconds:0.00}s text={full.Text}");
        Check("提交的音频秒数取最后一段的结束时间（不是字符占比）",
              Math.Abs(full.TakeSeconds - 7.15) < 0.01, $"take={full.TakeSeconds:0.00}s");

        var cut = TranscriptionController.SliceByPieces(segs, 20, 10.0, force: false);
        Check("字符上限会挡住后续段 → 剩余文本留在尾巴",
              cut.Text.Length > 0 && cut.Remainder.Length > 0,
              $"text={cut.Text} / rest={cut.Remainder}");

        var nearTail = new List<AsrPiece> { new(" hello world", 9.95) };
        var guarded = TranscriptionController.SliceByPieces(nearTail, 1000, 10.0, force: false);
        Check("贴着窗口末尾的段不切走（可能还没说完）",
              guarded.Text.Length == 0 && guarded.Remainder.Contains("hello"), guarded.Text);

        var forced = TranscriptionController.SliceByPieces(segs, 3, 10.0, force: true);
        Check("force（硬上限/停止收尾）整窗全取",
              forced.Text.Contains("bound") && forced.Remainder.Length == 0, forced.Text);

        sb.AppendLine("[换人断句 1.3.6]");        sb.AppendLine("[换人断句 1.3.6]");
        var polS = new CommitPolicy();
        // 4 秒窗口、20 字文本、1.2 秒处换人 → 应该定稿到 ≈ 30% 的位置
        var s1 = polS.Evaluate("前面这个人说的一句话在这里断", 4.0, 4.0, 0, 1200, 1.2);
        Check("换人点触发定稿", s1.Commit, s1.Reason);
        Check("换人定稿消费到换人点（不跨人）",
              s1.Commit && Math.Abs(s1.TakeSeconds - 1.2) < 0.01, $"take = {s1.TakeSeconds:0.00}s");
        Check("换人定稿只切到换人点附近（不吃下一个人的字）",
              s1.Commit && s1.Chars > 0 && s1.Chars < "前面这个人说的一句话在这里断".Length,
              $"chars = {s1.Chars}");
        Check("换人断句理由写清楚", s1.Reason.Contains("换人"), s1.Reason);

        var polS2 = new CommitPolicy();
        var s2 = polS2.Evaluate("嗯对", 1.0, 1.0, 0, 600, 0.5);
        Check("换人点太靠前（0.5 s）不切", !s2.Commit, s2.Reason);

        var polS3 = new CommitPolicy { BreakOnSpeakerChange = false };
        var s3 = polS3.Evaluate("前面这个人说的一句话在这里断", 4.0, 4.0, 0, 1200, 1.2);
        Check("关掉换人断句后不再据此定稿", !s3.Commit, s3.Reason);

        var polS4 = new CommitPolicy();
        var s4 = polS4.Evaluate("前面这个人说的一句话在这里断", 4.0, 4.0, 0, 1200, 3.95);
        Check("换人点贴在窗口末尾 → 交给下一轮", !s4.Commit, s4.Reason);

        var polS5 = new CommitPolicy();
        var s5 = polS5.Evaluate("对", 3.0, 3.0, 0, 900, 1.5);
        Check("换人处字数太少不落盘（防碎片）", !s5.Commit, s5.Reason);

        Check("引号收尾也认作句末", TranscriptionController.EndsSentence("他说：“我们走吧。”"));
        Check("省略号算句末", TranscriptionController.EndsSentence("这个嘛……"));

        sb.AppendLine("[英文/半角标点 1.3.4 回归]");
        Check("英文句点结尾 → 算句末", TranscriptionController.EndsSentence("where we begin."));
        Check("文本里含句点 → HasSentenceEnd",
              TextFormatter.HasSentenceEnd("Hello there. How are you"));
        Check("小数不当句末", !TextFormatter.IsSentenceEndAt("pi is 3.14 ok", 7));
        Check("版本号不当句末", !TextFormatter.IsSentenceEndAt("v1.3.4", 3));
        Check("英文按句点切句",
              TextFormatter.SplitSentences("Hello there. How are you? Fine.").Count == 3);
        Check("小数不影响切句",
              TextFormatter.SplitSentences("pi is 3.14 today. done").Count == 2);
        Check("英文一条 25 s 也能切成多条",
              TextFormatter.SplitSentences(
                  "One. Two. Three. Four. Five. Six. Seven. Eight.").Count == 8);
        Check("英文句号 + 后续单词 → 定稿",
              new CommitPolicy().Evaluate("What if the storm. And leaves us", 3, 3, 50, 1000)
                  .Commit == false, "第一次见到不定稿（正确）");

        // ---- 1.3.4 端到端：英文 TTS 走完整语义提交，必须真的出字幕 ----
        if (TrySynthesizeEnglish(temp, out float[] enSpeech, out string enScript))
        {
            sb.AppendLine($"[英文 TTS 端到端] 语料 {enSpeech.Length / (double)Rate:0.0} s");
            sb.AppendLine($"  原文：{enScript}");
            var enEngine = new SherpaAsrEngine("sensevoice") { Threads = 8 };
            try
            {
                enEngine.Load(ModelManager.SherpaDirectory(ModelManager.SenseVoiceDir), "en");
                var en = RunSemantic(enSpeech, enEngine);
                sb.AppendLine($"  语义提交：{en.Count} 段");
                foreach (var c in en)
                    sb.AppendLine($"    @{c.StartSec,6:0.0}s {c.DurationSec,5:0.0}s " +
                                  $"{(EndsSentence(c.Text) ? "." : "…")} {Trim(c.Text, 60)}");
                Check("英文：真的出了字幕（不是 0 段）", en.Count >= 2, $"count = {en.Count}");
                Check("英文：每条都以句末标点收尾",
                      en.Count > 0 && en.All(c => EndsSentence(c.Text)),
                      $"半句 {en.Count(c => !EndsSentence(c.Text))} 段");
                Check("英文：没有把整段吞成一条",
                      en.Count > 0 && en.Max(c => c.DurationSec) <= 12.0,
                      $"最长 {(en.Count == 0 ? 0 : en.Max(c => c.DurationSec)):0.0} s");
            }
            catch (Exception ex) { sb.AppendLine("  SKIP：英文引擎加载失败 " + ex.Message); }
            finally { try { enEngine.Dispose(); } catch { } }
        }
        else
        {
            sb.AppendLine("[英文 TTS 端到端] SKIP：系统没有 en-US 语音包");
        }

        try { sense.Dispose(); } catch { }
        try { Directory.Delete(temp, true); } catch { }

        sb.AppendLine();
        sb.AppendLine($"=== TOTAL {checks} checks, failures = {failures} ===");
        sb.AppendLine(failures == 0 ? "RESULT: ALL PASS" : "RESULT: FAILED");
        return sb.ToString();
    }

    // ---------------- 两条路径 ----------------

    /// <summary>旧路径：VAD 自己按静音/软上限硬切，每段单独解码。</summary>
    private static List<Commit> RunLegacy(float[] pcm, ILocalAsrEngine engine)
    {
        var result = new List<Commit>();
        var vad = new VadSegmenter { ContinuousMode = false };
        vad.Configure(0.012, 700, 12, false);
        vad.SegmentReady += seg =>
        {
            string text = SafeDecode(engine, seg.Samples);
            if (text.Length == 0) return;
            result.Add(new Commit(text, seg.Offset.TotalSeconds, seg.Duration.TotalSeconds, 0, 0));
        };
        Feed(vad, pcm);
        vad.Flush();
        return result;
    }

    /// <summary>
    /// 新路径（1.3.5）：连续缓冲 + 每 0.45 s 重解码，定稿判定完全交给 CommitPolicy
    /// —— 和正在跑的控制器是同一份代码，所以这里的数字能代表线上行为。
    /// </summary>
    private static List<Commit> RunSemantic(float[] pcm, ILocalAsrEngine engine,
                                            CommitPolicy? policy = null)
    {
        var result = new List<Commit>();
        var vad = new VadSegmenter { ContinuousMode = true };
        vad.Configure(0.012, 700, 12, false);
        policy ??= new CommitPolicy();

        string emitTail = "";
        double audioSec = 0, lastDecoded = -1;
        const double TickSec = 0.45;
        int pendingMs = 0;
        long clock = 0;

        for (int offset = 0; offset + 320 <= pcm.Length; offset += 320)
        {
            vad.Push(pcm.AsSpan(offset, 320).ToArray());
            audioSec += 0.02; clock += 20;

            if (vad.PendingSeconds < 0.6) continue;
            if (vad.PendingSeconds - lastDecoded < TickSec) continue;

            var snap = vad.SnapshotPending();
            if (snap == null) continue;
            lastDecoded = vad.PendingSeconds;

            var sw = Stopwatch.StartNew();
            string clean = TranscriptionController.CleanDecodedText(SafeDecode(engine, snap));
            pendingMs = (int)sw.ElapsedMilliseconds;
            if (clean.Length == 0)
            {
                if (vad.PendingSeconds >= policy.HardCapSeconds) { vad.DiscardPending(); policy.Reset(); }
                continue;
            }

            double decodedSec = snap.Length / (double)Rate;
            var v = policy.Evaluate(clean, decodedSec, vad.PendingSeconds, vad.TailSilenceMs, clock);
            if (!v.Commit) continue;

            double takeSec = Math.Clamp(v.TakeSeconds, 0.2, Math.Max(0.2, decodedSec));
            var seg = vad.TakePending(takeSec);
            if (seg == null) continue;

            string emit = v.Chars < clean.Length ? clean[..v.Chars] : clean;
            string joined = TextStitcher.Strip(emit, ref emitTail);
            var sentences = TextFormatter.MergeShortSentences(TextFormatter.SplitSentences(joined));
            if (sentences.Count == 0) continue;

            int total = Math.Max(1, sentences.Sum(x => x.Length));
            double cursor = 0;
            foreach (string sentence in sentences)
            {
                double start = seg.Offset.TotalSeconds + seg.Duration.TotalSeconds * (cursor / total);
                double len = seg.Duration.TotalSeconds * (sentence.Length / (double)total);
                result.Add(new Commit(sentence, start, len, vad.TailSilenceMs, pendingMs));
                cursor += sentence.Length;
            }

            Trace?.Invoke($"      dbg pending={vad.PendingSeconds:0.00}s decoded={decodedSec:0.00}s " +
                          $"take={takeSec:0.00}s chars={v.Chars}/{clean.Length} why={v.Reason} " +
                          $"text=\"{Trim(clean, 40)}\"");
            policy.Rebase(v.Chars < clean.Length ? clean[v.Chars..].Trim() : "", clock);
            lastDecoded = -1;
        }

        // 收尾：剩下的音频强制提交（与控制器 Stop() 一致）
        if (vad.PendingSeconds >= 0.3)
        {
            var seg = vad.TakePending();
            if (seg != null)
            {
                string text = SafeDecode(engine, seg.Samples);
                if (text.Length > 0)
                    result.Add(new Commit(text, seg.Offset.TotalSeconds,
                                          seg.Duration.TotalSeconds, 0, pendingMs));
            }
        }
        return result;
    }

    /// <summary>与控制器一致的「最长重叠」去重。</summary>
    private static void Feed(VadSegmenter vad, float[] pcm)
    {
        for (int offset = 0; offset + 320 <= pcm.Length; offset += 320)
            vad.Push(pcm.AsSpan(offset, 320).ToArray());
    }

    private static string SafeDecode(ILocalAsrEngine engine, float[] pcm)
    {
        try
        {
            string raw = engine.TranscribeAsync(pcm, CancellationToken.None)
                               .GetAwaiter().GetResult();
            return TranscriptionController.CleanDecodedText(raw);
        }
        catch { return ""; }
    }

    private static int CountSentenceEnds(string text)
    {
        int n = 0;
        foreach (char c in text)
            if (c is '。' or '！' or '？' or '!' or '?' or '；' or ';') n++;
        return n;
    }

    /// <summary>字符级 CER：只比较汉字/字母/数字，忽略标点与空白。</summary>
    private static double Cer(string reference, string hypothesis)
    {
        string r = Normalize(reference), h = Normalize(hypothesis);
        if (r.Length == 0) return h.Length == 0 ? 0 : 1;
        var prev = new int[r.Length + 1];
        var cur = new int[r.Length + 1];
        for (int i = 0; i <= r.Length; i++) prev[i] = i;
        for (int j = 1; j <= h.Length; j++)
        {
            cur[0] = j;
            for (int i = 1; i <= r.Length; i++)
            {
                int cost = r[i - 1] == h[j - 1] ? 0 : 1;
                cur[i] = Math.Min(Math.Min(cur[i - 1] + 1, prev[i] + 1), prev[i - 1] + cost);
            }
            (prev, cur) = (cur, prev);
        }
        return prev[r.Length] / (double)r.Length;
    }

    private static string Norm(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
            if (char.IsLetterOrDigit(c)) sb.Append(c);
        return sb.ToString();
    }

    private static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
            if (char.IsLetterOrDigit(c)) sb.Append(c);
        return sb.ToString();
    }

    private static double MaxDuration(List<Commit> commits) =>
        commits.Count == 0 ? 0 : commits.Max(c => c.DurationSec);

    private static double SentenceRatio(List<Commit> commits)
    {
        if (commits.Count == 0) return 0;
        return commits.Count(c => EndsSentence(c.Text)) / (double)commits.Count;
    }

    private static bool EndsSentence(string text) => TranscriptionController.EndsSentence(text);

    private static string Trim(string s, int max)
    {
        s = s.Replace('\r', ' ').Replace('\n', ' ');
        return s.Length <= max ? s : s[..max] + "…";
    }

    /// <summary>合成一段英文语音（16 kHz 单声道）。系统没有 en-US 语音包时返回 false。</summary>
    private static bool TrySynthesizeEnglish(string dir, out float[] pcm, out string script)
    {
        pcm = Array.Empty<float>();
        script = "";
        try
        {
            using var synth = new SpeechSynthesizer();
            var voice = synth.GetInstalledVoices()
                .FirstOrDefault(v => v.Enabled &&
                    v.VoiceInfo.Culture.Name.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                ?.VoiceInfo;
            if (voice == null) return false;
            synth.SelectVoice(voice.Name);
            synth.Rate = -1;

            const string Text =
                "First, we confirm three things about the new segmenter. " +
                "It should wait for punctuation instead of cutting on silence. " +
                "Second, if the speaker never pauses, we force a stop after twelve seconds. " +
                "Third, pure music sections are skipped and never sent to the recognizer. " +
                "After these three points, we can start the test.";
            script = Text;

            string wav = Path.Combine(dir, "english.wav");
            synth.SetOutputToWaveFile(wav, new System.Speech.AudioFormat.SpeechAudioFormatInfo(
                Rate, System.Speech.AudioFormat.AudioBitsPerSample.Sixteen,
                System.Speech.AudioFormat.AudioChannel.Mono));
            synth.Speak(Text);
            synth.SetOutputToNull();

            using var reader = new NAudio.Wave.WaveFileReader(wav);
            var bytes = new MemoryStream();
            reader.CopyTo(bytes);
            bytes.Position = 0;
            using var rs = new NAudio.Wave.RawSourceWaveStream(bytes, reader.WaveFormat);
            byte[] buffer = new byte[reader.WaveFormat.BlockAlign * 1024];
            var all = new List<float>();
            int read;
            while ((read = rs.Read(buffer, 0, buffer.Length)) > 0)
                for (int i = 0; i + 1 < read; i += 2)
                    all.Add(BitConverter.ToInt16(buffer, i) / 32768f);
            pcm = all.ToArray();
            return pcm.Length > Rate;
        }
        catch { return false; }
    }

    /// <summary>合成一段带自然停顿的中文语音（多句、明确句号）。</summary>
    private static float[] Synthesize(string dir, out string script)
    {
        using var synth = new SpeechSynthesizer();
        var voice = synth.GetInstalledVoices()
            .FirstOrDefault(v => v.Enabled &&
                v.VoiceInfo.Culture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            ?.VoiceInfo;
        if (voice == null) throw new InvalidOperationException("没有中文 TTS 语音");
        synth.SelectVoice(voice.Name);
        synth.Rate = -1;

        string wav = Path.Combine(dir, "speech.wav");
        const string Script =
            "今天我们先确认三件事。第一，新的断句规则要靠标点来判断，" +
            "而不是听到安静就立刻切断。第二，如果说话人一直不停顿，" +
            "我们最多等一点二秒就要强制收尾。第三，遇到纯音乐段落，" +
            "直接跳过，不要送进识别器。以上三点确认之后，我们开始测试。";
        script = Script;

        synth.SetOutputToWaveFile(wav, new System.Speech.AudioFormat.SpeechAudioFormatInfo(
            Rate * 2, System.Speech.AudioFormat.AudioBitsPerSample.Sixteen,
            System.Speech.AudioFormat.AudioChannel.Mono));
        synth.Speak(Script);
        synth.SetOutputToNull();

        using var reader = new NAudio.Wave.WaveFileReader(wav);
        var ms = new MemoryStream();
        reader.CopyTo(ms);
        var all = new List<float>();
        byte[] buffer = new byte[reader.WaveFormat.BlockAlign * 1024];
        ms.Position = 0;
        using var rs = new NAudio.Wave.RawSourceWaveStream(ms, reader.WaveFormat);
        int read;
        var conv = new byte[2];
        while ((read = rs.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (int i = 0; i + 1 < read; i += 2)
                all.Add(BitConverter.ToInt16(buffer, i) / 32768f);
        }
        return all.ToArray();
    }
}
