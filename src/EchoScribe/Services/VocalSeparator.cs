using System.IO;
using SherpaOnnx;

namespace EchoScribe.Services;

/// <summary>人声分离后端。UVR（MDX-Net）剥离更干净，Spleeter 更快。</summary>
public enum SeparationKind
{
    Uvr,
    Spleeter
}

/// <summary>
/// 歌曲模式的人声分离前置：把伴奏从混音里剥掉，再把干净人声交给 ASR。
/// 这是歌词识别的通行做法（Demucs / UVR / Spleeter → Whisper）。
///
/// 1.3.2 起默认用 UVR（MDX-Net，约 64 MB），实测伴奏残留与高频毛刺都明显少于
/// Spleeter 2-stem；Spleeter 保留为「快」档。两者都走项目里已有的
/// sherpa-onnx / onnxruntime 原生库，不额外引入运行时。
/// </summary>
public sealed class VocalSeparator : IDisposable
{
    /// <summary>
    /// 单次送入原生层的最大长度（秒）。超过就切块。
    ///
    /// --mem-probe 实测：原生工作集随输入时长近似线性膨胀（≈430 MB/秒），
    /// 8 s 已是 3.3 GB；不封顶的话一段 30 s 歌曲会把进程顶到 12 GB 以上。
    /// 8 s 是「峰值可接受 / 块数不太多」的折中：块越小接缝越多，分离质量越差。
    /// </summary>
    internal const int MaxSinglePassSeconds = 8;

    private const int MaxSinglePassSamples = 16000 * MaxSinglePassSeconds;

    /// <summary>切块重叠 0.25 s，配合三角权重做交叉淡化，消除接缝爆音。</summary>
    private const int ChunkOverlapSamples = 16000 / 4;

