using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace EchoScribe.Services;

public enum AudioSourceKind
{
    Loopback,
    Microphone,
    Both
}

public sealed record AudioDeviceItem(string Id, string Name);

/// <summary>
/// 同时支持「系统输出回环」与「麦克风」的采集服务。
/// 核心：WasapiLoopbackCapture 直接对渲染端点做捕获，无需立体声混音/虚拟声卡。
/// 输出统一为 16kHz / mono / float，每块 320 样本（20ms）。
/// </summary>
public sealed class AudioCaptureService : IDisposable
{
    public const int TargetSampleRate = 16000;
    public const int BlockSamples = 320;

    public event Action<float[]>? BlockReady;
    public event Action<double>? LevelChanged;
    public event Action<string>? Error;

    private readonly object _pumpGate = new();
    private readonly RingBuffer _loopRing = new(TargetSampleRate * 2);
    private readonly RingBuffer _micRing = new(TargetSampleRate * 2);
    private readonly Resampler _loopResampler = new();
    private readonly Resampler _micResampler = new();

    // ---- 原始采样率旁路（1.3.6）----
    // 说话人样本原来是直接从 16 kHz 混音里截的：8 kHz 以上全丢，单声道又丢了声场，
    // 用户点开一听就是「糊糊的、BGM 像被清掉了」。ASR 需要 16 k，但**试听**不需要，
    // 所以另存一份设备原生采样率（通常 48 kHz）的单声道旁路，只用于落样本。
    private const int OriginalRingSeconds = 30;
    private float[]? _originalRing;
    private int _originalRate;
    private long _originalWritten;

    private WasapiLoopbackCapture? _loopback;
    private WasapiCapture? _microphone;
    private bool _loopActive;
    private bool _micActive;
    private bool _disposed;

    public bool IsRunning => _loopback != null || _microphone != null;

    /// <summary>原始采样率旁路的采样率（未启动 / 不可用时为 0）。</summary>
    public int OriginalSampleRate => _originalRate;

    /// <summary>
    /// 按会话时间轴取一段**原始采样率**的音频（只给说话人样本试听用）。
    /// 取不到（超出 30 秒环形窗口 / 没开旁路）返回 null，调用方回退到 16 kHz。
    /// </summary>
    public float[]? TryGetOriginal(double fromSec, double toSec)
    {
        float[]? ring = _originalRing;
        int rate = _originalRate;
        if (ring == null || rate <= 0 || toSec <= fromSec) return null;

        long written = Interlocked.Read(ref _originalWritten);
        long cap = ring.Length;
        long oldest = Math.Max(0, written - cap);
        long from = (long)(fromSec * rate);
        long to = (long)(toSec * rate);
        if (from < oldest) from = oldest;
        if (to > written) to = written;
        if (to - from < rate / 5) return null;   // 少于 0.2 秒没意义

        var dst = new float[to - from];
        for (long i = from; i < to; i++) dst[i - from] = ring[(int)(i % cap)];
        return dst;
    }

    private void WriteOriginal(float[] mono, int rate)
    {
        if (rate <= 0 || mono.Length == 0) return;
        if (_originalRing == null || _originalRate != rate)
        {
            _originalRate = rate;
            _originalRing = new float[rate * OriginalRingSeconds];
            Interlocked.Exchange(ref _originalWritten, 0);
        }

        int cap = _originalRing.Length;
        long start = Interlocked.Read(ref _originalWritten);
        for (int i = 0; i < mono.Length; i++)
            _originalRing[(int)((start + i) % cap)] = mono[i];
        Interlocked.Add(ref _originalWritten, mono.Length);
    }

