using System;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Clipboard = System.Windows.Clipboard;
using MessageBox = System.Windows.MessageBox;

namespace EchoScribe;

/// <summary>
/// 预览完整稿窗口（1.3.6）。
///
/// 为什么单独做一个窗口而不是把面板做大：
///   面板是「边听边看」用的，字要粗、要跟着滚；
///   这里是「停下来校读 / 复制 / 导出」用的，要能选中、能滚到最上面、能全文检索。
///   两种用途对排版要求相反，挤在一个控件里两边都不好用。
///
/// 窗口是模态的，但识别还在后台跑：内部起一个 1.5 秒的定时器向主窗口拉最新全文，
/// 除非用户已经开始手动改选（IsReadOnly 也不影响它，只看滚动位置）。
/// </summary>
public partial class PreviewWindow : Window
{
    private readonly Func<string>? _provider;
    private readonly DispatcherTimer? _timer;
    private string _lastText;

    /// <summary>导出成功后的文件路径（主窗口拿来提示）。</summary>
    public string? SavedPath { get; private set; }

    public PreviewWindow(string text) : this(text, null) { }

    public PreviewWindow(string text, Func<string>? provider)
    {
        InitializeComponent();
        _lastText = text ?? "";
        _provider = provider;
        DraftBox.Text = _lastText;
        UpdateStats();

        if (_provider != null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            _timer.Tick += (_, _) => PullLatest();
            _timer.Start();
            Closed += (_, _) => _timer.Stop();
        }
    }

    private void PullLatest()
    {
        string latest = _provider?.Invoke() ?? "";
        if (latest == _lastText) return;
        _lastText = latest;

        // 保持滚动位置：用户正在看中间某段时，别因为刷新把他弹回顶部/底部
        double offset = DraftBox.VerticalOffset;
        DraftBox.Text = latest;
        UpdateStats();
        DraftBox.ScrollToVerticalOffset(offset);
    }

    private void UpdateStats()
    {
        int chars = _lastText.Length;
        int lines = 0;
        foreach (char c in _lastText) if (c == '\n') lines++;
        StatsText.Text = $"{chars:N0} 字" + (lines > 0 ? $" · {lines + 1:N0} 行" : "");
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (_provider != null) { _lastText = ""; PullLatest(); }
        HintText.Text = $"已刷新 · {DateTime.Now:HH:mm:ss}";
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_lastText.Length == 0) return;
        try
        {
            Clipboard.SetText(_lastText);
            HintText.Text = $"已复制 {_lastText.Length:N0} 字到剪贴板";
        }
        catch (Exception ex) { HintText.Text = $"复制失败：{ex.Message}"; }
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_lastText.Length == 0) return;

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出预览完整稿",
            Filter = "文本文件 (*.txt)|*.txt|Markdown (*.md)|*.md",
            FileName = $"EchoScribe-预览-{DateTime.Now:yyyyMMdd-HHmm}.txt"
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("# 回声听写 EchoScribe 预览完整稿");
            sb.AppendLine($"# 导出时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"# 字数：{_lastText.Length}");
            sb.AppendLine();
            sb.AppendLine(_lastText);
            File.WriteAllText(dialog.FileName, sb.ToString(), Encoding.UTF8);

            SavedPath = dialog.FileName;
            HintText.Text = $"已导出：{dialog.FileName}";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"导出失败：{ex.Message}", "回声听写",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
