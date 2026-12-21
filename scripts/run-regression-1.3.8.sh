#!/bin/bash
# EchoScribe 1.3.9 回归矩阵：在指定发布目录跑全部自检，报告归档到指定目录。
# 用法: bash scripts/run-regression-1.3.9.sh <publish-dir> <report-dir>
set -u
ROOT="C:/Users/Jasson Han/WorkBuddy/2026-11-13-22-26-38"
PUB="${1:-$ROOT/build/publish-1.3.9}"
OUT="${2:-$ROOT/build/reports/1.3.9}"
cd "$ROOT" || exit 1
mkdir -p "$OUT"
EXE="$PUB/EchoScribe.exe"

MODES="--selftest --ui-audit --gui-smoke --provider-test --speaker-test --file-test --speaker-file-test --pipeline-test --engine-test --preview-test --commit-test --ui-shot --gpu-test --mem-probe --lifecycle-test"
PASS=0
FAIL=0
for m in $MODES; do
  name="${m#--}.txt"
  # --ui-shot 把截图写到「当前工作目录」，必须在发布目录里启动；
  # 其它模式要读项目根的 testdata/，从根目录启动。
  if [ "$m" = "--ui-shot" ]; then
    (cd "$PUB" && timeout 420 ./EchoScribe.exe --ui-shot >/dev/null 2>&1)
    code=$?
  else
    timeout 420 "$EXE" "$m" >/dev/null 2>&1
    code=$?
  fi
  src="$PUB/$name"
  if [ -f "$src" ]; then cp -f "$src" "$OUT/$name"; fi
  if [ "$code" -eq 0 ] && [ -f "$src" ]; then
    # 报告里出现 FAIL / failures > 0 视为不通过
    if grep -aqE 'FAIL|failures = [1-9]|RESULT: FAIL' "$src"; then
      echo "FAIL  $m (报告含失败项)"; FAIL=$((FAIL+1))
    else
      echo "PASS  $m"; PASS=$((PASS+1))
    fi
  else
    echo "FAIL  $m (exit=$code / 无报告)"; FAIL=$((FAIL+1))
  fi
done
# 三张界面截图
for f in ui-shot.png ui-shot-settings.png ui-shot-hidden.png; do
  [ -f "$PUB/$f" ] && cp -f "$PUB/$f" "$OUT/$f"
done
echo "REGRESSION: PASS=$PASS FAIL=$FAIL"
[ "$FAIL" -eq 0 ]
