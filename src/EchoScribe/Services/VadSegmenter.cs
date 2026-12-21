namespace EchoScribe.Services;

public sealed record VadSegment(
    float[] Samples, TimeSpan Offset, TimeSpan Duration,
    bool LikelySpeech = true, VadStats? Stats = null);

/// <summary>一个 VAD 段的声学统计，供真实音频回归校准「音乐段」判据。</summary>
public sealed record VadStats(
    double DurationSec, int Blocks, double QuietRatio,
    double RmsCv, double MeanZcr, bool LikelySpeech);

/// <summary>
/// 自适应噪声底 + RMS 状态机的语音活动检测。
/// 1.2.1 增加：
/// ① 达到软上限后在能量低谷提前切段，避免 20~30 秒长段造成十几秒的识别延迟；
/// ② 统计每段的能量起伏与低能量块比例，标记「持续音乐/噪声段」，
///    由控制器决定是否跳过 ASR（既不出幻觉，也不浪费推理时间）。
/// </summary>
public sealed class VadSegmenter
{
    public const int SampleRate = 16000;
    private const int PreRollSamples = SampleRate * 300 / 1000;  // 300ms 前置
    private const int TailSamples = SampleRate * 200 / 1000;     // 200ms 尾部静音
    private const int MinSpeechSamples = SampleRate * 400 / 1000;
    private const int SoftMaxSeconds = 10;

    public event Action<VadSegment>? SegmentReady;

    private readonly List<float> _segment = new();
    private readonly float[] _preRoll = new float[PreRollSamples];

    // ---- 1.3.1：正在累积的语音段快照（供「识别中」实时预览）----
    // 单写者（音频线程）环形缓冲，读取端容忍撕裂：预览失真几毫秒无感知，
    // 但绝不能为了预览在音频回调里加锁或分配内存。
    private readonly float[] _previewRing = new float[SampleRate * 15];
    private int _previewPos;
    private int _previewLen;
    private volatile bool _previewActive;
    private readonly List<double> _rmsBlocks = new();
    private int _preRollPos;

    private long _clock;                 // 已消费的总样本数
    private long _segmentStart;
    private int _speechBlocks;
    private int _silenceBlocks;
    private bool _inSpeech;
    private double _rmsSum;
    private double _zcrSum;

    // ---- 1.3.3：连续模式（语义断句）----
    // 不再由能量低谷硬切段，而是把「未提交音频」连续累积，交给上层按标点/换人决定提交点。
    // 音频线程只写 ring + _totalWritten；解码线程只推进 _committed，全程不加锁
    // （读端容忍撕裂：多读到几毫秒未写完的样本，对 ASR 没有影响）。
    private const int RingSeconds = 40;
    private const int RingSamples = SampleRate * RingSeconds;
    private readonly float[] _ring = new float[RingSamples];
    private int _ringPos;
    private long _totalWritten;
    private long _committed;
    private long _voicedInPending;
    private long _lastSilenceStart;

    /// <summary>true = 连续模式：Push 不再触发 SegmentReady，改用 SnapshotPending/TakePending。</summary>
    public bool ContinuousMode { get; set; }

    private double _noiseFloor = 0.0015;
    private double _threshold = 0.012;
    private int _silenceBlocksToEnd = 35;
    private int _maxSegmentSamples = SampleRate * 12;
    private int _softMaxSamples = SampleRate * SoftMaxSeconds;
    private bool _filterMusic = true;

    /// <summary>最近一次 Emit 的统计，回归测试用。</summary>
    public VadStats? LastStats { get; private set; }
    /// <summary>被判定为「持续音乐/噪声」而跳过的段数累计。</summary>
    public int SkippedMusicSegments { get; private set; }

