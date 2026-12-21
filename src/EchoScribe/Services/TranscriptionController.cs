using System.Diagnostics;
using System.IO;
using EchoScribe.Models;
using EchoScribe.Utils;

namespace EchoScribe.Services;

/// <summary>
/// 总编排：音频采集 → 连续缓冲 → 语义提交（标点 / 长停顿 / 换人）→ ASR → 结果分发。
///
/// 1.3.3 起判句不再依赖「能量低谷硬切」：
///   - VAD 只负责「现在有没有人说话」和累计尾部静音，不再自己段；
///   - 未提交音频连续堆积，每秒解码若干次，用**解码出来的标点**决定在哪里断句；
///   - 标点迟迟不来时用长停顿（默认 1.2 s）兜底，再不行由 25 s 硬上限截断。
///
/// 这样每一句都是「模型认为说完了一句」才落盘，不会像旧实现那样在两个字中间切开
/// （实测把「民主党共和党建制派」切成了「…相信我民主党共和。」+「共和党建制派…」）。
/// 另一个附带收益：最终文本用的就是实时预览那次解码的同样上下文，
/// 不会再出现「预览很准、最终只蹦一两句」的落差。
/// </summary>
public sealed class TranscriptionController : IDisposable
{
    private readonly AudioCaptureService _audio = new();
    private readonly VadSegmenter _vad = new();
    private ILocalAsrEngine? _local;
    private VocalSeparator? _separator;
    private readonly SpeakerService _speakers = SpeakerService.Instance;
    private SpeakerDiarizer? _diarizer;
    /// <summary>换人探测（1.3.6）：定稿前就知道「这段音频里换人了没有」，用于换人断句。</summary>
    private SpeakerBoundaryScanner? _boundaryScanner;
    private double _speakerBreakThreshold = 0.32;

    private CancellationTokenSource? _cts;
    private Task? _worker;

    // 1.3.17：不再另开轻量预览引擎 —— 转写草稿与实时字幕共用主引擎（同一模型、同一份人声）。
    // Whisper 解一次要几百毫秒到几秒，所以预览在「主循环空闲」时用同一引擎再解一次整窗；
    // 快引擎（SenseVoice）主循环本身就高频重解，直接出预览。
    private Task? _previewTask;
    private readonly SemaphoreSlim _engineGate = new(1, 1);
    /// <summary>慢引擎（Whisper）是否正在由主线程做「共用引擎预览」。</summary>
    private bool _previewing;
    /// <summary>上次出预览时的缓冲秒数（节流用，避免每 100 ms 重解整窗）。</summary>
    private double _lastPreviewPendingSec = -1;
    private string _lastInterimText = "";
    // 1.3.21：稳定前缀（连续两轮解码一致的部分）——已显示的正确答案不再被后续轮次的“修正”改掉/删掉。
    private string _stablePrefix = "";
    private string _prevDecodeNorm = "";
    /// <summary>连续「解码出空文本」的次数，用于提示识别语言可能选错。</summary>
    private int _emptyDecodes;
    /// <summary>本次解码的段级时间戳（引擎不支持时为 null，回退到字符占比切分）。</summary>
    private IReadOnlyList<AsrPiece>? _lastPieces;
    /// <summary>1.3.18：逐字/逐片时间戳（SenseVoice），按标点 + 段尾时间切提交点，不在词中间切。</summary>
    private IReadOnlyList<(string Text, float StartSec, float EndSec)>? _lastTimings;
    /// <summary>本窗口内「最完整的那次解码」：模型输出塌缩时用它顶住，避免已显示的文字被短结果覆盖。</summary>
    private string _pendingKeep = "";
    // ---- 1.3.15：会话录音 + 停止后精修 ----
    private SessionWav? _sessionWav;
    /// <summary>true = 正在做「停止后精修」（整段重解码）。UI 看门狗据此放宽等待。</summary>
    public bool IsRefining { get; private set; }
    /// <summary>1.3.20：精修进度（已完成句数/总句数），例如 "7/23"。没有在精修时为 null。</summary>
    public string? RefineProgress { get; private set; }
    public event Action<string>? RefineProgressChanged;
    private volatile bool _refineCancel;
    /// <summary>1.3.20：请求中断正在进行的精修（下一句开始前停下，保留已经解出的实时稿）。</summary>
    public void CancelRefine()
    {
        if (!IsRefining) return;
        _refineCancel = true;
        Diag("refine:cancel-requested");
    }
    private double _pendingKeepSec;
    // 相邻两次提交的音频窗口会刻意重叠几百毫秒，避免切在词中间；
    // 重叠部分会被重复识别，所以记住上次输出的尾巴，用「最长重叠」把它削掉。
    private string _emitTail = "";
    private Task? _drainTask;

    // ---- 1.3.18：运行中切换模型/设备（重启链路）与收尾生命周期的约束 ----
    // 旧实现 RestartAsync 直接 Stop()，收尾任务用共享的 _local/_separator 做「精修 + 释放资源」，
    // 拿到 10 s 闸门超时就永久放弃释放 —— 旧的 _local 留在字段里，新的 Start() 又在没有任何
    // 闸门保护的情况下 `_local?.Dispose()` → 正在解码的旧 worker 抛 ObjectDisposedException →
    // finally 里 PendingCount 清零并广播 Drained（UI 误以为已停止）→ 随后新 Start 把 _running
    // 置 true，但没人再把 UI 切回「聆听中」→ 按钮永远卡在「处理中」。另外重启发生在非 UI 线程，
    // 失败路径的 DetailChanged(Dispatcher.Invoke) 与 UI 线程上的 RestartForSettingChangeAsync 互等。
    // 约束：① 每次 Stop/Start/重启都推进 _generation，旧代次不再碰新会话的资源和草稿；
    //       ② 引擎实例的「加载 / 解码 / 切换 / 释放」全部在同一个 _sessionLock 下；
    //       ③ 重启等待与 `--commit-test` 一致，按「收尾任务是否还在跑」判断，而不是看某段音频。
    private int _generation;
    private readonly SemaphoreSlim _sessionLock = new(1, 1);
    /// <summary>中断中的旧收尾任务（重启/强制恢复时保留引用，避免 GC 回收掉还在跑的任务）。</summary>
    private readonly List<Task> _orphanDrains = new();
    private int _restarting;
    private AppSettings _settings = new();
    private IntPtr _targetWindow;
    private int _index;
    private int _pending;
    private int _skippedMusic;
    private int _consecutiveSkipped;
    // 1.3.4：正式解码节流 —— 上一次解码没提交时，必须等缓冲继续增长才允许再解码。
    private DateTime _lastDecodeAt = DateTime.MinValue;
    private double _lastDecodePendingSec = -1;
    private volatile bool _running;
    private bool _disposed;

    public event Action<TranscriptEntry>? EntryAdded;
    public event Action<string>? StatusChanged;
    public event Action<string>? DetailChanged;
    public event Action<string>? Error;
    public event Action<double>? LevelChanged;
    public event Action<int>? PendingChanged;
    public event Action? Drained;
    /// <summary>1.3.15：停止后精修结束（无论成功与否）。UI 用它恢复按钮文案。</summary>
    public event Action? RefineFinished;
    /// <summary>
    /// 「实时预览」面板：null 表示清空（仅在开始/停止时）。
    /// 1.3.5 起定稿不再清空面板 —— 预览往往比定稿更准，清掉等于把最有价值的信息扔了。
    /// </summary>
    public event Action<InterimPreview?>? InterimChanged;

    /// <summary>
    /// 未定稿的流式文本。只用于显示，不写入记录、不参与导出。
    /// <paramref name="CommittedTail"/> 是刚定稿的上文，让预览面板看起来是连续的一段话，
    /// 而不是每次定稿后就剩几个字。
    /// </summary>
    public sealed record InterimPreview(
        string Text, string SpeakerName, string ColorHex, double Seconds,
        string CommittedTail = "");

    public bool IsRunning => _running;

    /// <summary>
    /// 1.3.17：草稿（实时预览）用的是哪个引擎 —— 现在与实时字幕**完全同一个**（主引擎）。
    /// 返回 "whisper" / "sensevoice" / "cloud" 等，UI 与审计据此确认没有「另一套轻量模型」。
    /// </summary>
    public string PreviewEngineId =>
        _settings.UseCloudApi ? "cloud"
        : _local?.EngineId ?? "none";

    /// <summary>1.3.17：预览与字幕是否同一模型（恒为 true，除非主引擎未加载）。</summary>
    public bool PreviewSharesMainEngine => _local != null && !_settings.UseCloudApi;

    /// <summary>1.3.17：是否还存在「独立的轻量预览引擎实例」——已删除，恒为 false。</summary>
    public bool HasSeparatePreviewEngine => _hasSeparatePreviewEngine;
    private const bool _hasSeparatePreviewEngine = false;
    public int PendingCount => Volatile.Read(ref _pending);

    /// <summary>
    /// 上一轮还在收尾（还有剩余片段在解码 / 最后一段没落盘）。
    /// 1.3.7：UI 用它把「开始聆听」按钮换成「处理中」并禁用 ——
    /// 以前这里会弹一个模态框说「请等待剩余片段处理完再开始」，纯属添堵。
    /// </summary>
    public bool IsDraining => _drainTask is { IsCompleted: false };

    private static readonly string[] HallucinationMarkers =
    {
        "谢谢观看", "感谢观看", "感谢您的观看", "字幕由", "字幕志愿者", "字幕制作",
        "请不吝点赞", "请订阅", "点赞订阅", "明镜与点点栏目", "请使用汉字",
        "Thank you for watching", "Thanks for watching", "Please subscribe",
        "Transcription by", "Subtitles by"
    };

    public int Generation => Volatile.Read(ref _generation);

    // ---- 仅供 --restart-test 的注入点（正常运行恒为 null，行为与生产路径完全一致）----
    private Func<ILocalAsrEngine>? _fakeEngine;
    private Action<VadSegmenter, int>? _fakeAudio;
    private volatile bool _fakeFeedStop;
    private int _fakeFeedSleepMs = 20;
    internal void UseFakeEngineForTest(Func<ILocalAsrEngine> factory) => _fakeEngine = factory;
    internal void UseFakeAudioForTest(Action<VadSegmenter, int> feed, int sleepMs = 20)
    {
        _fakeAudio = feed;
        _fakeFeedSleepMs = sleepMs;
    }

    /// <summary>1.3.18：是否正在执行「运行中切换模型/设备」的重启。</summary>
    public bool IsRestarting => Volatile.Read(ref _restarting) == 1;

