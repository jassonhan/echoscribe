using System.IO;
using System.Text;
using System.Net.Http;
using EchoScribe.Models;

namespace EchoScribe.Services;

public sealed record ModelItem(
    string FileName,
    string DisplayName,
    long SizeBytes,
    string Url,
    string Note);

/// <summary>
/// 「引擎 + 具体模型」的一条可选项。Whisper 的每一项对应一个 ggml 文件，
/// SenseVoice / Paraformer 是目录型模型（ModelFile 为空）。
/// </summary>
public sealed record EngineOption(
    string EngineId,
    string ModelFile,
    string DisplayName,
    long SizeBytes,
    string Note)
{
    public bool IsWhisper => EngineId == "whisper";

    public bool Ready => IsWhisper
        ? ModelManager.IsPresent(ModelFile)
        : ModelManager.SherpaReady(EngineId);

    /// <summary>本地目录型模型（SenseVoice / Paraformer）支持单独下载。</summary>
    public bool CanDownload => !IsWhisper && EngineId is "sensevoice" or "paraformer";

    public override string ToString() => DisplayName;
}

public static class ModelManager
{
    private const string Mirror = "https://hf-mirror.com/ggerganov/whisper.cpp/resolve/main/";

    public static readonly IReadOnlyList<ModelItem> Available = new[]
    {
        new ModelItem("ggml-tiny.bin", "Tiny · 极速", 77_700_000,
            Mirror + "ggml-tiny.bin", "75 MB，速度最快，中文准确率一般"),
        new ModelItem("ggml-base.bin", "Base · 均衡", 147_951_465,
            Mirror + "ggml-base.bin", "141 MB，速度/质量折中"),
        new ModelItem("ggml-small-q5_1.bin", "Small Q5 · 内置", 190_085_487,
            Mirror + "ggml-small-q5_1.bin", "181 MB，安装包已内置，开箱即用"),
        new ModelItem("ggml-small-q8_0.bin", "Small Q8 · 低错字", 264_464_607,
            Mirror + "ggml-small-q8_0.bin", "252 MB，small 的高精度量化版，速度几乎不变"),
        new ModelItem("ggml-medium-q5_0.bin", "Medium Q5 · 高准确率", 539_000_000,
            Mirror + "ggml-medium-q5_0.bin", "514 MB，慢但更准，适合离线精转"),
        new ModelItem("ggml-medium-q8_0.bin", "Medium Q8 · 更准", 823_369_779,
            Mirror + "ggml-medium-q8_0.bin", "785 MB，medium 全精度量化，CPU 上明显变慢"),
        new ModelItem("ggml-large-v3-turbo-q5_0.bin", "Large V3 Turbo Q5 · 推荐升级", 574_041_195,
            Mirror + "ggml-large-v3-turbo-q5_0.bin", "547 MB，中文错误率明显低于 small，速度接近 medium"),
        new ModelItem("ggml-large-v3-turbo-q8_0.bin", "Large V3 Turbo Q8 · 高精度", 874_188_075,
            Mirror + "ggml-large-v3-turbo-q8_0.bin", "834 MB，turbo 的高精度量化版"),
        new ModelItem("ggml-large-v3-q5_0.bin", "Large V3 Q5 · 最高精度", 1_081_140_203,
            Mirror + "ggml-large-v3-q5_0.bin", "1.01 GB，最准但 CPU 实时性差，仅建议离线精转")
    };

    public static string ModelsDirectory => Path.Combine(AppContext.BaseDirectory, "models");

    public static string Resolve(string fileName)
    {
        string primary = Path.Combine(ModelsDirectory, fileName);
        if (File.Exists(primary)) return primary;

        // 兼容「配置目录」与「源码资源目录」，便于开发调试
        string portable = Path.Combine(PortableModelsDirectory, fileName);
        if (File.Exists(portable)) return portable;

        return primary;
    }

    public static bool IsPresent(string fileName) => File.Exists(Resolve(fileName));

    public static string SizeText(long bytes) => $"{bytes / 1_000_000.0:0.0} MB";

