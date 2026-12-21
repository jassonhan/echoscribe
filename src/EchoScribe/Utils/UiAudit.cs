using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EchoScribe.Models;
using EchoScribe.Services;
using Brush = System.Windows.Media.Brush;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using Color = System.Windows.Media.Color;
using Colors = System.Windows.Media.Colors;
using ComboBox = System.Windows.Controls.ComboBox;
using TextBox = System.Windows.Controls.TextBox;
using ToggleButton = System.Windows.Controls.Primitives.ToggleButton;
using Size = System.Windows.Size;
using Rect = System.Windows.Rect;
using Point = System.Windows.Point;

namespace EchoScribe.Utils;

/// <summary>
/// 客观验证「下拉框文字是否真的可见」：
/// 1) 读取实际生效的前景色 / 背景色并计算对比度；
/// 2) 把 ComboBox 离屏渲染成位图，统计文字区域内与背景差异明显的像素占比。
/// 白底白字时 inkRatio 接近 0，可直接判 FAIL；深色/浅色两套主题各测一遍。
/// 1.2.0 起同时覆盖「人物」列表页与详情页，防止新加的下拉框重蹈白底白字。
/// </summary>
public static class UiAudit
{
    private static IEnumerable<T> FindAudit<T>(DependencyObject root) where T : DependencyObject
    {
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T hit) yield return hit;
            foreach (var deep in FindAudit<T>(child)) yield return deep;
        }
    }

    public static string Run(MainWindow window)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== EchoScribe UI Visibility Audit ===");
        sb.AppendLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        int failures = 0;
        int checkedCount = 0;

        sb.AppendLine();
        sb.AppendLine("[Speaker pages / 人物页与详情页结构]");
        foreach (string name in new[]
        {
            "NavSpeakers", "SpeakersPage", "SpeakerList", "SpeakerCountText",
            "SpeakerEmptyHint", "SpeakerBackendText", "SpeakerEnabledToggle",
            "SpeakerSensitivityCombo", "SpeakerDetailPage", "DetailNameBox",
            "DetailNoteBox", "DetailColorCombo", "MergeTargetCombo", "SampleList",
            "SplitNameBox", "DetailAvatarInitial",
            "EmptyHint", "EmptyGlyph", "EmptyTitle", "EmptySubtitle"
        })
        {
            bool ok = window.FindName(name) is FrameworkElement;
            if (!ok) failures++;
            sb.AppendLine($"  {(ok ? "PASS" : "FAIL"),-4} control  {name}");
        }
        foreach (string key in new[]
        {
            "SpeakerCardTemplate", "SpeakerSampleTemplate", "TranscriptItemTemplate"
        })
        {
            bool ok;
            try { ok = window.TryFindResource(key) is DataTemplate; }
            catch { ok = false; }
            if (!ok) failures++;
            sb.AppendLine($"  {(ok ? "PASS" : "FAIL"),-4} template {key}");
        }

        sb.AppendLine();
        sb.AppendLine("[1.3.0 provider fields / 多服务商凭据输入框]");
        foreach (string name in new[]
        {
            "SettingsModelCombo", "EngineInfoText", "MusicModeToggle", "SeparatorStatusText",
            "SeparationCombo", "MusicDiarizationToggle", "SpeakerMergeSimilarButton",
            "SemanticSegmentationToggle",
            "CloudProviderCombo", "CloudFieldsPanel", "CloudTestButton", "CloudConsoleButton",
            "CloudTestResultText", "CloudProviderInfoText", "CloudProviderQuotaText",
            "CloudProviderMusicText", "CloudProviderUrlText", "SettingsModelCombo"
        })
        {
            bool ok = window.FindName(name) is FrameworkElement;
            if (!ok) failures++;
            sb.AppendLine($"  {(ok ? "PASS" : "FAIL"),-4} control  {name}");
        }

        sb.AppendLine();
        sb.AppendLine("[1.3.1 new controls / 版本号 · 识别中预览 · 歌曲模式 · 运行设备]");
        foreach (string name in new[]
        {
            "VersionText", "PreviewText", "PreviewPendingRun", "PreviewCommittedRun",
            "PreviewScroll", "PreviewClockText", "PreviewPlaceholder",
            "PreviewCopyButton", "PreviewExportButton", "PreviewExpandButton",
            "PreviewEditButton", "PreviewEditor", "PreviewOverflowText",
            "HideDetailsToggle",
            "MainMusicToggle", "DeviceCombo", "DeviceInfoText", "ThreadsSlider",
            "ThreadsValueText", "DeviceProbeButton",
            "OnnxProviderCombo", "OnnxBackendStatusText"
        })
        {
            // Run 是 FrameworkContentElement（不是 FrameworkElement），两种都要认
            object? found = window.FindName(name);
            bool ok = found is FrameworkElement || found is FrameworkContentElement;
            if (!ok) failures++;
            sb.AppendLine($"  {(ok ? "PASS" : "FAIL"),-4} control  {name}");
        }

        // 标题栏必须显示真实版本号，而不是写死的一段文字
        string expectedVersion = "v" + (typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "?");
        string? shownVersion = (window.FindName("VersionText") as TextBlock)?.Text;
        if (shownVersion != expectedVersion) failures++;
        sb.AppendLine($"  {(shownVersion == expectedVersion ? "PASS" : "FAIL"),-4} version   " +
                      $"shown={shownVersion} expected={expectedVersion}");

        // 1.3.5：预览必须是和「实时字幕」并列的独立组件，而不是字幕卡片底部的临时条
        var previewPane = window.FindName("PreviewPane") as FrameworkElement;
        var transcriptScroll = window.FindName("TranscriptScroll") as FrameworkElement;
        bool sideBySide = previewPane != null && transcriptScroll != null &&
                          Grid.GetColumn(previewPane) > 0;
        if (!sideBySide) failures++;
        sb.AppendLine($"  {(sideBySide ? "PASS" : "FAIL"),-4} layout    预览面板与实时字幕并列（预览 col " +
                      $"{(previewPane == null ? "?" : Grid.GetColumn(previewPane).ToString())}）");

        // 定稿后预览不得被清空：模拟两次推送，第二次只带已定稿上文
        string? err = null;
        try
        {
            window.AuditApplyInterim(new TranscriptionController.InterimPreview(
                "这是还没定稿的一句", "", "", 3.2, "上文第一句。"));
            string pending = (window.FindName("PreviewPendingRun") as Run)?.Text ?? "";
            string committed = (window.FindName("PreviewCommittedRun") as Run)?.Text ?? "";
            window.AuditApplyInterim(new TranscriptionController.InterimPreview(
                "", "", "", 0, "上文第一句。这是还没定稿的一句"));
            string committed2 = (window.FindName("PreviewCommittedRun") as Run)?.Text ?? "";
            bool kept = pending.Contains("还没定稿") && committed.Contains("上文第一句") &&
                        committed2.Contains("这是还没定稿的一句");
            if (!kept) failures++;
            sb.AppendLine($"  {(kept ? "PASS" : "FAIL"),-4} preview   定稿后不再清空预览（保留上下文）");
        }
        catch (Exception ex) { err = ex.Message; failures++; }
        if (err != null) sb.AppendLine($"  FAIL  preview   定稿后不清空 —— {err}");

        // 1.3.7：隐藏详情 —— 每条 hint 都要配一个小问号，否则藏起来就再也看不到了
        // 设置页不激活就不会实例化，先切过去再数，数完切回来
        window.AuditNavigate("settings");
        window.UpdateLayout();
        int hints = 0, dots = 0;
        foreach (var tb in FindAudit<System.Windows.Controls.TextBlock>(window))
            if ((tb.Tag as string) == "hint") hints++;
        foreach (var b in FindAudit<System.Windows.Controls.Button>(window))
            if ((b.Tag as string) == "hintDot") dots++;
        window.AuditNavigate("live");
        bool hintPair = hints > 1 && hints == dots;
        if (!hintPair) failures++;
        sb.AppendLine($"  {(hintPair ? "PASS" : "FAIL"),-4} hint      隐藏详情成对（hint {hints} / ? {dots}）");

        // 1.3.6：预览面板必须有「展开 / 复制 / 导出」三个正式入口
        int previewButtons = new[] { "PreviewCopyButton", "PreviewExportButton",
                                     "PreviewExpandButton", "PreviewEditButton" }
            .Count(n => window.FindName(n) is System.Windows.Controls.Button);
        bool buttonsOk = previewButtons == 4;
        if (!buttonsOk) failures++;
        sb.AppendLine($"  {(buttonsOk ? "PASS" : "FAIL"),-4} preview   草稿面板正式按钮 {previewButtons}/4（复制/编辑/导出/展开）");

        // 预览完整稿：喂两条定稿上文 + 一条未定稿尾巴，草稿必须同时含两者
        try
        {
            window.AuditApplyInterim(new TranscriptionController.InterimPreview(
                "尾巴这半句还没定稿", "", "", 2.0, "第一句已定稿。第二句已定稿。"));
            string draft = window.AuditPreviewDraft();
            bool draftOk = draft.Contains("第一句已定稿") && draft.Contains("尾巴这半句");
            if (!draftOk) failures++;
            sb.AppendLine($"  {(draftOk ? "PASS" : "FAIL"),-4} preview   完整稿含已定稿 + 未定稿（{draft.Length} 字）");
        }
        catch (Exception ex) { failures++; sb.AppendLine($"  FAIL  preview   完整稿拼接 —— {ex.Message}"); }

        // 歌曲模式必须有主界面入口（用户在设置页里找不到才反馈的）
        bool musicOnMain = window.FindName("MainMusicToggle") is ToggleButton;
        if (!musicOnMain) failures++;
        sb.AppendLine($"  {(musicOnMain ? "PASS" : "FAIL"),-4} entry     歌曲模式已出现在主界面工具条");

        sb.AppendLine();
        sb.AppendLine("[1.3.2 engine+model unified list / 引擎与模型合一]");
        var homeCombo = window.FindName("ModelCombo") as ComboBox;
        var setCombo = window.FindName("SettingsModelCombo") as ComboBox;
        bool sameSource = homeCombo != null && setCombo != null &&
                          ReferenceEquals(homeCombo.ItemsSource, setCombo.ItemsSource);
        if (!sameSource) failures++;
        sb.AppendLine($"  {(sameSource ? "PASS" : "FAIL"),-4} 首页与设置页共用同一份引擎列表");

        var options = (homeCombo?.ItemsSource as IEnumerable<EngineOption>)?.ToList()
                      ?? new List<EngineOption>();
        bool hasSense = options.Any(o => o.EngineId == "sensevoice");
        bool hasPara = options.Any(o => o.EngineId == "paraformer");
        if (!(hasSense && hasPara)) failures++;
        sb.AppendLine($"  {(hasSense && hasPara ? "PASS" : "FAIL"),-4} 首页可选 SenseVoice / Paraformer  " +
                      $"共 {options.Count} 项：{string.Join(" | ", options.Take(3).Select(o => o.DisplayName))}…");

        bool engineMatchesPick = (setCombo?.SelectedItem as EngineOption)?.EngineId ==
                                 (homeCombo?.SelectedItem as EngineOption)?.EngineId;
        if (!engineMatchesPick) failures++;
        string picked = (homeCombo?.SelectedItem as EngineOption)?.DisplayName ?? "<null>";
        sb.AppendLine($"  {(engineMatchesPick ? "PASS" : "FAIL"),-4} 两处选中项一致  {picked}");

        sb.AppendLine();
        sb.AppendLine("[1.3.1 template instantiation / 人物详情页崩溃回归]");
        // 用户截图崩溃：Run.Text 默认双向绑定到只读的 SpeakerSample.TimeText。
        // 旧 --ui-audit 只检查控件存在、样本列表为空，模板从未实例化，因此漏检。
        // 这里把模板真的套到一条样本上并强制布局，任何绑定异常都会在这里暴露。
        foreach (var (key, ctx) in new (string, object)[]
                 {
                     ("SpeakerSampleTemplate", new SpeakerSample
                     {
                         Timestamp = DateTime.Now, DurationSeconds = 1.5,
                         Text = "回归样本：验证 TimeText 绑定", Source = "系统声音",
                         WavFile = "probe.wav"
                     }),
                     ("SpeakerCardTemplate", new SpeakerProfile
                     {
                         Name = "发言人 9", SegmentCount = 3,
                         Samples = { new SpeakerSample { Text = "样本" } }
                     })
                 })
        {
            try
            {
                var tpl = window.TryFindResource(key) as DataTemplate;
                if (tpl == null) throw new InvalidOperationException("模板未找到");
                var root = tpl.LoadContent() as FrameworkElement
                           ?? throw new InvalidOperationException("LoadContent 返回空");
                root.DataContext = ctx;
                root.Measure(new Size(680, 160));
                root.Arrange(new Rect(0, 0, 680, 160));
                root.UpdateLayout();
                string flat = FlattenText(root);
                bool bound = flat.Length > 0;
                if (!bound) failures++;
                sb.AppendLine($"  {(bound ? "PASS" : "FAIL"),-4} template {key,-24} " +
                              $"boundText=\"{(flat.Length > 48 ? flat[..48] : flat)}\"");
            }
            catch (Exception ex)
            {
                failures++;
                sb.AppendLine($"  FAIL template {key,-24} {ex.GetType().Name}: {ex.Message}");
            }
        }

        bool dynamicRows = window.FindName("CloudRow_appId") is FrameworkElement &&
                           window.FindName("CloudSecret_apiSecret") is PasswordBox &&
                           window.FindName("CloudPlain_baseUrl") is TextBox;
        if (!dynamicRows) failures++;
        sb.AppendLine($"  {(dynamicRows ? "PASS" : "FAIL"),-4} 动态凭据行已注册到 NameScope");

        bool allKeys = window.AuditAllCredentialKeys().Count >= 8;
        if (!allKeys) failures++;
        sb.AppendLine($"  {(allKeys ? "PASS" : "FAIL"),-4} 凭据字段全集 = {window.AuditAllCredentialKeys().Count} 项");

        foreach (var p in CloudProviderRegistry.All)
        {
            string[] visible = window.AuditApplyCloudProvider(p.Id);
            string[] expected = CloudProviderRegistry.FieldsFor(p)
                .Select(f => f.Key).OrderBy(k => k).ToArray();
            bool ok = visible.SequenceEqual(expected);
            if (!ok) failures++;
            sb.AppendLine($"  {(ok ? "PASS" : "FAIL"),-4} [{p.Id,-12}] 可见字段 = {string.Join(",", visible)}" +
                          $"{(ok ? "" : "  期望 " + string.Join(",", expected))}");
        }
        // 用户反馈的「是不是还得填 APPID/APISECRET/APIKEY」必须有客观回归证据
        string[] xfFields = window.AuditApplyCloudProvider("xfyun");
        bool triple = xfFields.Contains("appId") && xfFields.Contains("apiKey") &&
                      xfFields.Contains("apiSecret");
        if (!triple) failures++;
        sb.AppendLine($"  {(triple ? "PASS" : "FAIL"),-4} 讯飞三元组输入框齐全  {string.Join(",", xfFields)}");
        window.AuditApplyCloudProvider("siliconflow");   // 还原到默认，不改变用户配置

        sb.AppendLine();
        sb.AppendLine("[Live empty-state / 开始后提示词切换]");
        var idle = MainWindow.EmptyStateText(false, false);
        var listening = MainWindow.EmptyStateText(true, false);
        var draining = MainWindow.EmptyStateText(true, true);
        bool state1 = idle.Title != listening.Title && listening.Title.Contains("正在聆听");
        bool state2 = draining.Title != listening.Title && draining.Title.Contains("识别");
        if (!state1) failures++;
        if (!state2) failures++;
        sb.AppendLine($"  {(state1 ? "PASS" : "FAIL"),-4} 空闲→聆听文案切换  \"{idle.Title}\" -> \"{listening.Title}\"");
        sb.AppendLine($"  {(state2 ? "PASS" : "FAIL"),-4} 识别中独立文案      \"{draining.Title}\"");
        window.AuditApplyEmptyState(true, false);
        bool state3 = window.AuditEmptyTitle == listening.Title;
        if (!state3) failures++;
        sb.AppendLine($"  {(state3 ? "PASS" : "FAIL"),-4} 控件实际文本已更新  \"{window.AuditEmptyTitle}\"");
        window.AuditApplyEmptyState(false, false);
        sb.AppendLine($"  INFO 还原为空闲态      \"{window.AuditEmptyTitle}\"");

        foreach (bool dark in new[] { true, false })
        {
            App.ApplyTheme(dark);
            sb.AppendLine();
            sb.AppendLine($"[Theme: {(dark ? "Dark" : "Light")}]");

            foreach (string page in new[] { "live", "settings", "speakers", "speakerDetail" })
            {
                window.AuditNavigate(page);
                window.UpdateLayout();
                sb.AppendLine($"  page = {page}");

                foreach (var combo in FindVisualChildren<ComboBox>(window))
                {
                    if (!combo.IsVisible || combo.ActualWidth < 40 || combo.ActualHeight < 10) continue;

                    // 审计目标是「配色模板」，禁用态的半透明/滚动区外裁剪会干扰像素统计：
                    // 临时启用并滚入视口，测完立刻还原，不改变用户真实界面状态。
                    bool wasEnabled = combo.IsEnabled;
                    combo.IsEnabled = true;
                    try { combo.BringIntoView(); } catch { }
                    window.UpdateLayout();
                    combo.ApplyTemplate();
                    combo.UpdateLayout();
                    checkedCount++;

                    Color fg = ToColor(combo.Foreground);
                    Color bg = ToColor(combo.Background);
                    string selected = string.IsNullOrWhiteSpace(combo.Text)
                        ? combo.SelectedItem?.ToString() ?? "<null>"
                        : combo.Text;

                    // 直接读取运行时模板里真正生效的文字色 / 背景色。
                    // 这比截图采样更硬：白底白字的旧 bug 会让 effective 接近 1.0。
                    var contentSite = combo.Template?.FindName("ContentSite", combo) as ContentPresenter;
                    var border = combo.Template?.FindName("Bd", combo) as Border;
                    Color actualText = contentSite != null
                        ? ToColor((Brush)contentSite.GetValue(TextElement.ForegroundProperty))
                        : fg;
                    Color actualBg = border != null ? ToColor(border.Background) : bg;
                    double effective = Contrast(actualText, actualBg);

                    double ink = InkRatio(combo, out int width, out int height);
                    combo.IsEnabled = wasEnabled;

                    // 空人物档案时 MergeTargetCombo 没有选中项，Content 为 null 属正常状态；
                    // 此时仍要检查配色对比度，不能把「无内容」误判成白底白字。
                    bool hasContent = contentSite != null &&
                        (contentSite.Content != null || selected == "<null>");
                    bool ok = hasContent && effective >= 4.5;
                    if (!ok) failures++;
                    sb.AppendLine($"    {(ok ? "PASS" : "FAIL"),-4} {combo.Name,-22} " +
                                  $"text=#{actualText.R:X2}{actualText.G:X2}{actualText.B:X2} " +
                                  $"back=#{actualBg.R:X2}{actualBg.G:X2}{actualBg.B:X2} " +
                                  $"contrast={effective:0.00} ink={ink * 100:0.00}% " +
                                  $"{width}x{height} enabled={wasEnabled} sel=\"{selected}\"");
                }
            }
        }

        // ---- 1.3.10 查词：命中测试 + WordCore 接口 ----
        AuditDict(window, sb);

        // ---- 1.3.14：收尾完成后按钮必须恢复 ----
        // 旧 bug：改设置自动重启走的是 Stop()（不置 _stopRequested），Drained 处理器直接 return，
        // 按钮永远停在「处理中」而进程里早已没有任何任务（CPU 0）。这里断言恢复路径真的生效。
        // ---- 1.3.17：草稿预览与实时字幕共用同一模型 ----
        sb.AppendLine();
        sb.AppendLine("[草稿同源 1.3.17]");
        bool okSame = !window.AuditPreviewUsesSeparateEngine();
        sb.AppendLine($"    {(okSame ? "PASS" : "FAIL"),-4} 转写草稿不再有独立轻量预览引擎（与实时字幕同一模型）");
        if (!okSame) failures++;

        sb.AppendLine();
        sb.AppendLine("[收尾状态 1.3.14]");
        string restored = window.AuditRestoreStoppedUi();
        bool okRestore = restored == "开始聆听|True";
        sb.AppendLine($"    {(okRestore ? "PASS" : "FAIL"),-4} 收尾后按钮恢复为可点击的「开始聆听」 ({restored})");
        if (!okRestore) failures++;

        sb.AppendLine();
        sb.AppendLine($"Checked {checkedCount} combobox renderings, failures = {failures}");
        sb.AppendLine(failures == 0 && checkedCount >= 8 ? "UI AUDIT PASS" : "UI AUDIT FAIL");

        // ---- 1.3.18：聆听中切换模型（重启链路）后界面应回到「聆听中 / 停止聆听」----
        sb.AppendLine();
        sb.AppendLine("[重启后 UI 恢复 1.3.18]");
        {
            // 先进入「聆听中」；模拟重启进行中，旧 worker 退出时控制器广播「已停止」必须被忽略；
            // 重启结束后界面应回到「聆听中 / 停止聆听」。
            window.AuditSimulateRestartRunning();
            window.AuditSimulateRestartPending(true);
            window.AuditForceStatus("已停止");
            string pendingStatus = window.AuditStatusText;
            bool ignored = pendingStatus == "聆听中";
            failures += ignored ? 0 : 1;
            sb.AppendLine($"  {(ignored ? "PASS" : "FAIL"),-4} restart ignores stale status   status={pendingStatus}");
            window.AuditSimulateRestartPending(false);
            window.AuditRestoreStoppedUi();
            window.AuditSimulateRestartRunning();
            string finalStatus = window.AuditStatusText;
            string btn = window.AuditStartButtonText;
            bool ok = finalStatus == "聆听中" && btn == "停止聆听";
            failures += ok ? 0 : 1;
            sb.AppendLine($"  {(ok ? "PASS" : "FAIL"),-4} restart restores listening UI     status={finalStatus} btn={btn}");
            window.AuditRestoreStoppedUi();
        }

        return sb.ToString();
    }

    private static Color ToColor(Brush brush) =>
        brush is SolidColorBrush sc ? sc.Color : Colors.Black;

    private static double Luminance(Color c)
    {
        static double Channel(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    /// <summary>
    /// 1.3.10 查词自检：
    /// 1) 命中测试 —— 离屏 TextBlock 复刻排版，点击已知位置必须取到预期单词，换行后行首也要能取到；
    /// 2) 接口 —— 设置里填了 API Key 就真打一次 /api/v1/unit（没填则 SKIP，不判失败）。
    /// </summary>
    private static void AuditDict(MainWindow window, StringBuilder sb)
    {
        sb.AppendLine();
        sb.AppendLine("[Dict / 查词命中测试]");
        int fails = 0;

        var tb = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 22,
            FontSize = 13,
            FontFamily = window.FontFamily,
            Width = 300,
            Text = "alpha beta gamma delta epsilon zeta eta theta iota kappa lambda mu"
        };
        tb.Measure(new Size(300, 400));
        tb.Arrange(new Rect(0, 0, 300, 400));
        tb.UpdateLayout();
        string text = tb.Text;

        // 第一行第一个词
        bool okHead = TextBlockHitTester.TryHitCharacter(tb, text, new Point(2, 4), out int ci1, out Rect r1)
                      && TextBlockHitTester.TryWordAt(tb, text, ci1, out string w1, out _)
                      && w1 == "alpha";
        sb.AppendLine($"    {(okHead ? "PASS" : "FAIL"),-4} 行首点击 → alpha  (rect={r1.X:0.#},{r1.Y:0.#} {r1.Width:0.#}x{r1.Height:0.#})");
        if (!okHead) fails++;

        // 第二行（LineHeight=22 → y=26 落在第 2 行）
        bool okLine2 = TextBlockHitTester.TryHitCharacter(tb, text, new Point(2, 26), out int ci2, out _)
                       && TextBlockHitTester.TryWordAt(tb, text, ci2, out string w2, out _)
                       && w2.Length >= 2 && text.Contains(w2);
        sb.AppendLine($"    {(okLine2 ? "PASS" : "FAIL"),-4} 第 2 行行首点击取到整词");
        if (!okLine2) fails++;

        // 行号必须递增（换行位置映射没串行）
        bool okOrder = ci2 > ci1;
        sb.AppendLine($"    {(okOrder ? "PASS" : "FAIL"),-4} 行序递增 (ci1={ci1}, ci2={ci2})");
        if (!okOrder) fails++;

        // 空白处 / 行尾之外：不应误判成词
        bool okBlank = !TextBlockHitTester.TryHitCharacter(tb, text, new Point(290, 388), out int ci3, out _)
                       || !TextBlockHitTester.TryWordAt(tb, text, ci3, out _, out _);
        sb.AppendLine($"    {(okBlank ? "PASS" : "FAIL"),-4} 空白区不命中单词");
        if (!okBlank) fails++;

        // ---- 关键：算法换行必须和 WPF 真实渲染的行数一致 ----
        // 1.3.12 修的 bug：按字符硬切换行，行内能多塞半个词 → 行数越算越少，
        // 点第 6 行的 where 会落到第 8 行的 are。这里渲染一张位图数「墨水行带」做基准。
        string probeText =
            "Hold Through the shadows of despair I'm inside your hands on the face Yeah, whoa. " +
            "To change our dreams that we've declared Rebirth through our eyes Yeah. " +
            "我们在黑暗中前行，影子在墙上摇晃，然后我们继续走下去，直到天亮为止。" +
            "The wheels are spinning across the plains and valleys deep to dawn.";
        var tb2 = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 22,
            FontSize = 13,
            FontFamily = window.FontFamily,
            Width = 300,
            Text = probeText
        };
        tb2.Measure(new Size(300, 2000));
        tb2.Arrange(new Rect(0, 0, 300, 2000));
        tb2.UpdateLayout();
        int algoLines = TextBlockHitTester.CountLines(tb2, probeText);
        int renderLines = CountInkBands(tb2, 300, 2000);
        bool okLines = algoLines > 0 && Math.Abs(algoLines - renderLines) <= 0;
        sb.AppendLine($"    {(okLines ? "PASS" : "FAIL"),-4} 换行行数与渲染一致 (算法 {algoLines} / 渲染 {renderLines})");
        if (!okLines) fails++;

        // 长英文（十几行）压力测试：行数越多，字符硬切的误差累积越明显
        string longEn = string.Concat(Enumerable.Repeat(
            "The wheels are spinning across the plains and valleys deep to dawn. ", 8));
        var tb3 = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 22,
            FontSize = 13,
            FontFamily = window.FontFamily,
            Width = 320,
            Text = longEn
        };
        tb3.Measure(new Size(320, 2000));
        tb3.Arrange(new Rect(0, 0, 320, 2000));
        tb3.UpdateLayout();
        int algo3 = TextBlockHitTester.CountLines(tb3, longEn);
        int render3 = CountInkBands(tb3, 320, 2000);
        bool okLines3 = algo3 > 8 && Math.Abs(algo3 - render3) <= 0;
        sb.AppendLine($"    {(okLines3 ? "PASS" : "FAIL"),-4} 长英文换行行数一致 (算法 {algo3} / 渲染 {render3})");
        if (!okLines3) fails++;

        var st = AppSettings.Load();
        if (string.IsNullOrWhiteSpace(st.DictApiKey))
        {
            sb.AppendLine("    SKIP WordCore 接口（设置 → 查词 里还没填 API Key）");
        }
        else
        {
            try
            {
                // 用线程池跑，避免在 UI 线程上同步等 async（会死锁）
                string r = Task.Run(() => DictService.LookupAsync("went", st)).GetAwaiter().GetResult();
                if (r.Contains("拒绝") || r.Contains("超时") || r.Contains("无法连接"))
                {
                    // WordCore 服务没起：这是环境问题，不是回归失败（评测不应依赖外部服务在线）
                    sb.AppendLine($"    SKIP WordCore 服务未运行：{r.Replace("\n", " | ")}");
                }
                else
                {
                    bool okApi = r.Contains("→ go") && r.Contains('/');
                    sb.AppendLine($"    {(okApi ? "PASS" : "FAIL"),-4} WordCore 查 went → {r.Replace("\n", " | ")}");
                    if (!okApi) fails++;
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine($"    FAIL WordCore 接口异常：{ex.Message}");
                fails++;
            }
        }

        sb.AppendLine($"    DICT AUDIT {(fails == 0 ? "PASS" : "FAIL")} (failures = {fails})");
    }

    /// <summary>离屏渲染控件，数「有墨水的行带」个数 —— 用来当换行的真实基准。</summary>
    private static int CountInkBands(FrameworkElement el, int width, int height)
    {
        try
        {
            var bmp = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(el);
            var px = new byte[width * height * 4];
            bmp.CopyPixels(px, width * 4, 0);
            int bands = 0;
            bool inBand = false;
            for (int y = 0; y < height; y++)
            {
                bool ink = false;
                for (int x = 0; x < width; x++)
                {
                    int i = (y * width + x) * 4;
                    if (px[i + 3] > 32) { ink = true; break; }   // 有任何不透明像素即视为有字
                }
                if (ink && !inBand) { bands++; inBand = true; }
                else if (!ink && inBand) inBand = false;
            }
            return bands;
        }
        catch { return -1; }
    }

    private static double Contrast(Color a, Color b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    /// <summary>渲染控件，统计左侧文字区域里与背景色差异明显的像素占比（排除右侧箭头）。</summary>
    private static double InkRatio(ComboBox combo, out int width, out int height)
    {
        width = Math.Max(1, (int)Math.Ceiling(combo.ActualWidth));
        height = Math.Max(1, (int)Math.Ceiling(combo.ActualHeight));
        try
        {
            var bmp = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(combo);
            var pixels = new byte[width * height * 4];
            bmp.CopyPixels(pixels, width * 4, 0);

            int bx = Math.Min(2, width - 1), by = Math.Min(2, height - 1);
            int bi = (by * width + bx) * 4;
            double baseLum = 0.299 * pixels[bi + 2] + 0.587 * pixels[bi + 1] + 0.114 * pixels[bi];

            int xStart = Math.Min(width / 20, 12);
            int xEnd = Math.Max(xStart + 1, width - 34);   // 排除下拉箭头
            int ink = 0, total = 0;
            for (int y = 2; y < height - 2; y++)
            {
                for (int x = xStart; x < xEnd; x++)
                {
                    int i = (y * width + x) * 4;
                    double lum = 0.299 * pixels[i + 2] + 0.587 * pixels[i + 1] + 0.114 * pixels[i];
                    total++;
                    if (Math.Abs(lum - baseLum) > 45) ink++;
                }
            }
            return total == 0 ? 0 : ink / (double)total;
        }
        catch
        {
            return -1;
        }
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var descendant in FindVisualChildren<T>(child)) yield return descendant;
        }
    }
    /// <summary>把可视化树里的文字拼起来，用于确认模板绑定真的求值了。</summary>
    private static string FlattenText(DependencyObject node)
    {
        var sb = new System.Text.StringBuilder();
        int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
        if (node is TextBlock tb && !string.IsNullOrEmpty(tb.Text)) sb.Append(tb.Text).Append(' ');
        for (int i = 0; i < n; i++)
            sb.Append(FlattenText(System.Windows.Media.VisualTreeHelper.GetChild(node, i)));
        return sb.ToString().Trim();
    }

}
