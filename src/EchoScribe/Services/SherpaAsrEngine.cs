using System.IO;
using System.Text.RegularExpressions;
using EchoScribe.Models;
using SherpaOnnx;

namespace EchoScribe.Services;

/// <summary>本地 ASR 引擎统一接口：Whisper.cpp 与 sherpa-onnx（SenseVoice / Paraformer）可互换。</summary>
public interface ILocalAsrEngine : IDisposable
{
    string EngineId { get; }
    string DisplayName { get; }
    /// <param name="modelSpec">whisper = ggml 文件路径；sherpa = 模型目录。</param>
    void Load(string modelSpec, string language);
    /// <summary>
    /// 就地切换识别语言：用同一份模型重建解码器。
    /// 1.3.3 以前语言只在 Load 时生效，运行中改下拉框对解码器完全没有影响。
    /// </summary>
    void SetLanguage(string language);
    Task<string> TranscribeAsync(float[] samples, CancellationToken ct);

    /// <summary>
    /// 可选能力：带**段级时间戳**的整窗解码（1.3.16）。
    /// 有了段边界，定稿就能按「整段」消费音频，而不是把字符数按比例折算成秒 ——
    /// 后者在英文里必然切在词中间（实测出现「story. y is an」「a dre . am.」）。
    /// 不支持的引擎返回 null，调用方回退到旧的字符占比路径。
    /// </summary>
    Task<AsrDecode?> TranscribeDetailedAsync(float[] samples, CancellationToken ct)
        => Task.FromResult<AsrDecode?>(null);
}

/// <summary>一段解码结果：<paramref name="EndSec"/> 是这一段在本次输入音频里的结束秒数。</summary>
public readonly record struct AsrPiece(string Text, double EndSec);

/// <summary>
/// 整窗解码结果：拼好的全文 + 段列表（段文本已含必要的词间空格，直接拼接即等于全文）。
/// <paramref name="Timings"/> 非空时表示段列表是按它切出来的（SenseVoice：逐字的起止秒数，
/// 文字与 <paramref name="Text"/> 一一对应），定稿时可按标点/停顿在词中间之前整段切走。
/// </summary>
public sealed record AsrDecode(string Text, IReadOnlyList<AsrPiece> Pieces,
    IReadOnlyList<(string Text, float StartSec, float EndSec)>? Timings = null);

/// <summary>按设置创建本地引擎；所选引擎模型缺失或加载失败时自动回退到内置 whisper 并给出提示。</summary>
public static class LocalAsrFactory
{
    public static string EffectiveEngine(AppSettings s) =>
        (s.LocalEngine ?? "whisper").Trim().ToLowerInvariant();

    public static ILocalAsrEngine Create(AppSettings s, out string notice)
    {
        string wanted = EffectiveEngine(s);
        if (wanted is "sensevoice" or "paraformer")
        {
            string id = wanted;
            if (ModelManager.SherpaReady(id))
            {
                try
                {
                    var sherpa = new SherpaAsrEngine(id);
                    if (s.InferenceThreads > 0) sherpa.Threads = s.InferenceThreads;
                    sherpa.Load(ModelManager.SherpaDirectory(id), s.Language);
                    notice = $"本地引擎：{sherpa.DisplayName} · {sherpa.Threads} 线程 · 完全离线" +
                             (string.IsNullOrWhiteSpace(s.Hotwords)
                                 ? ""
                                 : "（当前引擎不支持热词偏置，热词仅对 Whisper 生效）");
                    return sherpa;
                }
                catch (Exception ex)
                {
                    notice = $"{id} 加载失败（{ex.Message}），已回退到 Whisper 内置模型";
                }
            }
            else
            {
                notice = $"{id} 模型未安装，已回退到 Whisper 内置模型；请在设置页下载后再切换";
            }
        }

        var (modelFile, modelNotice) = ModelManager.EnsureUsableModel(s);
        var whisper = new WhisperAsrEngine();
        whisper.Device = s.InferenceDevice;
        whisper.GpuDeviceIndex = Math.Max(0, s.GpuDeviceIndex);
        if (s.InferenceThreads > 0) whisper.Threads = s.InferenceThreads;
        whisper.Hotwords = s.Hotwords ?? "";
        whisper.Load(ModelManager.Resolve(modelFile), s.Language);
        notice = modelNotice ?? $"本地引擎：Whisper.cpp · {modelFile} · " +
                                $"{whisper.Threads} 线程 · 完全离线";
        return whisper;
    }
}

