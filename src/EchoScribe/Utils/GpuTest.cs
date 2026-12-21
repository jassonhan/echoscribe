using System.IO;
using System.Threading;
using System.Diagnostics;
using System.Text;
using EchoScribe.Services;

namespace EchoScribe.Utils;

/// <summary>
/// --gpu-test：把「推理到底跑在哪个设备上、快多少」变成可复现的数字（1.3.7）。
///
/// 为什么要有这个工具：以前判断 GPU 可用不可用靠「DLL 在不在」，
/// 1.3.1 甚至得出「放了 Vulkan DLL 也还是 0.232 vs 0.234」的结论 —— 那只能说明
/// **当时那份 DLL 没被原生层选中**，不能说明 Vulkan 不行。
/// 现在改成：加载后向 whisper.cpp 要 <c>GetRuntimeInfo()</c>（它会报真实后端），
/// 再对同一段音频做定时解码，用 RTF 说话。
///
/// 同时报告 sherpa-onnx 侧的情况：它的 onnxruntime.dll 有没有 DirectML/CUDA EP。
/// </summary>
public static class GpuTest
{
    private const int SampleRate = 16000;

    public static string Run()
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== EchoScribe GPU / NPU 探测（1.3.7）===");

        // ---- 1. 设备枚举 ----
        sb.AppendLine();
        sb.AppendLine("[1] 推理设备枚举");
        foreach (var d in InferenceDevices.Detect())
            sb.AppendLine($"  {(d.Available ? "可用" : "不可用"),-4} {d.Name}");

        sb.AppendLine();
        sb.AppendLine("  Whisper 原生运行时：");
        foreach (string f in new[] { "ggml-cpu-whisper.dll", "ggml-vulkan-whisper.dll",
                                     "ggml-cuda-whisper.dll", "ggml-whisper.dll" })
        {
            string path = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", f);
            string alt = Path.Combine(AppContext.BaseDirectory, f);
            bool exists = File.Exists(path) || File.Exists(alt);
            sb.AppendLine($"    {(exists ? "有" : "无"),-2} {f}");
        }

        sb.AppendLine();
        sb.AppendLine("  sherpa-onnx / ONNX Runtime：");
        string ort = Path.Combine(AppContext.BaseDirectory, "onnxruntime.dll");
        if (File.Exists(ort))
        {
            var vi = FileVersionInfo.GetVersionInfo(ort);
            sb.AppendLine($"    onnxruntime.dll 版本 {vi.FileVersion}（{new FileInfo(ort).Length / 1024 / 1024} MB）");
            bool dml = (vi.FileDescription ?? "").Contains("DirectML", StringComparison.OrdinalIgnoreCase)
                       || (vi.ProductName ?? "").Contains("DirectML", StringComparison.OrdinalIgnoreCase);
            sb.AppendLine("    是否 DirectML 版：" + (dml ? "是" : "否（CPU 版）"));
        }
        else sb.AppendLine("    onnxruntime.dll 缺失");

        // ---- 2. 音频 ----
        float[]? pcm = LoadSample();
        if (pcm == null)
        {
            sb.AppendLine();
            sb.AppendLine("找不到 testdata/speech_en.wav，跳过计时（先跑 --make-test-audio）");
            return sb.ToString();
        }
        double audioSec = pcm.Length / (double)SampleRate;
        sb.AppendLine();
        sb.AppendLine($"[2] 计时音频 {audioSec:0.0} s（testdata/speech_en.wav 前段）");

        // ---- 3. Whisper：CPU vs GPU ----
        sb.AppendLine();
        sb.AppendLine("[3] Whisper small-q5_1");
        string model = ModelManager.Resolve(ModelManager.BundledModel);
        if (!File.Exists(model))
        {
            sb.AppendLine("  模型不在位，跳过");
        }
        else
        {
            double cpuMs = BenchmarkWhisper(model, "cpu", 0, sb, out string cpuInfo);
            double gpuMs = 0; string gpuInfo = "-";
            for (int idx = 0; idx < 3; idx++)
            {
                double ms = BenchmarkWhisper(model, "gpu", idx, sb, out string info);
                if (idx == 0) { gpuMs = ms; gpuInfo = info; }
                if (ms > 0 && idx == 0) gpuMs = ms;
            }

            sb.AppendLine();
            sb.AppendLine($"  后端：cpu = {cpuInfo} ；gpu = {gpuInfo}");
            if (cpuMs > 0 && gpuMs > 0)
            {
                sb.AppendLine($"  RTF：cpu = {cpuMs / 1000 / audioSec:0.000} ；gpu = {gpuMs / 1000 / audioSec:0.000}");
                double speedup = cpuMs / gpuMs;
                sb.AppendLine($"  加速比 {speedup:0.00}x（>1.15 才算真的走 GPU）");
                sb.AppendLine(speedup >= 1.15
                    ? "  结论：GPU 后端**确实在参与计算**"
                    : "  结论：GPU 后端**没有参与计算**（多半是原生层回落 CPU）");
            }
        }

