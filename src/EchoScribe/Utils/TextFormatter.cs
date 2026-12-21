using System.Text;
using System.Text.RegularExpressions;

namespace EchoScribe.Utils;

/// <summary>
/// 识别文本后处理：清理 whisper 的空白/重复标点，补中文标点，按语义换行。
/// 语言参数正确时 whisper 本身就会输出标点，这里主要做兜底与可读性整理。
/// </summary>
public static partial class TextFormatter
{
    private const string TerminalPunctuation = "。！？!?….;；";
    private const string AllPunctuation = "，。！？、；：,.!?;:…—～\"'()（）「」《》";

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRun();

    [GeneratedRegex(@"(?<=[\u4e00-\u9fff])\s+(?=[\u4e00-\u9fff])")]
    private static partial Regex SpaceBetweenHan();

    [GeneratedRegex(@"([，。！？、；：,!?;:])\1+")]
    private static partial Regex RepeatedPunctuation();

    // 1.2.1：Whisper 在纯音乐/无语音窗口上会吐出「(字幕君: HELLO HELLO)」
    // 「(字幕里的词：… 曲：…)」这类训练语料里的字幕/元数据标注。
    // 括号内以这些关键词开头时，连同括号内容一起剔除（右括号允许缺失）。
    [GeneratedRegex(@"[\[(（]\s*(?:字幕君|字幕里的词|字幕|字幕组|字幕由|歌词|音乐|掌声|笑声|MUSIC|APPLAUSE|LAUGHTER|BLANK_AUDIO|silence)[^)）\]]{0,60}[\])）]?", RegexOptions.IgnoreCase)]
    private static partial Regex TagNoise();

    // 1.3.5：Whisper 会把非语音段落标成 *music*、[Music]、(applause)、♪♪ 这类注解，
    // 它们不是台词。整段只有注解时按幻觉丢弃，夹在正文里时剔掉。
    [GeneratedRegex(@"(?:\*|\u266a|\u266b)[^*\u266a\u266b]{0,40}(?:\*|\u266a|\u266b)")]
    private static partial Regex MusicAnnotation();

    [GeneratedRegex(@"^\s*[\[(（]?\s*(?:字幕|歌词|作词|作曲|词|曲|演唱|编曲|字幕君)\s*[:：]", RegexOptions.IgnoreCase)]
    private static partial Regex MetadataPrefix();

    [GeneratedRegex(@"[\s\p{P}\p{S}]+")]
    private static partial Regex NonContent();

    /// <summary>整理一段识别结果。chinese 决定是否使用中文标点。</summary>
    public static string Format(string? raw, string language, bool restorePunctuation)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";

        string s = raw.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        s = WhitespaceRun().Replace(s, " ");
        s = TagNoise().Replace(s, " ");
        s = MusicAnnotation().Replace(s, " ");
        s = WhitespaceRun().Replace(s, " ").Trim();
        s = SpaceBetweenHan().Replace(s, "");
        s = RepeatedPunctuation().Replace(s, "$1");
        s = Regex.Replace(s, @"\s+([，。！？、；：,!?;:])", "$1");
        s = s.Trim().Trim('　');
        if (s.Length == 0) return "";

        bool chinese = language is "zh" or "auto" or "";
        // whisper 中文输出常带半角逗号；含汉字时统一成中文全角标点。
        if (chinese && s.Any(ch => ch is >= '\u4e00' and <= '\u9fff'))
            s = ToChinesePunctuation(s);

        if (!restorePunctuation) return s;

        bool hasPunctuation = s.Any(ch => AllPunctuation.Contains(ch));
        if (!hasPunctuation && s.Length >= 10)
            s = InsertBreathCommas(s, chinese);

