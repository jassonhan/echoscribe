using System.Text;
using EchoScribe.Utils;
using Whisper.net;

namespace EchoScribe.Services;

/// <summary>单个解码片段的置信度诊断，供真实音频回归校准幻觉阈值。</summary>
public sealed record SegmentDiagnostic(
    string Text, float NoSpeech, float Probability,
    float MinProbability, float MaxProbability, bool Kept);

/// <summary>本地 whisper.cpp 推理（Whisper.net），完全离线、零费用、无需 API Key。</summary>
public sealed class WhisperAsrEngine : ILocalAsrEngine
{
    public string EngineId => "whisper";
    public string DisplayName => "Whisper.cpp";

    private readonly object _gate = new();
    private WhisperFactory? _factory;
    private WhisperProcessor? _processor;
    private string _loadedModel = "";
    private string _loadedLanguage = "";
    private string _tuningKey = "";
    private readonly List<SegmentDiagnostic> _lastSegments = new();

    public bool IsLoaded { get { lock (_gate) return _processor != null; } }
    /// <summary>whisper.cpp 实际选中的推理后端（CPU / Vulkan / CUDA…），由原生层回报。</summary>
    public string RuntimeInfo { get { lock (_gate) return WhisperFactory.GetRuntimeInfo() ?? ""; } }
    public string LoadedLanguage { get { lock (_gate) return _loadedLanguage; } }

    // ---- 1.2.1 音乐幻觉抑制与实时性调优 ----
    // 这些值可由 --file-test 用真实歌曲做 A/B；Load() 会把它们编进缓存 key，
    // 改了阈值就会重建 processor，不会静默沿用旧实例。
    /// <summary>whisper.cpp 解码前的非语音窗口阈值，越低越激进地跳过纯音乐窗口。</summary>
    public float NoSpeechThreshold { get; set; } = 0.50f;
    /// <summary>熵阈值，压制 HELLO HELLO 这类机械重复解码。</summary>
    public float EntropyThreshold { get; set; } = 2.40f;
    /// <summary>logprob 阈值。</summary>
    public float LogProbThreshold { get; set; } = -1.0f;
    /// <summary>逐片段 no_speech_prob 高于此值直接丢弃。</summary>
    public float MaxNoSpeechProbability { get; set; } = 0.75f;
    /// <summary>逐片段平均 token 概率低于此值直接丢弃（0 表示未取到概率）。</summary>
    public float MinSegmentProbability { get; set; } = 0.20f;
    public bool FilterLowConfidence { get; set; } = true;
    public int Threads { get; set; } = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
    /// <summary>cpu | gpu。gpu 需要运行时里有可用 GPU 后端，否则会自动回落 CPU。</summary>
    public string Device { get; set; } = "cpu";

    /// <summary>
    /// GPU 设备序号（Vulkan 后端按枚举顺序编号）。1.3.7：以前硬编码 0，
    /// 而 Vulkan 的 0 号不一定是独显 —— 实测本机 0 号是 Intel 核显（N 卡占用率为 0）。
    /// </summary>
    public int GpuDeviceIndex { get; set; }
    /// <summary>
    /// 热词表（逗号/换行分隔）。whisper.cpp 的 initial prompt 是唯一的「偏置」入口，
    /// 把专名拼进去能显著降低人名/术语的错字率（实测 Akane / Aurelia / Hanyul 这类专名最明显）。
    /// </summary>
    public string Hotwords { get; set; } = "";

    /// <summary>是否收集每段置信度（只有回归测试打开，正常运行零开销）。</summary>
    public bool CollectDiagnostics { get; set; }
    public IReadOnlyList<SegmentDiagnostic> LastSegments => _lastSegments;

    // 中文标点提示：whisper 的 initial prompt 会显著影响是否输出标点、用哪种标点。
    // 配合 WithCarryInitialPrompt 让每个 30 秒解码窗口都带上它。
    public const string ChinesePrompt = "以下是简体中文普通话的转写，请使用汉字并加上逗号、句号、问号等中文标点符号。";

