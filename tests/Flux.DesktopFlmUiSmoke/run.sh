#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
if [[ "$(uname -s)" != Linux ]]; then
    echo 'FLM UI smoke requires a disposable Linux XDG profile.' >&2
    exit 2
fi
dotnet build Flux.DesktopFlmUiSmoke.csproj -c Release -p:UseSharedCompilation=false -nodeReuse:false -m:1
root="$(mktemp -d /tmp/nflux-flm-ui.XXXXXXXXXX)"
trap 'rm -rf -- "$root"' EXIT
for scenario in unsupported unknown ready; do
    export HOME="$root/$scenario"
    export XDG_DATA_HOME="$HOME/data" XDG_CONFIG_HOME="$HOME/config" XDG_CACHE_HOME="$HOME/cache"
    mkdir -p "$XDG_DATA_HOME" "$XDG_CONFIG_HOME" "$XDG_CACHE_HOME"
    dotnet bin/Release/net8.0/Flux.DesktopFlmUiSmoke.dll "$scenario"
done