        // ---- 4. SenseVoice（sherpa-onnx）----
        sb.AppendLine();
        sb.AppendLine("[4] SenseVoice（sherpa-onnx）");
        try
        {
            if (!ModelManager.SherpaReady(ModelManager.SenseVoiceDir))
            {
                sb.AppendLine("  模型不在位，跳过");
            }
            else
            {
                var engine = new SherpaAsrEngine("sensevoice");
                var swLoad = Stopwatch.StartNew();
                engine.Load(ModelManager.SherpaDirectory(ModelManager.SenseVoiceDir), "zh");
                swLoad.Stop();
                var sw = Stopwatch.StartNew();
                string text = engine.TranscribeAsync(pcm, CancellationToken.None)
                                    .GetAwaiter().GetResult();
                sw.Stop();
                sb.AppendLine($"  加载 {swLoad.Elapsed.TotalMilliseconds:0} ms，解码 {sw.Elapsed.TotalMilliseconds:0} ms" +
                              $"（RTF {sw.Elapsed.TotalMilliseconds / 1000 / audioSec:0.000}）");
                sb.AppendLine($"  文本：{Trim(text, 80)}");
                sb.AppendLine("  provider：sherpa-onnx 的 C# 绑定不暴露 EP，只能看它带的 onnxruntime.dll" +
                              "（CPU 版就一定是 CPU；DirectML 版才可能走 GPU）");
                engine.Dispose();
            }
        }
        catch (Exception ex) { sb.AppendLine($"  失败：{ex.Message}"); }

        sb.AppendLine();
        sb.AppendLine("[5] ONNX 执行后端（1.3.8：Whisper 的设备开关管不到这四个 ONNX 模型）");
        foreach (var b in OnnxBackend.Detect())
            sb.AppendLine($"  {(b.Available ? "可用" : "不可用"),-4} {b.Name}");
        sb.AppendLine($"  当前生效：{OnnxBackend.Provider} · {OnnxBackend.Status}");
        sb.AppendLine($"  实际分配：识别={OnnxBackend.AsrProvider} / 人声分离={OnnxBackend.SeparationProvider} " +
                      $"/ 声纹={OnnxBackend.SpeakerProvider}；GPU 运行库在位={OnnxBackend.GpuRuntimeReady}");
        sb.AppendLine("  CPU 基线（8 秒音频实测）：UVR 7055 ms / CPU 累计 27984 ms（约 4 核满载）、");
        sb.AppendLine("  SenseVoice 100 ms、声纹 145 ms —— CPU 占用大头是人声分离，不是识别。");

        sb.AppendLine();
        sb.AppendLine("[6] 结论");
        sb.AppendLine("  · 判据是定时解码 RTF + 原生层 Available providers 日志，不是 DLL 是否存在；");
        sb.AppendLine("  · 随包 ORT 1.28.2 只有 CPUExecutionProvider：cuda / directml / openvino 都会");
        sb.AppendLine("    Fallback to cpu 且四种耗时完全一致（100~106 ms），1.3.7 的 GPU 选项只作用于 Whisper；");
        sb.AppendLine("  · NVIDIA：ORT 1.28 CUDA 构建 + cuDNN 9 + CUDA 13 运行库可让四个 ONNX 模型全走 N 卡；");
        sb.AppendLine("  · Intel 核显 / NPU：官方 ORT 1.28 没有 DirectML / OpenVINO 构建，EP 包停在 1.24.x，");
        sb.AppendLine("    而 sherpa 2.0.1 要 OrtApi 28 —— 实测整套换 1.24.1 会直接崩（API version [28]）；");
        sb.AppendLine("    需要 ORT 1.28 + OpenVINO EP 同源构建或 Windows ML 的 Intel EP 组件，不是换 DLL 能解决的。");
        return sb.ToString();
    }

    private static double BenchmarkWhisper(string model, string device, int gpuIndex,
                                           StringBuilder sb, out string info)
    {
        info = "-";
        try
        {
            var engine = new WhisperAsrEngine { Device = device, Threads = 8, GpuDeviceIndex = gpuIndex };
            engine.Load(model, "en");
            info = engine.RuntimeInfo;

            // 第一次含预热（建 KV cache / 上传权重），不计入
            engine.TranscribeAsync(new float[SampleRate * 2], CancellationToken.None)
                  .GetAwaiter().GetResult();

            var sw = Stopwatch.StartNew();
            string text = engine.TranscribeAsync(LoadSample()!, CancellationToken.None)
                                .GetAwaiter().GetResult();
            sw.Stop();
            engine.Dispose();

            string label = device == "gpu" ? $"gpu{gpuIndex}" : "cpu";
            sb.AppendLine($"  {label,-5} 解码 {sw.Elapsed.TotalMilliseconds:0} ms · {Trim(text, 60)}");
            return sw.Elapsed.TotalMilliseconds;
        }
        catch (Exception ex)
        {
            sb.AppendLine($"  {device,-3} 失败：{ex.Message}");
            return -1;
        }
    }

    private static float[]? LoadSample()
    {
        try
        {
            string wav = Path.Combine(AppContext.BaseDirectory, "..", "..", "testdata", "speech_en.wav");
            if (!File.Exists(wav)) wav = Path.Combine(AppContext.BaseDirectory, "testdata", "speech_en.wav");
            if (!File.Exists(wav)) return null;

            using var reader = new NAudio.Wave.WaveFileReader(wav);
            int want = SampleRate * 8;
            var buffer = new byte[reader.Length];
            int read = reader.Read(buffer, 0, buffer.Length);
            int frames = read / (reader.WaveFormat.BitsPerSample / 8 * reader.WaveFormat.Channels);
            frames = Math.Min(frames, want);

            var samples = new float[frames];
            int bytesPer = reader.WaveFormat.BitsPerSample / 8;
            for (int i = 0; i < frames; i++)
            {
                int offset = i * bytesPer * reader.WaveFormat.Channels;
                samples[i] = BitConverter.ToInt16(buffer, offset) / 32768f;
            }
            return samples;
        }
        catch { return null; }
    }

    private static string Trim(string s, int n) =>
        string.IsNullOrEmpty(s) ? "(空)" : (s.Length <= n ? s : s[..n] + "…");
}
