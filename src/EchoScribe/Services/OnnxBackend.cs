using System.IO;
using EchoScribe.Models;

namespace EchoScribe.Services;

/// <summary>一个可选 ONNX 执行方案的探测结果。</summary>
public sealed record OnnxBackendInfo(string Id, string Name, bool Available, string Detail);

/// <summary>
/// ONNX 侧四个模型（SenseVoice / Paraformer、UVR 人声分离、3D-Speaker 声纹）的执行后端。
///
/// 1.3.8 取证（见 docs/架构设计.md §18）：
/// - sherpa-onnx 2.0.1 的 C# 绑定暴露三个 Config 的 Provider 字段；1.3.7 之前全被写死 "cpu"。
/// - 随包 ORT 1.28.2 是 CPU 版：cuda / directml / openvino 全部 Fallback to cpu，
///   四种 provider 实测 100~106 ms、CPU 时间 ~3.0 s 完全一致 —— 这是「GPU 没省 CPU」的根因。
/// - 8 秒音频 CPU 基线：UVR 7055 ms 墙钟 / 27984 ms CPU（约 4 核满载），
///   SenseVoice 100 ms、声纹 145 ms。**CPU 大头是人声分离，不是识别。**
/// - 装上 ORT 1.28 CUDA 构建 + cuDNN 9 + CUDA 13 运行库后实测：
///   UVR 7055→628/293 ms、CPU 27984→1500 ms（−94.6%）；
///   声纹 145→12 ms（稳态）；SenseVoice 100→119 ms（反而略慢，GPU 初始化不划算）。
///   所以最优解不是「全上 GPU」，而是按组件分配：分离/声纹上 N 卡，小识别模型留 CPU。
///
/// Intel 核显 / NPU 的硬门槛：官方 ORT 1.28 只有 CPU / CUDA12 / CUDA13 三种 Windows 构建；
/// DirectML / OpenVINO EP 的 NuGet 包停在 1.24.x，而 sherpa 要 OrtApi 28 ——
/// 实测整套换 1.24.1 直接崩 "requested API version [28] ... only [1, 24]"。
/// 这两颗如实标不可用，绝不给一个点了没反应的下拉项。
/// </summary>
public static class OnnxBackend
{
    public const string Cpu = "cpu";
    public const string Smart = "smart";
    public const string Cuda = "cuda";
    public const string DirectML = "directml";
    public const string OpenVino = "openvino";

    /// <summary>当前方案 id（供界面与 --gpu-test 显示）。</summary>
    public static string Provider { get; private set; } = Cpu;

    /// <summary>识别引擎（SenseVoice / Paraformer）实际用的 provider。</summary>
    public static string AsrProvider { get; private set; } = Cpu;

    /// <summary>人声分离（UVR / Spleeter）实际用的 provider。</summary>
    public static string SeparationProvider { get; private set; } = Cpu;

    /// <summary>3D-Speaker 声纹实际用的 provider。</summary>
    public static string SpeakerProvider { get; private set; } = Cpu;

    /// <summary>OpenVINO 目标设备（NPU / GPU / CPU）；其它后端忽略。</summary>
    public static string Device { get; private set; } = "";

    /// <summary>实际生效说明：正常 / 回退原因，供界面与 --gpu-test 显示。</summary>
    public static string Status { get; private set; } = "CPU（默认）";

    /// <summary>
    /// GPU 运行库是否齐备。GPU 加速包会把 CUDA 版 onnxruntime.dll 覆盖到程序目录，
    /// 并放入 CUDA EP / cuDNN / CUDA runtime 这几个 DLL。
    /// </summary>
    public static bool GpuRuntimeReady =>
        Exists("gpu-backend.json") &&       // 加速包脚本写的标记：确认 CPU 版 ORT 已被 GPU 版替换
        Exists("onnxruntime_providers_cuda.dll") &&
        Exists("cudnn64_9.dll") &&
        (Exists("cublasLt64_13.dll") || Exists("cublasLt64_12.dll"));

    private static bool Exists(string name) => File.Exists(Path.Combine(AppContext.BaseDirectory, name));

