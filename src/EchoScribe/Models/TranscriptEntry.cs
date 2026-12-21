using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace EchoScribe.Models;

/// <summary>一条转写结果。实现属性通知，重命名人物后字幕里的名字会立刻刷新。</summary>
public sealed class TranscriptEntry : INotifyPropertyChanged
{
    private string _text = "";
    private string _speakerName = "";
    private string _speakerColor = "";

    public int Index { get; set; }
    public DateTime Timestamp { get; set; }
    public TimeSpan Offset { get; set; }
    public TimeSpan Duration { get; set; }
    public string Source { get; set; } = "";
    public string Language { get; set; } = "";
    public double ProcessingMs { get; set; }

    public string Text
    {
        get => _text;
        set { _text = value; OnPropertyChanged(); OnPropertyChanged(nameof(DisplayText)); }
    }

    public string SpeakerId { get; set; } = "";
    public string SampleId { get; set; } = "";

    public string SpeakerName
    {
        get => _speakerName;
        set
        {
            _speakerName = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSpeaker));
            OnPropertyChanged(nameof(DisplayText));
        }
    }

    public string SpeakerColor
    {
        get => _speakerColor;
        set { _speakerColor = value; OnPropertyChanged(); }
    }

    public bool HasSpeaker => !string.IsNullOrEmpty(SpeakerId);
    public string DisplayText => HasSpeaker ? $"{SpeakerName}：{Text}" : Text;

    public string TimeText => $"{Offset:hh\\:mm\\:ss}";
    public string ClockText => Timestamp.ToString("HH:mm:ss");
    public string MetaText => $"{ClockText}  ·  {Source}  ·  {ProcessingMs:0} ms";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>合并 / 拆分人物后由 UI 调用，重挂发言人归属。</summary>
    public void Reassign(string id, string name, string color)
    {
        SpeakerId = id;
        SpeakerName = name;
        SpeakerColor = color;
    }
}
