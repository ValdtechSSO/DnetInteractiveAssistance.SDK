#!/usr/bin/env bash
# No credentials, real microphone, uploads or model downloads.
set -euo pipefail
cd "$(dirname "$0")/.."
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
export PLAYWRIGHT_PACKAGE="${PLAYWRIGHT_PACKAGE:-${NUGET_PACKAGES:-$HOME/.nuget/packages}/microsoft.playwright/1.61.0/.playwright/package}"
IA_WIDGET_DIR="$work/widget" IA_NARRATION=true IA_DICTATION=true IA_TINYASR=true tools/build-widget.sh
node tests/dictation-silence.cjs chromium
node tests/stt3-widget.cjs "$work/widget" chromium
if [[ -z "${TINYASR_ASSETS:-}" ]]; then
    echo "Optional TinyASR recognition skipped. Set TINYASR_ASSETS to the verified model directory."
    exit 0
fi
corpus="${TINYASR_FIXTURES:-$work/clips}"
if [[ -z "${TINYASR_FIXTURES:-}" ]]; then
    mkdir "$corpus"
    synthesize() {
        say -v "$1" -o "$work/$2.aiff" "$3"
        ffmpeg -loglevel error -i "$work/$2.aiff" -af 'adelay=300:all=1,apad=pad_dur=0.5' -ac 1 -c:a libopus "$corpus/$2-create-02-clean.webm"
    }
    synthesize Mónica es-ES '¿Cómo añado tres clientes?'
    synthesize Samantha en-US 'How do I add three customers?'
    ffmpeg -loglevel error -f lavfi -i anullsrc=r=48000:cl=mono -t 2 -c:a libopus "$corpus/es-ES-control-silence.webm"
fi
node tests/tinyasr-widget.cjs chromium "$work/widget" "$TINYASR_ASSETS" "$corpus"