    public void Start(AppSettings settings, bool preserveDraft = false)
    {
        if (_disposed || _running) return;
        if (IsRefining)
        {
            DetailChanged?.Invoke("正在精修（整段重解码），完成后再开始新的一轮");
            return;
        }
        // 收尾没完就不要硬开：UI 侧已经把按钮切到「处理中」，这里静默返回即可，
        // 不再弹模态框打断用户（1.3.7）。
        if (_drainTask is { IsCompleted: false }) return;

        Volatile.Write(ref _generation, Volatile.Read(ref _generation) + 1);
        _settings = settings;
        _index = 0;
        _emitTail = "";
        _pendingKeep = "";
        if (!preserveDraft)
        {
            _committedFull.Clear();
            _lastInterimText = "";
        }
        _lastDecodeAt = DateTime.MinValue;
        _lastDecodePendingSec = -1;
        _lastPreviewPendingSec = -1;
        _previewing = false;
        _stablePrefix = "";
        _prevDecodeNorm = "";
        Volatile.Write(ref _pending, 0);
        _targetWindow = Win32.GetForegroundWindow();

        // 1.3.15：开了「停止后精修」就把整场音频落盘（16k 单声道，临时目录）
        try
        {
            _sessionWav?.Dispose();
            _sessionWav = settings.RefineAfterStop && !settings.UseCloudApi ? SessionWav.Create() : null;
        }
        catch { _sessionWav = null; }

        if (_fakeEngine != null)
        {
            // 仅供 --restart-test：不起真实模型，用测试替身覆盖「重启时旧引擎仍在解码」的场景
            lock (_sessionLock)
            {
                _local = _fakeEngine();
                _separator = null;
                _chunkedSeparator = null;
            }
        }
        else if (!settings.UseCloudApi)
        {
            StatusChanged?.Invoke("正在加载本地语音模型…");
            // 1.3.18：加载 / 释放引擎实例统一在 _sessionLock 下（与 DecodeAsync / 切换 / 收尾释放互斥）
            _sessionLock.Wait();
            try
            {
                try
                {
                    _local?.Dispose();
                    _local = null;
                    _local = LocalAsrFactory.Create(settings, out string notice);
                    DetailChanged?.Invoke(notice);
                }
                catch (Exception ex)
                {
                    Error?.Invoke($"本地模型加载失败：{ex.Message}\n" +
                                  "若提示缺少 DLL，请安装 VC++ 2022 x64 运行库；也可在设置里切回 Whisper 内置模型。");
                    return;
                }

                _separator?.Dispose();
                _separator = null;
                _chunkedSeparator = null;
                if (settings.MusicVocalSeparation)
                {
                    try
                    {
                        if (!ModelManager.SeparatorReady)
                            DetailChanged?.Invoke("歌曲模式：人声分离模型未安装，本轮按原音频识别");
                        else
                        {
                            var sep = new VocalSeparator();
                            sep.Load(settings.SeparationModel);
                            _separator = sep;
                            DetailChanged?.Invoke($"歌曲模式已开启 · {sep.BackendName} 人声分离前置");
                        }
                    }
                    catch (Exception ex)
                    {
                        DetailChanged?.Invoke($"人声分离不可用，本轮按原音频识别：{ex.Message}");
                    }
                }
            }
            finally { _sessionLock.Release(); }
        }

        // 声纹引擎：模型缺失或原生库加载失败时自动降级，绝不让主转写流程起不来。
        // 歌曲模式默认不做说话人分离 —— 唱歌时音高/音色逐句变化，会把同一个人判成十几个。
        bool musicSuppressesDiarization = settings.MusicVocalSeparation &&
                                          !settings.SpeakerDiarizationInMusic;
        _diarizer = null;
        _boundaryScanner = null;
        if (settings.SpeakerDiarization && !musicSuppressesDiarization)
        {
            try
            {
                var embedder = _speakers.Embedder;
                _speakers.MatchThreshold = embedder.IsNeural
                    ? Math.Clamp(settings.SpeakerMatchThreshold, 0.2, 0.95)
                    : Math.Clamp(settings.SpeakerMatchThreshold + 0.35, 0.5, 0.99);
                // 两个阈值目标不同，不能共用一个：
                //   断句要敏感（宁可多断，有 id 一致性闸门兜底）→ 用户设定的值；
                //   切人要保守（切错会把两个人的样本混进一个档案，人物越切越多，
                //   「一首歌 15 个发言人」就是这么来的）→ 比断句阈值再高 0.10。
                _speakerBreakThreshold = Math.Clamp(settings.SpeakerChangeThreshold, 0.05, 1.2);
                _speakers.ChangeThreshold = Math.Clamp(_speakerBreakThreshold + 0.10, 0.15, 1.2);
                _diarizer = new SpeakerDiarizer(_speakers);
                _boundaryScanner = new SpeakerBoundaryScanner(_speakers);
                DetailChanged?.Invoke($"{_speakers.BackendNotice} · 已开启说话人分离" +
                    (settings.BreakOnSpeakerChange
                        ? $"（换人即断句，阈值 {_speakerBreakThreshold:0.00}）"
                        : ""));
            }
            catch (Exception ex)
            {
                DetailChanged?.Invoke($"声纹引擎不可用，本轮按单人转写：{ex.Message}");
            }
        }
        else if (settings.SpeakerDiarization && musicSuppressesDiarization)
        {
            DetailChanged?.Invoke("歌曲模式：本首不做说话人分离（唱歌声纹不可靠），可在设置里强制开启");
        }

        // 连续模式：VAD 不再自己切段，只负责「有没有人说话 + 尾部静音多长」。
        _vad.ContinuousMode = true;
        _vad.Configure(settings.VadThreshold, settings.SilenceMs,
                       settings.MaxSegmentSeconds, SkipMusicSegments);
        _skippedMusic = 0;
        _consecutiveSkipped = 0;

        int sessionGen = Volatile.Read(ref _generation);
        _cts = new CancellationTokenSource();

        _audio.BlockReady += OnAudioBlock;
        _audio.LevelChanged += OnLevel;
        _audio.Error += OnError;

        AudioSourceKind kind = settings.AudioSource switch
        {
            "microphone" => AudioSourceKind.Microphone,
            "both" => AudioSourceKind.Both,
            _ => AudioSourceKind.Loopback
        };

        try
        {
            if (_fakeAudio == null) _audio.Start(kind, settings.OutputDeviceId, settings.InputDeviceId);
        }
        catch (Exception ex)
        {
            DetachEvents();
            _cts.Dispose();
            _cts = null;
            Error?.Invoke($"无法启动音频采集：{ex.Message}");
            return;
        }

        _running = true;
        var cts = _cts;
        _worker = Task.Run(() => StreamLoopAsync(cts!.Token, sessionGen));
        if (_fakeAudio != null)
        {
            // 后台线程持续喂 20 ms 音频块（模拟 WASAPI 回调线程），直到停止
            _fakeFeedStop = false;
            var feederCts = cts!;
            _ = Task.Run(() =>
            {
                try
                {
                    while (!feederCts.IsCancellationRequested && !_fakeFeedStop)
                    {
                        _fakeAudio(_vad, sessionGen);
                        Thread.Sleep(_fakeFeedSleepMs);
                    }
                }
                catch (Exception ex) { Diag("restart-test:feeder " + ex.Message); }
            });
        }
        StartPreview(settings);
        StatusChanged?.Invoke("聆听中");
        if (preserveDraft) RepublishDraft();   // 重启链路后把草稿重新推给面板，别让用户以为内容丢了
        DetailChanged?.Invoke($"采样 16 kHz · " +
                              (settings.SemanticSegmentation
                                  ? $"语义断句（标点优先，{settings.LongPauseMs} ms 长停顿兜底）"
                                  : $"停顿断句（{settings.SilenceMs} ms）") +
                              $" · 单段上限 {settings.MaxPendingSeconds} s" +
                              (settings.SpeakerDiarization && !musicSuppressesDiarization ? " · 按说话人分段" : "") +
                              (settings.MusicVocalSeparation ? " · 歌曲模式（人声分离）" : "") +
                              $" · {(settings.UseCloudApi
                                  ? CloudAsrEngine.ProviderName(settings.CloudProvider)
                                  : _local?.DisplayName ?? "本地离线")}");
    }

    /// <summary>
    /// 重启整条识别链路（音频采集 + 解码器 + 人声分离 + 预览引擎），**保留转写草稿**。
    ///
    /// 用途（1.3.11）：运行中改「识别模型 / 推理设备 / 音频来源 / 输入输出设备」这类
    /// 必须重建后端的设置。以前这些改完要用户手动「停止 → 开始」，而「开始」会清空草稿 →
    /// 用户丢了已经转好的内容，于是干脆不重启，继续用旧后端（"改了等于没改"）。
    /// 识别语言仍走 <see cref="ApplyLanguageAsync"/>（解码器原生切语言，无需重建）。
    /// </summary>
    public async Task<bool> RestartAsync(AppSettings settings, int waitDrainMs = 8000)
    {
        if (_disposed) return false;
        // 1.3.18：正在重启的窗口里 _running 短暂为 false（StopInternal 已停、Start 尚未置回）。
        // 以前这里直接 `Start(settings)` 或返回 false → 期间第二次改设置被静默吞掉。
        // 有重启在跑时，下面的循环把它记成「本轮结束后要按这份最新配置再跑一次」并等结果。
        if (!_running && Volatile.Read(ref _restarting) == 0) { Start(settings); return _running; }

        // 并发模型（1.3.18：单一主持者，其余排队）：
        //   · 第一个进来的请求设置 _restarting=1 并成为主持者，负责一轮轮重启；
        //   · 之后每一个请求只做两件事 —— 把自身配置写到 _restartNext（只留最新的），
        //     然后等 _restarting 归零；主持人每轮结束都会检查 _restartNext 再跑一轮。
        // 这样「连续点两次下拉」「加载模型时又改设备」都不会丢配置（只会多拆一轮、按最新配置生效）。
        bool owner = false;
        lock (_restartGate)
        {
            if (Volatile.Read(ref _restarting) == 0)
            {
                _restartDesired = settings;
                _restartNext = null;
                Volatile.Write(ref _restarting, 1);
                owner = true;
            }
            else
            {
                _restartNext = settings;
            }
        }
        if (!owner)
        {
            while (Volatile.Read(ref _restarting) == 1)
                await Task.Delay(30).ConfigureAwait(false);
            return _running && !_disposed;
        }

        try
        {
            while (true)
            {
                AppSettings current;
                lock (_restartGate) current = _restartDesired;

                Diag($"restart:begin gen={Volatile.Read(ref _generation)}");
                StopInternal(forRestart: true);
                var drain = _drainTask;

                // 1.3.18：重启只要等「旧 worker 退出 + 引擎空出来」，**不等**停止后精修 / 释放重资源：
                // 那两步动辄 10 秒以上（实测一次重启就卡在 drain-still-busy 上，旧实现要等 12 秒且不解决）。
                // 精修是给「停止」准备的，重启时草稿保留、无需整段重解码，直接跳过。
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (drain is { IsCompleted: false } && sw.ElapsedMilliseconds < waitDrainMs)
                    await Task.Delay(50).ConfigureAwait(false);
                if (drain is { IsCompleted: false })
                    Diag("restart:old-worker-still-busy(continue)");

                // 加载引擎前再取一次：等旧 worker 期间到来的请求可能带了更新的配置
                lock (_restartGate) current = _restartDesired;
                Start(current, preserveDraft: true);
                if (!_running)
                {
                    Diag("restart:start-failed");
                    DetailChanged?.Invoke("重启失败：识别链路未能启动（可看诊断日志 diag.log）");
                }
                else Diag($"restart:ok ({sw.ElapsedMilliseconds} ms)");

                AppSettings? next;
                lock (_restartGate)
                {
                    next = _restartNext;
                    _restartNext = null;
                    if (next != null) _restartDesired = next;
                }
                if (next == null) break;
                if (!_running || _disposed) break;   // 启动失败 / 已退出：不再继续轮次
            }
        }
        finally
        {
            lock (_restartGate) _restartDesired = null!;
            Volatile.Write(ref _restarting, 0);
        }
        return _running && !_disposed;
    }

    /// <summary>把「已定稿全文」推给 UI（重启后恢复草稿显示用）。</summary>
    private void RepublishDraft()
    {
        try { InterimChanged?.Invoke(new InterimPreview("", "", "", 0, _committedFull.ToString())); }
        catch { }
    }

    private readonly object _restartGate = new();
    private AppSettings _restartDesired = null!;
    private AppSettings? _restartNext;

    public void Stop() => StopInternal(forRestart: false);

    private void StopInternal(bool forRestart)
    {
        if (!_running)
        {
            // 1.3.20：精修中用户再点一次停止（托盘 / 热键 / 按钮兜底）：当成「停止精修」
            if (!forRestart && IsRefining) CancelRefine();
            return;
        }
        Diag(forRestart ? "restart:stop" : "stop:begin");
        _running = false;
        // 1.3.18：推进代次 —— 被中断的旧 worker / 旧收尾任务看到代次变了就不再写草稿、
        // 不再释放引擎、不再广播 Drained（否则会把新会话的 UI 打回「已停止」）。
        int gen = Volatile.Read(ref _generation) + 1;
        Volatile.Write(ref _generation, gen);

        _fakeFeedStop = true;
        if (_fakeAudio == null)
        {
            _audio.Stop();
            _vad.Flush();
        }
        DetachEvents();
        _boundaryScanner?.Reset();   // 换人探测的窗口缓存跨会话没有意义

        // 不取消 worker：让它把最后一段未提交音频解码完再退出（旧实现会丢掉整段）。
        var worker = _worker;
        var cts = _cts;
        _drainTask = Task.Run(() =>
        {
            Diag(forRestart ? "drain:start(restart)" : "drain:start");
            return RunDrainAsync(gen, worker, cts, forRestart);
        });

        _cts = null;
        _worker = null;
        if (_fakeAudio == null) ClearInterim();   // 测试模式没有 UI，不往事件上推
        _previewTask = null;

        int left = PendingCount;
        StatusChanged?.Invoke(left > 0 ? "正在收尾…" : "已停止");
        DetailChanged?.Invoke(left > 0
            ? $"正在识别剩余 {left} 段，结果会陆续出现，请勿关闭程序…"
            : "已停止 · 记录已保留，可导出 TXT / SRT");
    }

    /// <summary>
    /// 1.3.18：收尾任务体。所有「碰共享资源 / 写草稿 / 广播状态」的动作前都核对代次：
    /// 重启或强制恢复后 <paramref name="gen"/> 已过期，本任务只负责让旧 worker 退出。
    /// </summary>
    private async Task RunDrainAsync(int gen, Task? worker, CancellationTokenSource? cts, bool forRestart)
    {
        bool Stale() => Volatile.Read(ref _generation) != gen;

        // 1.3.14：worker 也加硬超时。worker 若卡在解码/闸门上，收尾会永远挂住 → UI 永远「处理中」。
        // 重启场景只等 5 秒：解码锁由 _sessionLock 保护，旧 worker 即使还在跑也不会破坏新引擎。
        if (worker != null)
        {
            int limit = forRestart ? 5000 : 20000;
            var finished = await Task.WhenAny(worker, Task.Delay(limit)).ConfigureAwait(false);
            if (finished != worker) Diag($"drain:worker-timeout({limit / 1000}s)");
        }
        Diag("drain:worker-done");
        if (Stale()) { Diag("drain:stale-skip"); return; }

        // 1.3.18：重启不做停止后精修（耗时且用户还在听），只收尾
        if (!forRestart && !Stale())
        {
            // 1.3.15：整段精修必须在释放引擎之前做（_local 还在）
            try { await RefineSessionAsync(gen).ConfigureAwait(false); }
            catch (Exception ex) { Diag("refine:err " + ex.Message); }
        }

        // 收尾结束后把重资源还给系统（1.3.9）
        if (!Stale())
        {
            try { await ReleaseHeavyResourcesAsync(gen).ConfigureAwait(false); Diag("drain:release-done"); }
            catch (Exception ex) { Diag("drain:release-err " + ex.GetType().Name + " " + ex.Message); }
        }
        try { cts?.Dispose(); } catch { }
        Diag("drain:end");
    }

    /// <summary>
    /// 1.3.9：停止收尾结束后，把重资源真正还给系统。
    ///
    /// 旧实现只在「下一次开始聆听」时才 Dispose 引擎，于是「已停止」状态下
    /// 仍然常驻 SenseVoice（约 335 MB）和 UVR 分离器。后者最要命：
    /// --mem-probe 实测一次分离（8 s 音频）就把原生工作集顶到 3291.9 MB，
    /// 20 s 音频 8594.6 MB，而 Dispose 后能回落到 65 MB —— 也就是说
    /// 「没在转录却吃了 7 GB」全部来自这份没有归还的峰值内存。
    ///
    /// 为什么必须等 drain 之后：worker 可能还在用 _local 解码最后一段，
    /// 提前 Dispose 会抛 ObjectDisposedException 并丢掉整段结果。
    /// </summary>
    /// <summary>
    /// 停止后精修：拿整段音频重解一次，替换草稿。
    ///
    /// 为什么值得做：实时链路为了低延迟必须 20 s 切窗、丢上下文、只解稳定前缀；
    /// 整段解码没有这些妥协（Whisper 内部仍按 30 s 滑动，但上下文连续），
    /// 专名、数字、长句明显更稳。代价是耗时随音频长度线性增长，所以放在收尾阶段、有进度提示。
    /// </summary>
    private async Task RefineSessionAsync(int gen)
    {
        var rec = _sessionWav;
        _sessionWav = null;
        if (rec == null) return;

        rec.Complete();
        string path = rec.Path;
        long samples = rec.SamplesWritten;
        bool worth = _settings.RefineAfterStop && !_settings.UseCloudApi && _local != null &&
                     samples > VadSegmenter.SampleRate * 2;   // 短于 2 秒不折腾

        if (!worth) { TryDelete(path); return; }

        // 1.3.19：超长会话（> 10 分钟）停止后精修要 CPU 跑很久、且结果未必稳定，改为跳过直接保留实时稿；
        // 小会话（几分钟内）保留精修，实测 200 s 音频约 2 s 完成。
        if (samples > VadSegmenter.SampleRate * 600)
        {
            Diag($"refine:skip-long {samples / (double)VadSegmenter.SampleRate:0.0}s");
            TryDelete(path);
            return;
        }
        IsRefining = true;
        _refineCancel = false;
        RefineProgress = null;
        Diag($"refine:start {samples / (double)VadSegmenter.SampleRate:0.0}s");
        StatusChanged?.Invoke("正在精修…");
        DetailChanged?.Invoke("停止后精修：正在用整段音频重新解码（比实时稿更准，稍等）…");
        try
        {
            float[] pcm = SessionWav.Read(path);
            string text = CleanText(await DecodeLongAsync(pcm, gen).ConfigureAwait(false));
            if (Volatile.Read(ref _generation) != gen)
            {
                // 精修期间用户已经重新开始 / 重启：结果晚到，绝不能覆盖新会话的草稿
                Diag("refine:stale-drop");
                return;
            }
            if (!string.IsNullOrWhiteSpace(text))
            {
                _committedFull.Clear();
                AppendCommittedTail(text);
                _lastInterimText = "";
                _pendingKeep = "";
                RepublishDraft();
                DetailChanged?.Invoke($"精修完成：草稿已替换为整段精修稿（{text.Length} 字），可复制 / 导出");
                Diag($"refine:done {text.Length} chars");
            }
            else
            {
                DetailChanged?.Invoke("精修没有解出文本，保留实时稿");
            }
        }
        finally
        {
            IsRefining = false;
            RefineProgress = null;
            TryDelete(path);
            Diag("refine:end");
            if (Volatile.Read(ref _generation) == gen)
            {
                try { RefineFinished?.Invoke(); } catch { }
            }
        }
    }

    /// <summary>
    /// 整段解码：按 28 秒切块，切点选在**静音处**且不重叠。
    /// （重叠 + 文本去重试过两条路都不行：0.5 s 匹配不上、2 s 会复读，见 LongAudioSplitter 注释。）
    /// </summary>
    private async Task<string> DecodeLongAsync(float[] pcm, int gen)
    {
        var chunks = LongAudioSplitter.SplitUtterances(pcm);
        var sb = new System.Text.StringBuilder();
        int done = 0;
        foreach (var part in chunks)
        {
            if (Volatile.Read(ref _generation) != gen) break;   // 1.3.18：会话已切换，立即收手
            if (_refineCancel) break;                          // 1.3.20：用户点了「停止精修」
            string t = await DecodeAsync(part, CancellationToken.None, gen).ConfigureAwait(false);
            t = StripPromptEcho(t).Trim();
            done++;
            // 1.3.20：精修原来是哑等的 —— 137 s 的录音要 44 s，期间只能看到「处理中」。
            // 每解完一句就把进度（第 i / N 段）发出去，界面直接显示，用户知道它在干活、卡在哪。
            RefineProgress = $"{done}/{chunks.Count}";
            try { RefineProgressChanged?.Invoke(RefineProgress); } catch { }
            if (t.Length == 0) continue;
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(t);
        }
        return sb.ToString();
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private Task ReleaseHeavyResourcesAsync(int gen)
    {
        // 1.3.14：闸门必须带超时。之前是无条件 WaitAsync()，只要有一次 Release 漏掉，
        // 收尾任务就永远挂着 → UI 一直「处理中」且 CPU 为 0（实测卡死 21 秒以上无法自愈）。
        // 1.3.18：拿到闸门后实际释放走 _sessionLock；且只在「仍是同一代次、仍未在跑」时释放。
        // 旧实现闸门超时就 return，旧引擎原封不动留在字段里，被下一次 Start 无保护地 Dispose。
        bool got = _engineGate.Wait(TimeSpan.FromSeconds(3));
        Diag(got ? "release:gate-ok" : "release:gate-timeout(3s)");
        if (!got) return Task.CompletedTask;
        try
        {
            if (!_sessionLock.Wait(TimeSpan.FromSeconds(3)))
            {
                Diag("release:session-busy(skip)");
                return Task.CompletedTask;
            }
            try
            {
                // 收尾期间用户又点了「开始聆听」/ 重启：新会话正在用这些实例，别抢。
                if (_running || Volatile.Read(ref _generation) != gen) return Task.CompletedTask;

                _local?.Dispose();
                _local = null;
                _separator?.Dispose();
                _separator = null;
                _chunkedSeparator = null;
            }
            finally { _sessionLock.Release(); }
        }
        catch { /* 释放失败不影响已停止状态 */ }
        finally { _engineGate.Release(); }
        return Task.CompletedTask;
    }

    private void DetachEvents()
    {
        _audio.BlockReady -= OnAudioBlock;
        _audio.LevelChanged -= OnLevel;
        _audio.Error -= OnError;
    }

    private void OnAudioBlock(float[] block)
    {
        _sessionWav?.Append(block);   // 精修用；写盘开销可忽略（16k 单声道）
        _vad.Push(block);
    }
    private void OnLevel(double rms) => LevelChanged?.Invoke(rms);
    private void OnError(string message) => Error?.Invoke(message);

    /// <summary>歌曲模式开启时放宽 VAD 的音乐段过滤（人声已先被分离）。</summary>
    private bool SkipMusicSegments => _settings.FilterMusicSegments &&
        !(_settings.MusicVocalSeparation && _settings.MusicRelaxVad);

    // ===================== 1.3.3 语义提交主循环 =====================

    /// <summary>快引擎（非自回归、RTF 很低）可以高频重解码；Whisper / 云端只在停顿附近解码。</summary>
    private bool FastEngine =>
        !_settings.UseCloudApi && _local != null &&
        !string.Equals(_local.EngineId, "whisper", StringComparison.OrdinalIgnoreCase);

    private async Task StreamLoopAsync(CancellationToken ct, int gen)
    {
        var policy = new CommitPolicy
        {
            StableMs = Math.Clamp(_settings.CommitStableMs, 200, 4000),
            MinCommitSeconds = Math.Clamp(_settings.MinCommitSeconds, 0.5, 5),
            SoftCapSeconds = Math.Clamp(_settings.SoftCapSeconds, 4, 20),
            HardCapSeconds = Math.Clamp(_settings.MaxPendingSeconds, 8, 40),
            SilenceEndMs = Math.Clamp(_settings.EndPauseMs, 300, 2500),
            MinCharsAfterEnd = 2,
            BreakOnSpeakerChange = _settings.BreakOnSpeakerChange && _boundaryScanner != null,
            // 1.3.19：内容驱动断句 —— 停顿后先攒到句末标点再切，避免意群被拦腰截断（吞字/半句）
            ContentDriven = _settings.ContentDrivenSegmentation
        };
        // 关掉语义断句 = 回到「静音到点就切」的老行为：稳定门槛与「后面还有字」都放开，
        // 只留静音/上限两条出口。
        if (!_settings.SemanticSegmentation)
        {
            policy.StableMs = 0;
            policy.MinCharsAfterEnd = 0;
            policy.MinCommitSeconds = 0.5;
        }

        var clock = Stopwatch.StartNew();
        double lastDecodedPendingSec = -1;

        try
        {
            while (true)
            {
                try { await Task.Delay(100, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }

                long nowMs = (long)clock.Elapsed.TotalMilliseconds;
                bool stopping = !_running;
                double pendingSec = _vad.PendingSeconds;
                double tailMs = _vad.TailSilenceMs;

                // 1.3.18：代次变了（重启 / 强制恢复）就立刻退出，不再解码、不再提交到新会话
                if (Volatile.Read(ref _generation) != gen) break;

                if (stopping)
                {
                    // 停止后把剩下的音频一次性提交，别丢尾巴。
                    if (pendingSec < 0.3) break;
                    if (await CommitAsync(force: true, ct).ConfigureAwait(false)) continue;
                    break;
                }

                if (pendingSec < 0.6) continue;

                bool atHardCap = pendingSec >= policy.HardCapSeconds;

                // 缓冲里几乎全是静音：不送解码（也**不丢**音频，等真的有人说话）。
                double voicedRatio = _vad.PendingVoicedRatio;
                if (!atHardCap && voicedRatio < 0.12 && tailMs >= 1500) continue;

                // 持续器乐 / 噪声：不送解码省推理，但音频留着 ——
                // 旧实现这里 DiscardPending，把歌里的伴奏段整段扔了，人声一进来句首就没了。
                if (!atHardCap && SkipMusicSegments && pendingSec >= 4 && _vad.PendingLooksLikeMusic())
                {
                    _consecutiveSkipped++;
                    if (_consecutiveSkipped == 1 || _consecutiveSkipped % 40 == 0)
                        DetailChanged?.Invoke("当前是持续音乐 / 噪声，暂不送识别（音频保留，人声出现后一起识别）");
                    continue;
                }
                _consecutiveSkipped = 0;

                // 解码节奏：定稿判定要「连续两次解码」才敢收句，所以快引擎必须稳定地反复解码；
                // 慢引擎（Whisper）每次至少多 2 秒音频才值得再解一次。
                // 歌曲模式（人声分离）单次解码要 2 秒以上，节奏必须跟着放慢，
                // 否则一秒钟解两次、每次都分离一遍整窗，队列只会越追越远。
                double minGap = _separator != null ? 3.0 : (FastEngine ? 0.45 : 2.0);
                bool due = atHardCap ||
                           tailMs >= Math.Clamp(_settings.EndPauseMs, 300, 2500) ||
                           pendingSec - lastDecodedPendingSec >= minGap;
                if (!due)
                {
                    // 1.3.17：慢引擎（Whisper）在「还不够提交节奏」的空档里，用**同一个模型**
                    // 把当前缓冲解一遍，给转写草稿出预览 —— 草稿与实时字幕同源同模型。
                    // 快引擎（SenseVoice）主循环本身就在高频重解，不走这里。
                    if (!FastEngine && _settings.ShowInterimPreview && !_previewing &&
                        pendingSec >= 0.8 && pendingSec - _lastPreviewPendingSec >= 0.8)
                    {
                        _previewing = true;
                        try
                        {
                            var pcmPreview = _vad.SnapshotPending(out long absPreview);
                            _lastPreviewPendingSec = pendingSec;
                            if (pcmPreview != null && pcmPreview.Length >= VadSegmenter.SampleRate * 3 / 4)
                            {
                                string rawPreview = await DecodeAsync(pcmPreview, ct, gen).ConfigureAwait(false);
                                string previewText = CleanTextPreview(StripPromptEcho(rawPreview));
                                if (previewText.Length > 0 && previewText != _lastInterimText)
                                    PublishPreview(previewText, pendingSec);
                            }
                        }
                        catch (OperationCanceledException) { break; }
                        catch { /* 预览失败静默：绝不影响主转写链路 */ }
                        finally { _previewing = false; }
                    }
                    continue;
                }
                // 硬上限时也要节流：慢引擎一次解码好几秒，120 ms 重试一次毫无意义
                if (!atHardCap && !DecodeAllowed(pendingSec)) continue;

                var pcm = _vad.SnapshotPending(out long absStart);
                if (pcm == null) continue;
                lastDecodedPendingSec = pendingSec;
                _lastDecodePendingSec = pendingSec;
                _lastDecodeAt = DateTime.UtcNow;

                string cleaned;
                try { cleaned = CleanDecodedText(await DecodeAsync(pcm, ct, gen).ConfigureAwait(false)); }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    DetailChanged?.Invoke($"解码失败，稍后重试：{ex.Message}");
                    await Task.Delay(400, ct).ConfigureAwait(false);
                    continue;
                }

                // 1.3.13：同一窗口内模型会「塌缩」——30 秒的音乐里，Whisper 有时只吐出最后一句，
                // 比上一次解码短一大截。旧实现直接用它覆盖显示，并在提交时只落这几个字、
                // 却把整段音频消费掉 → 用户看到的就是「蓝字被吃掉」，而且字幕里也没有。
                // 规则：新解码明显更短、且与旧文本共享前缀（同一个窗口）时，保留更完整的那次。
                string decoded = cleaned;
                if (DecodedTextPolicy.KeepPrevious(_pendingKeep, decoded))
                {
                    decoded = _pendingKeep;
                }
                else
                {
                    _pendingKeep = decoded;
                }
                // 1.3.21：稳定前缀保护（LocalAgreement 思想）——连续两轮解码一致的前缀算「已确认」，
                // 后续轮次若把它改掉/删掉（「It took」→「I took」、句子被重新措辞），一律不采纳：
                // 已显示的正确答案不再被回退。稳定前缀只增不减，直到这次提交被消费。
                if (_stablePrefix.Length > 0)
                    decoded = DecodedTextPolicy.EnforceStablePrefix(_stablePrefix, decoded);
                // 更新稳定前缀：与上一轮相同的公共前缀超过当前稳定前缀时才推进
                {
                    string curNorm = DecodedTextPolicy.NormalizeForPrefix(decoded);
                    if (_prevDecodeNorm.Length > 0)
                    {
                        int common = 0;
                        while (common < curNorm.Length && common < _prevDecodeNorm.Length &&
                               curNorm[common] == _prevDecodeNorm[common]) common++;
                        // 公共前缀 → 映射回 decoded 的原文位置
                        string candidate = DecodedTextPolicy.PrefixOf(decoded, common);
                        if (candidate.Length > _stablePrefix.Length && candidate.StartsWith(_stablePrefix, StringComparison.Ordinal))
                            _stablePrefix = candidate;
                    }
                    _prevDecodeNorm = curNorm;
                }
                // 1.3.19：整窗提交（软/硬上限）前再查一次「最新一轮是否只是同一段的短尾」——
                // Whisper 在长窗尾部偶尔会丢掉开头只吐最后半句（实测「…往往不在于努力本身」→
                // 「…而从来没有」），同一窗口若上一轮更完整且共享前缀，就以更完整的那次为准。
                _pendingKeepSec = pendingSec;

                if (decoded.Length == 0)
                {
                    // 沉默 / 纯音乐 / 噪声：保留音频继续等；只有到硬上限才丢弃，防止无限增长。
                    if (atHardCap)
                    {
                        // 1.3.11：正式引擎一直解不出字（常见于识别语言选错），但预览引擎
                        // 可能已经把文本显示给用户了。丢音频前先把这段文字并入草稿 ——
                        // 否则下一轮预览只剩最后一两秒，用户看到的就是「20 多秒的字被吞回去」。
                        string shown = _lastInterimText;
                        _vad.DiscardPending();
                        policy.Reset();
                        _stablePrefix = "";
                        _prevDecodeNorm = "";
                        _pendingKeep = "";
                        _pendingKeepSec = 0;
                        if (!string.IsNullOrWhiteSpace(shown))
                        {
                            AppendCommittedTail(shown);
                            _lastInterimText = "";
                            InterimChanged?.Invoke(new InterimPreview("", "", "", 0, _committedFull.ToString()));
                            DetailChanged?.Invoke("到达未定稿上限，已丢弃这段音频；已显示的预览文本已保留在草稿里");
                        }
                    }
                    // 1.3.11：连续解码不出字 + 缓冲已经很长，最常见的原因就是「识别语言选错」
                    // （例如用 English 解中文）。以前这种情况会一直攒到 20 秒以上，
                    // 用户只看到「一坨字突然消失」——这里直接把可能的原因说出来。
                    else if (pendingSec >= 8 && ++_emptyDecodes >= 3)
                    {
                        _emptyDecodes = 0;
                        DetailChanged?.Invoke(
                            $"已累计 {pendingSec:0} 秒没识别出文本。若内容是中文/日语，请把设置里的「识别语言」改成对应语言（当前「{LanguageName(_settings.Language)}」）");
                    }
                    continue;
                }
                _emptyDecodes = 0;

                PublishPreview(decoded, pendingSec);
                cleaned = decoded;   // 后续定稿判定统一用「本窗口最完整的那次解码」

                double decodedSec = pcm.Length / (double)VadSegmenter.SampleRate;

                // 换人探测：只扫描窗口内新增的网格点（缓存跨轮复用），
                // 拿最早的换人点 —— 一次只提交一个人说的话，绝不跨人。
                double speakerBoundary = -1;
                if (_boundaryScanner != null && policy.BreakOnSpeakerChange)
                {
                    try
                    {
                        var cuts = _boundaryScanner.Scan(pcm, absStart, _speakerBreakThreshold);
                        foreach (double cut in cuts)
                        {
                            if (cut >= policy.MinSpeakerBreakSeconds) { speakerBoundary = cut; break; }
                        }
                    }
                    catch { /* 声纹异常不影响转写 */ }
                }

                    // 1.3.18：上一轮在句界切过 → 后面仍是同一句（字幕里没出现句末标点）时，
                // 等到句末标点再切，避免一句话被拦腰切成「回答第7至第八」「小题。」两条
                // 1.3.19：内容驱动时「同一句」的判据是文本里**还有句末标点**（后面接着说的另一句也算），
                // 所以 HasSentenceEnd 命中时说明还有句界可切，继续等 → 不再把下一句并进来又硬切。
                if (_hasSentenceEnd && DecodedTextPolicy.HasSentenceEnd(cleaned) && !atHardCap)
                    continue;
                var verdict = policy.Evaluate(cleaned, decodedSec, pendingSec, tailMs, nowMs,
                                              speakerBoundary);
                if (_traceCommit)
                    Diag($"trace decode gen={gen} pend={pendingSec:0.00}s dec={decodedSec:0.00}s " +
                         $"tail={tailMs:0}ms chars={cleaned.Length} commit={verdict.Commit} " +
                         $"verdictChars={verdict.Chars} take={verdict.TakeSeconds:0.00} force={verdict.Force} " +
                         $"pcs={_lastPieces?.Count ?? 0} reason={verdict.Reason} text={Truncate(cleaned, 60)}");
                if (!verdict.Commit) continue;

                if (Volatile.Read(ref _generation) != gen) break;   // 解码期间会话已切走：不提交
                // 1.3.19：防止软上限连环提交 —— 上一次提交若吃了 9 s 窗口却只切走一部分文本，
                // 剩余窗口仍 ≥ SoftCap，下一轮又立刻判软上限（实测 9.5 s / 11.5 s / 13.5 s 连切三刀、
                // 每刀都把窗口文本再「定稿」一遍，字幕重复）。提交后要求缓冲再长 0.8 s 才允许下一次。
                if (_commitCooldownUntilMs > nowMs) { continue; }
                // 1.3.18：逐字时间戳（SenseVoice）→ 优先按标点找句界，切在句界之后
                if (_lastTimings is { Count: > 0 } timings &&
                    SliceByTimings(timings, cleaned, verdict.Chars, decodedSec, verdict.Force,
                                   _separator != null, out var tSlice, out bool timingSentenceEnd))
                {
                    _hasSentenceEnd = timingSentenceEnd;
                    int tContent = tSlice.Text.Count(char.IsLetterOrDigit);
                    int tCjk = tSlice.Text.Count(c => c >= 0x2E80);
                    bool tShort = !verdict.Force && tContent < (tCjk > 0 ? 5 : 8);
                    if (tSlice.Text.Length > 0 && !tShort &&
                        await CommitAsync(verdict.Force, ct, pcm, tSlice.Text, tSlice.Text.Length,
                                          tSlice.TakeSeconds).ConfigureAwait(false))
                    {
                        _commitCooldownUntilMs = nowMs + 800;
                        policy.Rebase(tSlice.Remainder, nowMs);
                        _stablePrefix = tSlice.Remainder;
                        _prevDecodeNorm = "";
                        _pendingKeep = tSlice.Remainder;
                        _pendingKeepSec = _vad.PendingSeconds;
                        lastDecodedPendingSec = -1;
                        if (_running) PublishPreview(tSlice.Remainder, _vad.PendingSeconds);
                    }
                    continue;
                }
                // 1.3.16：有段级时间戳就按段切（不切在词中间），否则回退旧路径
                if (_lastPieces is { Count: > 0 } pieces)
                {
                    bool sentenceEnd = _hasSentenceEnd;
            var slice = SliceByPieces(pieces, verdict.Chars, decodedSec, verdict.Force || sentenceEnd);
                    // 碎片门槛与定稿策略一致：英文按字符（约 2 个词）、中文按字，太碎就再等等
                    int content = slice.Text.Count(char.IsLetterOrDigit);
                    int cjkCount = slice.Text.Count(c => c >= 0x2E80);
                    bool tooShort = !verdict.Force && content < (cjkCount > 0 ? 5 : 8);
                    // 1.3.19：切片文本就是整窗时，音频也整段消费（与 slice.TakeSeconds 的段尾 +0.15 对齐）
                    double sliceTake = slice.Remainder.Length == 0 ? decodedSec : slice.TakeSeconds;
                    if (slice.Text.Length > 0 && !tooShort &&
                        await CommitAsync(verdict.Force, ct, pcm, slice.Text, slice.Text.Length,
                                          sliceTake).ConfigureAwait(false))
                    {
                        _commitCooldownUntilMs = nowMs + 800;
                        policy.Rebase(slice.Remainder, nowMs);
                        _stablePrefix = slice.Remainder;
                        _prevDecodeNorm = "";
                        _pendingKeep = slice.Remainder;
                        _pendingKeepSec = _vad.PendingSeconds;
                        lastDecodedPendingSec = -1;
                        if (_running) PublishPreview(slice.Remainder, _vad.PendingSeconds);
                    }
                    continue;
                }

                // 1.3.19：音频消费量 = 字符占比给出的位置，但**尾巴不足 1 s 时整窗消费**。
                // 实测：最后一句「…future is not built in a single afternoon…」在窗口 9 s 处截断，
                // 按占比只消费了 8.1 s，剩下 0.9 s 音频（含句尾词）进下一窗被解成半句 → 吞字。
                double takeSec = verdict.Force ? decodedSec : verdict.TakeSeconds;
                if (!verdict.Force && decodedSec - takeSec < 1.0)
                    takeSec = decodedSec;
                // 1.3.19：有段级时间戳时，若按字符占比消费会把「最后一个完整段」留在缓冲里
                // （尾段占比小但时长长），下一窗只剩这几个字 → 被当成短句 / 吞掉。
                // 取「段结束时间点」作为切点，但不比占比消费多出 30% —— 防止时间戳漂移把整句拖走。
                if (!verdict.Force && _lastPieces is { Count: > 0 } vpcs2 && verdict.Chars > 0)
                {
                    int acc2 = 0;
                    foreach (var p in vpcs2)
                    {
                        acc2 += p.Text.Length;
                        if (acc2 >= verdict.Chars)
                        {
                            double byPiece = Math.Min(decodedSec, (double)p.EndSec + 0.15);
                            if (byPiece > takeSec && byPiece < takeSec * 1.3 + 0.3)
                                takeSec = byPiece;
                            break;
                        }
                    }
                }
                if (await CommitAsync(verdict.Force, ct, pcm, cleaned,
                                      verdict.Chars, takeSec).ConfigureAwait(false))
                {
                    _commitCooldownUntilMs = nowMs + 800;
                    string remainder = verdict.Chars < cleaned.Length
                        ? cleaned[verdict.Chars..].Trim() : "";
                    policy.Rebase(remainder, nowMs);
                    _stablePrefix = remainder;
                    _prevDecodeNorm = "";
                    _pendingKeep = remainder;      // 本窗口内容已被消费，只剩这段尾巴
                    _pendingKeepSec = _vad.PendingSeconds;
                    lastDecodedPendingSec = -1;
                    // 1.3.11：立刻用「没被消费的尾巴」刷新预览。旧实现要等下一轮解码才刷新，
                    // 这段时间蓝字里还挂着刚定稿的整句 → 看起来就是同一句话被吐两遍（措辞还不一样）。
                    // 1.3.19：停止收尾时（_running=false）不再推预览 —— 旧代码会把一张「已停止」的详情又盖回正在
                    // 收尾的界面上，还让 UI 在停止后反复重排草稿区（盯着大草稿重绘，白占 CPU）。
                    if (_running) PublishPreview(remainder, _vad.PendingSeconds);
                }
            }
        }
        catch (OperationCanceledException) { /* 正常停止 */ }
        catch (Exception ex)
        {
            Error?.Invoke($"识别线程异常：{ex.Message}");
        }
        finally
        {
            // 1.3.18：旧代次的 worker（重启 / 强制恢复时被放弃的那个）退出时绝不能清空新会话的
            // 预览与待处理计数，也不能广播 Drained —— 旧实现里这会把 UI 打回「已停止」
            // 或让看门狗把「重启中」误判成收尾完成。
            if (Volatile.Read(ref _generation) == gen)
            {
                Diag("worker:exit");
                ClearInterim();
                Volatile.Write(ref _pending, 0);
                PendingChanged?.Invoke(0);
                Drained?.Invoke();
            }
            else Diag("worker:stale-exit");
        }
    }

    /// <summary>两次正式解码之间至少要让缓冲多长（秒），避免同一段音频被反复送进慢引擎。</summary>
    private const double MinDecodeGrowthSec = 1.2;
    /// <summary>两次正式解码的最短间隔（毫秒）：快引擎也不能 120 ms 一次地空转。</summary>
    private const double MinDecodeGapMs = 700;

    /// <summary>
    /// 是否允许再做一次「正式解码」。
    /// 触发条件命中（静音边界 / 8 秒 / 硬上限）但上一次解码什么都没提交时，
    /// 若缓冲没继续增长、间隔也没到，就跳过本轮 —— 否则慢引擎会被全量重解码打满 CPU。
    /// </summary>
    private bool DecodeAllowed(double pendingSec)
    {
        if (_lastDecodeAt == DateTime.MinValue) return true;
        if (pendingSec - _lastDecodePendingSec >= MinDecodeGrowthSec) return true;
        return (DateTime.UtcNow - _lastDecodeAt).TotalMilliseconds >= MinDecodeGapMs;
    }

    /// <summary>
    /// 运行中切换识别语言：重新加载解码器，并丢掉尚未提交的旧语种音频。
    /// 1.3.3 以前语言只写进设置文件，解码器仍停在 Start 时那份 → 切了等于没切。
    /// </summary>
    public async Task<bool> ApplyLanguageAsync(string language, CancellationToken ct = default)
    {
        if (_disposed) return false;
        _settings.Language = language;
        if (!_running) return false;   // 未在聆听：设置已存盘，下次「开始聆听」自然生效

        // 与正式识别共用引擎闸门：绝不能在 TranscribeAsync 跑着的时候释放 processor。
        await _engineGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _sessionLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var local = _local;
                if (!_settings.UseCloudApi && local != null)
                    await Task.Run(() => local.SetLanguage(language), ct).ConfigureAwait(false);
            }
            finally { _sessionLock.Release(); }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            DetailChanged?.Invoke($"语言切换失败，仍按原语言识别：{ex.Message}");
            return false;
        }
        finally { _engineGate.Release(); }

        // 旧语言解码到一半的半句留着只会污染新语言，音频必须丢；
        // 但**已经显示给用户的文字不能跟着消失**（1.3.11 修正）。
        // 实测事故：语言选错（English 解中文）→ 20 秒都没定稿、全挂在蓝字里 →
        // 运行中切成中文 → 这段音频和文本被一起丢掉 → 用户看到「前面 20 多秒的字全被吞了」。
        double droppedSec = _vad.PendingSeconds;
        string visible = _lastInterimText;
        _vad.DiscardPending();
        _emitTail = "";
        _pendingKeep = "";
        _pendingKeepSec = 0;
        _lastPieces = null;
        _lastDecodeAt = DateTime.MinValue;
        _lastDecodePendingSec = -1;

        if (!string.IsNullOrWhiteSpace(visible))
        {
            // 把已显示的未定稿文本并入草稿：切语言不该让用户丢掉已经看到的字
            AppendCommittedTail(visible);
            _lastInterimText = "";
            InterimChanged?.Invoke(new InterimPreview(
                "", "", "", 0, _committedFull.ToString()));
        }
        else
        {
            ClearInterim();
        }
        DetailChanged?.Invoke(droppedSec >= 1
            ? $"识别语言已切换为「{LanguageName(language)}」，解码器已重载（未定稿的 {droppedSec:0} 秒音频已丢弃，已显示的文本已并入草稿）"
            : $"识别语言已切换为「{LanguageName(language)}」，解码器已重载");
        return true;
    }

    /// <summary>
    /// 运行中开关「歌曲模式 / 人声分离」，立即生效（1.3.6）。
    ///
    /// 以前这个开关只在「开始聆听」时读一次：用户运行中关掉它，界面显示已关闭，
    /// 实际这一轮还在跑分离 —— 「关上了还是糊、BGM 还是没了」就是这么来的。
    /// </summary>
    public async Task<bool> ApplyMusicModeAsync(bool on, CancellationToken ct = default)
    {
        if (_disposed) return false;
        _settings.MusicVocalSeparation = on;
        if (!_running) return false;   // 未在聆听：设置已存盘，下次开始自然生效

        await _engineGate.WaitAsync(ct).ConfigureAwait(false);
        await _sessionLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 先停：立刻把分离器释放掉，绝不让「已关闭」的开关继续处理音频
            _chunkedSeparator = null;
            _separator?.Dispose();
            _separator = null;

            if (!on)
            {
                DetailChanged?.Invoke("已关闭人声分离：本轮立即按原音频识别");
                return true;
            }

            if (!ModelManager.SeparatorReady)
            {
                DetailChanged?.Invoke("已开启歌曲模式，但人声分离模型还没下载，本轮按原音频识别");
                return true;
            }
            var sep = new VocalSeparator();
            sep.Load(_settings.SeparationModel);
            _separator = sep;
            DetailChanged?.Invoke($"已开启人声分离：{sep.BackendName}（本段起生效）");
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            DetailChanged?.Invoke($"人声分离切换失败，按原音频识别：{ex.Message}");
            return false;
        }
        finally { _sessionLock.Release(); _engineGate.Release(); }
    }

    private static string LanguageName(string? tag) => tag switch
    {
        "zh" => "简体中文",
        "en" => "English",
        "ja" => "日本語",
        "ko" => "한국어",
        _ => "自动检测"
    };

    /// <summary>
    /// 文本是否以句末标点收尾（允许后面跟引号/括号）。
    /// </summary>
    internal static bool EndsSentence(string text) => TextFormatter.EndsSentence(text);

    /// <summary>人声分离用增量缓存（见 ChunkedSeparator），歌曲模式下才算得动实时。</summary>
    private ChunkedSeparator? _chunkedSeparator;

    private float[] SeparateIfNeeded(float[] pcm)
    {
        if (_separator == null) return pcm;
        _chunkedSeparator ??= new ChunkedSeparator(_separator);
        long start = _vad.TotalWritten - pcm.Length;
        return _chunkedSeparator.Get(start, pcm);
    }

    private async Task<string> DecodeAsync(float[] pcm, CancellationToken ct, int? gen = null)
    {
        _lastPieces = null;
        if (_settings.UseCloudApi)
            return await CloudAsrEngine.TranscribeAsync(pcm, _settings, ct).ConfigureAwait(false);

        // 1.3.18：取引擎、分离、推理都在 _sessionLock + _engineGate 之内 —— Start / 切换解码器 / 收尾释放
        // 同样持有它们，所以旧 worker 绝不会拿着被 Dispose 的引擎去推理（旧实现会抛
        // ObjectDisposedException，并在 finally 里误广播 Drained）。
        await _engineGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _sessionLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var local = _local;
                if (local == null) throw new InvalidOperationException("本地识别引擎未加载");
                float[] asrInput = _separator != null ? SeparateIfNeeded(pcm) : pcm;
                // 1.3.16：优先拿带时间戳的段，供「按段切提交」使用（whisper 支持，sherpa 返回 null）
                var detailed = await local.TranscribeDetailedAsync(asrInput, ct).ConfigureAwait(false);
                string result = detailed != null
                    ? detailed.Text
                    : await local.TranscribeAsync(asrInput, ct).ConfigureAwait(false);
                // 锁内写入：旧代次的解码不会把段信息写进新会话
                if (gen == null || Volatile.Read(ref _generation) == gen.Value)
                {
                    _lastPieces = detailed?.Pieces;
                    _lastTimings = detailed?.Timings;
                }
                return result;
            }
            finally { _sessionLock.Release(); }
        }
        finally { _engineGate.Release(); }
    }

    private bool _hasSentenceEnd;
    private long _commitCooldownUntilMs;
    /// <summary>1.3.19：--swallow-test 等调试用 —— 把每轮解码/判定写进 diag.log。</summary>
    internal static bool TraceCommit;
    private bool _traceCommit => TraceCommit;
    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    /// <summary>
    /// 1.3.18：按「逐字时间戳」切提交（SenseVoice / 中文）。
    /// 旧做法把字符数按比例折算成秒数，再让 VAD 在那秒数处硬切 —— 中文没有空格，切在
    /// 「回答第7至第八|小题」这种位置，下一窗从词中间开始识别，模型只能靠猜（实测坍缩的常见诱因）。
    /// 这里改为：先找窗口里最后一个句末标点（。！？）当句界；快引擎（SenseVoice 主循环高频重解）
    /// 直接切到句界，慢引擎（Whisper）只在满足稳定条件且有句界时切，都没有就退回按字符占比。
    /// 切点时间取到该片结束 + 0.12 s，能完整保留这个字/词的音频。
    /// </summary>
    internal static bool SliceByTimings(
        IReadOnlyList<(string Text, float StartSec, float EndSec)> timings, string cleaned,
        int maxChars, double decodedSec, bool force, bool fastEngine,
        out (string Text, double TakeSeconds, string Remainder) slice, out bool sentenceEnd)
    {
        sentenceEnd = false;
        slice = ("", 0, "");
        if (timings.Count == 0 || force || decodedSec <= 0) return false;

        // 清洗后的文本可能整体少了空格等，按比例映射到 timings 的覆盖率
        int timingChars = timings.Sum(t => t.Text.Length);
        if (timingChars <= 0 || cleaned.Length == 0) return false;
        double ratio = timingChars / (double)cleaned.Length;

        // 切点 c（清洗文本下标，切在 c 之前）：对应时间 = 该字符所属片的结束秒
        double EndOfCut(int c)
        {
            int need = (int)Math.Ceiling(c * ratio);
            int n = 0;
            foreach (var t in timings)
            {
                n += t.Text.Length;
                if (n >= need) return Math.Max(0, t.EndSec);
            }
            return timings[^1].EndSec;
        }

        int limit = Math.Clamp(maxChars, 4, cleaned.Length);
        int cut = -1;
        for (int i = limit - 1; i >= 0; i--)
        {
            char c = cleaned[i];
            bool end = c is '。' or '！' or '？' or '!' or '?' or ';' or '；' or '…' or '，' or ',' ||
                       (c == '.' && (i == cleaned.Length - 1 || char.IsWhiteSpace(cleaned[i + 1])));
            if (end) { cut = i + 1; break; }
        }
        if (cut <= 0)
        {
            // 没有标点：快引擎在字符上限处按片边界切（整片不拆词）；慢引擎不切，等稳定条件
            if (!fastEngine) return false;
            int n = 0, old = 0;
            foreach (var t in timings)
            {
                old = n;
                n += t.Text.Length;
                if (old >= 4 * ratio && n > limit * ratio) return false;
                if (n >= limit * ratio) break;
            }
            if (n <= 0 || n >= timingChars) return false;
            cut = Math.Min(cleaned.Length - 1, (int)Math.Floor(n / ratio));
            if (cut <= 0) return false;
        }

        double endSec = Math.Min(decodedSec, EndOfCut(cut) + 0.12);
        // 尾部余量：句界已经贴近窗口尾时，最后一句可能还没说完 → 不切
        if (endSec > decodedSec - 0.25) return false;
        string text = cleaned[..cut].Trim();
        if (text.Length == 0) return false;
        string remainder = cleaned[cut..].Trim();
        sentenceEnd = true;
        slice = (text, endSec, remainder);
        return true;
    }

    /// <summary>
    /// 按解码段边界切提交（1.3.16）。
    ///
    /// 旧做法是按「字符数 / 总字数 × 窗口秒数」折算要消费多少音频 —— 英文词长差异极大
    /// （"a" vs "intricate"），折算必然错位，实测切出「story. y is an」「a dre . am.」这种残词。
    /// 段边界本身就是词/句边界，按段消费音频就不会切在词中间。
    /// </summary>
    internal static (string Text, double TakeSeconds, string Remainder) SliceByPieces(
        IReadOnlyList<AsrPiece> pieces, int maxChars, double decodedSec, bool force)
    {
        if (pieces.Count == 0) return ("", 0, "");
        if (force)
        {
            string all = string.Concat(pieces.Select(p => p.Text)).Trim();
            return (all, decodedSec, "");
        }

        var sb = new System.Text.StringBuilder();
        double take = 0;
        int i = 0;
        int limit = Math.Max(4, maxChars);
        for (; i < pieces.Count; i++)
        {
            var p = pieces[i];
            if (p.EndSec > decodedSec - 0.2) break;                       // 尾部余量：最后一点可能没说完
            if (sb.Length > 0 && sb.Length + p.Text.Length > limit) break; // 尊重「稳定前缀」的字符上限
            sb.Append(p.Text);
            take = Math.Min(decodedSec, p.EndSec + 0.15);
        }
        string remainder = i < pieces.Count
            ? string.Concat(pieces.Skip(i).Select(p => p.Text)).Trim()
            : "";
        return (sb.ToString().Trim(), take, remainder);
    }

    /// <summary>
    /// 按定稿判定落盘一段。三种入口：
    ///   ① verdict 给出「定稿到第几个字符 + 消费多少音频」（正常路径，直接复用解码文本，不重复推理）；
    ///   ② force（停止收尾 / 硬上限）整段落盘；
    ///   ③ 声纹分离场景按「换人」再切（此时重新解码每个说话人片段）。
    /// </summary>
    private async Task<bool> CommitAsync(bool force, CancellationToken ct,
                                        float[]? decodedPcm = null, string? knownText = null,
                                        int commitChars = 0, double takeSeconds = 0)
    {
        double pendingNow = _vad.PendingSeconds;
        if (pendingNow < 0.2 && !force) return false;

        Interlocked.Increment(ref _pending);
        PendingChanged?.Invoke(PendingCount);
        StatusChanged?.Invoke("识别中…");
        try
        {
            double decodedSec = decodedPcm != null
                ? decodedPcm.Length / (double)VadSegmenter.SampleRate
                : pendingNow;

            // 消费多少音频：由定稿判定按「字符占比」折算。
            // 旧实现用「静音起点样本号」，在音乐里每一下鼓点都算静音，于是只消费 0.2~0.5 秒，
            // 切出一堆「The」「Yeah」的碎片 —— 这正是歌曲场景崩掉的直接原因。
            double takeSec = takeSeconds > 0 ? takeSeconds : decodedSec;
            takeSec = Math.Clamp(takeSec, 0.2, Math.Max(0.2, decodedSec));
            var segment = _vad.TakePending(takeSec);
            if (segment == null) return false;

            string emitText = knownText ?? "";
            if (commitChars > 0)
                emitText = commitChars < emitText.Length ? emitText[..commitChars] : emitText;

            if (emitText.Length > 0)
            {
                // 1.3.6：换人断句已经保证「一个提交段 = 一个人」，这里只认人、不再二次切分。
                //
                // 旧实现只要开了声纹就无条件 Split + 逐块**重新解码**：每块只有 2~4 秒、
                // 没有上下文，识别率必然低于整窗解码 —— 这就是用户看到
                // 「预览（整窗解码）比正式字幕（分块重解码）准」的主要原因。
                var chunks = SplitIfMultiSpeaker(segment);
                if (chunks is { Count: > 1 })
                {
                    // 段内确实还夹着别人（换人探测漏掉的短插话）：回退到分块重解码
                    foreach (var chunk in chunks)
                    {
                        if (ct.IsCancellationRequested) break;
                        await TranscribeAndEmitAsync(chunk.Samples, chunk.Offset,
                            chunk.Duration, chunk, ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    SpeakerChunk? who = chunks is { Count: 1 } ? chunks[0] : null;
                    EmitSentences(emitText, segment.Offset, segment.Duration.TotalSeconds, who);
                }
            }
            else
            {
                await TranscribeAndEmitAsync(segment.Samples, segment.Offset,
                    segment.Duration, null, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            Consume(1);
            if (_running) StatusChanged?.Invoke("聆听中");
        }
        return true;
    }

    /// <summary>识别一段音频并产出一条字幕；成功时把该段音频登记为说话人的语音样本。</summary>
    private async Task<bool> TranscribeAndEmitAsync(float[] samples, TimeSpan offset,
        TimeSpan duration, SpeakerChunk? chunk, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        string text;
        try
        {
            text = await DecodeAsync(samples, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex)
        {
            // 单段失败只跳过该段，不影响整场采集。
            DetailChanged?.Invoke($"已跳过一段（识别失败：{ex.Message}）");
            return false;
        }
        sw.Stop();

        string cleaned = CleanText(text);
        if (string.IsNullOrWhiteSpace(cleaned)) return false;

        if (chunk != null)
        {
            try
            {
                // 样本用**设备原生采样率**（48 kHz）落盘，试听才不糊、BGM 才在；
                // 拿不到旁路（只开麦克风 / 超出 30 秒窗口）就退回 16 kHz。
                float[] samplePcm = samples;
                int sampleRate = VadSegmenter.SampleRate;
                var original = _audio.TryGetOriginal(offset.TotalSeconds,
                                                     offset.TotalSeconds + Math.Max(0.2, duration.TotalSeconds));
                if (original != null && _audio.OriginalSampleRate > 0)
                {
                    samplePcm = original;
                    sampleRate = _audio.OriginalSampleRate;
                }
                _speakers.CommitSample(chunk.ToMatch(), samplePcm, cleaned,
                                       SourceLabel(), DateTime.Now, sampleRate);
            }
            catch { /* 样本落盘失败不影响字幕 */ }
        }
        int emitted = EmitSentences(cleaned, offset, duration.TotalSeconds, chunk,
                                    sw.Elapsed.TotalMilliseconds);
        return emitted > 0;
    }

    /// <summary>
    /// 段内二次切人：只在**确实有多人**时返回多块，单人返回 1 块（仅用于认人），
    /// 没有声纹引擎或出错时返回 null。调用方据此决定「用已有文本落盘」还是「分块重解码」。
    /// </summary>
    private List<SpeakerChunk>? SplitIfMultiSpeaker(VadSegment segment)
    {
        if (_diarizer == null) return null;
        try { return _diarizer.Split(segment); }
        catch (Exception ex)
        {
            DetailChanged?.Invoke($"声纹分段异常，本段按单人处理：{ex.Message}");
            return null;
        }
    }

    /// <summary>削掉与上次输出重复的开头（重叠窗口会把上一句的尾巴再识别一遍）。</summary>
    private string StripOverlap(string text) => TextStitcher.Strip(text, ref _emitTail);

    /// <summary>
    /// 把一段解码文本按句末标点切成多条记录，时间按字符数等比例分摊。
    /// 一条记录 = 一句话；唱段里没有句号时就是「软上限切出来的一段」，不会出现 25 秒一坨。
    /// </summary>
    private int EmitSentences(string text, TimeSpan offset, double durationSec,
                              SpeakerChunk? chunk, double processingMs = 0)
    {
        text = StripOverlap(text);
        var sentences = TextFormatter.MergeShortSentences(TextFormatter.SplitSentences(text));
        if (sentences.Count == 0) return 0;
        if (sentences.Count == 1)
        {
            EmitText(sentences[0], offset, TimeSpan.FromSeconds(durationSec), chunk, processingMs);
            return 1;
        }

        int total = sentences.Sum(x => x.Length);
        double cursorChars = 0;
        int emitted = 0;
        foreach (string sentence in sentences)
        {
            double start = offset.TotalSeconds + durationSec * (cursorChars / Math.Max(1, total));
            double len = durationSec * (sentence.Length / (double)Math.Max(1, total));
            EmitText(sentence, TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(len),
                     chunk, emitted == 0 ? processingMs : 0);
            cursorChars += sentence.Length;
            emitted++;
        }
        return emitted;
    }

    /// <summary>用已经解码好的文本直接落一条字幕（定稿快路径，不重复推理）。</summary>
    private void EmitText(string text, TimeSpan offset, TimeSpan duration,
                          SpeakerChunk? chunk, double processingMs = 0)
    {
        string cleaned = CleanText(text);
        if (string.IsNullOrWhiteSpace(cleaned)) return;
        var entry = BuildEntry(cleaned, offset, duration, chunk, processingMs);
        AppendCommittedTail(cleaned);
        Publish(entry, chunk);
    }

    private TranscriptEntry BuildEntry(string text, TimeSpan offset, TimeSpan duration,
                                       SpeakerChunk? chunk, double ms)
    {
        DateTime now = DateTime.Now;
        var entry = new TranscriptEntry
        {
            Index = ++_index,
            Timestamp = now,
            Offset = offset,
            Duration = duration,
            Text = text,
            Source = SourceLabel(),
            Language = _settings.Language,
            ProcessingMs = ms
        };
        if (chunk != null)
        {
            entry.Reassign(chunk.SpeakerId, chunk.SpeakerName, chunk.ColorHex);
            entry.SampleId = chunk.SampleId;
        }
        return entry;
    }

    private void Publish(TranscriptEntry entry, SpeakerChunk? chunk)
    {
        EntryAdded?.Invoke(entry);

        if (_settings.AutoType)
        {
            // 声纹提取失败时 SpeakerName 可能为空，此时只打正文，避免打出一个孤立的冒号
            string? prefixName = chunk != null && _settings.SpeakerPrefixInAutoType
                ? chunk.SpeakerName : null;
            string typed = string.IsNullOrEmpty(prefixName)
                ? entry.Text + " " : $"{prefixName}：{entry.Text} ";
            try { TextTyper.Type(typed, _targetWindow); }
            catch { /* 目标窗口已关闭 */ }
        }

        DetailChanged?.Invoke($"上段 {entry.ProcessingMs:0} ms · 共 {_index} 段");
    }

    /// <summary>
    /// 已定稿部分的**全文**（1.3.6 起不再截成尾部 800 字）。
    /// 预览面板要能「完整预览 + 导出」，截断了就没法导出完整稿。
    /// 上限 20 万字（约 40 小时口播）只是防内存无界，正常会议远远够。
    /// </summary>
    private readonly System.Text.StringBuilder _committedFull = new();
    private const int MaxDraftChars = 200_000;

    // ---- 1.3.14：收尾诊断 ----
    private static readonly string DiagPath =
        Path.Combine(AppSettings.ConfigDirectory, "diag.log");

    /// <summary>状态迁移日志（不含音频内容）。收尾卡死时用来定位卡在哪一步。</summary>
    internal static void Diag(string msg)
    {
        try
        {
            var fi = new FileInfo(DiagPath);
            if (fi.Exists && fi.Length > 512 * 1024) File.WriteAllText(DiagPath, "");
            File.AppendAllText(DiagPath,
                $"{DateTime.Now:HH:mm:ss.fff} {msg}{Environment.NewLine}");
        }
        catch { /* 日志失败绝不影响主流程 */ }
    }

    /// <summary>
    /// 1.3.14：收尾卡死时由 UI 看门狗调用 —— 放弃等待、恢复可操作状态。
    /// 只重置「正在收尾」这个状态，不触碰引擎实例（卡住的旧任务仍在后台，但不阻塞 UI）。
    /// </summary>
    public void ForceResetDrain()
    {
        if (_drainTask is { IsCompleted: false }) Diag("drain:force-reset (UI watchdog)");
        // 1.3.18：推进代次 → 卡住的旧收尾任务醒来后不再释放新引擎、不再广播 Drained。
        // 旧实现只置空了 _drainTask，旧任务仍可能稍后 ReleaseHeavyResources 把下一次「开始」的引擎 Dispose 掉。
        if (_drainTask is { IsCompleted: false } old) lock (_orphanDrains) _orphanDrains.Add(old);
        Volatile.Write(ref _generation, Volatile.Read(ref _generation) + 1);
        _drainTask = null;
        Volatile.Write(ref _pending, 0);
        PendingChanged?.Invoke(0);
    }

    private void AppendCommittedTail(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (_committedFull.Length > 0) _committedFull.Append(' ');
        _committedFull.Append(text.Trim());
        if (_committedFull.Length > MaxDraftChars)
            _committedFull.Remove(0, _committedFull.Length - MaxDraftChars);
    }

    /// <summary>
    /// 「实时预览」的完整稿：已定稿全文 + 当前未定稿尾巴。
    /// 面板显示、复制、导出用的都是它 —— 它比正式字幕更接近模型原话，
    /// 因为它是整窗解码的结果，没有经过「按字符占比切分 + 去重」。
    /// </summary>
    public string PreviewDraftText
    {
        get
        {
            string head = _committedFull.ToString();
            string tail = _lastInterimText;
            if (tail.Length == 0) return head;
            return head.Length == 0 ? tail : head + " " + tail;
        }
    }

    /// <summary>清空预览完整稿（开始新的聆听时调用）。</summary>
    public void ResetPreviewDraft() => _committedFull.Clear();

    /// <summary>发布预览：<paramref name="text"/> 是未定稿部分，另附上已定稿全文。</summary>
    private void PublishPreview(string text, double seconds)
    {
        string name = "", color = "";
        // 1.3.11：解码窗口常与已定稿尾巴重叠（消费秒数按字符占比折算，天然有误差），
        // 这段重叠必须从蓝字里削掉 —— 否则用户会看到「刚定稿的一句又重新出现，还变了个说法」。
        string committedTail = "";
        if (_committedFull.Length > 0)
        {
            int n = Math.Min(32, _committedFull.Length);
            committedTail = _committedFull.ToString(_committedFull.Length - n, n);
        }
        text = TextStitcher.StripLeadingOverlap(text ?? "", committedTail);
        _lastInterimText = text;
        InterimChanged?.Invoke(new InterimPreview(
            text, name, color, seconds, _committedFull.ToString()));
    }

    // ===================== 慢引擎的预览（Whisper / 云端） =====================

    /// <summary>
    /// 预览不再另开轻量模型（1.3.17）：
    /// 以前 Whisper 主引擎慢，就另起一个 SenseVoice 小模型专门跑预览 —— 于是「转写草稿」
    /// 和「实时字幕」是两个模型在听同一段音频，专名、标点、切句全对不上。
    /// 现在草稿与字幕共用 <see cref="_local"/>（同一个模型、同一份人声、同一套清洗规则），
    /// 代价是 Whisper 出预览要等一次解码（数百毫秒~几秒），换来内容一致。
    /// </summary>
    private void StartPreview(AppSettings settings)
    {
        _lastInterimText = "";
        if (!settings.ShowInterimPreview || settings.UseCloudApi || _local == null) return;
        if (FastEngine) return;   // 快引擎主循环本身高频重解，直接出预览
        // 慢引擎：由主循环在「没有可提交内容」的轮次里用同一引擎出预览（见 StreamLoopAsync）
        _previewTask = null;
    }

    private void ClearInterim()
    {
        if (_lastInterimText.Length == 0) return;
        _lastInterimText = "";
        try { InterimChanged?.Invoke(null); } catch { }
    }

    /// <summary>
    /// 预览用的轻量清洗：去掉 SenseVoice 的事件标签、拦掉提示词复述与幻觉，
    /// 但**不做**补标点 / 断行 —— 预览就该保持「未加工」的样子。
    /// </summary>
    internal static string CleanDecodedText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string text = System.Text.RegularExpressions.Regex
            .Replace(raw, "<\\|[^|]*\\|>", "").Trim();
        if (text.Length == 0) return "";
        if (text.Contains("请使用汉字并加上", StringComparison.Ordinal)) return "";
        if (TextFormatter.IsHallucination(text)) return "";
        return text;
    }

    /// <summary>
    /// 仅供「预览面板」显示用：同上，但只留尾部 140 字（面板不该被几百字撑爆）。
    /// 1.3.5 之前定稿也用了这个函数 —— 缓冲区一长就把开头的字**整段丢掉**，
    /// 实测漏掉过「Friends, I want to tell you something that has st」。
    /// 定稿必须用 <see cref="CleanDecodedText"/>（不截断）。
    /// </summary>
    internal static string CleanPreviewText(string raw)
    {
        string text = CleanDecodedText(raw);
        return text.Length > 140 ? text[^140..] : text;
    }

    /// <summary>
    /// 1.3.17：共用引擎预览的文本清洗。与实时字幕同一套规则（去事件标签、去提示词回声、
    /// 过滤幻觉、恢复标点），只额外保证非空 —— 这样草稿里看到的就是字幕会落下的样子。
    /// </summary>
    private string CleanTextPreview(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string text = StripPromptEcho(raw);
        text = TextFormatter.Format(text, _settings.Language, _settings.RestorePunctuation);
        if (_settings.FilterHallucination && TextFormatter.IsHallucination(text, _settings.MusicVocalSeparation))
            return "";
        return text.Trim();
    }

    private void Consume(int count)
    {
        Interlocked.Add(ref _pending, -count);
        if (Volatile.Read(ref _pending) < 0) Volatile.Write(ref _pending, 0);
        PendingChanged?.Invoke(PendingCount);
    }

    private string SourceLabel()
    {
        string source = _settings.AudioSource switch
        {
            "microphone" => "麦克风",
            "both" => "系统+麦克风",
            _ => "系统声音"
        };
        return source + (_settings.UseCloudApi ? " · 云端" : " · 本地");
    }

    /// <summary>
    /// 剥掉「提示词回声」：whisper.cpp 在长音频结尾偶尔把 initial prompt 当正文输出
    /// （实测长段解码末尾蹦出「请使用汉字并加上逗号、句号、问号等中文标点符号。」）。
    /// 这里按固定串与热词提示的句式各削一次，不影响正常文本。
    /// </summary>
    internal static string StripPromptEcho(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        // 精确串
        int idx = text.IndexOf(WhisperAsrEngine.ChinesePrompt, StringComparison.Ordinal);
        if (idx >= 0) text = text[..idx];

        // 变体：whisper 会把 prompt 改写成半句/带括号的形式吐出来，统一按句式清掉
        text = System.Text.RegularExpressions.Regex.Replace(text, @"[（(【\[]?\s*请使用汉字[^）)】\]。！？]*[）)】\]。！？]?", "");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"以下是简体中文[^。]*。", "");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"可能出现的专有名词[^。]*。", "");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"[（(]\s*[）)]", "");

        // 清完可能留下孤立标点/空白
        return text.Trim().Trim('，', ',', '、', '。', '.', ' ');
    }

    private string CleanText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        text = StripPromptEcho(text);
        text = TextFormatter.Format(text, _settings.Language, _settings.RestorePunctuation);

        if (_settings.FilterHallucination)
        {
            // 1.2.1：字幕标签 / 词曲元数据 / 机械重复等音乐幻觉，
            // 在文本层做最后一道兜底（模型层已有 no_speech 与概率过滤）。
            // 歌曲模式已先做过人声分离，副歌重复属于正常歌词，不该按幻觉整段丢弃。
            if (TextFormatter.IsHallucination(text, _settings.MusicVocalSeparation)) return "";

            foreach (string marker in HallucinationMarkers)
            {
                if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
                    return "";
            }
        }

        bool hasLetter = text.Any(char.IsLetterOrDigit);
        if (!hasLetter) return "";

        if (text.Length >= 12)
        {
            for (int len = 2; len <= text.Length / 3; len++)
            {
                if (text.Length % len != 0) continue;
                string unit = text[..len];
                int reps = text.Length / len;
                if (reps < 3) continue;
                bool allSame = true;
                for (int i = len; i < text.Length; i += len)
                {
                    if (!text.AsSpan(i, len).SequenceEqual(unit.AsSpan())) { allSame = false; break; }
                }
                if (allSame) { text = unit; break; }
            }
        }
        return text;
    }

    public void Dispose()
    {
        try { _sessionWav?.Dispose(); } catch { }
        _sessionWav = null;
        if (_disposed) return;
        _disposed = true;
        Stop();
        _audio.Dispose();
        _local?.Dispose();
        _local = null;
        _separator?.Dispose();
        _separator = null;
    }
}
