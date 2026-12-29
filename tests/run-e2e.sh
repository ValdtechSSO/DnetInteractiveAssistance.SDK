#!/usr/bin/env bash
# Publica el cliente NetWasm, compila el servidor y ejecuta las pruebas en navegador. Admite un filtro: run-e2e.sh --filter Guided
# IA_E2E_BROWSER=chromium|firefox|webkit. IA_E2E_SERVER permite probar un servidor ya publicado (por ejemplo, Native AOT).
set -euo pipefail
cd "$(dirname "$0")/.."
saas=samples/fictional-saas
log="$(mktemp)"; trap 'rm -f "$log"' EXIT
dotnet publish "$saas/Client" -c Release -v quiet -nologo > "$log" 2>&1 || { cat "$log" >&2; exit 1; }
if [[ -z "${IA_E2E_SERVER:-}" ]]; then
    dotnet build "$saas/Server" -c Release -v quiet -nologo > "$log" 2>&1 || { cat "$log" >&2; exit 1; }
    export IA_E2E_SERVER="$PWD/$saas/Server/bin/Release/net10.0/FictionalSaas.Server"
fi
if [[ -z "${FUNCTIONALMAP_DATABASE:-}" ]]; then
    # Sin base de datos se usa el mapa recién generado desde el código del cliente.
    export IA_E2E_MAP="$PWD/artifacts/map.json"
    dotnet run --project functional-map/src/FunctionalMap.Cli -- analyze --project "$saas/Client/FictionalSaas.Client.csproj" --repo . --app fictional-saas --version "$(sed -n 's|.*AppVersion = "\(.*\)".*|\1|p' "$saas/Shared/BuildInfo.cs")" \
        --revision "$(git rev-parse HEAD)" --out "$IA_E2E_MAP" > "$log" 2>&1 || { cat "$log" >&2; exit 1; }
fi
export IA_E2E_CLIENT="$PWD/$saas/Client/bin/Release/net10.0-netwasm/publish"
dotnet test tests/E2E.Tests -nologo -v quiet "$@"
