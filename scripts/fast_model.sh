#!/usr/bin/env bash
# 多线程 Range 分块下载中文说话人嵌入 ONNX 模型（GitHub release 单连接很慢）
set -e
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"

NAME="3dspeaker_speech_eres2net_base_sv_zh-cn_3dspeaker_16k.onnx"
URL="https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/$NAME"
OUT="assets/models/$NAME"
SIZE=39593761
PARTS=12
PARTDIR="tools/modelparts"

mkdir -p "$PARTDIR" assets/models
rm -f "$PARTDIR"/m.*

FINAL=$(curl -sIL -o /dev/null -w '%{url_effective}' --max-time 30 "$URL")
echo "final host: $(echo "$FINAL" | cut -d/ -f3)"

CHUNK=$(( (SIZE + PARTS - 1) / PARTS ))
for i in $(seq 0 $((PARTS - 1))); do
  s=$(( i * CHUNK ))
  e=$(( s + CHUNK - 1 ))
  if [ "$e" -ge "$SIZE" ]; then e=$(( SIZE - 1 )); fi
  (
    for attempt in 1 2 3 4; do
      curl -sL --fail --retry 2 -r "$s-$e" -o "$PARTDIR/m.$i" "$FINAL" && break
      sleep 1
    done
  ) &
done
wait

python - <<'PY'
import os
parts, out, size = 'tools/modelparts', 'assets/models/3dspeaker_speech_eres2net_base_sv_zh-cn_3dspeaker_16k.onnx', 39593761
chunk = (size + 11) // 12
with open(out, 'wb') as w:
    for i in range(12):
        p = f'{parts}/m.{i}'
        expect = min(chunk, size - i * chunk)
        got = os.path.getsize(p) if os.path.exists(p) else 0
        if got != expect:
            raise SystemExit(f'part {i} size {got} != {expect}')
        with open(p, 'rb') as f:
            w.write(f.read())
print('merged bytes:', os.path.getsize(out))
assert os.path.getsize(out) == size
PY

ls -lh "$OUT"
