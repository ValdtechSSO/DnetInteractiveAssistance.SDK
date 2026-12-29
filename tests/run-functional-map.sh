#!/usr/bin/env bash
# Recorrido completo de FunctionalMap con un PostgreSQL temporal, o con el de FUNCTIONALMAP_DATABASE si está definida (solo una base de desarrollo:
# las pruebas crean tablas y dejan filas): pruebas, análisis, gate de cobertura, verificación en navegador contra el
# sandbox, publicación y pruebas E2E leyendo el catálogo publicado.
set -euo pipefail
cd "$(dirname "$0")/.."
saas=samples/fictional-saas; out=artifacts; mkdir -p "$out"
name="ia-functionalmap-$$"; server=""
cleanup() { [[ -n "$server" ]] && kill "$server" 2>/dev/null; [[ -z "$name" ]] || docker rm -f "$name" > /dev/null 2>&1 || true; }
trap cleanup EXIT
if [[ -n "${FUNCTIONALMAP_DATABASE:-}" ]]; then name=""; else
docker run -d --rm --name "$name" -e POSTGRES_PASSWORD=local -p 127.0.0.1::5432 postgres:18-alpine > /dev/null
port="$(docker port "$name" 5432 | sed 's/.*://')"
for _ in {1..100}; do docker exec "$name" pg_isready -h 127.0.0.1 -U postgres > /dev/null 2>&1 && break; sleep 0.1; done
export FUNCTIONALMAP_DATABASE="Host=127.0.0.1;Port=$port;Username=postgres;Password=local"
fi

dotnet build functional-map/src/FunctionalMap.Cli -v quiet -nologo > "$out/build.log" || { cat "$out/build.log" >&2; exit 1; }
dotnet test functional-map/tests/FunctionalMap.Tests -nologo -v quiet
fm() { dotnet functional-map/src/FunctionalMap.Cli/bin/Debug/net11.0/functionalmap.dll "$@"; }
dotnet publish "$saas/Client" -c Release -v quiet -nologo > "$out/build.log" 2>&1 || { cat "$out/build.log" >&2; exit 1; }
dotnet build "$saas/Server" -c Release -v quiet -nologo > "$out/build.log" 2>&1 || { cat "$out/build.log" >&2; exit 1; }

fm analyze --project "$saas/Client/FictionalSaas.Client.csproj" --repo . --app fictional-saas --version "$(sed -n 's|.*AppVersion = "\(.*\)".*|\1|p' "$saas/Shared/BuildInfo.cs")" --revision "$(git rev-parse HEAD)" --out "$out/map.json"
fm audit --map "$out/map.json" --require-tags
fm corroborate --map "$out/map.json" --project "$saas/Client/FictionalSaas.Client.csproj" --repo .
# Puerto libre: nunca se verifica contra otro servidor que ya esté en marcha.
web="$(python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')"
FUNCTIONALMAP_DATABASE= "$saas/Server/bin/Release/net10.0/FictionalSaas.Server" --urls "http://127.0.0.1:$web" --ClientRoot "$saas/Client/bin/Release/net10.0-netwasm/publish" --Map "$out/map.json" --Logging:LogLevel:Default=Warning &
server=$!
for _ in {1..100}; do curl -s -o /dev/null "http://127.0.0.1:$web/" && break; kill -0 "$server"; sleep 0.1; done
fm verify --map "$out/map.json" --url "http://127.0.0.1:$web/login/editor" --scenario editor-guided --upload "$saas/clientes-ejemplo.csv" --out "$out/map.verified.json"
# Compara el mapa con lo etiquetado a mano: falla si afirma algo que el código no hace.
dotnet run --project evaluation/AssistanceEval -- map --map "$out/map.verified.json"
# Solo aquí, con una base de desarrollo: la versión de ejemplo no cambia en cada compilación. La publicación anterior queda como sustituida.
fm publish --map "$out/map.verified.json" --replace
tests/run-e2e.sh "$@"
