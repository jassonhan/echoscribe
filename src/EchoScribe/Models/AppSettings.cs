using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EchoScribe.Models;

/// <summary>应用配置，持久化到 %APPDATA%\EchoScribe\settings.json</summary>
public sealed class AppSettings
{
    public string AudioSource { get; set; } = "loopback";   // loopback | microphone | both
    // 默认固定中文：whisper 必须明确语言才能稳定输出汉字与中文标点，
    // 「自动检测」仍可在界面里选择。旧配置里的 "auto" 会走 WithLanguageDetection()。
    public string Language { get; set; } = "zh";            // zh | auto | en | ja | ...
    public string ModelFile { get; set; } = "ggml-small-q5_1.bin";
    public int SilenceMs { get; set; } = 700;
    public double VadThreshold { get; set; } = 0.012;
    // 1.2.1：单段上限从 30 s 降到 12 s。whisper.cpp 每次都会把输入补齐到 30 秒
    // 窗口，30 秒实音频在 CPU 上要跑十几秒，用户会明显感到「反应缓慢」；
    // VAD 另会在 10 秒后的第一个能量低谷提前切段，短句不必等满上限。
    public int MaxSegmentSeconds { get; set; } = 12;
    /// <summary>跳过 VAD 判定的「持续音乐/噪声」段，不送 ASR（既省时也避免幻觉）。</summary>
    public bool FilterMusicSegments { get; set; } = true;
    public bool RestorePunctuation { get; set; } = true;
    public bool AutoType { get; set; }
    public bool AutoStartWithWindows { get; set; }
    public bool StartOnLaunch { get; set; }
    public bool UseCloudApi { get; set; }
    /// <summary>云服务商 id，见 CloudProviderRegistry。旧值 siliconflow / groq 保持兼容。</summary>
    public string CloudProvider { get; set; } = "siliconflow";
    /// <summary>主 API Key（硅基流动 / Groq / OpenAI 兼容 / 百炼 / 讯飞 APIKey / 百度 API Key）。</summary>
    public string CloudApiKey { get; set; } = "";
    /// <summary>应用 ID：讯飞 APPID、腾讯云 AppId、百度 AppID。</summary>
    public string CloudAppId { get; set; } = "";
    /// <summary>讯飞 APISecret（HMAC 签名密钥）；百度 Secret Key 用 CloudSecretKey。</summary>
    public string CloudApiSecret { get; set; } = "";
    /// <summary>腾讯云 SecretId。</summary>
    public string CloudSecretId { get; set; } = "";
    /// <summary>腾讯云 SecretKey / 百度 Secret Key。</summary>
    public string CloudSecretKey { get; set; } = "";
    /// <summary>OpenAI 兼容服务的接口根地址，例如 https://api.openai.com/v1。</summary>
    public string CloudBaseUrl { get; set; } = "";
    /// <summary>云端模型 ID（OpenAI 兼容 / 百炼可自定义）。</summary>
    public string CloudModel { get; set; } = "";
    /// <summary>阿里云百炼业务空间 WorkspaceId（可选，留空走 dashscope 公共域名）。</summary>
    public string CloudWorkspaceId { get; set; } = "";

    // ---- 1.3.0：本地识别引擎与歌曲模式 ----
    /// <summary>whisper | sensevoice | paraformer</summary>
    public string LocalEngine { get; set; } = "whisper";
    /// <summary>歌曲模式：ASR 前先用 Spleeter 把人声从伴奏里分离出来。</summary>
    public bool MusicVocalSeparation { get; set; }
    /// <summary>歌曲模式下放宽 VAD 的「疑似音乐段」跳过（分离后人声已可辨）。</summary>
    public bool MusicRelaxVad { get; set; } = true;

    // ---- 1.3.1：推理设备 / 线程 / 实时预览 ----
    /// <summary>
    /// Whisper.cpp 的运行设备。cpu = 仅 CPU；gpu = Vulkan 后端。
    /// 1.3.7 实测 8 秒音频 1467 → 311 ms（4.71×），任务管理器 GPU 1（RTX 5070 Ti）确有占用，
    /// 1.3.1「Vulkan 拿不到加速」的旧结论是 DLL 版本不配套造成的，已作废。
    /// 注意：这个开关**只管 Whisper**，ONNX 侧三个模型由 OnnxProvider 控制。
    /// </summary>
    public string InferenceDevice { get; set; } = "cpu";

