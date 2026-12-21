using System.Diagnostics;
using System.IO;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Text;
using EchoScribe.Models;
using EchoScribe.Services;
using NAudio.Wave;
using Whisper.net;

namespace EchoScribe.Utils;

/// <summary>
/// 离线端到端回归：用系统语音合成生成 3 句连续语音，走
/// 「拼接长音频 → VAD 分段 → whisper 逐段识别 → 标点整理」整条链路，
/// 客观验证「长音频是否只出第一段」以及语言参数是否正确。
/// 不依赖声卡、不依赖网络；报告实时落盘，长耗时步骤各自带超时。
/// </summary>
public static class PipelineTest
{
    private const int Rate = 16000;
    private static readonly StringBuilder Sb = new();
    private static string ReportPath => Path.Combine(AppContext.BaseDirectory, "pipeline-test.txt");

    private static void Log(string line)
    {
        Sb.AppendLine(line);
        try { File.WriteAllText(ReportPath, Sb.ToString(), Encoding.UTF8); } catch { }
    }

    public static async Task<string> RunAsync()
    {
        Sb.Clear();
        Log("=== EchoScribe Pipeline Regression ===");
        Log($"Time : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        Log($"Cores: {Environment.ProcessorCount}");

        string modelPath = ModelManager.Resolve(ModelManager.EnsureUsableModel(AppSettings.Load()).FileName);
        Log($"Model: {modelPath}");
        if (!File.Exists(modelPath))
        {
            Log("PIPELINE FAIL: 找不到可用模型");
            return Sb.ToString();
        }

        var tempFiles = new List<string>();
        try
        {
            using var synth = new SpeechSynthesizer();
            var voices = synth.GetInstalledVoices().Where(v => v.Enabled).ToList();
            Log($"[TTS voices] {voices.Count}");
            foreach (var v in voices.Take(6)) Log($"  - {v.VoiceInfo.Name} / {v.VoiceInfo.Culture.Name}");

            VoiceInfo? chinese = voices
                .Select(v => v.VoiceInfo)
                .FirstOrDefault(v => v.Culture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase));
            string lang = chinese != null ? "zh" : "en";
            if (chinese != null) synth.SelectVoice(chinese.Name);
            Log($"[Language] {lang} ({(chinese != null ? "中文语音" : "系统无中文语音，用英文同样可验证")})");

            string[] sentences = lang == "zh"
                ? new[]
                {
                    "今天天气很好，我们一起去公园散步。",
                    "请把这段话转写成文字，并加上标点符号。",
                    "系统声音回环采集已经正常工作。"
                }
                : new[]
                {
                    "Today is a nice day and we are going for a walk.",
                    "Please transcribe this sentence with correct punctuation.",
                    "The system audio loopback capture is working correctly."
                };

            // ---- 1. 合成 3 句，句间插入 1.2 秒静音（超过 700ms 切段阈值） ----
            var clips = new List<float[]>();
            for (int i = 0; i < sentences.Length; i++)
            {
                string wav = Path.Combine(Path.GetTempPath(), $"echoscribe_pt_{i}_{Guid.NewGuid():N}.wav");
                tempFiles.Add(wav);
                float[] clip = Synthesize(synth, sentences[i], wav);
                clips.Add(clip);
                Log($"  clip {i + 1}: {clip.Length / (double)Rate:0.00}s");
            }

            var audio = new List<float>();
            var gap = new float[Rate * 6 / 5];
            foreach (var clip in clips) { audio.AddRange(clip); audio.AddRange(gap); }
            Log($"[Audio] total {audio.Count / (double)Rate:0.00}s");

            // ---- 2. VAD 分段（纯计算，很快） ----
            var segments = new List<VadSegment>();
            var vad = new VadSegmenter();
            vad.SegmentReady += s => segments.Add(s);
            vad.Configure(0.012, 700, 30);
            for (int off = 0; off + 320 <= audio.Count; off += 320)
                vad.Push(audio.GetRange(off, 320).ToArray());
            vad.Flush();
            Log($"[VAD] segments = {segments.Count} (expect >= {sentences.Length})");

            // ---- 3. whisper 逐段识别 ----
            using var engine = new WhisperAsrEngine();
            engine.Load(modelPath, lang);
            Log($"[ASR] loaded language = {engine.LoadedLanguage}");
            int nonEmpty = 0, punctuated = 0;
            for (int i = 0; i < segments.Count; i++)
            {
                var sw = Stopwatch.StartNew();
                string raw;
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120)))
                {
                    raw = await engine.TranscribeAsync(segments[i].Samples, cts.Token);
                }
                string text = TextFormatter.Format(raw, lang, true);
                sw.Stop();
                if (!string.IsNullOrWhiteSpace(text)) nonEmpty++;
                if (text.Any(ch => "，。！？、；：,.!?;:".Contains(ch))) punctuated++;
                Log($"  seg {i + 1}: {sw.ElapsedMilliseconds,6} ms | \"{text}\"");
            }
            Log($"[ASR] nonEmpty = {nonEmpty}/{segments.Count}, punctuated = {punctuated}/{segments.Count}");

            // ---- 4. 语言参数对照实验：复现旧版 auto 错误 ----
            Log("");
            Log("[Language parameter A/B] 同一句语音，旧写法 vs 新写法");
            foreach (string mode in new[] { "auto-invalid", lang })
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
                    string text = await RawTranscribe(modelPath, mode, lang, clips[0], cts.Token);
                    Log($"  {mode,-14}: \"{text}\"");
                }
                catch (Exception ex)
                {
                    Log($"  {mode,-14}: ERROR {ex.GetType().Name}: {ex.Message}");
                }
            }

            bool pass = segments.Count >= sentences.Length && nonEmpty >= sentences.Length;
            Log("");
            Log(pass ? "PIPELINE PASS" : "PIPELINE FAIL");
        }
        catch (Exception ex)
        {
            Log("PIPELINE FAIL: " + ex);
        }
        finally
        {
            foreach (string f in tempFiles)
            {
                try { if (File.Exists(f)) File.Delete(f); } catch { }
            }
        }
        return Sb.ToString();
    }

    private static float[] Synthesize(SpeechSynthesizer synth, string text, string path)
    {
        var format = new SpeechAudioFormatInfo(Rate, AudioBitsPerSample.Sixteen, AudioChannel.Mono);
        synth.SetOutputToWaveFile(path, format);
        try { synth.Speak(text); }
        finally { synth.SetOutputToNull(); }

        using var reader = new AudioFileReader(path);
        var samples = new List<float>((int)(reader.Length / 4) + 16);
        var buffer = new float[4096];
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
            for (int i = 0; i < read; i++) samples.Add(buffer[i]);
        return samples.ToArray();
    }

    /// <summary>直连 Whisper.net，对照不同语言参数（含旧版错误的 "auto"）。</summary>
    private static async Task<string> RawTranscribe(
        string modelPath, string mode, string lang, float[] samples, CancellationToken ct)
    {
        using var factory = WhisperFactory.FromPath(modelPath);
        var builder = factory.CreateBuilder();
        if (mode == "auto-invalid") builder.WithLanguage("auto"); // 旧版错误写法
        else builder.WithLanguage(lang);                          // 新版明确语言
        using var processor = builder.Build();
        using var wav = WavEncoder.ToWavStream(samples);
        var sb = new StringBuilder();
        await foreach (var seg in processor.ProcessAsync(wav).WithCancellation(ct))
            sb.Append(seg.Text);
        return sb.ToString().Trim();
    }
}
