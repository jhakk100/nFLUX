#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
if [[ "$(uname -s)" != Linux ]]; then
    echo "This suite requires Linux with an isolated XDG profile." >&2
    exit 2
fi
build() {
    dotnet build "$1" -c Release -p:UseSharedCompilation=false -nodeReuse:false -m:1
}
work="$(mktemp -d /tmp/nflux-model-regression.XXXXXXXXXX)"
trap 'rm -rf -- "$work"' EXIT
isolated() (
    export HOME="$work/$1"
    shift
    export XDG_DATA_HOME="$HOME/data" XDG_CONFIG_HOME="$HOME/config" XDG_CACHE_HOME="$HOME/cache"
    mkdir -p "$HOME/Documents" "$XDG_DATA_HOME" "$XDG_CONFIG_HOME" "$XDG_CACHE_HOME"
    printf 'XDG_DOCUMENTS_DIR="$HOME/Documents"\n' > "$XDG_CONFIG_HOME/user-dirs.dirs"
    dotnet "$@"
)
build Flux.DesktopManagedUiSmoke.csproj
dll=bin/Release/net8.0/Flux.DesktopManagedUiSmoke.dll
isolated nflux-managed-ui.library "$dll" --models
isolated nflux-managed-ui.low "$dll" --fit-low
isolated nflux-managed-ui.high "$dll" --fit-high
isolated nflux-managed-ui.engine "$dll"
build ../Flux.SessionDefaultsSmoke/Flux.SessionDefaultsSmoke.csproj
isolated sessions ../Flux.SessionDefaultsSmoke/bin/Release/net8.0/Flux.SessionDefaultsSmoke.dll
bash ../Flux.DesktopIntegration.Tests/run-redesign.sh
