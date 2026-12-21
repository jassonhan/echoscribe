using EchoScribe.Utils;

namespace EchoScribe.Services;

/// <summary>
/// 定稿判定（1.3.5 重做）。纯逻辑，不碰音频；控制器与所有回归测试用的都是这一份。
///
/// 1.3.3/1.3.4 的病根是「解码文本里一出现句号就切」。而 SenseVoice / Whisper 都是
/// **增量解码**：缓冲区还只有 1.3 秒时，模型就敢在尾巴上补一个句号（「这个年代谁还。」），
/// 等下 3 秒音频进来，那个句号又跑到后面去了（「这个年代谁还会记得。」）。
/// 旧逻辑看见第一个句号就定稿 → 句中被切断、上句半句、下句重复。
///
/// 新规则（用户提的那条）：
///   ① 句号**后面必须还有别的字**（说明模型在继续往下说，这个句号不是尾部的猜测）；
///   ② 这个句子在**上一次解码**里也出现过、且已经稳定满 <see cref="StableMs"/> 毫秒；
///   ③ 真要收尾（后面确实没字了）时，必须等到尾部静音 <see cref="SilenceEndMs"/> 毫秒，
///      或者撞上软/硬上限。
/// 另外加了 <see cref="MinCommitSeconds"/>：单次定稿不许消费太少音频，
/// 否则音乐 / 唱歌会切出「The」「Yeah」这种 0.3 秒的碎片。
/// </summary>
public sealed class CommitPolicy
{
    /// <param name="Commit">是否定稿。</param>
    /// <param name="Chars">从解码文本头部算起，定稿多少个字符。</param>
    /// <param name="TakeSeconds">对应要消费的音频秒数（由字符占比折算）。</param>
    /// <param name="Force">true = 软/硬上限，必须整段落盘（调用方不要再做「完整句」过滤）。</param>
    /// <param name="Reason">判定依据，写进日志与测试报告。</param>
    public readonly record struct Opinion(bool Commit, int Chars, double TakeSeconds,
                                          bool Force, string Reason)
    {
        public static Opinion No(string reason) => new(false, 0, 0, false, reason);
    }

    // ---- 可调参数（测试会改，生产用默认值）----

    /// <summary>一句话要连续两次解码都对上、且隔这么久，才算「说完了」。</summary>
    public int StableMs { get; set; } = 1000;

    /// <summary>句号后面至少还要有这么多有效字符，才认为「后面还有话」。</summary>
    public int MinCharsAfterEnd { get; set; } = 2;

    /// <summary>
    /// 1.3.19：内容驱动断句 —— 句末稳定后先攒到 <see cref="ContentGrowSeconds"/> 再提交，
    /// 让一次停顿之后继续说的同一句并进同一条字幕（不再「一遇静音就整句落盘」把意群拦腰截断）。
    /// </summary>
    public bool ContentDriven { get; set; }
    /// <summary>句号已稳定后，最多等窗口再长这么多秒；到点仍提交（防止「一条字幕无限攒」）。</summary>
    public double ContentGrowSeconds { get; set; } = 4.0;
    /// <summary>句末稳定后最多再等这么久（毫秒），看下一句会不会在窗口里继续出来；到点就按当前句界提交。</summary>
    public double ContentGrowMs { get; set; } = 1600;
    /// <summary>句末已稳定时「等后续句」的起始时间（按句界字符位置记）。</summary>
    private readonly Dictionary<int, long> _contentGrowStartMs = new();

    /// <summary>单次定稿最少消费的音频秒数（防碎片）。</summary>
    public double MinCommitSeconds { get; set; } = 1.5;

    /// <summary>一直没有标点时，缓冲超过这个长度就按「稳定前缀」落盘。</summary>
    public double SoftCapSeconds { get; set; } = 10;

    /// <summary>绝对上限：到点必落，哪怕一个字都没有标点。</summary>
    public double HardCapSeconds { get; set; } = 25;

    /// <summary>尾部静音超过这个值，结尾那个句号才可信。</summary>
    public double SilenceEndMs { get; set; } = 700;

