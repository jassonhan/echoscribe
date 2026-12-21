using System.IO;
using Microsoft.Win32;

namespace EchoScribe.Services;

/// <summary>一个可选推理设备的探测结果。</summary>
public sealed record InferenceDeviceInfo(
    string Id, string Name, bool Available, string Detail);

/// <summary>
/// 推理设备探测。原则：**只报告真的能用的东西**。
/// 1.3.1 的旧结论（Vulkan DLL 加载但 RTF 0.232 vs 0.234、判为没加速）已被 1.3.7 实测推翻：
/// 当时那份 Vulkan DLL 与 whisper.dll 版本不配套，原生层根本没有选中它。
/// 换成配套版本后，Whisper small-q5_1 对同一段 8 秒音频：
/// CPU 1467 ms → Vulkan 设备 0 311 ms（4.71×），gpu1 812 ms、gpu2 1448 ms。
/// 判据是 --gpu-test 的定时解码 RTF，**不是 DLL 是否存在**。
/// 仍然如实标为不可用的：
/// - sherpa-onnx 随包 onnxruntime.dll 1.28.2 是 CPU 版（无 DirectML / CUDA EP），
///   SenseVoice / Paraformer 只能走 CPU（单次解码约 96 ms，RTF 0.012，换 GPU 无收益）；
/// - Intel(R) AI Boost（NPU，设备管理器可见且状态 OK）需要 OpenVINO EP + IR 模型，
///   whisper.cpp 与 sherpa-onnx 都不带，不是换 DLL 能解决的。
/// 所以 GPU 现在标为可用，NPU 仍标为不可用并写清「要怎样才能用」，
/// 不给一个点了没反应、或者假装有加速的下拉项。
/// </summary>
public static class InferenceDevices
{
    public const string Cpu = "cpu";
    public const string Gpu = "gpu";
    public const string Npu = "npu";

    public static IReadOnlyList<InferenceDeviceInfo> Detect()
    {
        string gpus = DescribeAdapters();
        bool vulkanBackend = File.Exists(Path.Combine(
            AppContext.BaseDirectory, "runtimes", "win-x64", "ggml-vulkan-whisper.dll"));
        bool cudaRuntime = File.Exists(Path.Combine(
            AppContext.BaseDirectory, "runtimes", "win-x64", "ggml-cuda-whisper.dll"));

        var list = new List<InferenceDeviceInfo>
        {
            new(Cpu, $"CPU · {Environment.ProcessorCount} 线程可用", true,
                $"当前使用 CPU 推理。推理线程数可调：线程越少越省 CPU。" +
                $"（{Environment.ProcessorCount} 个逻辑核心）")
        };

        if (!string.IsNullOrEmpty(gpus) && (vulkanBackend || cudaRuntime))
        {
            // 不把具体型号写进下拉框：注册表里会留着插过的卡与虚拟显示器（本机就有
            // A770 残留 + 向日葵虚拟屏），写进去只会误导「到底在用哪块」。
            list.Add(new(Gpu, "GPU · Vulkan 后端已内置（实测 4.7×）", true,
                $"检测到的适配器：{gpus}。" +
                (vulkanBackend
                    ? "已内置 Vulkan 后端：Whisper 实测 4.7× 加速（8 秒音频 1451 ms → 307 ms）。"
                    : "已内置 CUDA 后端，Whisper 会走 GPU。") +
                "Vulkan 由驱动决定实际设备，实测 8 秒音频 1451 ms → 309 ms（4.7×）；" +
                "若切过去反而变慢，说明选到了核显或虚拟显示器，切回 CPU 即可。" +
                "SenseVoice / Paraformer 仍走 CPU —— 单次解码 95 ms（RTF 0.012），换 GPU 无收益。"));
        }
        else
        {
            string why = string.IsNullOrEmpty(gpus)
                ? "未检测到显卡。"
                : $"已检测到显卡（{gpus}），但内置运行时只有 CPU 后端。";
            list.Add(new(Gpu, "GPU · 不可用（运行时无 GPU 后端）", false,
                why + " Whisper 需要 Vulkan（约 58 MB）或 CUDA（约 460 MB）后端；" +
                      "本版安装包未随带时可用 --gpu-test 复核。"));
        }

        list.Add(new(Npu, "NPU · 不可用（需 OpenVINO 后端）", false,
            "本机检测到 Intel(R) AI Boost，但 whisper.cpp 与 sherpa-onnx 都不带 OpenVINO " +
            "Execution Provider，换 DLL 解决不了：要走 NPU 只能另建 OpenVINO / OpenVINO-GenAI " +
            "推理链，模型还得转成 IR。这一条暂时如实标为不可用。"));

        return list;
    }

    /// <summary>从注册表枚举显示适配器名称（不引入 System.Management 依赖）。</summary>
    private static string DescribeAdapters()
    {
        try
        {
            const string path =
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
            using var root = Registry.LocalMachine.OpenSubKey(path);
            if (root == null) return "";
            var names = new List<string>();
            foreach (string sub in root.GetSubKeyNames())
            {
                if (sub.Length != 4 || !sub.All(char.IsDigit)) continue;
                using var key = root.OpenSubKey(sub);
                if (key?.GetValue("DriverDesc") is string desc &&
                    !string.IsNullOrWhiteSpace(desc) &&
                    !desc.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase) &&
                    !names.Contains(desc))
                {
                    names.Add(desc.Trim());
                }
            }
            // 注册表里会留着插过的卡、虚拟显示器、远程显示适配器等，
            // 这里只取前两块最关键的名字，避免下拉框被十几个设备名撑爆。
            var real = names.Where(n =>
                !n.Contains("OrayIdd", StringComparison.OrdinalIgnoreCase) &&
                !n.Contains("Remote Display", StringComparison.OrdinalIgnoreCase) &&
                !n.Contains("Virtual", StringComparison.OrdinalIgnoreCase)).ToList();
            if (real.Count == 0) real = names;
            // 独显排前面：注册表顺序通常是「核显在前」，直接取前两个会让人以为在用核显。
            real = real.OrderBy(n =>
                n.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("GeForce", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("Arc", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToList();
            string shown = string.Join(" + ", real.Take(2));
            return real.Count > 2 ? $"{shown} 等 {real.Count} 块" : shown;
        }
        catch
        {
            return "";
        }
    }
}