    /// <summary>中文标点提示 + 热词偏置。热词为空时与旧行为完全一致。</summary>
    private string BuildPrompt()
    {
        string hot = (Hotwords ?? "").Trim();
        if (hot.Length == 0) return ChinesePrompt;
        var words = hot.Split(new[] { ',', '，', '、', ';', '；', '\n', '\r', ' ' },
                              StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) return ChinesePrompt;
        if (words.Length > 60) words = words[..60];   // prompt 有 token 上限，别喧宾夺主
        return ChinesePrompt + " 可能出现的专有名词与人名：" + string.Join("、", words) + "。";
    }

    private string TuningKey => $"{NoSpeechThreshold:0.00}|{EntropyThreshold:0.00}|" +
                                $"{LogProbThreshold:0.00}|{MaxNoSpeechProbability:0.00}|" +
                                $"{MinSegmentProbability:0.00}|{FilterLowConfidence}|{Threads}|{Device}|" +
                                $"{Hotwords}";

    public void Load(string modelPath, string language)
    {
        lock (_gate)
        {
            string lang = NormalizeLanguage(language);
            string key = TuningKey;
            if (_processor != null && _loadedModel == modelPath &&
                _loadedLanguage == lang && _tuningKey == key)
                return;

            _processor?.Dispose();
            _processor = null;

            if (_factory == null || _loadedModel != modelPath)
            {
                _factory?.Dispose();
                // 设备选择：Whisper.net 通过 WhisperFactoryOptions.UseGpu 透传给 whisper.cpp。
                // 1.3.7 起随包带配套版本的 ggml-vulkan-whisper.dll + ggml-whisper.dll，
                // --gpu-test 实测 8 秒音频 CPU 1467 ms → Vulkan 设备 0 311 ms（4.71×）。
                // 旧版 DLL 版本不配套时虽被加载却不参与计算（1.3.1 的 0.232 vs 0.234），
                // 所以判据是定时解码 RTF，不是 DLL 在不在。
                // Vulkan 的设备序号由驱动枚举（0 号不一定是独显），保留 GpuDeviceIndex；
                // 默认仍是 cpu：SenseVoice 等 ONNX 引擎本来就在 CPU，且 Vulkan 在个别机器上不稳。
                _factory = WhisperFactory.FromPath(modelPath,
                    new WhisperFactoryOptions
                    {
                        UseGpu = string.Equals(Device, "gpu", StringComparison.OrdinalIgnoreCase),
                        GpuDevice = Math.Max(0, GpuDeviceIndex)
                    });
                _loadedModel = modelPath;
            }

            var builder = _factory.CreateBuilder();

            // 关键：WithLanguage 只接受 "zh"/"en" 这类两字母语言码。
            // 自动检测必须用 WithLanguageDetection()。
            if (lang == "auto")
                builder.WithLanguageDetection();
            else
                builder.WithLanguage(lang);

            // 每段独立解码，避免上一段的幻觉文本污染下一首歌 / 下一句话。
            builder.WithNoContext();
            if (lang is "zh" or "auto")
                builder.WithPrompt(BuildPrompt()).WithCarryInitialPrompt(true);

            // 1.2.1：音乐/静音幻觉三层抑制
            // ① 解码前：no_speech / entropy / logprob 让 whisper.cpp 自己跳过无语音窗口
            // ② 解码后：逐 segment 用 token 概率再兜一层
            // ③ 文本层：TextFormatter.IsHallucination 过滤字幕标签/元数据/机械重复
            builder.WithProbabilities();
            builder.WithNoSpeechThreshold(NoSpeechThreshold);
            builder.WithEntropyThreshold(EntropyThreshold);
            builder.WithLogProbThreshold(LogProbThreshold);
            builder.WithThreads(Math.Max(1, Threads));

            _processor = builder.Build();
            _loadedLanguage = lang;
            _tuningKey = key;
        }
    }