/// <summary>
/// sherpa-onnx 离线识别（复用 1.2.0 已内置的原生运行时）。
/// SenseVoice 是非自回归模型：中文错误率低、CPU 快一个数量级，输出自带标点和 ITN，
/// 并会给出 &lt;|Music|&gt; / &lt;|Speech|&gt; 等音频事件标签 —— 正好可用来判断「这是歌不是话」。
/// </summary>
public sealed partial class SherpaAsrEngine : ILocalAsrEngine
{
    private readonly object _gate = new();
    private OfflineRecognizer? _recognizer;
    private readonly string _id;
    private string _loadedDir = "";
    private string _loadedLanguage = "";
    private int _threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);

    /// <summary>推理线程数。调小可显著降低 CPU 占用（SenseVoice 单线程也能实时）。</summary>
    public int Threads
    {
        get => _threads;
        set => _threads = Math.Clamp(value, 1, 16);
    }

    public string EngineId => _id;
    public string DisplayName => _id == "paraformer" ? "Paraformer（本地）" : "SenseVoice（本地）";

    /// <summary>最近一段识别里出现的音频事件标签（如 Music / BGM / Speech），供歌曲模式参考。</summary>
    public string LastEvents { get; private set; } = "";

    public SherpaAsrEngine(string id) => _id = id;

    public void Load(string modelDir, string language)
    {
        lock (_gate)
        {
            _recognizer?.Dispose();
            _recognizer = null;
            _loadedDir = modelDir;
            _loadedLanguage = language;

            string model = Path.Combine(modelDir, "model.int8.onnx");
            string tokens = Path.Combine(modelDir, "tokens.txt");
            if (!File.Exists(model) || !File.Exists(tokens))
                throw new FileNotFoundException($"模型文件缺失：{model}");

            // 注意：sherpa-onnx 2.0.1 的这些 Config 全是 struct（值类型）。
            // 写 `config.ModelConfig.SenseVoice.Model = x` 只会改到副本，模型路径会静默丢失。
            // 必须逐层取出、赋值、再整体写回。
            // 1.3.8：Provider 以前被写死成 "cpu"，所以「GPU 选项」对 SenseVoice / Paraformer
            // 完全没有作用。改由 OnnxBackend 统一决定；后端不可用时它会明示并回退 CPU。
            var modelConfig = new OfflineModelConfig
            {
                Tokens = tokens,
                NumThreads = _threads,
                Provider = OnnxBackend.AsrProvider,
                Debug = 0
            };
            if (_id == "paraformer")
            {
                var para = new OfflineParaformerModelConfig { Model = model };
                modelConfig.Paraformer = para;
            }
            else
            {
                string lang = (language ?? "auto").Trim().ToLowerInvariant();
                if (lang is not ("auto" or "zh" or "en" or "ja" or "ko" or "yue")) lang = "auto";
                // 用户明确选中文时仍用 auto：SenseVoice 自带语种识别，唱歌/中英混说更稳。
                var sv = new OfflineSenseVoiceModelConfig
                {
                    Model = model,
                    Language = lang,
                    UseInverseTextNormalization = 1
                };
                modelConfig.SenseVoice = sv;
            }

            var config = new OfflineRecognizerConfig
            {
                ModelConfig = modelConfig,
                DecodingMethod = "greedy_search",
                FeatConfig = new FeatureConfig { SampleRate = 16000, FeatureDim = 80 }
            };

            _recognizer = new OfflineRecognizer(config);
        }
    }

    /// <summary>
    /// 运行中切换语言：SenseVoice 的语言是装载参数，必须重建 recognizer；
    /// Paraformer 不分语种（恒中文），只记录一下，不做无意义的重载。
    /// </summary>
    public void SetLanguage(string language)
    {
        string dir;
        lock (_gate) dir = _loadedDir;
        if (string.IsNullOrEmpty(dir)) return;
        if (_id == "paraformer") { lock (_gate) _loadedLanguage = language; return; }
        Load(dir, language);
    }

    public Task<string> TranscribeAsync(float[] samples, CancellationToken ct) =>
        Task.Run(() =>
        {
            OfflineRecognizer? recognizer;
            lock (_gate) recognizer = _recognizer;
            if (recognizer == null) throw new InvalidOperationException("本地声学模型尚未加载");
            ct.ThrowIfCancellationRequested();

            using var stream = recognizer.CreateStream();
            stream.AcceptWaveform(16000, samples);
            recognizer.Decode(stream);
            string raw = stream.Result?.Text ?? "";
            return Clean(raw);
        }, ct);

    /// <summary>
    /// 1.3.18：SenseVoice 原先是「按字符占比折算秒数」切提交，英文经常切在词中间。
    /// sherpa-onnx 的 SenseVoice 结果自带逐字/逐片时间戳，这里把它整理成
    /// 「整片文本 + 起止秒数」，文字拼起来与 <see cref="TranscribeAsync"/> 的清洗结果一致。
    /// </summary>
    public Task<AsrDecode?> TranscribeDetailedAsync(float[] samples, CancellationToken ct) =>
        Task.Run<AsrDecode?>(() =>
        {
            if (_id == "paraformer") return null;
            OfflineRecognizer? recognizer;
            lock (_gate) recognizer = _recognizer;
            if (recognizer == null) throw new InvalidOperationException("本地声学模型尚未加载");
            ct.ThrowIfCancellationRequested();

            using var stream = recognizer.CreateStream();
            stream.AcceptWaveform(16000, samples);
            recognizer.Decode(stream);
            var result = stream.Result;
            if (result == null) return null;
            var timings = result.Timestamps;   // 逐字结束秒数（与 Tokens 一一对应）
            string raw = result.Text ?? "";
            string cleaned = Clean(raw);
            var tokens = TagPattern().Split(cleaned);
            // 去掉空串后与 timings 对齐；数量对不上（含空结果 / 标签位置不同）就不提供段边界
            var texts = tokens.Where(t => t.Length > 0).ToList();
            if (timings == null || timings.Length != texts.Count) return null;
            if (texts.Count == 0) return new AsrDecode(cleaned, Array.Empty<AsrPiece>());
            var pieces = new List<AsrPiece>(texts.Count);
            for (int i = 0; i < texts.Count; i++)
                pieces.Add(new AsrPiece(texts[i], Math.Max(0f, timings[i])));
            return new AsrDecode(cleaned, pieces,
                texts.Select((t, i) => (t, i == 0 ? 0f : timings[i - 1], timings[i])).ToList());
        }, ct);

    /// <summary>剥离 &lt;|zh|&gt; &lt;|NEUTRAL|&gt; &lt;|Music|&gt; 等富文本标签，并记录事件。</summary>
    public string Clean(string raw)
    {
        if (string.IsNullOrEmpty(raw)) { LastEvents = ""; return ""; }
        var events = TagPattern().Matches(raw).Select(m => m.Groups[1].Value)
            .Where(v => v.Length > 0 && !IsLanguageTag(v)).Distinct().ToArray();
        LastEvents = string.Join(",", events);
        string text = TagPattern().Replace(raw, "").Trim();
        // 整段被判为音乐 / 歌唱且没有可用文字时不返回幻觉内容
        if (text.Length == 0 && events.Any(IsMusicEvent)) return "";
        return text;
    }

    private static bool IsLanguageTag(string v) =>
        v.Length <= 3 && v.All(c => char.IsLower(c) || c == '_');

    private static bool IsMusicEvent(string v) =>
        v.Contains("Music", StringComparison.OrdinalIgnoreCase) ||
        v.Contains("BGM", StringComparison.OrdinalIgnoreCase) ||
        v.Contains("Sing", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"<\|([^|]*)\|>", RegexOptions.Compiled)]
    private static partial Regex TagPattern();

    public void Dispose()
    {
        lock (_gate)
        {
            _recognizer?.Dispose();
            _recognizer = null;
        }
    }
}
