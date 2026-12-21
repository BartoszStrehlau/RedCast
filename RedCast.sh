#!/bin/bash
# RedCast for Linux: low-latency viewer for the wired screen cast of RedMagic / nubia phones.
# Builds itself with the .NET SDK on the first run (and again when the source changes), then starts.
# Options are the same as on Windows: --fullscreen --game --bitrate N --fps N (60/90/120/144) --native
# --no-audio --no-control --left-key X --right-key Y --game-panel, plus --self-test (checks this PC, no phone).
# scrcpy-server (and optionally adb) are taken from the bin/ folder next to this script; adb may also be on PATH.
here="$(cd "$(dirname "$(readlink -f "$0")")" && pwd)"
proj="$here/linux/RedCast"
exe="$proj/bin/Release/net10.0/RedCast"

# A .NET SDK installed with Microsoft's dotnet-install script lives in ~/.dotnet and is not always on PATH.
if ! command -v dotnet >/dev/null 2>&1 && [ -x "$HOME/.dotnet/dotnet" ]; then PATH="$HOME/.dotnet:$PATH"; fi
if [ -z "$DOTNET_ROOT" ] && [ -x "$HOME/.dotnet/dotnet" ]; then export DOTNET_ROOT="$HOME/.dotnet"; fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1

if [ ! -x "$exe" ] || [ -n "$(find "$proj" -maxdepth 1 \( -name '*.cs' -o -name '*.csproj' \) -newer "$exe" -print -quit)" ]; then
    if ! command -v dotnet >/dev/null 2>&1; then
        echo "RedCast needs the .NET 10 SDK to build itself: https://dotnet.microsoft.com/download/dotnet/10.0"
        exit 1
    fi
    echo "Building RedCast (first run, or the source changed)..."
    dotnet build "$proj" -c Release -nologo -v quiet -clp:NoSummary || { echo "RedCast: the build failed."; exit 1; }
fi
exec "$exe" --dir "$here/bin" "$@"
