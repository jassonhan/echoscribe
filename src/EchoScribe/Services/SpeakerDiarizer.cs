using EchoScribe.Services;

namespace EchoScribe.Services;

/// <summary>一段已经确定说话人归属的音频（可直接送 ASR）。</summary>
public sealed record SpeakerChunk(
    float[] Samples,
    TimeSpan Offset,
    TimeSpan Duration,
    string SpeakerId,
    string SpeakerName,
    string ColorHex,
    string SampleId,
    float[] Embedding)
{
    public SpeakerMatch ToMatch() =>
        new(SpeakerId, SpeakerName, ColorHex, Embedding, SampleId);
}

/// <summary>
/// 段内说话人二次切分：VAD 只按静音切段，一段里可能连着两个人说话。
/// 这里用滑动窗口提取声纹，检测相邻窗口的说话人变化点，
/// 在变化点处把音频切开，再分别送给 whisper，从源头上避免文字被错误连在一起。
/// </summary>
public sealed class SpeakerDiarizer
{
    private const int WindowSamples = 24000;   // 1.5 s
    private const int HopSamples = 12000;      // 0.75 s
    private const int MinChunkSamples = 12800; // 0.8 s
    private const int MinGapSamples = 19200;   // 1.2 s
    private const int MinReliableChunkSamples = 32000; // 2.0 s：短于此不独立送 ASR
    private const int RefineHalfSamples = 16000;       // 切点精修搜索范围 ±1.0 s
    private const int EnergyFrameSamples = 320;        // 20 ms 能量帧

    private readonly SpeakerService _service;

    public SpeakerDiarizer(SpeakerService service) => _service = service;

    public List<SpeakerChunk> Split(VadSegment segment)
    {
        float[] pcm = segment.Samples;
        var raw = new List<SpeakerChunk>();
        if (pcm.Length < WindowSamples * 2)
        {
            raw.Add(MakeChunk(pcm, 0, segment, null));
            return raw;
        }

        var windows = new List<(int Start, float[] Emb)>();
        for (int start = 0; start + WindowSamples <= pcm.Length; start += HopSamples)
        {
            var slice = new float[WindowSamples];
            Array.Copy(pcm, start, slice, 0, WindowSamples);
            windows.Add((start, _service.Embedder.Extract(slice)));
        }
        if (windows.Count < 2)
        {
            raw.Add(MakeChunk(pcm, 0, segment, null));
            return raw;
        }

        var cuts = new List<int>();
        double threshold = _service.ChangeThreshold;
        for (int i = 0; i + 1 < windows.Count; i++)
        {
            float[] a = windows[i].Emb, b = windows[i + 1].Emb;
            if (IsZero(a) || IsZero(b)) continue;
            double distance = 1.0 - SpeakerMath.Cosine(a, b);
            if (distance <= threshold) continue;
            int rawPos = windows[i].Start + (WindowSamples + HopSamples) / 2;
            if (rawPos <= 0 || rawPos >= pcm.Length - MinChunkSamples) continue;
            // 滑动窗口只能把变化点定位到 0.75 s 网格上；说话人轮换通常伴随短暂停顿，
            // 在附近找能量最低的帧作为真正的切点，避免把上一个人最后的字切进下一段。
            int pos = RefineCut(pcm, rawPos);
            if (pos <= 0 || pos >= pcm.Length - MinChunkSamples) continue;
            if (cuts.Count == 0 || pos - cuts[^1] >= MinGapSamples) cuts.Add(pos);
        }

        // 过短的区间并回前一段：短音频的声纹向量不稳定，独立识别容易凭空多出
        // 一个「发言人 N」，而且把半句话单独送进 whisper 会丢字。
        var bounds = new List<int> { 0 };
        foreach (int cut in cuts)
        {
            if (cut - bounds[^1] < MinReliableChunkSamples) continue;
            bounds.Add(cut);
        }
        if (bounds.Count > 1 && pcm.Length - bounds[^1] < MinReliableChunkSamples)
            bounds.RemoveAt(bounds.Count - 1);
        bounds.Add(pcm.Length);

        for (int i = 0; i + 1 < bounds.Count; i++)
        {
            int from = bounds[i], to = bounds[i + 1];
            if (to - from < MinChunkSamples)
            {
                // 太短的碎片并回上一段，避免把一句话切碎导致 ASR 丢字
                if (raw.Count > 0)
                {
                    var last = raw[^1];
                    var joined = new float[last.Samples.Length + (to - from)];
                    last.Samples.CopyTo(joined, 0);
                    Array.Copy(pcm, from, joined, last.Samples.Length, to - from);
                    raw[^1] = last with
                    {
                        Samples = joined,
                        Duration = TimeSpan.FromSeconds(joined.Length / (double)VadSegmenter.SampleRate)
                    };
                    continue;
                }
                to = Math.Min(pcm.Length, from + MinChunkSamples);
            }
            var part = new float[to - from];
            Array.Copy(pcm, from, part, 0, part.Length);
            raw.Add(MakeChunk(part, from, segment, null));
        }

        // 相邻子段若属于同一人，重新拼回一段，减少 whisper 固定开销
        var merged = new List<SpeakerChunk>();
        foreach (var c in raw)
        {
            if (merged.Count > 0 && merged[^1].SpeakerId == c.SpeakerId)
            {
                var prev = merged[^1];
                var joined = new float[prev.Samples.Length + c.Samples.Length];
                prev.Samples.CopyTo(joined, 0);
                c.Samples.CopyTo(joined, prev.Samples.Length);
                merged[^1] = prev with
                {
                    Samples = joined,
                    Duration = TimeSpan.FromSeconds(joined.Length / (double)VadSegmenter.SampleRate)
                };
            }
            else merged.Add(c);
        }
        return merged.Count > 0 ? merged : raw;
    }

    private SpeakerChunk MakeChunk(float[] part, int startSample, VadSegment segment,
                                   float[]? precomputed)
    {
        float[] emb = precomputed ?? _service.Embedder.Extract(part);
        var match = _service.Identify(part, DateTime.Now, emb);
        return new SpeakerChunk(
            part,
            segment.Offset + TimeSpan.FromSeconds(startSample / (double)VadSegmenter.SampleRate),
            TimeSpan.FromSeconds(part.Length / (double)VadSegmenter.SampleRate),
            match.Id, match.Name, match.ColorHex, match.SampleId, match.Embedding);
    }

    /// <summary>
    /// 把粗定位的变化点对齐到附近真正的停顿处；只有确实存在明显静音才移动，
    /// 否则保留原位置，避免连续语音被词间低能量带偏。
    /// </summary>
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
        return bestEnergy < mean * 0.2 ? best : pos;
    }

    private static bool IsZero(float[] v)
    {
        for (int i = 0; i < v.Length; i++) if (v[i] != 0) return false;
        return true;
    }
}