    public static IReadOnlyList<AudioDeviceItem> ListRenderDevices()
    {
        var list = new List<AudioDeviceItem>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                list.Add(new AudioDeviceItem(d.ID, d.FriendlyName));
        }
        catch (Exception ex)
        {
            list.Add(new AudioDeviceItem("", $"枚举输出设备失败: {ex.Message}"));
        }
        return list;
    }

    public static IReadOnlyList<AudioDeviceItem> ListCaptureDevices()
    {
        var list = new List<AudioDeviceItem>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                list.Add(new AudioDeviceItem(d.ID, d.FriendlyName));
        }
        catch (Exception ex)
        {
            list.Add(new AudioDeviceItem("", $"枚举输入设备失败: {ex.Message}"));
        }
        return list;
    }

    public void Start(AudioSourceKind kind, string? outputDeviceId, string? inputDeviceId)
    {
        if (_disposed) return;
        Stop();

        _loopActive = kind is AudioSourceKind.Loopback or AudioSourceKind.Both;
        _micActive = kind is AudioSourceKind.Microphone or AudioSourceKind.Both;
        _loopRing.Clear();
        _micRing.Clear();
        _loopResampler.Reset();
        _micResampler.Reset();
        _originalRing = null;
        _originalRate = 0;
        Interlocked.Exchange(ref _originalWritten, 0);

        try
        {
            if (_loopActive)
            {
                _loopback = CreateLoopback(outputDeviceId);
                _loopback.DataAvailable += OnLoopbackData;
                _loopback.RecordingStopped += OnRecordingStopped;
                _loopback.StartRecording();
            }
            if (_micActive)
            {
                _microphone = CreateMicrophone(inputDeviceId);
                _microphone.DataAvailable += OnMicrophoneData;
                _microphone.RecordingStopped += OnRecordingStopped;
                _microphone.StartRecording();
            }
        }
        catch (Exception ex)
        {
            Stop();
            Error?.Invoke($"音频设备启动失败：{ex.Message}");
            throw;
        }
    }

    public void Stop()
    {
        _loopActive = false;
        _micActive = false;

        var lb = _loopback;
        _loopback = null;
        if (lb != null)
        {
            try { lb.DataAvailable -= OnLoopbackData; lb.RecordingStopped -= OnRecordingStopped; lb.StopRecording(); }
            catch { /* 设备已断开 */ }
            try { lb.Dispose(); } catch { }
        }

        var mc = _microphone;
        _microphone = null;
        if (mc != null)
        {
            try { mc.DataAvailable -= OnMicrophoneData; mc.RecordingStopped -= OnRecordingStopped; mc.StopRecording(); }
            catch { /* 设备已断开 */ }
            try { mc.Dispose(); } catch { }
        }
    }

    private static WasapiLoopbackCapture CreateLoopback(string? deviceId)
    {
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            using var enumerator = new MMDeviceEnumerator();
            return new WasapiLoopbackCapture(enumerator.GetDevice(deviceId));
        }
        return new WasapiLoopbackCapture();
    }

    private static WasapiCapture CreateMicrophone(string? deviceId)
    {
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            using var enumerator = new MMDeviceEnumerator();
            return new WasapiCapture(enumerator.GetDevice(deviceId));
        }
        return new WasapiCapture();
    }

    private void OnLoopbackData(object? sender, WaveInEventArgs e)
    {
        var capture = _loopback;
        if (capture == null || e.BytesRecorded <= 0) return;
        try
        {
            var mono = DecodeMono(e.Buffer, e.BytesRecorded, capture.WaveFormat);
            WriteOriginal(mono, capture.WaveFormat.SampleRate);
            var resampled = _loopResampler.Process(mono, capture.WaveFormat.SampleRate, TargetSampleRate);
            if (resampled.Length > 0) _loopRing.Write(resampled);
            Pump();
        }
        catch (Exception ex)
        {
            Error?.Invoke($"系统音频解码异常：{ex.Message}");
        }
    }

    private void OnMicrophoneData(object? sender, WaveInEventArgs e)
    {
        var capture = _microphone;
        if (capture == null || e.BytesRecorded <= 0) return;
        try
        {
            var mono = DecodeMono(e.Buffer, e.BytesRecorded, capture.WaveFormat);
            var resampled = _micResampler.Process(mono, capture.WaveFormat.SampleRate, TargetSampleRate);
            if (resampled.Length > 0) _micRing.Write(resampled);
            Pump();
        }
        catch (Exception ex)
        {
            Error?.Invoke($"麦克风解码异常：{ex.Message}");
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null)
            Error?.Invoke($"录音意外停止：{e.Exception.Message}");
    }

    /// <summary>把两路环形缓冲按 20ms 块对齐混合后输出（事件驱动，无定时器抖动）。</summary>
    private void Pump()
    {
        lock (_pumpGate)
        {
            var loopBlock = new float[BlockSamples];
            var micBlock = new float[BlockSamples];

            while (true)
            {
                bool needLoop = _loopActive;
                bool needMic = _micActive;
                if (!needLoop && !needMic) return;

                // 混合模式必须两路都攒够一块，保证时间对齐
                if (needLoop && _loopRing.Count < BlockSamples) return;
                if (needMic && _micRing.Count < BlockSamples) return;

                bool gotLoop = needLoop && _loopRing.Read(loopBlock);
                bool gotMic = needMic && _micRing.Read(micBlock);
                if (!gotLoop && !gotMic) return;

                var block = new float[BlockSamples];
                double sumSquares = 0;
                for (int i = 0; i < BlockSamples; i++)
                {
                    float v = 0f;
                    if (gotLoop) v += loopBlock[i] * 0.9f;
                    if (gotMic) v += micBlock[i];
                    v = Math.Clamp(v, -1f, 1f);
                    block[i] = v;
                    sumSquares += (double)v * v;
                }

                LevelChanged?.Invoke(Math.Sqrt(sumSquares / BlockSamples));
                BlockReady?.Invoke(block);
            }
        }
    }

    /// <summary>把 WASAPI 原始字节解码为单声道 float（支持 32f / 16i / 24i，任意声道数）。</summary>
    private static float[] DecodeMono(byte[] buffer, int byteCount, WaveFormat format)
    {
        int channels = Math.Max(1, format.Channels);
        int bits = format.BitsPerSample;
        int bytesPerSample = bits / 8;
        if (bytesPerSample <= 0) return Array.Empty<float>();

        int frames = byteCount / (bytesPerSample * channels);
        if (frames <= 0) return Array.Empty<float>();

        var mono = new float[frames];

        if (bits == 32)
        {
            int floatCount = frames * channels;
            var raw = new float[floatCount];
            Buffer.BlockCopy(buffer, 0, raw, 0, floatCount * 4);
            for (int i = 0; i < frames; i++)
            {
                float sum = 0f;
                int b = i * channels;
                for (int c = 0; c < channels; c++) sum += raw[b + c];
                mono[i] = sum / channels;
            }
        }
        else if (bits == 16)
        {
            for (int i = 0; i < frames; i++)
            {
                float sum = 0f;
                int b = i * channels * 2;
                for (int c = 0; c < channels; c++)
                    sum += BitConverter.ToInt16(buffer, b + c * 2) / 32768f;
                mono[i] = sum / channels;
            }
        }
        else if (bits == 24)
        {
            for (int i = 0; i < frames; i++)
            {
                float sum = 0f;
                int b = i * channels * 3;
                for (int c = 0; c < channels; c++)
                {
                    int o = b + c * 3;
                    int v = buffer[o] | (buffer[o + 1] << 8) | (buffer[o + 2] << 16);
                    if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
                    sum += v / 8388608f;
                }
                mono[i] = sum / channels;
            }
        }
        else
        {
            return Array.Empty<float>();
        }

        return mono;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    /// <summary>线程安全环形缓冲</summary>
    private sealed class RingBuffer
    {
        private readonly float[] _buffer;
        private readonly object _gate = new();
        private int _head;
        private int _count;

        public RingBuffer(int capacity) => _buffer = new float[capacity];

        public int Count { get { lock (_gate) return _count; } }

        public void Write(float[] data)
        {
            lock (_gate)
            {
                int start = 0;
                if (data.Length > _buffer.Length)
                    start = data.Length - _buffer.Length;

                for (int i = start; i < data.Length; i++)
                {
                    _buffer[(_head + _count) % _buffer.Length] = data[i];
                    if (_count < _buffer.Length) _count++;
                    else _head = (_head + 1) % _buffer.Length;
                }
            }
        }

        public bool Read(float[] destination)
        {
            lock (_gate)
            {
                if (_count < destination.Length) return false;
                for (int i = 0; i < destination.Length; i++)
                    destination[i] = _buffer[(_head + i) % _buffer.Length];
                _head = (_head + destination.Length) % _buffer.Length;
                _count -= destination.Length;
                return true;
            }
        }

        public void Clear()
        {
            lock (_gate) { _head = 0; _count = 0; }
        }
    }

    /// <summary>线性插值重采样器，保持跨块连续性，附带轻量 3 点平滑抗混叠。</summary>
    private sealed class Resampler
    {
        private double _step = 1;
        private double _acc;
        private float _prev;
        private float _lp1;
        private float _lp2;
        private int _srcRate = -1;
        private int _dstRate = -1;

        public void Reset()
        {
            _acc = 0;
            _prev = 0;
            _lp1 = 0;
            _lp2 = 0;
            _srcRate = -1;
            _dstRate = -1;
        }

        public float[] Process(float[] input, int srcRate, int dstRate)
        {
            if (input.Length == 0 || srcRate <= 0 || dstRate <= 0) return Array.Empty<float>();
            if (srcRate == dstRate) return input;

            if (_srcRate != srcRate || _dstRate != dstRate)
            {
                _srcRate = srcRate;
                _dstRate = dstRate;
                _step = (double)srcRate / dstRate;
                _acc = 0;
            }

            var output = new List<float>(Math.Max(1, (int)(input.Length / _step) + 2));
            foreach (var raw in input)
            {
                float smoothed = (raw + _lp1 + _lp2) / 3f;
                _lp2 = _lp1;
                _lp1 = raw;

                _acc += 1.0;
                while (_acc >= _step)
                {
                    _acc -= _step;
                    double t = 1.0 - _acc / _step;
                    if (t < 0) t = 0;
                    if (t > 1) t = 1;
                    output.Add((float)(_prev + (smoothed - _prev) * t));
                }
                _prev = smoothed;
            }
            return output.ToArray();
        }
    }
}
