using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using EchoScribe.Services;
using ComboBox = System.Windows.Controls.ComboBox;
using WpfMessageBox = System.Windows.MessageBox;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using Button = System.Windows.Controls.Button;
using ToolTip = System.Windows.Controls.ToolTip;

namespace EchoScribe;

/// <summary>
/// 1.3.1 新增：标题栏版本号、「识别中」实时预览、主界面歌曲模式开关、
/// 运行设备 / 推理线程选择。
/// </summary>
public partial class MainWindow
{
    private bool _deviceUiReady;

    // ---------------- 标题栏版本号 ----------------

    private void ApplyVersionText()
    {
        try
        {
            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            // 三段式：1.3.1；带上构建号看起来更像「版本」而不是随机数
            VersionText.Text = "v" + (ver == null ? "1.3.9" : ver.ToString(3));
            VersionText.ToolTip = $"回声听写 EchoScribe {ver}";
        }
        catch
        {
            VersionText.Text = "v1.3.9";
        }
    }

    // ---------------- 「实时预览」独立面板 ----------------

    /// <summary>上次收到的定稿上文，用来判断是否需要重绘（避免每 100 ms 刷一遍 WPF 文本）。</summary>
    private string _lastPreviewCommitted = "";
    private string _lastPreviewPending = "";

    /// <summary>
    /// 把控制器推来的流式文本画到右侧「实时预览」面板。
    /// 1.3.5 起定稿**不再清空**这里：预览往往比定稿更准，清掉就等于把最有价值的信息丢了。
    /// 面板里灰色是刚定稿的上文，高亮色是还没定稿的尾巴。
    /// </summary>
    private void ApplyInterim(TranscriptionController.InterimPreview? preview)
    {
        if (PreviewText == null) return;

        if (preview == null)
        {
            // 1.3.7：停止时**不再清空**。草稿是用户要留下来改错字、导出的一份正式文本，
            // 不是「识别中的临时提示」。只有开始新一轮时才清（ClearPreviewPanel）。
            PreviewClockText.Text = "";
            if (_lastPreviewCommitted.Length == 0 && _lastPreviewPending.Length == 0)
                PreviewPlaceholder.Visibility = Visibility.Visible;
            _previewStickToBottom = true;
            PreviewEditButton.IsEnabled = PreviewDraft.Length > 0;
            UpdateEmptyState();
            return;
        }

        string committedFull = preview.CommittedTail ?? "";
        string pending = preview.Text ?? "";
        if (committedFull == _lastPreviewCommitted && pending == _lastPreviewPending) return;
        _lastPreviewCommitted = committedFull;
        _lastPreviewPending = pending;

        // 面板只渲染尾部，避免几万字把 WPF 拖慢；完整稿在「展开」窗口与「导出」里。
        const int MaxRender = 3000;
        string committed = committedFull;
        if (committed.Length > MaxRender)
        {
            committed = committed[^MaxRender..];
            // 从整字处开始，别把中文/英文单词切成半个
            int cut = committed.IndexOf(' ');
            if (cut > 0 && cut < 12) committed = committed[(cut + 1)..];
            PreviewOverflowText.Text = $"上方还有 {committedFull.Length - committed.Length:N0} 字未显示（点「展开」看完整稿）";
        }
        else
        {
            PreviewOverflowText.Text = "";
        }

        PreviewCommittedRun.Text = committed.Length == 0 ? "" : committed + " ";
        PreviewPendingRun.Text = pending;
        PreviewClockText.Text = preview.Seconds >= 0.5
            ? $"识别中 · {preview.Seconds:0.0}s" : "识别中";
        PreviewPlaceholder.Visibility = Visibility.Collapsed;
        if (!_previewEditing)
        {
            PreviewScroll.Visibility = Visibility.Visible;
            PreviewEditButton.IsEnabled = false;   // 运行中不让改：改完就被下一帧覆盖
        }
        UpdateEmptyState();

        // 用户往上翻看历史时不要把他拽回底部；只有本来就贴在底部才跟随。
        if (_previewStickToBottom) PreviewScroll.ScrollToEnd();
    }

    // ---------------- 「隐藏详情」（1.3.7）----------------