    /// <summary>软上限落盘时，稳定前缀至少要这么长才有意义。</summary>
    public int SoftCapMinChars { get; set; } = 8;

    // ---- 换人断句（1.3.6）----

    /// <summary>
    /// 换人点是否直接触发定稿。说话人变了，上一句必然已经说完 ——
    /// 这比「猜句号站不站得住」可靠得多，所以它的优先级高于一切标点规则。
    /// </summary>
    public bool BreakOnSpeakerChange { get; set; } = true;

    /// <summary>换人点至少要走到这么远才允许切（太靠前说明是误判或口气词）。</summary>
    public double MinSpeakerBreakSeconds { get; set; } = 0.8;

    /// <summary>换人处定稿至少要有这么多有效字符（防碎片）。</summary>
    public int MinSpeakerBreakChars { get; set; } = 4;

    /// <summary>
    /// 一个「句子」至少要有多长才值得单独成条。
    /// 模型常在句首两个字后面提前补句号（「其实。」「第一个想到。」），
    /// 这种 2~4 字的「句子」不切断，让它并到下一句里。
    /// 中文按字数算，英文按字符数算（约 2~3 个单词）。
    /// </summary>
    public int MinSentenceCjkChars { get; set; } = 5;
    public int MinSentenceLatinChars { get; set; } = 8;

    // ---- 状态 ----

    private readonly Dictionary<string, long> _sentenceFirstSeen = new(StringComparer.Ordinal);
    private string _lastText = "";
    private string _lastTextNorm = "";
    private long _lastAtMs;
    private int _stableChars;
    private long _stableAtMs;

    /// <summary>见过标点没有：Paraformer 这类引擎一次都不会给，用停顿收尾即可。</summary>
    private bool _sawPunctuation;
    private int _decodes;

    /// <summary>两次解码共同前缀的长度（「模型已经不再改口」的部分）。</summary>
    public int StableChars => _stableChars;

    /// <summary>已观察到的「完整句」条数，用于日志/测试。</summary>
    public int SeenSentences => _sentenceFirstSeen.Count;

    public void Reset()
    {
        _sentenceFirstSeen.Clear();
        _contentGrowStartMs.Clear();
        _sawPunctuation = false;
        _decodes = 0;
        _lastText = "";
        _lastTextNorm = "";
        _lastAtMs = 0;
        _stableChars = 0;
        _stableAtMs = 0;
    }

    /// <summary>
    /// 提交之后把「没被消费的尾巴」喂回来：它已经在上一轮解码里出现过，
    /// 记进 _lastText 就能让下一次解码立刻建立稳定前缀，不必再等一秒。
    /// </summary>
    public void Rebase(string remainderText, long nowMs)
    {
        // 提交后尾巴是新窗口，旧的「等后续句」计时作废（字符位置已经变了）
        _contentGrowStartMs.Clear();
        _lastText = remainderText ?? "";
        _lastTextNorm = Normalize(_lastText);
        _lastAtMs = nowMs;
        _stableChars = _lastText.Length;
        _stableAtMs = nowMs;
    }

