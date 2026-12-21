#!/bin/bash
# 补齐 SDK 分块（对不完整块只下载剩余区间，4 线程），合并并解压
set -u
ROOT="/c/Users/Jasson Han/WorkBuddy/2026-11-13-22-26-38"
TOOLS="$ROOT/tools"
URL="https://builds.dotnet.microsoft.com/dotnet/Sdk/8.0.416/dotnet-sdk-8.0.416-win-x64.zip"
SIZE=285854895
N=12
CHUNK=$(( (SIZE + N - 1) / N ))

cd "$TOOLS" || exit 1
mkdir -p parts/fix

for i in $(seq 0 $((N-1))); do
  P="parts/sdk.${i}"
  S=$((i * CHUNK))
  E=$((S + CHUNK - 1)); [ "$E" -ge "$SIZE" ] && E=$((SIZE - 1))
  EXPECT=$((E - S + 1))
  HAVE=0; [ -f "$P" ] && HAVE=$(stat -c %s "$P")
  if [ "$HAVE" -eq "$EXPECT" ]; then continue; fi

  REMAIN=$((EXPECT - HAVE))
  T=4
  SEG=$(( (REMAIN + T - 1) / T ))
  echo "[finish] part $i: have $HAVE / $EXPECT, fetching $REMAIN bytes with $T threads"

  for j in $(seq 0 $((T-1))); do
    A=$((S + HAVE + j * SEG))
    B=$((A + SEG - 1)); [ "$B" -gt "$E" ] && B=$E
    F="parts/fix/p${i}.${j}"
    if [ "$A" -gt "$E" ]; then : > "$F"; continue; fi
    curl -sS --fail --retry 4 --retry-delay 1 -r "${A}-${B}" -o "$F" "$URL" &
  done
  wait

  : > "${P}.full"
  [ -f "$P" ] && cat "$P" >> "${P}.full"
  for j in $(seq 0 $((T-1))); do cat "parts/fix/p${i}.${j}" >> "${P}.full"; done
  GOT=$(stat -c %s "${P}.full")
  if [ "$GOT" -ne "$EXPECT" ]; then
    echo "[finish] FAILED part $i: $GOT != $EXPECT"; exit 1
  fi
  mv -f "${P}.full" "$P"
  echo "[finish] part $i OK"
done

echo "[finish] merging all parts"
: > sdk-fast.zip
for i in $(seq 0 $((N-1))); do cat "parts/sdk.${i}" >> sdk-fast.zip; done
FINAL=$(stat -c %s sdk-fast.zip)
echo "[finish] zip size = $FINAL"
[ "$FINAL" -eq "$SIZE" ] || { echo "[finish] FAILED zip size"; exit 1; }

echo "[finish] extracting to tools/dotnet-sdk"
python -c "import zipfile; z=zipfile.ZipFile('sdk-fast.zip'); z.extractall('dotnet-sdk'); print('entries:',len(z.namelist()))"
if [ -f "$TOOLS/dotnet-sdk/dotnet.exe" ]; then
  "$TOOLS/dotnet-sdk/dotnet.exe" --version
  echo "[finish] DONE"
else
  echo "[finish] FAILED: dotnet.exe missing"; exit 1
fi
