#!/bin/bash
# 多线程分块下载 .NET 8 SDK（服务器支持 HTTP Range / 206）
set -u
ROOT="/c/Users/Jasson Han/WorkBuddy/2026-11-13-22-26-38"
TOOLS="$ROOT/tools"
URL="https://builds.dotnet.microsoft.com/dotnet/Sdk/8.0.416/dotnet-sdk-8.0.416-win-x64.zip"
SIZE=285854895
N=12
CHUNK=$(( (SIZE + N - 1) / N ))

cd "$TOOLS" || exit 1
mkdir -p parts
echo "[fast_sdk] starting $N parallel chunks, total $SIZE bytes"

for i in $(seq 0 $((N-1))); do
  S=$((i * CHUNK))
  E=$((S + CHUNK - 1))
  [ "$E" -ge "$SIZE" ] && E=$((SIZE - 1))
  curl -sS --fail --retry 4 --retry-delay 2 \
       -r "${S}-${E}" -o "parts/sdk.${i}" "$URL" &
done
wait

echo "[fast_sdk] verifying chunks"
OK=1
for i in $(seq 0 $((N-1))); do
  S=$((i * CHUNK))
  E=$((S + CHUNK - 1))
  [ "$E" -ge "$SIZE" ] && E=$((SIZE - 1))
  EXPECT=$((E - S + 1))
  if [ -f "parts/sdk.${i}" ]; then
    ACTUAL=$(stat -c %s "parts/sdk.${i}")
  else
    ACTUAL=0
  fi
  if [ "$ACTUAL" -ne "$EXPECT" ]; then
    echo "  part $i: got $ACTUAL expected $EXPECT"
    OK=0
  fi
done

if [ "$OK" -ne 1 ]; then
  echo "[fast_sdk] FAILED: chunk size mismatch"
  exit 1
fi

: > sdk-fast.zip
for i in $(seq 0 $((N-1))); do
  cat "parts/sdk.${i}" >> sdk-fast.zip
done
FINAL=$(stat -c %s sdk-fast.zip)
echo "[fast_sdk] merged sdk-fast.zip = $FINAL bytes"
[ "$FINAL" -eq "$SIZE" ] || { echo "[fast_sdk] size mismatch"; exit 1; }

echo "[fast_sdk] extracting..."
python -c "import zipfile,sys; z=zipfile.ZipFile(r'$TOOLS/sdk-fast.zip'); z.extractall(r'$TOOLS/dotnet-sdk'); print('extracted', len(z.namelist()), 'entries')"
if [ -f "$TOOLS/dotnet-sdk/dotnet.exe" ]; then
  echo "[fast_sdk] DONE: $TOOLS/dotnet-sdk/dotnet.exe"
  "$TOOLS/dotnet-sdk/dotnet.exe" --version
else
  echo "[fast_sdk] FAILED: dotnet.exe missing"
  exit 1
fi
