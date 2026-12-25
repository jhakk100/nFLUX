#!/bin/bash
# Inspect a local release or an archived ZIP without opening the app or profile.
set -euo pipefail
[[ $# == 1 && ( -d $1 || -f $1 && $1 == *.zip ) ]] ||
    { echo 'Usage: ./tests/macos/verify.sh <release-directory | archive.zip>' >&2; exit 2; }
root=$(cd "$(dirname "$0")/../.." && pwd)
version=$(xmllint --nonet --xpath 'string(/Project/PropertyGroup/Version)' \
    "$root/src/Flux.Desktop/Flux.Desktop.csproj")
temp=$(mktemp -d "${TMPDIR:-/tmp}/nflux-mac-verify.XXXXXXXX")
trap 'rm -rf -- "$temp"' EXIT
trap 'echo "Verification failed at line $LINENO" >&2' ERR
app="$temp/nflux.app"
if [[ -d "$1" ]]; then
    cd "$1"
    zip=nflux-osx-arm64.zip
    shasum -a 256 "$zip" | cmp - "$zip.sha256"
    codesign --verify --deep --strict nflux.app
    ditto -x -k "$zip" "$temp"
    cmp nflux.app/Contents/MacOS/nflux "$app/Contents/MacOS/nflux"
    cmp nflux.app/Contents/_CodeSignature/CodeResources "$app/Contents/_CodeSignature/CodeResources"
    echo 'PASS ZIP digest and original bundle match'
else
    # A standalone archive has no independent digest to compare against.
    shasum -a 256 -- "$1"
    ditto -x -k "$1" "$temp"
fi
codesign --verify --deep --strict "$app"

plist="$app/Contents/Info.plist"
plutil -lint "$plist"
[[ $(plutil -extract CFBundlePackageType raw "$plist") == APPL ]]
[[ $(plutil -extract CFBundleIdentifier raw "$plist") == local.nflux.desktop ]]
for key in CFBundleShortVersionString CFBundleVersion; do
    [[ $(plutil -extract "$key" raw "$plist") == "${version%%-*}" ]]
done
bin="$app/Contents/MacOS"
executable=$(plutil -extract CFBundleExecutable raw "$plist")
[[ $executable == nflux && -x "$bin/$executable" ]]
lipo "$bin/$executable" -verify_arch arm64
runtime="$app/Contents/Resources/runtime"
frameworks="$app/Contents/Frameworks"
[[ -s "$runtime/Skills/Assets/PDFsharp-LICENSE.txt" ]]
[[ "$bin/nflux.dll" -ef "$runtime/nflux.dll" ]]
[[ "$frameworks/System.Private.CoreLib.dll" -ef "$runtime/System.Private.CoreLib.dll" ]]
for file in "$frameworks/"*.dylib; do
    lipo "$file" -verify_arch arm64
    [[ "$file" -ef "$runtime/${file##*/}" && "$file" -ef "$bin/${file##*/}" ]]
done
for file in libhostfxr.dylib libhostpolicy.dylib libcoreclr.dylib libAvaloniaNative.dylib \
            libSkiaSharp.dylib libHarfBuzzSharp.dylib libclrjit.dylib Flux.Core.dll nflux.deps.json nflux.runtimeconfig.json; do
    [[ -s "$runtime/$file" ]]
done
[[ $(plutil -extract runtimeTarget.name raw "$runtime/nflux.deps.json") == */osx-arm64 ]]
[[ $(plutil -extract runtimeOptions.includedFrameworks.0.name raw "$runtime/nflux.runtimeconfig.json") == Microsoft.NETCore.App ]]
[[ $(plutil -extract runtimeOptions.tfm raw "$runtime/nflux.runtimeconfig.json") == net8.0 ]]
icon=$(plutil -extract CFBundleIconFile raw "$plist")
[[ $icon == nflux.icns ]]
iconutil -c iconset -o "$temp/test.iconset" "$app/Contents/Resources/$icon"
[[ $(find "$temp/test.iconset" -name '*.png' | wc -l) -eq 10 ]]
cmp "$temp/test.iconset/icon_512x512@2x.png" "$root/src/Flux.Desktop/Assets/nFU-1024.png"
echo 'PASS unpacked signature, version, arm64 runtime paths, license and shared nFU icon'
