#!/bin/sh
# Builds CalmSynth on the Mac: the plugin as CLAP, VST3 and Audio Unit, and the command line.
# The Windows build is build-clap.ps1. Needs Rust, CMake and Ninja (brew install cmake ninja).
#
#   ./build-mac.sh              the plugins in build/ (CalmSynth.clap, .vst3, .component),
#                               the command line in target/release/calmsynth
#   ./build-mac.sh --universal  the plugins and the command line for Apple silicon and Intel
#   ./build-mac.sh --install    also copies the plugins into ~/Library/Audio/Plug-Ins, for
#                               hosts to find without the controller (which, when Lightspeed
#                               installs it, links its own copies there instead)
set -e
# The oldest macOS the plugins run on, for the C++ cargo builds too, as mac/CMakeLists.txt says.
export MACOSX_DEPLOYMENT_TARGET=11.0
cd "$(dirname "$0")"
universal=0
install=0
for argument in "$@"; do
    case "$argument" in
        --universal) universal=1 ;;
        --install) install=1 ;;
        *) echo "Unknown option $argument"; exit 2 ;;
    esac
done

# The plugin as a static library, its entry under the name mac/entry.cpp wraps; then the
# command line. For both kinds of Mac, each is built for each and joined with lipo.
if [ "$universal" = 1 ]; then
    for target in aarch64-apple-darwin x86_64-apple-darwin; do
        cargo rustc --release --target "$target" -p calmsynth-plugin --features wrapped --crate-type staticlib
        cargo build --release --target "$target" -p calmsynth-cli
    done
    mkdir -p target/universal
    lipo -create -output target/universal/libcalmsynth_plugin.a \
        target/aarch64-apple-darwin/release/libcalmsynth_plugin.a target/x86_64-apple-darwin/release/libcalmsynth_plugin.a
    lipo -create -output target/release/calmsynth \
        target/aarch64-apple-darwin/release/calmsynth target/x86_64-apple-darwin/release/calmsynth
    static="$PWD/target/universal/libcalmsynth_plugin.a"
    architectures="arm64;x86_64"
else
    cargo rustc --release -p calmsynth-plugin --features wrapped --crate-type staticlib
    cargo build --release -p calmsynth-cli
    static="$PWD/target/release/libcalmsynth_plugin.a"
    architectures="$(uname -m)"
fi

cmake -S mac -B build/mac -G Ninja -DCMAKE_BUILD_TYPE=Release \
    -DCALMSYNTH_STATIC="$static" -DCMAKE_OSX_ARCHITECTURES="$architectures"
cmake --build build/mac

# Each bundle signed ad hoc as a whole: the linker signs only the binary, and a host that checks
# the signature, as Live's scanner does, refuses a bundle whose resources are not sealed.
for kind in clap vst3 component; do
    rm -rf "build/CalmSynth.$kind"
    cp -R "build/mac/assets/CalmSynth.$kind" build/
    codesign --force --deep --sign - "build/CalmSynth.$kind"
done
echo "Built build/CalmSynth.clap, build/CalmSynth.vst3, build/CalmSynth.component and target/release/calmsynth."

if [ "$install" = 1 ]; then
    plugins="$HOME/Library/Audio/Plug-Ins"
    mkdir -p "$plugins/CLAP" "$plugins/VST3" "$plugins/Components"
    for pair in clap:CLAP vst3:VST3 component:Components; do
        kind="${pair%%:*}"
        folder="$plugins/${pair#*:}"
        rm -rf "$folder/CalmSynth.$kind"
        cp -R "build/CalmSynth.$kind" "$folder/"
    done
    # So that hosts see the new Audio Unit without a restart of the system's registrar.
    killall -9 AudioComponentRegistrar 2>/dev/null || true
    echo "Installed into $plugins."
fi
