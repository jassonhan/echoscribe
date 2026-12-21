using EchoScribe.Services;

namespace EchoScribe.Services;

/// <summary>
/// 换人探测（1.3.6）：只回答「这段待提交音频里有没有换人、换在第几秒」，
/// **不建档案、不改声纹库**，纯只读。
///
/// 为什么不直接复用 <see cref="SpeakerDiarizer.Split"/>：
///   Split 是「定稿之后」按段切人的，它需要先有段边界；
///   而「换人断句」要求**在定稿之前**就知道换人点，否则顺序反了 ——
///   永远是先按标点把句子切碎，再回头去认人。
///
/// 抑制误判的三道闸（调低阈值后必须靠这三道兜住，否则会句中断开）：
///   ① 余弦距离 &gt; <c>threshold</c>；
///   ② 换过来的人要「站得住」：后面还有窗口，且那个窗口与前面的人仍然不同
///      （单帧音色抖动、清辅音、吸气都会被 ① 抓到，但撑不过 ②）；
///   ③ 两边都能匹配到已有档案时，要求档案 id 必须不同
///      （同一个人音量变化能让距离超过 0.32，但 id 一样，直接否掉）。
///
/// 窗口网格对齐到**绝对样本号**，所以缓存可以跨窗口复用：
/// 缓冲每长 0.45 秒只新增 0~1 个窗口的 embedding，而不是每次把 15 秒重扫一遍。
/// </summary>
public sealed class SpeakerBoundaryScanner
{
    private const int WindowSamples = 24000;   // 1.5 s，与 SpeakerDiarizer 一致
    private const int HopSamples = 12000;      // 0.75 s
    private const int EnergyFrameSamples = 320; // 20 ms，切点精修用
    private const int RefineHalfSamples = 8000; // ±0.5 s
    private const int MaxCache = 512;

    private readonly SpeakerService _service;
    private readonly Dictionary<long, float[]> _cache = new();

    public SpeakerBoundaryScanner(SpeakerService service) => _service = service;

    /// <summary>实际做了多少次声纹提取（测试用作性能断言）。</summary>
    public int ExtractCalls { get; private set; }

    /// <summary>缓存里有多少个窗口向量。</summary>
    public int CachedWindows => _cache.Count;

    /// <summary>
    /// 扫描一段音频里的换人点。
    /// </summary>
    /// <param name="pcm">待提交窗口（16 kHz 单声道）。</param>
    /// <param name="absStart">窗口第一个样本在整场会话里的绝对样本号（缓存键用）。</param>
    /// <param name="threshold">换人阈值（1 - 余弦相似度，越小越敏感）。</param>
    /// <returns>相对 <paramref name="pcm"/> 起点的换人时刻（秒），升序。</returns>
    public IReadOnlyList<double> Scan(float[] pcm, long absStart, double threshold)
    {
        var result = new List<double>();
        if (pcm == null || pcm.Length < WindowSamples * 2) return result;

        threshold = Math.Clamp(threshold, 0.05, 1.2);
        long absEnd = absStart + pcm.Length;

        // 网格：g = k * Hop，且 [g, g+Window) 完全落在窗口内
        long firstK = (absStart + HopSamples - 1) / HopSamples;
        long lastK = (absEnd - WindowSamples) / HopSamples;
        if (lastK < firstK + 1) return result;

        var points = new List<(long Abs, float[] Emb)>();
        for (long k = firstK; k <= lastK; k++)
        {
            long g = k * HopSamples;
            points.Add((g, EmbedAt(pcm, absStart, g)));
        }

        for (int i = 0; i + 1 < points.Count; i++)
        {
            float[] a = points[i].Emb, b = points[i + 1].Emb;
            if (IsZero(a) || IsZero(b)) continue;

            double distance = 1.0 - SpeakerMath.Cosine(a, b);
            if (distance <= threshold) continue;

            // ② 换过来的人必须站得住：再往后一个窗口也要跟前面的人不同
            if (i + 2 < points.Count)
            {
                float[] c = points[i + 2].Emb;
                if (!IsZero(c) && 1.0 - SpeakerMath.Cosine(a, c) <= threshold * 0.75) continue;
            }

            // ③ 两边都能认出档案时，要求不是同一个人
            if (SameKnownPerson(pcm, absStart, points[i].Abs, points[i + 1].Abs, a, b)) continue;

            long rawPos = points[i].Abs + (WindowSamples + HopSamples) / 2;
            int local = (int)(rawPos - absStart);
            if (local <= 0 || local >= pcm.Length) continue;
            int refined = RefineCut(pcm, local);
            double sec = (refined > 0 ? refined : local) / (double)VadSegmenter.SampleRate;

            if (result.Count == 0 || sec - result[^1] >= 0.75) result.Add(sec);
        }
        return result;
    }

