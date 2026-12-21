using System.Diagnostics;
using System.IO;
using System.Text;
using EchoScribe.Services;

namespace EchoScribe.Utils;

/// <summary>
/// 内存探针（--mem-probe）。
///
/// 背景：用户反馈「没在转录也吃 7 GB 内存」。要回答这个问题，不能只看任务管理器，
/// 必须把内存拆成三块分别量化：
///   1) 托管堆（GC.GetTotalMemory）—— C# 对象、音频数组、字符串；
///   2) 进程 Private —— 含原生分配（ONNX Runtime 的 CPU arena 就在这里）；
///   3) 模型文件本身（int8 权重会一次性读进 session）。
///
/// 探针按「基线 → 加载模型 → 推理 → 释放」逐步快照，每步之间强制 GC，
/// 这样「Dispose 之后到底能不能还给系统」是可验证的，而不是靠猜。
/// </summary>
internal static class MemProbe
{
    private static void Snap(StringBuilder sb, string tag)
    {
        // 每步之间强制一次完整 GC：目的是测「可用后能否归还」，不是测 GC 有多快。
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

        using var p = Process.GetCurrentProcess();
        p.Refresh();
        sb.AppendLine($"{tag,-34}托管={GC.GetTotalMemory(false) / 1048576.0,7:F1} MB   " +
                      $"Private={p.PrivateMemorySize64 / 1048576.0,7:F1} MB   " +
                      $"WS={p.WorkingSet64 / 1048576.0,7:F1} MB");
    }

    /// <summary>8 秒 16 kHz 合成音：只为触发一次完整前向，不关心识别结果。</summary>
    private static float[] Tone(double seconds = 8.0, int rate = 16000)
    {
        int n = (int)(seconds * rate);
        var x = new float[n];
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / rate;
            x[i] = (float)(0.25 * Math.Sin(2 * Math.PI * 220 * t) +
                           0.15 * Math.Sin(2 * Math.PI * 880 * t));
        }
        return x;
    }

    public static string Run()
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== 内存探针 --mem-probe ===");
        sb.AppendLine($"PID={Environment.ProcessId} · {Environment.ProcessorCount} 核 · " +
                      $"GC={(System.Runtime.GCSettings.IsServerGC ? "Server" : "Workstation")} · " +
                      $"LatencyMode={System.Runtime.GCSettings.LatencyMode} · " +
                      $"ONNX={OnnxBackend.Provider}（{OnnxBackend.Status}）");
        sb.AppendLine();

        Snap(sb, "[0] 基线（未加载模型）");

        var pcm = Tone();

        // ---- 1. SenseVoice ----
        SherpaAsrEngine? sv = null;
        try
        {
            sv = new SherpaAsrEngine("sensevoice");
            sv.Load(ModelManager.SherpaDirectory(ModelManager.SenseVoiceDir), "auto");
            Snap(sb, "[1] 已加载 SenseVoice");

            var sw = Stopwatch.StartNew();
            sv.TranscribeAsync(pcm, CancellationToken.None).GetAwaiter().GetResult();
            sb.AppendLine($"      首次推理 {sw.ElapsedMilliseconds} ms");
            Snap(sb, "[2] SenseVoice 推理 1 次");

            for (int i = 0; i < 5; i++)
                sv.TranscribeAsync(pcm, CancellationToken.None).GetAwaiter().GetResult();
            Snap(sb, "[3] SenseVoice 累计推理 6 次");

            sv.Dispose();
            sv = null;
            Snap(sb, "[4] SenseVoice 已 Dispose");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"SenseVoice 失败：{ex.GetType().Name}: {ex.Message}");
            sv?.Dispose();
            sv = null;
        }

        // ---- 2. UVR 人声分离 ----
        VocalSeparator? sep = null;
        try
        {
            if (!ModelManager.UvrReady)
            {
                sb.AppendLine("UVR 模型未就绪，跳过分离段");
            }
            else
            {
                sep = new VocalSeparator();
                sep.Load();
                Snap(sb, "[5] 已加载 UVR 分离器");

                var sw = Stopwatch.StartNew();
                sep.SeparateBoth(pcm);
                sb.AppendLine($"      首次分离 8 s 音频 {sw.ElapsedMilliseconds} ms");
                Snap(sb, "[6] UVR 分离 1 次（8 s）");

                // 关键一问：内存是「一次性的固定开销」还是「随音频长度线性膨胀」？
                // 真实歌曲一段往往 10~30 s，必须验证这一档。
                var longPcm = Tone(20.0);
                var sw2 = Stopwatch.StartNew();
                sep.SeparateBoth(longPcm);
                sb.AppendLine($"      分离 20 s 音频 {sw2.ElapsedMilliseconds} ms");
                Snap(sb, "[6b] UVR 分离 20 s 音频");

                sep.Dispose();
                sep = null;
                Snap(sb, "[7] UVR 已 Dispose");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"UVR 失败：{ex.GetType().Name}: {ex.Message}");
            sep?.Dispose();
            sep = null;
        }

        // ---- 3. 3D-Speaker 声纹 ----
        SherpaSpeakerEmbedder? spk = null;
        try
        {
            string model = SpeakerEmbedderFactory.ModelPath;
            if (!File.Exists(model))
            {
                sb.AppendLine($"声纹模型不存在，跳过：{model}");
            }
            else
            {
                spk = new SherpaSpeakerEmbedder(model);
                Snap(sb, "[8] 已加载声纹模型");
                spk.Extract(pcm);
                Snap(sb, "[9] 声纹提取 1 次");
                spk.Dispose();
                spk = null;
                Snap(sb, "[10] 声纹已 Dispose");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"声纹失败：{ex.GetType().Name}: {ex.Message}");
            spk?.Dispose();
        }

        // ---- 4. 释放后能否归还 ----
        Snap(sb, "[11] 全部释放 + 强制 GC");
        sb.AppendLine();
        sb.AppendLine("判读方法：");
        sb.AppendLine("  · [0]→[1] 差值 = 模型常驻成本（int8 权重 + session 结构）；");
        sb.AppendLine("  · [2]→[3] 差值 = 推理是否会让 arena 持续膨胀（正常应基本持平）；");
        sb.AppendLine("  · [3]→[4] 差值 = Dispose 后原生内存是否真的归还（ORT arena 往往只部分归还）；");
        sb.AppendLine("  · 托管堆若远小于 Private，说明大头在原生侧，调 GC 参数没用。");
        return sb.ToString();
    }
}
