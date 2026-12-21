using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using EchoScribe.Models;

namespace EchoScribe.Services;

/// <summary>各服务商的鉴权 / 请求形态。1.3.0 起每家自己声明所需凭据，不再假设「一律只有一个 API Key」。</summary>
public enum CloudAuthScheme
{
    /// <summary>OpenAI 兼容 multipart /audio/transcriptions（硅基流动、Groq、OpenAI 兼容中转）</summary>
    BearerMultipart,
    /// <summary>阿里云百炼 Qwen-ASR：chat/completions + input_audio data URI</summary>
    DashScopeChat,
    /// <summary>讯飞语音听写：HMAC-SHA256 URL 签名 + WebSocket 分帧上传</summary>
    XfyunWebSocket,
    /// <summary>腾讯云 API 3.0：TC3-HMAC-SHA256 签名 + JSON body</summary>
    TencentTc3,
    /// <summary>百度短语音识别：AK/SK 换 access_token，再 POST server_api</summary>
    BaiduToken
}

public sealed record CredentialField(
    string Key, string Label, string Hint, bool Secret, string Placeholder);

public sealed class CloudProvider
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Summary { get; init; } = "";
    public string FreeQuota { get; init; } = "";
    public string ConsoleUrl { get; init; } = "";
    public string DefaultModel { get; init; } = "";
    /// <summary>
    /// 该服务商可用的模型 ID 白名单（用于提示与拼写校验）。
    /// 为空表示不约束（OpenAI 兼容类允许任意模型名）。
    /// </summary>
    public string[] KnownModels { get; init; } = Array.Empty<string>();
    public string DefaultBaseUrl { get; init; } = "";
    public CloudAuthScheme Scheme { get; init; }
    /// <summary>必填字段 Key，按界面显示顺序。</summary>
    public string[] Fields { get; init; } = [];
    /// <summary>选填字段 Key（留空走默认值）。</summary>
    public string[] OptionalFields { get; init; } = [];
    public string MusicNote { get; init; } = "";
}

/// <summary>
/// 云服务商清单。字段含义已按各家官方文档查证：
/// - 讯飞 WebAPI：APPID + APIKey + APISecret（32 位），签名用 APISecret 做 HMAC-SHA256，鉴权串在 URL 里而非 Header。
/// - 腾讯云 ASR：AppId + SecretId + SecretKey，API 3.0 用 TC3-HMAC-SHA256。
/// - 阿里云百炼：单个 DashScope API-KEY（Bearer），WorkspaceId 仅在使用专属实例域名时需要。
/// - 百度：API Key + Secret Key 换 access_token（新版也支持单 API Key 的 Bearer 方式）。
/// - 硅基流动 / Groq / OpenAI 兼容：单个 Bearer Key，OpenAI 兼容还需自定义 BaseURL / Model。
/// </summary>
public static class CloudProviderRegistry
{
    public static readonly IReadOnlyList<CredentialField> AllFields = new[]
    {
        new CredentialField("appId", "APPID / AppId", "应用 ID；讯飞 / 腾讯云 / 百度在控制台创建应用后获得", false, "例如 12345678"),
        new CredentialField("apiKey", "APIKEY / API Key", "主调用密钥；多数服务商只需这一项", true, "sk-... 或 32 位字符串"),
        new CredentialField("apiSecret", "APISecret", "讯飞专用：与 APIKey 配对的签名密钥，用于 HMAC-SHA256", true, "32 位字符串"),
        new CredentialField("secretId", "SecretId", "腾讯云 API 密钥 ID", false, "AKID..."),
        new CredentialField("secretKey", "SecretKey", "腾讯云 SecretKey / 百度 Secret Key", true, "密钥内容"),
        new CredentialField("baseUrl", "接口地址 Base URL", "OpenAI 兼容服务的根地址，填到 /v1 为止", false, "https://api.openai.com/v1"),
        new CredentialField("model", "模型 ID", "留空使用服务商默认模型", false, "例如 whisper-1"),
        new CredentialField("workspaceId", "WorkspaceId", "阿里云百炼业务空间 ID；留空走公共域名", false, "可留空")
    };

