"""组装 1.3.9 可选 GPU 加速包 + 一份「已启用 GPU」的绿色版验证目录。

输入：
  build/downloads/ort-gpu-win-1.28.0.nupkg        ORT 1.28.0 CUDA 构建
  build/reports/1.3.9/gpuprobe/cudnn*.dll         cuDNN 9.17 CUDA13（范围下载所得）
  Ollama 自带 cuda_v13/*.dll                      CUDA runtime（安装脚本复用，不进 zip）
  build/publish-1.3.9/                            主发布目录

输出：
  build/gpu-pack-1.3.9/                           加速包内容（不含 CUDA runtime 大 DLL）
  build/installer/EchoScribe-GPU-Pack-1.3.9.zip
  build/publish-1.3.9-gpu/                        完整 GPU 绿色版，用于 A/B 实测
"""
import glob
import json
import os
import shutil
import zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PACK = os.path.join(ROOT, "build", "gpu-pack-1.3.9")
GPUPUB = os.path.join(ROOT, "build", "publish-1.3.9-gpu")
PUB = os.path.join(ROOT, "build", "publish-1.3.9")
NUPKG = os.path.join(ROOT, "build", "downloads", "ort-gpu-win-1.28.0.nupkg")


def find_cudnn():
    """自动定位已下载的 cuDNN 目录。

    踩过的坑：这里的路径原本写死成 build/reports/<当前版本>/gpuprobe，
    升级版本号后那个目录并不存在，glob 静默返回空 —— 打出来的包少 407 MiB
    cuDNN，装上去只会报 cudnn64_9.dll 缺失。所以改成「哪个版本下载过就用哪个」。
    """
    for cand in sorted(glob.glob(os.path.join(ROOT, "build", "reports", "*", "gpuprobe")),
                       reverse=True):
        if os.path.exists(os.path.join(cand, "cudnn64_9.dll")):
            return cand
    return os.path.join(ROOT, "build", "reports", "gpuprobe")


CUDNN = find_cudnn()
OLLAMA = r"C:\Users\Jasson Han\AppData\Local\Programs\Ollama\lib\ollama\cuda_v13"
ZIP = os.path.join(ROOT, "build", "installer", "EchoScribe-GPU-Pack-1.3.9.zip")

os.makedirs(PACK, exist_ok=True)

# 1) ORT 1.28.0 CUDA 构建
with zipfile.ZipFile(NUPKG) as z:
    for n in z.namelist():
        if n.startswith("runtimes/win-x64/native/") and n.endswith(".dll"):
            base = os.path.basename(n)
            with open(os.path.join(PACK, base), "wb") as f:
                f.write(z.read(n))
            print("ORT  ", base)

# 2) cuDNN 9.17 CUDA13
cudnn_files = glob.glob(os.path.join(CUDNN, "cudnn*.dll"))
if len(cudnn_files) < 5:
    raise SystemExit(
        f"cuDNN 不完整：{CUDNN} 只找到 {len(cudnn_files)} 个 DLL。"
        "先用 scripts/fetch-cudnn-dll.py 下载，再重建。")
for p in cudnn_files:
    shutil.copy2(p, PACK)
    print("cuDNN", os.path.basename(p))

# 3) 安装脚本与说明
shutil.copy2(os.path.join(ROOT, "scripts", "install-gpu-backend.ps1"), PACK)
with open(os.path.join(PACK, "README.txt"), "w", encoding="utf-8") as f:
    f.write("""EchoScribe 1.3.9 可选 GPU 加速包
================================

主安装包不含这些大 DLL，默认纯 CPU 也能正常工作。装了这个包后，
设置页「ONNX 加速后端」的「智能分配 / CUDA」两个选项才会亮起。

安装：
  1. 先正常退出 EchoScribe（DLL 被占用时无法覆盖，脚本不会强杀进程）。
  2. 在本目录执行：
     powershell -ExecutionPolicy Bypass -File .\\install-gpu-backend.ps1 -AppDir "<EchoScribe 安装目录>"
  3. 重新启动 EchoScribe，设置页选「智能分配（推荐）」。

内容：
  onnxruntime.dll                      ORT 1.28.0 CUDA13 构建（替换 CPU 版，自动备份）
  onnxruntime_providers_cuda.dll      CUDA EP（255 MiB）
  cudnn*.dll                          cuDNN 9.17.0.29 CUDA13
  install-gpu-backend.ps1             安装脚本

未打包的部分：CUDA 13 运行库（cublasLt64_13.dll 约 478 MiB 等），
安装脚本会复用本机 Ollama 的 %LOCALAPPDATA%\\Programs\\Ollama\\lib\\ollama\\cuda_v13 目录；
没有 Ollama 时需要自行安装 CUDA 13 Toolkit。

实测（8 秒音频，RTX 5070 Ti）：
  UVR 人声分离   CPU 7055 ms / CPU 累计 27984 ms  ->  CUDA 628/293 ms / CPU 1500 ms
  3D-Speaker 声纹 CPU 145 ms                       ->  CUDA 稳态 12 ms
  SenseVoice     CPU 100 ms                        ->  CUDA 119 ms（反而略慢，故留 CPU）
""")

# 4) 标记文件模板
mark = {
    "ort": "onnxruntime 1.28.0 CUDA13 EP",
    "cudnn": "9.17.0.29 cuda13",
    "cuda": "CUDA 13 runtime from Ollama",
    "installed": "2026-11-15",
}

# 5) 完整 GPU 绿色版：复制主发布目录，再放入 GPU DLL + CUDA runtime + 标记
# 增量覆盖，不整目录删除：GPU 版目录里已有 GPU DLL / 报告，删了再复制既慢又容易触发批量删除保护。
shutil.copytree(PUB, GPUPUB, dirs_exist_ok=True)
for p in glob.glob(os.path.join(PACK, "*.dll")):
    shutil.copy2(p, GPUPUB)
for p in glob.glob(os.path.join(OLLAMA, "*.dll")):
    if os.path.basename(p).startswith(("cublas", "cudart", "nvrtc", "nvJitLink")):
        shutil.copy2(p, GPUPUB)
with open(os.path.join(GPUPUB, "gpu-backend.json"), "w", encoding="utf-8") as f:
    json.dump(mark, f, ensure_ascii=False, indent=2)
print("GPU 绿色版:", GPUPUB)

# 6) 加速包 zip（DLL 本身已压缩，用 stored 更快、也不会二次膨胀）
if os.path.exists(ZIP):
    os.remove(ZIP)
with zipfile.ZipFile(ZIP, "w", zipfile.ZIP_STORED, allowZip64=True) as z:
    for name in sorted(os.listdir(PACK)):
        p = os.path.join(PACK, name)
        if os.path.isfile(p):
            z.write(p, name)
print("加速包:", ZIP, round(os.path.getsize(ZIP) / 1048576, 1), "MiB")
