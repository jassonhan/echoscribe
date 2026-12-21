using System.IO;

namespace EchoScribe.Utils;

/// <summary>
/// 会话音频落盘（1.3.15）：16 kHz / 16 bit / 单声道 WAV，供「停止后精修」整段重解码。
///
/// 实时链路为了低延迟必须切窗、丢上下文；整段重解码没有这些妥协，
/// 专名和长句明显更准。文件只存在临时目录，停止且精修完成后即可删除。
/// </summary>
public sealed class SessionWav : IDisposable
{
    private const int HeaderSize = 44;
    private readonly FileStream _fs;
    private readonly BinaryWriter _w;
    private long _written;      // 已写字节数（PCM 部分）
    private bool _closed;

    public string Path { get; }

    private SessionWav(string path)
    {
        Path = path;
        _fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        _w = new BinaryWriter(_fs);
        WriteHeader(0);
    }

    /// <summary>在 %TEMP%\EchoScribe 下新建一个会话 WAV。</summary>
    public static SessionWav Create(string? tag = null)
    {
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "EchoScribe");
        Directory.CreateDirectory(dir);
        string name = $"session-{DateTime.Now:yyyyMMdd-HHmmss}" +
                      (string.IsNullOrEmpty(tag) ? "" : "-" + tag) + ".wav";
        return new SessionWav(System.IO.Path.Combine(dir, name));
    }

    /// <summary>追加一个音频块（float -1..1，16 kHz 单声道）。</summary>
    public void Append(float[] block)
    {
        if (_closed || block.Length == 0) return;
        var bytes = new byte[block.Length * 2];
        for (int i = 0; i < block.Length; i++)
        {
            float v = block[i];
            if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
            short s = (short)Math.Round(v * 32767f);
            bytes[i * 2] = (byte)(s & 0xFF);
            bytes[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }
        _w.Write(bytes);
        _written += bytes.Length;
    }

    /// <summary>收尾：回填 RIFF/data 长度并落盘。可重复调用。</summary>
    public void Complete()
    {
        if (_closed) return;
        _closed = true;
        try
        {
            _w.Flush();
            _fs.Seek(0, SeekOrigin.Begin);
            WriteHeader(_written);
            _w.Flush();
        }
        finally
        {
            _w.Dispose();
            _fs.Dispose();
        }
    }

    public long SamplesWritten => _written / 2;

    public void Dispose() => Complete();

    private void WriteHeader(long dataBytes)
    {
        const int sampleRate = 16000;
        const short channels = 1, bits = 16;
        int byteRate = sampleRate * channels * bits / 8;
        short blockAlign = (short)(channels * bits / 8);

        _w.Write("RIFF"u8.ToArray());
        _w.Write((int)(36 + dataBytes));
        _w.Write("WAVE"u8.ToArray());
        _w.Write("fmt "u8.ToArray());
        _w.Write(16);
        _w.Write((short)1);          // PCM
        _w.Write(channels);
        _w.Write(sampleRate);
        _w.Write(byteRate);
        _w.Write(blockAlign);
        _w.Write(bits);
        _w.Write("data"u8.ToArray());
        _w.Write((int)dataBytes);
    }

    /// <summary>读取 16 kHz/16 bit/单声道 WAV 为 float 数组（精修与评测共用）。</summary>
    public static float[] Read(string path)
    {
        using var reader = new NAudio.Wave.WaveFileReader(path);
        if (reader.WaveFormat.SampleRate != 16000 || reader.WaveFormat.Channels != 1 ||
            reader.WaveFormat.BitsPerSample != 16)
            throw new InvalidOperationException(
                $"{reader.WaveFormat.SampleRate} Hz / {reader.WaveFormat.Channels} ch / {reader.WaveFormat.BitsPerSample} bit 不是 16k 单声道 16bit");

        var buffer = new float[reader.SampleCount];
        var chunk = new byte[8192];
        int read = 0, n;
        while ((n = reader.Read(chunk, 0, chunk.Length)) > 0)
        {
            for (int i = 0; i + 1 < n; i += 2)
            {
                short s = (short)(chunk[i] | (chunk[i + 1] << 8));
                if (read < buffer.Length) buffer[read++] = s / 32768f;
            }
        }
        if (read != buffer.Length) Array.Resize(ref buffer, read);
        return buffer;
    }
}