    public static readonly IReadOnlyList<CloudProvider> All = new[]
    {
        new CloudProvider
        {
            Id = "siliconflow", Name = "硅基流动 SenseVoiceSmall",
            Summary = "中文效果好、SenseVoice 对带噪语音更鲁棒；OpenAI 兼容 multipart 接口。",
            FreeQuota = "SenseVoiceSmall 长期免费（以控制台为准）",
            ConsoleUrl = "https://cloud.siliconflow.cn/account/ak",
            DefaultModel = "FunAudioLLM/SenseVoiceSmall",
            DefaultBaseUrl = "https://api.siliconflow.cn/v1",
            Scheme = CloudAuthScheme.BearerMultipart,
            Fields = new[] { "apiKey" },
            MusicNote = "SenseVoice 训练数据含背景音乐 / 音频事件，比 Whisper 更不容易在纯音乐段编造字幕。"
        },
        new CloudProvider
        {
            Id = "groq", Name = "Groq Whisper Large V3 Turbo",
            Summary = "推理极快，whisper-large-v3-turbo 多语种强；免费额度有速率限制。",
            FreeQuota = "有免费调用额度（以控制台为准）",
            ConsoleUrl = "https://console.groq.com/keys",
            DefaultModel = "whisper-large-v3-turbo",
            DefaultBaseUrl = "https://api.groq.com/openai/v1",
            Scheme = CloudAuthScheme.BearerMultipart,
            Fields = new[] { "apiKey" },
            MusicNote = "仍是 Whisper 架构，纯音乐段可能幻觉；建议配合本地「歌曲模式」的人声分离。"
        },
        new CloudProvider
        {
            Id = "openai", Name = "OpenAI 兼容（自定义）",
            Summary = "可填任意兼容 /audio/transcriptions 的服务：OpenAI 官方、中转站、自建 faster-whisper-server 等。",
            FreeQuota = "取决于所选服务",
            ConsoleUrl = "https://platform.openai.com/api-keys",
            DefaultModel = "whisper-1",
            DefaultBaseUrl = "https://api.openai.com/v1",
            Scheme = CloudAuthScheme.BearerMultipart,
            Fields = new[] { "baseUrl", "apiKey", "model" },
            OptionalFields = new[] { "model" },
            MusicNote = "模型由你自己指定，可选 gpt-4o-transcribe / gpt-4o-mini-transcribe 等对噪声更鲁棒的模型。"
        },
        new CloudProvider
        {
            Id = "dashscope", Name = "阿里云百炼 Qwen3-ASR",
            Summary = "中文 / 方言 / 噪声场景强；走 OpenAI 兼容 chat/completions + input_audio。",
            FreeQuota = "qwen3-asr-flash / fun-asr / paraformer-v2：各 36000 秒（10 小时），北京地域；Paraformer 系列每月发放",
            ConsoleUrl = "https://bailian.console.aliyun.com/?tab=model#/api-key",
            DefaultModel = "qwen3-asr-flash",
            KnownModels = new[]
            {
                "qwen3-asr-flash", "qwen3-asr-flash-2025-07-14",
                "fun-asr", "paraformer-v2", "paraformer-8k-v2",
                "paraformer-realtime-v2", "sensevoice-v1"
            },
            DefaultBaseUrl = "https://dashscope.aliyuncs.com/compatible-mode/v1",
            Scheme = CloudAuthScheme.DashScopeChat,
            Fields = new[] { "apiKey" },
            OptionalFields = new[] { "workspaceId", "model" },
            MusicNote = "Fun-ASR / Qwen-ASR 对复杂声学环境更鲁棒；仍建议先分离人声再送唱段。"
        },
        new CloudProvider
        {
            Id = "xfyun", Name = "讯飞语音听写（三元组）",
            Summary = "国内中文老牌引擎，需 APPID + APIKey + APISecret 三项，签名走 HMAC-SHA256 + WebSocket。",
            FreeQuota = "个人认证应用有免费调用额度（以控制台为准）",
            ConsoleUrl = "https://console.xfyun.cn/app/myapp",
            DefaultModel = "iat", DefaultBaseUrl = "wss://iat-api.xfyun.cn/v2/iat",
            Scheme = CloudAuthScheme.XfyunWebSocket,
            Fields = new[] { "appId", "apiKey", "apiSecret" },
            MusicNote = "听写引擎面向语音；歌曲建议先在设置里开启「歌曲模式（人声分离）」。"
        },
        new CloudProvider
        {
            Id = "tencent", Name = "腾讯云一句话识别（三元组）",
            Summary = "中文识别质量稳定，API 3.0 用 TC3-HMAC-SHA256 签名；需 AppId + SecretId + SecretKey。",
            FreeQuota = "录音文件识别极速版每月 5 小时（以控制台为准）",
            ConsoleUrl = "https://console.cloud.tencent.com/cam/capi",
            DefaultModel = "16k_zh", DefaultBaseUrl = "https://asr.tencentcloudapi.com",
            Scheme = CloudAuthScheme.TencentTc3,
            Fields = new[] { "appId", "secretId", "secretKey" },
            MusicNote = "带伴奏歌曲仍建议先做本地人声分离。"
        },
        new CloudProvider
        {
            Id = "baidu", Name = "百度短语音识别",
            Summary = "API Key + Secret Key 换 access_token，60 秒内短音频同步返回；中文普通话模型 dev_pid=1537。",
            FreeQuota = "个人认证中文普通话短语音识别 5 万次（一次性发放，以控制台为准）",
            ConsoleUrl = "https://console.bce.baidu.com/ai/#/ai/speech/app/list",
            DefaultModel = "1537", DefaultBaseUrl = "https://vop.baidu.com/server_api",
            Scheme = CloudAuthScheme.BaiduToken,
            Fields = new[] { "appId", "apiKey", "secretKey" },
            OptionalFields = new[] { "appId" },
            MusicNote = "面向近场语音；歌词场景建议配合人声分离并适当缩短分段。"
        }
    };

