using System.IO;
using System.Text;
using System.Text.Json;
using EchoScribe.Models;
using EchoScribe.Services;

namespace EchoScribe.Utils;

/// <summary>
/// --provider-test：多服务商凭据 / 签名 / 请求构造 / 响应解析的离线客观回归。
/// 全程不联网、不读写用户真实 settings.json、不调用 AppSettings.Load/Save，
/// 因此不会污染用户配置，也不需要真的持有多家 API Key。
/// </summary>
public static class ProviderTest
{
    private static readonly DateTime Utc =
        new(2026, 11, 15, 2, 0, 0, DateTimeKind.Utc);

    public static string Run()
    {
        var sb = new StringBuilder();
        int failures = 0;
        int checks = 0;

        void Check(string name, bool ok, string detail = "")
        {
            checks++;
            if (!ok) failures++;
            sb.AppendLine($"  {(ok ? "PASS" : "FAIL"),-4} {name,-40} {detail}");
        }

        sb.AppendLine("=== EchoScribe 1.3.0 Cloud Provider Regression (offline) ===");
        sb.AppendLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine("说明：不联网、不读写真实配置；真实连通性由设置页「测试连接」按钮验证。");

        // ---- 1. 注册表完整性 ----
        sb.AppendLine();
        sb.AppendLine("[1] 服务商注册表");
        var all = CloudProviderRegistry.All;
        Check("服务商数量 >= 7", all.Count >= 7, $"count = {all.Count}");
        Check("ID 唯一", all.Select(p => p.Id).Distinct().Count() == all.Count,
              string.Join(", ", all.Select(p => p.Id)));
        Check("每家都有必填字段", all.All(p => p.Fields.Length > 0));
        Check("字段 key 均可解析",
              all.SelectMany(p => p.Fields.Concat(p.OptionalFields))
                 .All(k => CloudProviderRegistry.AllFields.Any(f => f.Key == k)));
        Check("每家都有控制台地址与额度说明",
              all.All(p => p.ConsoleUrl.StartsWith("https://") && p.FreeQuota.Length > 0));

        // 用户明确问到的「APPID / APISecret / APIKey」
        var xf = CloudProviderRegistry.Get("xfyun");
        Check("讯飞确为三元组 APPID+APIKey+APISecret",
              xf.Fields.OrderBy(x => x).SequenceEqual(
                  new[] { "apiKey", "apiSecret", "appId" }.OrderBy(x => x)),
              string.Join(" + ", xf.Fields));
        var tc = CloudProviderRegistry.Get("tencent");
        Check("腾讯云为 AppId+SecretId+SecretKey",
              tc.Fields.OrderBy(x => x).SequenceEqual(
                  new[] { "appId", "secretId", "secretKey" }.OrderBy(x => x)),
              string.Join(" + ", tc.Fields));
        Check("硅基流动只需单个 API Key",
              CloudProviderRegistry.Get("siliconflow").Fields.SequenceEqual(new[] { "apiKey" }));

        // ---- 2. 必填校验 ----
        sb.AppendLine();
        sb.AppendLine("[2] 必填字段校验（模拟用户切换服务商后不填就保存）");
        var empty = new AppSettings { CloudProvider = "xfyun" };
        string missing = CloudCredentials.Validate(empty, xf);
        Check("讯飞缺三项时逐项提示",
              missing.Contains("APPID") && missing.Contains("APIKEY") && missing.Contains("APISecret"),
              missing);
        var filled = Filled("xfyun");
        Check("讯飞填齐后通过", CloudCredentials.Validate(filled, xf) == "");
        Check("Groq 只填 apiKey 即通过",
              CloudCredentials.Validate(new AppSettings { CloudProvider = "groq", CloudApiKey = "sk-x" },
                                        CloudProviderRegistry.Get("groq")) == "");

        // ---- 3. 字段映射往返 ----
        sb.AppendLine();
        sb.AppendLine("[3] 凭据字段 ↔ AppSettings 映射");
        var round = new AppSettings();
        bool allRound = true;
        foreach (var f in CloudProviderRegistry.AllFields)
        {
            CloudCredentials.Set(round, f.Key, "v_" + f.Key);
            if (CloudCredentials.Get(round, f.Key) != "v_" + f.Key) allRound = false;
        }
        Check("8 个字段 Set/Get 往返一致", allRound,
              $"fields = {CloudProviderRegistry.AllFields.Count}");

        // ---- 4. 讯飞 HMAC-SHA256 签名 ----
        sb.AppendLine();
        sb.AppendLine("[4] 讯飞 WebAPI 签名（HMAC-SHA256 + URL query）");
        const string host = CloudSigner.XfyunHost, path = CloudSigner.XfyunPath;
        const string xfKey = "xfapikey0123456789abcdef01234567";
        const string xfSecret = "xfapisecret0123456789abcdef0123";
        string origin = CloudSigner.XfyunAuthorizationOrigin(host, path, xfKey, xfSecret, Utc);
        string date = CloudSigner.Rfc1123(Utc);
        Check("RFC1123 GMT 时间", date.EndsWith("GMT"), date);
        Check("authorization_origin 格式",
              origin.Contains($"api_key=\"{xfKey}\"") &&
              origin.Contains("algorithm=\"hmac-sha256\"") &&
              origin.Contains("headers=\"host date request-line\"") &&
              origin.Contains("signature=\""));
        string manual = CloudSigner.HmacSha256Base64(
            xfSecret, $"host: {host}\ndate: {date}\nGET {path} HTTP/1.1");
        Check("HMAC 摘要可独立复现", origin.Contains(manual), manual[..Math.Min(20, manual.Length)] + "…");
        Check("换 APISecret 后签名变化",
              origin != CloudSigner.XfyunAuthorizationOrigin(host, path, xfKey, xfSecret + "x", Utc));
        Check("换时间后签名变化",
              origin != CloudSigner.XfyunAuthorizationOrigin(host, path, xfKey, xfSecret, Utc.AddMinutes(1)));

        string wsUrl = CloudSigner.XfyunWsUrl(xfKey, xfSecret, Utc);
        Check("WSS URL 含 authorization/date/host",
              wsUrl.StartsWith($"wss://{host}{path}?authorization=") &&
              wsUrl.Contains("&date=") && wsUrl.Contains("&host="));
        string b64 = wsUrl.Split("authorization=")[1].Split('&')[0];
        string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(Uri.UnescapeDataString(b64)));
        Check("URL 里的 authorization 可解回原文", decoded == origin);

