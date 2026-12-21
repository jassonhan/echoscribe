# 回声听写 EchoScribe

系统音频 + 麦克风实时语音转文字，完全本地离线运行（Windows / WPF / .NET 8）。

- **WASAPI 回环捕获**：直接读取电脑正在播放的声音，不需要虚拟声卡或「立体声混音」
- **本地引擎**：Whisper（whisper.cpp，支持 Vulkan GPU 加速）与 SenseVoice（sherpa-onnx）
- **实时字幕 + 转写草稿**：草稿与实时字幕使用同一个模型；可选「停止后精修」（整段重解码）
- **增强**：说话人分离（3D-Speaker）、音乐人声分离（UVR MDX-Net / Spleeter）、词级点选查释义
- **词级点选**：转写草稿里点英文词查释义（WordCore 开放 API，可选）
- **1.3.21 起**：稳定前缀保护（LocalAgreement 思想），已经吐出的正确答案不再被后续轮次改写/删掉

## 目录

| 路径 | 说明 |
| --- | --- |
| `src/EchoScribe/` | WPF 应用源码（C# / XAML） |
| `src/EchoScribe/lib/` | 原生依赖库（onnxruntime、sherpa-onnx、whisper Vulkan） |
| `scripts/` | 构建、打包（Inno Setup）、评测与回归脚本 |
| `docs/` | 架构设计、使用说明、回归测试、构建日志 |
| `testdata/` | 回归音频与参考文本（`asr-eval` 20 条题集） |
| `assets/icon.ico` | 应用图标 |

> 模型文件（Whisper / SenseVoice / Spleeter / UVR / 3D-Speaker，合计约 550 MB）与 .NET SDK、
> Inno Setup 等第三方工具体积过大，未纳入仓库，需按 `scripts/` 中的说明获取或从旧安装包里提取。

## 构建

```powershell
# 需要 .NET 8 SDK（脚本默认使用 tools\dotnet-sdk，可自行安装后改路径）
powershell -ExecutionPolicy Bypass -File scripts\build.ps1             # 发布 + 打安装包
powershell -ExecutionPolicy Bypass -File scripts\build.ps1 -SkipInstaller  # 只发布
```

产物：`build\publish\EchoScribe.exe`、`build\installer\EchoScribe-Setup-<版本>.exe`。

## 回归自测

```powershell
EchoScribe.exe --ui-audit        # 界面审计（布局/坐标/状态恢复等断言）
EchoScribe.exe --restart-test    # 聆听中切换模型/设备的重启链路
EchoScribe.exe --commit-test     # 定稿规则、防塌缩、去重、稳定前缀
EchoScribe.exe --swallow-test    # 真实引擎 + 真实音频的吞字对比（设置 ECHOSCRIBE_SWALLOW_FILE）
```

详见 `docs/回归测试.md`。

## 当前版本

1.3.21 —— 详见 `scripts/EchoScribe.iss` 顶部的版本变更记录与 `docs/构建日志.md`。
