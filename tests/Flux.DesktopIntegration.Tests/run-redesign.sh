#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
if [[ "$(uname -s)" != Linux ]]; then
    echo 'Use a disposable Linux worker (XDG profile isolation required).' >&2
    exit 2
fi
dotnet build Flux.DesktopIntegration.Tests.csproj -c Release -p:UseSharedCompilation=false -nodeReuse:false -m:1
profile="$(mktemp -d "${TMPDIR:-/tmp}/nflux-desktop.XXXXXXXXXX")"
trap 'rm -rf -- "$profile"' EXIT
export HOME="$profile" XDG_DATA_HOME="$profile/data" XDG_CONFIG_HOME="$profile/config" XDG_CACHE_HOME="$profile/cache"
mkdir -p "$XDG_DATA_HOME" "$XDG_CONFIG_HOME" "$XDG_CACHE_HOME"
dll=bin/Release/net8.0/Flux.DesktopIntegration.Tests.dll
dotnet "$dll" --redesign
dotnet "$dll" --redesign-reopen
