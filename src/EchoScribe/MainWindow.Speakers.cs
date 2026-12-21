using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EchoScribe.Models;
using EchoScribe.Services;
using Microsoft.Win32;
using ComboBox = System.Windows.Controls.ComboBox;
using Button = System.Windows.Controls.Button;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using Path = System.IO.Path;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using WpfMessageBox = System.Windows.MessageBox;

namespace EchoScribe;

/// <summary>
/// 「人物」页的逻辑拆分文件：声纹档案列表、详情页、样本播放、
/// 命名 / 头像 / 合并 / 按样本拆分，以及字幕里发言人标签的联动。
/// </summary>
public partial class MainWindow
{
    private readonly ObservableCollection<SpeakerProfile> _speakerItems = new();
    private readonly ObservableCollection<SpeakerSample> _speakerSamples = new();
    private readonly MediaPlayer _samplePlayer = new();
    private SpeakerProfile? _currentSpeaker;
    private bool _speakerUiReady;
    private bool _speakerInitializing;

    private sealed record ColorOption(string Label, string Hex);

    private static readonly ColorOption[] ColorOptions =
    {
        new("蓝色", "#5B8CFF"), new("珊瑚", "#F0856B"), new("青绿", "#4CC9A5"),
        new("紫色", "#B47BF0"), new("琥珀", "#F2B544"), new("天蓝", "#5AC8E8"),
        new("粉色", "#EF7FA8"), new("草绿", "#8FD166"), new("靛蓝", "#7C8CF8"),
        new("棕色", "#E39A5B")
    };

    // ---------------- 初始化 ----------------

