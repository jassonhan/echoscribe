using System.IO;
using System.Windows;
using EchoScribe.Models;

namespace EchoScribe;

public partial class App : System.Windows.Application
{
    /// <summary>安装程序用这个命名事件请求本实例自行退出，避免强杀进程。</summary>
    public const string ExitEventName = "EchoScribe_ExitRequest_v1";

    private static Mutex? _singleInstanceMutex;
    private static EventWaitHandle? _exitSignal;
    private static readonly List<FileStream> _holdHandles = new();

    /// <summary>
    /// 监听安装程序的「请退出」信号。升级安装时，被加载的 DLL / EXE 无法删除，
    /// 安装程序会先发信号让本实例保存状态并自行 Shutdown，而不是结束进程。
    /// </summary>
    private static void StartExitSignalListener(string? eventName = null)
    {
        try
        {
            _exitSignal = new EventWaitHandle(false, EventResetMode.ManualReset,
                eventName ?? ExitEventName, out _);
            // 上次安装可能留下已置位的事件；新实例启动时复位，保证信号是一次性的
            _exitSignal.Reset();
            _ = Task.Run(() =>
            {
                _exitSignal!.WaitOne();
                var app = Current;
                try { app?.Dispatcher.BeginInvoke(new Action(() => app.Shutdown(0))); }
                catch { }
            });
        }
        catch { }
    }

