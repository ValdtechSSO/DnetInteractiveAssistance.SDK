#!/usr/bin/env bash
# De una app que no registra ningún control a una ayuda que la explica: grafo de su código, guía comprobada contra él, controles generados y
# recorrido en un navegador real. IA_E2E_BROWSER=chromium|firefox|webkit.
set -euo pipefail
cd "$(dirname "$0")/.."
app=samples/guided; out="$(mktemp -d)"; server=""
trap '[[ -z "$server" ]] || kill "$server" 2>/dev/null; rm -rf "$out"' EXIT
quiet() { "$@" > "$out/log" 2>&1 || { cat "$out/log" >&2; exit 1; }; }
quiet dotnet build functional-map/src/FunctionalMap.Cli -v quiet -nologo
quiet dotnet build tools/local-host -c Release -v quiet -nologo
rm -rf "$app/bin/Release/net10.0-netwasm/publish"
quiet dotnet publish "$app" -c Release -v quiet -nologo
widget="${IA_GUIDE_WIDGET:-$out/widget}"
if [[ -z "${IA_GUIDE_WIDGET:-}" ]]; then IA_NARRATION=true IA_WIDGET_DIR="$widget" quiet tools/build-widget.sh; fi
fm() { dotnet functional-map/src/FunctionalMap.Cli/bin/Debug/net11.0/functionalmap.dll "$@"; }
fm analyze --project "$app/Guided.csproj" --repo . --app guided --version 1 --revision local --out "$out/map.json" > /dev/null
compile_guide() {
  local locale=$1 suffix=$2 title=$3
  local product="$out/product/$locale"
  mkdir -p "$product"
  printf '{"texts":{"title":"%s"}}' "$title" > "$product/help.json"
  printf '.ia-root { --ia-accent: rgb(1, 2, 3); }' > "$out/product/theme.css"
  fm surface --project "$app/Guided.csproj" --repo . --app guided --revision local --texts "$app/Texts$suffix.resx" --out "$out/surface.json" > /dev/null
  fm guide --surface "$out/surface.json" --guide "$app/guia$suffix.json" --targets "$product/controls.json" --map "$out/map.json" --out "$product/map.json"
}
compile_guide es-ES "" "Ayuda de prueba"
compile_guide en-US .en-US "Test help"
port="$(python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')"
tools/local-host/bin/Release/net10.0/LocalHost --Widget "$widget" --Map "$out/map.json" --Locales es-ES,en-US --Origin http://localhost:4899 --Product "$out/product" --urls "http://127.0.0.1:$port" --Logging:LogLevel:Default=Warning & server=$!
for _ in {1..100}; do curl -s -o /dev/null "http://127.0.0.1:$port/" && break; kill -0 "$server"; sleep 0.1; done
run_guide() {
  IA_GUIDE_CLIENT="$PWD/$app/bin/Release/net10.0-netwasm/publish" IA_GUIDE_LOCALE="$1" IA_GUIDE_SERVER="http://127.0.0.1:$port/" dotnet test tests/E2E.Tests -c Release -nologo -v quiet --logger "console;verbosity=normal" --filter "$2"
}
for browser in ${IA_GUIDE_BROWSERS:-${IA_E2E_BROWSER:-chromium}}; do
  echo "Browser $browser"
  export IA_E2E_BROWSER="$browser"
  run_guide es-ES "GuidedApp|PageLocator"
  run_guide en-US "GuidedAppTests.A_complex_task|GuidedAppTests.Localized_voice"
done
