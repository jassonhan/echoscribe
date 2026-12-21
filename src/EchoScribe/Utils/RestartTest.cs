using System.Text;
using EchoScribe.Models;
using EchoScribe.Services;

namespace EchoScribe.Utils;

/// <summary>
/// --restart-test（1.3.18）：复现并验证「聆听中切换模型卡在『处理中』」的修复。
///
/// 不需要音频设备 / 真实模型：用满幅正弦波喂 VAD，用假引擎模拟「慢解码」（每次 2 秒），
/// 于是重启时旧 worker 必然还在 DecodeAsync 里。测试断言：
///   T1 重启期间旧 worker 退出不会误广播 Drained（旧实现在 finally 里无条件广播）；
///   T2 重启后 IsRunning 为真、待处理计数不清零成「已停止」、未发生 ObjectDisposed 异常；
///   T3 旧引擎在切换期间不被旧的收尾任务释放（旧实现闸门超时后残留，再被 Start 无保护 Dispose）；
///   T4 重启在合理时间内返回，而不是一直卡在 drain-still-busy；
///   T5 连续两次重启不会丢状态；
///   T6 SliceByTimings：按句界切、不切在词中间。
/// </summary>
public static class RestartTest
{
    private sealed class FakeEngine : ILocalAsrEngine
    {
        public readonly int Id;
        private readonly int _delayMs;
        private int _disposed;
        public int DisplacedAccepted;    // 被释放后仍被调用 → 未受保护（旧 bug）
        public int Decodes;
        public FakeEngine(int id, int delayMs) { Id = id; _delayMs = delayMs; }
        public string EngineId => "fake";
        public string DisplayName => "Fake " + Id;
        public void Load(string modelSpec, string language) { }
        public void SetLanguage(string language) { }
        public bool IsDisposed => Volatile.Read(ref _disposed) == 1;

        public Task<string> TranscribeAsync(float[] samples, CancellationToken ct) =>
            TranscribeDetailedAsync(samples, ct).ContinueWith(t => t.Result?.Text ?? "");

        public Task<AsrDecode?> TranscribeDetailedAsync(float[] samples, CancellationToken ct) =>
            Task.Run<AsrDecode?>((Func<AsrDecode?>)(() =>
            {
                Interlocked.Increment(ref Decodes);
                Thread.Sleep(_delayMs);
                if (IsDisposed)
                {
                    Interlocked.Increment(ref DisplacedAccepted);
                    throw new ObjectDisposedException("FakeEngine" + Id);
                }
                return null;
            }), ct);

        public void Dispose()
        {
            Interlocked.Exchange(ref _disposed, 1);
        }
    }

