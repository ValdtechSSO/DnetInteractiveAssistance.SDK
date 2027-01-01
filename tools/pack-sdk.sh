#!/usr/bin/env bash
# Empaqueta el SDK en artifacts/local-nuget (no versionado, no se publica nada). Antes: tools/pack-dnet.sh <checkout-dnet>.
# La versión incluye la huella del código, así que nunca se reutiliza una versión con otro contenido. La escribe en artifacts/sdk-version.
set -euo pipefail
cd "$(dirname "$0")/.."
[[ -f Directory.Local.props ]] || { echo "Falta empaquetar Dnet: tools/bootstrap.sh full /ruta/de/dependencias" >&2; exit 1; }
feed="$PWD/artifacts/local-nuget"; mkdir -p "$feed"
inputs=(src functional-map/src interop docs/nuget Directory.Build.props Directory.Build.targets Directory.Packages.props Packages.slnf global.json)
revision=archive
if [[ -e .git ]]; then revision="$(git rev-parse --verify HEAD)"; fi
package_sources() {
    if [[ -e .git ]]; then
        git ls-files -co --exclude-standard -- "${inputs[@]}"
    else
        find "${inputs[@]}" -type d \( -name bin -o -name obj \) -prune -o -type f -print
    fi
    echo Directory.Local.props
}
hash="$(package_sources \
    | LC_ALL=C sort | while read -r f; do [[ ! -f "$f" ]] || shasum -a 256 "$f"; done | { cat; printf '%s\n' "$revision"; } | shasum -a 256 | cut -c1-10)"
version="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props).local.h$hash"
if [[ ! -f "$feed/InteractiveAssistance.FunctionalMap.Tool.$version.nupkg" ]]; then
    log="$(mktemp)"; staging="$(mktemp -d)"; trap 'rm -rf "$log" "$staging"' EXIT
    # ContinuousIntegrationBuild evita que las rutas de este equipo acaben dentro de los ensamblados.
    dotnet pack Packages.slnf -c Release -p:Version="$version" -p:ContinuousIntegrationBuild=true -o "$staging" -v quiet -nologo > "$log" 2>&1 || { cat "$log" >&2; exit 1; }
    mv "$staging"/*.nupkg "$feed/"
fi
echo "$version" > artifacts/sdk-version
echo "Interactive Assistance SDK $version"
