using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using EchoScribe.Services;
using EchoScribe.Utils;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace EchoScribe;

/// <summary>
/// 「转写草稿」点击查词（1.3.10）。
///
/// 草稿区是一个 TextBlock + 两个 Run（已定稿/识别中），没有现成的字符命中测试，
/// 所以走 <see cref="TextBlockHitTester"/> 复刻排版把点击点映射成字符 → 取所在英文单词 →
/// 异步调 WordCore 开放 API，在词的**下方（放不下就到上方）**弹一个小卡片。
/// 查词开关/地址/Key 都在设置页「查词」卡片里。
/// </summary>
public partial class MainWindow
{
    private Popup? _dictPopup;
    private TextBlock? _dictHead;
    private TextBlock? _dictBody;
    private DispatcherTimer? _dictCloseTimer;
    private Rect _dictLastRect;
    private int _dictSeq;

    // ---------------- 点击草稿 ----------------

    private void PreviewText_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_settings.DictEnabled || _previewEditing || PreviewText == null) return;
        if (e.ClickCount != 1) return;               // 双击留给「展开完整稿」
        string full = (PreviewCommittedRun?.Text ?? "") + (PreviewPendingRun?.Text ?? "");
        if (full.Length == 0) return;

        Point p = e.GetPosition(PreviewText);
        if (!TextBlockHitTester.TryHitCharacter(PreviewText, full, p, out int ci, out _)) return;
        if (!TextBlockHitTester.TryWordAt(PreviewText, full, ci, out string word, out Rect wordRect)) return;

        ShowDictPopup(word, wordRect);
        e.Handled = true;   // 别让双击「展开」等上层手势跟着触发
    }

    // ---------------- 弹窗 ----------------

    private void EnsureDictPopup()
    {
        if (_dictPopup != null) return;

        _dictHead = new TextBlock
        {
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        _dictHead.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        _dictBody = new TextBlock
        {
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        };
        _dictBody.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        var panel = new StackPanel();
        panel.Children.Add(_dictHead);
        panel.Children.Add(_dictBody);

        var border = new Border
        {
            Padding = new Thickness(12, 9, 12, 10),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            MaxWidth = 420,
            Child = panel,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 14, ShadowDepth = 2, Opacity = 0.28
            }
        };
        border.SetResourceReference(Border.BackgroundProperty, "CardBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "CardBorderBrush");

        _dictPopup = new Popup
        {
            Child = border,
            AllowsTransparency = true,
            StaysOpen = false,           // 点别处自动关
            PlacementTarget = PreviewText,
            Placement = PlacementMode.Relative
        };
        _dictPopup.Closed += (_, _) => _dictCloseTimer?.Stop();

        _dictCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
        _dictCloseTimer.Tick += (_, _) =>
        {
            _dictCloseTimer?.Stop();
            if (_dictPopup != null) _dictPopup.IsOpen = false;
        };
    }

    private void ShowDictPopup(string word, Rect wordRect)
    {
        EnsureDictPopup();
        if (_dictPopup == null || _dictHead == null || _dictBody == null) return;

        _dictHead.Text = word + " …";
        _dictBody.Text = "查询中…";
        _dictBody.Visibility = Visibility.Visible;
        _dictLastRect = wordRect;

        _dictPopup.IsOpen = true;
        PositionDictPopup();

        _dictCloseTimer?.Stop();
        _dictCloseTimer?.Start();

        int seq = ++_dictSeq;
        _ = UpdateDictAsync(word, seq);
    }

    private async Task UpdateDictAsync(string word, int seq)
    {
        string text = await DictService.LookupAsync(word, _settings);
        if (seq != _dictSeq) return;                  // 期间点了别的词，丢弃旧结果
        if (_dictHead == null || _dictBody == null) return;

        int nl = text.IndexOf('\n');
        _dictHead.Text = nl < 0 ? text : text[..nl];
        string body = nl < 0 ? "" : text[(nl + 1)..];
        _dictBody.Text = body;
        _dictBody.Visibility = body.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (_dictPopup?.IsOpen == true) PositionDictPopup();
    }

    /// <summary>优先贴在词下方；下方放不下就翻到词上方（都放不下则贴可见区底边）。</summary>
    private void PositionDictPopup()
    {
        if (_dictPopup?.Child is not FrameworkElement child) return;

        child.Measure(new Size(420, double.PositiveInfinity));
        double h = child.DesiredSize.Height;
        if (double.IsNaN(h) || h <= 0) h = 64;

        double visibleBottom = PreviewScroll != null
            ? PreviewScroll.VerticalOffset + PreviewScroll.ViewportHeight
            : double.MaxValue;
        double visibleTop = PreviewScroll?.VerticalOffset ?? 0;

        double y;
        if (_dictLastRect.Bottom + 6 + h <= visibleBottom)
            y = _dictLastRect.Bottom + 6;              // 下方
        else if (_dictLastRect.Top - 6 - h >= visibleTop)
            y = _dictLastRect.Top - 6 - h;             // 上方
        else
            y = Math.Max(visibleTop, visibleBottom - h - 4);

        _dictPopup.HorizontalOffset = Math.Max(0, Math.Min(_dictLastRect.X, 420));
        _dictPopup.VerticalOffset = y;
    }

    private void CloseDictPopup()
    {
        if (_dictPopup?.IsOpen == true) _dictPopup.IsOpen = false;
        _dictCloseTimer?.Stop();
        _dictSeq++;                                   // 让在途结果失效
    }

    // ---------------- 设置页 ----------------

    /// <summary>草稿实时预览开关（1.3.11）：关掉 = 草稿只显示正式引擎的定稿结果。</summary>
    private void InterimPreviewToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        bool on = InterimPreviewToggle.IsChecked == true;
        _settings.ShowInterimPreview = on;
        _settings.Save();
        _ = RestartForSettingChangeAsync(on ? "草稿实时预览（开）" : "草稿实时预览（关）");
    }

    private void DictToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _settings.DictEnabled = DictToggle.IsChecked == true;
        _settings.DictUrl = (DictUrlBox.Text ?? "").Trim();
        _settings.DictApiKey = (DictKeyBox.Text ?? "").Trim();
        _settings.Save();
        if (!_settings.DictEnabled)
        {
            CloseDictPopup();
            DictTestText.Text = "已关闭：点击草稿里的英文单词不再查词";
        }
    }

    private async void DictTestButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.DictUrl = (DictUrlBox.Text ?? "").Trim();
        _settings.DictApiKey = (DictKeyBox.Text ?? "").Trim();
        _settings.Save();
        DictTestText.Text = "查询中…";
        string text = await DictService.LookupAsync("abandon", _settings);
        DictTestText.Text = text.Replace("\n", "  ");
    }
}
