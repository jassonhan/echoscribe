using System.IO;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Text;
using EchoScribe.Services;
using NAudio.Wave;

namespace EchoScribe.Utils;

/// <summary>
/// 声纹功能客观回归：在完全隔离的临时目录里跑，绝不读写用户真实人物档案。
/// 验证后端加载、同一人归并、不同人区分、段内二次切分、样本落盘、
/// 重命名 / 头像 / 合并 / 按样本拆分。
/// </summary>
public static class SpeakerTest
{
    private const int Rate = 16000;
    private static readonly StringBuilder Sb = new();
    private static string ReportPath => Path.Combine(AppContext.BaseDirectory, "speaker-test.txt");

    private static void Log(string line)
    {
        Sb.AppendLine(line);
        try { File.WriteAllText(ReportPath, Sb.ToString(), Encoding.UTF8); } catch { }
    }

    public static string Run()
    {
        Sb.Clear();
        Log("=== EchoScribe Speaker Diarization Regression ===");
        Log($"Time : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");

        string root = Path.Combine(Path.GetTempPath(), "echoscribe_spk_" + Guid.NewGuid().ToString("N"));
        var tempFiles = new List<string>();
        int passed = 0, total = 0;

        void Check(string name, bool ok, string detail)
        {
            total++;
            if (ok) passed++;
            Log($"  {(ok ? "PASS" : "FAIL"),-4} {name,-28} {detail}");
        }

        try
        {
            Directory.CreateDirectory(root);
            var svc = SpeakerService.CreateIsolated(root);
            var embedder = svc.Embedder;      // 首次访问会加载声纹模型
            Log($"Backend : {embedder.BackendName}");
            Log($"Dim     : {embedder.Dim}, IsNeural={embedder.IsNeural}");
            Log($"Model   : {SpeakerEmbedderFactory.ModelPath}");
            Log($"Store   : {root} (isolated)");

            using var synth = new SpeechSynthesizer();
            var voices = synth.GetInstalledVoices().Where(v => v.Enabled)
                .Select(v => v.VoiceInfo).ToList();
            Log($"TTS voices: {voices.Count}");
            foreach (var v in voices.Take(4)) Log($"  - {v.Name} / {v.Culture.Name}");
            if (voices.Count == 0)
            {
                Log("SPEAKER TEST FAIL: 系统没有可用的语音合成引擎");
                return Sb.ToString();
            }

            var voiceA = voices.FirstOrDefault(v =>
                v.Culture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) ?? voices[0];
            var voiceB = voices.FirstOrDefault(v => v.Name != voiceA.Name) ?? voiceA;
            bool sameVoice = voiceA.Name == voiceB.Name;
            Log($"Voice A : {voiceA.Name}    Voice B: {voiceB.Name} (same={sameVoice})");

            string[] textsA =
            {
                "今天天气很好，我们一起去公园散步。",
                "请把这段文字转写出来，并加上标点。",
                "会议定在下午三点，别忘了准备材料。",
                "系统声音回环采集已经正常工作。"
            };
            // 系统里的第二个语音常常是 en-US（如 Microsoft Zira），喂中文会合成出
            // 0 字节音频，导致「异人区分」变成零向量造成的假 PASS。按语音语言选文本。
            string[] textsB = sameVoice ||
                voiceB.Culture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                ? textsA
                : new[]
                {
                    "The weather is nice today, so let us go for a walk in the park.",
                    "Please transcribe this passage and add the punctuation marks.",
                    "The meeting is at three this afternoon, so please prepare the documents.",
                    "Loopback audio capture from the system is now working correctly."
                };

            float[] a1 = Synth(synth, voiceA, textsA[0], 0, root, tempFiles);
            float[] a2 = Synth(synth, voiceA, textsA[1], 0, root, tempFiles);
            float[] b1 = Synth(synth, voiceB, textsB[2], sameVoice ? -28 : 0, root, tempFiles);
            float[] b2 = Synth(synth, voiceB, textsB[3], sameVoice ? -28 : 0, root, tempFiles);
            Log($"[WAV] a1={a1.Length / (double)Rate:0.00}s a2={a2.Length / (double)Rate:0.00}s " +
                $"b1={b1.Length / (double)Rate:0.00}s b2={b2.Length / (double)Rate:0.00}s");

            // ---- 1. 同人归并 / 异人区分 ----
            var mA = svc.Identify(a1, DateTime.Now);
            var mA2 = svc.Identify(a2, DateTime.Now);
            var mB = svc.Identify(b1, DateTime.Now);
            double sameScore = SpeakerMath.Cosine(mA.Embedding, mA2.Embedding);
            double diffScore = SpeakerMath.Cosine(mA.Embedding, mB.Embedding);
            Log($"");
            Log("[Embedding similarity]");
            Log($"  same-speaker cosine = {sameScore:0.000} (threshold {svc.MatchThreshold:0.00})");
            Log($"  cross-speaker cosine = {diffScore:0.000}");
            Check("同一人两段归并", mA.Id == mA2.Id, $"{mA.Id[..8]} vs {mA2.Id[..8]}");
            Check("不同人区分开", mA.Id != mB.Id, $"{mA.Id[..8]} vs {mB.Id[..8]}");
            Check("同人相似度高于异人", sameScore > diffScore,
                $"{sameScore:0.000} > {diffScore:0.000}");

            // ---- 1b. 声纹提取失败（零向量）不能凭空造出垃圾人物 / 静音样本 ----
            int beforeZero = svc.Count;
            var zeroMatch = svc.Identify(new float[Rate / 10], DateTime.Now,
                new float[embedder.Dim]);
            Check("提取失败不新建人物", svc.Count == beforeZero,
                $"count {beforeZero} -> {svc.Count}, fallbackId='{zeroMatch.Id}'");
            int wavBefore = Directory.Exists(svc.SamplesDirectory)
                ? Directory.GetFiles(svc.SamplesDirectory, "*.wav").Length : 0;
            svc.CommitSample(zeroMatch, new float[Rate / 10], "静音", "测试", DateTime.Now);
            int wavAfter = Directory.Exists(svc.SamplesDirectory)
                ? Directory.GetFiles(svc.SamplesDirectory, "*.wav").Length : 0;
            Check("失败段不写静音样本", wavAfter == wavBefore,
                $"wav {wavBefore} -> {wavAfter}");

            // ---- 1c. 幽灵人物：Identify 只建临时档案，不落盘、不计入可见人物 ----
            // 用户 1.3.0 截图里出现过「发言人 7 · 0 段发言 · 0 条样本」，
            // 根因是 Identify 提前 Save，ASR 判为幻觉/失败后永远没人 Commit。
            string ghostRoot = Path.Combine(root, "ghost");
            var ghost = SpeakerService.CreateIsolated(ghostRoot);
            var g1 = ghost.Identify(a1, DateTime.Now);
            Check("Identify 不产生可见人物", ghost.Count == 0, $"count = {ghost.Count}");
            Check("临时档案不出现在人物列表", ghost.Profiles.Count == 0,
                $"profiles = {ghost.Profiles.Count}");
            string ghostStore = Path.Combine(ghostRoot, "speakers.json");
            bool persistedGhost = File.Exists(ghostStore) &&
                                  File.ReadAllText(ghostStore).Contains(g1.Id);
            Check("临时档案不落盘", !persistedGhost, ghostStore);
            ghost.CommitSample(g1, a1, "第一句", "测试", DateTime.Now);
            Check("拿到样本后转为可见人物", ghost.Count == 1, $"count = {ghost.Count}");
            var ghostReload = SpeakerService.CreateIsolated(ghostRoot);
            Check("正式人物可持久化重载", ghostReload.Count == 1, $"count = {ghostReload.Count}");

            // 旧版已经落盘的幽灵人物必须在载入时被清掉
            string legacyRoot = Path.Combine(root, "legacy");
            Directory.CreateDirectory(legacyRoot);
            File.WriteAllText(Path.Combine(legacyRoot, "speakers.json"),
                "[{\"Id\":\"ghost7\",\"Name\":\"发言人 7\",\"SegmentCount\":0," +
                "\"Samples\":[],\"Centroid\":[]}]");
            var legacy = SpeakerService.CreateIsolated(legacyRoot);
            Check("旧版零证据档案载入时被清理",
                legacy.Count == 0 && legacy.PrunedGhosts == 1,
                $"count = {legacy.Count}, pruned = {legacy.PrunedGhosts}");

            // ---- 1d. 一首歌被切成十几个人：合并相似人物 ----
            // 用同一段音频造 3 个「重复档案」（绕过 Identify 的自动归并），
            // MergeSimilar 必须把它们收成 1 个，而不是留给用户手点。
            string dupRoot = Path.Combine(root, "dup");
            var dup = SpeakerService.CreateIsolated(dupRoot);
            for (int i = 0; i < 3; i++)
            {
                var p0 = dup.CreateEmpty("重复" + (i + 1));
                // CreateEmpty 返回档案本体；CommitSample 要的是「一次匹配结果」，
                // 这里手工构造一条指向该档案的 match，等于强行制造重复档案。
                var m0 = new SpeakerMatch(p0.Id, p0.Name, p0.ColorHex,
                    dup.Embedder.Extract(a1), Guid.NewGuid().ToString("N"));
                dup.CommitSample(m0, a1, "同一句", "测试", DateTime.Now);
            }
            Check("造出 3 个重复档案", dup.Count == 3, $"count = {dup.Count}");
            var merged = dup.MergeSimilar(0.62);
            Check("合并相似人物收成 1 个",
                dup.Count == 1 && merged.Count == 2,
                $"count = {dup.Count}, merged = {merged.Count}");
            Check("合并后段数累加", dup.Profiles[0].SegmentCount == 3,
                $"segments = {dup.Profiles[0].SegmentCount}");

            // 不同人不能被误合并
            string twoRoot = Path.Combine(root, "two_people");
            var twoPeople = SpeakerService.CreateIsolated(twoRoot);
            var dupA = twoPeople.CreateEmpty("甲");
            twoPeople.CommitSample(new SpeakerMatch(dupA.Id, dupA.Name, dupA.ColorHex,
                twoPeople.Embedder.Extract(a1), Guid.NewGuid().ToString("N")),
                a1, "第一句", "测试", DateTime.Now);
            // 注意：a1/a2 是同一个 TTS 声音的两句话（同一个人），必须用 b1 才是「不同的人」。
            var dupB = twoPeople.CreateEmpty("乙");
            twoPeople.CommitSample(new SpeakerMatch(dupB.Id, dupB.Name, dupB.ColorHex,
                twoPeople.Embedder.Extract(b1), Guid.NewGuid().ToString("N")),
                b1, "第二句", "测试", DateTime.Now);
            int beforeTwo = twoPeople.Count;
            var noneMerged = twoPeople.MergeSimilar(0.62);
            if (sameVoice)
            {
                Log($"  SKIP 不同的人不会被合并（本机只有一个 TTS 语音，b1 只是同一人的另一句）");
            }
            else
            {
                Check("不同的人不会被合并",
                    noneMerged.Count == 0 && twoPeople.Count == beforeTwo,
                    $"before = {beforeTwo}, merged = {noneMerged.Count}");
            }

            // ---- 2. 多人连在一起的段内二次切分 ----
            var joined = new List<float>();
            joined.AddRange(a1); joined.AddRange(new float[Rate / 4]);
            joined.AddRange(b1); joined.AddRange(new float[Rate / 4]);
            joined.AddRange(a2); joined.AddRange(new float[Rate / 4]);
            joined.AddRange(b2);
            var segment = new VadSegment(joined.ToArray(), TimeSpan.Zero,
                TimeSpan.FromSeconds(joined.Count / (double)Rate));
            Log($"");
            Log($"[Intra-segment diarization] joined = {joined.Count / (double)Rate:0.00}s");
            var diarizer = new SpeakerDiarizer(svc);
            var chunks = diarizer.Split(segment);
            var distinct = chunks.Select(c => c.SpeakerId).Distinct().Count();
            foreach (var c in chunks)
                Log($"  chunk {c.Offset.TotalSeconds:0.00}s +{c.Duration.TotalSeconds:0.00}s -> {c.SpeakerName} ({c.SpeakerId[..8]})");
            Check("段内切出多个子段", chunks.Count >= 2, $"chunks = {chunks.Count}");
            Check("子段归属到不同人物", distinct >= 2, $"distinct speakers = {distinct}");
            // 输入只构造了 2 个说话人；多出来的人说明短碎片被独立识别成了新人物
            Check("不误建多余人物", distinct <= 2, $"distinct speakers = {distinct} (输入仅 2 人)");
            Check("无过短碎片", chunks.All(c => c.Duration.TotalSeconds >= 1.9),
                $"min chunk = {(chunks.Count == 0 ? 0 : chunks.Min(c => c.Duration.TotalSeconds)):0.00}s");

            // ---- 3. 样本落盘与上限 ----
            Log($"");
            Log("[Samples & editor operations]");
            for (int i = 0; i < SpeakerService.MaxSamples + 3; i++)
            {
                var m = svc.Identify(a1, DateTime.Now);
                svc.CommitSample(m, a1, textsA[i % textsA.Length], "测试", DateTime.Now.AddSeconds(i));
            }
            var pa = svc.Profiles.FirstOrDefault(p => p.Id == mA.Id);
            int wavCount = Directory.Exists(svc.SamplesDirectory)
                ? Directory.GetFiles(svc.SamplesDirectory, "*.wav").Length : 0;
            Check("语音样本已写入 WAV", wavCount > 0, $"wav files = {wavCount}");
            Check("每人样本不超过 10 条", pa != null && pa.Samples.Count <= SpeakerService.MaxSamples,
                $"samples = {pa?.Samples.Count ?? -1}");

            // ---- 4. 重命名 / 颜色 / 头像 ----
            svc.Rename(mA.Id, "Jasson");
            svc.SetColor(mA.Id, "#F0856B");
            svc.SetNote(mA.Id, "会议主讲人");
            var renamed = svc.Profiles.First(p => p.Id == mA.Id);
            Check("重命名与备注", renamed.Name == "Jasson" && renamed.Note == "会议主讲人",
                $"name={renamed.Name}, note={renamed.Note}");

            string avatar = Path.Combine(root, "avatar.png");
            File.WriteAllBytes(avatar, Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIHWP4z8DwHwAFAAH/q842iQAAAABJRU5ErkJggg=="));
            bool avatarOk = svc.SetAvatar(mA.Id, avatar);
            Check("自定义头像", avatarOk && svc.Profiles.First(p => p.Id == mA.Id).HasCustomAvatar,
                $"avatarOk={avatarOk}");

            // ---- 5. 合并：把误拆成两个的同一人合回去 ----
            var extra = svc.CreateEmpty("误识别的副本");
            int before = svc.Count;
            var map = svc.Merge(new[] { extra.Id }, mA.Id);
            Check("合并人物", svc.Count == before - 1 && map.ContainsKey(extra.Id),
                $"{before} -> {svc.Count}");

            // ---- 6. 拆分：从样本里把被错误合并的另一人分离出来 ----
            var allSamples = svc.Profiles.First(p => p.Id == mA.Id).Samples;
            var picked = allSamples.Take(2).Select(s => s.Id).ToList();
            int beforeSplit = svc.Count;
            var (created, moved) = svc.Split(mA.Id, picked, "被分离的人");
            Check("按样本拆分人物",
                created != null && svc.Count == beforeSplit + 1 && moved.Count == picked.Count,
                $"moved={moved.Count}, created={created?.Name ?? "none"}");

            // ---- 7. 持久化重载 ----
            var reloaded = SpeakerService.CreateIsolated(root);
            Check("档案可持久化重载", reloaded.Count == svc.Count,
                $"reloaded={reloaded.Count} vs {svc.Count}");

            // ---- 8. 样本保真：48 kHz 落盘必须写成 48 kHz 头（1.3.6）----
            // 用户反馈「历史语音糊、BGM 像被清掉」，根因就是样本被存成 16 kHz。
            // 这里守住回归：写样本时传什么采样率，wav 头里就必须是什么。
            {
                var tone = new float[48000];
                for (int i = 0; i < tone.Length; i++)
                    tone[i] = (float)(0.2 * Math.Sin(2 * Math.PI * 440 * i / 48000.0));
                byte[] wav = Utils.WavEncoder.ToWavBytes(tone, 48000);
                int tagRate = wav.Length > 27 ? BitConverter.ToInt32(wav, 24) : 0;
                int byteRate = wav.Length > 31 ? BitConverter.ToInt32(wav, 28) : 0;
                Check("样本按设备原生采样率落盘（48 kHz）",
                    tagRate == 48000 && byteRate == 48000 * 2,
                    $"header={tagRate} Hz, byteRate={byteRate}");
            }

            Log("");
            Log($"Result: {passed}/{total} checks passed");
            Log(passed == total ? "SPEAKER TEST PASS" : "SPEAKER TEST FAIL");
        }
        catch (Exception ex)
        {
            Log("SPEAKER TEST FAIL: " + ex);
        }
        finally
        {
            foreach (string f in tempFiles)
            {
                try { if (File.Exists(f)) File.Delete(f); } catch { }
            }
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
        return Sb.ToString();
    }

    private static float[] Synth(SpeechSynthesizer synth, VoiceInfo voice, string text,
                                 int pitchPercent, string root, List<string> tempFiles)
    {
        string path = Path.Combine(root, "tts_" + Guid.NewGuid().ToString("N") + ".wav");
        tempFiles.Add(path);
        synth.SelectVoice(voice.Name);
        var fmt = new SpeechAudioFormatInfo(Rate, AudioBitsPerSample.Sixteen, AudioChannel.Mono);
        synth.SetOutputToWaveFile(path, fmt);
        try
        {
            if (pitchPercent != 0)
            {
                string sign = pitchPercent > 0 ? "+" : "";
                string ssml = "<speak version=\"1.0\" xmlns=\"http://www.w3.org/2001/10/Synthesis\" xml:lang=\"" +
                              voice.Culture.Name + "\"><prosody pitch=\"" + sign + pitchPercent +
                              "%\">" + text + "</prosody></speak>";
                synth.SpeakSsml(ssml);
            }
            else synth.Speak(text);
        }
        finally { synth.SetOutputToNull(); }

        var samples = new List<float>();
        using (var reader = new AudioFileReader(path))
        {
            var buffer = new float[4096];
            int read;
            while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
                for (int i = 0; i < read; i++) samples.Add(buffer[i]);
        }
        // 空音频会让 embedding 退化为零向量，进而伪造「不同人」的判定结果。
        // 这里直接判失败，避免回归测试出现假阳性。
        if (samples.Count < Rate / 4)
            throw new InvalidOperationException(
                $"TTS 生成了空音频（voice={voice.Name}, text='{text}'），测试数据无效");
        return samples.ToArray();
    }
}