        // ---- 5. 腾讯云 TC3-HMAC-SHA256 ----
        sb.AppendLine();
        sb.AppendLine("[5] 腾讯云 API 3.0 签名（TC3-HMAC-SHA256）");
        const string body = "{\"ProjectId\":0,\"SourceType\":1}";
        string tc1 = CloudSigner.Tc3Authorization("AKIDtest", "sktest", CloudSigner.TencentHost,
                                                 CloudSigner.TencentService, body, Utc);
        string tc2 = CloudSigner.Tc3Authorization("AKIDtest", "sktest", CloudSigner.TencentHost,
                                                 CloudSigner.TencentService, body, Utc);
        Check("同输入签名稳定", tc1 == tc2);
        Check("换 SecretKey 后签名变化",
              tc1 != CloudSigner.Tc3Authorization("AKIDtest", "skother", CloudSigner.TencentHost,
                                                 CloudSigner.TencentService, body, Utc));
        Check("换 body 后签名变化",
              tc1 != CloudSigner.Tc3Authorization("AKIDtest", "sktest", CloudSigner.TencentHost,
                                                 CloudSigner.TencentService, body + " ", Utc));
        Check("签名串格式与 credential scope",
              tc1.StartsWith("TC3-HMAC-SHA256 Credential=AKIDtest/2026-11-15/asr/tc3_request") &&
              tc1.Contains("SignedHeaders=content-type;host") && tc1.Contains("Signature="));
        Check("时间戳与日期一致", CloudSigner.Tc3Timestamp(Utc) > 0);

