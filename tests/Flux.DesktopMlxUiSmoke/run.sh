#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
if [[ "$(uname -s)" != Linux ]]; then
    echo 'MLX headless tests require an isolated Linux XDG profile.' >&2
    exit 2
fi
dotnet build Flux.DesktopMlxUiSmoke.csproj -c Release -p:UseSharedCompilation=false -nodeReuse:false -m:1
root="$(mktemp -d /tmp/nflux-mlx-ui.XXXXXXXXXX)"
trap 'rm -rf -- "$root"' EXIT
for scenario in unavailable apple-silicon; do
    export HOME="$root/$scenario"
    export XDG_DATA_HOME="$HOME/data" XDG_CONFIG_HOME="$HOME/config" XDG_CACHE_HOME="$HOME/cache"
    mkdir -p "$XDG_DATA_HOME" "$XDG_CONFIG_HOME" "$XDG_CACHE_HOME" "$HOME/Documents/nflux/models"
    dotnet bin/Release/net8.0/Flux.DesktopMlxUiSmoke.dll "$scenario"
done