    public void Configure(double threshold, int silenceMs, int maxSegmentSeconds,
                          bool filterMusic = true)
    {
        _threshold = Math.Clamp(threshold, 0.001, 0.2);
        _silenceBlocksToEnd = Math.Max(5, silenceMs / 20);
        _maxSegmentSamples = Math.Clamp(maxSegmentSeconds, 5, 60) * SampleRate;
        _softMaxSamples = Math.Min(_maxSegmentSamples, SoftMaxSeconds * SampleRate);
        _filterMusic = filterMusic;
        Reset();
    }

    public void Reset()
    {
        _segment.Clear();
        _rmsBlocks.Clear();
        Array.Clear(_preRoll);
        _preRollPos = 0;
        _clock = 0;
        _segmentStart = 0;
        _speechBlocks = 0;
        _silenceBlocks = 0;
        _inSpeech = false;
        _noiseFloor = 0.0015;
        _rmsSum = 0;
        _zcrSum = 0;
        LastStats = null;
        SkippedMusicSegments = 0;
        _previewActive = false;
        _previewLen = 0;
        _previewPos = 0;
        _ringPos = 0;
        _totalWritten = 0;
        _committed = 0;
        _voicedInPending = 0;
        _lastSilenceStart = 0;
    }

    // ---- 连续模式的公开接口 ----

    /// <summary>已经写进环形缓冲的总样本数（绝对位置，人声分离缓存用）。</summary>
    public long TotalWritten => Interlocked.Read(ref _totalWritten);

    /// <summary>未提交音频的样本数。</summary>
    public long UncommittedSamples => Math.Max(0, _totalWritten - _committed);

    /// <summary>未提交音频的秒数。</summary>
    public double PendingSeconds => UncommittedSamples / (double)SampleRate;

    /// <summary>未提交音频起点（相对会话开始的时间轴）。</summary>
    public TimeSpan PendingOffset => TimeSpan.FromSeconds(_committed / (double)SampleRate);

    /// <summary>
    /// 未提交音频里「有能量」样本的占比。用来挡掉「静音里冒出来的一句幻觉」：
    /// 缓冲里大部分是无声时，模型仍会吐「没。」「嗯嗯。」这类词。
    /// </summary>
    public double PendingVoicedRatio =>
        UncommittedSamples > 0 ? _voicedInPending / (double)UncommittedSamples : 0;

    /// <summary>
    /// 最近一次「有声 → 静音」切换的精确样本位置（绝对样本号）。
    /// 提交时把水位停在这里，下一轮解码就从静音处开始，
    /// 不会出现「窗口从词的中间开始」导致句首被吃掉的问题。
    /// </summary>
    public long LastSilenceStart => _lastSilenceStart;

    /// <summary>当前未提交音频里已经可以安全提交的样本数（到静音起点为止）。</summary>
    public long SafeCommitSamples => Math.Max(0, Math.Min(_lastSilenceStart, _totalWritten) - _committed);

    /// <summary>尾部已连续静音的毫秒数（仅语音进行中有意义）。</summary>
    public double TailSilenceMs => _inSpeech ? _silenceBlocks * 20.0 : 0;

    /// <summary>当前是否处于语音进行中。</summary>
    public bool InSpeech => _inSpeech;

    /// <summary>
    /// 拷贝当前未提交音频（最多 maxSeconds 秒，取最近的）。
    /// 不足 0.5 秒返回 null：上层据此跳过解码，不浪费推理。
    /// </summary>
    public float[]? SnapshotPending(int maxSeconds = RingSeconds - 4)
        => SnapshotPending(out _, maxSeconds);