    private void InitSpeakerUi()
    {
        _speakerInitializing = true;
        SpeakerList.ItemsSource = _speakerItems;
        SampleList.ItemsSource = _speakerSamples;
        DetailColorCombo.ItemsSource = ColorOptions;
        DetailColorCombo.SelectedIndex = 0;
        SpeakerService.Instance.Changed += OnSpeakersChanged;
        ApplySpeakerSettingsToUi();
        _speakerUiReady = true;
        _speakerInitializing = false;
        RefreshSpeakers();

        // 神经声纹模型首次加载需要 1–2 秒，放到线程池避免卡住界面
        _ = Task.Run(() =>
        {
            string name = SpeakerService.Instance.BackendName;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (SpeakerBackendText != null)
                    SpeakerBackendText.Text = "声纹引擎：" + name;
            }));
        });
    }

    private void ApplySpeakerSettingsToUi()
    {
        if (SpeakerEnabledToggle == null || SpeakerSensitivityCombo == null) return;
        bool old = _speakerInitializing;
        _speakerInitializing = true;
        SpeakerEnabledToggle.IsChecked = _settings.SpeakerDiarization;
        double t = _settings.SpeakerMatchThreshold;
        SelectComboByTag(SpeakerSensitivityCombo,
            t < 0.51 ? "loose" : t > 0.60 ? "strict" : "normal");
        _speakerInitializing = old;
    }

    private void OnSpeakersChanged() =>
        Dispatcher.BeginInvoke(new Action(() => { if (_speakerUiReady) RefreshSpeakers(); }));

    // ---------------- 列表与详情 ----------------

    private void RefreshSpeakers()
    {
        if (!_speakerUiReady) return;
        var list = SpeakerService.Instance.Profiles
            .OrderByDescending(p => p.LastSeen).ToList();

        _speakerItems.Clear();
        foreach (var p in list) _speakerItems.Add(p);
        SpeakerCountText.Text = $"{list.Count} 位人物 · 共 {list.Sum(p => p.SegmentCount)} 段发言";
        SpeakerEmptyHint.Visibility = list.Count == 0
            ? Visibility.Visible : Visibility.Collapsed;

        if (_currentSpeaker != null)
        {
            _currentSpeaker = list.FirstOrDefault(p => p.Id == _currentSpeaker.Id);
            if (_currentSpeaker == null && SpeakerDetailPage.Visibility == Visibility.Visible)
                Navigate("speakers");
        }
        RefreshMergeTargets();
        RefreshSampleList();
    }

    private void RefreshMergeTargets()
    {
        if (MergeTargetCombo == null) return;
        MergeTargetCombo.ItemsSource = SpeakerService.Instance.Profiles
            .Where(p => _currentSpeaker == null || p.Id != _currentSpeaker.Id)
            .ToList();
        if (MergeTargetCombo.Items.Count > 0) MergeTargetCombo.SelectedIndex = 0;
    }

    private void RefreshSampleList()
    {
        _speakerSamples.Clear();
        if (_currentSpeaker == null) return;
        foreach (var s in _currentSpeaker.Samples.OrderByDescending(x => x.Timestamp))
            _speakerSamples.Add(s);
    }

    private void OpenSpeakerDetail(string id)
    {
        var p = SpeakerService.Instance.Profiles.FirstOrDefault(x => x.Id == id);
        if (p == null)
        {
            DetailText.Text = "该人物档案已不存在，请返回人物列表。";
            return;
        }
        _speakerInitializing = true;
        _currentSpeaker = p;
        DetailTitle.Text = p.Name + " · 详情";
        DetailNameBox.Text = p.Name;
        DetailNoteBox.Text = p.Note;
        DetailStatsText.Text = $"创建于 {p.CreatedAt:yyyy-MM-dd HH:mm} · {p.StatsText}";
        for (int i = 0; i < ColorOptions.Length; i++)
        {
            if (ColorOptions[i].Hex == p.ColorHex) { DetailColorCombo.SelectedIndex = i; break; }
        }
        UpdateDetailAvatar(p);
        RefreshSampleList();
        RefreshMergeTargets();
        _speakerInitializing = false;
        Navigate("speakerDetail");
    }

    private void UpdateDetailAvatar(SpeakerProfile p)
    {
        DetailAvatarInitial.Text = p.Initial;
        DetailAvatarBorder.Background = MakeBrush(p.ColorHex);
        if (p.HasCustomAvatar && File.Exists(p.AvatarUri))
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(p.AvatarUri, UriKind.Absolute);
                bmp.EndInit();
                DetailAvatarBrush.ImageSource = bmp;
                DetailAvatarOverlay.Visibility = Visibility.Visible;
                return;
            }
            catch { }
        }
        DetailAvatarOverlay.Visibility = Visibility.Collapsed;
    }

    private static Brush MakeBrush(string hex)
    {
        try
        {
            var c = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
            return new SolidColorBrush(c);
        }
        catch { return Brushes.DodgerBlue; }
    }

    private void SyncEntryNames(string id, string name, string color)
    {
        foreach (var e in _entries.Where(e => e.SpeakerId == id))
            e.Reassign(id, name, color);
    }

    // ---------------- 导航与列表事件 ----------------

    private void NavSpeakers_Click(object sender, RoutedEventArgs e)
    {
        _currentSpeaker = null;
        Navigate("speakers");
    }

    private void SpeakerBack_Click(object sender, RoutedEventArgs e)
    {
        _currentSpeaker = null;
        Navigate("speakers");
    }

    private void SpeakerOpen_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string id && id.Length > 0) OpenSpeakerDetail(id);
    }

    private void SpeakerList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SpeakerList.SelectedItem is SpeakerProfile p) OpenSpeakerDetail(p.Id);
    }

    /// <summary>点字幕里的「发言人 N ✎」直接跳到该人物详情页改名。</summary>
    private void SpeakerTag_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string id && id.Length > 0) OpenSpeakerDetail(id);
    }

    private void SpeakerEnabledToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!_speakerUiReady || _speakerInitializing) return;
        _settings.SpeakerDiarization = SpeakerEnabledToggle.IsChecked == true;
        _settings.Save();
        DetailText.Text = _settings.SpeakerDiarization
            ? "已开启声纹分离；下次开始聆听生效，字幕会标注发言人"
            : "已关闭声纹分离；下次开始聆听生效";
    }

    private void SpeakerSensitivityChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_speakerUiReady || _speakerInitializing) return;
        string tag = (SpeakerSensitivityCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "normal";
        switch (tag)
        {
            case "loose":
                _settings.SpeakerMatchThreshold = 0.48;
                _settings.SpeakerChangeThreshold = 0.55;
                break;
            case "strict":
                _settings.SpeakerMatchThreshold = 0.65;
                _settings.SpeakerChangeThreshold = 0.30;
                break;
            default:
                _settings.SpeakerMatchThreshold = 0.55;
                _settings.SpeakerChangeThreshold = 0.42;
                break;
        }
        _settings.Save();
        DetailText.Text = $"声纹判定灵敏度已设为「{tag}」，下次开始聆听生效";
    }

    private void SpeakerAdd_Click(object sender, RoutedEventArgs e)
    {
        var p = SpeakerService.Instance.CreateEmpty();
        RefreshSpeakers();
        OpenSpeakerDetail(p.Id);
    }

    private void SpeakerMergeSimilar_Click(object sender, RoutedEventArgs e)
    {
        var service = SpeakerService.Instance;
        var before = service.Profiles;
        if (before.Count < 2)
        {
            DetailText.Text = "人物少于 2 个，无需合并";
            return;
        }

        if (WpfMessageBox.Show(this,
                $"将按声纹相似度（余弦 ≥ 0.62）把当前 {before.Count} 位人物里明显是同一个人的档案合并，\n" +
                "合并后语音样本会累加、发言段数相加，历史字幕里的标签会自动改到合并后的名字。\n\n" +
                "建议先看一眼样本再决定：确定继续？",
                "合并相似人物", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        var map = service.MergeSimilar(0.62);
        foreach (var entry in _entries)
        {
            if (entry.HasSpeaker && map.TryGetValue(entry.SpeakerId, out string? target))
            {
                var profile = service.Find(target);
                if (profile != null) entry.Reassign(profile.Id, profile.Name, profile.ColorHex);
            }
        }

        RefreshSpeakers();
        _currentSpeaker = null;
        Navigate("speakers");
        DetailText.Text = map.Count == 0
            ? "没有发现足够相似的人物（同一个人已不会被重复拆分）"
            : $"已合并 {map.Count} 个重复档案，当前 {service.Count} 位人物";
    }

    private void SpeakerReset_Click(object sender, RoutedEventArgs e)
    {
        if (WpfMessageBox.Show(this, "确定清空全部人物档案与语音样本？\n历史字幕里的发言人文字会保留。",
                "回声听写", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        SpeakerService.Instance.Reset();
        _currentSpeaker = null;
        RefreshSpeakers();
        Navigate("speakers");
        DetailText.Text = "人物档案已清空";
    }

    // ---------------- 详情页编辑 ----------------

    private void SpeakerSaveProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSpeaker == null) return;
        string name = DetailNameBox.Text.Trim();
        if (name.Length == 0)
        {
            WpfMessageBox.Show(this, "人物名称不能为空。", "回声听写",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        string id = _currentSpeaker.Id;
        SpeakerService.Instance.Rename(id, name);
        SpeakerService.Instance.SetNote(id, DetailNoteBox.Text.Trim());
        var p = SpeakerService.Instance.Profiles.FirstOrDefault(x => x.Id == id);
        if (p != null) SyncEntryNames(id, name, p.ColorHex);
        RefreshSpeakers();
        OpenSpeakerDetail(id);
        DetailText.Text = $"已保存人物「{name}」，字幕里的名称已同步";
    }

    private void DetailColorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_speakerUiReady || _speakerInitializing || _currentSpeaker == null) return;
        if (DetailColorCombo.SelectedItem is not ColorOption opt) return;
        string id = _currentSpeaker.Id;
        SpeakerService.Instance.SetColor(id, opt.Hex);
        SyncEntryNames(id, _currentSpeaker.Name, opt.Hex);
        UpdateDetailAvatar(SpeakerService.Instance.Profiles.FirstOrDefault(x => x.Id == id)
                            ?? _currentSpeaker);
    }

    private void SpeakerAvatar_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSpeaker == null) return;
        var dlg = new OpenFileDialog
        {
            Title = "选择人物头像",
            Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp|所有文件|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;
        string id = _currentSpeaker.Id;
        if (!SpeakerService.Instance.SetAvatar(id, dlg.FileName))
        {
            WpfMessageBox.Show(this, "头像设置失败，请换一张 PNG / JPG 图片。", "回声听写",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        RefreshSpeakers();
        OpenSpeakerDetail(id);
        DetailText.Text = "头像已更新";
    }

    private void SpeakerAvatarClear_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSpeaker == null) return;
        string id = _currentSpeaker.Id;
        SpeakerService.Instance.ClearAvatar(id);
        RefreshSpeakers();
        OpenSpeakerDetail(id);
        DetailText.Text = "已恢复为姓名首字头像";
    }

    private void SpeakerMerge_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSpeaker == null) return;
        string targetId = MergeTargetCombo.SelectedValue as string ?? "";
        string sourceId = _currentSpeaker.Id;
        if (targetId.Length == 0 || targetId == sourceId)
        {
            DetailText.Text = "请先在下拉框里选择要合并到的另一个人物。";
            return;
        }
        var map = SpeakerService.Instance.Merge(new[] { sourceId }, targetId);
        if (map.Count == 0) return;
        foreach (var entry in _entries)
        {
            if (!map.TryGetValue(entry.SpeakerId, out string? nid)) continue;
            var target = SpeakerService.Instance.Profiles.FirstOrDefault(p => p.Id == nid);
            if (target != null) entry.Reassign(nid, target.Name, target.ColorHex);
        }
        RefreshSpeakers();
        OpenSpeakerDetail(targetId);
        DetailText.Text = "已合并人物，历史字幕的发言人标签已同步更新";
    }

    private void SpeakerDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSpeaker == null) return;
        string id = _currentSpeaker.Id, name = _currentSpeaker.Name;
        if (WpfMessageBox.Show(this, $"确定删除人物「{name}」及其语音样本？\n历史字幕里的名称会保留。",
                "回声听写", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        SpeakerService.Instance.Delete(id);
        _currentSpeaker = null;
        RefreshSpeakers();
        Navigate("speakers");
        DetailText.Text = $"已删除人物「{name}」";
    }

    // ---------------- 语音样本：播放与拆分 ----------------

    private void SamplePlay_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string sid) return;
        var s = _currentSpeaker?.Samples.FirstOrDefault(x => x.Id == sid);
        if (s == null) return;
        string path = SpeakerService.Instance.SampleFullPath(s.WavFile);
        if (!File.Exists(path))
        {
            DetailText.Text = "该语音样本文件已不存在";
            return;
        }
        try
        {
            _samplePlayer.Stop();
            _samplePlayer.Open(new Uri(Path.GetFullPath(path), UriKind.Absolute));
            _samplePlayer.Play();
            DetailText.Text = $"正在播放 {s.TimeText} 的语音样本（{s.DurationText}）";
        }
        catch (Exception ex)
        {
            DetailText.Text = "播放失败：" + ex.Message;
        }
    }

    private void SpeakerSplit_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSpeaker == null) return;
        var ids = SampleList.SelectedItems.Cast<SpeakerSample>()
            .Select(s => s.Id).ToList();
        if (ids.Count == 0)
        {
            DetailText.Text = "请先按住 Ctrl / Shift 在右侧列表里选中要分离的样本。";
            return;
        }
        string newName = SplitNameBox.Text.Trim();
        var (created, moved) = SpeakerService.Instance.Split(_currentSpeaker.Id, ids, newName);
        if (created == null)
        {
            DetailText.Text = "没有可分离的样本。";
            return;
        }
        foreach (var entry in _entries)
        {
            if (entry.SampleId.Length > 0 && moved.Contains(entry.SampleId))
                entry.Reassign(created.Id, created.Name, created.ColorHex);
        }
        RefreshSpeakers();
        OpenSpeakerDetail(created.Id);
        DetailText.Text = $"已从 {moved.Count} 条样本分离出「{created.Name}」，对应字幕已重新归属";
    }
}
