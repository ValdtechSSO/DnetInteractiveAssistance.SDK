#!/usr/bin/env bash
# Compila la ayuda que se carga aparte en artifacts/widget. La sirve tools/local-host con --Product.
set -euo pipefail
cd "$(dirname "$0")/.."
# El compilador incremental puede conservar el motor anterior al cambiar
# una dependencia transitiva. Aísla los intermedios del módulo distribuible.
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
dotnet publish src/InteractiveAssistance.Widget -c Release -v quiet -nologo -m:1 \
    -p:Narration="${IA_NARRATION:-false}" \
    -p:Dictation="${IA_DICTATION:-false}" \
    -p:TinyASR="${IA_TINYASR:-false}" \
    --artifacts-path "$work" -o "${IA_WIDGET_DIR:-artifacts/widget}"
