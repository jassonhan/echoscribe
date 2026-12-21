namespace EchoScribe.Utils;

/// <summary>
/// 长音频切块（1.3.15）。
///
/// 教训：分块解码时**不能靠重叠 + 文本去重**。实测 0.5 s 重叠去重匹配不上（两三个字），
/// 2 s 重叠又让 Whisper 在边界复读（「就算不得了,就算不得了…」），CER 从 10% 涨到 39%。
///
/// 正确做法：在**静音处**切，块之间不重叠。静音点由 20 ms 窗口的 RMS 找，
/// 只在目标长度附近 ±4 s 的范围内搜索，保证每块长度可控。
/// </summary>
public static class LongAudioSplitter
{
    private const int FrameSamples = 320;        // 20 ms @16 kHz

    /// <summary>把 pcm 切成若干块，每块 ≤ maxChunkSamples，尽量在静音处断开。</summary>
    public static List<float[]> Split(float[] pcm, int maxChunkSamples)
    {
        var result = new List<float[]>();
        if (pcm.Length == 0) return result;
        if (pcm.Length <= maxChunkSamples)
        {
            result.Add(pcm);
            return result;
        }

        int searchSpan = 16000 * 4;              // 在目标点前后 4 秒内找静音
        int pos = 0;
        while (pcm.Length - pos > maxChunkSamples)
        {
            int target = pos + maxChunkSamples;
            int from = Math.Max(pos + maxChunkSamples / 2, target - searchSpan);
            int to = Math.Min(pcm.Length - 1, target);

            int cut = FindQuietest(pcm, from, to);
            if (cut <= pos + FrameSamples) cut = target;    // 没找到像样的静音：退回硬切
            var chunk = new float[cut - pos];
            Array.Copy(pcm, pos, chunk, 0, chunk.Length);
            result.Add(chunk);
            pos = cut;
        }
        if (pos < pcm.Length)
        {
            var tail = new float[pcm.Length - pos];
            Array.Copy(pcm, pos, tail, 0, tail.Length);
            result.Add(tail);
        }
        return result;
    }

    /// <summary>
    /// 按「停顿」切成话语（1.3.15 精修正解）：
    /// 精修没有实时延迟压力，不需要 28 秒硬窗口 —— 应该像人一样「一句一句」地解。
    /// 规则：连续静音 ≥ minSilenceMs 就断开；单句超过 maxUtteranceSec 才强制切。
    /// </summary>
    public static List<float[]> SplitUtterances(float[] pcm, int minSilenceMs = 500, int maxUtteranceSec = 25)
    {
        var result = new List<float[]>();
        if (pcm.Length == 0) return result;
        int total = pcm.Length;

        // 逐帧 RMS → 自适应阈值（取 95 分位的 8%，下限 0.004，避免整段安静时全判成语音）
        int frames = total / FrameSamples;
        if (frames < 4) { result.Add(pcm); return result; }
        var rms = new double[frames];
        for (int f = 0; f < frames; f++)
        {
            double sum = 0;
            int baseIdx = f * FrameSamples;
            for (int j = 0; j < FrameSamples; j++) { float v = pcm[baseIdx + j]; sum += v * v; }
            rms[f] = Math.Sqrt(sum / FrameSamples);
        }
        var sorted = (double[])rms.Clone();
        Array.Sort(sorted);
        double p95 = sorted[(int)(sorted.Length * 0.95)];
        double threshold = Math.Max(0.004, p95 * 0.08);
        int silenceFrames = Math.Max(1, minSilenceMs / 20);
        int maxUtterFrames = Math.Max(4, maxUtteranceSec * 50);

        int startFrame = -1, lastVoice = -1, quietRun = 0;
        for (int f = 0; f < frames; f++)
        {
            bool voiced = rms[f] >= threshold;
            if (voiced)
            {
                if (startFrame < 0) startFrame = f;
                lastVoice = f;
                quietRun = 0;
            }
            else if (startFrame >= 0)
            {
                quietRun++;
                bool breakHere = quietRun >= silenceFrames;
                bool tooLong = f - startFrame >= maxUtterFrames;
                if (breakHere || tooLong)
                {
                    int endFrame = Math.Min(frames, lastVoice + 1 + 10);   // 尾部留 200 ms
                    result.Add(Slice(pcm, startFrame, endFrame, total));
                    startFrame = -1; quietRun = 0;
                }
            }
        }
        if (startFrame >= 0)
            result.Add(Slice(pcm, startFrame, Math.Min(frames, lastVoice + 1 + 10), total));
        if (result.Count == 0) result.Add(pcm);
        return result;
    }

    private static float[] Slice(float[] pcm, int startFrame, int endFrame, int total)
    {
        int from = Math.Max(0, startFrame * FrameSamples - 1600);     // 前置 100 ms 防吞声母
        int to = Math.Min(total, endFrame * FrameSamples);
        if (to <= from) return Array.Empty<float>();
        var chunk = new float[to - from];
        Array.Copy(pcm, from, chunk, 0, chunk.Length);
        return chunk;
    }

    /// <summary>在 [from,to) 里找能量最低的 20 ms 帧，返回它的中心样本位置。</summary>
    private static int FindQuietest(float[] pcm, int from, int to)
    {
        double best = double.MaxValue;
        int bestPos = -1;
        for (int i = from; i + FrameSamples <= to; i += FrameSamples)
        {
            double sum = 0;
            for (int j = 0; j < FrameSamples; j++)
            {
                float v = pcm[i + j];
                sum += v * v;
            }
            double rms = Math.Sqrt(sum / FrameSamples);
            if (rms < best) { best = rms; bestPos = i + FrameSamples / 2; }
        }
        return bestPos;
    }
}
