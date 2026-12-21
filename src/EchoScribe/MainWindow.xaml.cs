using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using EchoScribe.Models;
using EchoScribe.Services;
using EchoScribe.Utils;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;
using WpfMessageBox = System.Windows.MessageBox;
using Rectangle = System.Windows.Shapes.Rectangle;
using ComboBox = System.Windows.Controls.ComboBox;
using Path = System.IO.Path;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;

namespace EchoScribe;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<TranscriptEntry> _entries = new();
    private readonly TranscriptionController _controller = new();
    private readonly HotKeyService _hotkeys = new();
    private readonly DispatcherTimer _uiTimer = new();
    private readonly DispatcherTimer _waveTimer = new();
    private readonly List<Rectangle> _waveBars = new();
    private readonly double[] _waveHeights = new double[40];

    private AppSettings _settings = new();
    private WinForms.NotifyIcon? _tray;
    private bool _initializing = true;
    private bool _reallyExit;
    private bool _busyStarting;
    private bool _hadError;
    private bool _stopRequested;
    private string? _modelNotice;
    // 1.3.2：引擎 + 模型合一的候选列表；_syncingEngine 防止两个下拉互相触发。
    private IReadOnlyList<EngineOption> _engineOptions = Array.Empty<EngineOption>();
    private bool _syncingEngine;
    private double _level;
    private DateTime _sessionStart;

    public MainWindow()
    {
        InitializeComponent();
    }

    // ---------------- 初始化 ----------------

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _settings = AppSettings.Load();
        // 1.3.8：必须在任何 ONNX 组件（引擎 / 人声分离 / 声纹）被构造之前决定后端，
        // 因为 DLL 只能加载一次；运行中改设置要下一次开始才生效。
        OnnxBackend.Configure(_settings);
        App.ApplyTheme(_settings.DarkTheme);

        // 旧配置可能指向未随安装包提供的模型（卸载不会删除 settings.json）。
        // 自动回退到已安装的模型，避免一开始就弹「找不到模型文件」。
        var (_, notice) = ModelManager.EnsureUsableModel(_settings);
        // 1.3.2：引擎不可用（旧 UI 里选过未下载的档位）时同样自动回退，别让界面停在「需下载」。
        var (_, engineNotice) = ModelManager.EnsureUsableEngine(_settings);
        _modelNotice = string.IsNullOrEmpty(engineNotice)
            ? notice
            : string.IsNullOrEmpty(notice) ? engineNotice : notice + "；" + engineNotice;

        TranscriptList.ItemsSource = _entries;
        HistoryList.ItemsSource = _entries;
        _entries.CollectionChanged += (_, _) => UpdateCounts();

        WireController();
        InitWaveBars();
        RefreshDevices();
        InitModelCombos();
        InitCloudUi();          // 1.3.0：多服务商下拉 + 动态凭据输入框
        InitDeviceUi();         // 1.3.1：运行设备 / 推理线程
        ApplyVersionText();     // 1.3.1：标题栏显示版本号
        ApplySettingsToUi();
        InitTray();

        _hotkeys.Pressed += () => Dispatcher.BeginInvoke(new Action(() => _ = ToggleStartAsync()));
        if (!_hotkeys.Register(this))
            DetailText.Text = "全局热键被占用，可使用界面按钮开始 / 停止。";

        _uiTimer.Interval = TimeSpan.FromSeconds(1);
        _uiTimer.Tick += UiTimer_Tick;
        _waveTimer.Interval = TimeSpan.FromMilliseconds(55);
        _waveTimer.Tick += WaveTimer_Tick;
        // 1.3.19：初始不启动 —— 只有聆听中才需要波形（之前空闲时也每 55 ms 重绘 40 个元素）

        _initializing = false;
        ApplySourceEnabledState();
        UpdateModelStatus();
        UpdateEngineUi();       // 1.3.0：按所选本地引擎刷新模型/歌曲模式说明
        UpdateCounts();
        ThemeIcon.Text = _settings.DarkTheme ? "☾" : "☀";
        if (_modelNotice != null) DetailText.Text = _modelNotice;
        InitSpeakerUi();

        if (_settings.StartOnLaunch)
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                await Task.Delay(700);
                await ToggleStartAsync();
            }), DispatcherPriority.Background);
    }

    private void WireController()
    {
        _controller.EntryAdded += entry => Dispatcher.Invoke(() =>
        {
            _entries.Add(entry);
            TranscriptScroll.ScrollToEnd();
        });

        // 1.3.18：重启进行中，控制器内部「已停止 / 正在收尾」等状态与细节属于旧会话的残响，不往界面上盖
        _controller.StatusChanged += status => Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            // 重启期间统一由重启流程维护状态（旧的「已停止 / 正在收尾」不往界面上盖）
            if (_restartPendingDetail != null || _restartRunning) return;
            SetStatus(status);
        }));

        _controller.DetailChanged += detail => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_restartPendingDetail != null || _restartRunning) return;
            DetailText.Text = detail;
        }));

        // 1.3.1：未断句的中间结果 → 字幕区底部预览条
        _controller.InterimChanged += preview =>
            Dispatcher.BeginInvoke(new Action(() => ApplyInterim(preview)));

        _controller.LevelChanged += rms => { _level = rms; };

        _controller.PendingChanged += n => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (n > 0 && !_controller.IsRunning)
                DetailText.Text = $"正在识别剩余 {n} 段，结果会陆续出现…";
        }));

        // 1.3.18：收尾完成通知统一排到 UI 队列尾部 —— 同一时刻 Stop() 同步广播的「已停止」也会排在它前面，
        // 两者按发生顺序落地，避免「收尾完成 → 恢复已停止」被随后迟到的「聆听中」状态覆盖成错乱状态。
        _controller.Drained += () => Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            // 1.3.14：判据从「_stopRequested」改成「引擎是否还在跑」。
            // 旧写法依赖 _stopRequested，而「改设置自动重启识别链路」是直接调 Stop()、
            // 不会置这个标志 → 收尾完成也不恢复 UI → 按钮永远停在「处理中」（实测 CPU 为 0、
            // 进程里已无任何任务）。这是纯 UI 状态 bug，不是识别卡住。
            if (_controller.IsRunning) return;
            // 1.3.18：正在重启（切换模型/设备）时，收尾事件不代表用户要停 —— 重启流程结束后统一恢复 UI
            if (_restartPendingDetail != null) return;
            // 1.3.19：停止后精修（正常路径）会把 Drained 排在精修之前到达；此时仍显示「收尾中 / 精修中」，
            // 不把按钮提前恢复成「开始聆听」—— 否则用户在精修期间点「开始」，精修被跳过还可能和停止冲突。
            if (_controller.IsRefining || _controller.PendingCount > 0)
            {
                _uiTimer.Stop();
                _waveTimer.Stop();
                return;
            }
            RestoreStoppedUi($"已停止 · 共 {_entries.Count} 段，可导出 TXT / SRT");
        }));

        _controller.RefineProgressChanged += progress => Dispatcher.BeginInvoke(new Action(() =>
        {
            // 1.3.20：精修进度直接显示在按钮与详情栏上，不再只剩一个转圈的「处理中」
            if (_restartPendingDetail != null || !_controller.IsRefining) return;
            CancelRefineButton.IsEnabled = true;
            CancelRefineButton.Visibility = Visibility.Visible;
            SetStartBusy(true, $"精修中 {progress}");
            DetailText.Text = $"停止后精修：正在用整段音频重新解码一句一句地解，已完成 {progress} 句（比实时稿更准，稍等）…";
        }));

        _controller.RefineFinished += () => Dispatcher.BeginInvoke(new Action(() =>
        {
            // 精修结束：按钮回到「开始聆听」（正常收尾路径已经在 Drained 里做过一次）
            if (_restartPendingDetail != null) return;
            if (!_controller.IsRunning) RestoreStoppedUi("已停止 · 精修完成，草稿已更新，可导出 TXT / SRT");
        }));

        _controller.Error += message => Dispatcher.Invoke(() =>
        {
            _hadError = true;
            SetStatus("错误");
            DetailText.Text = message;
            _tray?.ShowBalloonTip(4000, "回声听写", message, WinForms.ToolTipIcon.Warning);
            if (_controller.IsRunning) _ = StopCaptureAsync();
        });
    }

    private void InitTray()
    {
        try
        {
            _tray = new WinForms.NotifyIcon
            {
                Text = "回声听写 EchoScribe",
                Visible = true,
                Icon = LoadTrayIcon()
            };
            var menu = new WinForms.ContextMenuStrip();
            menu.Items.Add("显示主窗口", null, (_, _) => ShowMainWindow());
            menu.Items.Add("开始 / 停止聆听", null, (_, _) => _ = ToggleStartAsync());
            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add("退出", null, (_, _) => ReallyExit());
            _tray.ContextMenuStrip = menu;
            _tray.DoubleClick += (_, _) => ShowMainWindow();
        }
        catch
        {
            _tray = null;   // 托盘不可用时不影响主功能
        }
    }

    private static System.Drawing.Icon LoadTrayIcon()
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "icon.ico");
            if (File.Exists(path)) return new System.Drawing.Icon(path);
        }
        catch { }
        return System.Drawing.SystemIcons.Application;
    }

    private void InitWaveBars()
    {
        WaveCanvas.Children.Clear();
        _waveBars.Clear();
        const int count = 40;
        const double gap = 2.0;
        double width = (230 - gap * (count - 1)) / count;

        for (int i = 0; i < count; i++)
        {
            var bar = new Rectangle
            {
                Width = Math.Max(1.5, width),
                Height = 3,
                RadiusX = 1.5,
                RadiusY = 1.5,
                Fill = (Brush)(TryFindResource("AccentBrush") ?? Brushes.DodgerBlue)
            };
            Canvas.SetLeft(bar, i * (width + gap));
            Canvas.SetTop(bar, 15);
            WaveCanvas.Children.Add(bar);
            _waveBars.Add(bar);
        }
    }

    private void RefreshWaveColors()
    {
        var brush = (Brush)(TryFindResource("AccentBrush") ?? Brushes.DodgerBlue);
        foreach (var bar in _waveBars) bar.Fill = brush;
    }

    private void RefreshDevices()
    {
        _devicesLoading = true;
        try
        {
            var renders = new List<AudioDeviceItem> { new("", "系统默认输出设备") };
            renders.AddRange(AudioCaptureService.ListRenderDevices());
            var captures = new List<AudioDeviceItem> { new("", "系统默认输入设备") };
            captures.AddRange(AudioCaptureService.ListCaptureDevices());

            OutputDeviceCombo.ItemsSource = renders;
            InputDeviceCombo.ItemsSource = captures;

            OutputDeviceCombo.SelectedValue = _settings.OutputDeviceId ?? "";
            InputDeviceCombo.SelectedValue = _settings.InputDeviceId ?? "";
            if (OutputDeviceCombo.SelectedIndex < 0) OutputDeviceCombo.SelectedIndex = 0;
            if (InputDeviceCombo.SelectedIndex < 0) InputDeviceCombo.SelectedIndex = 0;
        }
        finally { _devicesLoading = false; }
    }

    /// <summary>填充设备列表期间置位，避免 SelectionChanged 把「加载」当成用户改设置。</summary>
    private bool _devicesLoading;

    private void OutputDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || _devicesLoading) return;
        _settings.OutputDeviceId = OutputDeviceCombo.SelectedValue as string;
        _settings.Save();
        _ = RestartForSettingChangeAsync("输出设备");
    }

    private void InputDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || _devicesLoading) return;
        _settings.InputDeviceId = InputDeviceCombo.SelectedValue as string;
        _settings.Save();
        _ = RestartForSettingChangeAsync("输入设备");
    }

    /// <summary>
    /// 1.3.11：运行中改了「必须重建后端」的设置（模型 / 推理设备 / 音频来源 / 输入输出设备）后，
    /// 自动重启整条识别链路，**草稿保留**。
    /// 1.3.18：旧实现在重启被旧 worker 的 Drained 打到「已停止」、或 12 s 超时返回 false 时
    /// 直接 RestoreStoppedUi() → 按钮停在「处理中 / 已停止」而控制器其实已重启。现在：
    /// · 重启期间由这里统一维护状态（屏蔽控制器中途的残响回调）；
    /// · 期间再改设置只更新提示并让控制器排队（新配置在下一轮生效）；
    /// · 30 s 硬超时兜底，任何结果都会把 UI 落到确定状态并重新启动计时器。
    /// </summary>
    private async Task RestartForSettingChangeAsync(string what)
    {
        if (!_controller.IsRunning && _restartPendingDetail == null) return;
        CollectSettingsFromUi();
        _settings.Save();

        // 只有最先进入的那次（主持者）负责 UI 的忙碌态与收尾；期间到来的其他请求只发起
        // （控制器会把它们合并/排队到最新配置）并更新提示，不再单独收尾 —— 避免两次收尾交错。
        _restartWhat = what;
        if (_restartRunning)
        {
            _restartPendingDetail = $"「{what}」已变更，正在按最新设置重启识别链路（草稿保留）…";
            DetailText.Text = _restartPendingDetail;
            _ = _controller.RestartAsync(_settings).ContinueWith(_ => { }, TaskScheduler.Default);
            return;
        }
        _restartRunning = true;
        SetStartBusy(true, "切换中");
        StatusText.Text = "正在切换…";
        StatusDot.Fill = (Brush)(TryFindResource("WarningBrush") ?? Brushes.Orange);
        DetailText.Text = $"「{what}」已变更，正在重启识别链路（草稿保留）…";
        _restartPendingDetail = DetailText.Text;
        _drainWatchdog?.Stop();

        bool ok;
        try
        {
            var restart = _controller.RestartAsync(_settings);
            // 硬超时：控制器按「旧 worker 退出(≤8s) + 新链路加载 + 可能的一轮排队补跑」执行；
            // 超过 30 s 一定给用户一个可操作的状态（不无限转圈）
            var done = await Task.WhenAny(restart, Task.Delay(30000));
            ok = done == restart && restart.IsCompletedSuccessfully && restart.Result && _controller.IsRunning;
        }
        catch (Exception ex)
        {
            DiagLog("restart:ui-exception " + ex.Message);
            ok = false;
        }

        // 重启期间（含旧 worker 退出的瞬间）可能收到过 Drained / 旧的「已停止」：
        // 回到这里时按控制器的真实状态重新对齐 UI，而不是沿用中途被改坏的半截状态。
        _restartPendingDetail = null;
        _restartRunning = false;
        RestoreRestartedUi(failed: !ok);
    }

    /// <summary>1.3.18：重启流程收尾 —— 按控制器真实状态恢复 UI（聆听中 / 失败已停止两种确定状态）。</summary>
    private void RestoreRestartedUi(bool failed = false)
    {
        string finalWhat = _restartWhat;
        if (_controller.IsRunning)
        {
            _uiTimer.Start();
            _waveTimer.Start();
            SetStartBusy(false);
            StartButtonText.Text = "停止聆听";
            StartButtonIcon.Text = "■";
            SetStatus("聆听中");
            DetailText.Text = failed
                ? $"「{finalWhat}」已重启：识别链路已恢复运行，草稿内容保留"
                : $"「{finalWhat}」已生效：识别链路已重启，草稿内容保留";
        }
        else
        {
            _uiTimer.Stop();
            RestoreStoppedUi($"「{finalWhat}」重启失败：已在停止状态，可重新点「开始聆听」（草稿保留，诊断见 %APPDATA%\\EchoScribe\\diag.log）");
        }
    }

    private bool _restartRunning;
    private string _restartWhat = "";
    /// <summary>1.3.18：重启进行中时非空 —— Drained / StatusChanged / DetailChanged 回调据此区分
    /// 「收尾完成」与「重启中旧 worker 退出」，避免把 UI 中途打回「已停止」。</summary>
    private string? _restartPendingDetail;

    private static void DiagLog(string msg)
    {
        try { EchoScribe.Services.TranscriptionController.Diag(msg); } catch { }
    }

    /// <summary>1.3.2：引擎与模型合并成一个列表，首页与设置页共用同一份数据源。</summary>
    private void InitModelCombos()
    {
        _engineOptions = ModelManager.EngineOptions();
        ModelCombo.ItemsSource = _engineOptions;
        SettingsModelCombo.ItemsSource = _engineOptions;
        SelectEngine(LocalAsrFactory.EffectiveEngine(_settings), _settings.ModelFile);
    }

    private void SelectEngine(string engineId, string? modelFile)
    {
        var opt = ModelManager.FindEngine(engineId, modelFile);
        _syncingEngine = true;
        try
        {
            if (opt != null)
            {
                if (!_engineOptions.Contains(opt)) _engineOptions = ModelManager.EngineOptions();
                ModelCombo.SelectedItem = opt;
                SettingsModelCombo.SelectedItem = opt;
            }
            else
            {
                ModelCombo.SelectedIndex = 0;
                SettingsModelCombo.SelectedIndex = 0;
            }
        }
        finally { _syncingEngine = false; }
        UpdateModelStatus();
    }

    private void SelectModel(string fileName) =>
        SelectEngine("whisper", fileName);

    /// <summary>用户在任一下拉里换了引擎/模型：写配置、同步另一个下拉、刷新说明。</summary>
    private void OnEnginePicked(EngineOption opt, bool fromHome)
    {
        if (_syncingEngine || _initializing) return;

        _syncingEngine = true;
        try
        {
            if (fromHome) SettingsModelCombo.SelectedItem = opt;
            else ModelCombo.SelectedItem = opt;
        }
        finally { _syncingEngine = false; }

        _settings.LocalEngine = opt.EngineId;
        // 未下载的 Whisper 模型不能写进配置，否则下次启动会「找不到模型」；
        // 但下拉里仍然允许选中，用户看到的是明确的「待下载」。
        if (opt.IsWhisper && opt.Ready) _settings.ModelFile = opt.ModelFile;
        _settings.Save();

        UpdateModelStatus();
        UpdateEngineUi();
        DetailText.Text = opt.Ready
            ? $"已切换到 {opt.DisplayName}"
            : $"{opt.DisplayName} 尚未下载 · 点「下载 / 检查」获取（{ModelManager.SizeText(opt.SizeBytes)}）";
        if (!opt.Ready) { _ = PromptDownloadAsync(opt); return; }

        // 1.3.11：识别模型换了必须重建解码器；运行中就自动重启（草稿保留）
        _ = RestartForSettingChangeAsync($"识别模型 {opt.DisplayName}");
    }

    private async Task PromptDownloadAsync(EngineOption opt)
    {
        var answer = WpfMessageBox.Show(
            $"「{opt.DisplayName}」还没有下载。\n\n" +
            $"大小约 {ModelManager.SizeText(opt.SizeBytes)}，下载后才能使用。\n是否现在下载？",
            "模型未安装", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        DownloadModelButton.IsEnabled = false;
        ModelProgress.Value = 0;
        ModelStatusText.Text = $"正在下载 {opt.DisplayName}…";
        var progress = new Progress<double>(v => ModelProgress.Value = v);
        try
        {
            if (opt.IsWhisper)
            {
                var item = ModelManager.Available.First(m => m.FileName == opt.ModelFile);
                await ModelManager.DownloadAsync(item, progress, CancellationToken.None);
            }
            else
            {
                await ModelManager.DownloadSherpaAsync(opt.EngineId, progress, CancellationToken.None);
            }
            _engineOptions = ModelManager.EngineOptions();
            ModelCombo.ItemsSource = _engineOptions;
            SettingsModelCombo.ItemsSource = _engineOptions;
            SelectEngine(opt.EngineId, opt.ModelFile);
            _settings.LocalEngine = opt.EngineId;
            if (opt.IsWhisper) _settings.ModelFile = opt.ModelFile;
            _settings.Save();
            ModelStatusText.Text = $"下载完成：{opt.DisplayName}";
            DetailText.Text = $"已切换到 {opt.DisplayName}";
        }
        catch (Exception ex)
        {
            ModelStatusText.Text = "下载失败：" + ex.Message;
        }
        finally
        {
            DownloadModelButton.IsEnabled = true;
            UpdateModelStatus();
        }
    }

    // ---------------- 设置与界面状态 ----------------

    private void ApplySettingsToUi()
    {
        switch (_settings.AudioSource)
        {
            case "microphone": RadioMicrophone.IsChecked = true; break;
            case "both": RadioBoth.IsChecked = true; break;
            default: RadioLoopback.IsChecked = true; break;
        }

        SelectComboByTag(LanguageCombo, _settings.Language);
        SelectComboByTag(MaxSegmentCombo, _settings.MaxSegmentSeconds.ToString());
        SelectComboByTag(CloudProviderCombo, _settings.CloudProvider);
        SelectEngine(LocalAsrFactory.EffectiveEngine(_settings), _settings.ModelFile);
        SelectComboByTag(SeparationCombo, string.IsNullOrWhiteSpace(_settings.SeparationModel)
            ? "auto" : _settings.SeparationModel);
        if (MusicDiarizationToggle != null)
            MusicDiarizationToggle.IsChecked = _settings.SpeakerDiarizationInMusic;
        if (SemanticSegmentationToggle != null)
            SemanticSegmentationToggle.IsChecked = _settings.SemanticSegmentation;
        if (ContentSegToggle != null)
            ContentSegToggle.IsChecked = _settings.ContentDrivenSegmentation;

        SilenceSlider.Value = _settings.SilenceMs;
        ThresholdSlider.Value = _settings.VadThreshold * 1000.0;
        SyncMusicToggles();     // 1.3.1：设置页与主界面两个开关保持同步

        AutoTypeToggle.IsChecked = _settings.AutoType;
        AutoStartToggle.IsChecked = _settings.AutoStartWithWindows;
        StartOnLaunchToggle.IsChecked = _settings.StartOnLaunch;
        TrayToggle.IsChecked = _settings.MinimizeToTray;
        HallucinationToggle.IsChecked = _settings.FilterHallucination;
        DarkThemeToggle.IsChecked = _settings.DarkTheme;
        HideDetailsToggle.IsChecked = _settings.HideDetails;
        if (InterimPreviewToggle != null) InterimPreviewToggle.IsChecked = _settings.ShowInterimPreview;
        ApplyHintVisibility();
        CloudToggle.IsChecked = _settings.UseCloudApi;
        // 1.3.10 查词
        if (HotwordsBox != null) HotwordsBox.Text = _settings.Hotwords ?? "";
        if (RefineToggle != null) RefineToggle.IsChecked = _settings.RefineAfterStop;
        if (DictToggle != null) DictToggle.IsChecked = _settings.DictEnabled;
        if (DictUrlBox != null) DictUrlBox.Text = _settings.DictUrl ?? "";
        if (DictKeyBox != null) DictKeyBox.Text = _settings.DictApiKey ?? "";

        UpdateSliderLabels();
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        foreach (var item in combo.Items)
        {
            if (item is ComboBoxItem cbi && (cbi.Tag?.ToString() ?? "") == tag)
            {
                combo.SelectedItem = cbi;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private AppSettings CollectSettingsFromUi()
    {
        _settings.AudioSource = RadioBoth.IsChecked == true
            ? "both"
            : RadioMicrophone.IsChecked == true ? "microphone" : "loopback";
        _settings.Language = (LanguageCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "auto";
        if (ModelCombo.SelectedItem is EngineOption picked)
        {
            _settings.LocalEngine = picked.EngineId;
            if (picked.IsWhisper && picked.Ready) _settings.ModelFile = picked.ModelFile;
        }
        _settings.OutputDeviceId = OutputDeviceCombo.SelectedValue as string;
        _settings.InputDeviceId = InputDeviceCombo.SelectedValue as string;
        _settings.SilenceMs = (int)SilenceSlider.Value;
        _settings.VadThreshold = ThresholdSlider.Value / 1000.0;
        _settings.MaxSegmentSeconds = int.TryParse(
            (MaxSegmentCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int max) ? max : 20;
        _settings.UseCloudApi = CloudToggle.IsChecked == true;
        _settings.CloudProvider = (CloudProviderCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "siliconflow";
        CollectCloudCredentials(_settings);
        CollectEngineSettings(_settings);
        _settings.AutoType = AutoTypeToggle.IsChecked == true;
        _settings.AutoStartWithWindows = AutoStartToggle.IsChecked == true;
        _settings.StartOnLaunch = StartOnLaunchToggle.IsChecked == true;
        _settings.MinimizeToTray = TrayToggle.IsChecked == true;
        _settings.FilterHallucination = HallucinationToggle.IsChecked == true;
        _settings.DarkTheme = DarkThemeToggle.IsChecked == true;
        _settings.HideDetails = HideDetailsToggle.IsChecked == true;
        if (InterimPreviewToggle != null) _settings.ShowInterimPreview = InterimPreviewToggle.IsChecked == true;
        // 1.3.15 热词 / 精修
        if (HotwordsBox != null) _settings.Hotwords = (HotwordsBox.Text ?? "").Trim();
        if (RefineToggle != null) _settings.RefineAfterStop = RefineToggle.IsChecked == true;

        // 1.3.10 查词
        if (DictToggle != null)
        {
            _settings.DictEnabled = DictToggle.IsChecked == true;
            _settings.DictUrl = (DictUrlBox?.Text ?? _settings.DictUrl).Trim();
            _settings.DictApiKey = (DictKeyBox?.Text ?? _settings.DictApiKey).Trim();
        }
        return _settings;
    }

    private static void SetAutoStart(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (key == null) return;
            if (enabled)
            {
                string exe = Environment.ProcessPath
                    ?? Process.GetCurrentProcess().MainModule?.FileName
                    ?? "";
                if (exe.Length > 0) key.SetValue("EchoScribe", $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue("EchoScribe", false);
            }
        }
        catch { /* 无注册表写权限时忽略 */ }
    }

    private void SetStatus(string text)
    {
        StatusText.Text = text;
        string key = text switch
        {
            "聆听中" => "SuccessBrush",
            "识别中…" or "正在启动…" or "正在加载语音模型…" => "WarningBrush",
            "错误" => "DangerBrush",
            "已停止" or "就绪" => "TextMutedBrush",
            _ => "AccentBrush"
        };
        StatusDot.Fill = (Brush)(TryFindResource(key) ?? Brushes.Gray);
        // 状态变化（正在启动 / 识别中 / 聆听中 / 已停止）都要同步空状态文案，
        // 否则按下「开始」后中间仍停留在初始引导语。
        UpdateEmptyState();
    }

    /// <summary>空状态文案的纯函数，便于 UI 审计直接断言，不依赖采集器是否真的启动。</summary>
    public static (string Glyph, string Title, string Subtitle) EmptyStateText(bool running, bool draining)
    {
        if (running && draining)
            return ("◌", "正在识别，请稍候…", "正在逐段转写，结果会陆续出现在这里");
        if (running)
            return ("◉", "正在聆听，等待语音…", "检测到说话后会逐段显示文字；纯音乐 / 伴奏不会出字");
        return ("◌", "选择音频来源，点击「开始聆听」", "播放任意视频 / 会议音频即可看到文字流出");
    }

    private void ApplyEmptyState(bool running, bool draining)
    {
        var (glyph, title, sub) = EmptyStateText(running, draining);
        EmptyGlyph.Text = glyph;
        EmptyTitle.Text = title;
        EmptySubtitle.Text = sub;
    }

    private void UpdateEmptyState()
    {
        // InitializeComponent 之前控件字段可能尚未就绪
        if (EmptyTitle == null) return;
        // 1.3.1：有「识别中」预览时不再显示空状态，避免两段文案上下叠着
        bool interimShown = PreviewScroll != null && PreviewScroll.Visibility == Visibility.Visible;
        EmptyHint.Visibility = _entries.Count == 0 && !interimShown
            ? Visibility.Visible : Visibility.Collapsed;
        ApplyEmptyState(_controller.IsRunning, _controller.PendingCount > 0);
    }

    /// <summary>UI 审计接口：不启动采集器，只验证文案切换真的落到了控件上。</summary>
    public string AuditEmptyTitle => EmptyTitle?.Text ?? "";
    public void AuditApplyEmptyState(bool running, bool draining) => ApplyEmptyState(running, draining);

    private void UpdateCounts()
    {
        EntryCountText.Text = $"· {_entries.Count} 段";
        HistoryCountText.Text = $"{_entries.Count} 段";
        UpdateEmptyState();
    }

    private void UpdateModelStatus()
    {
        if (ModelCombo.SelectedItem is not EngineOption opt) return;
        string dir = $"目录：{ModelManager.ModelsDirectory}";

        if (!opt.IsWhisper)
        {
            string sherpaDir = ModelManager.SherpaDirectory(opt.EngineId);
            ModelStatusText.Text = opt.Ready
                ? $"已就绪 · {opt.DisplayName} · 固定模型，无需选 ggml 文件 · 完全离线免费\n目录：{sherpaDir}"
                : $"未安装 · {opt.DisplayName} 约 {ModelManager.SizeText(opt.SizeBytes)}，" +
                  $"点「下载 / 检查」获取；未安装时开始聆听会自动回退\n目录：{sherpaDir}";
            return;
        }

        string path = ModelManager.Resolve(opt.ModelFile);
        string suffix = opt.ModelFile == _settings.ModelFile
            ? "· 当前使用"
            : $"· 当前仍使用 {_settings.ModelFile}";

        if (File.Exists(path))
        {
            long size = new FileInfo(path).Length;
            ModelStatusText.Text = $"已就绪 · {opt.DisplayName} · {size / 1_000_000.0:0.0} MB {suffix} · 完全离线免费\n{dir}";
        }
        else
        {
            ModelStatusText.Text = $"未安装 · {opt.ModelFile} 约 {ModelManager.SizeText(opt.SizeBytes)} {suffix}，点「下载 / 检查」获取\n{dir}";
        }
    }

    // ---------------- 采集控制 ----------------

    private async Task ToggleStartAsync()
    {
        if (_controller.IsRunning)
        {
            await StopCaptureAsync();
            return;
        }
        // 1.3.18：切换模型/设备的重启进行中：忽略，由重启流程结束后恢复按钮
        if (_restartPendingDetail != null) return;
        // 1.3.20：正在精修时再点一次（托盘 / 热键）→ 等同「停止精修」，别让用户只能干等
        if (_controller.IsRefining)
        {
            CancelRefineButton_Click(StartButton, new RoutedEventArgs());
            return;
        }
        // 上一轮还在收尾：按钮保持「处理中」并禁用，不再弹模态框（1.3.7）。
        if (_controller.IsDraining)
        {
            SetStartBusy(true, "处理中");
            DetailText.Text = "上一轮还在收尾，处理完会自动恢复";
            StartDrainWatchdog();   // 1.3.14：收尾卡死时兜底恢复
            return;
        }
        if (_busyStarting) return;

        _busyStarting = true;
        _hadError = false;
        _stopRequested = false;
        StartButton.IsEnabled = false;
        AppSettings settings = CollectSettingsFromUi();
        settings.Save();
        SetAutoStart(settings.AutoStartWithWindows);
        SetStatus("正在启动…");
        DetailText.Text = "正在初始化音频设备与语音模型…";

        try
        {
            await Task.Run(() => _controller.Start(settings));
        }
        catch (Exception ex)
        {
            _hadError = true;
            SetStatus("错误");
            DetailText.Text = $"启动失败：{ex.Message}";
        }
        finally
        {
            _busyStarting = false;
            StartButton.IsEnabled = true;
        }

        if (_controller.IsRunning)
        {
            _sessionStart = DateTime.Now;
            ClearPreviewPanel();   // 新一轮草稿从空开始（上一轮已可导出的请先导出）
            SetStartBusy(false);
            StartButtonText.Text = "停止聆听";
            StartButtonIcon.Text = "■";
            _uiTimer.Start();
            _waveTimer.Start();
            SetStatus("聆听中");
            DetailText.Text = $"正在捕获{(settings.AudioSource == "microphone" ? "麦克风" : settings.AudioSource == "both" ? "系统声音 + 麦克风" : "系统声音")}";
        }
        else if (!_hadError)
        {
            SetStatus("就绪");
            DetailText.Text = "未能启动，请检查设备与模型设置。";
        }
    }

    /// <summary>
    /// 「开始聆听」按钮的忙碌态：转圈 + 禁用（1.3.7）。
    /// 收尾期间用户不该再点开始，但也不该被弹窗拦住 —— 按钮自己说明状态就够了。
    /// </summary>
    // ---------------- 1.3.14 收尾看门狗 ----------------
    // 现象：点停止后按钮一直「处理中」、转圈、CPU 为 0 —— 收尾任务卡住了。
    // 收尾链是 worker → 释放资源（要抢引擎闸门），任何一步卡住都不会再有 Drained 事件，
    // UI 就永远停在处理中。这里每 2 秒核对一次状态，超过 25 秒强制恢复可操作。
    private DispatcherTimer? _drainWatchdog;
    private DateTime _drainWatchStart;

    private void StartDrainWatchdog()
    {
        _drainWatchStart = DateTime.Now;
        if (_drainWatchdog == null)
        {
            _drainWatchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _drainWatchdog.Tick += DrainWatchdog_Tick;
        }
        _drainWatchdog.Start();
    }

    private void DrainWatchdog_Tick(object? sender, EventArgs e)
    {
        if (_restartPendingDetail != null) return;   // 1.3.18：重启过程中由重启流程自己超时兜底
        if (!_controller.IsDraining)
        {
            _drainWatchdog?.Stop();
            return;   // 正常收尾完成，Drained 事件已经恢复过 UI
        }
        double waited = (DateTime.Now - _drainWatchStart).TotalSeconds;

        // 停止后精修：耗时随音频长度增长，属正常等待，不能按 25 秒强杀。
        // 1.3.20：显示真实进度（第 i/N 句）；精修期间用户可以直接停掉它。
        if (_controller.IsRefining)
        {
            CancelRefineButton.Visibility = Visibility.Visible;
            string p = _controller.RefineProgress ?? "";
            DetailText.Text = (p.Length > 0
                ? $"正在精修（整段重解码）… 已完成 {p} 句 · 已等待 {waited:0} 秒"
                : $"正在精修（整段重解码）… 已等待 {waited:0} 秒")
                + "（可点「停止精修」中断）";
            return;
        }

        if (waited < 25)
        {
            DetailText.Text = $"正在收尾… 已等待 {waited:0} 秒（处理完会自动恢复）";
            return;
        }

        _controller.ForceResetDrain();
        RestoreStoppedUi("收尾超时，已强制恢复。诊断日志：%APPDATA%\\EchoScribe\\diag.log");
    }

    /// <summary>
    /// 1.3.14：把界面统一恢复到「已停止、可再次开始」。
    /// 收尾完成 / 看门狗超时 / 重启失败 三条路径共用，避免某条路径漏恢复按钮
    /// （旧 bug 就是重启路径没恢复，按钮一直「处理中」，而进程里其实已经没有任何任务）。
    /// </summary>
    private void RestoreStoppedUi(string? detail = null)
    {
        if (CancelRefineButton != null) CancelRefineButton.Visibility = Visibility.Collapsed;
        _uiTimer?.Stop();   // 1.3.18：旧实现漏停计时器，恢复「已停止」后时长还在走
        // 1.3.19：停止 / 收尾完成后波形条停在横线即可。_waveTimer 每 55 ms 改 40 个元素会持续唤醒
        // WPF 渲染线程（「结束了还在占 CPU」的常见来源），静止时没必要空转 —— 下次开始再启动。
        _waveTimer?.Stop();
        _stopRequested = false;
        _drainWatchdog?.Stop();
        SetStartBusy(false);
        StartButtonText.Text = "开始聆听";
        StartButtonIcon.Text = "▶";
        SetStatus("已停止");
        if (!string.IsNullOrEmpty(detail)) DetailText.Text = detail;
    }

    /// <summary>1.3.17：审计用 —— 草稿是否还在用独立的轻量预览引擎（应为 false）。</summary>
    public bool AuditPreviewUsesSeparateEngine() => _controller.HasSeparatePreviewEngine;

    // ---- 1.3.18 重启流程审计钩子（只在 --ui-audit 里用）----
    public void AuditSimulateRestartPending(bool pending)
    {
        _restartPendingDetail = pending ? "审计：重启中" : null;
        _restartRunning = pending;   // 审计里模拟真实流程：标记与忙碌态同时置位/复位
    }
    public void AuditForceStatus(string status)
    {
        // 走与控制器回调相同的入口：重启中必须被忽略，否则界面会被旧状态盖掉
        if (_restartPendingDetail != null || _restartRunning) return;
        SetStatus(status);
    }
    public string AuditStatusText => StatusText?.Text ?? "";
    public string AuditStartButtonText => StartButtonText?.Text ?? "";
    public void AuditSimulateRestartRunning()
    {
        // 模拟 RestartForSettingChangeAsync 成功收尾的那一组状态变化
        _restartPendingDetail = null;
        _restartRunning = false;
        _uiTimer.Start();
        SetStartBusy(false);
        StartButtonText.Text = "停止聆听";
        StartButtonIcon.Text = "■";
        SetStatus("聆听中");
    }

    /// <summary>UI 审计：模拟「收尾完成」后恢复界面，返回按钮文案与可点击状态。</summary>
    public string AuditRestoreStoppedUi()
    {
        RestoreStoppedUi();
        return $"{StartButtonText.Text}|{StartButton.IsEnabled}";
    }

    /// <summary>1.3.20：精修进行中显示的「停止精修」按钮。</summary>
    private void CancelRefineButton_Click(object sender, RoutedEventArgs e)
    {
        _controller.CancelRefine();
        CancelRefineButton.IsEnabled = false;
        DetailText.Text = "已请求停止精修：当前这一句解完就停，已解出的实时稿保留";
    }

    private void SetStartBusy(bool busy, string? text = null)
    {        StartButton.IsEnabled = !busy;
        StartButtonIcon.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        StartBusyIcon.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (text != null) StartButtonText.Text = text;

        if (busy)
        {
            var spin = new System.Windows.Media.Animation.DoubleAnimation(0, 360,
                TimeSpan.FromMilliseconds(900))
            {
                RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever
            };
            StartBusyRotate.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, spin);
        }
        else
        {
            StartBusyRotate.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, null);
        }
    }

    private Task StopCaptureAsync()
    {
        _stopRequested = true;
        return Task.Run(() => _controller.Stop()).ContinueWith(_ =>
        {
            Dispatcher.Invoke(() =>
            {
                _uiTimer.Stop();
                _waveTimer.Stop();   // 1.3.19：停止瞬间就停波形刷新（收尾 / 精修期间不需要 18 fps 动画）
                if (_controller.PendingCount > 0 || _controller.IsDraining)
                {
                    // 不丢排队中的片段，也不再弹窗：按钮直接显示「处理中」+ 转圈，
                    // 处理完由 Drained 事件恢复（1.3.7）。
                    SetStartBusy(true, "处理中");
                    SetStatus("正在收尾…");
                    DetailText.Text = $"正在识别剩余 {_controller.PendingCount} 段，处理完会自动恢复…";
                    StartDrainWatchdog();   // 1.3.14：收尾卡死时兜底恢复
                }
                else
                {
                    SetStartBusy(false);
                    StartButtonText.Text = "开始聆听";
                    StartButtonIcon.Text = "▶";
                    _stopRequested = false;
                    SetStatus("已停止");
                    DetailText.Text = "已停止 · 记录已保留，可导出 TXT / SRT";
                }
            });
        });
    }

    private void UiTimer_Tick(object? sender, EventArgs e)
    {
        if (_controller.IsRunning)
            TimerText.Text = (DateTime.Now - _sessionStart).ToString(@"hh\:mm\:ss");
    }

    private void WaveTimer_Tick(object? sender, EventArgs e)
    {
        double target = _controller.IsRunning ? Math.Min(1.0, _level * 7.0) : 0.0;
        for (int i = 0; i < _waveHeights.Length - 1; i++)
            _waveHeights[i] = _waveHeights[i + 1];
        _waveHeights[^1] = target;

        double decay = _controller.IsRunning ? 1.0 : 0.82;
        for (int i = 0; i < _waveBars.Count; i++)
        {
            double h = 3 + _waveHeights[i] * 28 * decay;
            var bar = _waveBars[i];
            bar.Height = h;
            Canvas.SetTop(bar, (34 - h) / 2);
            bar.Opacity = 0.35 + _waveHeights[i] * 0.65;
            _waveHeights[i] *= 0.94;
        }
    }

    // ---------------- 事件处理：导航 / 标题栏 ----------------

    private void Navigate(string page)
    {
        LivePage.Visibility = page == "live" ? Visibility.Visible : Visibility.Collapsed;
        HistoryPage.Visibility = page == "history" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == "settings" ? Visibility.Visible : Visibility.Collapsed;
        SpeakersPage.Visibility = page == "speakers" ? Visibility.Visible : Visibility.Collapsed;
        SpeakerDetailPage.Visibility = page == "speakerDetail" ? Visibility.Visible : Visibility.Collapsed;
        NavLive.Tag = page == "live" ? "Active" : null;
        NavHistory.Tag = page == "history" ? "Active" : null;
        NavSettings.Tag = page == "settings" ? "Active" : null;
        NavSpeakers.Tag = page is "speakers" or "speakerDetail" ? "Active" : null;
        if (page == "speakers") RefreshSpeakers();
    }

    // 供 --ui-audit 离屏可见性检查使用
    public void AuditNavigate(string page) => Navigate(page);
    public void AuditAllowExit() => _reallyExit = true;

    private void NavLive_Click(object sender, RoutedEventArgs e) => Navigate("live");
    private void NavHistory_Click(object sender, RoutedEventArgs e) => Navigate("history");
    private void NavSettings_Click(object sender, RoutedEventArgs e) => Navigate("settings");

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
            return;
        }
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_settings.MinimizeToTray)
        {
            Hide();
            _tray?.ShowBalloonTip(2200, "回声听写", "已最小化到托盘，双击图标可恢复。", WinForms.ToolTipIcon.Info);
        }
        else
        {
            ReallyExit();
        }
    }

    private void ShowMainWindow()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
    }

    private void ReallyExit()
    {
        _reallyExit = true;
        Close();
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        // 保留任务栏入口；仅点关闭按钮时才隐藏到托盘
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_reallyExit && _settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _waveTimer.Stop();
        _uiTimer.Stop();
        _controller.Stop();
        _hotkeys.Dispose();
        _controller.Dispose();
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _tray = null;
        }
    }

    // ---------------- 事件处理：控件 ----------------

    private void StartButton_Click(object sender, RoutedEventArgs e) => _ = ToggleStartAsync();

    private void SourceRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        ApplySourceEnabledState();
        // 1.3.11：音频来源变化必须重建采集链路（回环 / 麦克风 / 混合是三种完全不同的抓取方式）
        if (sender is System.Windows.Controls.RadioButton rb && rb.IsChecked == true)
        {
            string src = rb.Tag as string ?? "loopback";
            if (!string.Equals(_settings.AudioSource, src, StringComparison.Ordinal))
            {
                _settings.AudioSource = src;
                _settings.Save();
                _ = RestartForSettingChangeAsync("音频来源");
            }
        }
    }

    private void ApplySourceEnabledState()
    {
        if (OutputDeviceCombo == null || InputDeviceCombo == null) return;
        string source = RadioBoth.IsChecked == true
            ? "both"
            : RadioMicrophone.IsChecked == true ? "microphone" : "loopback";
        OutputDeviceCombo.IsEnabled = source != "microphone";
        InputDeviceCombo.IsEnabled = source != "loopback";
    }

    private void RefreshDevicesButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshDevices();
        DetailText.Text = "设备列表已刷新";
    }

    private async void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        string lang = (LanguageCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "auto";
        bool changed = !string.Equals(_settings.Language, lang, StringComparison.Ordinal);
        _settings.Language = lang;
        _settings.Save();

        // 1.3.4：运行中切换语言必须立刻生效 —— 重载解码器（大型 Whisper 约 1~3 秒），
        // 期间音频继续采集，重载完的下一句就按新语言识别。
        if (!changed || !_controller.IsRunning) return;
        DetailText.Text = "识别语言切换中，正在重载解码器…";
        try { await _controller.ApplyLanguageAsync(lang); }
        catch (Exception) { /* 失败原因已由控制器写到详情栏 */ }
    }

    private void ModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ModelCombo.SelectedItem is EngineOption opt) OnEnginePicked(opt, fromHome: true);
    }

    private void SettingsModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SettingsModelCombo.SelectedItem is EngineOption opt) OnEnginePicked(opt, fromHome: false);
    }

    private void SilenceSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateSliderLabels();

    private void ThresholdSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateSliderLabels();

    private void UpdateSliderLabels()
    {
        // XAML 解析阶段 Slider 的 Minimum/Value 就会触发 ValueChanged，
        // 此时后续控件可能尚未创建，必须逐个判空。
        if (SilenceValueText != null && SilenceSlider != null)
            SilenceValueText.Text = $"{(int)SilenceSlider.Value} ms";
        if (ThresholdValueText != null && ThresholdSlider != null)
            ThresholdValueText.Text = $"{ThresholdSlider.Value / 1000.0:0.000}";
    }

    private void AutoTypeToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _settings.AutoType = AutoTypeToggle.IsChecked == true;
        _settings.Save();
        DetailText.Text = _settings.AutoType
            ? "已开启：识别结果会同时输入到开始聆听时的光标位置"
            : "已关闭光标注入";
    }

    private void CloudToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        DetailText.Text = CloudToggle.IsChecked == true
            ? "云端识别已开启，请按所选服务商填写对应凭据并保存设置"
            : "已切回本地离线识别（免费、无需联网）";
    }

    private void DarkThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        bool dark = DarkThemeToggle.IsChecked == true;
        App.ApplyTheme(dark);
        ThemeIcon.Text = dark ? "☾" : "☀";
        RefreshWaveColors();
    }

    private void ThemeButton_Click(object sender, RoutedEventArgs e)
    {
        DarkThemeToggle.IsChecked = DarkThemeToggle.IsChecked != true;
        DarkThemeToggle_Click(sender, e);
    }

    private void SaveSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var settings = CollectSettingsFromUi();
        settings.Save();
        SetAutoStart(settings.AutoStartWithWindows);
        App.ApplyTheme(settings.DarkTheme);
        ThemeIcon.Text = settings.DarkTheme ? "☾" : "☀";
        RefreshWaveColors();
        UpdateModelStatus();
        DetailText.Text = "设置已保存" + (settings.UseCloudApi ? " · 云端识别" : " · 本地离线识别");
        _tray?.ShowBalloonTip(1800, "回声听写", "设置已保存", WinForms.ToolTipIcon.Info);
    }

    private async void DownloadModelButton_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsModelCombo.SelectedItem is not EngineOption opt) return;
        if (opt.Ready)
        {
            ModelStatusText.Text = $"模型已存在，无需下载：{opt.DisplayName}";
            _settings.LocalEngine = opt.EngineId;
            if (opt.IsWhisper) _settings.ModelFile = opt.ModelFile;
            _settings.Save();
            SelectEngine(opt.EngineId, opt.ModelFile);
            return;
        }

        DownloadModelButton.IsEnabled = false;
        ModelProgress.Value = 0;
        ModelStatusText.Text = $"正在下载 {opt.DisplayName}（{ModelManager.SizeText(opt.SizeBytes)}），请保持网络畅通…";
        var progress = new Progress<double>(v => ModelProgress.Value = v);

        try
        {
            if (opt.IsWhisper)
            {
                var item = ModelManager.Available.First(m => m.FileName == opt.ModelFile);
                await ModelManager.DownloadAsync(item, progress, CancellationToken.None);
            }
            else
            {
                await ModelManager.DownloadSherpaAsync(opt.EngineId, progress, CancellationToken.None);
            }
            _engineOptions = ModelManager.EngineOptions();
            ModelCombo.ItemsSource = _engineOptions;
            SettingsModelCombo.ItemsSource = _engineOptions;
            SelectEngine(opt.EngineId, opt.ModelFile);
            ModelStatusText.Text = $"下载完成：{opt.DisplayName}";
            _settings.LocalEngine = opt.EngineId;
            if (opt.IsWhisper) _settings.ModelFile = opt.ModelFile;
            _settings.Save();
            UpdateModelStatus();
        }
        catch (Exception ex)
        {
            ModelStatusText.Text = $"下载失败：{ex.Message}";
            WpfMessageBox.Show(this, $"模型下载失败：{ex.Message}\n\n可手动下载后放入：\n{ModelManager.ModelsDirectory}",
                "回声听写", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            DownloadModelButton.IsEnabled = true;
        }
    }

    // ---------------- 导出 / 复制 ----------------

    private void ExportButton_Click(object sender, RoutedEventArgs e) => Export("txt");
    private void ExportTxtButton_Click(object sender, RoutedEventArgs e) => Export("txt");
    private void ExportSrtButton_Click(object sender, RoutedEventArgs e) => Export("srt");

    private void Export(string kind)
    {
        if (_entries.Count == 0)
        {
            WpfMessageBox.Show(this, "还没有转写记录。", "回声听写",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "导出转写结果",
            Filter = kind == "srt" ? "SRT 字幕文件 (*.srt)|*.srt" : "文本文件 (*.txt)|*.txt",
            FileName = $"EchoScribe_{DateTime.Now:yyyyMMdd_HHmmss}.{kind}"
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            string content = kind == "srt" ? SrtExporter.Build(_entries) : SrtExporter.PlainText(_entries);
            File.WriteAllText(dialog.FileName, content, new UTF8Encoding(true));
            DetailText.Text = $"已导出：{dialog.FileName}";
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show(this, $"导出失败：{ex.Message}", "回声听写",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e) => CopyAll();
    private void CopyAllButton_Click(object sender, RoutedEventArgs e) => CopyAll();

    private void CopyAll()
    {
        if (_entries.Count == 0) return;
        try
        {
            System.Windows.Clipboard.SetText(SrtExporter.PlainText(_entries));
            DetailText.Text = $"已复制 {_entries.Count} 段文字到剪贴板";
        }
        catch (Exception ex)
        {
            DetailText.Text = $"复制失败：{ex.Message}";
        }
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        if (_entries.Count == 0) return;
        var result = WpfMessageBox.Show(this, $"确定清空全部 {_entries.Count} 段记录？此操作不可撤销。",
            "回声听写", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes) return;
        _entries.Clear();
        UpdateCounts();
        DetailText.Text = "记录已清空";
    }
}
