using System.Diagnostics;
using System.Text;
using EchoScribe.Models;
using EchoScribe.Services;

namespace EchoScribe.Utils;

/// <summary>
/// 生命周期自检（--lifecycle-test）：验证「开始聆听 → 停止」之后，重资源真的还给了系统。
///
/// 为什么需要这条断言：`--mem-probe` 只证明「Dispose 能把内存降下来」，
/// 但用户的问题是「**停止之后**还占着」。中间还有两步容易出错：
///   ① Stop 的 drain 是异步的，释放必须等 worker 真正结束；
///   ② 收尾期间用户可能又点了开始，这时不能抢它正在用的实例。
/// 这条自检把「Stop 之后 Private 是否回到基线附近」变成可回归的事实。
/// </summary>
internal static class LifecycleTest
{
    private static (double Managed, double Private, double Ws) Snap()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        using var p = Process.GetCurrentProcess();
        p.Refresh();
        return (GC.GetTotalMemory(false) / 1048576.0,
                p.PrivateMemorySize64 / 1048576.0,
                p.WorkingSet64 / 1048576.0);
    }

    private static void Line(StringBuilder sb, string tag, (double Managed, double Private, double Ws) s) =>
        sb.AppendLine($"{tag,-30}托管={s.Managed,7:F1} MB   Private={s.Private,7:F1} MB   WS={s.Ws,7:F1} MB");

    public static string Run()
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== 生命周期自检 --lifecycle-test ===");
        sb.AppendLine($"PID={Environment.ProcessId} · ONNX={OnnxBackend.Provider}（{OnnxBackend.Status}）");
        sb.AppendLine();

        int failures = 0;
        void Check(string name, bool ok, string detail = "")
        {
            sb.AppendLine($"  {(ok ? "PASS" : "FAIL")} {name,-40}{detail}");
            if (!ok) failures++;
        }

        var baseline = Snap();
        Line(sb, "[0] 基线（未创建控制器）", baseline);

        var settings = new AppSettings
        {
            UseCloudApi = false,
            LocalEngine = "sensevoice",
            MusicVocalSeparation = true,     // 故意开分离：它才是内存大头
            ShowInterimPreview = false,
            Language = "zh",
        };

        double loaded = 0, stopped = 0;
        var controller = new TranscriptionController();
        try
        {
            string lastError = "";
            controller.Error += m => lastError = m;
            controller.StatusChanged += m => sb.AppendLine($"      [status] {m}");

            var swStart = Stopwatch.StartNew();
            controller.Start(settings);
            swStart.Stop();
            sb.AppendLine($"      Start 返回耗时 {swStart.ElapsedMilliseconds} ms，IsRunning={controller.IsRunning}");

            // 采集 2.5 秒：让 loopback 真的跑起来（即使没有声音，回调也在跑）
            Thread.Sleep(2500);

            var running = Snap();
            Line(sb, "[1] 转录中（2.5 s）", running);
            loaded = running.Private;

            controller.Stop();
            sb.AppendLine($"      Stop 后 IsDraining={controller.IsDraining}");

            // 等 drain（最多 60 s：真实歌曲段落可能还在解码）
            var swDrain = Stopwatch.StartNew();
            while (controller.IsDraining && swDrain.Elapsed.TotalSeconds < 60)
                Thread.Sleep(200);
            swDrain.Stop();
            Thread.Sleep(800);   // 给释放路径一点时间完成

            var after = Snap();
            Line(sb, "[2] 停止 + drain 完成", after);
            stopped = after.Private;

            // 再等 3 秒二次采样：用来区分「已经释放、只剩运行时常驻」和「还在持续增长」
            Thread.Sleep(3000);
            var later = Snap();
            Line(sb, "[3] 停止后再等 3 s", later);

            sb.AppendLine();
            sb.AppendLine($"  加载模型带来 ：+{loaded - baseline.Private,8:F1} MB");
            sb.AppendLine($"  停止后残留   ：+{stopped - baseline.Private,8:F1} MB（相对基线）");
            sb.AppendLine($"  3 s 后再变化 ：{later.Private - stopped,8:+0.0;-0.0;0.0} MB");
            sb.AppendLine($"  drain 耗时   ：{swDrain.ElapsedMilliseconds} ms");
            if (lastError.Length > 0) sb.AppendLine($"  控制器报错   ：{lastError}");
            sb.AppendLine();

            bool gpu = OnnxBackend.Provider is "cuda" or "smart";
            double dropRatio = loaded > 1 ? (loaded - stopped) / loaded : 0;

            Check("Start 确实加载了模型（+200 MB 以上）", loaded - baseline.Private > 200,
                  $"+{loaded - baseline.Private:F1} MB");
            // 统一判据：停止后必须比「转录中」下降 60% 以上。
            // 为什么不用固定 MB 阈值：CUDA 后端会在进程内常驻 CUDA context / cuBLAS 句柄
            // （实测残留约 1.3 GB，且不随时间继续增长），这是驱动行为，不是我们能回收的。
            Check("停止后较转录中下降 ≥60%", dropRatio >= 0.60,
                  $"{(loaded - stopped) / Math.Max(1, loaded) * 100:F1}%");
            if (!gpu)
            {
                // 纯 CPU 后端没有这层运行时，应该几乎回到基线
                // （实测残留 70~95 MB：WPF 基础 + 托管缓存，留 100 MB 余量防抖动误判）
                Check("CPU 后端停止后残留 < 100 MB", stopped - baseline.Private < 100,
                      $"+{stopped - baseline.Private:F1} MB");
            }
            Check("停止后不再持续增长（3 s 内 <30 MB）", later.Private - stopped < 30,
                  $"{later.Private - stopped:+0.0;-0.0;0.0} MB");
            Check("停止后 IsRunning=false", !controller.IsRunning);
        }
        catch (Exception ex)
        {
            sb.AppendLine($"FATAL: {ex}");
            failures++;
        }
        finally
        {
            try { controller.Dispose(); } catch { }
        }

        sb.AppendLine();
        sb.AppendLine($"=== TOTAL failures = {failures} ===");
        return sb.ToString();
    }
}
