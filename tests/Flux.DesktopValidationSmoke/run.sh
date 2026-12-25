#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
[[ "$(uname -s)" == Linux ]] || { echo "Requires Linux with disposable XDG profile" >&2; exit 2; }
dotnet build Flux.DesktopValidationSmoke.csproj -c Release --no-restore -p:UseSharedCompilation=false -nodeReuse:false -m:1
for lang in ko en; do
    (
        profile="$(mktemp -d /tmp/nflux-validation.XXXXXXXXXX)"
        trap 'rm -rf -- "$profile"' EXIT
        export HOME="$profile" XDG_DATA_HOME="$profile/data" XDG_CONFIG_HOME="$profile/config" XDG_CACHE_HOME="$profile/cache"
        mkdir -p "$XDG_DATA_HOME" "$XDG_CONFIG_HOME" "$XDG_CACHE_HOME"
        dotnet bin/Release/net8.0/Flux.DesktopValidationSmoke.dll "$lang"
    )
done
