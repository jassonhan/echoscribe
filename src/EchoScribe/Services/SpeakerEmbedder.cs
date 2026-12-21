using System.IO;
using SherpaOnnx;

namespace EchoScribe.Services;

public interface ISpeakerEmbedder : IDisposable
{
    int Dim { get; }
    string BackendName { get; }
    bool IsNeural { get; }
    /// <summary>把 16 kHz 单声道 PCM 转成 L2 归一化的说话人向量。</summary>
    float[] Extract(float[] pcm16k);
}

public static class SpeakerMath
{
    public static bool IsZero(float[] v)
    {
        if (v.Length == 0) return true;
        for (int i = 0; i < v.Length; i++) if (v[i] != 0) return false;
        return true;
    }

    public static double Cosine(float[] a, float[] b)
    {
        if (a.Length == 0 || b.Length == 0 || a.Length != b.Length) return -1;
        double dot = 0, na = 0, nb = 0;
        for (int i = 0; i < a.Length; i++)
        {
            dot += (double)a[i] * b[i];
            na += (double)a[i] * a[i];
            nb += (double)b[i] * b[i];
        }
        if (na < 1e-12 || nb < 1e-12) return -1;
        return dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    public static float[] Normalize(float[] v)
    {
        double sum = 0;
        for (int i = 0; i < v.Length; i++) sum += (double)v[i] * v[i];
        double norm = Math.Sqrt(sum);
        if (norm < 1e-9) return new float[v.Length];
        var r = new float[v.Length];
        for (int i = 0; i < v.Length; i++) r[i] = (float)(v[i] / norm);
        return r;
    }

    public static float[] Average(IEnumerable<float[]> vectors)
    {
        var list = vectors.Where(v => v.Length > 0).ToList();
        if (list.Count == 0) return [];
        int dim = list[0].Length;
        var sum = new double[dim];
        foreach (var v in list)
        {
            int n = Math.Min(dim, v.Length);
            for (int i = 0; i < n; i++) sum[i] += v[i];
        }
        var r = new float[dim];
        for (int i = 0; i < dim; i++) r[i] = (float)(sum[i] / list.Count);
        return Normalize(r);
    }

    /// <summary>质心指数移动平均更新，避免被单段噪声带偏。</summary>
    public static float[] Blend(float[] centroid, float[] fresh, double freshWeight = 0.18)
    {
        if (centroid.Length == 0 || centroid.Length != fresh.Length) return Normalize(fresh);
        var r = new float[centroid.Length];
        for (int i = 0; i < r.Length; i++)
            r[i] = (float)(centroid[i] * (1 - freshWeight) + fresh[i] * freshWeight);
        return Normalize(r);
    }
}

/// <summary>sherpa-onnx + 3D-Speaker ERes2Net 中文声纹模型（真正的神经声纹嵌入）。</summary>
public sealed class SherpaSpeakerEmbedder : ISpeakerEmbedder
{
    private readonly SpeakerEmbeddingExtractor _extractor;
    private readonly object _gate = new();

    public int Dim => _extractor.Dim;
    public string BackendName => "3D-Speaker ERes2Net · 中文神经声纹";
    public bool IsNeural => true;

    public SherpaSpeakerEmbedder(string modelPath)
    {
        if (!File.Exists(modelPath))
            throw new FileNotFoundException("声纹模型不存在", modelPath);
        // 1.3.8：3D-Speaker 声纹同样支持 Provider（反射确认字段存在），
        // 以前没写 = 默认 CPU。换人探测每 1.5 s 窗口都要提一次 embedding，积少成多。
        var config = new SpeakerEmbeddingExtractorConfig
        {
            Model = modelPath,
            NumThreads = 2,
            Provider = OnnxBackend.SpeakerProvider,
            Debug = 0
        };
        _extractor = new SpeakerEmbeddingExtractor(config);
        if (_extractor.Dim <= 0)
            throw new InvalidOperationException("声纹模型未能初始化");
    }

    public float[] Extract(float[] pcm16k)
    {
        lock (_gate)
        {
            using var stream = _extractor.CreateStream();
            stream.AcceptWaveform(VadSegmenter.SampleRate, pcm16k);
            stream.InputFinished();
            if (!_extractor.IsReady(stream)) return new float[Dim];
            return SpeakerMath.Normalize(_extractor.Compute(stream));
        }
    }

    public void Dispose() => _extractor.Dispose();
}

/// <summary>
/// 零依赖降级后端：频谱带能量统计 + 基频 + 过零率。
/// 只在 ONNX 模型缺失 / 原生库加载失败时启用，仍可区分音色差异明显的不同说话人。
/// </summary>
public sealed class BuiltinSpeakerEmbedder : ISpeakerEmbedder
{
    public int Dim => 34;
    public string BackendName => "内置基础声纹特征（未加载神经模型）";
    public bool IsNeural => false;

    private const int Frame = 512;      // 32 ms @ 16 kHz
    private const int Hop = 256;        // 16 ms
    private const int Bands = 16;
    private const int BinTop = 256;     // 0 ~ 8 kHz