    /// <summary>
    /// 喂一次解码结果，问「现在能不能定稿、定到哪里」。
    /// </summary>
    /// <param name="text">本次解码（已做预览清洗）的完整文本。</param>
    /// <param name="decodedSec">这段文本对应的音频秒数（快照长度，不是未提交总长）。</param>
    /// <param name="pendingSec">未提交音频总长（判断软硬上限用）。</param>
    /// <param name="tailSilenceMs">尾部连续静音毫秒数。</param>
    /// <param name="nowMs">单调时钟（毫秒）。</param>
    /// <param name="speakerBoundarySec">
    /// 窗口内的换人时刻（秒，相对解码起点）；-1 = 没探测到 / 没开说话人分离。
    /// 1.3.6：换人是**最强边界**，一旦命中直接定稿，不再等句号稳定。
    /// </param>
    public Opinion Evaluate(string? text, double decodedSec, double pendingSec,
                            double tailSilenceMs, long nowMs, double speakerBoundarySec = -1)
    {
        if (string.IsNullOrWhiteSpace(text) || decodedSec <= 0)
            return Opinion.No("空文本");

        _decodes++;
        if (!_sawPunctuation && text.Any(c => c is '。' or '，' or '！' or '？' or ',' or '.' or '、' or '?' or '!'))
            _sawPunctuation = true;

        UpdateStability(text, nowMs);

        // ---- 换人：最强边界，优先级高于任何标点规则 ----
        if (BreakOnSpeakerChange && speakerBoundarySec > 0)
        {
            var (chars, seconds) = SpeakerCut(text, decodedSec, speakerBoundarySec);
            if (chars > 0)
                return new Opinion(true, chars, seconds, false,
                                   $"换人断句（{speakerBoundarySec:0.00} s 处切换）");
        }

        var spans = TextFormatter.SplitSentenceSpans(text);
        int commitEnd = 0;
        string reason = "";

        for (int i = 0; i < spans.Count; i++)
        {
            var span = spans[i];
            if (!span.HasEnd) continue;

            string key = Normalize(span.Text);
            if (key.Length == 0) continue;

            if (!LongEnough(span.Text)) continue;   // 太短：多半是提前补的句号，不切

            if (!_sentenceFirstSeen.TryGetValue(key, out long first))
            {
                // 1.3.11：模型在长窗口里会把同一句改一两个字（「一切遵循」→「一切遵从」，
                // 或者断句位置挪一格）。旧实现用**精确 key**，一改就当成新句子 →
                // age 永远从 0 开始 → 这句永远等不到 StableMs → 窗口一路涨到软/硬上限，
                // 而窗口越长解码越飘，形成「越等越不稳、越不稳越要等」的正反馈。
                // 这里加一层模糊匹配：只要和某句足够像，就继承它的首见时间。
                long fuzzy = MatchSeenSentence(key);
                if (fuzzy >= 0)
                {
                    first = fuzzy;
                    _sentenceFirstSeen[key] = fuzzy;   // 新写法也登记，后面命中更快
                }
                else
                {
                    if (_sentenceFirstSeen.Count > 512) _sentenceFirstSeen.Clear();
                    _sentenceFirstSeen[key] = nowMs;
                    continue;                       // 第一次见到：先记下，等它活到 StableMs
                }
            }

            long age = nowMs - first;
            bool isTail = i == spans.Count - 1;
            int after = text.Length - span.End;
            // ① 句号后面还有实字 → 模型在继续往下说，这个句号站得住
            bool followedByText = !isTail &&
                                  CountContent(text.AsSpan(span.End, after)) >= MinCharsAfterEnd;
            // ② 或者后面确实没字了，但已经静了够久（真停顿）
            bool endedBySilence = tailSilenceMs >= SilenceEndMs;

            if (age >= StableMs && (followedByText || endedBySilence))
            {
                commitEnd = span.End;
                reason = followedByText ? $"句末稳定 {age} ms + 后续 {after} 字" : $"句末 + 静音 {tailSilenceMs:0} ms";
            }
        }

        if (commitEnd > 0)
        {
            // 1.3.19：内容驱动 = 「先攒到 soft cap 再按完整句切」。
            // 用户在连续叙述（停顿 0.3~0.8 s）时，模型窗口里往往已经有 2~4 个完整句；
            // 旧行为一见到第一句的句号（稳定 1 s）就先切走这一句，剩下的音频进下一窗后
            // 重新解码：上下文被切断 → 人名/数字/句首词被改掉（「其实原因往往不在于努力本身」
            // 变成「其实原因往往…」）。改为攒到 soft cap（9 s）再由下面 ④ 按**完整句子**切，
            // 一次解码覆盖整个逻辑段，切点仍在句号后，不会拦腰截断。
            // 尾部已经安静（说话人明显停了）时仍立即提交，不拖延迟。
            if (ContentDriven && pendingSec < SoftCapSeconds &&
                tailSilenceMs < SilenceEndMs * 2 && commitEnd >= text.Length - 1)
                return Opinion.No($"句末已稳定，攒到整段再切（窗口 {pendingSec:0.0} s）");
            // 1.3.19：句界在窗口中间、后面还有内容时，内容驱动也别提前切 —— 但要按**剩余量隔离**：
            //   · 剩余够长（≥3 s / ≥10 字）：它自己就能站稳，别等（「Friends … long time.」后接
            //     「When I was young…」这种整句，下一窗完整解码，句首不丢）；
            //   · 剩余太少（<3 s）：单独解它会把句首吃掉（实测 "single afternoon…" 被截成
            //     "…is not built." + "single afternoon…" 两条、还丢 "in a"）。只有这种情况才等整段。
            // 1.3.19 实测：Whisper 的段级时间戳会让「When」落在窗口起点之前，只提交这一句时
            // 剩余音频交给下一窗，句首词就被吞（"When I was young" → "I was young"）。
            // 因此内容驱动在所有「句界后还有内容」的情况都等整段（soft cap / 长静音）再切。
            if (ContentDriven && pendingSec < SoftCapSeconds && tailSilenceMs < SilenceEndMs * 2 &&
                commitEnd < text.Length - 1)
                return Opinion.No($"句界后可续，攒到整段再切（窗口 {pendingSec:0.0} s）");
            // 1.3.19：软上限以上直接走下面的整句/稳定前缀切分（不再被完整句优先条件拖到 HardCap）
            if (ContentDriven && pendingSec >= SoftCapSeconds)
                goto SoftCapCut;
            return Make(commitEnd, text, decodedSec, false, reason);
        }

        // ---- 没有站得住的句号：靠「真停顿」与上限兜底，绝不空等 ----

        // ① 无标点引擎（Paraformer）：它从不给标点，听换气就够，别等 10 秒软上限。
        if (!_sawPunctuation && _decodes >= 2 &&
            tailSilenceMs >= Math.Min(SilenceEndMs, 350) &&
            CountContent(text.AsSpan()) >= SoftCapMinChars)
            return Make(text.Length, text, decodedSec, false,
                        $"停顿收尾（静音 {tailSilenceMs:0} ms · 该引擎不输出标点）");

        // ② 真停顿收尾：静音 ≥ EndPauseMs 说明说话人自己在这儿断了。
        // 1.3.19：内容驱动模式下，停顿后如果窗口还没到 soft cap，先不切 —— 下一个词可能马上接上，
        // 等标点出现时上一句会和后半句一起成句（这才是「意群」）。到 soft cap 时走 ④ 的稳定前缀切分。
        if (!ContentDriven && tailSilenceMs >= SilenceEndMs && CountContent(text.AsSpan()) >= SoftCapMinChars)
            return Make(text.Length, text, decodedSec, false, $"停顿收尾（静音 {tailSilenceMs:0} ms）");

        // ③ 短回复也要能落盘：「好的」后面静了 1.4 秒以上就是真说完了，
        //    不该因为字数少被并进下一句（聊天/口述场景很常见）。
        if (!ContentDriven && tailSilenceMs >= SilenceEndMs * 2 && CountContent(text.AsSpan()) >= 2)
            return Make(text.Length, text, decodedSec, false,
                        $"短句 + 长静音 {tailSilenceMs:0} ms 收尾");
        // 1.3.19：内容驱动时，长静音（≥2×EndPause）视为说话人告一段落，整段提交（不攒到 soft cap）。
        if (ContentDriven && tailSilenceMs >= SilenceEndMs * 2 && CountContent(text.AsSpan()) >= 2)
            return Make(text.Length, text, decodedSec, false,
                        $"长静音 {tailSilenceMs:0} ms 收尾");

        // ④ 上限兜底
        if (pendingSec >= HardCapSeconds)
            return Make(text.Length, text, decodedSec, true, $"硬上限 {HardCapSeconds:0} s");

                SoftCapCut:
        if (pendingSec >= SoftCapSeconds)
        {
            // 1.3.19：内容驱动 —— 软上限一律整窗提交（Force）。
            // 按「最后一个完整句」留尾巴切，留下的那段音频只有几秒，下一窗从句子中间开始解码：
            // 英文实测丢掉句首（「When I was young」→「I was young」）、中文把两个短句粘成病句
            // （「…或举个例子。」）还凭空长出词。整窗提交让下一窗从全新起点解码，文本与音频一一对应。
            if (ContentDriven)
                return Make(text.Length, text, decodedSec, true,
                            $"软上限 {SoftCapSeconds:0} s · 整窗提交");
            // 旧行为（内容驱动关）也退回「字符占比切」的老路径，不再按 SoftCut 猜断点
            int cut = SoftCut(text, _stableChars);
            if (cut >= SoftCapMinChars)
                return Make(cut, text, decodedSec, false, $"软上限 {SoftCapSeconds:0} s · 稳定前缀 {cut} 字");
            return Make(text.Length, text, decodedSec, true,
                        $"软上限 {SoftCapSeconds:0} s · 无自然断点，整窗提交");
        }

        return Opinion.No($"等待句末稳定（稳定前缀 {_stableChars} 字）");
    }