    public static CloudProvider Get(string id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? All[0];

    public static CredentialField Field(string key) =>
        AllFields.First(f => f.Key == key);

    /// <summary>按界面顺序返回该服务商要显示的字段（必填 + 选填）。</summary>
    public static IReadOnlyList<CredentialField> FieldsFor(CloudProvider p) =>
        p.Fields.Concat(p.OptionalFields).Distinct()
         .Select(k => AllFields.First(f => f.Key == k)).ToArray();
}

/// <summary>凭据字段 ↔ AppSettings 属性的唯一映射点，避免 UI / 引擎 / 测试三处各写一遍。</summary>
public static class CloudCredentials
{
    public static string Get(AppSettings s, string key) => key switch
    {
        "appId" => s.CloudAppId,
        "apiKey" => s.CloudApiKey,
        "apiSecret" => s.CloudApiSecret,
        "secretId" => s.CloudSecretId,
        "secretKey" => s.CloudSecretKey,
        "baseUrl" => s.CloudBaseUrl,
        "model" => s.CloudModel,
        "workspaceId" => s.CloudWorkspaceId,
        _ => ""
    };

    public static void Set(AppSettings s, string key, string value)
    {
        switch (key)
        {
            case "appId": s.CloudAppId = value; break;
            case "apiKey": s.CloudApiKey = value; break;
            case "apiSecret": s.CloudApiSecret = value; break;
            case "secretId": s.CloudSecretId = value; break;
            case "secretKey": s.CloudSecretKey = value; break;
            case "baseUrl": s.CloudBaseUrl = value; break;
            case "model": s.CloudModel = value; break;
            case "workspaceId": s.CloudWorkspaceId = value; break;
        }
    }

    /// <summary>返回缺少的字段中文标签；全部齐全返回空串。</summary>
    public static string Validate(AppSettings s, CloudProvider p)
    {
        var missing = new List<string>();
        foreach (string key in p.Fields)
        {
            if (string.IsNullOrWhiteSpace(Get(s, key)))
                missing.Add(CloudProviderRegistry.Field(key).Label);
        }
        if (missing.Count == 0) return "";
        return "请填写：" + string.Join("、", missing);
    }

    /// <summary>日志 / 异常信息脱敏：任何非空凭据都不得原样出现在报告里。</summary>
    public static string Sanitize(string text, AppSettings s)
    {
        foreach (var f in CloudProviderRegistry.AllFields)
        {
            string v = Get(s, f.Key).Trim();
            if (v.Length >= 4) text = text.Replace(v, "***", StringComparison.Ordinal);
        }
        return text;
    }