    public static void ApplyTheme(bool dark)
    {
        if (Current == null) return;
        var merged = Current.Resources.MergedDictionaries;
        for (int i = merged.Count - 1; i >= 0; i--)
        {
            string? src = merged[i].Source?.OriginalString;
            if (src != null && (src.Contains("Themes/Dark.xaml") || src.Contains("Themes/Light.xaml")))
                merged.RemoveAt(i);
        }
        merged.Insert(0, new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/Themes/{(dark ? "Dark" : "Light")}.xaml", UriKind.Absolute)
        });
    }

    private static void WriteReport(string fileName, string content)
    {
        try
        {
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, fileName),
                content, System.Text.Encoding.UTF8);
        }
        catch { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        string mode = e.Args.Length > 0 ? e.Args[0] : "";
        // 1.3.8：命令行自检 / GPU 探测固定按「智能分配」探测后端。
        // 这里刻意不调用 AppSettings.Load()：它会做版本迁移并写回用户的 settings.json，
        // 测试模式不该碰正在运行的实例的配置。正常 UI 由 MainWindow.Window_Loaded 用真实设置再配一次。
        // 没有 GPU 运行库时 OnnxBackend 会安全回退 CPU，不影响任何测试模式。
        try
        {
            EchoScribe.Services.OnnxBackend.Configure(
                new AppSettings { OnnxProvider = EchoScribe.Services.OnnxBackend.Smart });
        }
        catch { }

        if (mode == "--selftest")
        {
            string report;
            try { report = Utils.SelfTest.Run(); }
            catch (Exception ex) { report = "FATAL: " + ex; }
            WriteReport("selftest.txt", report);
            Shutdown(0);
            return;
        }

        if (mode == "--pipeline-test")
        {
            string report;
            // 必须丢到线程池执行：OnStartup 运行在 WPF UI 线程，直接
            // GetAwaiter().GetResult() 会因 SynchronizationContext 造成死锁。
            try { report = Task.Run(() => Utils.PipelineTest.RunAsync()).GetAwaiter().GetResult(); }
            catch (Exception ex) { report = "FATAL: " + ex; }
            WriteReport("pipeline-test.txt", report);
            Shutdown(0);
            return;
        }

        if (mode == "--speaker-test")
        {
            string report;
            // 放线程池：模型加载与 ONNX 推理都不应阻塞 UI 线程的消息循环
            try { report = Task.Run(() => Utils.SpeakerTest.Run()).GetAwaiter().GetResult(); }
            catch (Exception ex) { report = "FATAL: " + ex; }
            WriteReport("speaker-test.txt", report);
            Shutdown(0);
            return;
        }

        if (mode == "--file-test")
        {
            string report;
            // 真实歌曲解码 + VAD + ASR 都是 CPU 密集，放线程池并保持 UI 消息循环
            try { report = Task.Run(() => Utils.FileTest.Run()).GetAwaiter().GetResult(); }
            catch (Exception ex) { report = "FATAL: " + ex; }
            WriteReport("file-test.txt", report);
            Shutdown(0);
            return;
        }

        if (mode == "--speaker-file-test")
        {
            string report;
            try { report = Task.Run(() => Utils.SpeakerFileTest.Run()).GetAwaiter().GetResult(); }
            catch (Exception ex) { report = "FATAL: " + ex; }
            WriteReport("speaker-file-test.txt", report);
            Shutdown(0);
            return;
        }

        if (mode == "--swallow-test")
        {
            string report;
            try { report = Task.Run(() => Utils.SwallowTest.Run()).GetAwaiter().GetResult(); }
            catch (Exception ex) { report = "FATAL: " + ex; }
            WriteReport("swallow-test.txt", report);
            Shutdown(0);
            return;
        }

        if (mode == "--restart-test")
        {
            string report;
            try { report = Task.Run(() => Utils.RestartTest.Run()).GetAwaiter().GetResult(); }
            catch (Exception ex) { report = "FATAL: " + ex; }
            WriteReport("restart-test.txt", report);
            Shutdown(0);
            return;
        }

        if (mode == "--commit-test")
        {
            string report;
            // 真实 TTS + ONNX 推理都是 CPU 密集，放线程池、保持 UI 消息循环。
            try { report = Task.Run(() => Utils.CommitTest.Run()).GetAwaiter().GetResult(); }
            catch (Exception ex) { report = "FATAL: " + ex; }
            WriteReport("commit-test.txt", report);
            Shutdown(0);
            return;
        }

        if (mode == "--make-test-audio")
        {
            string report = Utils.StreamTest.GenerateCorpora(
                Path.Combine(AppContext.BaseDirectory, "..", "..", "testdata"));
            WriteReport("make-test-audio.txt", report);
            Shutdown(0);
            return;
        }

        if (mode == "--ui-shot")
        {
            base.OnStartup(e);
            ApplyTheme(AppSettings.Load().DarkTheme);
            var shotWindow = new MainWindow();
            shotWindow.Show();
            var shotTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(2.5)
            };
            shotTimer.Tick += (_, _) =>
            {
                shotTimer.Stop();
                shotWindow.AuditApplyInterim(new EchoScribe.Services.TranscriptionController.InterimPreview(
                    "而且这条路我们以前走过很多次了", "", "", 6.4,
                    "今天先说到这里。我们先确认三件事，第一件事是新的断句规则。"));
                shotWindow.Dispatcher.BeginInvoke(new Action(() =>
                {
                    string file = Path.Combine(Environment.CurrentDirectory, "ui-shot.png");
                    bool ok = shotWindow.AuditSaveShot(file);

                    // 再截一张设置页：1.3.7 的「隐藏详情」和运行设备都在那儿
                    shotWindow.AuditNavigate("settings");
                    shotWindow.UpdateLayout();
                    shotWindow.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        string file2 = Path.Combine(Environment.CurrentDirectory, "ui-shot-settings.png");
                        bool ok2 = shotWindow.AuditSaveShot(file2);

                        // 第三张：打开「隐藏详情」后的设置页
                        shotWindow.AuditSetHideDetails(true);
                        string file3 = Path.Combine(Environment.CurrentDirectory, "ui-shot-hidden.png");
                        bool ok3 = shotWindow.AuditSaveShot(file3);
                        File.WriteAllText(Path.Combine(Environment.CurrentDirectory, "ui-shot.txt"),
                            (ok ? "SHOT OK " + file : "SHOT FAILED") + "\n" +
                            (ok2 ? "SHOT OK " + file2 : "SHOT FAILED") + "\n" +
                            (ok3 ? "SHOT OK " + file3 : "SHOT FAILED"));
                        Shutdown(0);
                    }), System.Windows.Threading.DispatcherPriority.ContextIdle);
                }), System.Windows.Threading.DispatcherPriority.ContextIdle);
            };
            shotTimer.Start();
            return;
        }

        if (mode == "--gpu-test")
        {
            string report;
            // 必须在后台线程跑：内部有 .GetAwaiter().GetResult()，
            // 在 UI 线程同步等待 await 会死锁（实测卡死 300 秒无输出）。
            try { report = Task.Run(() => Utils.GpuTest.Run()).GetAwaiter().GetResult(); }
            catch (Exception ex) { report = "FATAL: " + ex; }
            WriteReport("gpu-test.txt", report);
            Shutdown(0);
            return;
        }

        if (mode == "--lifecycle-test")
        {
            string report;
            // Start/Stop 里都有同步等待，必须离开 UI 线程
            try { report = Task.Run(() => Utils.LifecycleTest.Run()).GetAwaiter().GetResult(); }
            catch (Exception ex) { report = "FATAL: " + ex; }
            WriteReport("lifecycle-test.txt", report);
            Shutdown(0);
            return;
        }

        if (mode == "--mem-probe")
        {
            string report;
            // 同 --gpu-test：内部有同步等待，必须离开 UI 线程
            try { report = Task.Run(() => Utils.MemProbe.Run()).GetAwaiter().GetResult(); }
            catch (Exception ex) { report = "FATAL: " + ex; }
            WriteReport("mem-probe.txt", report);
            Shutdown(0);
            return;
        }

        if (mode == "--stream-test")
        {
            string report;
            try { report = Task.Run(() => Utils.StreamTest.Run()).GetAwaiter().GetResult(); }
            catch (Exception ex) { report = "FATAL: " + ex; }
            WriteReport("stream-test.txt", report);
            Shutdown(0);
            return;
        }

        if (mode == "--provider-test")
        {
            string report;
            // 纯离线：只验证凭据/签名/请求构造/响应解析，不联网、不触碰真实配置。
            try { report = Task.Run(() => Utils.ProviderTest.Run()).GetAwaiter().GetResult(); }
            catch (Exception ex) { report = "FATAL: " + ex; }
            WriteReport("provider-test.txt", report);
            Shutdown(0);
            return;
        }

        if (mode == "--preview-test")
        {
            string report;
            // 真实歌曲 / ONNX 推理都是 CPU 密集，放线程池、保持 UI 消息循环。
            try { report = Task.Run(() => Utils.PreviewTest.Run()).GetAwaiter().GetResult(); }
            catch (Exception ex) { report = "FATAL: " + ex; }
            WriteReport("preview-test.txt", report);
            Shutdown(0);
            return;
        }

        if (mode == "--engine-test")
        {
            string report;
            // 真实 FLAC + ONNX 推理都是 CPU 密集，放线程池、保持 UI 消息循环。
            try { report = Task.Run(() => Utils.EngineTest.Run()).GetAwaiter().GetResult(); }
            catch (Exception ex) { report = "FATAL: " + ex; }
            WriteReport("engine-test.txt", report);
            Shutdown(0);
            return;
        }

        if (mode == "--ui-audit")
        {
            base.OnStartup(e);
            ApplyTheme(AppSettings.Load().DarkTheme);
            var window = new MainWindow();
            window.Show();
            var timer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(2)
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                string report;
                try { report = Utils.UiAudit.Run(window); }
                catch (Exception ex) { report = "UI AUDIT FAIL: " + ex; }
                WriteReport("ui-audit.txt", report);
                window.AuditAllowExit();
                Shutdown(0);
            };
            timer.Start();
            return;
        }

        if (mode == "--make-eval-set")
        {
            string report;
            try { report = Utils.AsrEval.MakeSet(e.Args.Length > 1 ? e.Args[1] : null); }
            catch (Exception ex) { report = "FATAL: " + ex; }
            WriteReport("make-eval-set.txt", report);
            Shutdown(0);
            return;
        }

        if (mode == "--refine-test")
        {
            string report;
            try
            {
                report = Task.Run(() => Utils.AsrEval.RefineOne(
                    e.Args.Length > 1 ? e.Args[1] : "",
                    e.Args.Length > 2 ? e.Args[2] : null,
                    e.Args.Length > 3 ? e.Args[3] : null)).GetAwaiter().GetResult();
            }
            catch (Exception ex) { report = "FATAL: " + ex; }
            WriteReport("refine-test.txt", report);
            Shutdown(0);
            return;
        }

        if (mode == "--asr-eval")
        {
            string report;
            // 解码是 CPU/GPU 密集，丢线程池并保持消息循环（与 --engine-test 同理）
            try { report = Task.Run(() => Utils.AsrEval.Run(e.Args.Length > 1 ? e.Args[1] : null, e.Args.Length > 2 ? e.Args[2] : null)).GetAwaiter().GetResult(); }
            catch (Exception ex) { report = "FATAL: " + ex; }
            WriteReport("asr-eval.txt", report);
            Shutdown(0);
            return;
        }

        if (mode == "--gui-smoke")
        {
            string smokePath = Path.Combine(AppContext.BaseDirectory, "gui-smoke.txt");
            DispatcherUnhandledException += (_, args) =>
            {
                WriteReport("gui-smoke.txt", "GUI SMOKE FAIL: " + args.Exception);
                args.Handled = true;
                Shutdown(1);
            };
            base.OnStartup(e);
            ApplyTheme(AppSettings.Load().DarkTheme);
            var window = new MainWindow();
            window.Show();
            var timer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(3)
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                WriteReport("gui-smoke.txt", $"GUI SMOKE PASS  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                window.AuditAllowExit();
                Shutdown(0);
            };
            timer.Start();
            return;
        }

        // 安装升级回归测试专用：不显示窗口、不占用单实例互斥体（可与正式实例共存），
        // 但真实持有安装目录内若干 DLL 的读句柄，模拟「旧版仍在运行」的占用状态。
        if (mode is "--install-hold" or "--install-hold-legacy")
        {
            base.OnStartup(e);
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            // legacy 模式刻意不监听安装包的退出事件，用来模拟 1.1.0 及更早的旧实例，
            // 验证 Restart Manager / restartreplace 的兜底路径。
            StartExitSignalListener(mode == "--install-hold"
                ? ExitEventName : "EchoScribe_TestExit_v1");
            foreach (string name in new[] { "Accessibility.dll", "EchoScribe.dll" })
            {
                string path = Path.Combine(AppContext.BaseDirectory, name);
                try
                {
                    if (File.Exists(path))
                        _holdHandles.Add(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read));
                }
                catch { }
            }
            return;
        }

        _singleInstanceMutex = new Mutex(true, "EchoScribe_SingleInstance_2026_v1", out bool createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show("回声听写已经在运行中，请查看系统托盘。", "回声听写",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "EchoScribe");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "crash.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {args.Exception}");
            }
            catch { }
            System.Windows.MessageBox.Show($"发生未处理异常：{args.Exception.Message}\n\n详情已写入 %APPDATA%\\EchoScribe\\crash.log",
                "回声听写", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        base.OnStartup(e);
        ApplyTheme(AppSettings.Load().DarkTheme);
        StartExitSignalListener();
        new MainWindow().Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        foreach (var h in _holdHandles)
        {
            try { h.Dispose(); } catch { }
        }
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