    /// <summary>
    /// 同 <see cref="SnapshotPending(int)"/>，另外返回这个快照第一个样本的**绝对样本号**。
    ///
    /// 1.3.6 需要它：换人探测的 embedding 窗口要对齐到绝对时间轴才能跨窗口复用缓存。
    /// 用返回值再算 <c>TotalWritten - Length</c> 是不行的 —— 解码要几百毫秒，
    /// 这期间音频线程一直在写，算出来的起点会偏，缓存就会把「A 时间的向量」
    /// 当成「B 时间的向量」用。
    /// </summary>
    public float[]? SnapshotPending(out long absStart, int maxSeconds = RingSeconds - 4)
    {
        long pending = UncommittedSamples;
        if (pending < SampleRate / 2) { absStart = 0; return null; }
        int take = (int)Math.Min(pending, (long)maxSeconds * SampleRate);
        long start = Interlocked.Read(ref _totalWritten) - take;
        var dst = new float[take];
        for (int i = 0; i < take; i++)
            dst[i] = _ring[(int)((start + i) % RingSamples)];
        absStart = start;
        return dst;
    }

    /// <summary>
    /// 取走未提交音频（默认全部），返回一个可直接送 ASR 的段。
    /// 太短（&lt; 0.2 s）时直接丢弃并返回 null。
    /// </summary>
    public VadSegment? TakePending(double seconds = double.MaxValue, bool likelySpeech = true)
    {
        long pending = UncommittedSamples;
        if (pending <= 0) return null;
        long take = seconds >= 1e6 ? pending : Math.Min(pending, (long)(seconds * SampleRate));
        var offset = TimeSpan.FromSeconds(_committed / (double)SampleRate);
        if (take < SampleRate / 5)
        {
            _committed += take;
            return null;
        }
        var samples = new float[take];
        for (int i = 0; i < take; i++)
            samples[i] = _ring[(int)((_committed + i) % RingSamples)];
        _committed += take;
        _rmsBlocks.Clear();
        _rmsSum = 0;
        _zcrSum = 0;
        _voicedInPending = 0;
        return new VadSegment(samples, offset,
            TimeSpan.FromSeconds(take / (double)SampleRate), likelySpeech);
    }

    /// <summary>丢弃未提交音频（音乐段 / 噪声段不送 ASR）。</summary>
    public void DiscardPending()
    {
        _committed = _totalWritten;
        _rmsBlocks.Clear();
        _rmsSum = 0;
        _zcrSum = 0;
        _voicedInPending = 0;
    }

    /// <summary>用未提交音频的能量统计判断「持续器乐/噪声」（与硬切段的判据一致）。</summary>
    public bool PendingLooksLikeMusic()
    {
        if (_rmsBlocks.Count < 250) return false;   // 不足 5 秒不下结论
        var stats = ComputeStats(_rmsBlocks.Count * 320);
        return !stats.LikelySpeech;
    }

    /// <summary>输入一个 20ms 的 16kHz 单声道块</summary>
    public void Push(float[] block)
    {
        if (block.Length == 0) return;

        double sum = 0;
        int zeroCrossings = 0;
        float prev = block[0];
        bool prevNeg = prev < 0;
        for (int i = 0; i < block.Length; i++)
        {
            float v = block[i];
            sum += (double)v * v;
            bool neg = v < 0;
            if (i > 0 && neg != prevNeg) zeroCrossings++;
            prevNeg = neg;
        }
        double rms = Math.Sqrt(sum / block.Length);
        double zcr = zeroCrossings / (double)block.Length;

        if (!_inSpeech && rms < _noiseFloor * 2.5)
            _noiseFloor = _noiseFloor * 0.995 + rms * 0.005;
        _noiseFloor = Math.Clamp(_noiseFloor, 0.0002, 0.05);

        double trigger = Math.Max(_threshold, _noiseFloor * 3.0);
        bool voiced = rms > trigger;

        if (voiced)
        {
            _speechBlocks++;
            _silenceBlocks = 0;
        }
        else
        {
            _silenceBlocks++;
            if (_silenceBlocks > 3) _speechBlocks = 0;
        }

        if (ContinuousMode)
        {
            PushContinuous(block, rms, voiced);
            _clock += block.Length;
            return;
        }

        if (!_inSpeech && _speechBlocks >= 3)
        {
            _inSpeech = true;
            _segmentStart = Math.Max(0, _clock - PreRollSamples);
            _segment.Clear();
            _rmsBlocks.Clear();
            _rmsSum = 0;
            _zcrSum = 0;
            var pre = GetPreRoll();
            _segment.AddRange(pre);
            _silenceBlocks = 0;
            // 预览缓冲与段同步重置，保证预览只反映「本段」而不是上一段残留。
            _previewLen = 0;
            _previewPos = 0;
            AppendPreview(pre);
            _previewActive = true;
        }

        if (_inSpeech)
        {
            _segment.AddRange(block);
            AppendPreview(block);
            _rmsBlocks.Add(rms);
            _rmsSum += rms;
            _zcrSum += zcr;

            double segMean = _rmsSum / Math.Max(1, _rmsBlocks.Count);
            bool softReached = _segment.Count >= _softMaxSamples;
            bool lowEnergy = rms < segMean * 0.65;

            // 软切：超过 10 秒后遇到第一个能量低谷就切，不等 20~30 秒硬上限。
            if (_silenceBlocks >= _silenceBlocksToEnd ||
                _segment.Count >= _maxSegmentSamples ||
                (softReached && lowEnergy))
                Emit();
        }
        else
        {
            AppendPreRoll(block);
        }

        _clock += block.Length;
    }

