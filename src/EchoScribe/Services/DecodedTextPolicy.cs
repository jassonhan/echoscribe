namespace EchoScribe.Services;

/// <summary>
/// 「同一窗口的两次解码该信哪个」（1.3.13）。
///
/// 背景：Whisper / SenseVoice 在 20~30 秒的音乐或长句里会**塌缩** —— 同一段音频，
/// 上一轮解出 150 个字，下一轮只吐最后一句。旧实现无条件用新结果覆盖：
/// 显示上「蓝字被吃掉」，提交时又只落这几个字、却把整段音频消费掉，用户和字幕都丢了内容。
///
/// 规则：新结果明显更短（&lt; 旧长度的 75%）且与旧结果共享前缀（说明是同一个窗口）时，
/// 保留更完整的那一次；否则用新的。
/// </summary>
public static class DecodedTextPolicy
{
    /// <summary>短到旧文本的这个比例以下，才算「塌缩」。</summary>
    public const double ShrinkRatio = 0.75;

    /// <summary>共享前缀至少达到这个比例，才认为是同一个窗口（不是换了一段话）。</summary>
    public const double PrefixRatio = 0.5;

    public static bool KeepPrevious(string? previous, string? current)
    {
        if (string.IsNullOrEmpty(previous) || string.IsNullOrEmpty(current)) return false;
        if (current.Length >= previous.Length * ShrinkRatio) return false;
        if (CommonPrefixRatio(previous, current) >= PrefixRatio) return true;
        // 1.3.19：尾部漂移型塌缩 —— 开头完整、结尾被模型「续写跑偏」（长窗前段一致、后段改写）。
        // 只在长度已经明显缩短（< 60%）且共享前缀 ≥ 65% 时才判定为同一段，避免误杀正常改名。
        return current.Length < previous.Length * 0.6 &&
               CommonPrefixRatio(previous, current) >= 0.65;
    }

    /// <summary>
    /// 1.3.18：这段文本是否已经停在完整句子 / 分句上（句末或逗号级标点收尾）。
    /// 用于「上一刀切在句界之后 → 后面如果仍是同一句（没出现句末标点），就等句末再切」。
    /// </summary>
    public static bool HasSentenceEnd(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string t = text.TrimEnd();
        char c = t[^1];
        return c is '。' or '！' or '？' or '!' or '?' or ';' or '；' or '.' or '…' or '，' or ',';
    }

    /// <summary>
    /// 1.3.21：「不再回退」—— LocalAgreement 思想（faster-whisper / whisper_streaming 同款）：
    /// 连续两轮解码一致的文本片段是**已确认**的，之后只往后追加，绝不回头改。
    ///
    /// 为什么必要：流式模型每轮看的都是同一个窗口，句子越长上下文越乱，末尾字会被改掉
    /// （「It took」→「I took」、「Just a little bit」→「cha a little bit」这类）。
    /// 旧实现把每轮结果整个当新结果，用户眼前的正确答案就被「删掉」了 —— 这正是
    /// 「某一段先出对、后来被替换成错词」的来源。
    /// </summary>
    /// <param name="stableText">已确认的稳定前缀（原文，含标点）。</param>
    /// <param name="current">本轮解码文本。</param>
    /// <returns>放行后的文本：稳定前缀原样保留 + 本轮在其后的新增内容。</returns>
    public static string EnforceStablePrefix(string? stableText, string? current)
    {
        if (string.IsNullOrEmpty(stableText)) return current ?? "";
        if (string.IsNullOrEmpty(current)) return stableText;

        // ① 本轮仍以稳定前缀开头（忽略标点/大小写差异）：安全，只需保留我们的原文写法
        string curNorm = NormalizeForPrefix(current);
        string stableNorm = NormalizeForPrefix(stableText);
        if (curNorm.StartsWith(stableNorm, StringComparison.Ordinal))
        {
            // 原文后面的部分（从稳定前缀在 current 中的结束位置之后取）
            string rest = RestAfterNormalizedPrefix(current, stableNorm.Length);
            if (rest.Length == 0) return stableText;
            return stableText + rest;
        }

        // ② 本轮丢掉了稳定前缀（模型改写了已确认内容）：以稳定前缀为准。能确认后面有多少新内容就接上，
        //    不能确认（本轮几乎不含稳定前缀）就整轮丢弃 —— 已确认的文字绝不回退。
        int idx = curNorm.IndexOf(stableNorm, StringComparison.Ordinal);
        if (idx >= 0)
        {
            string rest = RestAfterNormalizedPrefix(current, idx + stableNorm.Length);
            return rest.Length == 0 ? stableText : stableText + rest;
        }
        // 本轮改写了已确认内容（常见：It took → I took、It took years → I take years）：
        // 找「本轮某个前缀」与「稳定前缀某个后缀」的最长匹配，匹配上的部分视为同一段话的重叠，
        // 其后就是本轮新说的内容；找不到像样的匹配 → 丢弃本轮（保留稳定前缀，绝不回退）。
        // 例：stable="ittookyears" cur="itookyearstounderstand" → 匹配 "tookyears"(9) / "yearstounderstand" 里 "yea…"。
        int overlapEnd = 0;
        int best = 0;
        for (int i = 0; i < curNorm.Length; i++)
        for (int j = 0; j < stableNorm.Length; j++)
        {
            int k = 0;
            while (i + k < curNorm.Length && j + k < stableNorm.Length && curNorm[i + k] == stableNorm[j + k]) k++;
            if (k > best && k >= 3) { best = k; overlapEnd = i + k; }
        }
        if (best >= 3 && overlapEnd > 0)
        {
            string rest = RestAfterNormalizedPrefix(current, overlapEnd);
            return rest.Length == 0 ? stableText : stableText + rest;
        }
        return stableText;
    }

    /// <summary>返回原文中「前 n 个有效字符」之后的剩余部分（保留原文标点与空白）。</summary>
    private static string RestAfterNormalizedPrefix(string text, int normalizedCount)
    {
        if (normalizedCount <= 0) return text;
        int n = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsLetterOrDigit(c) || c >= 0x2E80)
            {
                n++;
                if (n == normalizedCount) return text[(i + 1)..];
            }
        }
        return "";
    }

    /// <summary>1.3.21：去掉标点/空白/大小写后的字符序列，用于「稳定前缀」逐字比较。</summary>
    public static string NormalizeForPrefix(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (char c in text)
            if (char.IsLetterOrDigit(c) || c >= 0x2E80) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    /// <summary>
    /// 1.3.21：取原文中前 <paramref name="normalizedCount"/> 个「有效字符」组成的子串
    /// （即归一化长度 = normalizedCount 的最短原文前缀），用于把稳定前缀映射回可显示的原文。
    /// </summary>
    public static string PrefixOf(string? text, int normalizedCount)
    {
        if (string.IsNullOrEmpty(text) || normalizedCount <= 0) return "";
        int n = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsLetterOrDigit(c) || c >= 0x2E80)
            {
                n++;
                if (n == normalizedCount) return text[..(i + 1)];
            }
        }
        return text;
    }

    /// <summary>公共前缀占较短者的比例。</summary>
    public static double CommonPrefixRatio(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0;
        int n = Math.Min(a.Length, b.Length);
        int i = 0;
        while (i < n && a[i] == b[i]) i++;
        return i / (double)n;
    }
}
