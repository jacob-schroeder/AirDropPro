#!/bin/sh
set -eu

output=$1
manifest=$2
packaging=$(dirname "$0")
staging=$(mktemp -d "${TMPDIR:-/tmp}/AirDropPro.XXXXXX")
trap 'rm -rf "$staging"' EXIT
bundle="$staging/AirDropPro.app"
macos="$bundle/Contents/MacOS"
resources="$bundle/Contents/Resources"

mkdir -p "$macos" "$resources/runtime"
cp -p "$packaging/Info.plist" "$bundle/Contents/Info.plist"
cp -p "$packaging/../Assets/AirDropPro.icns" "$resources/"
cp -p "$output/AirDropPro" "$output/AirDropPro.BluetoothHost" "$macos/"

# Apple's signer treats files in MacOS as nested executables. Store the .NET
# payload in Resources, with relative links so apphost can resolve its siblings.
awk '$0 != "AirDropPro" && $0 != "AirDropPro.BluetoothHost" &&
    ($0 !~ /^runtimes\// || $0 ~ /^runtimes\/osx[-\/]/)' "$manifest" > "$staging/files"
rsync -pt --files-from="$staging/files" "$output/" "$resources/runtime/"
for file in "$resources/runtime/"*; do
    [ -e "$file" ] || continue
    name=${file##*/}
    ln -s "../Resources/runtime/$name" "$macos/$name"
done

# .NET resolves AppContext.BaseDirectory to the managed DLL's physical directory.
ln -s ../../MacOS/AirDropPro.BluetoothHost "$resources/runtime/AirDropPro.BluetoothHost"

codesign --force --sign - "$bundle"
rsync -rltp --checksum --delete "$bundle/" "$output/AirDropPro.app/"