    /// <summary>已随程序安装（或用户已下载）的模型文件名。</summary>
    public static IReadOnlyList<string> InstalledFileNames()
    {
        var dirs = new[] { ModelsDirectory, PortableModelsDirectory };
        var found = new List<string>();
        foreach (string dir in dirs.Distinct())
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                foreach (string file in Directory.GetFiles(dir, "ggml-*.bin"))
                {
                    string name = Path.GetFileName(file);
                    if (!found.Contains(name, StringComparer.OrdinalIgnoreCase)) found.Add(name);
                }
            }
            catch { /* 目录不可读时跳过 */ }
        }
        return found;
    }

    /// <summary>默认随安装包提供的模型。</summary>
    public const string BundledModel = "ggml-small-q5_1.bin";

    // ---- 1.3.0：sherpa-onnx 系列模型（目录形式，随包内置 / 可选下载）----
    public const string SenseVoiceDir = "sensevoice";
    public const string ParaformerDir = "paraformer";
    public const string SpleeterDir = "spleeter";
    /// <summary>1.3.2：UVR（MDX-Net）人声分离模型目录。</summary>
    public const string UvrDir = "uvr";

    /// <summary>UVR 单文件 ONNX 模型（约 64 MB，人声剥离明显优于 Spleeter 2-stem）。</summary>
    public const string UvrModelFileName = "UVR-MDX-NET-Voc_FT.onnx";

    public static string SherpaDirectory(string id) => Path.Combine(ModelsDirectory, id);

    public static bool SherpaReady(string id) =>
        File.Exists(Path.Combine(SherpaDirectory(id), "model.int8.onnx")) &&
        File.Exists(Path.Combine(SherpaDirectory(id), "tokens.txt"));

    public static string SherpaModelPath(string id) =>
        Path.Combine(SherpaDirectory(id), "model.int8.onnx");

    public static string SherpaTokensPath(string id) =>
        Path.Combine(SherpaDirectory(id), "tokens.txt");

    public static bool SpleeterReady =>
        File.Exists(Path.Combine(SherpaDirectory(SpleeterDir), "vocals.fp16.onnx")) &&
        File.Exists(Path.Combine(SherpaDirectory(SpleeterDir), "accompaniment.fp16.onnx"));

    public static string UvrModelPath => Path.Combine(SherpaDirectory(UvrDir), UvrModelFileName);

    /// <summary>
    /// UVR 模型是否可用。除了文件存在，还必须带 sherpa-onnx 读取的 ONNX metadata_props
    /// （n_fft / dim_t / num_stems 等）——缺元数据时原生层会直接 SHERPA_ONNX_EXIT(-1)，
    /// 托管层拦不住，整个进程静默退出。社区镜像的原始 UVR onnx 就缺这些字段。
    /// </summary>
    public static bool UvrReady =>
        File.Exists(UvrModelPath) &&
        HasMetadataMarker(UvrModelPath, "dim_t", "n_fft", "sample_rate");

    /// <summary>
    /// 在二进制文件里找若干 ASCII 标记（ONNX metadata_props 以明文 key 存于 protobuf 尾部）。
    /// 分块扫描并保留 64 字节重叠，避免标记跨块被漏掉。
    /// </summary>
    public static bool HasMetadataMarker(string path, params string[] markers)
    {
        try
        {
            var found = new bool[markers.Length];
            int remaining = markers.Length;
            const int BufSize = 1 << 20;
            var buf = new byte[BufSize + 64];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                                          BufSize, FileOptions.SequentialScan);
            int carry = 0;
            while (true)
            {
                int read = fs.Read(buf, carry, BufSize);
                if (read <= 0) break;
                int total = carry + read;
                string chunk = Encoding.Latin1.GetString(buf, 0, total);
                for (int i = 0; i < markers.Length; i++)
                {
                    if (found[i]) continue;
                    if (chunk.Contains(markers[i], StringComparison.Ordinal))
                    {
                        found[i] = true;
                        remaining--;
                    }
                }
                if (remaining == 0) return true;

                carry = Math.Min(64, total);
                Array.Copy(buf, total - carry, buf, 0, carry);
            }
            return remaining == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>任一人声分离模型可用即可开启歌曲模式；UVR 优先。</summary>
    public static bool SeparatorReady => UvrReady || SpleeterReady;

    /// <summary>
    /// 配置里的引擎若不可用（例如旧版 UI 里选过未下载的 Paraformer），
    /// 自动回退到「已就绪」的首选项并写回配置，避免界面停在「需下载」却仍在跑 Whisper。
    /// </summary>
    public static (string Engine, string Notice) EnsureUsableEngine(AppSettings settings)
    {
        var opt = FindEngine(settings.LocalEngine, settings.ModelFile);
        if (opt != null && opt.Ready) return (opt.EngineId, "");

        var fallback = EngineOptions().FirstOrDefault(o => o.Ready);
        if (fallback == null) return (settings.LocalEngine, "");

        string wanted = opt?.DisplayName ?? settings.LocalEngine;
        settings.LocalEngine = fallback.EngineId;
        if (fallback.IsWhisper) settings.ModelFile = fallback.ModelFile;
        settings.Save();
        return (fallback.EngineId, $"引擎 {wanted} 未安装，已自动切换到 {fallback.DisplayName}");
    }

    /// <summary>
    /// 统一的「引擎 + 模型」选项：把 Whisper 各档 ggml 与 SenseVoice / Paraformer
    /// 放进同一个列表，界面只用一个下拉，避免「引擎选了 SenseVoice、模型却显示
    /// Large V3 Turbo」这种自相矛盾的状态（1.3.1 之前是两个独立下拉）。
    /// </summary>
    public static IReadOnlyList<EngineOption> EngineOptions()
    {
        var list = new List<EngineOption>
        {
            // 中文高精度引擎放最前：旧版把它们藏在「识别引擎」下拉里，用户根本不知道存在。
            new EngineOption(
                "sensevoice", "",
                "SenseVoice · 中文高精度" + (SherpaReady(SenseVoiceDir) ? "（内置）" : "（需下载）"),
                239_233_841,
                "非自回归中文强模型，自带标点 / ITN / 音乐事件标签。RTF 约为 Whisper-small 的 1/20。"),
            new EngineOption(
                "paraformer", "",
                "Paraformer · 中文强基线" + (SherpaReady(ParaformerDir) ? "（已下载）" : "（需下载）"),
                243_371_218,
                "阿里 FunASR 中文老牌强基线，约 232 MB，需单独下载；未安装时自动回退。")
        };
        foreach (var m in Available)
        {
            bool present = IsPresent(m.FileName);
            list.Add(new EngineOption(
                "whisper", m.FileName,
                m.DisplayName + (present ? "" : "（待下载）"),
                m.SizeBytes, m.Note));
        }
        return list;
    }

    public static EngineOption? FindEngine(string? engineId, string? modelFile)
    {
        string id = string.IsNullOrWhiteSpace(engineId) ? "whisper" : engineId;
        var all = EngineOptions();
        if (id == "whisper")
        {
            var exact = all.FirstOrDefault(o => o.EngineId == "whisper" &&
                                                string.Equals(o.ModelFile, modelFile, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
            var present = all.FirstOrDefault(o => o.EngineId == "whisper" && o.Ready);
            return present ?? all.FirstOrDefault(o => o.EngineId == "whisper");
        }
        return all.FirstOrDefault(o => o.EngineId == id) ?? all.FirstOrDefault();
    }

    /// <summary>各本地引擎的可读说明，供设置页展示。</summary>
    public static readonly IReadOnlyList<(string Id, string Name, string Note)> LocalEngines = new[]
    {
        ("whisper", "Whisper.cpp（多语种）", "内置 small-q5_1；可下载 medium / large-v3-turbo 等更大模型。99 语种，CPU 上越大的模型越慢。"),
        ("sensevoice", "SenseVoice（中文高精度·本地）", "非自回归中文强模型，中文 CER 约 3%（whisper-small 约 10–15%），RTF 约 0.07；自带标点、ITN 与音乐/情感事件识别。229 MB，随包内置。"),
        ("paraformer", "Paraformer（中文强基线·本地）", "阿里 FunASR 中文老牌强基线，约 220 MB；需单独下载模型文件，未安装时自动回退。")
    };

    /// <summary>
    /// 校验配置里的模型是否真的存在；不存在时自动回退到任意一个已安装的模型，
    /// 并持久化修正后的配置。避免「卸载重装后旧 settings.json 指向未内置模型」
    /// 或「在下拉框里误选未下载项」导致启动即报错。
    /// </summary>
    /// <returns>实际使用的文件名，以及需要展示给用户的提示（无回退时为 null）</returns>
    public static (string FileName, string? Notice) EnsureUsableModel(AppSettings settings)
    {
        string wanted = string.IsNullOrWhiteSpace(settings.ModelFile)
            ? BundledModel
            : settings.ModelFile;
        if (IsPresent(wanted)) return (wanted, null);

        string[] preference =
        {
            BundledModel,
            "ggml-base.bin",
            "ggml-tiny.bin",
            "ggml-medium-q5_0.bin"
        };
        string? fallback = preference.FirstOrDefault(IsPresent)
                           ?? InstalledFileNames().FirstOrDefault();
        if (fallback == null) return (wanted, null);   // 一个模型都没有，交给上层提示下载

        settings.ModelFile = fallback;
        settings.Save();
        return (fallback, $"模型 {wanted} 未安装，已自动切换到可用的 {fallback}");
    }

    private static string PortableModelsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "EchoScribe", "models");

    public static async Task DownloadAsync(
        ModelItem item,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(ModelsDirectory);
        string target = Path.Combine(ModelsDirectory, item.FileName);
        string temp = target + ".downloading";

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        using var response = await http.GetAsync(item.Url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        long total = response.Content.Headers.ContentLength ?? item.SizeBytes;

        await using var source = await response.Content.ReadAsStreamAsync(ct);
        await using var destination = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

        var buffer = new byte[81920];
        long readTotal = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            readTotal += read;
            if (total > 0) progress?.Report(Math.Clamp(readTotal / (double)total, 0, 1));
        }
        await destination.FlushAsync(ct);
        destination.Close();

        if (File.Exists(target)) File.Delete(target);
        File.Move(temp, target);
        progress?.Report(1.0);
    }

    private const string SherpaMirror = "https://hf-mirror.com/";

    /// <summary>目录型模型（SenseVoice / Paraformer）的下载清单。</summary>
    private static (string Repo, string[] Files) SherpaSource(string engineId) => engineId switch
    {
        SenseVoiceDir => ("csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17",
                          new[] { "model.int8.onnx", "tokens.txt" }),
        ParaformerDir => ("csukuangfj/sherpa-onnx-paraformer-zh-2023-09-14",
                          new[] { "model.int8.onnx", "tokens.txt" }),
        _ => throw new InvalidOperationException("该引擎不支持单独下载：" + engineId)
    };

    public static async Task DownloadSherpaAsync(
        string engineId,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        var (repo, files) = SherpaSource(engineId);
        string dir = SherpaDirectory(engineId);
        Directory.CreateDirectory(dir);

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(60) };
        // 先取总长度，让进度条按「所有文件合计」推进
        var totals = new long[files.Length];
        for (int i = 0; i < files.Length; i++)
        {
            using var head = new HttpRequestMessage(HttpMethod.Head, SherpaMirror + repo + "/resolve/main/" + files[i]);
            using var resp = await http.SendAsync(head, ct);
            totals[i] = resp.IsSuccessStatusCode
                ? resp.Content.Headers.ContentLength ?? 0
                : 0;
        }
        long grand = Math.Max(1, totals.Sum());
        long done = 0;

        for (int i = 0; i < files.Length; i++)
        {
            string target = Path.Combine(dir, files[i]);
            if (File.Exists(target) && new FileInfo(target).Length > 1024)
            {
                done += Math.Max(0, totals[i]);
                progress?.Report(Math.Clamp(done / (double)grand, 0, 1));
                continue;
            }

            string temp = target + ".downloading";
            using var resp = await http.GetAsync(
                SherpaMirror + repo + "/resolve/main/" + files[i],
                HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = new FileStream(temp, FileMode.Create, FileAccess.Write,
                                                 FileShare.None, 81920, true);
            var buffer = new byte[81920];
            int read;
            while ((read = await src.ReadAsync(buffer, ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                progress?.Report(Math.Clamp(done / (double)grand, 0, 1));
            }
            await dst.FlushAsync(ct);
            dst.Close();
            if (File.Exists(target)) File.Delete(target);
            File.Move(temp, target);
        }
        progress?.Report(1.0);
    }
}
