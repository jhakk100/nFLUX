#!/bin/bash
# Test double for the SDK only. Everything after publish uses real macOS tools.
set -euo pipefail
if [[ $1 == --version ]]; then
    echo "${FIXTURE_SDK:-8.0.100}"
    exit 0
fi
[[ $1 == publish && $2 == src/Flux.Desktop/Flux.Desktop.csproj && -f $2 ]]
shift 2
[[ " $* " == *' -c Release -r osx-arm64 --self-contained true '* ]]
[[ " $* " == *' -p:UseAppHost=true -p:PublishSingleFile=false -p:PublishTrimmed=false '* ]]
source_path=
while (( $# )); do
    case "$1" in
        --artifacts-path) build=$2; shift ;;
        --source) source_path=$2; shift ;;
        -o) out=$2; shift ;;
    esac
    shift
done
[[ $build == "$PWD/artifacts/.mac-build."*/build && $out == "${build%/build}/publish" ]]
if [[ ${FIXTURE:-} == restore ]]; then
    [[ -z "$source_path" ]]
else
    [[ "$source_path" == "$NUGET_PACKAGES" ]]
fi
mkdir -p "$out/Skills/Assets"
echo 'test license' > "$out/Skills/Assets/PDFsharp-LICENSE.txt"
cp "$PROBE/nflux" "$out/"
cp "$PROBE/nflux" "$out/createdump"
chmod -x "$out/nflux"
for file in nflux.dll Flux.Core.dll System.Private.CoreLib.dll; do
    echo 'mock managed payload' > "$out/$file"
done
for lib in coreclr clrjit hostfxr hostpolicy AvaloniaNative SkiaSharp HarfBuzzSharp; do
    cp "$PROBE/libAvaloniaNative.dylib" "$out/lib$lib.dylib"
done
echo '{"runtimeTarget":{"name":".NETCoreApp,Version=v8.0/osx-arm64"}}' > "$out/nflux.deps.json"
echo '{"runtimeOptions":{"tfm":"net8.0","includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"8.0.0"}]}}' > "$out/nflux.runtimeconfig.json"
case "${FIXTURE:-}" in
    failed) echo 'mock publish failure' >&2; exit 21 ;;
    missing) : > "$out/libhostpolicy.dylib" ;;
    wrong-rid) echo '{"runtimeTarget":{"name":"win-x64"}}' > "$out/nflux.deps.json" ;;
    framework-only) echo '{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App"}}}' > "$out/nflux.runtimeconfig.json" ;;
    wrong-host) cp "$PROBE/intel" "$out/nflux" ;;
    wrong-lib) cp "$PROBE/intel.dylib" "$out/libSkiaSharp.dylib" ;;
    symlink) ln -s "$PROBE/nflux" "$out/linked-file" ;;
esac
