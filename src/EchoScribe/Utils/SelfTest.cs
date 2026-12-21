using System.IO;
using System.Text;
using EchoScribe.Models;
using EchoScribe.Services;
using Whisper.net;

namespace EchoScribe.Utils;

/// <summary>无界面自检：验证 EXE 可运行、设备可枚举、模型存在、whisper 原生库可加载并推理。</summary>
public static class SelfTest
{
    public static string Run()
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== EchoScribe Self Test ===");
        sb.AppendLine($"Time      : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"OS        : {Environment.OSVersion.VersionString}");
        sb.AppendLine($"Runtime   : {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"BaseDir   : {AppContext.BaseDirectory}");
        sb.AppendLine($"CPU cores : {Environment.ProcessorCount}");
        sb.AppendLine();

        sb.AppendLine("[Render devices / 系统输出]");
        foreach (var d in AudioCaptureService.ListRenderDevices())
            sb.AppendLine($"  - {d.Name}  [{d.Id}]");
        sb.AppendLine("[Capture devices / 麦克风]");
        foreach (var d in AudioCaptureService.ListCaptureDevices())
            sb.AppendLine($"  - {d.Name}  [{d.Id}]");

        sb.AppendLine();
        sb.AppendLine("[Models]");
        foreach (var m in ModelManager.Available)
        {
            bool present = ModelManager.IsPresent(m.FileName);
            long size = present ? new FileInfo(ModelManager.Resolve(m.FileName)).Length : 0;
            sb.AppendLine($"  - {m.FileName,-26} {(present ? $"OK  {size} bytes" : "missing")}");
        }

        sb.AppendLine();
        sb.AppendLine("[Native libraries]");
        string native = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64");
        if (Directory.Exists(native))
        {
            foreach (string f in Directory.GetFiles(native, "*.dll"))
                sb.AppendLine($"  - {Path.GetFileName(f)}  ({new FileInfo(f).Length} bytes)");
        }
        else
        {
            sb.AppendLine("  !! runtimes/win-x64 not found");
        }

        sb.AppendLine();
        var settings = AppSettings.Load();
        var (modelFile, notice) = ModelManager.EnsureUsableModel(settings);
        sb.AppendLine($"Configured model : {modelFile}");
        sb.AppendLine($"Fallback notice  : {notice ?? "(none)"}");
        sb.AppendLine($"Language         : {settings.Language}");
        sb.AppendLine();

        sb.AppendLine("[Whisper native inference smoke test]");
        string modelPath = ModelManager.Resolve(modelFile);
        if (!File.Exists(modelPath))
        {
            sb.AppendLine($"  !! 模型不存在：{modelPath}");
            sb.AppendLine("SELFTEST FAIL");
            return sb.ToString();
        }

        try
        {
            using var factory = WhisperFactory.FromPath(modelPath);
            // 语言参数必须是两字母码；自动检测要用 WithLanguageDetection()。
            var builder = factory.CreateBuilder();
            if (settings.Language == "auto") builder.WithLanguageDetection();
            else builder.WithLanguage(settings.Language);
            using var processor = builder.Build();
            var silence = new float[16000];   // 1 秒静音
            using var wav = WavEncoder.ToWavStream(silence);
            int segments = 0;
            var task = Task.Run(async () =>
            {
                await foreach (var seg in processor.ProcessAsync(wav)) segments++;
            });
            if (!task.Wait(TimeSpan.FromSeconds(90)))
                throw new TimeoutException("推理超过 90 秒");
            sb.AppendLine($"  OK：原生库已加载，推理完成，输出段数 = {segments}");
            sb.AppendLine("SELFTEST PASS");
        }
        catch (Exception ex)
        {
            sb.AppendLine("  FAILED: " + ex);
            sb.AppendLine("SELFTEST FAIL");
        }

        return sb.ToString();
    }
}