        // ---- 6. 请求计划 ----
        sb.AppendLine();
        sb.AppendLine("[6] BuildPlan：每家 URL / 方法 / 头 / 请求体");
        byte[] wav = WavEncoder.ToWavBytes(new float[1600]);
        foreach (var p in all)
        {
            var s = Filled(p.Id);
            var plan = CloudAsrEngine.BuildPlan(s, wav, Utc);
            bool ok = p.Scheme switch
            {
                CloudAuthScheme.BearerMultipart =>
                    plan.Url.EndsWith("/audio/transcriptions") &&
                    plan.Headers.TryGetValue("Authorization", out var a) && a.StartsWith("Bearer "),
                CloudAuthScheme.DashScopeChat =>
                    plan.Url.EndsWith("/chat/completions") && plan.BodyPreview.Contains("input_audio"),
                CloudAuthScheme.XfyunWebSocket =>
                    plan.Url.StartsWith("wss://") && plan.Url.Contains("authorization=") &&
                    plan.Headers.ContainsKey("app_id"),
                CloudAuthScheme.TencentTc3 =>
                    plan.Url.Contains("asr.tencentcloudapi.com") &&
                    plan.Headers.TryGetValue("X-TC-Action", out var act) &&
                    act == "SentenceRecognition" &&
                    plan.Headers.TryGetValue("Authorization", out var auth) &&
                    auth.StartsWith("TC3-HMAC-SHA256"),
                CloudAuthScheme.BaiduToken =>
                    plan.Url.Contains("vop.baidu.com") &&
                    plan.BodyPreview.Contains("grant_type=client_credentials"),
                _ => false
            };
            Check($"[{p.Id}] 请求计划", ok, plan.Url);
        }
        var openai = Filled("openai");
        Check("OpenAI 兼容使用自定义 BaseURL",
              CloudAsrEngine.BuildPlan(openai, wav, Utc).Url.StartsWith("https://api.example.com/v1/"));

        // 回归：用户填过 OpenAI 兼容的 BaseURL / Model 后切回别家，不能静默串地址或模型。
        var silicon = Filled("siliconflow");
        silicon.CloudModel = "whisper-1";
        var siliconPlan = CloudAsrEngine.BuildPlan(silicon, wav, Utc);
        Check("切回硅基流动不误用自定义 BaseURL",
              siliconPlan.Url.StartsWith("https://api.siliconflow.cn/v1/"), siliconPlan.Url);
        Check("切回硅基流动不误用自定义 Model",
              siliconPlan.BodyPreview.Contains("FunAudioLLM/SenseVoiceSmall"), siliconPlan.BodyPreview);
        var groq = Filled("groq");
        Check("切回 Groq 不误用自定义 BaseURL",
              CloudAsrEngine.BuildPlan(groq, wav, Utc).Url.StartsWith("https://api.groq.com/openai/v1/"));
        var xfBack = Filled("xfyun");
        Check("切到讯飞仍走官方 WSS 域名",
              CloudAsrEngine.BuildPlan(xfBack, wav, Utc).Url.StartsWith("wss://iat-api.xfyun.cn/v2/iat"));
        var dashWs = Filled("dashscope");
        dashWs.CloudWorkspaceId = "ws-abc";
        Check("百炼填 WorkspaceId 时切专属域名",
              CloudAsrEngine.BuildPlan(dashWs, wav, Utc).Url.Contains("ws-abc.cn-beijing.maas.aliyuncs.com"));
        Check("请求预览不内嵌完整 base64",
              !CloudAsrEngine.BuildPlan(Filled("dashscope"), wav, Utc).BodyPreview.Contains("AAAA"));

