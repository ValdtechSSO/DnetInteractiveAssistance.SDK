"""Check the documented matrix against source pins and optional restored browser projects."""
import json
from pathlib import Path
import sys
import xml.etree.ElementTree as ET

root = Path(__file__).resolve().parents[1]
matrix = {}
for row in (root / "docs/compatibility.md").read_text().splitlines():
    if row.startswith("| "):
        name, value, *_ = [s.strip() for s in row.split("|")[1:]]
        matrix[name] = value


def check(condition, message):
    if not condition:
        raise SystemExit(message)


sdk = matrix["NetWasm.Sdk"]
ui = matrix["NwUi"]
config = json.loads((root / "global.json").read_text())
check(config["msbuild-sdks"]["NetWasm.Sdk"] == sdk == matrix["NetWasm.Wit.Bindings.Tool"], "SDK/WIT mismatch")
check(matrix[".NET SDK"].rsplit(".", 1)[0] == config["sdk"]["version"].rsplit(".", 1)[0], ".NET mismatch")
pins = {x.get("Include"): x.get("Version") for x in ET.parse(root / "Directory.Packages.props").iter("PackageVersion")}
for name in ("NwUi.Browser", "NwUi.Testing"):
    check(pins[name] == f"[{ui}]", name)
check(pins["NwUi"].startswith(f"[{ui},"), "NwUi range")
check(pins["Microsoft.Playwright"] == matrix["Playwright"], "Playwright")
bootstrap = (root / "tools/bootstrap.sh").read_text().splitlines()
for name in ("DnetNetWasmUI", "SemaTrail"):
    check(f"checkout {name} {matrix[name]}" in bootstrap, name)

for filename in sys.argv[1:]:
    assets = json.loads(Path(filename).read_text())
    packages = {key.lower() for key, entry in assets["libraries"].items() if entry["type"] == "package"}
    for name in ("nwui", "nwui.browser", "netwasm.compiler.tasks", "netwasm.runtime.pack"):
        check(f"{name}/{ui if name.startswith('nwui') else sdk}" in packages, f"{filename}: {name}")
    check(any(p.startswith("netwasm.hosttools.") for p in packages), "Missing host tools")
    for key in packages | {f"netwasm.sdk/{sdk}"}:
        if not key.startswith(("netwasm.", "nwui.", "nwui/")):
            continue
        check(key.endswith("/" + (ui if key.startswith("nwui") else sdk)), f"Unexpected version of {key}")
        metadata = next((p for folder in assets["packageFolders"]
                         if (p := Path(folder) / key / ".nupkg.metadata").is_file()), None)
        check(metadata and json.loads(metadata.read_text())["source"] == "https://api.nuget.org/v3/index.json",
              f"Unverified source of {key}")
    print("Verified", filename)
print("Compatibility matrix OK")
