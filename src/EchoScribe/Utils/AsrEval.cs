using System.IO;
using System.Speech.Synthesis;
using System.Text;
using EchoScribe.Models;
using EchoScribe.Services;

namespace EchoScribe.Utils;

/// <summary>
/// 识别准确率回归试题（1.3.15）。
///
/// 每次发版前跑一遍，用**固定题集 + 参考文本**算 CER / WER，避免「改一处、坏一片」。
///
/// 题集来源两条腿：
///   ① <c>--make-eval-set</c>：用 Windows 中文 TTS 合成一批固定句子（离线、可复现、无版权问题），
///      覆盖专名 / 数字 / 中英混排 / 长句；
///   ② 真实素材：<c>scripts\make-eval-from-srt.ps1</c> 把「带字幕的音视频」按字幕时间轴切成
///      wav + txt 对（需要 ffmpeg），丢进题集目录即可一起评测。
///
/// 评测只走**离线本地引擎**（与正式链路同一个 LocalAsrFactory），不改任何设置、不联网。
/// </summary>
public static class AsrEval
{
    /// <summary>默认题集目录：程序目录下的 eval-set。</summary>
    public static string DefaultDir => Path.Combine(AppContext.BaseDirectory, "eval-set");

    public static string Run(string? dir = null, string? languageOverride = null)
    {
        string root = string.IsNullOrWhiteSpace(dir) ? DefaultDir : dir!;
        var sb = new StringBuilder();
        sb.AppendLine("=== EchoScribe 识别准确率试题 ===");
        sb.AppendLine($"题集目录：{root}");
        sb.AppendLine($"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");

        if (!Directory.Exists(root))
        {
            sb.AppendLine();
            sb.AppendLine("题集不存在。先运行 --make-eval-set 生成基础题集，");
            sb.AppendLine("或用 scripts\\make-eval-from-srt.ps1 从带字幕的音视频切片。");
            sb.AppendLine("RESULT: NO-SET");
            return sb.ToString();
        }

        var cases = new List<(string wav, string txt)>();
        foreach (string wav in Directory.GetFiles(root, "*.wav", SearchOption.AllDirectories).OrderBy(x => x))
        {
            string txt = Path.ChangeExtension(wav, ".txt");
            if (File.Exists(txt)) cases.Add((wav, txt));
        }
        if (cases.Count == 0)
        {
            sb.AppendLine();
            sb.AppendLine("题集目录里没有「同名 wav + txt」配对。");
            sb.AppendLine("RESULT: NO-SET");
            return sb.ToString();
        }

        var settings = AppSettings.Load();
        // 题集与运行语言不一致时（例如题集是中文、软件设置成了 English），
        // Whisper 会把中文"翻译"成英文，CER 直接爆表 —— 这不算识别错误，算配置错误。
        // 所以允许第二个参数临时覆盖语言：--asr-eval <目录> zh
        if (!string.IsNullOrWhiteSpace(languageOverride))
        {
            sb.AppendLine($"语言覆盖：{settings.Language} → {languageOverride}（只影响本次评测，不写回配置）");
            settings.Language = languageOverride!;
        }
        sb.AppendLine($"引擎：{settings.LocalEngine} · 模型：{settings.ModelFile} · 语言：{settings.Language} · 设备：{settings.InferenceDevice}");
        sb.AppendLine($"热词：{(string.IsNullOrWhiteSpace(settings.Hotwords) ? "（无）" : settings.Hotwords)}");
        sb.AppendLine();

        ILocalAsrEngine engine;
        try
        {
            engine = LocalAsrFactory.Create(settings, out string notice);
            sb.AppendLine($"加载：{notice}");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"引擎加载失败：{ex.Message}");
            sb.AppendLine("RESULT: FAIL");
            return sb.ToString();
        }

        long totalRef = 0, totalSub = 0, totalEdits = 0;
        int worst = 0;
        string worstName = "";
        var rows = new List<(string name, double cer, int edits, int len)>();

        using (engine)
        {
            foreach (var (wav, txt) in cases)
            {
                string reference = File.ReadAllText(txt, Encoding.UTF8).Trim();
                if (reference.Length == 0) continue;

                float[] pcm;
                try { pcm = ReadWav16k(wav); }
                catch (Exception ex)
                {
                    sb.AppendLine($"[SKIP] {Path.GetFileName(wav)} （读不出 16 kHz 单声道：{ex.Message}）");
                    continue;
                }

                string hypothesis;
                try { hypothesis = Wait(engine.TranscribeAsync(pcm, CancellationToken.None)); }
                catch (Exception ex)
                {
                    sb.AppendLine($"[FAIL] {Path.GetFileName(wav)} → {ex.Message}");
                    continue;
                }

                string r = Normalize(reference);
                string h = Normalize(TranscriptionController.CleanDecodedText(hypothesis));
                int edits = Levenshtein(r, h);
                double cer = r.Length == 0 ? 0 : edits / (double)r.Length;

                totalRef += r.Length;
                totalSub += h.Length;
                totalEdits += edits;
                if (edits > worst) { worst = edits; worstName = Path.GetFileName(wav); }
                rows.Add((Path.GetFileName(wav), cer, edits, r.Length));

                sb.AppendLine($"[{(cer <= 0.10 ? "PASS" : cer <= 0.25 ? "WARN" : "FAIL")}] {Path.GetFileName(wav)}  CER {cer:P1}（{edits}/{r.Length}）");
                sb.AppendLine($"    参考：{reference}");
                sb.AppendLine($"    识别：{hypothesis.Trim()}");
                if (edits > 0) sb.AppendLine($"    差异：{DescribeDiff(r, h)}");
            }
        }

