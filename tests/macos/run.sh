#!/bin/bash
# Run in an isolated copy, including a space and non-ASCII characters in its path.
set -euo pipefail
[[ $(uname -sm) == 'Darwin arm64' ]] || { echo 'Requires Apple Silicon macOS.' >&2; exit 2; }
cd "$(dirname "$0")/../.."
root=$PWD
unset FIXTURE FIXTURE_SDK
temp=$(mktemp -d "${TMPDIR:-/tmp}/nflux-mac-test.XXXXXXXX")
trap 'rm -rf -- "$temp"' EXIT
repo="$temp/한글 project"
export PROBE="$temp/probe" DOTNET="$root/tests/macos/fixture-dotnet.sh" NUGET_PACKAGES="$temp/cache"
mkdir -p "$repo/"{scripts,packaging,src/Flux.Desktop,artifacts/win-x64} "$PROBE" "$NUGET_PACKAGES"
cp scripts/publish-macos.sh "$repo/scripts/"
cp -R packaging/macos "$repo/packaging/"
project=src/Flux.Desktop/Flux.Desktop.csproj
cp "$project" "$repo/$project"
version=$(xmllint --nonet --xpath 'string(/Project/PropertyGroup/Version)' "$project")
echo 'preserve' > "$repo/artifacts/win-x64/nflux.exe"
entry="$repo/scripts/publish-macos.sh"

printf 'int fixture_library(void) {return 42;}\n' | clang -arch arm64 -x c - -dynamiclib \
    -install_name @executable_path/libAvaloniaNative.dylib -o "$PROBE/libAvaloniaNative.dylib"
clang -arch arm64 tests/macos/fixture.c "$PROBE/libAvaloniaNative.dylib" \
    -framework CoreFoundation -o "$PROBE/nflux"
echo 'int main(void) {return 0;}' | clang -arch x86_64 -x c - -o "$PROBE/intel"
echo 'int f(void) {return 0;}' | clang -arch x86_64 -x c - -dynamiclib -o "$PROBE/intel.dylib"

cd "$temp"
expect_failure() {
    local message=$1
    shift
    if "$entry" "$@" > "$temp/log" 2>&1 || ! grep -Fq "$message" "$temp/log"; then
        cat "$temp/log" >&2
        echo "Expected failure: $message" >&2
        exit 1
    fi
    printf 'PASS rejection: %s\n' "$message"
}
"$entry" --check
expect_failure 'Usage:' win-x64
DOTNET="$temp/absent" expect_failure 'dotnet not found'
FIXTURE_SDK=7.0.100 expect_failure 'Requires .NET SDK 8'
NUGET_PACKAGES="$temp/absent" expect_failure 'No local NuGet cache'
FIXTURE=failed expect_failure 'mock publish failure'
FIXTURE=missing expect_failure 'Missing publish file: libhostpolicy.dylib'
FIXTURE=wrong-rid expect_failure 'Expected osx-arm64 dependencies'
FIXTURE=framework-only expect_failure 'Missing self-contained'
FIXTURE=wrong-host expect_failure 'Expected an arm64 Mach-O apphost'
FIXTURE=wrong-lib expect_failure 'Missing arm64 slice: libSkiaSharp.dylib'
FIXTURE=symlink expect_failure 'link or special file'
[[ $(ls -A "$repo/artifacts") == win-x64 ]]

"$entry"
outputs=("$repo/artifacts/v$version-"*-osx-arm64.*)
[[ ${#outputs[@]} == 1 ]]
cd "${outputs[0]}"
"$root/tests/macos/verify.sh" "$PWD"
zip=nflux-osx-arm64.zip
ditto -x -k "$zip" "$temp/unpacked"
app="$temp/unpacked/nflux.app"
plist="$app/Contents/Info.plist"
bin="$app/Contents/MacOS"
executable=$(plutil -extract CFBundleExecutable raw "$plist")
[[ $("$bin/$executable") == 'macOS fixture launched' ]]
echo 'PASS native fixture launch from unpacked CFBundleExecutable'

echo 'tamper' >> "$bin/nflux.dll"
if codesign --verify --deep --strict "$app" 2>/dev/null; then
    echo 'Tampered payload passed verification.' >&2
    exit 1
fi
FIXTURE=restore "$entry" --restore
outputs=("$repo/artifacts/v$version-"*-osx-arm64.*)
[[ ${#outputs[@]} == 2 && $(cat "$repo/artifacts/win-x64/nflux.exe") == preserve ]]
shasum -a 256 -c "$zip.sha256"
echo 'PASS tamper rejection, distinct releases, preserved original archive and Windows file'

printf 'damaged archive' >> "$zip"
if "$root/tests/macos/verify.sh" "$PWD" > "$temp/log" 2>&1; then
    echo 'Damaged ZIP passed verification.' >&2
    exit 1
fi
echo 'PASS ZIP checksum mismatch rejected'
