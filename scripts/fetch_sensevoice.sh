#!/usr/bin/env bash
# 1.3.0：多线程下载 SenseVoice int8 离线 ASR 模型（中文 CER 远低于 whisper-small）
# hf-mirror 支持 Range（实测 206 Partial Content），12 并发分块下载后校验合并。
set -e
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"

DIR="assets/models/sensevoice"
NAME="model.int8.onnx"
OUT="$DIR/$NAME"
BASE="https://hf-mirror.com/csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17/resolve/main"
SIZE=239233841
PARTS=12
PARTDIR="tools/svparts"

mkdir -p "$DIR" "$PARTDIR"
rm -f "$PARTDIR"/sv.*

echo "downloading SenseVoice model.int8.onnx ($SIZE bytes, $PARTS parts)"
CHUNK=$(( (SIZE + PARTS - 1) / PARTS ))
for i in $(seq 0 $((PARTS - 1))); do
  s=$(( i * CHUNK ))
  e=$(( s + CHUNK - 1 ))
  if [ "$e" -ge "$SIZE" ]; then e=$(( SIZE - 1 )); fi
  (
    for attempt in 1 2 3 4; do
      curl -sL --fail --retry 2 --max-time 300 -r "$s-$e" -o "$PARTDIR/sv.$i" "$BASE/$NAME" && break
      sleep 2
    done
  ) &
done
wait

python - <<'PY'
import os
parts, out, size, n = 'tools/svparts', 'assets/models/sensevoice/model.int8.onnx', 239233841, 12
chunk = (size + n - 1) // n
with open(out, 'wb') as w:
    for i in range(n):
        p = f'{parts}/sv.{i}'
        expect = min(chunk, size - i * chunk)
        got = os.path.getsize(p) if os.path.exists(p) else 0
        if got != expect:
            raise SystemExit(f'part {i} size {got} != {expect}')
        with open(p, 'rb') as f:
            w.write(f.read())
assert os.path.getsize(out) == size, 'merged size mismatch'
print('merged bytes:', os.path.getsize(out))
PY

curl -sL --fail --retry 3 -o "$DIR/tokens.txt" "$BASE/tokens.txt"
echo "tokens.txt bytes: $(wc -c < "$DIR/tokens.txt")"
ls -lh "$DIR"
