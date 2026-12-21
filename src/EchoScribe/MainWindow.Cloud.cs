using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using EchoScribe.Models;
using EchoScribe.Services;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using TextBox = System.Windows.Controls.TextBox;
using ToggleButton = System.Windows.Controls.Primitives.ToggleButton;

namespace EchoScribe;

/// <summary>
/// 1.3.0 设置页逻辑：本地引擎 / 歌曲模式 + 多服务商动态凭据输入框。
/// 凭据字段不再写死成「一个 API Key」——每家服务商在 CloudProviderRegistry 里
/// 声明自己需要什么，这里按声明生成行并只显示相关项。
/// </summary>
public partial class MainWindow
{
    private sealed class CloudFieldRow
    {
        public required Grid Root;
        public required TextBlock Label;
        public required TextBox Plain;
        public required PasswordBox Secret;
        public required ToggleButton Reveal;
        public required TextBlock Hint;
        public required bool IsSecret;
    }

    private readonly Dictionary<string, CloudFieldRow> _cloudRows = new();
    private bool _buildingCloudUi;

    private void InitCloudUi()
    {
        _buildingCloudUi = true;
        try
        {
            CloudProviderCombo.Items.Clear();
            foreach (var p in CloudProviderRegistry.All)
            {
                CloudProviderCombo.Items.Add(new ComboBoxItem
                {
                    Content = p.Name,
                    Tag = p.Id,
                    ToolTip = p.Summary
                });
            }
            BuildCloudFieldRows();
            LoadCloudCredentialsIntoUi(_settings);
            ApplyCloudProvider(_settings.CloudProvider);
        }
        finally
        {
            _buildingCloudUi = false;
        }
    }

