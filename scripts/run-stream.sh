#!/bin/bash
# 用法: run-stream.sh <name> <engine> <lang> <file> <duration> [sep] [ref]
set -e
NAME=$1; ENGINE=$2; LANG=$3; FILE=$4; DUR=$5; SEP=${6:-0}; REF=${7:-}
ROOT="C:/Users/Jasson Han/WorkBuddy/2026-11-13-22-26-38"
cd "$ROOT/build/publish-1.3.6"
export ECHOSCRIBE_TEST_FILE="$FILE"
export ECHOSCRIBE_TEST_ENGINE="$ENGINE"
export ECHOSCRIBE_TEST_LANG="$LANG"
export ECHOSCRIBE_TEST_DURATION="$DUR"
export ECHOSCRIBE_TEST_SEPARATE="$SEP"
export ECHOSCRIBE_TEST_REF="$REF"
./EchoScribe.exe --stream-test >/dev/null 2>&1
cp stream-test.txt "$ROOT/build/reports/1.3.6/stream-$NAME.txt"
grep -E "^\[(性能|定稿|结构|重复)\]|关键词召回|整行命中|CER" "$ROOT/build/reports/1.3.6/stream-$NAME.txt" | sed "s/^/$NAME | /"