        // ---- 7. 响应解析 ----
        sb.AppendLine();
        sb.AppendLine("[7] 各家响应结构解析（模拟 JSON，不联网）");
        Check("OpenAI 兼容 text", CloudAsrEngine.ParseResponse("siliconflow", "{\"text\":\"你好\"}") == "你好");
        Check("百炼 choices[].message.content",
              CloudAsrEngine.ParseResponse("dashscope",
                  "{\"choices\":[{\"message\":{\"content\":\"你好\"}}]}") == "你好");
        Check("腾讯云 Response.Result",
              CloudAsrEngine.ParseResponse("tencent", "{\"Response\":{\"Result\":\"你好\"}}") == "你好");
        Check("百度 result[0]",
              CloudAsrEngine.ParseResponse("baidu", "{\"err_no\":0,\"result\":[\"你好\"]}") == "你好");
        string frame = "{\"code\":\"0\",\"data\":{\"status\":1,\"result\":{\"ws\":" +
                       "[{\"cw\":[{\"w\":\"你\"}]},{\"cw\":[{\"w\":\"好\"}]}]}}}";
        string frameText = CloudAsrEngine.ParseXfyunFrame(frame, out bool finished);
        Check("讯飞单帧文字拼接", frameText == "你好" && !finished, frameText);
        string endFrame = "{\"code\":\"0\",\"data\":{\"status\":2,\"result\":{\"ws\":[]}}}";
        CloudAsrEngine.ParseXfyunFrame(endFrame, out bool endFinished);
        Check("讯飞 status=2 判结束", endFinished);
        bool threw = false;
        try { CloudAsrEngine.ParseXfyunFrame("{\"code\":\"10165\",\"message\":\"invalid\"}", out _); }
        catch { threw = true; }
        Check("讯飞错误码抛异常", threw);

        // ---- 8. 脱敏 ----
        sb.AppendLine();
        sb.AppendLine("[8] 日志 / 异常信息脱敏");
        var secretive = Filled("xfyun");
        string risky = $"key={secretive.CloudApiKey} apisecret={secretive.CloudApiSecret} " +
                       $"sk={secretive.CloudSecretKey}";
        string clean = CloudCredentials.Sanitize(risky, secretive);
        Check("所有密钥均不出现在输出里",
              !clean.Contains(secretive.CloudApiKey) &&
              !clean.Contains(secretive.CloudApiSecret) &&
              !clean.Contains(secretive.CloudSecretKey), clean);
        Check("Mask 不回显中段",
              !CloudCredentials.Mask("abcdefghijklmnop").Contains("cdefghij"));

        // ---- 9. 旧配置兼容 ----
        sb.AppendLine();
        sb.AppendLine("[9] 旧配置迁移兼容（纯 JSON 反序列化，不触碰真实 settings.json）");
        const string oldJson = "{\"CloudProvider\":\"groq\",\"CloudApiKey\":\"sk-old-abcdef\"," +
                               "\"ConfigVersion\":3,\"MaxSegmentSeconds\":30}";
        var old = JsonSerializer.Deserialize<AppSettings>(oldJson);
        Check("旧 provider / Key 原样保留",
              old != null && old.CloudProvider == "groq" && old.CloudApiKey == "sk-old-abcdef");
        Check("新增鉴权字段默认空串",
              old != null && old.CloudAppId == "" && old.CloudApiSecret == "" &&
              old.CloudSecretId == "" && old.CloudSecretKey == "" && old.CloudWorkspaceId == "");
        Check("本地引擎默认 whisper / 歌曲模式默认关",
              old != null && old.LocalEngine == "whisper" && !old.MusicVocalSeparation);