    private void BuildCloudFieldRows()
    {
        CloudFieldsPanel.Children.Clear();
        _cloudRows.Clear();

        foreach (var field in CloudProviderRegistry.AllFields)
        {
            var root = new Grid
            {
                Name = "CloudRow_" + field.Key,
                Margin = new Thickness(0, 0, 0, 8),
                Visibility = Visibility.Collapsed
            };
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var label = new TextBlock
            {
                Name = "CloudLabel_" + field.Key,
                Text = field.Label,
                VerticalAlignment = VerticalAlignment.Center
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            Grid.SetRow(label, 0);
            Grid.SetColumn(label, 0);

            var plain = new TextBox
            {
                Name = "CloudPlain_" + field.Key,
                Height = 32,
                Visibility = field.Secret ? Visibility.Collapsed : Visibility.Visible
            };
            Grid.SetRow(plain, 0);
            Grid.SetColumn(plain, 1);

            var secret = new PasswordBox
            {
                Name = "CloudSecret_" + field.Key,
                Height = 32,
                Visibility = field.Secret ? Visibility.Visible : Visibility.Collapsed
            };
            Grid.SetRow(secret, 0);
            Grid.SetColumn(secret, 1);

            var reveal = new ToggleButton
            {
                Name = "CloudReveal_" + field.Key,
                Content = "显示",
                Margin = new Thickness(6, 0, 0, 0),
                Visibility = field.Secret ? Visibility.Visible : Visibility.Collapsed
            };
            Grid.SetRow(reveal, 0);
            Grid.SetColumn(reveal, 2);

            var hint = new TextBlock
            {
                Name = "CloudHint_" + field.Key,
                Text = field.Hint,
                FontSize = 10,
                Margin = new Thickness(0, 3, 0, 0),
                TextWrapping = TextWrapping.Wrap
            };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            Grid.SetRow(hint, 1);
            Grid.SetColumn(hint, 1);

            var row = new CloudFieldRow
            {
                Root = root, Label = label, Plain = plain, Secret = secret,
                Reveal = reveal, Hint = hint, IsSecret = field.Secret
            };

            // 明文 / 密文双向同步：点「显示」把 Password 拷进 TextBox，再点回来拷回去。
            reveal.Checked += (_, _) =>
            {
                plain.Text = secret.Password;
                plain.Visibility = Visibility.Visible;
                secret.Visibility = Visibility.Collapsed;
            };
            reveal.Unchecked += (_, _) =>
            {
                secret.Password = plain.Text;
                secret.Visibility = Visibility.Visible;
                plain.Visibility = Visibility.Collapsed;
            };

            root.Children.Add(label);
            root.Children.Add(plain);
            root.Children.Add(secret);
            root.Children.Add(reveal);
            root.Children.Add(hint);
            CloudFieldsPanel.Children.Add(root);
            _cloudRows[field.Key] = row;

            // 注册到窗口 NameScope，让 --ui-audit 能用 FindName 核对这些动态控件。
            foreach (FrameworkElement fe in new FrameworkElement[] { root, label, plain, secret, reveal, hint })
            {
                try { RegisterName(fe.Name, fe); } catch { /* 重名时忽略 */ }
            }
        }
    }

    private void LoadCloudCredentialsIntoUi(AppSettings s)
    {
        foreach (var field in CloudProviderRegistry.AllFields)
        {
            if (!_cloudRows.TryGetValue(field.Key, out var row)) continue;
            string value = CloudCredentials.Get(s, field.Key);
            row.Secret.Password = value;
            row.Plain.Text = value;
        }
    }

    private void CollectCloudCredentials(AppSettings s)
    {
        foreach (var field in CloudProviderRegistry.AllFields)
        {
            if (!_cloudRows.TryGetValue(field.Key, out var row)) continue;
            string value;
            if (!row.IsSecret) value = row.Plain.Text;
            else value = row.Reveal.IsChecked == true ? row.Plain.Text : row.Secret.Password;
            CloudCredentials.Set(s, field.Key, value.Trim());
        }
    }

    private void CollectEngineSettings(AppSettings s)
    {
        if (ModelCombo.SelectedItem is EngineOption opt)
        {
            s.LocalEngine = opt.EngineId;
            if (opt.IsWhisper && opt.Ready) s.ModelFile = opt.ModelFile;
        }
        s.MusicVocalSeparation = MusicModeToggle.IsChecked == true;
        s.MusicRelaxVad = true;
        s.SeparationModel = (SeparationCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "auto";
        s.SpeakerDiarizationInMusic = MusicDiarizationToggle.IsChecked == true;
        s.SemanticSegmentation = SemanticSegmentationToggle.IsChecked == true;
    }

    private void ApplyCloudProvider(string providerId)
    {
        var p = CloudProviderRegistry.Get(providerId);
        var wanted = CloudProviderRegistry.FieldsFor(p).Select(f => f.Key).ToHashSet();
        foreach (var (key, row) in _cloudRows)
            row.Root.Visibility = wanted.Contains(key) ? Visibility.Visible : Visibility.Collapsed;

        CloudProviderInfoText.Text = p.Summary;
        CloudProviderQuotaText.Text = "免费额度：" + p.FreeQuota;
        CloudProviderMusicText.Text = "音乐/歌曲：" + p.MusicNote;
        CloudProviderUrlText.Text = "控制台：" + p.ConsoleUrl + "　│　默认模型：" + p.DefaultModel +
            (p.KnownModels.Length > 0
                ? "\n可用模型：" + string.Join(" / ", p.KnownModels) +
                  "（留空即用默认；填错会自动回退并提示）"
                : "");
        CloudTestResultText.Text = "";
    }

    private void CloudProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_buildingCloudUi || _initializing) return;
        string id = (CloudProviderCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "siliconflow";
        ApplyCloudProvider(id);
    }

    private void SeparationCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        _settings.SeparationModel = (SeparationCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "auto";
        _settings.Save();
        DetailText.Text = _settings.SeparationModel switch
        {
            "spleeter" => "人声分离改用 Spleeter：速度快约 10 倍，但伴奏残留更多",
            "uvr" => "人声分离强制使用 UVR MDX-Net：剥离更干净，速度较慢",
            _ => "人声分离自动选择：有 UVR 就用 UVR，否则用 Spleeter"
        };
    }

    private void SemanticSegmentationToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _settings.SemanticSegmentation = SemanticSegmentationToggle.IsChecked == true;
        _settings.Save();
        DetailText.Text = _settings.SemanticSegmentation
            ? "语义断句已开启：等标点出现再断句，不会在字中间切开"
            : "已退回停顿断句：静音到设定值就切，可能出现半句";
    }

