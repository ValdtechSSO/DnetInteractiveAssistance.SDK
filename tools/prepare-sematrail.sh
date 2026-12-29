#!/usr/bin/env bash
# Importa la versión exacta ya verificada por el repositorio de contratos.
set -euo pipefail
cd "$(dirname "$0")/.."
root="${SEMATRAIL_ROOT:-../SemaTrail}"
version="$(sed -n 's/.*Include="SemaTrail.Contracts" Version="\[\([^]]*\)\]".*/\1/p' Directory.Packages.props)"
name="SemaTrail.Contracts.$version.nupkg"
package="$root/artifacts/feed/$name"
[[ -s "$package" ]] || { echo "Falta $package. Ejecuta bindings/dotnet/verify.sh en el repositorio SemaTrail." >&2; exit 1; }
mkdir -p artifacts/local-nuget
cp "$package" "artifacts/local-nuget/$name"
echo "Importado $name"
