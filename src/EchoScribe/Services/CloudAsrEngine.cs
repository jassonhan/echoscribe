using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using EchoScribe.Models;
using EchoScribe.Utils;

namespace EchoScribe.Services;

/// <summary>一次云请求的「计划」，供 --provider-test 离线核对 URL / 头 / 请求体，不真实联网。</summary>
public sealed record CloudRequestPlan(
    string Url, string Method, CloudAuthScheme Scheme,
    IReadOnlyDictionary<string, string> Headers, string BodyPreview);

/// <summary>
/// 多服务商云 ASR。1.3.0：每家按 CloudProviderRegistry 声明的凭据与协议分发，
/// 不再假设「所有服务商都只有一个 API Key」。
/// 注意：带 APPID/APISecret/APIKey 三元组的是讯飞；腾讯云是 AppId/SecretId/SecretKey；
/// 百度是 API Key/Secret Key；硅基流动、Groq、百炼只需单个 Key。
/// </summary>
public static class CloudAsrEngine
{
    private const int TimeoutSeconds = 90;

    public static string ProviderName(string provider) => CloudProviderRegistry.Get(provider).Name;

    public static string Validate(AppSettings settings) =>
        CloudCredentials.Validate(settings, CloudProviderRegistry.Get(settings.CloudProvider));

    /// <summary>
    /// 只有声明了 model / baseUrl 字段的服务商才允许用自定义值覆盖默认值。
    /// 否则用户填过「OpenAI 兼容」的 BaseURL 后切回硅基流动，会静默把音频发到错误的地址。
    /// </summary>
    private static string EffectiveModel(AppSettings s, CloudProvider p)
    {
        bool allowed = p.Fields.Concat(p.OptionalFields).Contains("model");
        return allowed && !string.IsNullOrWhiteSpace(s.CloudModel)
            ? s.CloudModel.Trim() : p.DefaultModel;
    }

    private static string EffectiveBaseUrl(AppSettings s, CloudProvider p)
    {
        bool allowed = p.Fields.Concat(p.OptionalFields).Contains("baseUrl");
        return allowed && !string.IsNullOrWhiteSpace(s.CloudBaseUrl)
            ? s.CloudBaseUrl.Trim().TrimEnd('/') : p.DefaultBaseUrl.TrimEnd('/');
    }

