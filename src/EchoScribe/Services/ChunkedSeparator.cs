namespace EchoScribe.Services;

/// <summary>
/// 增量人声分离（1.3.5）。
///
/// 为什么需要它：UVR 分离 10 秒音频约 2.3 秒（RTF ≈ 0.23）。定稿判定要求
/// 反复解码同一个不断变长的窗口，如果每次都对整窗重新分离，歌曲模式的总开销是
/// 「窗口 / 解码间隔 × 0.23」，实测 90 秒歌要跑 478 秒（RTF 5.3），实时完全跟不上。
///
/// 做法：按「不重叠块 + 0.25 秒交叉淡化」缓存分离结果。
///   - 窗口起点没变、只是变长 → 只分离新增的那一段（O(新增)，带 1 秒交叉淡化）；
///   - 已经分离过的区间 → 直接切片复用；
///   - 窗口整体前移 / 跳跃 → 丢掉旧缓存，重新分离。
/// 这样总开销 ≈ O(音频长度) × 0.23，与解码频率无关。
/// </summary>
public sealed class ChunkedSeparator
{
    private const int SampleRate = VadSegmenter.SampleRate;
    private const int OverlapSamples = SampleRate;       // 1 s 交叉淡化（块边界更平滑，实测 0.25 s 会降低识别率）
    private const int MaxBufferSamples = SampleRate * 60;

    private readonly VocalSeparator _separator;
    private readonly List<float> _buffer = new();
    private long _start = -1;      // _buffer[0] 对应的绝对样本号（会话内累计）

    public ChunkedSeparator(VocalSeparator separator)
    {
        _separator = separator;
    }

    public int SeparateCalls { get; private set; }
    public long SamplesSeparated { get; private set; }

    /// <summary>
    /// 取 <paramref name="pcm"/> 对应区间（绝对位置 [absStart, absStart+pcm.Length)）的分离结果。
    /// </summary>
    public float[] Get(long absStart, float[] pcm)
    {
        if (pcm.Length == 0) return pcm;

        // 命中缓存：整段都在已分离区间内
        long end = _start + _buffer.Count;
        if (_start >= 0 && absStart >= _start && absStart + pcm.Length <= end)
        {
            int offset = (int)(absStart - _start);
            var slice = new float[pcm.Length];
            _buffer.CopyTo(offset, slice, 0, pcm.Length);
            return slice;
        }

        // 可以续接：窗口起点在缓存内，只是尾巴变长了
        if (_start >= 0 && absStart >= _start && absStart < end)
        {
            int overlap = (int)Math.Min(OverlapSamples, end - absStart);
            long freshStartAbs = end - overlap;                 // 从缓存末尾回退 0.25 s
            int freshStartInPcm = (int)(freshStartAbs - absStart);
            if (freshStartInPcm < 0) freshStartInPcm = 0;

            var fresh = new float[pcm.Length - freshStartInPcm];
            Array.Copy(pcm, freshStartInPcm, fresh, 0, fresh.Length);
            var separatedFresh = Separate(fresh);

            // 交叉淡化：重叠区线性混合，避免块边界出现「咔」声
            int keep = (int)(end - _start);
            if (overlap > 0 && separatedFresh.Length >= overlap)
            {
                int baseIndex = keep - overlap;
                for (int i = 0; i < overlap; i++)
                {
                    float t = (i + 1f) / (overlap + 1f);
                    _buffer[baseIndex + i] = _buffer[baseIndex + i] * (1 - t) + separatedFresh[i] * t;
                }
                TrimTo(MaxBufferSamples);
                Append(separatedFresh.AsSpan(overlap));
            }
            else
            {
                TrimTo(MaxBufferSamples);
                Append(separatedFresh);
            }

            int off = (int)(absStart - _start);
            var result = new float[pcm.Length];
            _buffer.CopyTo(off, result, 0, pcm.Length);
            return result;
        }

        // 全新窗口（起点前移或跳跃）：整段重新分离
        _buffer.Clear();
        _start = absStart;
        var whole = Separate(pcm);
        _buffer.AddRange(whole);
        return whole;
    }

    private float[] Separate(float[] pcm)
    {
        SeparateCalls++;
        SamplesSeparated += pcm.Length;
        return _separator.Separate(pcm);
    }

    private void Append(ReadOnlySpan<float> tail)
    {
        foreach (float v in tail) _buffer.Add(v);
    }

    /// <summary>只保留最近 maxSamples 个样本（窗口前缀会被提交而失效）。</summary>
    private void TrimTo(int maxSamples)
    {
        if (_buffer.Count <= maxSamples) return;
        int drop = _buffer.Count - maxSamples;
        _buffer.RemoveRange(0, drop);
        _start += drop;
    }

    /// <summary>窗口起点前移后，把已经提交的部分丢掉，避免缓存无限增长。</summary>
    public void DropBefore(long absSample)
    {
        if (_start < 0) return;
        long end = _start + _buffer.Count;
        if (absSample <= _start) return;
        if (absSample >= end)
        {
            _buffer.Clear();
            _start = absSample;
            return;
        }
        int drop = (int)(absSample - _start);
        _buffer.RemoveRange(0, drop);
        _start = absSample;
    }
}
