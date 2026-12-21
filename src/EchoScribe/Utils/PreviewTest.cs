using System.Diagnostics;
using System.IO;
using System.Text;
using EchoScribe.Services;

namespace EchoScribe.Utils;

/// <summary>
/// --preview-test：用真实歌曲模拟「边听边出字」，量化「识别中」预览到底把首字延迟压到多少。
///
/// 做法：把 14 秒真实人声按 20 ms 一块喂给真实的 VadSegmenter，
/// 每 500 ms 取一次 SnapshotPreview() 并用真实的 SenseVoice 引擎识别一次，
/// 记录「音频走到第几秒时第一次出字」。这就是用户真正感知的延迟，
/// 与断句后一次性出字的旧路径可以直接对比。
/// </summary>
public static class PreviewTest
{
    private const string MusicDir = @"C:\Users\Jasson Han\OneDrive\Music";
    private const int Rate = VadSegmenter.SampleRate;
    private const int Block = 320;          // 20 ms
    private const double ClipSeconds = 14;
    private const int PreviewIntervalMs = 500;
    private const int MinPreviewSeconds = 1; // 攒够 1 秒才跑预览

    public static string Run()
    {
        var sb = new StringBuilder();
        int failures = 0;
        int checks = 0;
        void Check(string name, bool ok, string detail = "")
        {
            checks++;
            if (!ok) failures++;
            sb.AppendLine($"  {(ok ? "PASS" : "FAIL"),-4} {name,-34} {detail}");
        }

        sb.AppendLine("=== EchoScribe 1.3.1 Interim Preview Latency (real audio) ===");
        sb.AppendLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");

        if (!Directory.Exists(MusicDir))
        {
            sb.AppendLine("FATAL: 音乐目录不存在");
            return sb.ToString();
        }

        string? path = AudioFileUtil.Find(MusicDir, "人世间 - 雷佳.flac")
                       ?? AudioFileUtil.Find(MusicDir, "*.flac");
        if (path == null || !ModelManager.SherpaReady(ModelManager.SenseVoiceDir))
        {
            sb.AppendLine("FATAL: 缺少测试音频或 SenseVoice 模型");
            return sb.ToString();
        }
        sb.AppendLine($"Audio: {Path.GetFileName(path)} @58s, {ClipSeconds:0}s");
        sb.AppendLine("说明：模拟真实采集节奏，记录「音频走到第几秒时界面第一次出字」。");

        float[] pcm;
        try { pcm = AudioFileUtil.LoadSegment(path, 58, ClipSeconds); }
        catch (Exception ex)
        {
            sb.AppendLine("FATAL: 解码失败 " + ex.Message);
            return sb.ToString();
        }

        var engine = new SherpaAsrEngine("sensevoice") { Threads = 2 };
        engine.Load(ModelManager.SherpaDirectory(ModelManager.SenseVoiceDir), "zh");
        var vad = new VadSegmenter();
        vad.Configure(0.012, 700, 12, false);

        double speechStartSec = -1;     // 第一次拿到预览快照时的音频位置
        double firstTextSec = -1;       // 第一次出字时的音频位置
        string firstText = "";
        string lastText = "";
        int previews = 0;
        double totalInferMs = 0;
        // 关键：预览节奏必须按「音频时间轴」算，而不是按墙钟。
        // 环形缓冲一次就把 14 秒音频跑完只要几十毫秒，按墙钟门控会一次都不触发。
        double nextTrySec = 0;
        int maxPreviewLen = 0;

        for (int offset = 0; offset + Block <= pcm.Length; offset += Block)
        {
            double audioSec = offset / (double)Rate;
            vad.Push(pcm.AsSpan(offset, Block).ToArray());

            if (audioSec < nextTrySec) continue;
            nextTrySec = audioSec + PreviewIntervalMs / 1000.0;

            float[]? snap = vad.SnapshotPreview();
            if (snap == null || snap.Length < Rate * MinPreviewSeconds) continue;
            if (speechStartSec < 0) speechStartSec = audioSec;
            if (snap.Length > maxPreviewLen) maxPreviewLen = snap.Length;

            var t0 = Stopwatch.GetTimestamp();
            string text;
            try { text = engine.TranscribeAsync(snap, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (Exception ex) { text = "ERROR: " + ex.Message; }
            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

            previews++;
            totalInferMs += ms;
            string cleaned = TranscriptionController.CleanPreviewText(text);
            if (cleaned.Length > 0)
            {
                lastText = cleaned;
                if (firstTextSec < 0)
                {
                    firstTextSec = audioSec;
                    firstText = cleaned;
                }
            }
        }

        engine.Dispose();

        sb.AppendLine();
        sb.AppendLine("[预览时序]");
        sb.AppendLine($"  首次可预览（累积到 1 s 语音） : {speechStartSec:0.00} s");
        sb.AppendLine($"  首次出字                     : {(firstTextSec < 0 ? -1 : firstTextSec):0.00} s");
        sb.AppendLine($"  预览刷新次数                 : {previews}");
        sb.AppendLine($"  预览最长快照                 : {maxPreviewLen / (double)Rate:0.00} s");
        sb.AppendLine($"  单次预览平均耗时             : {(previews > 0 ? totalInferMs / previews : 0):0.0} ms");
        sb.AppendLine($"  首次出字内容                 : \"{Trim(firstText, 50)}\"");
        sb.AppendLine($"  最后一次预览                 : \"{Trim(lastText, 50)}\"");
        sb.AppendLine();
        double avgMs = previews > 0 ? totalInferMs / previews : 0;
        sb.AppendLine($"  首字总延迟                   : {firstTextSec:0.00} s " +
                      $"（攒 1 s 语音 + 约 {avgMs:0} ms 推理）");
        sb.AppendLine();
        sb.AppendLine("对照：旧路径必须等 VAD 静音切段（700 ms 静音、单段上限 12 s）后");
        sb.AppendLine("      才一次性送 ASR，用户体感是「一段一段蹦」；");

        sb.AppendLine();
        sb.AppendLine("=== 断言 ===");
        Check("预览确实出字", firstTextSec >= 0, $"first text @ {firstTextSec:0.00}s");
        Check("首字出现在音频 2 s 内", firstTextSec >= 0 && firstTextSec <= 2.0,
              $"first text @ {firstTextSec:0.00}s");
        Check("单次预览耗时 < 300 ms", avgMs > 0 && avgMs < 300, $"{avgMs:0} ms");
        Check("预览刷新次数 >= 8", previews >= 8, $"previews = {previews}");

        sb.AppendLine();
        sb.AppendLine($"=== TOTAL {checks} checks, failures = {failures} ===");
        sb.AppendLine(failures == 0 ? "RESULT: ALL PASS" : "RESULT: FAILED");
        return sb.ToString();
    }

    private static string Trim(string s, int max)
    {
        s = s.Replace("\r", " ").Replace("\n", " ");
        return s.Length <= max ? s : s[..max] + "…";
    }
}
