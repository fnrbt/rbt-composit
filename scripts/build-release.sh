#!/usr/bin/env bash
# Build a self-contained Linux compositor archive. Prints the archive path.
set -euo pipefail

root=$(CDPATH= cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)
version=${1:?usage: bash scripts/build-release.sh VERSION OUTPUT_DIR}
out=${2:?usage: bash scripts/build-release.sh VERSION OUTPUT_DIR}
case "$version" in *[!a-zA-Z0-9._-]*|'') echo 'Invalid version' >&2; exit 2;; esac
out=$(mkdir -p -- "$out" && CDPATH= cd -- "$out" && pwd -P)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
name="composit-$version-linux-x64"
mkdir -p "$work/$name"
cd "$root"
dotnet publish Rbt.Composit.fsproj -c Release -r linux-x64 --self-contained true \
    --artifacts-path "$work/artifacts" -o "$work/$name" -p:Version="${version#v}" >&2
# Streaming depends on this helper; do not ship a silently incomplete release.
cc -shared -fPIC -o "$work/$name/libcomposit_ffmpeg.so" src/Streaming/ffmpeg_helpers.c \
    $(pkg-config --cflags --libs libavcodec libavutil libswscale)
test -s "$work/$name/assets/noto-sans/NotoSans-Regular.ttf"
test -s "$work/$name/assets/noto-sans/OFL.txt"
cat > "$work/$name/README.txt" <<'EOF'
Composit for Linux x86-64

Run ./Rbt.Composit from a logind-controlled VT, or run
./Rbt.Composit --headless --software-render for a software-rendered server.
The .NET runtime and Noto Sans font are included.

The host needs glibc and the usual .NET native dependencies. A hardware desktop
also needs libdrm, libgbm, EGL/Mesa, libinput and libudev. Streaming requires
libopus and the FFmpeg libraries matching those used to build this archive.
Hardware encoding, Xwayland and desktop integration need their system packages.
EOF
tar -C "$work" -czf "$out/$name.tar.gz" "$name"
printf '%s\n' "$out/$name.tar.gz"