    /// <summary>
    /// 把所有 <c>Tag="hint"</c> 的说明文字与 <c>Tag="hintDot"</c> 的小问号做成互斥显示。
    /// 动态文本（DetailText / DeviceInfoText）会随时改内容，所以 ToolTip 在点击那一刻才取。
    /// </summary>
    private void ApplyHintVisibility()
    {
        bool hide = _settings.HideDetails;
        foreach (var tb in FindVisual<TextBlock>(this).Where(t => (t.Tag as string) == "hint"))
            tb.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
        foreach (var btn in FindVisual<Button>(this).Where(b => (b.Tag as string) == "hintDot"))
            btn.Visibility = hide ? Visibility.Visible : Visibility.Collapsed;
    }

    private void HideDetailsToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _settings.HideDetails = HideDetailsToggle.IsChecked == true;
        _settings.Save();
        ApplyHintVisibility();
    }

    /// <summary>点小问号时现场取同一容器里那条提示的当前文本，弹一个自动消失的气泡。</summary>
    private void HintButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement btn) return;
        var host = btn.Parent as FrameworkElement;
        string text = host == null
            ? ""
            : (FindVisual<TextBlock>(host).FirstOrDefault(t => (t.Tag as string) == "hint")?.Text ?? "");
        if (string.IsNullOrWhiteSpace(text)) return;

        var tip = new ToolTip
        {
            Content = text,
            MaxWidth = 460,
            PlacementTarget = btn,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            StaysOpen = false,
            IsOpen = true
        };
        btn.ToolTip = tip;
    }

    /// <summary>UI 审计 / 截图用：直接开关「隐藏详情」并立即重排。</summary>
    public void AuditSetHideDetails(bool hide)
    {
        _settings.HideDetails = hide;
        HideDetailsToggle.IsChecked = hide;
        ApplyHintVisibility();
        UpdateLayout();
    }

    /// <summary>视觉树里找某类元素（设置页在模板里，必须先实例化才找得到）。</summary>
    private static IEnumerable<T> FindVisual<T>(DependencyObject root) where T : DependencyObject
    {
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T hit) yield return hit;
            foreach (var deep in FindVisual<T>(child)) yield return deep;
        }
    }

    // ---------------- 转写草稿：编辑态 ----------------

    private bool _previewEditing;
    private string _editedDraft = "";

    /// <summary>开始新一轮时清空草稿（停止时不清，见 ApplyInterim）。</summary>
    private void ClearPreviewPanel()
    {
        _previewEditing = false;
        _editedDraft = "";
        PreviewCommittedRun.Text = "";
        PreviewPendingRun.Text = "";
        PreviewEditor.Text = "";
        PreviewEditor.Visibility = Visibility.Collapsed;
        PreviewScroll.Visibility = Visibility.Collapsed;
        PreviewOverflowText.Text = "";
        PreviewPlaceholder.Visibility = Visibility.Visible;
        PreviewClockText.Text = "";
        PreviewEditButton.Content = "编辑";
        PreviewEditButton.IsEnabled = false;
        _lastPreviewCommitted = "";
        _lastPreviewPending = "";
        _previewStickToBottom = true;
        UpdateEmptyState();
    }

    /// <summary>
    /// 编辑 / 完成。只有「已停止」才让进入 —— 运行中改完会被下一帧覆盖，
    /// 与其偷偷丢掉用户的修改，不如直接不让改。
    /// </summary>
    private void PreviewEditButton_Click(object sender, RoutedEventArgs e)
    {
        if (_previewEditing) { ExitPreviewEditing(); return; }

        string draft = PreviewDraft;
        if (string.IsNullOrWhiteSpace(draft))
        {
            DetailText.Text = "草稿还是空的，先开始聆听";
            return;
        }
        if (_controller.IsRunning)
        {
            DetailText.Text = "识别中不能编辑草稿，先停止聆听再改（改动不会被覆盖）";
            return;
        }

        _editedDraft = draft;
        PreviewEditor.Text = draft;
        PreviewEditor.Visibility = Visibility.Visible;
        PreviewScroll.Visibility = Visibility.Collapsed;
        PreviewPlaceholder.Visibility = Visibility.Collapsed;
        PreviewOverflowText.Text = "";
        PreviewEditButton.Content = "完成";
        _previewEditing = true;
        PreviewEditor.CaretIndex = PreviewEditor.Text.Length;
        PreviewEditor.Focus();
        DetailText.Text = $"草稿编辑中 · {draft.Length:N0} 字，改完点「完成」";
    }

    private void ExitPreviewEditing()
    {
        _previewEditing = false;
        _editedDraft = PreviewEditor.Text;
        PreviewEditor.Visibility = Visibility.Collapsed;
        PreviewScroll.Visibility = Visibility.Visible;
        PreviewEditButton.Content = "编辑";
        PreviewCommittedRun.Text = _editedDraft;
        PreviewPendingRun.Text = "";
        DetailText.Text = $"草稿已修订 · {_editedDraft.Length:N0} 字（导出 / 展开都用修订后的文本）";
    }

    private void PreviewEditor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_previewEditing) _editedDraft = PreviewEditor.Text;
    }

    /// <summary>预览面板是否跟随最新一行（用户上滚后自动停下来）。</summary>
    private bool _previewStickToBottom = true;

    private void PreviewScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // 注：查词弹窗不在这里关 —— 实时转写每来一帧都会自动滚到底，
        // 一滚就关等于点不出来。弹窗靠「12 秒自动消失 / 点别处 / 再点别的词」收。
        if (e.ExtentHeight <= e.ViewportHeight) { _previewStickToBottom = true; return; }
        // 距底部 40 px 以内算「贴着底部」
        _previewStickToBottom = e.VerticalOffset >= e.ExtentHeight - e.ViewportHeight - 40;
    }

    // ---------------- 预览：复制 / 导出 / 展开 ----------------

    /// <summary>
    /// 预览完整稿（已定稿全文 + 未定稿尾巴）。
    /// 优先取控制器里的完整缓冲；控制器不在跑（已停止 / 审计）时，
    /// 用面板上**眼前这段**兜底 —— 否则用户看到一屏字、点导出却是空文件。
    /// </summary>
    private string PreviewDraft
    {
        get
        {
            // 用户改过就永远以修订版为准（导出 / 展开 / 复制都用它）
            if (_editedDraft.Length > 0 && !_controller.IsRunning) return _editedDraft;

            string fromController = _controller?.PreviewDraftText ?? "";
            string fromPanel = (_lastPreviewCommitted + " " + _lastPreviewPending).Trim();
            return fromController.Length >= fromPanel.Length ? fromController : fromPanel;
        }
    }

    private void PreviewCopyButton_Click(object sender, RoutedEventArgs e)
    {
        string text = PreviewDraft;
        if (string.IsNullOrWhiteSpace(text))
        {
            DetailText.Text = "预览还是空的，先开始聆听";
            return;
        }
        try
        {
            System.Windows.Clipboard.SetText(text);
            DetailText.Text = $"已复制预览全文 · {text.Length:N0} 字";
        }
        catch (Exception ex) { DetailText.Text = $"复制失败：{ex.Message}"; }
    }

    private void PreviewExportButton_Click(object sender, RoutedEventArgs e) => ExportPreviewDraft();

    private void PreviewExpandButton_Click(object sender, RoutedEventArgs e) => ShowPreviewWindow();

    private void PreviewPane_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) ShowPreviewWindow();   // 双击面板 = 展开完整稿
    }

    /// <summary>
    /// 把「预览完整稿」存成 txt。和「导出字幕」是两个不同的东西：
    ///   字幕 = 已定稿、会按句切分、带说话人与时间轴；
    ///   预览 = 整窗解码的原文，没有切分损失，用来校对/投喂别的工具更可靠。
    /// </summary>
    private void ExportPreviewDraft()
    {
        string text = PreviewDraft;
        if (string.IsNullOrWhiteSpace(text))
        {
            DetailText.Text = "预览还是空的，先开始聆听";
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "导出预览完整稿",
            Filter = "文本文件 (*.txt)|*.txt|Markdown (*.md)|*.md",
            FileName = $"EchoScribe-预览-{DateTime.Now:yyyyMMdd-HHmm}.txt"
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"# 回声听写 EchoScribe 预览完整稿");
            sb.AppendLine($"# 导出时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"# 字数：{text.Length}");
            sb.AppendLine();
            sb.AppendLine(text);
            File.WriteAllText(dialog.FileName, sb.ToString(), System.Text.Encoding.UTF8);
            DetailText.Text = $"已导出预览：{dialog.FileName}";
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show(this, $"导出失败：{ex.Message}", "回声听写",
                               MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>展开成独立窗口看完整稿（双击面板或点「展开」）。</summary>
    private void ShowPreviewWindow()
    {
        string text = PreviewDraft;
        if (string.IsNullOrWhiteSpace(text))
        {
            DetailText.Text = "预览还是空的，先开始聆听";
            return;
        }
        try
        {
            var window = new PreviewWindow(text) { Owner = this };
            window.ShowDialog();
            if (!string.IsNullOrEmpty(window.SavedPath))
                DetailText.Text = $"已导出预览：{window.SavedPath}";
        }
        catch (Exception ex) { DetailText.Text = $"打开预览窗口失败：{ex.Message}"; }
    }

    /// <summary>UI 审计接口：直接喂一条预览，验证面板行为（不清空、双 Run 分工）。</summary>
    public void AuditApplyInterim(TranscriptionController.InterimPreview? preview) => ApplyInterim(preview);

    /// <summary>UI 审计接口：把整个窗口渲染成 PNG，用来人工核对布局。</summary>
    public bool AuditSaveShot(string path)
    {
        try
        {
            UpdateLayout();
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
            int w = Math.Max(1, (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX));
            int h = Math.Max(1, (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY));
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(
                w, h, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY,
                System.Windows.Media.PixelFormats.Pbgra32);
            bmp.Render(this);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using var fs = new System.IO.FileStream(path, System.IO.FileMode.Create);
            encoder.Save(fs);
            return true;
        }
        catch { return false; }
    }

    /// <summary>UI 审计接口：预览完整稿（导出/展开用的那份文本）。</summary>
    public string AuditPreviewDraft() => PreviewDraft;

    /// <summary>UI 审计接口：当前预览面板上灰色 / 高亮两段文字。</summary>
    public (string Committed, string Pending) AuditPreviewText() =>
        (PreviewCommittedRun?.Text ?? "", PreviewPendingRun?.Text ?? "");

    // ---------------- 主界面「歌曲模式」开关 ----------------

    private async void MainMusicToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        bool on = MainMusicToggle.IsChecked == true;
        _settings.MusicVocalSeparation = on;
        MusicModeToggle.IsChecked = on;    // 与设置页保持一致
        _settings.Save();
        UpdateEngineUi();

        // 1.3.6：运行中切换立即生效。以前只改配置，
        // 界面显示「已关闭」而这一轮还在跑分离 —— 用户听到的「关不掉」就是它。
        await _controller.ApplyMusicModeAsync(on);

        if (!on)
        {
            DetailText.Text = "歌曲模式已关闭：本轮立即按原音频识别";
            return;
        }

        bool senseReady = ModelManager.SherpaReady(ModelManager.SenseVoiceDir);
        string engine = LocalAsrFactory.EffectiveEngine(_settings);
        DetailText.Text = engine == "whisper" && senseReady
            ? "歌曲模式已开启 · 建议把设置里的识别引擎切到 SenseVoice：带伴奏歌曲它出字更稳"
            : "歌曲模式已开启：下次开始聆听时先分离人声再识别";
    }

    private void SyncMusicToggles()
    {
        bool on = _settings.MusicVocalSeparation;
        MusicModeToggle.IsChecked = on;
        MainMusicToggle.IsChecked = on;
    }

    // ---------------- 运行设备 / 推理线程 ----------------

    private void InitDeviceUi()
    {
        _deviceUiReady = false;
        try
        {
            DeviceCombo.Items.Clear();
            foreach (var d in InferenceDevices.Detect())
            {
                DeviceCombo.Items.Add(new ComboBoxItem
                {
                    Content = d.Available ? d.Name : d.Name,
                    Tag = d.Id,
                    IsEnabled = d.Available,
                    ToolTip = d.Detail
                });
            }

            SelectComboByTag(DeviceCombo, _settings.InferenceDevice);
            if (DeviceCombo.SelectedItem == null)
                SelectComboByTag(DeviceCombo, InferenceDevices.Cpu);

            // 1.3.8：ONNX 后端是独立的一套开关（Whisper 的运行设备管不到它）。
            OnnxProviderCombo.Items.Clear();
            foreach (var b in OnnxBackend.Detect())
            {
                OnnxProviderCombo.Items.Add(new ComboBoxItem
                {
                    Content = b.Name,
                    Tag = b.Id,
                    IsEnabled = b.Available,
                    ToolTip = b.Detail
                });
            }
            SelectComboByTag(OnnxProviderCombo, _settings.OnnxProvider);
            if (OnnxProviderCombo.SelectedItem == null)
                SelectComboByTag(OnnxProviderCombo, OnnxBackend.Cpu);
            OnnxBackendStatusText.Text = OnnxBackend.Status;
            ShowDeviceDetail();

            int auto = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
            ThreadsSlider.Value = _settings.InferenceThreads > 0 ? _settings.InferenceThreads : auto;
            ThreadsValueText.Text = _settings.InferenceThreads > 0
                ? $"{_settings.InferenceThreads} 线程"
                : $"自动（{auto}）";
            _deviceUiReady = true;
        }
        catch
        {
            _deviceUiReady = true;
        }
    }

    private void ShowDeviceDetail()
    {
        string id = (DeviceCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? InferenceDevices.Cpu;
        var all = InferenceDevices.Detect();
        var info = all.FirstOrDefault(d => d.Id == id);
        string text = info?.Detail ?? "";

        // 当前选的是 CPU、但确实有可用 GPU 时，主动提示一句 ——
        // 下拉框折叠状态只看得到「CPU」，不提示的话没人知道还能切。
        if (id == InferenceDevices.Cpu && all.Any(d => d.Id == InferenceDevices.Gpu && d.Available))
            text += "　✅ 本机有可用 GPU：在同一下拉里切到「GPU · Vulkan」即可，Whisper 实测快 4.7 倍。";

        // 1.3.8：把 ONNX 后端的真实状态也放进同一条说明里（隐藏详情时一起收起）。
        string onnxId = (_settings.OnnxProvider ?? OnnxBackend.Cpu).Trim().ToLowerInvariant();
        var backend = OnnxBackend.Detect().FirstOrDefault(b => b.Id == onnxId);
        if (backend != null)
            text += $"　【ONNX 后端：{backend.Name}｜{OnnxBackend.Status}】{backend.Detail}";

        DeviceInfoText.Text = text;
    }

    private void DeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_deviceUiReady || _initializing) return;
        string id = (DeviceCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? InferenceDevices.Cpu;
        var info = InferenceDevices.Detect().FirstOrDefault(d => d.Id == id);
        if (info != null && !info.Available)
        {
            // 不可用的设备直接拒绝：宁可明确说不行，也不假装切换成功
            WpfMessageBox.Show(this, info.Detail, "该设备当前不可用",
                MessageBoxButton.OK, MessageBoxImage.Information);
            SelectComboByTag(DeviceCombo, _settings.InferenceDevice);
            return;
        }

        _settings.InferenceDevice = id;
        _settings.Save();
        ShowDeviceDetail();
        // 1.3.11：运行设备变了要重建解码器后端；运行中直接重启链路（草稿保留），不再「下次生效」
        if (_controller.IsRunning) _ = RestartForSettingChangeAsync($"运行设备 {info?.Name ?? id}");
        else DetailText.Text = "运行设备已切换，下次「开始聆听」时生效";
    }

    private void OnnxProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_deviceUiReady || _initializing) return;
        string id = (OnnxProviderCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? OnnxBackend.Cpu;
        var info = OnnxBackend.Detect().FirstOrDefault(b => b.Id == id);
        if (info != null && !info.Available)
        {
            // 明确说清缺什么，绝不让用户以为自己已经切到 GPU。
            WpfMessageBox.Show(this, info.Detail, "该 ONNX 后端当前不可用",
                MessageBoxButton.OK, MessageBoxImage.Information);
            SelectComboByTag(OnnxProviderCombo, _settings.OnnxProvider);
            return;
        }
        _settings.OnnxProvider = id;
        _settings.Save();
        OnnxBackendStatusText.Text = "已生效";
        ShowDeviceDetail();
        // 1.3.11：ONNX 原生 DLL 不能热替换，但重建会话可以 —— 运行中直接重启链路
        if (_controller.IsRunning) _ = RestartForSettingChangeAsync($"ONNX 后端 {info?.Name ?? id}");
        else DetailText.Text = "ONNX 后端已切换：下次「开始聆听」时生效";
    }

    private void DeviceProbeButton_Click(object sender, RoutedEventArgs e)
    {
        InitDeviceUi();
        DetailText.Text = "已重新检测可用推理设备";
    }

    private void ThreadsSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_deviceUiReady || _initializing) return;
        int value = (int)Math.Round(e.NewValue);
        _settings.InferenceThreads = value;
        _settings.Save();
        ThreadsValueText.Text = $"{value} 线程";
        DetailText.Text = $"推理线程已设为 {value}，下次「开始聆听」时生效";
    }
}