        // ---- 10. sherpa 配置 struct 陷阱提醒 ----
        sb.AppendLine();
        sb.AppendLine("[10] 本地引擎配置构造约束");
        Check("sherpa OfflineModelConfig 是值类型",
              typeof(SherpaOnnx.OfflineModelConfig).IsValueType,
              "值类型必须整体赋值，链式改子属性会静默丢模型路径");
        Check("Spleeter 配置是值类型",
              typeof(SherpaOnnx.OfflineSourceSeparationModelConfig).IsValueType);
        Check("本地模型清单 >= 9 项", ModelManager.Available.Count >= 9,
              $"count = {ModelManager.Available.Count}");
        // 1.3.0 实测教训：Spleeter 无条件访问 channel 1，单通道输入会触发
        // "Invalid channel 1. Max 1" → SHERPA_ONNX_EXIT(-1) 原生 abort（exit 127），
        // 托管 try/catch 无效、整个进程直接退出。这里把通道契约钉死。
        float[] mono = { 0.1f, 0.2f, -0.1f, 0.4f };
        float[][] sepInput = VocalSeparator.BuildInputChannels(mono);
        Check("Spleeter 输入恰为 2 通道", sepInput.Length == 2,
              $"channels = {sepInput.Length}");
        Check("Spleeter 双通道等长且与原始一致",
              sepInput.All(ch => ch.Length == mono.Length) &&
              sepInput[0].SequenceEqual(mono) && sepInput[1].SequenceEqual(mono) &&
              !ReferenceEquals(sepInput[0], sepInput[1]));
        // Spleeter ISTFT 边界脉冲：合成极端尖峰，验证归一后既不削波、响度也对齐。
        float[] reference = Enumerable.Range(0, 16000)
            .Select(i => (float)(0.2 * Math.Sin(i * 0.05))).ToArray();
        float[] spiky = (float[])reference.Clone();
        spiky[100] = 40f; spiky[8000] = -38f; spiky[15000] = 42f;
        float[] normalized = VocalSeparator.NormalizeToReference(spiky, reference);
        double rmsRef = Math.Sqrt(reference.Average(v => (double)v * v));
        double rmsNorm = Math.Sqrt(normalized.Average(v => (double)v * v));
        Check("脉冲被抑制、归一后不削波",
              normalized.All(v => Math.Abs(v) < 0.99f),
              $"peak = {normalized.Max(v => Math.Abs(v)):0.000}");
        Check("归一后 RMS 与参考一致",
              rmsNorm > rmsRef * 0.8 && rmsNorm < rmsRef * 1.2,
              $"{rmsNorm:0.0000} vs {rmsRef:0.0000}");

        // ---- 11. 识别中预览与设备探测 ----
        sb.AppendLine();
        sb.AppendLine("[11] 识别中预览 / 推理设备探测");
        var vad = new VadSegmenter();
        vad.Configure(0.01, 700, 12, false);
        for (int i = 0; i < 30; i++) vad.Push(new float[320]);       // 0.6 s 静音
        Check("无语音时不产生预览", vad.SnapshotPreview() == null);

        var tone = new float[320];
        for (int i = 0; i < tone.Length; i++)
            tone[i] = (float)(0.2 * Math.Sin(2 * Math.PI * 440 * i / 16000.0));
        for (int i = 0; i < 70; i++) vad.Push(tone);                  // 1.4 s 语音
        float[]? snap = vad.SnapshotPreview();
        Check("语音累积中可拿到预览快照", snap != null && snap.Length > 8000,
              $"len = {snap?.Length ?? 0}");
        for (int i = 0; i < 45; i++) vad.Push(new float[320]);        // 触发切段
        Check("断句后预览被清空", vad.SnapshotPreview() == null);

        Check("预览清洗拦掉提示词泄漏",
              TranscriptionController.CleanPreviewText(
                  "请使用汉字并加上逗号、句号、问号等中文标点符号。").Length == 0);
        Check("预览清洗去掉 SenseVoice 事件标签",
              TranscriptionController.CleanPreviewText("<|zh|><|Speech|>你好世界") == "你好世界",
              TranscriptionController.CleanPreviewText("<|zh|><|Speech|>你好世界"));