    // ---- 1.3.8：ONNX 执行后端 ----
    /// <summary>
    /// ONNX Runtime 执行提供者，作用于 SenseVoice / Paraformer / UVR 人声分离 / 3D-Speaker 声纹。
    /// 1.3.7 之前这四处的 Provider 全被硬编码为 "cpu"，所以「GPU 选项」对 CPU 占用几乎没帮助。
    /// 支持值：cpu / cuda / directml / openvino。后端不可用时 OnnxBackend 会明示回退，不再静默。
    /// </summary>
    public string OnnxProvider { get; set; } = "smart";

    /// <summary>OpenVINO 目标设备（NPU / GPU / CPU），其它后端忽略。留空 = EP 默认（通常 CPU）。</summary>
    public string OnnxDevice { get; set; } = "";

    /// <summary>
    /// Vulkan/CUDA 的设备序号。1.3.7 实测本机：0 号 307 ms（4.7×）、1 号 839 ms、2 号 1442 ms，
    /// 序号变了就换一个试 —— 这里不做「自动挑最快」，因为挑错会让人以为 GPU 没用。
    /// </summary>
    public int GpuDeviceIndex { get; set; }
    /// <summary>推理线程数，0 = 自动（CPU 核数的一半，上限 8）。调小可明显降低 CPU 占用。</summary>
    public int InferenceThreads { get; set; }
    /// <summary>是否显示「识别中」实时预览（未断句文本）。</summary>
    public bool ShowInterimPreview { get; set; } = true;

    // ---- 1.3.2：人声分离后端与唱歌场景的声纹策略 ----
    /// <summary>人声分离后端：uvr（默认，剥离更干净）/ spleeter（更快） / auto。</summary>
    public string SeparationModel { get; set; } = "auto";

    // ---- 1.3.3：语义断句（按标点/换人提交，而不是靠能量低谷硬切）----
    /// <summary>
    /// true = 语义断句：等解码文本出现句末标点、且尾部静音达到 CommitSilenceMs 才落一条；
    /// false = 退回旧行为（静音 SilenceMs 毫秒就切）。
    /// </summary>
    public bool SemanticSegmentation { get; set; } = true;
    /// <summary>有句末标点后，还需要多少毫秒静音才确认「这句说完了」。</summary>
    public int CommitSilenceMs { get; set; } = 300;
    /// <summary>标点迟迟不来时，静音超过这么久就强制断句（兜底，避免字幕一长串）。</summary>
    public int LongPauseMs { get; set; } = 1200;
    /// <summary>单段未提交音频的硬上限；到点强制断句，避免一次解码越拖越长。</summary>
    public int MaxPendingSeconds { get; set; } = 25;

    // ---- 1.3.5：定稿判定（句号后还有字 + 稳定满 N 毫秒才算说完）----
    /// <summary>
    /// 一句话要连续两次解码都对上、且隔这么久，才允许定稿。
    /// SenseVoice / Whisper 会在短缓冲的尾巴上猜标点（「这个年代谁还。」），
    /// 这个值就是「别急，等它活过一秒再说」。
    /// </summary>
    public int CommitStableMs { get; set; } = 1000;
    /// <summary>单次定稿最少消费的音频秒数，防止音乐里切出「The」这种碎片。</summary>
    public double MinCommitSeconds { get; set; } = 1.5;
    /// <summary>一直没有标点可依时（唱歌/连读），缓冲超过这个长度就按稳定前缀落盘。</summary>
    public double SoftCapSeconds { get; set; } = 10;
    /// <summary>尾部静音超过这么多毫秒，结尾那个句号才当真（真正的句间停顿）。</summary>
    public int EndPauseMs { get; set; } = 700;
    /// <summary>
    /// 歌曲模式下是否仍做说话人分离。
    /// 默认关闭：歌声的音高与音色逐句变化，声纹模型会把同一人判成多人
    /// （实测一首歌切出 15 个「发言人」），而且分离残留的伴奏会进一步污染 embedding。
    /// </summary>
    public bool SpeakerDiarizationInMusic { get; set; }

    public bool DarkTheme { get; set; } = true;

    /// <summary>1.3.7：把界面上那些灰色说明文字收进「?」图标，界面更干净。</summary>
    public bool HideDetails { get; set; }

    // ---- 1.3.10：查词（点击转写草稿里的英文单词看释义）----
    /// <summary>
    /// 开启后，在「转写草稿」里点击英文单词会调 WordCore 开放 API 查释义并弹小窗。
    /// 默认关闭：需要本机（或局域网）跑着 WordCore 词库服务并配好 API Key。
    /// </summary>
    public bool DictEnabled { get; set; }
    /// <summary>WordCore 服务根地址，默认本机 8788（开放 API v1 前缀 /api/v1）。</summary>
    public string DictUrl { get; set; } = "http://127.0.0.1:8788";
    /// <summary>WordCore 开放 API v1 的 API Key（wk_ 开头，控制台 apikey create 生成）。</summary>
    public string DictApiKey { get; set; } = "";

