#!/usr/bin/env bash
# Build the pinned public dependencies in a dedicated directory outside the SDK.
set -euo pipefail
cd "$(dirname "$0")/.."
if [[ $# != 2 || ( $1 != core && $1 != full ) ]]; then
    echo "Usage: tools/bootstrap.sh core|full /path/to/dependencies" >&2
    exit 2
fi
root="$PWD"
mkdir -p "$2"
work="$(cd "$2" && pwd -P)"
if [[ "$work/" == "$root/"* ]]; then
    echo "Use a separate directory outside the SDK." >&2
    exit 2
fi
checkout() {
    local dir="$work/$1" revision="$2"
    if [[ ! -e "$dir" ]]; then
        git init -q --template= "$dir"
        git -C "$dir" fetch --no-tags --depth=1 "https://github.com/ValdtechSSO/$1.git" "$revision"
        git -C "$dir" checkout --quiet --detach FETCH_HEAD
    fi
    if [[ ! -d "$dir/.git" || $(git -C "$dir" rev-parse HEAD) != "$revision" ||
          -n $(git -C "$dir" status --porcelain --untracked-files=normal) ]]; then
        echo "Expected a clean checkout of $1 at $revision. Choose an empty dependency directory." >&2
        exit 1
    fi
}
checkout SemaTrail b9a76ea2b05b011575fd79013a13ddc0dd0c3207
export SEMATRAIL_ROOT="$work/SemaTrail"
(cd "$SEMATRAIL_ROOT" && dotnet pack bindings/dotnet/SemaTrail.Contracts -c Release -o "$SEMATRAIL_ROOT/artifacts/feed")
tools/prepare-sematrail.sh
if [[ $1 == core ]]; then
    dotnet build src/InteractiveAssistance.Host -c Release
    dotnet build src/InteractiveAssistance.Agent -c Release
    dotnet test tests/Protocol.Tests -c Release
    dotnet test tests/Core.Tests -c Release
    exit
fi
checkout DnetNetWasmUI f0886cfe43ae5da2e57a76486003ef342c78e52d
tools/pack-dnet.sh "$work/DnetNetWasmUI"
tools/pack-sdk.sh