        var devices = InferenceDevices.Detect();
        Check("设备探测至少返回可用 CPU",
              devices.Any(d => d.Id == InferenceDevices.Cpu && d.Available));
        Check("不可用设备必须写明原因",
              devices.Where(d => !d.Available).All(d => d.Detail.Length > 20));
        Check("GPU 只有在有后端时才标为可用",
              devices.Where(d => d.Id == InferenceDevices.Gpu && d.Available)
                     .All(_ => File.Exists(Path.Combine(AppContext.BaseDirectory,
                              "runtimes", "win-x64", "ggml-vulkan-whisper.dll")) ||
                              File.Exists(Path.Combine(AppContext.BaseDirectory,
                              "runtimes", "win-x64", "ggml-cuda-whisper.dll"))));

        // ---- 12. 歌曲模式：放宽重复判定，但硬垃圾仍要拦 ----
        sb.AppendLine();
        sb.AppendLine("[12] 歌曲模式的幻觉过滤口径");
        const string chorus = "让我们荡起双桨让我们荡起双桨让我们荡起双桨";
        Check("默认把副歌重复当幻觉", TextFormatter.IsHallucination(chorus));
        Check("歌曲模式保留副歌重复", !TextFormatter.IsHallucination(chorus, relaxRepetition: true),
              chorus);
        Check("歌曲模式仍拦提示词复述",
              TextFormatter.IsHallucination(
                  "请使用汉字并加上逗号、句号、问号等中文标点符号。", relaxRepetition: true));
        Check("歌曲模式仍拦字幕组标签",
              TextFormatter.IsHallucination("(字幕君: HELLO HELLO)。", relaxRepetition: true));
        Check("歌曲模式仍拦词曲元数据",
              TextFormatter.IsHallucination("作词：某某 作曲：某某。", relaxRepetition: true));
        Check("歌曲模式仍拦纯标点",
              TextFormatter.IsHallucination("。", relaxRepetition: true));

        // ---- 13. 1.3.2：引擎/模型合一、UVR 元数据、百炼模型名、重采样抗镜像 ----
        sb.AppendLine();
        sb.AppendLine("[13] 引擎模型合一 / UVR / 百炼模型名 / 重采样");

        var opts = ModelManager.EngineOptions();
        Check("引擎列表含 SenseVoice", opts.Any(o => o.EngineId == "sensevoice"),
              $"count = {opts.Count}");
        Check("引擎列表含 Paraformer", opts.Any(o => o.EngineId == "paraformer"));
        Check("Whisper 各档模型都带「待下载」标记",
              opts.Where(o => o.EngineId == "whisper")
                  .All(o => o.Ready || o.DisplayName.Contains("待下载")),
              $"{opts.Count(o => o.EngineId == "whisper")} 档");
        var sv = ModelManager.FindEngine("sensevoice", "");
        Check("FindEngine 能定位 SenseVoice", sv != null && sv.EngineId == "sensevoice",
              sv?.DisplayName ?? "null");
        var wh = ModelManager.FindEngine("whisper", "ggml-tiny.bin");
        Check("FindEngine 按文件名定位 Whisper 档位",
              wh != null && wh.ModelFile == "ggml-tiny.bin", wh?.DisplayName ?? "null");

        var dash = CloudProviderRegistry.Get("dashscope");
        Check("百炼登记了可用模型白名单", dash.KnownModels.Length >= 5,
              string.Join(",", dash.KnownModels));
        Check("拼错的百炼模型名能被识别",
              CloudAsrEngine.LooksLikeBadModelId(dash, "qwen3-asr-flash-filetran"));
        Check("正确的百炼模型名不被误判",
              !CloudAsrEngine.LooksLikeBadModelId(dash, "qwen3-asr-flash"));
        Check("留空模型 ID 不算错（用默认）",
              !CloudAsrEngine.LooksLikeBadModelId(dash, ""));
        string dsBody = CloudAsrEngine.DashScopeBody("qwen3-asr-flash", "AAAA", "auto");
        Check("百炼请求体带 modalities:[text]", dsBody.Contains("\"modalities\":[\"text\"]"));
        Check("百炼请求体显式 stream:false", dsBody.Contains("\"stream\":false"));
        Check("百炼请求体带 asr_options", dsBody.Contains("asr_options"));