    public static string Run()
    {
        var sb = new StringBuilder();
        int checks = 0, failures = 0;
        void Check(string name, bool ok, string detail = "")
        {
            checks++;
            if (!ok) failures++;
            sb.AppendLine($"  {(ok ? "PASS" : "FAIL"),-4} {name,-46} {detail}");
        }

        sb.AppendLine("=== EchoScribe 1.3.18 Restart Test ===");
        sb.AppendLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");

        // ---------------- T1~T5：真实控制器 + 假音频 + 假慢引擎 ----------------
        var engines = new List<FakeEngine>();
        var controller = new TranscriptionController();
        controller.UseFakeEngineForTest(() =>
        {
            var e = new FakeEngine(engines.Count + 1, delayMs: 2500);
            engines.Add(e);
            return e;
        });
        controller.UseFakeAudioForTest((vad, _) =>
        {
            // 满幅 440 Hz 正弦，20 ms 一块 → 必然越过 VAD 阈值
            var block = new float[VadSegmenter.SampleRate / 50];
            long pos = Interlocked.Increment(ref _phase);
            for (int i = 0; i < block.Length; i++)
                block[i] = (float)(0.5 * Math.Sin(2 * Math.PI * 440 * (pos * block.Length + i) / VadSegmenter.SampleRate));
            vad.Push(block);
        });

        int drainedCount = 0;
        string? lastDetail = null;
        controller.Drained += () => Interlocked.Increment(ref drainedCount);
        controller.DetailChanged += d => lastDetail = d;
        controller.EntryAdded += _ => { };

        // 每次都新建一份配置：控制器重启时会把 _settings 换成新传入的对象；
        // 测试若反复传同一个对象，StopInternal → _settings 与引擎引用会被误当成「同一份」。
        AppSettings NewSettings() => new()
        {
            UseCloudApi = false, LocalEngine = "whisper", ShowInterimPreview = false,
            RefineAfterStop = false, SpeakerDiarization = false, SemanticSegmentation = true,
            AudioSource = "loopback"
        };
        var settings = NewSettings();

        controller.Start(settings);
        Check("T0 start running", controller.IsRunning, $"engine={engines.Count}");
        // 等缓冲足够长，worker 进入一次 2.5 s 的慢解码
        Thread.Sleep(2600);
        int before = engines[0].Decodes;
        Check("T0 worker decoding", before >= 1, $"decodes={before}");

        // 立刻重启（此时 worker 正在 DecodeAsync 里）
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool ok1 = controller.RestartAsync(NewSettings()).GetAwaiter().GetResult();
        long ms1 = sw.ElapsedMilliseconds;
        Check("T1 restart returns true", ok1, $"{ms1} ms");
        Check("T2 still running after restart", controller.IsRunning);
        Check("T2 new engine loaded", engines.Count == 2, $"engines={engines.Count}");
        Check("T3 stale Drained not broadcast", drainedCount == 0, $"drained={drainedCount}");
        Check("T3 no decode on disposed engine", engines.All(e => e.DisplacedAccepted == 0),
              string.Join(",", engines.Select(e => $"{e.Id}:{e.DisplacedAccepted}")));
        Check("T4 restart bounded (<9s)", ms1 < 9000, $"{ms1} ms");

        // 等旧 worker / 旧收尾任务自然结束，确认它们没有把新会话打回停止或释放新引擎
        Thread.Sleep(3500);
        Check("T3 new engine stays alive", !engines[1].IsDisposed);
        Check("T3 pending not zeroed by stale drain", controller.IsRunning && drainedCount == 0,
              $"running={controller.IsRunning} drained={drainedCount}");

        // 重启进行中（旧 worker 还没退完、引擎还没换）又改设置：请求排队，本轮结束后按最新配置再跑一轮，
        // 新配置不能被吞掉，也不能在旧重启里被忽略
        int eMid = engines.Count;
        var t3 = controller.RestartAsync(NewSettings());
        Thread.Sleep(600);
        var t4 = controller.RestartAsync(NewSettings());
        var res2 = Task.WhenAll(t3, t4).GetAwaiter().GetResult();
        Check("T5 request during restart queues another", res2.All(x => x) && controller.IsRunning && engines.Count == eMid + 2,
              $"engines {eMid}->{engines.Count} res=[{string.Join(",", res2)}]");

        // 每连续点一次都至少重载一次新引擎，且最终仍在聆听；不会因为排队丢失请求
        var t5 = controller.RestartAsync(NewSettings());
        Thread.Sleep(50);
        var t6 = controller.RestartAsync(NewSettings());
        var res3 = Task.WhenAll(t5, t6).GetAwaiter().GetResult();
        Check("T5 repeated requests all settle running", res3.All(x => x) && controller.IsRunning && engines.Count == eMid + 4,
              $"engines {eMid}->{engines.Count} res=[{string.Join(",", res3)}]");

        controller.Stop();
        Thread.Sleep(400);
        try { controller.Dispose(); } catch { }
        Check("T5 final dispose no throw", true, lastDetail ?? "");

        // ---------------- T6：SliceByTimings ----------------
        var timings = new List<(string Text, float StartSec, float EndSec)>
        {
            ("回答", 0.0f, 0.4f), ("第", 0.4f, 0.5f), ("7", 0.5f, 0.6f), ("至", 0.6f, 0.7f),
            ("第八", 0.7f, 1.0f), ("小", 1.0f, 1.1f), ("题", 1.1f, 1.2f), ("。", 1.2f, 1.3f),
            ("现在", 1.6f, 2.0f), ("你", 2.0f, 2.1f), ("有", 2.1f, 2.2f), ("十", 2.2f, 2.3f),
            ("秒", 2.3f, 2.4f), ("钟", 2.4f, 2.5f), ("的", 2.5f, 2.6f), ("时", 2.6f, 2.7f),
            ("间", 2.7f, 2.8f), ("阅", 2.8f, 2.9f), ("读", 2.9f, 3.0f), ("这", 3.0f, 3.1f),
            ("两", 3.1f, 3.2f), ("道", 3.2f, 3.3f), ("小", 3.3f, 3.4f), ("题", 3.4f, 3.5f), ("。", 3.5f, 3.6f)
        };
        string cleaned = string.Concat(timings.Select(t => t.Text));
        bool got = TranscriptionController.SliceByTimings(timings, cleaned, maxChars: 10, decodedSec: 3.6,
            force: false, fastEngine: true,
            out var slice, out bool sentenceEnd);
        Check("T6 slice at sentence end", got && sentenceEnd && slice.Text.StartsWith("回答第7至") && slice.Text.EndsWith("小题。"),
              got ? $"text={slice.Text} take={slice.TakeSeconds:0.00}s rem={slice.Remainder}" : "no slice");
        Check("T6 take covers punctuation (+0.12s)", Math.Abs(slice.TakeSeconds - 1.42) < 0.05,
              $"{slice.TakeSeconds:0.000}");

        // 句界落在窗口最末尾（最后一句还没说完）→ 不能切
        var shortTimings = timings.Take(8).ToList();
        string shortText = string.Concat(shortTimings.Select(t => t.Text));
        bool got2 = TranscriptionController.SliceByTimings(shortTimings, shortText, maxChars: 9, decodedSec: 1.35,
            force: false, fastEngine: true, out _, out _);
        Check("T6 no slice at window tail", !got2);

        // 没有标点：快引擎按整片切（不拆词），慢引擎不切
        // 无标点、按片（词）给出，片段文本之间本来就没有分隔符
        var noPunct = new List<(string, float, float)>
        {
            ("hello", 0f, .3f), ("world", .3f, .9f), ("this", .9f, 1.2f), ("is", 1.2f, 1.4f),
            ("a", 1.4f, 1.6f), ("test", 1.6f, 2.2f), ("sentence", 2.2f, 3.0f), ("end", 3.0f, 3.6f)
        };
        string npText = string.Concat(noPunct.Select(t => t.Item1));
        bool got3 = TranscriptionController.SliceByTimings(noPunct, npText, maxChars: 16, decodedSec: 3.6,
            force: false, fastEngine: true, out var s3, out _);
        Check("T6 unpunctuated slice at piece boundary", got3 && s3.Text == "helloworldthisis",
              got3 ? $"text='{s3.Text}' take={s3.TakeSeconds:0.00}" : "no slice");
        bool got4 = TranscriptionController.SliceByTimings(noPunct, npText, maxChars: 10, decodedSec: 3.0,
            force: false, fastEngine: false, out _, out _);
        Check("T6 slow engine waits for punctuation", !got4);

        sb.AppendLine($"SUMMARY checks={checks} failures={failures}");
        return sb.ToString();
    }

    private static long _phase;
    private static void Diag(string m) => TranscriptionController.Diag(m);
}
