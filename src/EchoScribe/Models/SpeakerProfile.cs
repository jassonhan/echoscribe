using System.Text.Json.Serialization;

namespace EchoScribe.Models;

/// <summary>一条采集到的语音样本（16 kHz 单声道 WAV，每个人最多保留 10 条）。</summary>
public sealed class SpeakerSample
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime Timestamp { get; set; } = DateTime.Now;
    /// <summary>相对 SpeakerService.SamplesDirectory 的文件名</summary>
    public string WavFile { get; set; } = "";
    public double DurationSeconds { get; set; }
    public string Text { get; set; } = "";
    public string Source { get; set; } = "";
    public float[] Embedding { get; set; } = [];

    [JsonIgnore] public string TimeText => Timestamp.ToString("MM-dd HH:mm:ss");
    [JsonIgnore] public string DurationText => $"{DurationSeconds:0.0} 秒";
    [JsonIgnore]
    public string Preview => string.IsNullOrWhiteSpace(Text)
        ? "（该片段未识别出文字）"
        : Text.Length > 42 ? Text[..42] + "…" : Text;
}

/// <summary>一个被识别出来的说话人档案。</summary>
public sealed class SpeakerProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "发言人 1";
    /// <summary>自定义头像文件名（相对于 AvatarsDirectory）；空 = 使用姓名首字 + 主题色</summary>
    public string AvatarPath { get; set; } = "";
    public string ColorHex { get; set; } = "#5B8CFF";
    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime LastSeen { get; set; } = DateTime.Now;
    public int SegmentCount { get; set; }
    /// <summary>
    /// 1.3.1：由 Identify 自动建出来、但还没拿到任何有效语音样本的临时档案。
    /// 这类档案不落盘、不出现在人物列表里 —— 之前 ASR 判定为幻觉 / 失败时
    /// 会留下「0 段发言 · 0 条样本」的幽灵人物，根因就是它被提前 Save 了。
    /// </summary>
    public bool Tentative { get; set; }
    public float[] Centroid { get; set; } = [];
    public List<SpeakerSample> Samples { get; set; } = [];

    [JsonIgnore]
    public string Initial => string.IsNullOrWhiteSpace(Name)
        ? "?" : Name.Trim()[..1].ToUpperInvariant();
    [JsonIgnore] public int SampleCount => Samples.Count;
    [JsonIgnore] public string LastSeenText => LastSeen.ToString("MM-dd HH:mm");
    [JsonIgnore] public string StatsText => $"{SegmentCount} 段发言 · {SampleCount} 条样本 · 最近 {LastSeenText}";
    [JsonIgnore] public bool HasCustomAvatar => !string.IsNullOrWhiteSpace(AvatarPath);
    [JsonIgnore]
    public string AvatarUri => string.IsNullOrWhiteSpace(AvatarPath)
        ? ""
        : System.IO.Path.Combine(AppSettings.ConfigDirectory, "speakers", "avatars", AvatarPath);
}
