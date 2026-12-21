using System.Text;
using EchoScribe.Models;

namespace EchoScribe.Utils;

public static class SrtExporter
{
    public static string Build(IEnumerable<TranscriptEntry> entries)
    {
        var sb = new StringBuilder();
        int i = 1;
        foreach (var e in entries)
        {
            TimeSpan start = e.Offset;
            TimeSpan end = start + (e.Duration > TimeSpan.Zero ? e.Duration : TimeSpan.FromSeconds(2));
            sb.Append(i++).Append('\n');
            sb.Append(Format(start)).Append(" --> ").Append(Format(end)).Append('\n');
            sb.Append(TextFormatter.BreakLines(e.DisplayText, 24).Replace("\r\n", "\n")).Append("\n\n");
        }
        return sb.ToString();
    }

    public static string PlainText(IEnumerable<TranscriptEntry> entries) =>
        string.Join(Environment.NewLine + Environment.NewLine,
            entries.Select(e => $"[{e.TimeText}] {TextFormatter.BreakLines(e.DisplayText, 32)}"));

    private static string Format(TimeSpan t) =>
        $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}";
}
