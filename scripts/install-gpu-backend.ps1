# EchoScribe 1.3.9 可选 GPU 加速包安装脚本
# 用法（在本文件所在目录打开 PowerShell）：
#   powershell -ExecutionPolicy Bypass -File .\install-gpu-backend.ps1 -AppDir "C:\Users\Jasson Han\AppData\Local\Programs\EchoScribe"
#
# 作用：把 CUDA 版 ONNX Runtime 覆盖到程序目录，放入 CUDA EP / cuDNN / CUDA runtime DLL，
# 并写 gpu-backend.json 标记。程序启动检测到标记后，「智能分配」才会真正启用。
# 不会结束任何进程；若 EchoScribe 正在运行，DLL 被占用时会明确报错并要求先退出程序。
param(
    [string] $AppDir = "C:\Users\Jasson Han\AppData\Local\Programs\EchoScribe"
)

$ErrorActionPreference = 'Stop'
$pack = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not (Test-Path $AppDir)) { throw "找不到程序目录：$AppDir" }

$running = Get-Process -Name EchoScribe -ErrorAction SilentlyContinue
if ($running) {
    throw "EchoScribe 正在运行（PID $($running.Id -join ',')）。请先正常退出程序再运行本脚本；脚本不会强制结束进程。"
}

$ort = Join-Path $AppDir 'onnxruntime.dll'
$gpuOrt = Join-Path $pack 'onnxruntime.dll'
if (-not (Test-Path $gpuOrt)) { throw "加速包里缺 onnxruntime.dll" }
if (Test-Path $ort) {
    $backup = Join-Path $AppDir 'onnxruntime.cpu.dll.bak'
    if (-not (Test-Path $backup)) { Copy-Item -Path $ort -Destination $backup -Force }
}

$copied = 0
Get-ChildItem -Path $pack -File -Filter '*.dll' | ForEach-Object {
    Copy-Item -Path $_.FullName -Destination (Join-Path $AppDir $_.Name) -Force
    $copied++
}

# CUDA 13 运行库（cublasLt64_13.dll 约 478 MB）不随加速包分发：
# 本机装了 Ollama 的话直接复用它的 cuda_v13 目录，省掉一次大文件传输。
$ollama = Join-Path $env:LOCALAPPDATA 'Programs\Ollama\lib\ollama\cuda_v13'
if (-not (Test-Path (Join-Path $AppDir 'cublasLt64_13.dll'))) {
    if (-not (Test-Path $ollama)) {
        throw "缺 cublasLt64_13.dll，且未找到 Ollama 的 CUDA 运行库（$ollama）。请先安装 Ollama 或 CUDA 13 Toolkit。"
    }
    Get-ChildItem -Path $ollama -File -Filter '*.dll' |
        Where-Object { $_.Name -match '^(cublas|cudart|nvrtc|nvJitLink)' } |
        ForEach-Object {
            Copy-Item -Path $_.FullName -Destination (Join-Path $AppDir $_.Name) -Force
            $copied++
        }
}

$mark = Join-Path $AppDir 'gpu-backend.json'
@{
    ort      = 'onnxruntime 1.28.0 CUDA13 EP'
    cudnn    = '9.17.0.29 cuda13'
    cuda     = 'CUDA 13 runtime (cublas/cudart)'
    installed = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
} | ConvertTo-Json | Set-Content -Path $mark -Encoding UTF8

Write-Host "已安装 GPU 加速运行库：$copied 个 DLL -> $AppDir"
Write-Host "标记：$mark"
Write-Host '请重新启动 EchoScribe，设置页「ONNX 加速后端」选「智能分配（推荐）」。'
Write-Host '如需还原：把 onnxruntime.cpu.dll.bak 改回 onnxruntime.dll 并删除 gpu-backend.json。'
