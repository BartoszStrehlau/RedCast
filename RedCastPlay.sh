#!/bin/bash
# RedCast Play for Linux: control panel that starts a phone game through scrcpy and switches the phone's cooling.
# Builds itself with the .NET SDK on the first run (and again when the source changes), then starts.
# --self-test checks the logic without a phone.
# scrcpy, adb and the optional scrcpy-server-redcast are taken from the bin/ folder next to this script;
# scrcpy and adb may also be on PATH.
here="$(cd "$(dirname "$(readlink -f "$0")")" && pwd)"
proj="$here/linux/RedCastPlay"
exe="$proj/bin/Release/net10.0/RedCastPlay"

# A .NET SDK installed with Microsoft's dotnet-install script lives in ~/.dotnet and is not always on PATH.
if ! command -v dotnet >/dev/null 2>&1 && [ -x "$HOME/.dotnet/dotnet" ]; then PATH="$HOME/.dotnet:$PATH"; fi
if [ -z "$DOTNET_ROOT" ] && [ -x "$HOME/.dotnet/dotnet" ]; then export DOTNET_ROOT="$HOME/.dotnet"; fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1

if [ ! -x "$exe" ] || [ -n "$(find "$proj" -maxdepth 1 \( -name '*.cs' -o -name '*.csproj' \) -newer "$exe" -print -quit)" ]; then
    if ! command -v dotnet >/dev/null 2>&1; then
        echo "RedCast Play needs the .NET 10 SDK to build itself: https://dotnet.microsoft.com/download/dotnet/10.0"
        exit 1
    fi
    echo "Building RedCast Play (first run, or the source changed; the first build downloads Avalonia from nuget.org)..."
    dotnet build "$proj" -c Release -nologo -v quiet -clp:NoSummary || { echo "RedCast Play: the build failed."; exit 1; }
fi
exec "$exe" --dir "$here/bin" "$@"