    /// <summary>
    /// 换人断句的切点。
    ///
    /// 换人点是**音频位置**，文本只能按「字符 × 时间占比」折算成字符位置，
    /// 这一步天然有 ±1~2 字的误差（英文词更长、中文标点不发声）。
    /// 所以折算完要往回找最近的标点/空格/逗号：宁可把一两个字留给下一段
    /// （重叠去重会处理），也不要把半句话切给下一个人。
    /// </summary>
    /// <summary>
    /// 模糊句匹配（1.3.11）：返回「这句话其实之前出现过」的首见时间，没有则 -1。
    /// 用字符二元组 Dice 系数，抗「中间改一个字」这类抖动；太短的句子不参与
    /// （4 字以下的像「好的」「真的」互相都像，模糊匹配只会误判）。
    /// </summary>
    private long MatchSeenSentence(string key)
    {
        if (key.Length < SentenceMatchMinLen) return -1;
        long bestFirst = -1;
        double best = 0;
        foreach (var kv in _sentenceFirstSeen)
        {
            if (kv.Key.Length < SentenceMatchMinLen) continue;
            if (Math.Abs(kv.Key.Length - key.Length) > Math.Max(3, key.Length / 3)) continue;
            double score = Similarity(kv.Key, key);
            if (score > best) { best = score; bestFirst = kv.Value; }
        }
        return best >= SentenceMatchScore ? bestFirst : -1;
    }