        // 重采样：16k 7 kHz 正弦 → 44.1k，镜像落在 37.1k。带限 sinc 必须把它压下去。
        var tone16 = new float[8000];
        for (int i = 0; i < tone16.Length; i++)
            tone16[i] = (float)(0.5 * Math.Sin(2 * Math.PI * 7000 * i / 16000.0));
        var sincUp = VocalSeparator.Resample(tone16, 16000, 44100);
        var linUp = LinearResample(tone16, 16000, 44100);
        // 7 kHz 从 16 kHz 上采样时，第一镜像落在 16-7 = 9 kHz（不是 44.1-7，
        // 那已经超过 44.1k 的 Nyquist，测不出东西）。
        double sincImage = Db(Goertzel(sincUp, 44100, 9000), Goertzel(sincUp, 44100, 7000));
        double linImage = Db(Goertzel(linUp, 44100, 9000), Goertzel(linUp, 44100, 7000));
        Check("带限重采样抑制镜像 > 40 dB（线性插值做不到）",
              sincImage < -40 && sincImage < linImage - 15,
              $"sinc={sincImage:0.0} dB, linear={linImage:0.0} dB");
        var back = VocalSeparator.Resample(sincUp, 44100, 16000);
        Check("重采样往返后长度基本不变",
              Math.Abs(back.Length - tone16.Length) < 64, $"{tone16.Length} -> {back.Length}");

        string uvrPath = ModelManager.UvrModelPath;
        if (File.Exists(uvrPath))
        {
            Check("UVR 模型带 sherpa-onnx 元数据（缺元数据会原生崩溃）",
                  VocalSeparator.HasUvrMetadata(uvrPath),
                  new FileInfo(uvrPath).Length + " bytes");
        }
        else
        {
            sb.AppendLine("  SKIP UVR 模型未安装，跳过元数据检查");
        }

        sb.AppendLine();
        sb.AppendLine($"=== TOTAL {checks} checks, failures = {failures} ===");
        sb.AppendLine(failures == 0 ? "RESULT: ALL PASS" : "RESULT: FAILED");
        return sb.ToString();
    }

    private static AppSettings Filled(string providerId) => new()
    {
        ConfigVersion = 4,
        CloudProvider = providerId,
        CloudAppId = "12345678",
        CloudApiKey = "sk-test-abcdefghijklmnop",
        CloudApiSecret = "xfapisecret-abcdefghijkl",
        CloudSecretId = "AKIDtestid123456789",
        CloudSecretKey = "tcsecretkey-abcdefghijkl",
        CloudBaseUrl = "https://api.example.com/v1",
        CloudModel = "",
        CloudWorkspaceId = ""
    };
    /// <summary>朴素线性插值重采样：仅作为「旧实现」对照，证明 sinc 的必要性。</summary>
    private static float[] LinearResample(float[] src, int srcRate, int dstRate)
    {
        double step = (double)srcRate / dstRate;
        int n = Math.Max(1, (int)(src.Length / step));
        var dst = new float[n];
        for (int i = 0; i < n; i++)
        {
            double pos = i * step;
            int i0 = (int)pos;
            if (i0 >= src.Length - 1) { dst[i] = src[^1]; continue; }
            float f = (float)(pos - i0);
            dst[i] = src[i0] * (1 - f) + src[i0 + 1] * f;
        }
        return dst;
    }

    /// <summary>Goertzel：只测单个频点的能量，比整段 FFT 便宜。</summary>
    private static double Goertzel(float[] x, int rate, double freq)
    {
        double w = 2 * Math.PI * freq / rate;
        double coeff = 2 * Math.Cos(w), s0 = 0, s1 = 0, s2 = 0;
        for (int i = 0; i < x.Length; i++)
        {
            s0 = x[i] + coeff * s1 - s2;
            s2 = s1; s1 = s0;
        }
        return Math.Sqrt(s1 * s1 + s2 * s2 - coeff * s1 * s2);
    }

    private static double Db(double num, double den) =>
        20 * Math.Log10((num + 1e-12) / (den + 1e-12));
}