    public static IReadOnlyList<OnnxBackendInfo> Detect()
    {
        bool gpu = GpuRuntimeReady;
        var list = new List<OnnxBackendInfo>
        {
            new(Cpu, "CPU · 全部本地计算", true,
                "四个 ONNX 模型都跑 CPU。8 秒音频实测 UVR 人声分离 7055 ms / CPU 累计 27984 ms " +
                "（约 4 核满载），SenseVoice 100 ms、声纹 145 ms。")
        };

        string gpuWhy = gpu
            ? "已检测到 CUDA 运行库（ORT 1.28 + cuDNN 9 + CUDA 13）。"
            : "未安装 GPU 加速包（缺 onnxruntime_providers_cuda.dll / cudnn64_9.dll / cublasLt64_1x.dll）。";

        list.Add(new(Smart,
            gpu ? "智能分配 · 分离/声纹上 GPU（推荐）" : "智能分配 · 需 GPU 加速包",
            gpu,
            gpuWhy + "按 1.3.8 实测分配：UVR 人声分离与 3D-Speaker 声纹走 CUDA " +
            "（分离 CPU 时间 27984→1500 ms、声纹 145→12 ms），SenseVoice / Paraformer 留 CPU " +
            "（100→119 ms，小模型上 GPU 反而变慢）。这是降 CPU 占用最划算的方案。"));

        list.Add(new(Cuda,
            gpu ? "CUDA · 四个模型全上 N 卡" : "CUDA · 需 GPU 加速包",
            gpu,
            gpuWhy + "全部 ONNX 模型走 CUDA：分离与声纹收益大，但 SenseVoice 会略慢（100→119 ms）。" +
            "适合想让 CPU 尽量空下来、不介意首包延迟的场景。"));

        list.Add(new(DirectML, "DirectML · 暂不可用（缺 1.28 构建）", false,
            "DirectML 可覆盖 Intel 核显与 NVIDIA 独显，但有两道门槛：① sherpa-onnx C API " +
            "编译时未开 SHERPA_ONNX_ENABLE_DIRECTML（实测日志 'DirectML is for Windows only'），" +
            "官方无 DirectML 预编译包，要自己用 CMake 重编；② Microsoft.ML.OnnxRuntime.DirectML " +
            "NuGet 只到 1.24.4，比 sherpa 需要的 OrtApi 28 旧。两条都满足才能用。"));

        list.Add(new(OpenVino, "OpenVINO · 暂不可用（NPU / Intel 核显）", false,
            "本机 Intel(R) AI Boost（NPU）与 Intel(R) Graphics 都在线，驱动 32.0.100.4778 满足要求。" +
            "但 Intel.ML.OnnxRuntime.OpenVino 只到 1.24.1：实测整套替换后 sherpa 直接报 " +
            "'requested API version [28] ... only [1, 24]' 并崩溃。需要 ORT 1.28 + OpenVINO EP " +
            "同源构建（或安装 Windows ML 的 Intel EP 组件），再把 device 指定为 NPU / GPU。"));

        return list;
    }

    /// <summary>
    /// 启动时调用一次。DLL 只能加载一次，运行中改下拉框只写设置，
    /// 下一次重建推理组件才生效（与 Whisper 的 InferenceDevice 行为一致）。
    /// </summary>
    public static void Configure(AppSettings s)
    {
        string want = (s.OnnxProvider ?? Cpu).Trim().ToLowerInvariant();
        if (want is not (Cpu or Smart or Cuda or DirectML or OpenVino)) want = Cpu;
        var info = Detect().FirstOrDefault(d => d.Id == want);

        if (info == null || !info.Available)
        {
            SetAll(Cpu);
            Provider = Cpu;
            Device = "";
            Status = want == Cpu
                ? "CPU（默认）"
                : $"已回退 CPU：{(want is Smart or Cuda ? "未安装 GPU 加速包" : info?.Detail ?? "后端不可用")}";
            return;
        }

        Device = (s.OnnxDevice ?? "").Trim().ToUpperInvariant();
        switch (want)
        {
            case Cuda:
                SetAll(Cuda);
                Status = "全 CUDA · 下次开始生效";
                break;
            case Smart:
                AsrProvider = Cpu;
                SeparationProvider = Cuda;
                SpeakerProvider = Cuda;
                Status = "智能分配：分离/声纹 → CUDA，识别 → CPU";
                break;
            default:
                SetAll(Cpu);
                Status = "CPU（默认）";
                break;
        }
        Provider = want;
    }

    private static void SetAll(string p)
    {
        AsrProvider = p;
        SeparationProvider = p;
        SpeakerProvider = p;
    }
}
