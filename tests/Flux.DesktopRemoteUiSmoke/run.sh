#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
if [[ "$(uname -s)" != Linux ]]; then
    echo 'Use a disposable Linux XDG profile for this headless test.' >&2
    exit 2
fi
dotnet build Flux.DesktopRemoteUiSmoke.csproj -c Release -p:UseSharedCompilation=false -nodeReuse:false -m:1
profile="$(mktemp -d /tmp/nflux-remote-ui.XXXXXXXXXX)"
trap 'rm -rf -- "$profile"' EXIT
export HOME="$profile" XDG_DATA_HOME="$profile/data" XDG_CONFIG_HOME="$profile/config" XDG_CACHE_HOME="$profile/cache"
mkdir -p "$XDG_DATA_HOME" "$XDG_CONFIG_HOME" "$XDG_CACHE_HOME"
test_dll=bin/Release/net8.0/Flux.DesktopRemoteUiSmoke.dll
if [[ "${NFLUX_AUDIT_EXEC:-0}" == 1 ]]; then
    # Count the test host itself, including any failed attempts to start a child.
    # Summary only, without recording arguments or environment values.
    command -v strace >/dev/null || { echo 'Exec audit requires strace.' >&2; exit 2; }
    LC_ALL=C strace -f -qq -c -e trace=execve,execveat -o "$profile/exec.summary" dotnet "$test_dll"
    awk '$NF == "execve" || $NF == "execveat" { calls += $4 }
         END { if (calls != 1) { print "Unexpected exec count:", calls + 0; exit 1 } }' "$profile/exec.summary"
    echo 'PASS only the test host was executed'
else
    dotnet "$test_dll"
fi