    public float[] Extract(float[] pcm)
    {
        if (pcm.Length < Frame) return new float[Dim];

        var window = new float[Frame];
        for (int i = 0; i < Frame; i++)
            window[i] = (float)(0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (Frame - 1)));

        var mean = new double[Bands];
        var m2 = new double[Bands];
        int frames = 0;
        double zcr = 0;

        var re = new float[Frame];
        var im = new float[Frame];
        for (int start = 0; start + Frame <= pcm.Length; start += Hop)
        {
            double prev = pcm[start];
            for (int i = 0; i < Frame; i++)
            {
                float v = pcm[start + i];
                re[i] = (float)((v - 0.97 * prev) * window[i]);
                im[i] = 0;
                if (i > 0 && ((v >= 0) != (prev >= 0))) zcr++;
                prev = v;
            }
            Fft(re, im);

            var band = new double[Bands];
            for (int k = 1; k < BinTop; k++)
            {
                double mag = Math.Sqrt((double)re[k] * re[k] + (double)im[k] * im[k]);
                int b = Math.Min(Bands - 1, (k - 1) * Bands / BinTop);
                band[b] += Math.Log(1.0 + mag);
            }
            for (int b = 0; b < Bands; b++)
            {
                double v = band[b] / (BinTop / Bands);
                mean[b] += v;
                m2[b] += v * v;
            }
            frames++;
        }

        if (frames == 0) return new float[Dim];
        var raw = new float[Dim];
        double total = 0, total2 = 0;
        for (int b = 0; b < Bands; b++)
        {
            double mu = mean[b] / frames;
            double sd = Math.Sqrt(Math.Max(0, m2[b] / frames - mu * mu));
            raw[b] = (float)mu;
            raw[Bands + b] = (float)sd;
            total += mu; total2 += mu * mu;
        }
        // 每个向量中心化，让余弦距离真正反映音色差异而不是绝对响度
        double gmu = total / Bands;
        double gsd = Math.Sqrt(Math.Max(1e-6, total2 / Bands - gmu * gmu));
        for (int b = 0; b < Bands; b++) raw[b] = (float)((raw[b] - gmu) / gsd);

        raw[32] = (float)(EstimatePitch(pcm) / 1000.0);
        raw[33] = (float)(zcr / Math.Max(1, frames * Frame) * 100.0);
        return SpeakerMath.Normalize(raw);
    }

    private static double EstimatePitch(float[] pcm)
    {
        int minLag = 16000 / 400, maxLag = 16000 / 70;   // 70–400 Hz
        int n = Math.Min(pcm.Length, 16000 / 2);         // 最多取 0.5 s
        if (n < maxLag * 2) return 0;
        double best = 0;
        int bestLag = 0;
        for (int lag = minLag; lag <= maxLag; lag++)
        {
            double sum = 0, e1 = 0, e2 = 0;
            for (int i = 0; i < n - lag; i += 2)
            {
                double a = pcm[i], b = pcm[i + lag];
                sum += a * b; e1 += a * a; e2 += b * b;
            }
            double score = sum / (Math.Sqrt(e1 * e2) + 1e-9);
            if (score > best) { best = score; bestLag = lag; }
        }
        return bestLag > 0 && best > 0.3 ? 16000.0 / bestLag : 0;
    }

    private static void Fft(float[] re, float[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2 * Math.PI / len;
            double wr = Math.Cos(ang), wi = Math.Sin(ang);
            for (int i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (int k = 0; k < len / 2; k++)
                {
                    int u = i + k, v = u + len / 2;
                    double vr = re[v] * cr - im[v] * ci;
                    double vi = re[v] * ci + im[v] * cr;
                    re[v] = (float)(re[u] - vr);
                    im[v] = (float)(im[u] - vi);
                    re[u] += (float)vr;
                    im[u] += (float)vi;
                    double ncr = cr * wr - ci * wi;
                    ci = cr * wi + ci * wr;
                    cr = ncr;
                }
            }
        }
    }

    public void Dispose() { }
}

public static class SpeakerEmbedderFactory
{
    public const string ModelFileName = "3dspeaker_speech_eres2net_base_sv_zh-cn_3dspeaker_16k.onnx";

    public static string ModelPath => Path.Combine(AppContext.BaseDirectory, "models", ModelFileName);

    public static ISpeakerEmbedder Create(out string notice)
    {
        if (File.Exists(ModelPath))
        {
            try
            {
                var neural = new SherpaSpeakerEmbedder(ModelPath);
                notice = $"声纹引擎：{neural.BackendName}（{neural.Dim} 维）";
                return neural;
            }
            catch (Exception ex)
            {
                notice = $"神经声纹模型加载失败（{ex.Message}），已自动降级到内置基础声纹特征";
            }
        }
        else
        {
            notice = "未找到声纹模型，已自动降级到内置基础声纹特征（精度较低，可在设置中查看）";
        }
        return new BuiltinSpeakerEmbedder();
    }
}
