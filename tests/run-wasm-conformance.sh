#!/usr/bin/env bash
# Las fixtures del protocolo y una sesión guiada deben producir exactamente la misma salida en .NET y en WebAssembly.
set -euo pipefail
cd "$(dirname "$0")"
out="$(mktemp -d)"; trap 'rm -rf "$out"' EXIT
# Las dependencias comunes se compilan una vez con la variante .NET; después cada una es independiente.
dotnet build Net.Conformance -c Release -v quiet -nologo > "$out/deps.log" || { cat "$out/deps.log" >&2; exit 1; }
run() { dotnet build "$1" -c Release -v quiet -nologo --no-dependencies > "$2.log" && dotnet run --project "$1" -c Release --no-build > "$2" || { cat "$2.log" >&2; return 1; }; }
dotnet restore Net.Conformance -v quiet; dotnet restore Wasm.Conformance -v quiet
run Net.Conformance "$out/net.txt" & net=$!
run Wasm.Conformance "$out/wasm.txt" & wasm=$!
wait "$net"; wait "$wasm"
if grep -hE '^(session )?FAIL' "$out/net.txt" "$out/wasm.txt"; then exit 1; fi
diff "$out/net.txt" "$out/wasm.txt"
test -s "$out/wasm.txt"
echo "$(grep -vc "^session" "$out/wasm.txt") fixtures y una sesión de $(grep -c "^session" "$out/wasm.txt") eventos, idénticas en .NET y WebAssembly."
grep "^session" "$out/wasm.txt"
