using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Point = System.Windows.Point;
using Brushes = System.Windows.Media.Brushes;

namespace EchoScribe.Utils;

/// <summary>
/// TextBlock 没有公开的「点坐标 → 字符下标」API（那是 TextBox 的 GetCharacterIndexFromPoint），
/// 这里用 FormattedText 按同样字体/字号/行高/可用宽度**复刻它的换行**，再把手点位置映射到字符。
///
/// 适用范围：纯文本（多个 Run 只是颜色不同，不影响排版）+ TextBlock 显式设置 LineHeight 的场景，
/// 也就是 1.3.6 起「转写草稿」的预览写法。只在用户点击时调用，不参与渲染热路径。
/// </summary>
public static class TextBlockHitTester
{
    /// <summary>点击点（相对 TextBlock）→ 字符下标 + 该字符的相对矩形。</summary>
    public static bool TryHitCharacter(TextBlock tb, string text, Point point,
                                       out int charIndex, out Rect charRect)
    {
        charIndex = -1;
        charRect = Rect.Empty;
        if (tb == null || string.IsNullOrEmpty(text)) return false;

        var layout = BuildLayout(tb, text);
        if (layout == null || layout.Lines.Count == 0) return false;

        double lineHeight = layout.LineHeight;
        int lineIdx = (int)(point.Y / lineHeight);
        // 点在文本下方空白处：不钳到最后一行，直接判不命中（否则点空白也会弹词）
        if (lineIdx < 0 || lineIdx >= layout.Lines.Count) return false;
        var (ls, le) = layout.Lines[lineIdx];
        if (le <= ls) { charIndex = ls; charRect = new Rect(0, lineIdx * lineHeight, 2, lineHeight); return true; }

        double x = Math.Max(0, point.X);
        // 点在这一行文字右侧的空白里：同样不命中
        if (x > layout.Measure(text.Substring(ls, le - ls)) + 6) return false;
        // 行内二分前缀宽度
        int lo = 0, hi = le - ls - 1, rel = 0;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            double w = layout.Measure(text.Substring(ls, mid + 1));
            if (w <= x) { rel = mid; lo = mid + 1; }
            else hi = mid - 1;
        }