        char last = s[^1];
        if ("，,、；;：:".Contains(last))
            s = s[..^1] + (chinese ? "。" : ".");
        else if (!TerminalPunctuation.Contains(last))
            s += chinese ? "。" : ".";
        return s;
    }

    private static string ToChinesePunctuation(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            switch (ch)
            {
                case ',': sb.Append('，'); break;
                case '?': sb.Append('？'); break;
                case '!': sb.Append('！'); break;
                case ';': sb.Append('；'); break;
                case ':': sb.Append('：'); break;
                case '.':
                    // 小数点（如 3.14）保留半角，其余句号转全角
                    sb.Append(i + 1 < s.Length && char.IsDigit(s[i + 1]) ? '.' : '。');
                    break;
                default: sb.Append(ch); break;
            }
        }
        return RepeatedPunctuation().Replace(sb.ToString(), "$1");
    }

    /// <summary>中文里常做句子/分句起点的词，在这些词前加逗号最自然。</summary>
    private static readonly string[] ClauseStarters =
    {
        "但是", "但", "所以", "因为", "其实", "就是", "然后", "而且", "不过", "如果",
        "虽然", "并且", "可是", "于是", "因此", "另外", "比如", "例如", "还有", "同时"
    };

    /// <summary>
    /// 整段没有任何标点时补逗号（Paraformer 这类不输出标点的引擎靠它）。
    /// 中文不再「每 18 字硬插一个」——那会把词切成「你明，明很努力」「却总，是觉得」；
    /// 改成优先在语气助词后、分句起首词前插入。英文按词边界（空格）插入。
    /// </summary>
    private static string InsertBreathCommas(string text, bool chinese)
    {
        char comma = chinese ? '，' : ',';
        var sb = new StringBuilder(text.Length + 8);
        int since = 0;
        int inserted = 0;

        for (int i = 0; i < text.Length; i++)
        {
            sb.Append(text[i]);
            since++;
            if (inserted >= 6 || i >= text.Length - 4) continue;

            if (chinese)
            {
                bool particle = "的了着过吗呢吧啊呀嘛".Contains(text[i]);
                bool starter = i + 1 < text.Length && ClauseStarters.Any(w =>
                    i + 1 + w.Length <= text.Length &&
                    text.AsSpan(i + 1, w.Length).SequenceEqual(w));
                if ((particle && since >= 8) || (starter && since >= 6))
                {
                    sb.Append(comma);
                    since = 0;
                    inserted++;
                }
            }
            else
            {
                bool boundary = i + 1 < text.Length &&
                                (char.IsWhiteSpace(text[i + 1]) || char.IsPunctuation(text[i + 1]));
                if (since >= 18 && (boundary || since >= 26))
                {
                    sb.Append(comma);
                    since = 0;
                    inserted++;
                }
            }
        }
        return sb.ToString();
    }

    /// <summary>把长句按标点切成不超过 maxChars 的行，用于字幕与导出。</summary>
    public static string BreakLines(string text, int maxChars = 26)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length <= maxChars) return text;
        var lines = new List<string>();
        var current = new StringBuilder();
        foreach (char ch in text)
        {
            current.Append(ch);
            bool isBreak = "，。！？、；：,!?;:…".Contains(ch);
            if ((isBreak && current.Length >= maxChars / 2) || current.Length >= maxChars)
            {
                lines.Add(current.ToString().TrimEnd());
                current.Clear();
            }
        }
        if (current.Length > 0) lines.Add(current.ToString().TrimEnd());
        return string.Join(Environment.NewLine, lines);
    }

    private static readonly string[] HallucinationKeywords =
    {
        "字幕君", "字幕里的词", "字幕由", "字幕组", "字幕制作", "字幕志愿者",
        "请不吝点赞", "点赞订阅", "感谢观看", "谢谢观看",
        "Thank you for watching", "Thanks for watching",
        "Please subscribe", "Transcription by", "Subtitles by"
    };

    private static readonly string[] PromptLeakMarkers =
    {
        // Whisper 在纯音乐/静音窗口会直接复述（或改写）initial prompt；这同样是幻觉输出。
        // 1.3.5：实测英文歌里 whisper 吐出「请使用汉字并且继续写。」——旧列表只拦「请使用汉字并加上」，
        // 漏了改写版本，结果这一句被当成歌词落了盘。改成拦前缀「请使用汉字」。
        "请使用汉字", "以下是简体中文普通话的转写", "以下是普通话的转写",
        "加上逗号、句号、问号等中文标点", "继续写下去", "并且继续写",
        "Use Chinese punctuation", "Please use Chinese punctuation"
    };

    /// <summary>
    /// 判断一段文本是否是 whisper 在音乐/静音上的幻觉输出。
    /// 判据：字幕/歌词元数据关键词、元数据键+冒号开头、剔除括号标注后没有正文、
    /// 以及由同一短单元机械重复构成（HELLO HELLO HELLO / 小小小詞）。
    /// </summary>
    /// <param name="relaxRepetition">
    /// true 时跳过「机械重复」判定。歌曲模式下副歌本来就会重复同一句，
    /// 按重复判幻觉会把真正的歌词整段丢掉（--file-test 实测 16 段里 14 段被误杀）。
    /// 字幕组标签、词曲元数据、提示词复述这些硬垃圾仍然会拦。
    /// </param>
    // 1.3.4：句末标点必须包含半角句点 '.'。
    // 英文 / 韩文的 whisper、SenseVoice 输出都用 '.' 收句，漏掉它会让
    // 「已经说完一句」永远判不出来 → 语义提交失效 → 一个字都不落盘（实测英文 0 段）。
    // '.' 另有小数/版本号误判风险，统一由 IsSentenceEndAt 判定，不要直接数组包含。
    private static readonly char[] HardSentenceEnders = { '。', '！', '？', '!', '?', '；', ';', '…' };

    /// <summary>
    /// 位置 i 是否构成句末标点。
    /// '.' 只有「两侧不同时为数字」才算句末：3.14 / v1.3.4 / 12.30 不算，
    /// "where we begin." / "Hello. Next" 算。全角'。' 不受此限制。
    /// </summary>
    public static bool IsSentenceEndAt(string? text, int i)
    {
        if (string.IsNullOrEmpty(text) || i < 0 || i >= text.Length) return false;
        char c = text[i];
        if (c == '.')
        {
            bool digitsBothSides = i > 0 && i + 1 < text.Length &&
                                   char.IsDigit(text[i - 1]) && char.IsDigit(text[i + 1]);
            return !digitsBothSides;
        }
        return Array.IndexOf(HardSentenceEnders, c) >= 0;
    }

    /// <summary>文本是否以句末标点收尾（允许后面跟引号/括号/空白）。</summary>
    public static bool EndsSentence(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        int i = text.Length - 1;
        while (i >= 0 && (char.IsWhiteSpace(text[i]) || text[i] is '"' or '\'' or '\u201d' or '\u300d'
                          or ')' or '）' or '】' or '」' or '』' or ']' or '》'))
            i--;
        return i >= 0 && IsSentenceEndAt(text, i);
    }

    /// <summary>切句结果的一个跨度：在原文里的起止位置 + 是否以句末标点收尾。</summary>
    public readonly record struct SentenceSpan(string Text, int Start, int End, bool HasEnd);

    /// <summary>
    /// 与 <see cref="SplitSentences"/> 同一套切法，但保留每个句子在原文中的位置。
    /// 定稿判定需要「这句话后面还有没有别的字」以及「要消费到第几个字符」，
    /// 只拿到字符串是没法算的。
    /// </summary>
    public static IReadOnlyList<SentenceSpan> SplitSentenceSpans(string? text)
    {
        var result = new List<SentenceSpan>();
        if (string.IsNullOrWhiteSpace(text)) return result;

        int start = -1;
        for (int i = 0; i < text.Length; i++)
        {
            if (start < 0 && !char.IsWhiteSpace(text[i])) start = i;
            if (start < 0) continue;
            if (!IsSentenceEndAt(text, i)) continue;

            while (i + 1 < text.Length &&
                   (IsSentenceEndAt(text, i + 1) ||
                    text[i + 1] is '"' or '\u201d' or '\u300d' or ')' or '）' or '】' or '」' or '』' or ']'))
                i++;

            string sentence = text[start..(i + 1)].Trim();
            if (sentence.Length > 0)
                result.Add(new SentenceSpan(sentence, start, i + 1, true));
            start = -1;
        }

        if (start >= 0)
        {
            string tail = text[start..].Trim();
            if (tail.Length > 0)
                result.Add(new SentenceSpan(tail, start, text.Length, false));
        }
        return result;
    }

    /// <summary>
    /// 按句末标点把一段文本切成若干句（保留标点，丢弃空串）。
    /// 语义断句落盘时用它保证「一条记录 = 一句」，而不是一大坨 25 秒的字幕。
    /// 省略号「……」按一句处理，不会切成两个空串。
    /// </summary>
    public static IReadOnlyList<string> SplitSentences(string? text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;

        var sb = new StringBuilder();
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            sb.Append(c);
            if (!IsSentenceEndAt(text, i)) continue;

            // 连续标点（…… / ？！/ 。」）吸到同一句里
            while (i + 1 < text.Length &&
                   (IsSentenceEndAt(text, i + 1) ||
                    text[i + 1] is '"' or '\u201d' or '\u300d' or ')' or '）' or '】' or '」'))
            {
                sb.Append(text[++i]);
            }
            string sentence = sb.ToString().Trim();
            if (sentence.Length > 0) result.Add(sentence);
            sb.Clear();
        }

        string tail = sb.ToString().Trim();
        if (tail.Length > 0) result.Add(tail);   // 没有句末标点的残句
        return result;
    }

    /// <summary>这句话的「有效字数」与是否含汉字。</summary>
    public static (int Content, bool Cjk) MeasureSentence(string? sentence)
    {
        int content = 0;
        bool cjk = false;
        if (string.IsNullOrEmpty(sentence)) return (0, false);
        foreach (char c in sentence)
        {
            if (!char.IsLetterOrDigit(c)) continue;
            content++;
            if (c is >= '\u4e00' and <= '\u9fff') cjk = true;
        }
        return (content, cjk);
    }

    /// <summary>
    /// 把「太短的句子」并到相邻句子里。
    /// 模型经常在句首两三个字后面提前补一个句号（「其实。」「第一个想到。」），
    /// 切句时如果不合并，就会落出一条只有两三个字的字幕。
    /// </summary>
    public static List<string> MergeShortSentences(IReadOnlyList<string> sentences,
                                                   int minCjkChars = 5, int minLatinChars = 8)
    {
        var list = new List<string>(sentences.Count);
        var pending = new System.Text.StringBuilder();

        foreach (string sentence in sentences)
        {
            var (content, cjk) = MeasureSentence(sentence);
            int min = cjk ? minCjkChars : minLatinChars;
            if (content < min)
            {
                pending.Append(sentence);       // 太短：先攒着
                continue;
            }
            if (pending.Length > 0)
            {
                pending.Append(sentence);
                list.Add(pending.ToString());
                pending.Clear();
            }
            else list.Add(sentence);
        }

        if (pending.Length > 0)
        {
            if (list.Count > 0) list[^1] += pending.ToString();   // 尾巴太短：并到上一句
            else list.Add(pending.ToString());
        }
        return list;
    }

    /// <summary>文本里是否已经出现句末标点（决定能不能提前提交，不必等到硬上限）。</summary>
    public static bool HasSentenceEnd(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        for (int i = 0; i < text.Length; i++)
            if (IsSentenceEndAt(text, i)) return true;
        return false;
    }

    public static bool IsHallucination(string? text, bool relaxRepetition = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        string s = text.Trim();
        // 只剩标点/括号（例如刷掉字幕标注后残留的「。」）也算幻觉
        if (!s.Any(char.IsLetterOrDigit)) return true;

        // 「*music*」「♪♪」这类纯注解不是台词
        string withoutAnnotation = MusicAnnotation().Replace(s, " ");
        if (!withoutAnnotation.Any(char.IsLetterOrDigit)) return true;

        foreach (string kw in HallucinationKeywords)
            if (s.Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (string kw in PromptLeakMarkers)
            if (s.Contains(kw, StringComparison.OrdinalIgnoreCase)) return true;
        if (MetadataPrefix().IsMatch(s)) return true;

        string core = TagNoise().Replace(s, " ");
        core = Regex.Replace(core, @"[(\[（][^)\]）]{0,80}[)\]）]", " ");
        string plain = NonContent().Replace(core, "");
        // 只剩括号标注 / 标点，例如「(听不懂)。」「(音乐)。」
        if (plain.Length == 0) return true;
        if (s.Length >= 8 && plain.Length < 4) return true;

        string norm = NonContent().Replace(plain.Length >= 4 ? plain : s, "");
        if (norm.Length < 8) return false;

        // 「小小小詞」这类几乎只有一个字的堆砌（歌曲模式下也可能是真歌词，放过）
        if (!relaxRepetition && norm.Distinct().Count() <= 3) return true;

        if (relaxRepetition) return false;

        // 整段由同一短单元整除重复构成
        for (int len = 2; len <= Math.Min(12, norm.Length / 3); len++)
        {
            if (norm.Length % len != 0) continue;
            string unit = norm[..len];
            int reps = norm.Length / len;
            if (reps < 3) continue;
            bool allSame = true;
            for (int i = len; i < norm.Length; i += len)
                if (!norm.AsSpan(i, len).SequenceEqual(unit.AsSpan())) { allSame = false; break; }
            if (allSame) return true;
        }

        // 前缀连续重复（HELLOHELLOHELLO…），允许尾部有残留
        for (int len = 2; len <= Math.Min(10, norm.Length / 3); len++)
        {
            string unit = norm[..len];
            int reps = 1;
            for (int i = len; i + len <= norm.Length; i += len)
            {
                if (norm.AsSpan(i, len).SequenceEqual(unit.AsSpan())) reps++;
                else break;
            }
            if (reps >= 3 && reps * len >= norm.Length * 0.7) return true;
        }
        return false;
    }
}
