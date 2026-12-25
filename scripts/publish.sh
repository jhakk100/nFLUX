#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
runtime="${1:-win-x64}"
case "$runtime" in win-x64|win-arm64|osx-arm64|osx-x64|linux-x64|linux-arm64) ;; *) echo "Unsupported runtime" >&2; exit 2;; esac
dotnet_bin="${DOTNET:-dotnet}"
version="$(sed -n 's/.*<Version>\([^<]*\)<\/Version>.*/\1/p' src/Flux.Desktop/Flux.Desktop.csproj)"
case "$version" in ''|*[!a-zA-Z0-9.-]*) echo "Invalid project version" >&2; exit 2;; esac
tag="v${version}-$(date -u +%Y%m%dT%H%M%SZ)"
base="artifacts/$tag"
test ! -e "$base" || { echo "Build path already exists; preserving it." >&2; exit 2; }
mkdir -p "$base"
"$dotnet_bin" publish src/Flux.Desktop/Flux.Desktop.csproj -c Release -r "$runtime" --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -p:UseSharedCompilation=false -nodeReuse:false -m:1 -o "$base/$runtime"
for doc in QUICKSTART.md RELEASE_V06.md; do
    [[ ! -f "$doc" ]] || cp "$doc" "$base/$runtime/"
done
if [[ "$runtime" == win-* ]]; then
    archive="$base/nflux-$runtime.zip"
    (cd "$base/$runtime" && zip -q -r "../nflux-$runtime.zip" .)
    if command -v sha256sum >/dev/null 2>&1; then sha256sum "$archive"; else shasum -a 256 "$archive"; fi
fi
printf 'Release output: %s\n' "$base"