    private readonly object _gate = new();
    private OfflineSourceSeparation? _sep;
    private int _threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);

    public bool IsLoaded { get { lock (_gate) return _sep != null; } }
    public SeparationKind Kind { get; private set; } = SeparationKind.Uvr;

    public string BackendName => Kind == SeparationKind.Uvr
        ? "UVR MDX-Net (Voc_FT)"
        : "Spleeter 2-stems (fp16)";

    public static string ModelDirectory => ModelManager.SherpaDirectory(ModelManager.SpleeterDir);
    public static string UvrModelPath => ModelManager.UvrModelPath;

    /// <summary>
    /// UVR 模型是否带 sherpa-onnx 需要的元数据。缺元数据时原生层会
    /// SHERPA_ONNX_EXIT(-1)（进程静默退出），所以必须在加载前就判定。
    /// </summary>
    public static bool HasUvrMetadata(string path) =>
        ModelManager.HasMetadataMarker(path, "dim_t", "n_fft", "sample_rate");

    /// <summary>挑选实际可用的后端：UVR 优先，其次 Spleeter。</summary>
    public static SeparationKind PickKind(string? wanted = null)
    {
        if (wanted == "spleeter" && ModelManager.SpleeterReady) return SeparationKind.Spleeter;
        if (wanted == "uvr" && ModelManager.UvrReady) return SeparationKind.Uvr;
        if (ModelManager.UvrReady) return SeparationKind.Uvr;
        if (ModelManager.SpleeterReady) return SeparationKind.Spleeter;
        throw new FileNotFoundException("人声分离模型未安装（UVR / Spleeter 均缺失）");
    }

    /// <summary>
    /// 按当前 Kind 新建一个原生分离会话。
    /// 之所以要能单独新建：ORT 的 CPU arena **只增不缩**，同一会话连续处理多块时
    /// 峰值内存会跨块累加（实测 20 s 切 3 块仍是 7.5 GB）。长音频每块换新会话，
    /// 块结束时 arena 随会话一起释放，峰值才真正与总时长解耦。
    /// </summary>
    private OfflineSourceSeparation CreateSession()
    {
        // 同样是 struct：必须整体构造后赋值，不能链式修改属性。
        // 1.3.8：UVR / Spleeter 是整条链路的 CPU 大头（8 秒音频实测 7055 ms 墙钟、
        // 27984 ms CPU 时间），以前 Provider 写死 "cpu"。现在跟另外两个 ONNX 组件一起
        // 由 OnnxBackend 决定；选中可用 GPU 后端后，这一段才能真正从 CPU 挪走。
        var model = new OfflineSourceSeparationModelConfig
        {
            NumThreads = _threads,
            Provider = OnnxBackend.SeparationProvider,
            Debug = 0
        };

        if (Kind == SeparationKind.Uvr)
        {
            model.Uvr = new OfflineSourceSeparationUvrModelConfig { Model = UvrModelPath };
        }
        else
        {
            string dir = ModelDirectory;
            string vocals = Path.Combine(dir, "vocals.fp16.onnx");
            string accompaniment = Path.Combine(dir, "accompaniment.fp16.onnx");
            if (!File.Exists(vocals) || !File.Exists(accompaniment))
                throw new FileNotFoundException("Spleeter 人声分离模型未安装：" + dir);
            model.Spleeter = new OfflineSourceSeparationSpleeterModelConfig
            {
                Vocals = vocals,
                Accompaniment = accompaniment
            };
        }

        var config = new OfflineSourceSeparationConfig { Model = model };
        return new OfflineSourceSeparation(config);
    }

    public void Load(string? wanted = null)
    {
        Kind = PickKind(wanted);
        var created = CreateSession();

        lock (_gate)
        {
            _sep?.Dispose();
            _sep = created;
        }
    }

    /// <summary>返回 16 kHz 单声道人声；任何异常都回退为原音频。</summary>
    public float[] Separate(float[] pcm16k) => SeparateBoth(pcm16k).Vocals;

    /// <summary>
    /// 同时返回人声与伴奏两轨（同一增益，保持两者相加仍接近原混音）。
    /// 主链路只用 Vocals；两轨版本供 --engine-test 量化「伴奏残留 / 分离度」。
    /// </summary>
    public (float[] Vocals, float[] Accomp) SeparateBoth(float[] pcm16k)
    {
        if (pcm16k.Length < 1600) return (pcm16k, new float[pcm16k.Length]);   // < 0.1 s
        OfflineSourceSeparation? sep;
        lock (_gate) sep = _sep;
        if (sep == null) return (pcm16k, new float[pcm16k.Length]);

        // 1.3.9：单次送入原生层的长度必须封顶。
        // --mem-probe 实测（CPU EP，16 kHz 单声道）：
        //     8 s  → Private 3291.9 MB
        //    20 s  → Private 8594.6 MB
        // 即 ORT 的原生工作集随输入时长近似线性膨胀（约 430 MB/秒），
        // 一段 30 s 的歌曲段落就能把进程顶到 12 GB 以上。
        // 而 Dispose 之后能回落到 65 MB —— 说明这是「峰值」问题，不是泄漏，
        // 把长音频切成 ≤8 s 的小块即可让峰值与总时长解耦。
        if (pcm16k.Length <= MaxSinglePassSamples)
            return Finish(pcm16k, Pass(sep, pcm16k));

        int n = pcm16k.Length;
        var voc = new float[n];
        var acc = new float[n];
        var wsum = new float[n];
        int step = MaxSinglePassSamples - ChunkOverlapSamples;

        for (int start = 0; start < n; start += step)
        {
            int len = Math.Min(MaxSinglePassSamples, n - start);
            var chunk = new float[len];
            Array.Copy(pcm16k, start, chunk, 0, len);

            // 每块一个独立会话：块结束即释放，ORT arena 不跨块累加。
            // 代价是每块重复加载一次模型（模型已在页缓存里，实测约 0.2~0.4 s），
            // 换来的是「峰值内存与歌曲时长无关」——对一首 4 分钟的歌是划算的。
            (float[] v, float[] a) = PassWithFreshSession(chunk);

            // 三角权重：块两端渐入渐出，重叠区按权重加权平均，避免接缝处的爆音。
            // 注意分离输出的采样数会比输入略少（ISTFT 边界少约 200 点），
            // 尾部不足的部分退回原音频，不能直接按 len 索引。
            int fade = Math.Min(ChunkOverlapSamples, len / 2);
            for (int i = 0; i < len; i++)
            {
                double w = 1.0;
                if (fade > 0)
                {
                    if (i < fade) w = (i + 1.0) / (fade + 1.0);
                    else if (i >= len - fade) w = (len - i) / (double)(fade + 1.0);
                }
                float vv = i < v.Length ? v[i] : chunk[i];
                float aa = i < a.Length ? a[i] : 0f;
                voc[start + i] += (float)(vv * w);
                acc[start + i] += (float)(aa * w);
                wsum[start + i] += (float)w;
            }

            if (start + len >= n) break;
        }

        for (int i = 0; i < n; i++)
        {
            if (wsum[i] > 1e-6f) { voc[i] /= wsum[i]; acc[i] /= wsum[i]; }
        }

        // 增益在整段上统一算一次：分块各算各的会让块与块之间音量跳变。
        return Finish(pcm16k, (voc, acc), alreadyNormalized: false);
    }

    /// <summary>
    /// 用一次性会话处理一块音频：结束立即 Dispose，把 ORT arena 一并还给系统。
    /// 失败时退回原音频（宁可这 8 秒不分离，也不要整轮转录失败）。
    /// </summary>
    private (float[] Vocals, float[] Accomp) PassWithFreshSession(float[] chunk)
    {
        OfflineSourceSeparation? fresh = null;
        try
        {
            fresh = CreateSession();
            return Pass(fresh, chunk);
        }
        catch
        {
            return (chunk, new float[chunk.Length]);
        }
        finally
        {
            try { fresh?.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// 单次前向：调用原生分离，输出重采样回 16 kHz，**不做响度归一**。
    /// 归一放在 Finish 里对整段统一执行，切块场景下才不会一块一个音量。
    /// </summary>
    private (float[] Vocals, float[] Accomp) Pass(OfflineSourceSeparation sep, float[] pcm16k)
    {
        try
        {
            // sherpa-onnx 2.0.1 的 Spleeter 实现无条件调用 ComputeStft(input, 0) 和
            // ComputeStft(input, 1)（见 offline-source-separation-spleeter-impl.h）。
            // 只给 1 个通道时后者打印 "Invalid channel 1. Max 1" 后直接
            // SHERPA_ONNX_EXIT(-1)：这是原生层 abort，托管 try/catch 拦不住，
            // 整个进程会静默退出（实测 exit 127、无报告）。因此单声道必须复制成
            // L/R 双通道再送入，并把这一点做成可回归断言。
            using var output = sep.Process(BuildInputChannels(pcm16k), 16000);
            if (output.NumStems < 1) return (pcm16k, new float[pcm16k.Length]);
            float[][] channels = output.GetStemSamples(0);   // stem 0 = vocals
            if (channels.Length == 0 || channels[0].Length == 0)
                return (pcm16k, new float[pcm16k.Length]);

            float[] mono = MixDown(channels);
            int rate = output.SampleRate > 0 ? output.SampleRate : 16000;
            float[] vocals16k = Resample(mono, rate, 16000);

            float[]? accomp16k = null;
            if (output.NumStems >= 2)
            {
                float[][] accCh = output.GetStemSamples(1);
                if (accCh.Length > 0 && accCh[0].Length > 0)
                    accomp16k = Resample(MixDown(accCh), rate, 16000);
            }

            return (vocals16k, accomp16k ?? new float[pcm16k.Length]);
        }
        catch
        {
            return (pcm16k, new float[pcm16k.Length]);
        }
    }

    /// <summary>
    /// ISTFT 输出幅度不带归一化：实测同一段音频 RMS 0.1492 -> 1.1610、
    /// 0.2550 -> 4.8362（放大 8~19 倍），直接送 ASR 会削波。
    /// 人声与伴奏共用同一增益，保证两者相加仍接近原混音。
    /// </summary>
    private static (float[] Vocals, float[] Accomp) Finish(
        float[] reference, (float[] Vocals, float[] Accomp) sep, bool alreadyNormalized = false)
    {
        if (alreadyNormalized || sep.Vocals.Length < 2) return sep;
        double gain = ComputeGain(sep.Vocals, reference);
        ApplyGain(sep.Vocals, gain);
        ApplyGain(sep.Accomp, gain);
        return sep;
    }

    /// <summary>
    /// sherpa-onnx 的分离实现按通道拆分输入。采集链路是 16 kHz 单声道，
    /// 这里复制成 L/R。抽成独立方法便于 --provider-test 做永久断言。
    /// </summary>
    internal static float[][] BuildInputChannels(float[] mono16k)
    {
        return new[] { mono16k, (float[])mono16k.Clone() };
    }

    internal static float[] MixDown(float[][] channels)
    {
        int n = channels[0].Length;
        var mono = new float[n];
        foreach (float[] ch in channels)
        {
            int len = Math.Min(n, ch.Length);
            for (int i = 0; i < len; i++) mono[i] += ch[i];
        }
        float scale = 1f / channels.Length;
        for (int i = 0; i < n; i++) mono[i] *= scale;
        return mono;
    }

    /// <summary>
    /// 把分离结果的响度拉回与输入一致，且全程不削波。
    ///
    /// 为什么不能只按 RMS 缩放：分离输出的 ISTFT 在 chunk 边界会吐出极端瞬态脉冲，
    /// 少数尖峰主导 RMS；直接按 RMS 算增益会把真正的人声压低一个量级，而尖峰仍被
    /// 钳到 ±1（实测归一后 RMS 只剩输入 0.13 倍、peak 恰好 1.000）。
    /// 因此分两步：① 按 99 分位绝对值限掉脉冲；② 对限幅后的信号做等 RMS 归一。
    /// </summary>
    internal static float[] NormalizeToReference(float[] sep, float[] reference)
    {
        if (sep.Length < 2 || reference.Length < 2) return sep;
        ApplyGain(sep, ComputeGain(sep, reference));
        return sep;
    }

    /// <summary>算「限脉冲 + 等 RMS」的增益（不修改入参），便于人声/伴奏共用同一增益。</summary>
    internal static double ComputeGain(float[] sep, float[] reference)
    {
        if (sep.Length < 2 || reference.Length < 2) return 1.0;

        double ceiling = PercentileAbs(sep, 0.99);
        double es = 0, er = 0;
        for (int i = 0; i < sep.Length; i++)
        {
            double v = Math.Clamp(sep[i], -ceiling, ceiling);
            es += v * v;
        }
        for (int i = 0; i < reference.Length; i++) er += (double)reference[i] * reference[i];
        double rmsSep = Math.Sqrt(es / sep.Length);
        double rmsRef = Math.Sqrt(er / reference.Length);
        if (rmsSep < 1e-8 || rmsRef < 1e-8) return 1.0;
        double gain = Math.Clamp(rmsRef / rmsSep, 0.05, 4.0);
        double peak = 0;
        for (int i = 0; i < sep.Length; i++)
            peak = Math.Max(peak, Math.Abs(Math.Clamp(sep[i], -ceiling, ceiling) * gain));
        if (peak > 0.98) gain *= 0.98 / peak;      // 二次保险：绝不触顶
        return gain;
    }

    /// <summary>按 99 分位脉冲上限 + 增益逐样本写入，结果严格落在 ±1 内。</summary>
    internal static void ApplyGain(float[] x, double gain)
    {
        if (x.Length < 2) return;
        double ceiling = PercentileAbs(x, 0.99);
        for (int i = 0; i < x.Length; i++)
            x[i] = (float)Math.Clamp(Math.Clamp(x[i], -ceiling, ceiling) * gain, -1.0, 1.0);
    }

    /// <summary>等间隔抽样估计 |x| 的 p 分位，避免为排序复制整段 8 秒音频。</summary>
    internal static double PercentileAbs(float[] x, double p)
    {
        int step = Math.Max(1, x.Length / 100000);
        int n = (x.Length + step - 1) / step;
        var buf = new double[n];
        for (int i = 0, k = 0; i < x.Length; i += step) buf[k++] = Math.Abs(x[i]);
        Array.Sort(buf);
        int idx = (int)Math.Clamp(p * (n - 1), 0, n - 1);
        return buf[idx];
    }

    /// <summary>
    /// 带限重采样（Kaiser 窗 sinc，8 抽头/侧）。
    ///
    /// 为什么不能用线性插值：16 kHz → 44.1 kHz 线性插值只在相邻样点间连直线，
    /// 8 kHz 以上的镜像分量会原样搬进可听带；回来时又没有抗混叠低通，
    /// 用户听到/模型看到的就是「高频失真 + 金属毛刺」。实测 7 kHz 正弦过一次
    /// 16k→44.1k→16k 往返，线性插值的寄生分量比 sinc 高 20 dB 以上
    /// （见 --provider-test 的 ResamplerAliasing 断言）。
    /// </summary>
    internal static float[] Resample(float[] src, int srcRate, int dstRate)
    {
        if (srcRate == dstRate || src.Length < 2) return src;
        double ratio = (double)dstRate / srcRate;
        int n = Math.Max(1, (int)(src.Length * ratio));
        var dst = new float[n];

        // 6 dB 处截止在 min(src,dst)/2 的 90%，留一点过渡带
        double cutoff = 0.45 * Math.Min(srcRate, dstRate) / srcRate;   // 归一化到 src 采样率
        const int Half = 12;                                            // 每侧抽头数
        const double Beta = 8.6;                                        // Kaiser β，约 80 dB 阻带
        double i0Beta = BesselI0(Beta);

        for (int i = 0; i < n; i++)
        {
            double pos = i / ratio;          // 源采样点位置
            int center = (int)Math.Floor(pos);
            double acc = 0, wsum = 0;
            for (int k = -Half + 1; k <= Half; k++)
            {
                int idx = center + k;
                if (idx < 0 || idx >= src.Length) continue;
                double x = pos - idx;                       // 距离（0 附近权重最大）
                double t = x / Half;                        // 归一化到 [-1,1]
                if (Math.Abs(t) >= 1) continue;
                double window = BesselI0(Beta * Math.Sqrt(1 - t * t)) / i0Beta;
                double arg = 2.0 * cutoff * x;
                double sinc = Math.Abs(arg) < 1e-9 ? 1.0 : Math.Sin(Math.PI * arg) / (Math.PI * arg);
                double w = 2.0 * cutoff * sinc * window;
                acc += src[idx] * w;
                wsum += w;
            }
            dst[i] = wsum > 1e-9 ? (float)(acc / wsum) : (center >= 0 && center < src.Length ? src[center] : 0f);
        }
        return dst;
    }

    private static double BesselI0(double x)
    {
        // 零阶第一类修正贝塞尔函数的级数展开，Kaiser 窗足够用
        double sum = 1, term = 1;
        for (int k = 1; k < 32; k++)
        {
            term *= (x / (2.0 * k)) * (x / (2.0 * k));
            sum += term;
            if (term < 1e-12 * sum) break;
        }
        return sum;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _sep?.Dispose();
            _sep = null;
        }
    }
}
