using System.IO;
using System.Text;

namespace EchoScribe.Utils;

/// <summary>把 16kHz 单声道 float 样本编码成标准 PCM WAV 流，供 Whisper / 云 API 消费。</summary>
public static class WavEncoder
{
    public static MemoryStream ToWavStream(float[] samples, int sampleRate = 16000)
    {
        var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            int dataLength = samples.Length * 2;
            bw.Write(Encoding.ASCII.GetBytes("RIFF"));
            bw.Write(36 + dataLength);
            bw.Write(Encoding.ASCII.GetBytes("WAVE"));
            bw.Write(Encoding.ASCII.GetBytes("fmt "));
            bw.Write(16);                       // fmt chunk size
            bw.Write((short)1);                 // PCM
            bw.Write((short)1);                 // mono
            bw.Write(sampleRate);
            bw.Write(sampleRate * 2);           // byte rate
            bw.Write((short)2);                 // block align
            bw.Write((short)16);                // bits per sample
            bw.Write(Encoding.ASCII.GetBytes("data"));
            bw.Write(dataLength);
            foreach (var s in samples)
            {
                float clamped = Math.Clamp(s, -1f, 1f);
                bw.Write((short)(clamped * 32767f));
            }
            bw.Flush();
        }
        ms.Position = 0;
        return ms;
    }

    public static byte[] ToWavBytes(float[] samples, int sampleRate = 16000)
    {
        using var ms = ToWavStream(samples, sampleRate);
        return ms.ToArray();
    }
}