    // ---------------------------------------------------------------------
    // 请求构造（纯函数，离线可测）
    // ---------------------------------------------------------------------
    public static CloudRequestPlan BuildPlan(AppSettings s, byte[] wav, DateTime utc)
    {
        var p = CloudProviderRegistry.Get(s.CloudProvider);
        string key = CloudCredentials.Get(s, "apiKey").Trim();
        string model = EffectiveModel(s, p);
        string b64 = Convert.ToBase64String(wav);

        switch (p.Scheme)
        {
            case CloudAuthScheme.BearerMultipart:
            {
                string baseUrl = EffectiveBaseUrl(s, p);
                var h = new Dictionary<string, string>
                {
                    ["Authorization"] = "Bearer " + key,
                    ["Content-Type"] = "multipart/form-data"
                };
                return new CloudRequestPlan(
                    baseUrl + "/audio/transcriptions", "POST", p.Scheme, h,
                    $"multipart: file=audio.wav({wav.Length} bytes), model={model}, language={s.Language}");
            }
            case CloudAuthScheme.DashScopeChat:
            {
                string ws = s.CloudWorkspaceId.Trim();
                string baseUrl = ws.Length > 0
                    ? $"https://{ws}.cn-beijing.maas.aliyuncs.com/compatible-mode/v1"
                    : p.DefaultBaseUrl.TrimEnd('/');
                string body = DashScopeBody(model, b64, s.Language);
                var h = new Dictionary<string, string>
                {
                    ["Authorization"] = "Bearer " + key,
                    ["Content-Type"] = "application/json"
                };
                return new CloudRequestPlan(baseUrl + "/chat/completions", "POST", p.Scheme, h,
                    PreviewJson(body, b64));
            }
            case CloudAuthScheme.XfyunWebSocket:
            {
                string url = CloudSigner.XfyunWsUrl(key, s.CloudApiSecret.Trim(), utc);
                var h = new Dictionary<string, string>
                {
                    ["(URL query)"] = "authorization / date / host",
                    ["app_id"] = s.CloudAppId.Trim()
                };
                return new CloudRequestPlan(url, "WSS", p.Scheme, h,
                    "websocket frames: common.app_id + business(language/domain) + data(status 0/1/2, audio=L16;rate=16000)");
            }
            case CloudAuthScheme.TencentTc3:
            {
                string body = JsonSerializer.Serialize(new
                {
                    ProjectId = 0,
                    SubServiceType = 2,
                    EngSerViceType = model,
                    SourceType = 1,
                    VoiceFormat = "wav",
                    UsrAudioKey = "echoscribe",
                    Data = b64,
                    DataLen = wav.Length
                });
                string auth = CloudSigner.Tc3Authorization(
                    s.CloudSecretId.Trim(), s.CloudSecretKey.Trim(),
                    CloudSigner.TencentHost, CloudSigner.TencentService, body, utc);
                var h = new Dictionary<string, string>
                {
                    ["Authorization"] = auth,
                    ["Content-Type"] = "application/json; charset=utf-8",
                    ["Host"] = CloudSigner.TencentHost,
                    ["X-TC-Action"] = CloudSigner.TencentAction,
                    ["X-TC-Timestamp"] = CloudSigner.Tc3Timestamp(utc).ToString(CultureInfo.InvariantCulture),
                    ["X-TC-Version"] = CloudSigner.TencentVersion,
                    ["X-TC-Region"] = "ap-guangzhou"
                };
                return new CloudRequestPlan("https://" + CloudSigner.TencentHost + "/", "POST",
                    p.Scheme, h, PreviewJson(body, b64));
            }
            case CloudAuthScheme.BaiduToken:
            {
                var h = new Dictionary<string, string>
                {
                    ["Content-Type"] = "application/json",
                    ["Authorization"] = "access_token (由 API Key + Secret Key 换取)"
                };
                return new CloudRequestPlan(p.DefaultBaseUrl, "POST", p.Scheme, h,
                    $"token={CloudSigner.BaiduTokenUrl(key, s.CloudSecretKey.Trim())} (GET); " +
                    $"body: format=wav, rate=16000, dev_pid={model}, speech=<base64 {wav.Length} bytes>");
            }
            default:
                throw new InvalidOperationException("未知服务商协议：" + p.Scheme);
        }
    }

