using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using EchoScribe.Models;

namespace EchoScribe.Services;

/// <summary>
/// WordCore 开放 API v1 查词（GET {url}/api/v1/unit?w=单词，Authorization: Bearer wk_...）。
///
/// 返回的是**可直接显示的两行文本**：首行词头（词/音标/词性/等级，变形词带 → 原形），
/// 次行中文释义。失败时也返回一行可读的中文说明（调用方不需要再判错）。
/// 结果做 64 条内存缓存，点同一个词不重复打接口（服务端默认 120 rpm 限流）。
/// </summary>
public static class DictService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly Dictionary<string, string> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    /// <summary>去掉首尾标点，只留字母/连字符/撇号；不足两个字母返回空串（非英文词不查）。</summary>
    public static string NormalizeWord(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var sb = new System.Text.StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '-' || c == '\'')
                sb.Append(c);
            else if (sb.Length > 0)
                break;      // 词中间出现非字母就截断（如 "word," / "word）"）
        }
        string w = sb.ToString().Trim('-', '\'');
        int letters = 0;
        foreach (char c in w) if (char.IsLetter(c)) letters++;
        return letters >= 2 ? w : "";
    }

    public static async Task<string> LookupAsync(string rawWord, AppSettings settings)
    {
        string word = NormalizeWord(rawWord);
        if (word.Length == 0) return "";
        if (string.IsNullOrWhiteSpace(settings.DictUrl) || string.IsNullOrWhiteSpace(settings.DictApiKey))
            return "未配置 WordCore 服务地址 / API Key（设置 → 查词）";

        lock (Gate)
            if (Cache.TryGetValue(word, out var cached)) return cached;

        string result;
        try
        {
            var first = await GetUnitAsync(word, settings);
            if (first.ok)
            {
                result = Format(word, first.body);
            }
            else if (first.status == 404)
            {
                // 变形词/大小写没命中时，再试一次小写
                string lower = word.ToLowerInvariant();
                var second = lower != word ? await GetUnitAsync(lower, settings) : default;
                if (second.ok) result = Format(lower, second.body);
                else if (second.status == 404 || lower == word)
                    result = $"「{word}」词库中无此词";
                else
                    result = StatusText(second.status);
            }
            else
            {
                result = StatusText(first.status);
            }
        }
        catch (TaskCanceledException)
        {
            result = "查词失败：连接超时（WordCore 服务没启动？）";
        }
        catch (Exception ex)
        {
            result = "查词失败：" + ex.Message;
        }

        lock (Gate)
        {
            if (Cache.Count > 64) Cache.Clear();
            Cache[word] = result;
        }
        return result;
    }

    private static async Task<(bool ok, int status, string body)> GetUnitAsync(string word, AppSettings s)
    {
        string url = s.DictUrl.TrimEnd('/') + "/api/v1/unit?w=" + Uri.EscapeDataString(word);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", s.DictApiKey.Trim());
        using var resp = await Http.SendAsync(req);
        string body = await resp.Content.ReadAsStringAsync();
        return (resp.IsSuccessStatusCode, (int)resp.StatusCode, body);
    }

    private static string StatusText(int status) => status switch
    {
        401 => "查词失败：API Key 无效或已吊销（401）",
        403 => "查词失败：无权限或来源 IP 不在内网（403）",
        429 => "查词失败：请求过于频繁（429 限流），稍等再点",
        _ => $"查词失败：HTTP {status}"
    };

    /// <summary>把 /api/v1/unit 的 JSON 格式化成两行显示文本。</summary>
    private static string Format(string word, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string lemma = root.TryGetProperty("via", out var via) && via.ValueKind == JsonValueKind.Object
                           && via.TryGetProperty("lemma", out var lm) ? lm.GetString() ?? "" : "";
            string pos = Str(root, "pos");
            string tr = Str(root, "tr");
            string phonUk = Str(root, "phonUk");
            string phonUs = Str(root, "phonUs");
            string lvl = Str(root, "lvl");

            string head = lemma.Length > 0 && !string.Equals(lemma, word, StringComparison.OrdinalIgnoreCase)
                ? $"{word} → {lemma}"
                : word;
            string phon = phonUk.Length > 0 ? phonUk : phonUs;
            if (phon.Length > 0) head += $"  /{phon}/";
            if (pos.Length > 0) head += $"  [{pos}]";
            if (lvl.Length > 0) head += $"  {lvl}";

            return tr.Length > 0 ? head + "\n" + tr : head;
        }
        catch (JsonException)
        {
            return "查词失败：响应格式异常";
        }
    }

    private static string Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";
}
