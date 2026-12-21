using System.Text;

namespace EchoScribe.Services;

/// <summary>
/// 相邻两次定稿的重叠削除（1.3.5）。
///
/// 定稿窗口按字符占比折算，边界天然会重复几十~几百毫秒；不做处理就会出现
/// 「She grew」+「She grew beneath」+「She grew in thought…」这样的连环重复。
/// 旧实现只比较**原始尾部 24 个字符**，一旦尾部带空格/标点就匹配不上（实测漏删），
/// 这里改成先归一化成「字母数字」再找最长后缀-前缀重叠，然后把重叠量映射回原文位置。
/// </summary>
public static class TextStitcher
{
    private const int TailChars = 32;
    /// <summary>
    /// 1.3.21：重叠门槛从 3 提到 4（中文 4 字 / 英文约 1 个词）。3 个字符太容易误伤
    /// （「The」「的」「一个」这类真实重复会被当成重叠削掉 —— 用户看到的就是「刚吐出来的词被删」）。
    /// 英文再加一道：重叠必须落在词边界上（前后不是字母），避免 "the" 这种半个词被当重叠。
    /// </summary>
    private const int MinOverlap = 4;

    /// <summary>削掉与上次输出重复的开头，并把新的尾部记回 <paramref name="tail"/>。</summary>
    public static string Strip(string text, ref string tail)
    {
        if (string.IsNullOrEmpty(text)) return text;
        string result = text;
        if (!string.IsNullOrEmpty(tail))
        {
            int overlap = LongestOverlap(tail, text);
            if (overlap >= MinOverlap)
            {
                // 把「归一化字符数」的重叠映射回原文下标：跳过前 overlap 个有效字符
                int consumed = 0, index = 0;
                while (index < text.Length && consumed < overlap)
                {
                    if (char.IsLetterOrDigit(text[index])) consumed++;
                    index++;
                }
                result = text[index..].TrimStart(' ', '，', ',', '、', '。', '.');
            }
        }
        // 整句都被判成重复：宁可重复，也不丢这一条（旧实现虽然保留，但已把 tail 记成「重复后的空尾」）
        if (result.Length == 0) result = text;
        string trimmed = result.Trim();
        tail = trimmed.Length <= TailChars ? trimmed : trimmed[^TailChars..];
        return result;
    }

    /// <summary>tail 的后缀 与 text 的前缀 在归一化后最长重叠多少个字符。</summary>
    private static int LongestOverlap(string tail, string text)
    {
        string a = Normalize(tail);
        string b = Normalize(text);
        int max = Math.Min(a.Length, b.Length);
        for (int k = max; k >= MinOverlap; k--)
        {
            if (a.AsSpan(a.Length - k).SequenceEqual(b.AsSpan(0, k)))
            {
                // 1.3.21：拉丁文字要求重叠落在词边界（k 个字符里两端不能是「半个词」）
                if (IsLatin(a[^k]) || IsLatin(b[k - 1]))
                {
                    bool headOk = k == a.Length || !IsLatin(a[a.Length - k - 1]) || !IsLatin(a[^k]);
                    bool tailOk = k == b.Length || !IsLatin(b[k]) || !IsLatin(b[k - 1]);
                    if (!(headOk && tailOk)) continue;
                }
                return k;
            }
        }
        return 0;
    }

    private static bool IsLatin(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';

    /// <summary>
    /// 1.3.11：纯函数版「削掉与已定稿尾巴重叠的开头」，用于**预览**（不改 tail 状态）。
    ///
    /// 提交时消费多少音频是按「字符占比」折算的（<see cref="CommitPolicy"/> 的 TakeSeconds），
    /// 天然有几十~几百毫秒误差，于是下一次解码窗口的头往往还带着刚定稿的内容。
    /// 以前这段重叠会原样画进蓝色待定文本里 —— 用户看到的就是「刚说对的一句又被重说一遍、
    /// 而且措辞还变了」。这里把它削掉；全被削光说明这段音频都是已定稿内容，返回空串即可。
    /// </summary>
    public static string StripLeadingOverlap(string text, string previousTail)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(previousTail)) return text;
        int overlap = LongestOverlap(previousTail, text);
        if (overlap < MinOverlap) return text;

        int consumed = 0, index = 0;
        while (index < text.Length && consumed < overlap)
        {
            if (char.IsLetterOrDigit(text[index])) consumed++;
            index++;
        }
        return text[index..].TrimStart(' ', '，', ',', '、', '。', '.');
    }

    public static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }
}