        charIndex = ls + rel;
        double x0 = rel == 0 ? 0 : layout.Measure(text.Substring(ls, rel));
        double x1 = layout.Measure(text.Substring(ls, rel + 1));
        charRect = new Rect(x0, lineIdx * lineHeight, Math.Max(2, x1 - x0), lineHeight);
        return true;
    }

    /// <summary>字符下标 → 所在英文单词 + 该词相对 TextBlock 的矩形。</summary>
    public static bool TryWordAt(TextBlock tb, string text, int charIndex,
                                 out string word, out Rect wordRect)
    {
        word = "";
        wordRect = Rect.Empty;
        if (tb == null || string.IsNullOrEmpty(text)) return false;
        if (charIndex < 0 || charIndex >= text.Length) return false;
        if (!IsWordChar(text[charIndex])) return false;

        int start = charIndex, end = charIndex + 1;
        while (start > 0 && IsWordChar(text[start - 1])) start--;
        while (end < text.Length && IsWordChar(text[end])) end++;
        string raw = text.Substring(start, end - start);
        string clean = EchoScribe.Services.DictService.NormalizeWord(raw);
        if (clean.Length == 0) return false;
        word = clean;

        var layout = BuildLayout(tb, text);
        if (layout == null) return false;
        int lineIdx = -1;
        for (int i = 0; i < layout.Lines.Count; i++)
            if (start >= layout.Lines[i].start && start < layout.Lines[i].end) { lineIdx = i; break; }
        if (lineIdx < 0) return false;
        var (ls, _) = layout.Lines[lineIdx];
        double x0 = layout.Measure(text.Substring(ls, start - ls));
        double x1 = layout.Measure(text.Substring(ls, end - ls));
        wordRect = new Rect(x0, lineIdx * layout.LineHeight,
                            Math.Max(6, x1 - x0), layout.LineHeight);
        return true;
    }

    private static bool IsWordChar(char c) =>
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '-' || c == '\'';

    /// <summary>自检用：按同样的排版规则算行数（不点击，只排版）。</summary>
    public static int CountLines(TextBlock tb, string text) =>
        BuildLayout(tb, text)?.Lines.Count ?? 0;

    // ---------------------------------------------------------------- layout

    private sealed class Layout
    {
        public required TextBlock Owner;
        public required string Text;
        public required double LineHeight;
        public required FormattedText Probe;      // 共享 MaxTextWidth，只换 Text 重建
        public List<(int start, int end)> Lines = new();

        /// <summary>单行文本的前缀宽度（解除限宽，量真实宽度）。</summary>
        public double Measure(string s)
        {
            if (s.Length == 0) return 0;
            var ft = Build(s);
            ft.MaxTextWidth = MeasureWidth;
            return ft.WidthIncludingTrailingWhitespace;
        }

        /// <summary>判断一行放不放得下：WPF 不计行尾空白，这里同样削掉再量。</summary>
        public double MeasureTrim(string s)
        {
            int end = s.Length;
            while (end > 0 && char.IsWhiteSpace(s[end - 1])) end--;
            if (end == 0) return 0;
            var ft = Build(s[..end]);
            ft.MaxTextWidth = MeasureWidth;
            return ft.Width;
        }

        public double MaxWidth => Probe.MaxTextWidth;

        /// <summary>量真实宽度用的「无限宽」（WPF 的 paragraphWidth 上限约 3.58e6）。</summary>
        private const double MeasureWidth = 1_000_000;

        public FormattedText Build(string s) => new(
            s, CultureInfo.CurrentUICulture, Owner.FlowDirection,
            new Typeface(Owner.FontFamily, Owner.FontStyle, Owner.FontWeight, Owner.FontStretch),
            Owner.FontSize, Brushes.Black, VisualTreeHelper.GetDpi(Owner).PixelsPerDip)
        {
            MaxTextWidth = Probe.MaxTextWidth,
            LineHeight = LineHeight
        };
    }

    /// <summary>中日韩文字：可以逐字换行（WPF 对 CJK 就是这么断的）。</summary>
    private static bool IsCjk(char c) =>
        (c >= 0x2E80 && c <= 0x9FFF) ||      // CJK 部首/汉字
        (c >= 0x3000 && c <= 0x303F) ||      // CJK 标点
        (c >= 0x3040 && c <= 0x30FF) ||      // 假名
        (c >= 0xAC00 && c <= 0xD7AF) ||      // 谚文
        (c >= 0xFF00 && c <= 0xFFEF);        // 全角

    /// <summary>取下一个「不可分割单元」的结束位置：空白串、CJK 单字、或一个拉丁词（含连字符）。</summary>
    private static int NextTokenEnd(string text, int pos, int limit)
    {
        char c = text[pos];
        if (char.IsWhiteSpace(c))
        {
            int i = pos;
            while (i < limit && char.IsWhiteSpace(text[i])) i++;
            return i;
        }
        if (IsCjk(c)) return pos + 1;
        int j = pos;
        while (j < limit && !char.IsWhiteSpace(text[j]) && !IsCjk(text[j])) j++;
        return j;
    }

    private static Layout? BuildLayout(TextBlock tb, string text)
    {
        double maxWidth = tb.ActualWidth;
        if (maxWidth <= 4) return null;
        double lineHeight = tb.LineHeight;
        if (double.IsNaN(lineHeight) || lineHeight <= 0) lineHeight = tb.FontSize * 1.7;

        // 同一次点击会调用两次（取字符 + 取词矩形），缓存一份排版结果即可
        if (_cache != null && _cache.Text == text &&
            Math.Abs(_cache.MaxWidth - maxWidth) < 0.5 &&
            Math.Abs(_cache.LineHeight - lineHeight) < 0.01 &&
            string.Equals(_cache.Owner.FontFamily.Source, tb.FontFamily.Source, StringComparison.Ordinal) &&
            Math.Abs(_cache.Owner.FontSize - tb.FontSize) < 0.01)
            return _cache;

        var probe = new FormattedText(
            "x", CultureInfo.CurrentUICulture, tb.FlowDirection,
            new Typeface(tb.FontFamily, tb.FontStyle, tb.FontWeight, tb.FontStretch),
            tb.FontSize, Brushes.Black, VisualTreeHelper.GetDpi(tb).PixelsPerDip)
        { MaxTextWidth = maxWidth, LineHeight = lineHeight };

        var layout = new Layout { Owner = tb, Text = text, LineHeight = lineHeight, Probe = probe };

        // 按**词边界**贪心换行：逐个 token 试加，超出宽度就在 token 前断行。
        // （1.3.12 修：以前按字符硬切，行内能多塞半个单词 → 行数与 WPF 实际渲染越差越远，
        //   点第 6 行的 where 会落到第 8 行的 are。）
        int pos = 0;
        while (pos < text.Length)
        {
            int nl = text.IndexOf('\n', pos);
            int paraEnd = nl < 0 ? text.Length : nl;

            while (pos < paraEnd)
            {
                int lineStart = pos;
                int fit = pos;
                int cursor = pos;
                while (cursor < paraEnd)
                {
                    int next = NextTokenEnd(text, cursor, paraEnd);
                    if (layout.MeasureTrim(text.Substring(lineStart, next - lineStart)) <= layout.MaxWidth + 0.5)
                    {
                        fit = next;
                        cursor = next;
                    }
                    else break;
                }
                if (fit == lineStart) fit = Math.Min(paraEnd, lineStart + 1);

                // 行尾空白不属于这一行（WPF 也是这么算的），但游标要吃掉它
                int end = fit;
                while (end > lineStart && char.IsWhiteSpace(text[end - 1])) end--;
                if (end == lineStart) end = fit;

                layout.Lines.Add((lineStart, end));
                pos = fit;
            }
            if (nl < 0) break;
            if (paraEnd == pos) layout.Lines.Add((pos, pos));   // 空行也占一行（点它不命中词）
            pos = nl + 1;
        }
        _cache = layout;
        return layout;
    }

    /// <summary>上一次的排版结果（同一次点击里取字符和取词矩形会各调一次）。</summary>
    private static Layout? _cache;
}