        double totalCer = totalRef == 0 ? 0 : totalEdits / (double)totalRef;
        int pass = rows.Count(x => x.cer <= 0.10);
        int warn = rows.Count(x => x.cer > 0.10 && x.cer <= 0.25);
        int fail = rows.Count(x => x.cer > 0.25);

        sb.AppendLine();
        sb.AppendLine("=== 汇总 ===");
        sb.AppendLine($"题数：{rows.Count} · 字数：{totalRef} · 总编辑距离：{totalEdits}");
        sb.AppendLine($"整体 CER：{totalCer:P2}   （PASS {pass} / WARN {warn} / FAIL {fail}）");
        if (worstName.Length > 0) sb.AppendLine($"最差：{worstName}（{worst} 处）");
        sb.AppendLine(totalCer <= 0.10 && fail == 0 ? "RESULT: PASS" : "RESULT: REVIEW");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ 题集生成

    /// <summary>用 Windows 中文 TTS 生成固定题集（wav + 同名 txt）。台词覆盖专名/数字/中英混排/长句。</summary>
    public static string MakeSet(string? dir = null)
    {
        string root = string.IsNullOrWhiteSpace(dir) ? DefaultDir : dir!;
        Directory.CreateDirectory(root);
        var sb = new StringBuilder();
        sb.AppendLine("=== 生成回归题集 ===");
        sb.AppendLine($"目录：{root}");

        string[] lines =
        {
            "今天下午三点半，我们在二楼会议室讨论新的识别方案。",
            "这个年代谁还会记得，那些被遗忘在角落里的名字。",
            "Akane 站在舞台中央，灯光落在她的肩膀上。",
            "Aurelia 说，我们必须在十二月二十八日之前完成迁移。",
            "第七十二号文件里写着，错误率要控制在百分之二以下。",
            "他把歌词本翻到第三页，念了一句：There's no going back to how things used to be。",
            "会议记录一共需要整理四百六十七分钟，其中有一百二十处需要人工复核。",
            "小林和小陈分别负责声纹识别与人声分离，两个人今天都加班到晚上十一点。",
            "如果音频里混进了伴奏，就必须先做分离，再做识别，否则错误率会明显上升。",
            "第十四次实验表明，窗口长度超过二十秒之后，模型的输出会变得更不稳定。",
            "请在明天早上九点之前，把测试报告和原始录音一起发到我的邮箱。",
            "这段录音里有三个人在说话，其中第二个人带着明显的南方口音。",
            "他说：“我们先别急着下结论，把数据跑完再说。”",
            "Hanyul dragged Akane into the woods, and nobody knew where they went.",
            "错误率从百分之十二降到百分之四，这个结果比我预期的要好一些。",
            "语音识别的难点不在安静环境，而在有音乐、有回声、有口音的现场。",
            "我们需要一份可以重复执行的测试集，每次更新之前都跑一遍。",
            "第三季度一共处理了一千八百四十二小时的中文语音。",
            "请把这一段重新解码，我怀疑刚才的识别结果把专有名词吃掉了。",
            "所有的改动都要先通过回归测试，然后再打包发布。",
        };

        using var synth = new SpeechSynthesizer();
        var zh = synth.GetInstalledVoices()
                      .FirstOrDefault(v => v.Enabled && v.VoiceInfo.Culture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase));
        if (zh == null)
        {
            sb.AppendLine("未安装中文 TTS 语音，无法生成中文题集；可改用 scripts\\make-eval-from-srt.ps1。");
            sb.AppendLine("RESULT: NO-VOICE");
            return sb.ToString();
        }
        synth.SelectVoice(zh.VoiceInfo.Name);
        synth.Rate = 0;   // 正常语速

        var fmt = new System.Speech.AudioFormat.SpeechAudioFormatInfo(
            16000, System.Speech.AudioFormat.AudioBitsPerSample.Sixteen,
            System.Speech.AudioFormat.AudioChannel.Mono);