    /// <summary>
    /// 运行中切换语言：复用已加载的 factory（省掉重新 mmap 模型），只按新语言重建 processor。
    /// </summary>
    public void SetLanguage(string language)
    {
        string model;
        lock (_gate) model = _loadedModel;
        if (string.IsNullOrEmpty(model)) return;
        Load(model, language);
    }

    private static string NormalizeLanguage(string? language)
    {
        string s = (language ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0 || s == "auto" || s == "detect") return "auto";
        if (s.Length > 2) s = s[..2];
        return s.Length == 2 && s.All(char.IsLetter) ? s : "auto";
    }

    public Task<string> TranscribeAsync(float[] samples, CancellationToken cancellationToken)
        => TranscribeCoreAsync(samples, cancellationToken, wantPieces: false)
           .ContinueWith(t => t.Result.Text, TaskContinuationOptions.ExecuteSynchronously);

    /// <summary>带段级时间戳的解码（1.3.16）。段文本自带必要的词间空格，直接拼接等于全文。</summary>
    public Task<AsrDecode?> TranscribeDetailedAsync(float[] samples, CancellationToken cancellationToken)
        => TranscribeCoreAsync(samples, cancellationToken, wantPieces: true)
           .ContinueWith<AsrDecode?>(t => t.Result, TaskContinuationOptions.ExecuteSynchronously);

    private async Task<AsrDecode> TranscribeCoreAsync(float[] samples, CancellationToken cancellationToken,
                                                      bool wantPieces)
    {
        WhisperProcessor? processor;
        bool collect, filter;
        float maxNoSpeech, minProb;
        lock (_gate)
        {
            processor = _processor;
            collect = CollectDiagnostics;
            filter = FilterLowConfidence;
            maxNoSpeech = MaxNoSpeechProbability;
            minProb = MinSegmentProbability;
        }
        if (processor == null)
            throw new InvalidOperationException("语音模型尚未加载");

        if (collect) _lastSegments.Clear();

        using var wav = WavEncoder.ToWavStream(samples);
        var sb = new StringBuilder();
        var pieces = new List<AsrPiece>();
        await foreach (var segment in processor.ProcessAsync(wav).WithCancellation(cancellationToken))
        {
            string part = segment.Text?.Trim() ?? "";
            float noSpeech = segment.NoSpeechProbability;
            float prob = segment.Probability;
            float minP = segment.MinProbability;
            float maxP = segment.MaxProbability;

            bool kept = part.Length > 0;
            if (kept && filter)
            {
                // no_speech_prob 是 whisper 自己对该窗口「有没有人在说话」的判断，
                // 比事后字符串匹配更可靠，也不会误伤正常语音。
                if (noSpeech > maxNoSpeech) kept = false;
                else if (prob > 0 && prob < minProb) kept = false;
            }

            if (collect)
                _lastSegments.Add(new SegmentDiagnostic(part, noSpeech, prob, minP, maxP, kept));
            if (!kept) continue;

            string spaced = part;
            if (sb.Length > 0)
            {
                char prev = sb[^1];
                char next = part[0];
                // 英文单词之间补空格；汉字之间直接相连，避免出现「你 好」。
                if (prev < 128 && next < 128 &&
                    char.IsLetterOrDigit(prev) && char.IsLetterOrDigit(next))
                    spaced = " " + part;
            }
            sb.Append(spaced);
            if (wantPieces) pieces.Add(new AsrPiece(spaced, segment.End.TotalSeconds));
        }
        return new AsrDecode(sb.ToString().Trim(), pieces);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _processor?.Dispose();
            _processor = null;
            _factory?.Dispose();
            _factory = null;
            _loadedModel = "";
            _loadedLanguage = "";
            _tuningKey = "";
        }
    }
}
