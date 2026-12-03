#!/bin/sh
set -eu

repository=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
cd "$repository"

if [ "$#" -eq 0 ]; then
    set -- arm64 x64
fi

for architecture in "$@"; do
    case "$architecture" in
        arm64|x64) ;;
        *) echo "Usage: $0 [arm64] [x64]" >&2; exit 2 ;;
    esac

    publish="bin/delivery/ChipShift64-osx-$architecture"
    contents="$publish/ChipShift64.app/Contents"
    dotnet publish src/ChipShift64.Mac/ChipShift64.Mac.csproj -c Release -r "osx-$architecture" --self-contained false -o "$publish"
    mkdir -p "$contents/MacOS" "$contents/Resources"
    mv -f "$publish/ChipShift64" "$contents/MacOS/ChipShift64"
    cp src/ChipShift64.Mac/Assets/Info.plist "$contents/Info.plist"
    cp src/ChipShift64.Mac/Assets/ChipShift64.icns "$contents/Resources/ChipShift64.icns"
done