    /// <summary>清空缓存（换模型 / 重新开始聆听时调用）。</summary>
    public void Reset()
    {
        _cache.Clear();
        ExtractCalls = 0;
    }

    private float[] EmbedAt(float[] pcm, long absStart, long g)
    {
        if (_cache.TryGetValue(g, out var cached)) return cached;

        int offset = (int)(g - absStart);
        if (offset < 0 || offset + WindowSamples > pcm.Length) return Array.Empty<float>();

        var slice = new float[WindowSamples];
        Array.Copy(pcm, offset, slice, 0, WindowSamples);
        float[] emb = _service.Embedder.Extract(slice);
        ExtractCalls++;

        if (_cache.Count >= MaxCache) TrimCache();
        _cache[g] = emb;
        return emb;
    }

    /// <summary>缓存满了就丢掉最旧的一半（网格单调前进，旧窗口不会再回来）。</summary>
    private void TrimCache()
    {
        var keys = new List<long>(_cache.Keys);
        keys.Sort();
        for (int i = 0; i < keys.Count / 2; i++) _cache.Remove(keys[i]);
    }

    /// <summary>两个窗口都能匹配到同一个已有档案 → 不是换人，是同一个人音量/音色在动。</summary>
    private bool SameKnownPerson(float[] pcm, long absStart, long gA, long gB,
                                 float[] embA, float[] embB)
    {
        try
        {
            var a = MatchAt(pcm, absStart, gA, embA);
            var b = MatchAt(pcm, absStart, gB, embB);
            return a != null && b != null && a.Id == b.Id;
        }
        catch
        {
            return false;   // 声纹后端异常时不要影响主链路，退回纯距离判定
        }
    }

    private SpeakerMatch? MatchAt(float[] pcm, long absStart, long g, float[] emb)
    {
        int offset = (int)(g - absStart);
        if (offset < 0 || offset + WindowSamples > pcm.Length) return null;
        var slice = new float[WindowSamples];
        Array.Copy(pcm, offset, slice, 0, WindowSamples);
        return _service.TryMatchExisting(slice, emb);
    }

    /// <summary>把切点挪到附近能量最低的 20 ms 帧（换人通常伴一次换气）。</summary>
    private static int RefineCut(float[] pcm, int pos)
    {
        int from = Math.Max(1, pos - RefineHalfSamples);
        int to = Math.Min(pcm.Length - EnergyFrameSamples, pos + RefineHalfSamples);
        if (to <= from) return pos;

        int best = pos;
        double bestEnergy = double.MaxValue, sum = 0;
        int frames = 0;
        for (int s = from; s <= to; s += EnergyFrameSamples)
        {
            double e = 0;
            for (int i = 0; i < EnergyFrameSamples; i++) e += (double)pcm[s + i] * pcm[s + i];
            sum += e; frames++;
            if (e < bestEnergy) { bestEnergy = e; best = s; }
        }
        double mean = sum / Math.Max(1, frames);
        return bestEnergy < mean * 0.25 ? best : pos;
    }

    private static bool IsZero(float[] v)
    {
        for (int i = 0; i < v.Length; i++) if (v[i] != 0) return false;
        return true;
    }
}
