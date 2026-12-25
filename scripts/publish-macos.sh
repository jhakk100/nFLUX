#!/bin/bash
# Internal Apple Silicon build. Only the staging copy is signed.
set -euo pipefail
cd "$(dirname "$0")/.."

fail() { printf 'nflux macOS: %s\n' "$*" >&2; exit 1; }
usage='Usage: ./scripts/publish-macos.sh [--check | --restore]
  default    Build from locally cached NuGet packages.
  --check    Check prerequisites only.
  --restore  Allow the configured NuGet sources during publish.'
[[ $# -le 1 ]] || fail "$usage"
case "${1:-}" in
    --help|-h) echo "$usage"; exit 0 ;;
    --check|--restore|'') ;;
    *) fail "$usage" ;;
esac

[[ $(uname -sm) == 'Darwin arm64' ]] || fail 'Run in a native Apple Silicon macOS shell.'
project=src/Flux.Desktop/Flux.Desktop.csproj
assets=packaging/macos
plutil -lint -s "$assets/Info.plist"
version=$(xmllint --nonet --xpath 'string(/Project/PropertyGroup/Version)' "$project")
[[ $version =~ ^([0-9]+\.[0-9]+\.[0-9]+)(-[a-zA-Z0-9.-]+)?$ ]] || fail 'Invalid Desktop version.'
short_version=${BASH_REMATCH[1]}
[[ $(xmllint --nonet --xpath 'string(/Project/PropertyGroup/AssemblyName)' "$project") == nflux ]] ||
    fail 'Desktop assembly name does not match the bundle.'
[[ -s "$assets/nflux.icns" ]] || fail 'Missing macOS application icon.'
xcrun --find lipo >/dev/null || fail 'Missing Apple developer tool: lipo'
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=true
dotnet_bin=${DOTNET:-dotnet}
command -v "$dotnet_bin" >/dev/null || fail 'dotnet not found. A .NET SDK (8+) is required to build.'
sdk=$("$dotnet_bin" --version) || fail 'Unable to select a .NET SDK.'
[[ $sdk =~ ^([0-9]+)\. && ${BASH_REMATCH[1]} -ge 8 ]] || fail 'Requires .NET SDK 8 or later.'
printf 'nflux %s / osx-arm64 / SDK %s\n' "$version" "$sdk"
[[ ${1:-} != --check ]] || exit 0

# Keep restore, obj and bin separate from other builds of the same .csproj.
if [[ ${1:-} != --restore ]]; then
    cache=${NUGET_PACKAGES:-"$HOME/.nuget/packages"}
    [[ -d $cache ]] || fail 'No local NuGet cache. See docs/MACOS.md for restore options.'
    set -- --source "$cache"
else
    set --
fi
[[ ! -L artifacts ]] || fail 'Refusing to publish through an artifacts symlink.'
mkdir -p artifacts
work=$(mktemp -d "$PWD/artifacts/.mac-build.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
publish="$work/publish"
"$dotnet_bin" publish "$project" -c Release -r osx-arm64 --self-contained true \
    -p:UseAppHost=true -p:PublishSingleFile=false -p:PublishTrimmed=false \
    -p:DebugType=None -p:DebugSymbols=false --disable-build-servers -m:1 \
    --artifacts-path "$work/build" -o "$publish" "$@"

[[ -d "$publish" && ! -L "$publish" ]] || fail 'Missing publish directory.'
unexpected=$(find "$publish" ! -type f ! -type d -print -quit)
[[ -z "$unexpected" ]] || fail 'Publish output contains a link or special file.'
for item in nflux nflux.dll Flux.Core.dll nflux.deps.json nflux.runtimeconfig.json \
            System.Private.CoreLib.dll libcoreclr.dylib libhostfxr.dylib libhostpolicy.dylib \
            libclrjit.dylib libAvaloniaNative.dylib libSkiaSharp.dylib libHarfBuzzSharp.dylib; do
    [[ -s "$publish/$item" ]] || fail "Missing publish file: $item"
done
[[ $(plutil -extract runtimeTarget.name raw "$publish/nflux.deps.json") == */osx-arm64 ]] ||
    fail 'Expected osx-arm64 dependencies.'
[[ $(plutil -extract runtimeOptions.includedFrameworks.0.name raw "$publish/nflux.runtimeconfig.json") == Microsoft.NETCore.App ]] ||
    fail 'Missing self-contained .NET runtime metadata.'
[[ $(file -b "$publish/nflux") == *Mach-O*executable* ]] &&
    lipo "$publish/nflux" -verify_arch arm64 || fail 'Expected an arm64 Mach-O apphost.'

app="$work/nflux.app"
bin="$app/Contents/MacOS"
resources="$app/Contents/Resources"
runtime="$resources/runtime"
frameworks="$app/Contents/Frameworks"
plist="$app/Contents/Info.plist"
mkdir -p "$bin" "$frameworks"
ditto --norsrc --noextattr "$publish" "$runtime"
mv "$runtime/nflux" "$bin/"
chmod +x "$bin/nflux"
cp -X "$assets/Info.plist" "$plist"
plutil -insert CFBundleVersion -string "$short_version" "$plist"
plutil -insert CFBundleShortVersionString -string "$short_version" "$plist"
plutil -lint "$plist"
cp -X "$assets/nflux.icns" "$resources/"

# codesign expects Mach-O code in MacOS and Frameworks. Keep the original
# relative lookup paths from both the apphost and the resolved managed DLL.
for native in "$runtime/"*.dylib "$runtime/createdump"; do
    [[ -f "$native" ]] || continue
    lipo "$native" -verify_arch arm64 || fail "Missing arm64 slice: ${native##*/}"
    codesign --force --sign - --timestamp=none "$native"
    mv "$native" "$frameworks/"
    ln -s "../../Frameworks/${native##*/}" "$native"
done
# hostpolicy also looks for CoreLib beside the real path of libcoreclr.
ln -s ../Resources/runtime/System.Private.CoreLib.dll "$frameworks/"
(cd "$bin" && ln -s ../Resources/runtime/* .)
codesign --force --sign - --timestamp=none "$app"
codesign --verify --deep --strict "$app"

zip=nflux-osx-arm64.zip
ditto -c -k --keepParent --norsrc "$app" "$work/$zip"
(cd "$work" && shasum -a 256 "$zip" > "$zip.sha256")
out=$(mktemp -d "$PWD/artifacts/v$version-$(date -u +%Y%m%dT%H%M%SZ)-osx-arm64.XXXXXX")
mv "$app" "$work/$zip" "$work/$zip.sha256" "$out/"
printf 'App: %s/nflux.app\nArchive: %s/%s\n' "$out" "$out" "$zip"
cat "$out/$zip.sha256"
