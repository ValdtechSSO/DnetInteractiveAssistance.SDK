#!/usr/bin/env bash
# Empaqueta Dnet.NetWasm y Dnet.NetWasm.Themes de un checkout en artifacts/local-nuget (no versionado): pack-dnet.sh <checkout-dnet>
# La versión incluye la huella del código empaquetado, así que nunca se reutiliza una versión con otro contenido.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"; dnet="$(cd "$1" && pwd)"; feed="$root/artifacts/local-nuget"
hash="$(cd "$dnet" && { git rev-parse HEAD; git diff HEAD -- src/Dnet.NetWasm; git ls-files -o --exclude-standard src/Dnet.NetWasm | sort | xargs -I{} shasum -a 256 {}; } | shasum -a 256 | cut -c1-10)"
version="0.1.0-preview.1.local.h$hash"
mkdir -p "$feed"
if [[ ! -f "$feed/Dnet.NetWasm.$version.nupkg" ]]; then
    for project in Dnet.NetWasm Dnet.NetWasm.Themes; do
        dotnet pack "$dnet/src/$project/$project.csproj" -c Release -p:DnetNetWasmVersion="$version" -p:IncludeSymbols=false -o "$feed" -v quiet -nologo
    done
fi
cat > "$root/Directory.Local.props" <<PROPS
<Project>
  <PropertyGroup>
    <DnetNetWasmVersion>$version</DnetNetWasmVersion>
    <RestoreAdditionalProjectSources>\$(MSBuildThisFileDirectory)artifacts/local-nuget</RestoreAdditionalProjectSources>
  </PropertyGroup>
</Project>
PROPS
echo "Dnet.NetWasm $version"
