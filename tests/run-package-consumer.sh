#!/usr/bin/env bash
# Prueba los paquetes como los usaría otra empresa: copia las apps de ejemplo fuera del repositorio, cambia las referencias de proyecto por paquetes,
# las compila, genera el mapa con la herramienta empaquetada y pasa las pruebas de navegador. No publica nada. Admite un filtro: --filter Guided
set -euo pipefail
cd "$(dirname "$0")/.."
root="$PWD"; feed="$root/artifacts/local-nuget"
tools/pack-sdk.sh
version="$(cat artifacts/sdk-version)"
dnet="$(sed -n 's:.*<DnetNetWasmVersion>\(.*\)</DnetNetWasmVersion>.*:\1:p' Directory.Local.props)"
work="$(mktemp -d "${TMPDIR:-/tmp}/ia-consumer.XXXXXX")"; trap 'rm -rf "$work"' EXIT
fail() { echo "$1" >&2; exit 1; }

# 1. Contenido: ni rutas de este equipo ni paquetes sin README.
for package in "$feed"/*."$version".nupkg; do
    name="$(basename "$package" ".$version.nupkg")"; mkdir "$work/content"
    unzip -q "$package" -d "$work/content"
    [[ -f "$work/content/README.md" || "$name" == *.Tool.* ]] || fail "$name no lleva README"
    ! grep -rqF -e "$HOME" -e "$root" "$work/content" || fail "$name contiene rutas de este equipo"
    rm -rf "$work/content"
done

# 2. Copia de las apps, sin nada del repositorio que las ayude a compilar.
if [[ -e .git ]]; then
    git ls-files -co --exclude-standard samples
else
    find samples -type d \( -name bin -o -name obj -o -name artifacts \) -prune -o -type f ! -name appsettings.Development.json -print
fi | while read -r f; do [[ ! -f "$f" ]] || { mkdir -p "$work/$(dirname "$f")"; cp "$f" "$work/$f"; }; done
python3 - "$work/samples" <<'PY'
import pathlib, re, sys
ids = {"FunctionalMap.Postgres": "InteractiveAssistance.FunctionalMap.Postgres"}
for project in pathlib.Path(sys.argv[1]).rglob("*.csproj"):
    text = re.sub(r'<ProjectReference Include="[^"]*/([^"/]+)\.csproj" />', lambda m: f'<PackageReference Include="{ids.get(m[1], m[1])}" />', project.read_text())
    assert "ProjectReference" not in text
    project.write_text(text)
PY
cp global.json "$work/"
cat > "$work/Directory.Build.props" <<PROPS
<Project>
  <PropertyGroup><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings><LangVersion>latest</LangVersion><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
</Project>
PROPS
{
    echo '<Project><ItemGroup>'
    for id in Dnet.NetWasm.Assistance InteractiveAssistance.{Browser.NetWasm,Narration.NetWasm,Dictation.NetWasm,Dictation.TinyASR,Host,Agent,Narration.AspNetCore,Transcription.AspNetCore,Agent.OpenAI,FunctionalMap.Postgres}; do echo "<PackageVersion Include=\"$id\" Version=\"$version\" />"; done
    for id in Dnet.NetWasm Dnet.NetWasm.Themes; do echo "<PackageVersion Include=\"$id\" Version=\"$dnet\" />"; done
    grep -E '"NwUi.Browser"' Directory.Packages.props
    echo '</ItemGroup></Project>'
} > "$work/Directory.Packages.props"
cat > "$work/NuGet.config" <<CONFIG
<configuration>
  <packageSources><clear /><add key="local" value="$feed" /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources>
  <packageSourceMapping>
    <packageSource key="local"><package pattern="Dnet.NetWasm*" /><package pattern="InteractiveAssistance.*" /><package pattern="SemaTrail.Contracts" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
CONFIG

# 3. Compila cliente, servidor y app mínima, e instala la herramienta.
saas="$work/samples/fictional-saas"; minimal="$work/samples/minimal"
run() { "$@" > "$work/$name.log" 2>&1 || { cat "$work/$name.log" >&2; return 1; }; }
cd "$work"
cp -R "$minimal" "$minimal-plain"
cp -R "$minimal" "$minimal-voice"
cp -R "$minimal" "$minimal-dictation"
cp -R "$minimal" "$minimal-tiny"
cp -R "$minimal" "$minimal-both"
name=tool run dotnet tool install InteractiveAssistance.FunctionalMap.Tool --version "$version" --tool-path "$work/tools" & pids=($!)
name=client run dotnet publish "$saas/Client" -c Release -v quiet -nologo & pids+=($!)
name=server run dotnet build "$saas/Server" -c Release -v quiet -nologo & pids+=($!)
name=minimal run dotnet publish "$minimal" -c Release -v quiet -nologo & pids+=($!)
name=plain run dotnet publish "$minimal-plain" -c Release -v quiet -nologo -p:Assistance=false & pids+=($!)
name=voice run dotnet publish "$minimal-voice" -c Release -v quiet -nologo -p:Narration=true & pids+=($!)
for pid in "${pids[@]}"; do wait "$pid"; done
name=dictation run dotnet publish "$minimal-dictation" -c Release -v quiet -nologo -p:Dictation=true & first=$!
name=both run dotnet publish "$minimal-both" -c Release -v quiet -nologo -p:Dictation=true -p:Narration=true & second=$!
name=tiny run dotnet publish "$minimal-tiny" -c Release -v quiet -nologo -p:Dictation=true -p:TinyASR=true & third=$!
wait "$first"
wait "$second"
wait "$third"

# 4. Nada del servidor llega al navegador.
python3 - "$minimal" "$saas/Client" <<'PYTHON'
import json, pathlib, sys

def dependencies(project):
    graph = json.loads((project / "obj/project.assets.json").read_text())
    packages = {key.split("/")[0] for key in graph["libraries"]}
    forbidden = sorted(p for p in packages if p in ("InteractiveAssistance.Narration", "OpenAI", "Npgsql") or
        p.startswith(("InteractiveAssistance.Protocol", "InteractiveAssistance.Host", "InteractiveAssistance.Agent",
                      "InteractiveAssistance.FunctionalMap", "InteractiveAssistance.Narration.AspNetCore",
                      "InteractiveAssistance.Transcription", "Microsoft.CodeAnalysis")))
    if forbidden:
        sys.exit(f"{project.name}: paquetes de servidor inesperados {forbidden}")
    return packages

dependencies(pathlib.Path(sys.argv[2]))
for suffix in ("", "-plain", "-voice", "-dictation", "-both", "-tiny"):
    project = pathlib.Path(sys.argv[1] + suffix)
    packages = dependencies(project)
    module = (project / "bin/Release/net10.0-netwasm/publish/browser/netwasm.page.mjs").read_text()
    for extension, marker, present in [
        ("Narration", "interactiveassistance.narration", suffix in ("-voice", "-both")),
        ("Dictation", "getUserMedia", suffix in ("-dictation", "-both", "-tiny"))
    ]:
        if (f"InteractiveAssistance.{extension}.NetWasm" in packages) != present or (marker in module) != present:
            sys.exit(f"{project.name}: instalación incorrecta de {extension}")
    if ("InteractiveAssistance.Dictation" in packages) != (suffix in ("-dictation", "-both", "-tiny")):
        sys.exit(f"{project.name}: contratos de dictado inesperados")
    tiny = "InteractiveAssistance.Dictation.TinyASR"
    assets = project / "bin/Release/net10.0-netwasm/publish/_content" / tiny
    expected = {"tinyasr.mjs", "tinyasr-worker.mjs"} if suffix == "-tiny" else set()
    if (tiny in packages) != bool(expected) or {p.name for p in assets.glob("*")} != expected:
        sys.exit(f"{project.name}: recursos inesperados de TinyASR")
    print(project.name, sorted(p for p in packages if p.startswith("InteractiveAssistance.")))
PYTHON
pin="$(sed -n 's/.*Include="SemaTrail.Contracts" Version="\[\([^]]*\)\]".*/\1/p' "$root/Directory.Packages.props")"
for project in "$saas/Client" "$minimal" "$minimal-voice" "$minimal-dictation" "$minimal-both" "$minimal-tiny"; do
    [[ "$(grep -oE '"SemaTrail[^/"]*/[^"]+"' "$project/obj/project.assets.json" | sort -u)" == "\"SemaTrail.Contracts/$pin\"" ]] || fail "$project no usa el contrato nativo fijado"
done
! grep -oE '"(SemaTrail[^/"]*|InteractiveAssistance\.[^/"]*|Dnet\.NetWasm\.Assistance)/' "$minimal-plain/obj/project.assets.json" || fail "La muestra sin asistencia arrastra el SDK"

# 5. Lo que añade el SDK a la descarga.
size() { find "$1/bin/Release/net10.0-netwasm/publish" -type f \( -name '*.wasm' -o -name '*.mjs' -o -name '*.css' \) -print0 | sort -z | xargs -0 -n1 gzip -9c | wc -c | tr -d ' '; }
plain="$(size "$minimal-plain")"; full="$(size "$minimal")"; voice="$(size "$minimal-voice")"
dictation="$(size "$minimal-dictation")"; both="$(size "$minimal-both")"
echo "Aplicación mínima gzip (bytes) sin ayuda=$plain texto=$full con reproductor=$voice dictado=$dictation ambas=$both"
[[ $((dictation - full)) -le 102400 && $((both - voice)) -le 102400 ]] || fail "El dictado excede 100 KiB adicionales"
[[ $((both - full)) -le 204800 && $((both - dictation)) -le 102400 ]] || fail "La combinación excede el presupuesto"
[[ $((voice - full)) -le 102400 ]] || fail "El reproductor excede 100 KiB adicionales"
echo "Descarga de la app mínima, gzip: $((plain / 1024)) KB sin el SDK, $((full / 1024)) KB con él (+$(((full - plain) / 1024)) KB)"
if [[ -n "${IA_KEEP_MINIMAL:-}" ]]; then
    for flavor in plain full voice dictation both; do
        project="$minimal-$flavor"
        if [[ "$flavor" == full ]]; then project="$minimal"; fi
        mkdir -p "$IA_KEEP_MINIMAL/$flavor"
        cp -R "$project/bin/Release/net10.0-netwasm/publish/." "$IA_KEEP_MINIMAL/$flavor/"
    done
fi
node "$root/tests/stt5-minimal.cjs" "$minimal"

# PROD-5 usa las mismas publicaciones con transporte real y una identidad de prueba.
if [[ "${IA_PROD5:-}" == true ]]; then
    name=media run dotnet build "$work/samples/media-reference" -c Release -v quiet -nologo
    IA_PROD5_PUBLISHED= node "$root/tests/prod5-reference.cjs" "$work/samples" "$version" "$root/artifacts/prod5"
fi

# 6. Mapa con la herramienta empaquetada y pruebas de navegador contra la app externa.
"$work/tools/functionalmap" analyze --project "$saas/Client/FictionalSaas.Client.csproj" --repo "$work" --app fictional-saas \
    --version "$(sed -n 's|.*AppVersion = "\(.*\)".*|\1|p' "$saas/Shared/BuildInfo.cs")" --revision external --out "$work/map.json"
"$work/tools/functionalmap" audit --map "$work/map.json" --require-tags
"$work/tools/functionalmap" corroborate --map "$work/map.json" --project "$saas/Client/FictionalSaas.Client.csproj" --repo "$work"
cd "$root"
FUNCTIONALMAP_DATABASE= IA_E2E_SERVER="$saas/Server/bin/Release/net10.0/FictionalSaas.Server" IA_E2E_CLIENT="$saas/Client/bin/Release/net10.0-netwasm/publish" IA_E2E_MAP="$work/map.json" \
    dotnet test tests/E2E.Tests -c Release -nologo -v quiet "$@"
