#!/usr/bin/env bash
# SUI-4. Publica el producto, valida el widget y arranca la variante local aislada.
set -euo pipefail
cd "$(dirname "$0")/.."
export ASPNETCORE_ENVIRONMENT=Production DOTNET_ENVIRONMENT=Production LlmProviderConfig__ApiKey=''
unset FUNCTIONALMAP_DATABASE IA_E2E_SERVER IA_GUIDE_CLIENT
export IA_E2E_BROWSER=chromium
export IA_E2E_MAP="$PWD/artifacts/map.json"
export IA_E2E_CLIENT="$PWD/samples/fictional-saas/Client/bin/Release/net10.0-netwasm/publish"
export SEMATRAIL_OBSERVER="$PWD/tests/sematrail-observe.mjs"
export SEMATRAIL_ROOT="$(cd "${SEMATRAIL_ROOT:-../SemaTrail}" && pwd)"
export SEMATRAIL_TS_CLIENT="$SEMATRAIL_ROOT/examples/minimal-consumer-ts/client.ts"
export SEMATRAIL_TRACE_DIR="$PWD/artifacts/sematrail/browser"
export SEMATRAIL_TRIAL_SERVER="$PWD/samples/fictional-saas/Trial/bin/Release/net10.0/FictionalSaas.Trial"
npm --prefix "$SEMATRAIL_ROOT" run check
if [[ "${1:-}" != --reuse-client ]]; then
    tests/run-e2e.sh --filter 'FullyQualifiedName!~GuidedAppTests&FullyQualifiedName!~PageLocatorTests&FullyQualifiedName!~SemaTrailBrowserTests'
fi
dotnet build samples/fictional-saas/Trial -c Release -v quiet
if grep -Eiq 'OpenAI|\.Jev/|\.Agent\.Model/' "$SEMATRAIL_TRIAL_SERVER.deps.json"; then
    echo 'La prueba incluye dependencias opcionales.' >&2
    exit 1
fi
if [[ "${SEMATRAIL_TRIAL_AOT:-0}" == 1 ]]; then
    dotnet publish samples/fictional-saas/Trial -c Release -p:PublishAot=true -p:IlcTreatWarningsAsErrors=true \
        -p:ILLinkTreatWarningsAsErrors=true -o "$PWD/artifacts/sematrail/trial-aot" -v quiet
    export SEMATRAIL_TRIAL_SERVER="$PWD/artifacts/sematrail/trial-aot/FictionalSaas.Trial"
fi
dotnet test tests/E2E.Tests -nologo -v minimal --filter 'FullyQualifiedName~SemaTrailBrowserTests'
# Compara los efectos compartidos, sin condicionar el número de lecturas ni los tiempos de render.
reference=tests/Protocol.Fixtures/sematrail-0.3.0/sui4-guide.txt
diff -u "$reference" "$SEMATRAIL_TRACE_DIR/widget.txt"
for order in A-first B-first; do
    test -f "$SEMATRAIL_TRACE_DIR/$order-B.txt" && [[ ! -s "$SEMATRAIL_TRACE_DIR/$order-B.txt" ]] || exit 1
    grep -E '^(highlight |explain |waitForUser$)' "$SEMATRAIL_TRACE_DIR/$order-A.txt" | diff -u "$reference" -
done
