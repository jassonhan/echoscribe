using System.IO;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace EchoScribe.Utils;

/// <summary>
/// 真实音频文件解码：Windows Media Foundation 原生支持 FLAC / MP3 / M4A / WAV
/// （Win10 1709 起自带 FLAC 解码器），统一重采样成 16 kHz 单声道 float，
/// 供 --file-test / --speaker-file-test 用真实歌曲做离线回归，不依赖 ffmpeg。
/// </summary>
public static class AudioFileUtil
{
    public const int TargetSampleRate = 16000;

    public static (TimeSpan Duration, string Format) Probe(string path)
    {
        using var reader = new MediaFoundationReader(path);
        return (reader.TotalTime, reader.WaveFormat.ToString());
    }

    /// <summary>读取 [startSec, startSec + durationSec) 片段，返回 16 kHz 单声道 float。</summary>
    public static float[] LoadSegment(string path, double startSec, double durationSec)
    {
        using var reader = new MediaFoundationReader(path);
        var fmt = reader.WaveFormat;

        // 实测：MediaFoundationReader.Position 在本机 192 kHz FLAC 上不生效
        // （不同 startSec 会读出完全相同的 PCM，导致声纹回归出现「同曲相似度 1.000」的假 PASS）。
        // 改为顺序解码并丢弃前缀，保证每个取点真的是音频里不同的位置。
        long skipBytes = (long)(startSec * fmt.AverageBytesPerSecond);
        skipBytes -= skipBytes % fmt.BlockAlign;
        long max = Math.Max(0, reader.Length - fmt.BlockAlign);
        skipBytes = Math.Clamp(skipBytes, 0, max);
        var scratch = new byte[65536];
        while (skipBytes >= fmt.BlockAlign)
        {
            int chunk = (int)Math.Min(scratch.Length, skipBytes);
            chunk -= chunk % fmt.BlockAlign;   // 必须按帧对齐，否则 MF 解码会错位
            if (chunk <= 0) break;
            int n = reader.Read(scratch, 0, chunk);
            if (n == 0) break;
            skipBytes -= n;
        }

        ISampleProvider provider = reader.ToSampleProvider();
        if (fmt.Channels == 2)
        {
            provider = new StereoToMonoSampleProvider(provider);
        }
        else if (fmt.Channels > 2)
        {
            provider = new MultiplexingSampleProvider(new[] { provider }, 1);
        }

        if (fmt.SampleRate != TargetSampleRate)
            provider = new WdlResamplingSampleProvider(provider, TargetSampleRate);

        int need = (int)Math.Ceiling(durationSec * TargetSampleRate);
        var buffer = new float[need];
        int read = 0;
        while (read < need)
        {
            int n = provider.Read(buffer, read, Math.Min(16384, need - read));
            if (n <= 0) break;
            read += n;
        }
        if (read < need) Array.Resize(ref buffer, read);
        return buffer;
    }

    public static double Rms(float[] pcm)
    {
        if (pcm.Length == 0) return 0;
        double sum = 0;
        for (int i = 0; i < pcm.Length; i++) sum += (double)pcm[i] * pcm[i];
        return Math.Sqrt(sum / pcm.Length);
    }

    /// <summary>音频指纹：用于证明不同取点确实读到了不同的 PCM（防止 seek 失效造成假 PASS）。</summary>
    public static string Fingerprint(float[] pcm) =>
        $"{Rms(pcm):0.000000}/" +
        $"{(pcm.Length > 1000 ? pcm[1000] : 0):0.000000}/" +
        $"{(pcm.Length > 0 ? pcm[pcm.Length / 2] : 0):0.000000}";

    /// <summary>按通配符在目录里找第一个匹配文件，找不到返回 null。</summary>
    public static string? Find(string directory, string pattern) =>
        Directory.GetFiles(directory, pattern).OrderBy(p => p).FirstOrDefault();
}