    /// <summary>
    /// 百炼 Qwen3-ASR 的请求体。必须带 `modalities:["text"]`，否则服务端按
    /// 多模态默认行为处理；`asr_options` 里 language / enable_itn 都是官方字段。
    /// </summary>
    internal static string DashScopeBody(string model, string b64, string language) =>
        JsonSerializer.Serialize(new
        {
            model,
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "input_audio", input_audio = new { data = "data:audio/wav;base64," + b64 } }
                    }
                }
            },
            modalities = new[] { "text" },
            asr_options = new
            {
                language = language == "auto" ? "zh" : language,
                enable_itn = true
            },
            stream = false
        });

    /// <summary>最近一次「模型名不被服务端接受、已自动回退默认模型」的说明。</summary>
    public static string LastNotice { get; private set; } = "";

    /// <summary>
    /// 模型 ID 是否明显是笔误（空、含空格/中文、超出白名单）。
    /// 白名单只用于「明显不对」时给提示，不做强制拦截 —— 厂商新增模型时不该被我们卡住。
    /// </summary>
    internal static bool LooksLikeBadModelId(CloudProvider p, string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return false;   // 空 = 用默认，不算错
        string id = model.Trim();
        foreach (char c in id)
        {
            bool ok = char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_' || c == '.' || c == '/';
            if (!ok) return true;
        }
        return p.KnownModels.Length > 0 && !p.KnownModels.Contains(id, StringComparer.OrdinalIgnoreCase);
    }

    private static string ModelHint(CloudProvider p) =>
        p.KnownModels.Length == 0
            ? ""
            : "可用模型：" + string.Join(" / ", p.KnownModels) + "。";

    private static string PreviewJson(string body, string b64) =>
        body.Replace(b64, $"<base64 {b64.Length} chars>");

    /// <summary>响应文本抽取（各家结构不同）；供真实调用与离线回归共用。</summary>
    public static string ParseResponse(string providerId, string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var p = CloudProviderRegistry.Get(providerId);

        switch (p.Scheme)
        {
            case CloudAuthScheme.BearerMultipart:
                return root.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
            case CloudAuthScheme.DashScopeChat:
                return root.TryGetProperty("choices", out var ch) && ch.GetArrayLength() > 0 &&
                       ch[0].TryGetProperty("message", out var msg) &&
                       msg.TryGetProperty("content", out var c)
                    ? c.GetString() ?? "" : "";
            case CloudAuthScheme.TencentTc3:
                return root.TryGetProperty("Response", out var resp) &&
                       resp.TryGetProperty("Result", out var r)
                    ? r.GetString() ?? "" : "";
            case CloudAuthScheme.BaiduToken:
                return root.TryGetProperty("result", out var arr) && arr.ValueKind == JsonValueKind.Array &&
                       arr.GetArrayLength() > 0
                    ? arr[0].GetString() ?? "" : "";
            case CloudAuthScheme.XfyunWebSocket:
                return "";   // WebSocket 单独在 XfyunAsync 里累积
            default:
                return "";
        }
    }

    /// <summary>讯飞单帧响应里抽取文字（code != 0 时抛错）。</summary>
    public static string ParseXfyunFrame(string json, out bool finished)
    {
        finished = false;
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("code", out var code) && code.ToString() != "0")
        {
            string msg = root.TryGetProperty("message", out var m) ? m.ToString() : "未知错误";
            throw new Exception($"讯飞返回 code={code}：{msg}");
        }
        if (root.TryGetProperty("data", out var data) &&
            data.TryGetProperty("status", out var st) && st.ToString() == "2")
            finished = true;
        if (!root.TryGetProperty("data", out var d2) ||
            !d2.TryGetProperty("result", out var result) ||
            !result.TryGetProperty("ws", out var ws)) return "";

        var sb = new StringBuilder();
        foreach (var w in ws.EnumerateArray())
        {
            if (!w.TryGetProperty("cw", out var cw)) continue;
            foreach (var c in cw.EnumerateArray())
                if (c.TryGetProperty("w", out var word)) sb.Append(word.GetString());
        }
        return sb.ToString();
    }

    // ---------------------------------------------------------------------
    // 真实调用
    // ---------------------------------------------------------------------
    public static async Task<string> TranscribeAsync(float[] samples, AppSettings settings, CancellationToken ct)
    {
        string? missing = Validate(settings);
        if (missing.Length > 0)
            throw new InvalidOperationException(missing + "；也可关闭云端识别，改用本地离线模型。");

        byte[] wav = WavEncoder.ToWavBytes(samples);
        var p = CloudProviderRegistry.Get(settings.CloudProvider);
        return p.Scheme switch
        {
            CloudAuthScheme.XfyunWebSocket => await XfyunAsync(samples, settings, ct),
            CloudAuthScheme.BaiduToken => await BaiduAsync(wav, settings, ct),
            _ => await HttpAsync(wav, settings, DateTime.UtcNow, ct)
        };
    }

    private static async Task<string> HttpAsync(byte[] wav, AppSettings s, DateTime utc, CancellationToken ct)
    {
        var p = CloudProviderRegistry.Get(s.CloudProvider);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(TimeoutSeconds) };

        string model = EffectiveModel(s, p);
        string? retriedWith = null;

        // 百炼：模型 ID 笔误（例如把 qwen3-asr-flash 写成 qwen3-asr-flash-filetran）
        // 服务端只回一句 "Unsupported model *** for OpenAI compatibility mode"，
        // 用户根本看不出错在哪。这里先本地识别明显笔误并直接改用默认模型，
        // 再做一次「服务端拒绝模型」的自动回退，并把原因记进 LastNotice。
        if (p.Scheme == CloudAuthScheme.DashScopeChat &&
            LooksLikeBadModelId(p, model) &&
            !string.IsNullOrWhiteSpace(p.DefaultModel))
        {
            retriedWith = model;
            model = p.DefaultModel;
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post,
                p.Scheme switch
                {
                    CloudAuthScheme.BearerMultipart => EffectiveBaseUrl(s, p) + "/audio/transcriptions",
                    CloudAuthScheme.DashScopeChat => DashScopeUrl(s, p) + "/chat/completions",
                    _ => "https://" + CloudSigner.TencentHost + "/"
                });
            foreach (var kv in AuthHeaders(s, p, wav, model, utc))
                req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);

            if (p.Scheme == CloudAuthScheme.BearerMultipart)
            {
                var form = new MultipartFormDataContent();
                var audio = new ByteArrayContent(wav);
                audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
                form.Add(audio, "file", "audio.wav");
                form.Add(new StringContent(model), "model");
                if (s.Language != "auto") form.Add(new StringContent(s.Language), "language");
                req.Content = form;
            }
            else
            {
                string b64 = Convert.ToBase64String(wav);
                string body = p.Scheme == CloudAuthScheme.DashScopeChat
                    ? DashScopeBody(model, b64, s.Language)
                    : TencentBody(model, b64, wav.Length);
                if (p.Scheme == CloudAuthScheme.TencentTc3)
                {
                    // 签名必须基于最终 body；重建一次保证与 body 完全一致
                    req.Headers.Remove("Authorization");
                    req.Headers.TryAddWithoutValidation("Authorization",
                        CloudSigner.Tc3Authorization(s.CloudSecretId.Trim(), s.CloudSecretKey.Trim(),
                            CloudSigner.TencentHost, CloudSigner.TencentService, body, utc));
                }
                req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            }

            using var response = await http.SendAsync(req, ct);
            string respBody = await response.Content.ReadAsStringAsync(ct);
            if (response.IsSuccessStatusCode)
            {
                if (retriedWith != null)
                    LastNotice = $"模型「{retriedWith}」不被 {p.Name} 接受，已自动改用默认模型「{model}」。{ModelHint(p)}";
                return ParseResponse(s.CloudProvider, respBody);
            }

            // 只有「模型不被接受」才值得换默认模型重试一次；鉴权/额度错误重试没用。
            bool modelRejected = p.Scheme == CloudAuthScheme.DashScopeChat &&
                                 attempt == 0 &&
                                 respBody.Contains("model", StringComparison.OrdinalIgnoreCase) &&
                                 (respBody.Contains("Unsupported model", StringComparison.OrdinalIgnoreCase) ||
                                  respBody.Contains("model_not_supported", StringComparison.OrdinalIgnoreCase) ||
                                  respBody.Contains("InvalidParameter", StringComparison.OrdinalIgnoreCase));
            if (modelRejected && !string.Equals(model, p.DefaultModel, StringComparison.OrdinalIgnoreCase))
            {
                retriedWith = model;
                model = p.DefaultModel;
                continue;
            }

            string brief = respBody.Length > 300 ? respBody[..300] : respBody;
            string extra = p.KnownModels.Length > 0 && brief.Contains("model", StringComparison.OrdinalIgnoreCase)
                ? "　" + ModelHint(p)
                : "";
            throw new Exception($"{p.Name} 识别失败 ({(int)response.StatusCode})：" +
                                CloudCredentials.Sanitize(brief, s) + extra);
        }

        throw new Exception($"{p.Name} 识别失败：模型 {retriedWith} 与默认模型均被服务端拒绝。{ModelHint(p)}");
    }

    private static string DashScopeUrl(AppSettings s, CloudProvider p)
    {
        string ws = s.CloudWorkspaceId.Trim();
        return ws.Length > 0
            ? $"https://{ws}.cn-beijing.maas.aliyuncs.com/compatible-mode/v1"
            : p.DefaultBaseUrl.TrimEnd('/');
    }

    private static string TencentBody(string model, string b64, int len) =>
        JsonSerializer.Serialize(new
        {
            ProjectId = 0, SubServiceType = 2, EngSerViceType = model,
            SourceType = 1, VoiceFormat = "wav", UsrAudioKey = "echoscribe",
            Data = b64, DataLen = len
        });

    private static IEnumerable<KeyValuePair<string, string>> AuthHeaders(
        AppSettings s, CloudProvider p, byte[] wav, string model, DateTime utc)
    {
        string key = CloudCredentials.Get(s, "apiKey").Trim();
        switch (p.Scheme)
        {
            case CloudAuthScheme.BearerMultipart:
                yield return new("Authorization", "Bearer " + key);
                break;
            case CloudAuthScheme.DashScopeChat:
                yield return new("Authorization", "Bearer " + key);
                break;
            case CloudAuthScheme.TencentTc3:
                yield return new("Content-Type", "application/json; charset=utf-8");
                yield return new("Host", CloudSigner.TencentHost);
                yield return new("X-TC-Action", CloudSigner.TencentAction);
                yield return new("X-TC-Timestamp", CloudSigner.Tc3Timestamp(utc).ToString(CultureInfo.InvariantCulture));
                yield return new("X-TC-Version", CloudSigner.TencentVersion);
                yield return new("X-TC-Region", "ap-guangzhou");
                break;
        }
    }

    /// <summary>百度：先 AK/SK 换 token，再 POST 短语音识别。</summary>
    private static async Task<string> BaiduAsync(byte[] wav, AppSettings s, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(TimeoutSeconds) };
        string tokenUrl = CloudSigner.BaiduTokenUrl(s.CloudApiKey.Trim(), s.CloudSecretKey.Trim());
        using var tokenResp = await http.GetAsync(tokenUrl, ct);
        string tokenBody = await tokenResp.Content.ReadAsStringAsync(ct);
        if (!tokenResp.IsSuccessStatusCode)
            throw new Exception("百度 access_token 获取失败：" + CloudCredentials.Sanitize(tokenBody, s));
        using var tokenDoc = JsonDocument.Parse(tokenBody);
        if (!tokenDoc.RootElement.TryGetProperty("access_token", out var tokenNode))
            throw new Exception("百度未返回 access_token：" + CloudCredentials.Sanitize(tokenBody, s));
        string token = tokenNode.GetString() ?? "";

        string model = EffectiveModel(s, CloudProviderRegistry.Get("baidu"));
        string body = JsonSerializer.Serialize(new
        {
            format = "wav", rate = 16000, channel = 1,
            cuid = "echoscribe", token, dev_pid = int.TryParse(model, out int pid) ? pid : 1537,
            speech = Convert.ToBase64String(wav), len = wav.Length
        });
        string url = CloudProviderRegistry.Get("baidu").DefaultBaseUrl;
        using var resp = await http.PostAsync(
            url + "?cuid=echoscribe&token=" + Uri.EscapeDataString(token),
            new StringContent(body, Encoding.UTF8, "application/json"), ct);
        string respBody = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new Exception("百度识别失败：" + CloudCredentials.Sanitize(respBody, s));
        using var doc = JsonDocument.Parse(respBody);
        if (doc.RootElement.TryGetProperty("err_no", out var err) && err.ToString() != "0")
        {
            string msg = doc.RootElement.TryGetProperty("err_msg", out var m) ? m.ToString() : "未知错误";
            throw new Exception($"百度返回 err_no={err}：{msg}");
        }
        return ParseResponse("baidu", respBody);
    }

    /// <summary>讯飞语音听写：URL 里带 HMAC 签名，WebSocket 分帧上传 16k/16bit PCM。</summary>
    private static async Task<string> XfyunAsync(float[] samples, AppSettings s, CancellationToken ct)
    {
        byte[] pcm = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            short v = (short)(Math.Clamp(samples[i], -1f, 1f) * 32767f);
            pcm[i * 2] = (byte)(v & 0xff);
            pcm[i * 2 + 1] = (byte)((v >> 8) & 0xff);
        }

        string url = CloudSigner.XfyunWsUrl(s.CloudApiKey.Trim(), s.CloudApiSecret.Trim(), DateTime.UtcNow);
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(url), ct);

        const int FrameBytes = 1280;   // 40 ms @16k/16bit/mono
        var result = new StringBuilder();
        int offset = 0;
        bool first = true;
        while (offset < pcm.Length)
        {
            int n = Math.Min(FrameBytes, pcm.Length - offset);
            string audio = Convert.ToBase64String(pcm, offset, n);
            object frame;
            if (first)
            {
                frame = new
                {
                    common = new { app_id = s.CloudAppId.Trim() },
                    business = new { language = "zh_cn", domain = "iat", accent = "mandarin", vinfo = 1 },
                    data = new { status = 0, format = "audio/L16;rate=16000", encoding = "raw", audio }
                };
                first = false;
            }
            else
            {
                frame = new
                {
                    data = new { status = 1, format = "audio/L16;rate=16000", encoding = "raw", audio }
                };
            }
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(frame));
            await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
            offset += n;
            await ConsumeFramesAsync(ws, result, ct);
            if (n == FrameBytes) await Task.Delay(40, ct);
        }

        byte[] end = Encoding.UTF8.GetBytes("{\"data\":{\"status\":2,\"audio\":\"\"}}");
        await ws.SendAsync(new ArraySegment<byte>(end), WebSocketMessageType.Text, true, ct);
        bool finished = false;
        for (int i = 0; i < 40 && !finished; i++)
            finished |= await ConsumeFramesAsync(ws, result, ct);

        try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", ct); }
        catch { /* 服务端提前关闭时忽略 */ }
        return result.ToString();
    }

    private static async Task<bool> ConsumeFramesAsync(ClientWebSocket ws, StringBuilder result,
                                                      CancellationToken ct)
    {
        bool finished = false;
        var buffer = new byte[16384];
        while (ws.State == WebSocketState.Open)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(80);
            try
            {
                var rcv = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token);
                if (rcv.MessageType == WebSocketMessageType.Close) return true;
                string json = Encoding.UTF8.GetString(buffer, 0, rcv.Count);
                if (json.Length == 0) return finished;
                result.Append(ParseXfyunFrame(json, out bool fin));
                if (fin) finished = true;
            }
            catch (OperationCanceledException) { return finished; }  // 本轮没有可读取的帧
        }
        return finished;
    }

    /// <summary>设置页「测试连接」：用 0.3 秒静音走一遍真实鉴权 / 协议，返回可读结果。</summary>
    public static async Task<(bool Ok, string Message)> TestConnectionAsync(AppSettings s, CancellationToken ct)
    {
        string? missing = Validate(s);
        if (missing.Length > 0) return (false, missing);
        try
        {
            LastNotice = "";
            var silent = new float[4800];
            await TranscribeAsync(silent, s, ct);
            string tail = LastNotice.Length > 0 ? "（" + LastNotice + "）" : "";
            return (true, $"{ProviderName(s.CloudProvider)}：鉴权与接口连通正常（静音测试返回空文本属正常）{tail}");
        }
        catch (Exception ex)
        {
            return (false, CloudCredentials.Sanitize(ex.Message, s));
        }
    }
}
