#!/bin/bash
# 把 Whisper 的 Vulkan 后端装进发布目录（1.3.7 起）。
#
# 为什么需要单独一步：whisper.net 的原生库在 runtimes/win-x64/ 下由 NuGet 包提供，
# publish 阶段会把那个目录重新覆盖一遍，MSBuild 的 Copy Target 顶不住，
# 所以放在 publish **之后**执行最稳（`scripts/build-1.3.7.sh` 里已串好）。
#
# 用法: bash scripts/patch-vulkan.sh build/publish-1.3.7
set -e
DIR="${1:?用法: patch-vulkan.sh <发布目录>}"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
SRC="$ROOT/src/EchoScribe/lib/native/vulkan"

for f in ggml-vulkan-whisper.dll ggml-whisper.dll; do
  cp -f "$SRC/$f" "$DIR/runtimes/win-x64/$f"
  cp -f "$SRC/$f" "$DIR/$f"
  echo "  $f -> $DIR"
done
echo "Vulkan 后端已就位（--gpu-test 应报 4.7x）"