    /// <summary>停止采集时把最后一段（未达到静音阈值）强制输出</summary>
    public void Flush()
    {
        if (ContinuousMode)
        {
            // 连续模式不在这里提交：控制器退出前会 TakePending 收尾。
            _inSpeech = false;
            _speechBlocks = 0;
            _silenceBlocks = 0;
            return;
        }
        if (_inSpeech && _segment.Count > 0) Emit();
    }

    private void Emit()
    {
        int count = _segment.Count;
        if (count >= MinSpeechSamples)
        {
            var stats = ComputeStats(count);
            LastStats = stats;
            if (!stats.LikelySpeech) SkippedMusicSegments++;

            var samples = new float[count + TailSamples];
            _segment.CopyTo(samples, 0);   // 尾部天然是 0（静音）
            SegmentReady?.Invoke(new VadSegment(
                samples,
                TimeSpan.FromSeconds(_segmentStart / (double)SampleRate),
                TimeSpan.FromSeconds(count / (double)SampleRate),
                stats.LikelySpeech, stats));
        }

        _segment.Clear();
        _rmsBlocks.Clear();
        _rmsSum = 0;
        _zcrSum = 0;
        _inSpeech = false;
        _speechBlocks = 0;
        _silenceBlocks = 0;
        _previewActive = false;
        _previewLen = 0;
        _previewPos = 0;
    }

    private void PushContinuous(float[] block, double rms, bool voicedInThisBlock)
    {
        bool started = false;
        if (!_inSpeech && _speechBlocks >= 3)
        {
            _inSpeech = true;
            started = true;
            _segmentStart = Math.Max(0, _clock);
            _rmsBlocks.Clear();
            _rmsSum = 0;
            _zcrSum = 0;
        }

        // 单写者写环；读端只读，不加锁。
        for (int i = 0; i < block.Length; i++)
        {
            _ring[_ringPos] = block[i];
            _ringPos++;
            if (_ringPos >= RingSamples) _ringPos = 0;
        }
        _totalWritten += block.Length;

        if (!_inSpeech)
        {
            // 静音期间把水位跟上，等价于丢弃：避免待解码缓冲里堆满静音。
            _committed = _totalWritten;
            return;
        }

        _rmsBlocks.Add(rms);
        _rmsSum += rms;
        if (voicedInThisBlock) _voicedInPending += block.Length;
        // 有声 → 静音的瞬间，记下精确边界（样本号），供提交换位使用。
        if (!voicedInThisBlock && _silenceBlocks == 1)
            _lastSilenceStart = _totalWritten - block.Length;

        if (started)
        {
            // 语音起点回退 300 ms，避免吃掉第一个字的起音。
            _committed = Math.Max(0, _totalWritten - PreRollSamples - block.Length);
        }

        // 缓冲上限保护：超过 30 秒仍未提交时丢弃最旧的，防止环形缓冲被覆盖后错位。
        long maxPending = (long)30 * SampleRate;
        if (UncommittedSamples > maxPending)
            _committed = _totalWritten - maxPending;
    }

