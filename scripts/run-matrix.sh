#!/bin/bash
ROOT="C:/Users/Jasson Han/WorkBuddy/2026-11-13-22-26-38"
T="$ROOT/testdata"
SONG="/c/Users/Jasson Han/OneDrive/Music/music/The 1999 - 雨停时分 After the Rain.flac"
cd "$ROOT"
for R in 1 2; do
  bash scripts/run-stream.sh "sv-song-r$R"      sensevoice auto "$SONG" 90 1 "$T/lyrics_rain.txt"
  bash scripts/run-stream.sh "sv-en-r$R"        sensevoice en   "$T/speech_en.wav" 60 0 "$T/speech_en.txt"
  bash scripts/run-stream.sh "sv-zh-r$R"        sensevoice zh   "$T/speech_zh.wav" 60 0 "$T/speech_zh.txt"
  bash scripts/run-stream.sh "pf-zh-r$R"        paraformer zh   "$T/speech_zh.wav" 60 0 "$T/speech_zh.txt"
  bash scripts/run-stream.sh "pf-song-r$R"      paraformer auto "$SONG" 90 1 "$T/lyrics_rain.txt"
  bash scripts/run-stream.sh "w-en-r$R"         "whisper:ggml-large-v3-turbo-q5_0.bin" en "$T/speech_en.wav" 60 0 "$T/speech_en.txt"
  bash scripts/run-stream.sh "w-zh-r$R"         "whisper:ggml-large-v3-turbo-q5_0.bin" zh "$T/speech_zh.wav" 60 0 "$T/speech_zh.txt"
  bash scripts/run-stream.sh "w-song-r$R"       "whisper:ggml-large-v3-turbo-q5_0.bin" en "$SONG" 90 1 "$T/lyrics_rain.txt"
done
echo "MATRIX DONE"