    private void ContentSegToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _settings.ContentDrivenSegmentation = ContentSegToggle.IsChecked == true;
        _settings.Save();
        DetailText.Text = _settings.ContentDrivenSegmentation
            ? "意群断句已开启：停顿后先攒到句末标点再切；运行中生效需重启识别链路"
            : "已退回「停顿即切」：静音到设定值就落一条，英文易被拦腰截断";
        // 运行中改断句策略需要重建主循环的策略（重启链路，草稿保留）
        if (_controller.IsRunning || _restartPendingDetail != null)
            _ = RestartForSettingChangeAsync("意群断句");
    }

    private void MusicDiarizationToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _settings.SpeakerDiarizationInMusic = MusicDiarizationToggle.IsChecked == true;
        _settings.Save();
        DetailText.Text = _settings.SpeakerDiarizationInMusic
            ? "歌曲模式将照常做说话人分离（唱歌声纹不可靠，可能出现多个人物）"
            : "歌曲模式已关闭说话人分离：同一首歌不会再切出十几个「发言人」";
    }

    private async void MusicModeToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        bool on = MusicModeToggle.IsChecked == true;
        _settings.MusicVocalSeparation = on;
        MainMusicToggle.IsChecked = on;      // 两处开关永远同步
        _settings.Save();
        UpdateEngineUi();

        // 1.3.6：运行中切换立即生效，不必等下一轮
        await _controller.ApplyMusicModeAsync(on);

        DetailText.Text = on
            ? "歌曲模式已开启：人声分离前置（本段起生效）"
            : "歌曲模式已关闭：本轮立即按原音频识别";
    }

    /// <summary>按当前所选引擎刷新说明、模型下拉可用性与模型状态文本。</summary>
    public void UpdateEngineUi()
    {
        var opt = ModelCombo.SelectedItem as EngineOption
                  ?? ModelManager.FindEngine(LocalAsrFactory.EffectiveEngine(_settings), _settings.ModelFile);
        if (opt != null)
        {
            var info = ModelManager.LocalEngines.FirstOrDefault(x => x.Id == opt.EngineId);
            string head = info.Id == null ? "Whisper.cpp（多语种）" : info.Name;
            EngineInfoText.Text = $"{head}　—　{opt.Note}";
        }

        // 两个下拉都保持可用：未下载的项也能选（用户抱怨「首页选不到 SenseVoice」），
        // 选中后会弹出下载确认，而不是把它藏起来。
        SettingsModelCombo.IsEnabled = true;
        DownloadModelButton.IsEnabled = opt == null || !opt.Ready;

        string sepReady = ModelManager.UvrReady
            ? $"人声分离模型：UVR MDX-Net 已就绪（{ModelManager.UvrModelFileName}）"
            : ModelManager.SpleeterReady
                ? "人声分离模型：仅 Spleeter 可用（伴奏残留较多，建议补装 UVR）"
                : "人声分离模型：未安装，歌曲模式会自动降级为原音频识别";
        SeparatorStatusText.Text = sepReady + " · 开启歌曲模式后生效";
    }

    private async void CloudTestButton_Click(object sender, RoutedEventArgs e)
    {
        var s = CollectSettingsFromUi();
        s.Save();
        CloudTestButton.IsEnabled = false;
        CloudTestResultText.Text = "正在测试…";
        try
        {
            var (ok, message) = await CloudAsrEngine.TestConnectionAsync(s, CancellationToken.None);
            CloudTestResultText.Text = (ok ? "✔ " : "✘ ") + message;
        }
        catch (Exception ex)
        {
            CloudTestResultText.Text = "✘ " + CloudCredentials.Sanitize(ex.Message, s);
        }
        finally
        {
            CloudTestButton.IsEnabled = true;
        }
    }

    private void CloudConsoleButton_Click(object sender, RoutedEventArgs e)
    {
        string id = (CloudProviderCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "siliconflow";
        string url = CloudProviderRegistry.Get(id).ConsoleUrl;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            CloudTestResultText.Text = "请在浏览器打开：" + url;
        }
    }

    // ---- 给 --ui-audit 的只读探针 ----

    /// <summary>切换服务商并返回当前真正可见的凭据字段 key（用于回归「输入框不全」）。</summary>
    public string[] AuditApplyCloudProvider(string providerId)
    {
        SelectComboByTag(CloudProviderCombo, providerId);
        ApplyCloudProvider(providerId);
        return _cloudRows.Where(kv => kv.Value.Root.Visibility == Visibility.Visible)
                         .Select(kv => kv.Key).OrderBy(k => k).ToArray();
    }

    public IReadOnlyList<string> AuditAllCredentialKeys() =>
        CloudProviderRegistry.AllFields.Select(f => f.Key).OrderBy(k => k).ToArray();
}