    private void AppendPreview(float[] block)
    {
        for (int i = 0; i < block.Length; i++)
        {
            _previewRing[_previewPos] = block[i];
            _previewPos++;
            if (_previewPos >= _previewRing.Length) _previewPos = 0;
            if (_previewLen < _previewRing.Length) _previewLen++;
        }
    }

    /// <summary>
    /// 取当前正在累积的语音段（最多 maxSeconds 秒，从最近往前）。
    /// 没有语音在累积时返回 null —— 预览线程据此直接空转，不做任何推理。
    /// </summary>
    public float[]? SnapshotPreview(int maxSeconds = 10)
    {
        if (!_previewActive) return null;
        int len = Math.Min(_previewLen, Math.Min(maxSeconds * SampleRate, _previewRing.Length));
        if (len < SampleRate / 2) return null;   // 不足 0.5 秒，预览没有意义

        var dst = new float[len];
        int start = (_previewPos - len) % _previewRing.Length;
        if (start < 0) start += _previewRing.Length;
        for (int i = 0; i < len; i++)
        {
            int idx = start + i;
            if (idx >= _previewRing.Length) idx -= _previewRing.Length;
            dst[i] = _previewRing[idx];
        }
        return dst;
    }

    /// <summary>
    /// 语音有音节起伏和句间停顿；持续器乐/噪声能量平稳、几乎不出现低能量块。
    /// 判据保守：只有 ≥5 秒、几乎无静音块且 RMS 变异系数很低的段才标为音乐，
    /// 短段一律放行，避免误杀说话。
    /// </summary>
    private VadStats ComputeStats(int sampleCount)
    {
        int n = _rmsBlocks.Count;
        if (n == 0) return new VadStats(0, 0, 0, 0, 0, true);

        // 尾部那串静音块是切段触发条件，不代表语音结构，统计时排除。
        int tail = Math.Min(_silenceBlocks, Math.Max(0, n - 1));
        int effective = Math.Max(1, n - tail);

        double sum = 0, sumSq = 0;
        for (int i = 0; i < effective; i++)
        {
            sum += _rmsBlocks[i];
            sumSq += _rmsBlocks[i] * _rmsBlocks[i];
        }
        double mean = sum / effective;
        double variance = Math.Max(0, sumSq / effective - mean * mean);
        double cv = mean > 0 ? Math.Sqrt(variance) / mean : 0;
        double quietThr = mean * 0.35;
        int quiet = 0;
        for (int i = 0; i < effective; i++)
            if (_rmsBlocks[i] < quietThr) quiet++;
        double quietRatio = quiet / (double)effective;
        double duration = sampleCount / (double)SampleRate;
        double meanZcr = _zcrSum / n;

        bool sustainedMusic = duration >= 5.0 && quietRatio < 0.05 && cv < 0.45;
        bool likelySpeech = !(_filterMusic && sustainedMusic);
        return new VadStats(duration, n, quietRatio, cv, meanZcr, likelySpeech);
    }

    private void AppendPreRoll(float[] block)
    {
        foreach (var v in block)
        {
            _preRoll[_preRollPos] = v;
            _preRollPos = (_preRollPos + 1) % _preRoll.Length;
        }
    }

    private float[] GetPreRoll()
    {
        var result = new float[_preRoll.Length];
        for (int i = 0; i < result.Length; i++)
            result[i] = _preRoll[(_preRollPos + i) % _preRoll.Length];
        return result;
    }
}