    /// <summary>1.3.19：文本里最后一个完整句子的结束位置（句末标点收尾，且后面还有内容）。找不到返回 0。</summary>
    private int LastSentenceEnd(string text)
    {
        int best = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            bool end = c is '。' or '！' or '？' or '!' or '?' or '；' or ';' ||
                       (c == '.' && (i == text.Length - 1 || char.IsWhiteSpace(text[i + 1])));
            if (!end) continue;
            int cut = i + 1;
            // 句号后面还有实字 → 这是一个完整句子的结束；句子本身也要够长
            if (CountContent(text.AsSpan(cut)) >= MinCharsAfterEnd && CountContent(text.AsSpan(0, cut)) >= SoftCapMinChars)
                best = cut;
        }
        return best;
    }

    /// <summary>字符二元组 Dice 系数；单字/空串退化成全等判断。</summary>
    private static double Similarity(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        if (a == b) return 1;
        if (a.Length < 2 || b.Length < 2) return 0;

        var setA = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i + 1 < a.Length; i++) setA.Add(a.Substring(i, 2));
        int hit = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i + 1 < b.Length; i++)
        {
            string g = b.Substring(i, 2);
            if (setA.Contains(g) && seen.Add(g)) hit++;
        }
        return 2.0 * hit / (setA.Count + (b.Length - 1));
    }

    /// <summary>模糊匹配的相似度下限（4~6 字句改 1 个字约 0.67，能对上；两句无关的一般 &lt; 0.3）。</summary>
    private const double SentenceMatchScore = 0.62;
    private const int SentenceMatchMinLen = 4;

    private (int Chars, double Seconds) SpeakerCut(string text, double decodedSec, double boundarySec)
    {
        if (boundarySec < MinSpeakerBreakSeconds) return (0, 0);   // 太靠前：多半是误判
        if (boundarySec >= decodedSec - 0.15) return (0, 0);       // 边界贴在窗口末尾，交给下一轮

        int raw = (int)Math.Round(text.Length * (boundarySec / decodedSec));
        raw = Math.Clamp(raw, 0, text.Length);
        if (raw == 0) return (0, 0);

        int window = Math.Max(2, raw / 6);
        int cut = raw;
        for (int i = raw - 1; i >= Math.Max(1, raw - window); i--)
        {
            if (TextFormatter.IsSentenceEndAt(text, i) ||
                text[i] is '，' or ',' or '、' or ';' or '；' or ':' or '：' || char.IsWhiteSpace(text[i]))
            {
                cut = i + 1;
                break;
            }
        }

        if (CountContent(text.AsSpan(0, cut)) < MinSpeakerBreakChars) return (0, 0);
        return (cut, boundarySec);
    }

    private Opinion Make(int chars, string text, double decodedSec, bool force, string reason)
    {
        chars = Math.Clamp(chars, 0, text.Length);
        if (chars == 0) return Opinion.No(reason);
        double take = decodedSec * (chars / (double)text.Length);
        if (!force && take < MinCommitSeconds)
            return Opinion.No($"{reason}，但只够 {take:0.0} s（< {MinCommitSeconds:0.0} s）");
        return new Opinion(true, chars, take, force, reason);
    }

    /// <summary>
    /// 记录「两次解码一致的前缀」。模型改写前面的字（很少见）时重置计时。
    /// </summary>
    private void UpdateStability(string text, long nowMs)
    {
        if (_lastText.Length == 0)
        {
            _stableChars = 0;
            _stableAtMs = nowMs;
        }
        else
        {
            int common = CommonPrefix(_lastText, text);
            if (common < _stableChars) _stableAtMs = nowMs;      // 改口了，重新计时
            else if (common > _stableChars) _stableAtMs = nowMs; // 又稳住了，续上
            _stableChars = common;
        }
        _lastText = text;
        _lastTextNorm = Normalize(text);
        _lastAtMs = nowMs;
    }

    /// <summary>
    /// 软上限的切点。1.3.5 第一版是在「稳定前缀」里切，实测在歌里会切出
    /// 「beneath」「with every」「staunch」这种 1 秒的碎块 —— 因为音乐里模型一直在改口，
    /// 稳定前缀只有几个字。改成在**整段解码文本**里从尾部往前找自然断点：
    /// 句末标点 &gt; 逗号（歌词换行）&gt; 空格；都没有就整段落盘。
    /// </summary>
    private static int SoftCut(string text, int stableChars)
    {
        int limit = text.Length;
        if (limit == 0) return 0;
        int floor = Math.Clamp(stableChars / 2, 4, Math.Max(4, limit - 1));

        for (int i = limit - 1; i >= floor; i--)
            if (TextFormatter.IsSentenceEndAt(text, i)) return i + 1;

        for (int i = limit - 1; i >= floor; i--)
            if (text[i] is '，' or ',' or '、' or ';' or '；' or ':' or '：') return i + 1;

        for (int i = limit - 1; i >= floor; i--)
            if (char.IsWhiteSpace(text[i]) && i > 0) return i;

        return limit;
    }

    /// <summary>这句话够不够长到可以独立成条。</summary>
    private bool LongEnough(string sentence)
    {
        int content = 0;
        bool cjk = false;
        foreach (char c in sentence)
        {
            if (!char.IsLetterOrDigit(c)) continue;
            content++;
            if (c is >= '\u4e00' and <= '\u9fff') cjk = true;
        }
        return content >= (cjk ? MinSentenceCjkChars : MinSentenceLatinChars);
    }

    private static int CountContent(ReadOnlySpan<char> s)
    {
        int n = 0;
        foreach (char c in s)
            if (char.IsLetterOrDigit(c)) n++;
        return n;
    }

    private static int CommonPrefix(string a, string b)
    {
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++)
            if (a[i] != b[i]) return i;
        return n;
    }

    /// <summary>句子键：去标点/空白，只留字母数字，用来判断「还是同一句」。</summary>
    internal static string Normalize(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (char c in s)
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }
}
