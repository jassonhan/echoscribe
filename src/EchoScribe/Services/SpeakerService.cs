using System.IO;
using System.Text.Json;
using EchoScribe.Models;
using EchoScribe.Utils;

namespace EchoScribe.Services;

/// <summary>一次声纹匹配的中间结果（样本在 ASR 成功后才真正落盘）。</summary>
public sealed record SpeakerMatch(
    string Id, string Name, string ColorHex, float[] Embedding, string SampleId);

/// <summary>
/// 人物档案与语音样本的唯一管理点。采集线程与 UI 线程都会调用，
/// 因此内部用 List + lock，UI 通过 Changed 事件在 Dispatcher 上重建自己的集合，
/// 避免跨线程修改 ObservableCollection。
/// </summary>
public sealed class SpeakerService
{
    public const int MaxSamples = 10;

    public static SpeakerService Instance { get; } = new(AppSettings.ConfigDirectory);

    /// <summary>回归测试用的独立实例，读写临时目录，绝不碰用户真实档案。</summary>
    public static SpeakerService CreateIsolated(string root) => new(root);

    private readonly string _root;
    private readonly object _gate = new();
    private readonly List<SpeakerProfile> _profiles = new();
    private ISpeakerEmbedder? _embedder;
    private bool _loaded;

    private SpeakerService(string root) => _root = root;

    public event Action? Changed;

    public string BackendNotice { get; private set; } = "声纹引擎未初始化";
    public double MatchThreshold { get; set; } = 0.55;
    public double ChangeThreshold { get; set; } = 0.42;

    private static readonly string[] Palette =
    {
        "#5B8CFF", "#F0856B", "#4CC9A5", "#B47BF0", "#F2B544",
        "#5AC8E8", "#EF7FA8", "#8FD166", "#7C8CF8", "#E39A5B"
    };

    public ISpeakerEmbedder Embedder
    {
        get
        {
            lock (_gate)
            {
                if (_embedder == null)
                {
                    _embedder = SpeakerEmbedderFactory.Create(out string notice);
                    BackendNotice = notice;
                    MatchThreshold = _embedder.IsNeural ? 0.55 : 0.90;
                }
                return _embedder;
            }
        }
    }

    public string BackendName => Embedder.BackendName;

    public string DataDirectory => Path.Combine(_root, "speakers");
    public string SamplesDirectory => Path.Combine(DataDirectory, "samples");
    public string AvatarsDirectory => Path.Combine(DataDirectory, "avatars");
    private string StorePath => Path.Combine(_root, "speakers.json");

    /// <summary>
    /// 对外可见的人物。Identified-but-empty 的临时档案（Tentative）不返回，
    /// 这样「0 段发言 · 0 条样本」的幽灵人物不会出现在列表 / 计数器里。
    /// </summary>
    public IReadOnlyList<SpeakerProfile> Profiles
    {
        get
        {
            lock (_gate)
            {
                EnsureLoaded();
                return _profiles.Where(p => !p.Tentative).ToList();
            }
        }
    }

    public int Count
    {
        get { lock (_gate) { EnsureLoaded(); return _profiles.Count(p => !p.Tentative); } }
    }

    /// <summary>1.3.1：载入时清掉历史遗留的零证据档案（旧版提前 Save 造成的幽灵人物）。</summary>
    public int PrunedGhosts { get; private set; }