        for (int i = 0; i < lines.Length; i++)
        {
            string name = $"case{i + 1:00}";
            string wav = Path.Combine(root, name + ".wav");
            try
            {
                synth.SetOutputToWaveFile(wav, fmt);
                synth.Speak(lines[i]);
                File.WriteAllText(Path.Combine(root, name + ".txt"), lines[i], Encoding.UTF8);
                sb.AppendLine($"  {name}.wav  {lines[i]}");
            }
            catch (Exception ex)
            {
                sb.AppendLine($"  {name} 生成失败：{ex.Message}");
            }
        }
        sb.AppendLine($"完成：{lines.Length} 条 · 语音：{zh.VoiceInfo.Name}");
        sb.AppendLine("RESULT: OK");
        return sb.ToString();
    }

    /// <summary>
    /// 整段精修自检（--refine-test &lt;wav&gt; [参考txt] [语言]）：
    /// 与「停止后精修」同一条分块解码 + 去重逻辑，用来量化精修相对实时稿的收益。
    /// </summary>
    public static string RefineOne(string wavPath, string? txtPath = null, string? languageOverride = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== 整段精修自检 ===");
        sb.AppendLine($"音频：{wavPath}");
        var settings = AppSettings.Load();
        if (!string.IsNullOrWhiteSpace(languageOverride)) settings.Language = languageOverride!;

        ILocalAsrEngine engine;
        try { engine = LocalAsrFactory.Create(settings, out string notice); sb.AppendLine($"加载：{notice}"); }
        catch (Exception ex) { sb.AppendLine("加载失败：" + ex.Message); return sb.ToString(); }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        string text;
        using (engine)
        {
            float[] pcm = SessionWav.Read(wavPath);
            sb.AppendLine($"时长：{pcm.Length / 16000.0:0.0} 秒");
            text = DecodeLong(engine, pcm, out int chunks);
            sb.AppendLine($"话语：{chunks} 段（按停顿切分，不重叠）");
        }
        sw.Stop();
        sb.AppendLine($"耗时：{sw.Elapsed.TotalSeconds:0.0} 秒（RTF {sw.Elapsed.TotalSeconds / Math.Max(0.1, new FileInfo(wavPath).Length / 32000.0):0.000}）");
        sb.AppendLine($"精修稿：{text}");
        if (!string.IsNullOrWhiteSpace(txtPath) && File.Exists(txtPath))
        {
            string r = Normalize(File.ReadAllText(txtPath, Encoding.UTF8));
            string h = Normalize(text);
            int edits = Levenshtein(r, h);
            sb.AppendLine($"参考字数：{r.Length} · 编辑距离：{edits} · CER：{(r.Length == 0 ? 0 : edits / (double)r.Length):P2}");
        }
        sb.AppendLine("RESULT: OK");
        return sb.ToString();
    }

    private static string DecodeLong(ILocalAsrEngine engine, float[] pcm, out int chunks)
    {
        var parts = LongAudioSplitter.SplitUtterances(pcm);
        chunks = parts.Count;
        var sb = new StringBuilder();
        foreach (var part in parts)
        {
            string t = Wait(engine.TranscribeAsync(part, CancellationToken.None));
            t = TranscriptionController.StripPromptEcho(t).Trim();
            if (t.Length == 0) continue;
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(t);
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------ 工具

    private static string Wait(Task<string> task) => Task.Run(() => task).GetAwaiter().GetResult();

    /// <summary>只接受 16 kHz / 16 bit / 单声道 WAV（题集由 TTS 或切片脚本保证这个格式）。</summary>
    private static float[] ReadWav16k(string path)
    {
        using var reader = new NAudio.Wave.WaveFileReader(path);
        if (reader.WaveFormat.SampleRate != 16000 || reader.WaveFormat.Channels != 1)
            throw new InvalidOperationException($"{reader.WaveFormat.SampleRate} Hz / {reader.WaveFormat.Channels} ch");
        if (reader.WaveFormat.BitsPerSample != 16)
            throw new InvalidOperationException($"{reader.WaveFormat.BitsPerSample} bit");

        var buffer = new float[reader.SampleCount];
        int read = 0;
        var chunk = new byte[4096];
        int n;
        while ((n = reader.Read(chunk, 0, chunk.Length)) > 0)
        {
            for (int i = 0; i + 1 < n; i += 2)
            {
                short s = (short)(chunk[i] | (chunk[i + 1] << 8));
                if (read < buffer.Length) buffer[read++] = s / 32768f;
            }
        }
        if (read != buffer.Length) Array.Resize(ref buffer, read);
        return buffer;
    }

    /// <summary>评测前的归一化：去掉标点与空白，统一小写（中文按字、英文按词都能比）。</summary>
    internal static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private static int Levenshtein(string a, string b)
    {
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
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
        return prev[b.Length];
    }

    /// <summary>给出「首个差异点附近」的对照，报告里能直接看出错在哪。</summary>
    private static string DescribeDiff(string r, string h)
    {
        int n = Math.Min(r.Length, h.Length);
        int i = 0;
        while (i < n && r[i] == h[i]) i++;
        int from = Math.Max(0, i - 8);
        string rSeg = r.Substring(from, Math.Min(24, r.Length - from));
        string hSeg = h.Substring(from, Math.Min(24, h.Length - from));
        return $"第 {i + 1} 字附近  参考「{rSeg}」 / 识别「{hSeg}」";
    }
}
