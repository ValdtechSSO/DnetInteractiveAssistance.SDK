#!/usr/bin/env bash
# Todas las comprobaciones locales. Requisitos: SDK .NET 11.0.1xx, tools/pack-dnet.sh ejecutado, Docker y Chromium de Playwright 1.61.
set -euo pipefail
cd "$(dirname "$0")/.."
logs="$(mktemp -d)"; trap 'rm -rf "$logs"' EXIT
dotnet build tests/Integration.Tests -v quiet -nologo > "$logs/build" || { cat "$logs/build"; exit 1; }
pids=()
for t in Protocol Core Integration DnetAdapter; do dotnet test "tests/$t.Tests" -nologo -v quiet > "$logs/$t" 2>&1 & pids+=("$t:$!"); done
failed=0
for p in "${pids[@]}"; do wait "${p#*:}" || failed=1; grep -E "\[FAIL\]|error|Passed!|Failed!" "$logs/${p%%:*}" || true; done
[[ $failed == 0 ]] || exit 1
# Solo el intérprete léxico: no llama a ningún modelo. Falla si el corrector es incoherente o se ofrece algo sin permiso.
dotnet run --project evaluation/AssistanceEval -- intents
tests/run-wasm-conformance.sh
tests/run-guide.sh
tests/run-functional-map.sh
tests/run-package-consumer.sh