    public static string Mask(string value) =>
        value.Length <= 4 ? new string('*', value.Length)
                          : value[..2] + new string('*', Math.Min(12, value.Length - 4)) + value[^2..];
}

/// <summary>讯飞 / 腾讯云 / 百度三家的签名与 URL 构造。纯函数，便于离线回归验证。</summary>
public static class CloudSigner
{
    public const string XfyunHost = "iat-api.xfyun.cn";
    public const string XfyunPath = "/v2/iat";
    public const string TencentHost = "asr.tencentcloudapi.com";
    public const string TencentService = "asr";
    public const string TencentVersion = "2019-06-14";
    public const string TencentAction = "SentenceRecognition";

    public static string Rfc1123(DateTime utc) =>
        utc.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture);

    /// <summary>讯飞 authorization_origin（base64 之前的原文），格式固定为 host date request-line 三段。</summary>
    public static string XfyunAuthorizationOrigin(
        string host, string path, string apiKey, string apiSecret, DateTime utc)
    {
        string date = Rfc1123(utc);
        string origin = $"host: {host}\ndate: {date}\nGET {path} HTTP/1.1";
        string signature = HmacSha256Base64(apiSecret, origin);
        return $"api_key=\"{apiKey}\",algorithm=\"hmac-sha256\"," +
               $"headers=\"host date request-line\",signature=\"{signature}\"";
    }

    public static string XfyunWsUrl(string apiKey, string apiSecret, DateTime utc,
                                    string? host = null, string? path = null)
    {
        host ??= XfyunHost;
        path ??= XfyunPath;
        string date = Rfc1123(utc);
        string auth = XfyunAuthorizationOrigin(host, path, apiKey, apiSecret, utc);
        string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(auth));
        return $"wss://{host}{path}?authorization={Uri.EscapeDataString(b64)}" +
               $"&date={Uri.EscapeDataString(date)}&host={Uri.EscapeDataString(host)}";
    }

    /// <summary>腾讯云 API 3.0 TC3-HMAC-SHA256。</summary>
    public static string Tc3Authorization(string secretId, string secretKey, string host,
                                          string service, string body, DateTime utc)
    {
        long timestamp = new DateTimeOffset(utc.ToUniversalTime()).ToUnixTimeSeconds();
        string date = utc.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        const string signedHeaders = "content-type;host";
        string canonicalHeaders = "content-type:application/json; charset=utf-8\nhost:" + host + "\n";
        string canonicalRequest = "POST\n/\n\n" + canonicalHeaders + "\n" + signedHeaders + "\n" +
                                  Sha256Hex(Encoding.UTF8.GetBytes(body));
        string scope = $"{date}/{service}/tc3_request";
        string stringToSign = $"TC3-HMAC-SHA256\n{timestamp}\n{scope}\n" +
                              Sha256Hex(Encoding.UTF8.GetBytes(canonicalRequest));

        byte[] kDate = HmacSha256(Encoding.UTF8.GetBytes("TC3" + secretKey), date);
        byte[] kService = HmacSha256(kDate, service);
        byte[] kSigning = HmacSha256(kService, "tc3_request");
        string signature = Hex(HmacSha256(kSigning, stringToSign));
        return $"TC3-HMAC-SHA256 Credential={secretId}/{scope}, " +
               $"SignedHeaders={signedHeaders}, Signature={signature}";
    }

    public static long Tc3Timestamp(DateTime utc) =>
        new DateTimeOffset(utc.ToUniversalTime()).ToUnixTimeSeconds();

    public static string BaiduTokenUrl(string apiKey, string secretKey) =>
        "https://aip.baidubce.com/oauth/2.0/token?grant_type=client_credentials" +
        $"&client_id={Uri.EscapeDataString(apiKey)}&client_secret={Uri.EscapeDataString(secretKey)}";

    // ---- 基础密码学 ----
    public static byte[] HmacSha256(byte[] key, string data)
    {
        using var h = new HMACSHA256(key);
        return h.ComputeHash(Encoding.UTF8.GetBytes(data));
    }

    public static string HmacSha256Base64(string key, string data) =>
        Convert.ToBase64String(HmacSha256(Encoding.UTF8.GetBytes(key), data));

    public static string Sha256Hex(byte[] data) => Hex(SHA256.HashData(data));

    public static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