    // ---- 1.3.15：热词偏置 / 停止后精修 ----
    /// <summary>
    /// 热词表（逗号或换行分隔）：人名、歌名、术语。Whisper 会拼进 initial prompt 做偏置；
    /// SenseVoice / Paraformer 不支持热词，UI 会明确提示。
    /// </summary>
    public string Hotwords { get; set; } = "";

    /// <summary>
    /// 停止后在后台把整场音频重解一遍，得到「精修稿」（替代实时草稿）。
    /// 实时链路为了低延迟会切窗、丢弃上下文；整段解码没有这些妥协，专名与长句更稳。
    /// </summary>
    public bool RefineAfterStop { get; set; } = true;

    /// <summary>
    /// 1.3.19：内容驱动的断句 —— 停顿只决定「怎么说」，不再「见到静音就整句落盘」：
    /// 一次停顿后先继续往同一窗口里攒，等句末标点出现再切；只有一直等不到标点（≤ SoftCap）才按停顿切。
    /// 旧行为「静音 ≥0.65 s 就提交」会把「Hope these tips…」「Thank you.」在半个意群处截断，
    /// 英文尤其严重（两段之间 0.7 s 的停顿就被当成句末）。关掉则回到旧行为。
    /// </summary>
    public bool ContentDrivenSegmentation { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool FilterHallucination { get; set; } = true;

    // ---- 说话人分离（声纹）----
    public bool SpeakerDiarization { get; set; } = true;
    /// <summary>同一人判定阈值；神经声纹用余弦相似度，内置基础特征会自动上调</summary>
    public double SpeakerMatchThreshold { get; set; } = 0.55;
    /// <summary>
    /// 段内说话人变化点检测阈值（1 - 余弦相似度，越小越敏感）。
    /// 1.3.6 从 0.42 调到 0.32：换人成为断句主依据，宁可敏感一点
    /// （误判由 SpeakerBoundaryScanner 的三道闸兜住：持续两个窗口 + 档案 id 必须不同）。
    /// </summary>
    public double SpeakerChangeThreshold { get; set; } = 0.32;

    /// <summary>说话人变化即断句（1.3.6 新增，默认开）。关掉则退回「标点/停顿」断句。</summary>
    public bool BreakOnSpeakerChange { get; set; } = true;
    public bool SpeakerPrefixInAutoType { get; set; } = true;

    public string? OutputDeviceId { get; set; }
    public string? InputDeviceId { get; set; }

    // null = 1.0 旧配置，需要一次性迁移到 2（修正语言与分段默认值）。
    public int? ConfigVersion { get; set; }

    [JsonIgnore]
    public static string ConfigDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "EchoScribe");