    private void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            Directory.CreateDirectory(SamplesDirectory);
            Directory.CreateDirectory(AvatarsDirectory);
            if (File.Exists(StorePath))
            {
                var list = JsonSerializer.Deserialize<List<SpeakerProfile>>(File.ReadAllText(StorePath));
                if (list != null)
                {
                    foreach (var p in list)
                    {
                        p.Samples.RemoveAll(s => !File.Exists(SampleFullPath(s.WavFile)));
                        // 旧版会在 Identify 阶段就落盘，ASR 判为幻觉 / 失败时留下
                        // 「0 段发言 · 0 条样本」的空档案。这类档案没有任何证据，
                        // 载入时直接丢弃并计数，供界面与回归报告如实展示。
                        if (p.SegmentCount <= 0 && p.Samples.Count == 0)
                        {
                            PrunedGhosts++;
                            continue;
                        }
                        p.Tentative = false;
                        _profiles.Add(p);
                    }
                }
            }
        }
        catch
        {
            // 档案损坏时从空列表开始，不影响转写主流程
            _profiles.Clear();
        }
    }

    public string SampleFullPath(string wavFile) => Path.Combine(SamplesDirectory, wavFile);
    public string AvatarFullPath(string file) => Path.Combine(AvatarsDirectory, file);

    public SpeakerProfile? Find(string id) => _profiles.FirstOrDefault(p => p.Id == id);

    private string NextColor()
    {
        for (int i = 0; i < Palette.Length; i++)
        {
            string c = Palette[i];
            if (_profiles.All(p => p.ColorHex != c)) return c;
        }
        return Palette[_profiles.Count % Palette.Length];
    }

    private int NextNumber()
    {
        int n = 1;
        while (_profiles.Any(p => p.Name == $"发言人 {n}")) n++;
        return n;
    }

    /// <summary>把一段语音匹配到已有说话人，或创建新的「发言人 N」。</summary>
    public SpeakerMatch Identify(float[] pcm, DateTime when, float[]? precomputed = null)
    {
        lock (_gate)
        {
            EnsureLoaded();
            float[] emb = precomputed ?? Embedder.Extract(pcm);
            // 声纹提取失败（静音、过短音频、原生库返回空向量）时不凭空新建人物：
            // 挂到最近活跃的人物上；一个人物都没有时返回空 Id，让字幕不显示发言人标签，
            // 且 CommitSample 会因找不到档案而跳过写样本。
            if (SpeakerMath.IsZero(emb))
            {
                var fallback = _profiles.OrderByDescending(p => p.LastSeen).FirstOrDefault();
                return new SpeakerMatch(fallback?.Id ?? "", fallback?.Name ?? "",
                    fallback?.ColorHex ?? "", emb, Guid.NewGuid().ToString("N"));
            }
            SpeakerProfile? best = null;
            double bestScore = double.MinValue;
            foreach (var p in _profiles)
            {
                double s = SpeakerMath.Cosine(p.Centroid, emb);
                if (s > bestScore) { bestScore = s; best = p; }
            }

            bool created = false;
            if (best != null && bestScore >= MatchThreshold)
            {
                best.Centroid = SpeakerMath.Blend(best.Centroid, emb);
                best.LastSeen = when;
            }
            else
            {
                best = new SpeakerProfile
                {
                    Name = $"发言人 {NextNumber()}",
                    ColorHex = NextColor(),
                    Centroid = emb,
                    CreatedAt = when,
                    LastSeen = when,
                    // 关键：先标成临时档案，不落盘也不出现在人物列表。
                    // 只有 CommitSample 真的拿到有效语音样本后才转正。
                    Tentative = true
                };
                _profiles.Add(best);
                created = true;
            }

            var match = new SpeakerMatch(best.Id, best.Name, best.ColorHex,
                emb, Guid.NewGuid().ToString("N"));
            Save();
            if (created) RaiseChanged();
            return match;
        }
    }

    /// <summary>
    /// 只匹配「已有」人物，绝不新建、不写盘。供「识别中」实时预览使用：
    /// 预览每 0.6 秒跑一次，如果也走 Identify 会凭空造出大量临时档案。
    /// 匹配不到返回 null，预览行就不显示发言人标签。
    /// </summary>
    public SpeakerMatch? TryMatchExisting(float[] pcm, float[]? precomputed = null)
    {
        lock (_gate)
        {
            EnsureLoaded();
            float[] emb = precomputed ?? Embedder.Extract(pcm);
            if (SpeakerMath.IsZero(emb)) return null;

            SpeakerProfile? best = null;
            double bestScore = double.MinValue;
            foreach (var p in _profiles)
            {
                if (p.Tentative || p.Centroid.Length == 0) continue;
                double score = SpeakerMath.Cosine(p.Centroid, emb);
                if (score > bestScore) { bestScore = score; best = p; }
            }
            if (best == null || bestScore < MatchThreshold) return null;
            return new SpeakerMatch(best.Id, best.Name, best.ColorHex,
                emb, Guid.NewGuid().ToString("N"));
        }
    }

    /// <summary>ASR 成功后把该段音频写成样本（每人只保留最近 10 条）。</summary>
    /// <param name="sampleRate">
    /// 样本音频的采样率。1.3.6 起传**设备原生采样率**（通常 48 kHz）：
    /// 用 16 kHz 存样本，用户点开试听就是「糊 + BGM 像被清掉」，那是降采样造成的，
    /// 不是人声分离。
    /// </param>
    public void CommitSample(SpeakerMatch match, float[] pcm, string text,
                             string source, DateTime when, int sampleRate = 16000)
    {
        // 声纹提取失败的段（空 Id / 零向量）不写成样本：没有辨识价值，
        // 还会挤掉用户真正需要的近十条有效语音样本。
        if (string.IsNullOrEmpty(match.Id) || SpeakerMath.IsZero(match.Embedding)) return;
        lock (_gate)
        {
            EnsureLoaded();
            var p = Find(match.Id);
            if (p == null) return;
            try
            {
                Directory.CreateDirectory(SamplesDirectory);
                string file = match.SampleId + ".wav";
                File.WriteAllBytes(SampleFullPath(file), WavEncoder.ToWavBytes(pcm, sampleRate));

                p.Samples.Add(new SpeakerSample
                {
                    Id = match.SampleId,
                    Timestamp = when,
                    WavFile = file,
                    DurationSeconds = pcm.Length / (double)Math.Max(1, sampleRate),
                    Text = text,
                    Source = source,
                    Embedding = match.Embedding
                });
                var kept = p.Samples.OrderByDescending(s => s.Timestamp)
                                    .Take(MaxSamples).ToList();
                foreach (var dropped in p.Samples.Where(s => !kept.Contains(s)).ToList())
                {
                    try { File.Delete(SampleFullPath(dropped.WavFile)); } catch { }
                }
                p.Samples = kept;
                p.SegmentCount++;
                // 必须同步质心：旧实现只在 Identify 新建时写过一次质心，
                // 「新增人物 → 喂样本」或「按样本拆分出来的新人物」会永远是空质心，
                // 既匹配不上任何人，也进不了 MergeSimilar（1.3.2 回归抓到的真 bug）。
                if (p.Samples.Count > 0)
                    p.Centroid = SpeakerMath.Average(p.Samples.Select(x => x.Embedding));
                p.Tentative = false;   // 拿到有效样本，正式成为可见人物
                p.LastSeen = when;
                Save();
                RaiseChanged();
            }
            catch
            {
                // 磁盘写入失败不应中断转写
            }
        }
    }

    public void Rename(string id, string name)
    {
        lock (_gate)
        {
            EnsureLoaded();
            var p = Find(id);
            if (p == null || string.IsNullOrWhiteSpace(name)) return;
            p.Name = name.Trim();
            Save(); RaiseChanged();
        }
    }

    public void SetNote(string id, string note)
    {
        lock (_gate)
        {
            EnsureLoaded();
            var p = Find(id);
            if (p == null) return;
            p.Note = note;
            Save(); RaiseChanged();
        }
    }

    public void SetColor(string id, string color)
    {
        lock (_gate)
        {
            EnsureLoaded();
            var p = Find(id);
            if (p == null) return;
            p.ColorHex = color;
            Save(); RaiseChanged();
        }
    }

    /// <summary>从本地图片设置头像，返回是否成功。</summary>
    public bool SetAvatar(string id, string sourceImagePath)
    {
        try
        {
            if (!File.Exists(sourceImagePath)) return false;
            Directory.CreateDirectory(AvatarsDirectory);
            string ext = Path.GetExtension(sourceImagePath).ToLowerInvariant();
            if (ext != ".png" && ext != ".jpg" && ext != ".jpeg" && ext != ".bmp") ext = ".png";
            string file = id + ext;
            File.Copy(sourceImagePath, AvatarFullPath(file), true);
            lock (_gate)
            {
                EnsureLoaded();
                var p = Find(id);
                if (p == null) return false;
                if (!string.IsNullOrWhiteSpace(p.AvatarPath) && p.AvatarPath != file)
                {
                    try { File.Delete(AvatarFullPath(p.AvatarPath)); } catch { }
                }
                p.AvatarPath = file;
                Save(); RaiseChanged();
            }
            return true;
        }
        catch { return false; }
    }

    public void ClearAvatar(string id)
    {
        lock (_gate)
        {
            EnsureLoaded();
            var p = Find(id);
            if (p == null) return;
            if (!string.IsNullOrWhiteSpace(p.AvatarPath))
            {
                try { File.Delete(AvatarFullPath(p.AvatarPath)); } catch { }
            }
            p.AvatarPath = "";
            Save(); RaiseChanged();
        }
    }

    /// <summary>手动新增一个空人物档案（可预先命名，再把样本合并进来）。</summary>
    public SpeakerProfile CreateEmpty(string? name = null)
    {
        lock (_gate)
        {
            EnsureLoaded();
            var p = new SpeakerProfile
            {
                Name = string.IsNullOrWhiteSpace(name) ? $"发言人 {NextNumber()}" : name.Trim(),
                ColorHex = NextColor(),
                Tentative = false   // 用户手动新增，即使还没有样本也要可见
            };
            _profiles.Add(p);
            Save(); RaiseChanged();
            return p;
        }
    }

    /// <summary>把多个人物合并成一个；返回 oldId → targetId 映射，供历史字幕回写。</summary>
    /// <summary>
    /// 把「同一个人被切成多个档案」的情况一次性合并：质心余弦相似度 ≥ threshold
    /// 的档案归到「发言段数最多」的那个。返回 source → target 的映射。
    ///
    /// 为什么需要：唱歌/远场噪声下声纹会在同一句内漂移，聚类容易分叉
    /// （实测用户一首歌切出 15 个「发言人」）。歌曲模式已默认不做说话人分离，
    /// 这个方法是给「已经分叉的旧档案」一个一键收拾的出口。
    /// </summary>
    public Dictionary<string, string> MergeSimilar(double threshold = 0.62)
    {
        var map = new Dictionary<string, string>();
        lock (_gate)
        {
            EnsureLoaded();
            var ordered = _profiles
                .Where(p => p.Centroid.Length > 0)
                .OrderByDescending(p => p.SegmentCount)
                .ThenByDescending(p => p.Samples.Count)
                .ToList();

            var consumed = new HashSet<string>();
            foreach (var target in ordered)
            {
                if (consumed.Contains(target.Id)) continue;
                consumed.Add(target.Id);
                foreach (var other in ordered)
                {
                    if (consumed.Contains(other.Id) || other.Id == target.Id) continue;
                    if (other.Centroid.Length == 0) continue;
                    if (SpeakerMath.Cosine(target.Centroid, other.Centroid) < threshold) continue;

                    target.Samples.AddRange(other.Samples);
                    target.SegmentCount += other.SegmentCount;
                    if (other.LastSeen > target.LastSeen) target.LastSeen = other.LastSeen;
                    if (other.Note.Length > 0 && target.Note.Length == 0) target.Note = other.Note;
                    consumed.Add(other.Id);
                    map[other.Id] = target.Id;
                }
                if (target.Samples.Count > 0)
                    target.Centroid = SpeakerMath.Average(target.Samples.Select(s => s.Embedding));
                TrimSamples(target);
            }

            if (map.Count == 0) return map;
            foreach (string id in map.Keys)
            {
                var gone = Find(id);
                if (gone != null) _profiles.Remove(gone);
            }
            Save(); RaiseChanged();
        }
        return map;
    }

    public Dictionary<string, string> Merge(IEnumerable<string> sourceIds, string targetId)
    {
        var map = new Dictionary<string, string>();
        lock (_gate)
        {
            EnsureLoaded();
            var target = Find(targetId);
            if (target == null) return map;
            foreach (string sid in sourceIds.Distinct())
            {
                if (sid == targetId) continue;
                var src = Find(sid);
                if (src == null) continue;
                target.Samples.AddRange(src.Samples);
                target.SegmentCount += src.SegmentCount;
                if (src.LastSeen > target.LastSeen) target.LastSeen = src.LastSeen;
                map[sid] = targetId;
                _profiles.Remove(src);
            }
            if (map.Count == 0) return map;
            TrimSamples(target);
            if (target.Samples.Count > 0)
                target.Centroid = SpeakerMath.Average(target.Samples.Select(s => s.Embedding));
            Save(); RaiseChanged();
        }
        return map;
    }

    /// <summary>
    /// 把勾选的样本从原人物里分离成新人物；返回新档案与被移动的样本 Id 集合，
    /// UI 据此把历史字幕重新挂到新人物上。
    /// </summary>
    public (SpeakerProfile? Created, HashSet<string> MovedSamples)
        Split(string profileId, IEnumerable<string> sampleIds, string newName)
    {
        var ids = sampleIds.ToHashSet();
        var moved = new HashSet<string>();
        lock (_gate)
        {
            EnsureLoaded();
            var src = Find(profileId);
            if (src == null) return (null, moved);
            var picked = src.Samples.Where(s => ids.Contains(s.Id)).ToList();
            if (picked.Count == 0) return (null, moved);

            var np = new SpeakerProfile
            {
                Name = string.IsNullOrWhiteSpace(newName) ? $"发言人 {NextNumber()}" : newName.Trim(),
                ColorHex = NextColor(),
                Centroid = SpeakerMath.Average(picked.Select(s => s.Embedding)),
                CreatedAt = DateTime.Now,
                LastSeen = picked.Max(s => s.Timestamp),
                SegmentCount = picked.Count,
                Samples = picked.OrderByDescending(s => s.Timestamp).Take(MaxSamples).ToList()
            };
            foreach (var s in picked) { moved.Add(s.Id); src.Samples.Remove(s); }
            src.SegmentCount = Math.Max(0, src.SegmentCount - picked.Count);
            if (src.Samples.Count > 0)
                src.Centroid = SpeakerMath.Average(src.Samples.Select(s => s.Embedding));
            src.LastSeen = src.Samples.Count > 0 ? src.Samples.Max(s => s.Timestamp) : src.LastSeen;
            _profiles.Add(np);
            Save(); RaiseChanged();
            return (np, moved);
        }
    }

    private void TrimSamples(SpeakerProfile p)
    {
        var kept = p.Samples.OrderByDescending(s => s.Timestamp).Take(MaxSamples).ToList();
        foreach (var dropped in p.Samples.Where(s => !kept.Contains(s)).ToList())
        {
            try { File.Delete(SampleFullPath(dropped.WavFile)); } catch { }
        }
        p.Samples = kept;
    }

    public void Delete(string id)
    {
        lock (_gate)
        {
            EnsureLoaded();
            var p = Find(id);
            if (p == null) return;
            foreach (var s in p.Samples)
            {
                try { File.Delete(SampleFullPath(s.WavFile)); } catch { }
            }
            if (!string.IsNullOrWhiteSpace(p.AvatarPath))
            {
                try { File.Delete(AvatarFullPath(p.AvatarPath)); } catch { }
            }
            _profiles.Remove(p);
            Save(); RaiseChanged();
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            EnsureLoaded();
            foreach (var p in _profiles)
            {
                foreach (var s in p.Samples)
                {
                    try { File.Delete(SampleFullPath(s.WavFile)); } catch { }
                }
            }
            _profiles.Clear();
            Save(); RaiseChanged();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(_root);
            // 临时档案（还没拿到有效样本）不落盘：否则下次启动就变成幽灵人物。
            var json = JsonSerializer.Serialize(_profiles.Where(p => !p.Tentative).ToList(),
                new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(StorePath, json);
        }
        catch { /* 无写权限时保留内存状态 */ }
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch { }
    }
}
