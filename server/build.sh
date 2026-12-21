#!/bin/bash
# Builds scrcpy-server-redcast: scrcpy 5.1's server with the files in src/ laid over it.
# Result: bin/scrcpy-server-redcast in the repository root (bin/ is not in git).
#
#   server/build.sh                    # downloads the scrcpy v5.1 source with git
#   server/build.sh /path/to/scrcpy    # uses a scrcpy v5.1 source tree you already have
#
# Needs: a JDK (javac and java on PATH) and ANDROID_HOME pointing at an Android SDK that has
# platforms/android-37.2 and build-tools/37.0.0 (sdkmanager "platforms;android-37.2" "build-tools;37.0.0").
# Other versions: set ANDROID_PLATFORM / ANDROID_BUILD_TOOLS, as scrcpy's own build_without_gradle.sh allows.
set -e
SCRCPY_TAG=v5.1
here="$(cd "$(dirname "$(readlink -f "$0")")" && pwd)"
out="$(cd "$here/.." && pwd)/bin/scrcpy-server-redcast"
[ -n "$ANDROID_HOME" ] || { echo "Set ANDROID_HOME to your Android SDK folder."; exit 1; }
command -v javac >/dev/null || { echo "javac not found: install a JDK."; exit 1; }

work="$(mktemp -d)"; trap 'rm -rf "$work"' EXIT
if [ -n "$1" ]; then
    src="$(realpath "$1")"
else
    src="$work/scrcpy"
    git clone --quiet --depth 1 --branch "$SCRCPY_TAG" https://github.com/Genymobile/scrcpy.git "$src"
fi
grep -q "^SCRCPY_VERSION_NAME=${SCRCPY_TAG#v}\$" "$src/server/build_without_gradle.sh" \
    || { echo "$src is not a scrcpy ${SCRCPY_TAG#v} source tree: the files in src/ are made for that version."; exit 1; }

cp -r "$src/server" "$work/server"
cp -r "$here/src/." "$work/server/src/main/java/"
# scrcpy's script lists its source folders one by one: add ours.
sed -i 's|^    com/genymobile/scrcpy/wrappers/\*\.java \\$|    com/genymobile/scrcpy/wrappers/*.java \\\n    com/genymobile/scrcpy/redcast/*.java \\|' "$work/server/build_without_gradle.sh"
grep -q 'scrcpy/redcast/\*\.java' "$work/server/build_without_gradle.sh" \
    || { echo "Could not add the redcast folder to scrcpy's build script (did its layout change?)."; exit 1; }
BUILD_DIR="$work/out" bash "$work/server/build_without_gradle.sh"

mkdir -p "$(dirname "$out")"
cp "$work/out/scrcpy-server" "$out.new" && mv -f "$out.new" "$out"
echo
echo "Built: $out"