    [JsonIgnore]
    public static string ConfigPath => Path.Combine(ConfigDirectory, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded != null)
                {
                    // 1.0 的配置没有 ConfigVersion 字段：一次性迁移到新的中文默认值。
                    // 1.0 默认 Language="auto"、单段 20 秒，且用户可能误选了未内置模型。
                    if (loaded.ConfigVersion == null)
                    {
                        loaded.ConfigVersion = 2;
                        loaded.Language = "zh";
                        loaded.MaxSegmentSeconds = 30;
                        loaded.RestorePunctuation = true;
                        loaded.Save();
                    }
                    // 1.2.1 迁移：旧配置的 20/30 秒长段是「反应缓慢」的直接原因，
                    // 一次性降到 12 秒并开启音乐段过滤；用户仍可在设置里改回长段。
                    if (loaded.ConfigVersion < 3)
                    {
                        loaded.ConfigVersion = 3;
                        if (loaded.MaxSegmentSeconds >= 20) loaded.MaxSegmentSeconds = 12;
                        loaded.FilterMusicSegments = true;
                        loaded.Save();
                    }
                    // 1.3.0 迁移：新增多服务商鉴权字段与本地引擎选择。
                    // 旧配置只有 CloudApiKey + siliconflow/groq，这些值原样保留即可，
                    // 新增字段用默认值（空串）补齐，不覆盖用户已填的 Key。
                    if (loaded.ConfigVersion < 4)
                    {
                        loaded.ConfigVersion = 4;
                        if (string.IsNullOrWhiteSpace(loaded.CloudProvider))
                            loaded.CloudProvider = "siliconflow";
                        if (string.IsNullOrWhiteSpace(loaded.LocalEngine))
                            loaded.LocalEngine = "whisper";
                        loaded.Save();
                    }
                    // 1.3.1 迁移：新增推理设备 / 线程 / 实时预览开关。
                    // 默认 cpu + 自动线程，保持与 1.3.0 一致的行为，不改变用户既有体验。
                    if (loaded.ConfigVersion < 5)
                    {
                        loaded.ConfigVersion = 5;
                        if (string.IsNullOrWhiteSpace(loaded.InferenceDevice))
                            loaded.InferenceDevice = "cpu";
                        loaded.Save();
                    }
                    // 1.3.3 迁移：语义断句参数（默认值即推荐值，不改变旧配置的行为语义）。
                    if (loaded.ConfigVersion < 7)
                    {
                        loaded.ConfigVersion = 7;
                        if (loaded.CommitSilenceMs <= 0) loaded.CommitSilenceMs = 300;
                        if (loaded.LongPauseMs <= 0) loaded.LongPauseMs = 1200;
                        if (loaded.MaxPendingSeconds <= 0) loaded.MaxPendingSeconds = 25;
                        loaded.Save();
                    }
                    // 1.3.5 迁移：定稿判定参数（句号后还有字 + 稳定 1 秒）。
                    // 旧配置没有这些键，按推荐值写回；老用户升级后直接就是新行为。
                    if (loaded.ConfigVersion < 8)
                    {
                        loaded.ConfigVersion = 8;
                        if (loaded.CommitStableMs <= 0) loaded.CommitStableMs = 1000;
                        if (loaded.MinCommitSeconds <= 0) loaded.MinCommitSeconds = 1.5;
                        if (loaded.SoftCapSeconds <= 0) loaded.SoftCapSeconds = 10;
                        if (loaded.EndPauseMs <= 0) loaded.EndPauseMs = 700;
                        loaded.Save();
                    }
                    // 1.3.2 迁移：人声分离后端与唱歌场景声纹开关。
                    // 默认 auto（有 UVR 就用 UVR）+ 歌曲模式不做声纹，直接修掉
                    // 「一首歌 15 个发言人」与「伴奏残留」两个反馈。
                    if (loaded.ConfigVersion < 6)
                    {
                        loaded.ConfigVersion = 6;
                        if (string.IsNullOrWhiteSpace(loaded.SeparationModel))
                            loaded.SeparationModel = "auto";
                        loaded.Save();
                    }
                    // 1.3.6 迁移：换人断句成为主依据，换人阈值 0.42 → 0.32。
                    // 只在「看起来没被手动改过」时改（仍等于旧默认值 0.42 的上下 0.03），
                    // 避免把用户自己调好的值覆盖掉。
                    if (loaded.ConfigVersion < 9)
                    {
                        loaded.ConfigVersion = 9;
                        if (Math.Abs(loaded.SpeakerChangeThreshold - 0.42) <= 0.03)
                            loaded.SpeakerChangeThreshold = 0.32;
                        loaded.Save();
                    }

                    // 1.3.15 迁移：参数保守收紧（只改仍等于旧默认值的项，不覆盖用户手调）。
                    // 依据：实测「识别中 · 26~30s」的长窗口最容易触发解码塌缩与断句漂移；
                    // 这里把上限从 25 s 收到 20 s、软上限 10 s → 9 s、尾部静音 700 → 650 ms，
                    // 幅度刻意保守，避免把正常长句切碎。
                    if (loaded.ConfigVersion < 11)
                    {
                        loaded.ConfigVersion = 11;
                        if (loaded.MaxPendingSeconds == 25) loaded.MaxPendingSeconds = 20;
                        if (Math.Abs(loaded.SoftCapSeconds - 10) < 0.01) loaded.SoftCapSeconds = 9;
                        if (loaded.EndPauseMs == 700) loaded.EndPauseMs = 650;
                        loaded.Save();
                    }

                    // 1.3.8 迁移：ONNX 后端显式化。老配置切到「智能分配」——
                    // 装了 GPU 加速包就自动把分离/声纹挪上 N 卡，没装则安全回退 CPU 并明示。
                    if (loaded.ConfigVersion < 10)
                    {
                        loaded.ConfigVersion = 10;
                        loaded.OnnxProvider = "smart";
                        loaded.Save();
                    }

                    // 1.3.19 迁移：内容驱动断句默认开启（新字段默认 true，老配置补写一次即可）。
                    if (loaded.ConfigVersion < 12)
                    {
                        loaded.ConfigVersion = 12;
                        loaded.ContentDrivenSegmentation = true;
                        loaded.Save();
                    }

                    return loaded;
                }
            }
        }
        catch
        {
            // 配置损坏时回退到默认值，不让程序启动失败
        }
        return new AppSettings { ConfigVersion = 12 };
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(ConfigDirectory);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch
        {
            // 无写权限时静默降级为内存配置
        }
    }
}
