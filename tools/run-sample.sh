#!/usr/bin/env bash
# Compila la app de ejemplo, genera su mapa desde el código y la sirve en http://127.0.0.1:5199 (PORT para cambiarlo).
# Con clave en samples/fictional-saas/Server/appsettings.Development.json, cada pregunta llama al modelo de IA (de pago); sin ella, no.
# No necesita Docker ni base de datos. Antes hay que ejecutar una vez tools/pack-dnet.sh <checkout-dnet>.
set -euo pipefail
cd "$(dirname "$0")/.."
[[ -f Directory.Local.props ]] || { echo "Falta empaquetar Dnet: tools/bootstrap.sh full /ruta/de/dependencias" >&2; exit 1; }
saas=samples/fictional-saas; port="${PORT:-5199}"; mkdir -p artifacts
step() { echo "$1…"; shift; "$@" > artifacts/build.log 2>&1 || { cat artifacts/build.log >&2; exit 1; }; }
step "Publicando el cliente WebAssembly" dotnet publish "$saas/Client" -c Release -v quiet -nologo
step "Compilando el servidor" dotnet build "$saas/Server" -c Release -v quiet -nologo
revision=archive
if [[ -e .git ]]; then revision="$(git rev-parse HEAD)"; fi
step "Generando el mapa desde el código" dotnet run --project functional-map/src/FunctionalMap.Cli -- analyze \
    --project "$saas/Client/FictionalSaas.Client.csproj" --repo . --app fictional-saas --version "$(sed -n 's|.*AppVersion = "\(.*\)".*|\1|p' "$saas/Shared/BuildInfo.cs")" --revision "$revision" --out artifacts/map.json
echo
echo "  Guía:                 http://127.0.0.1:$port/login/editor"
echo "  Demostración:         http://127.0.0.1:$port/login/demo"
echo "  Usuario sin permiso:  http://127.0.0.1:$port/login/reader"
echo
FUNCTIONALMAP_DATABASE= exec "$saas/Server/bin/Release/net10.0/FictionalSaas.Server" --urls "http://127.0.0.1:$port" --environment Development --contentRoot "$PWD/$saas/Server" \
    --ClientRoot "$saas/Client/bin/Release/net10.0-netwasm/publish" --Map artifacts/map.json --Logging:LogLevel:Default=Warning
