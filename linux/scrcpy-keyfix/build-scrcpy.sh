#!/bin/bash
# Builds scrcpy 5.0.1 with keyfix.patch and puts it into the repo's bin/ folder (bin/scrcpy plus its two icons).
# Only needed when held keys reach the game as short taps (KDE Plasma with plasma-keyboard): see the README.
#
# Needs: git, gcc, meson, ninja, pkg-config and the development packages of SDL3, FFmpeg, libusb and libdrm.
#   Fedora:  sudo dnf install git gcc meson ninja-build pkgconf-pkg-config SDL3-devel ffmpeg-free-devel libusb1-devel libdrm-devel
# On an image-based system (Bazzite, Silverblue...) run it in a container of the same Fedora version instead:
#   podman run --rm --security-opt label=disable -v "$PWD:/repo" -w /repo registry.fedoraproject.org/fedora:45 bash -c \
#     'dnf -y install git gcc meson ninja-build pkgconf-pkg-config SDL3-devel ffmpeg-free-devel libusb1-devel libdrm-devel && linux/scrcpy-keyfix/build-scrcpy.sh'
set -e
here="$(cd "$(dirname "$(readlink -f "$0")")" && pwd)"
out="$(cd "$here/../.." && pwd)/bin"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

git clone --quiet --depth 1 --branch v5.0.1 https://github.com/Genymobile/scrcpy.git "$work/scrcpy"
git -C "$work/scrcpy" apply "$here/keyfix.patch"
meson setup "$work/build" "$work/scrcpy" --buildtype=release --strip -Db_lto=true -Dcompile_server=false -Dportable=true
ninja -C "$work/build"

mkdir -p "$out"
cp "$work/build/app/scrcpy" "$out/scrcpy.new" && mv -f "$out/scrcpy.new" "$out/scrcpy"
cp "$work/scrcpy/app/data/scrcpy.png" "$work/scrcpy/app/data/disconnected.png" "$out/"
echo
echo "Built: $out/scrcpy  ($("$out/scrcpy" --version | head -1))"
echo "It also needs scrcpy-server from the scrcpy 5.0.1 release in the same folder."
