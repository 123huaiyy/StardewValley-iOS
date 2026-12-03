#!/usr/bin/env bash
# Builds static iOS arm64 SDL2, OpenAL-Soft, and fetches LZ4 source for SVMono.
# Usage: scripts/build_deps_ios.sh <output_dir>
set -euo pipefail

OUT="$(mkdir -p "$1" && cd "$1" && pwd)"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

MIN_IOS="${MIN_IOS:-16.0}"
SDK="$(xcrun --sdk iphoneos --show-sdk-path)"
export CMAKE_POLICY_VERSION_MINIMUM=3.5

mkdir -p "$OUT/lib" "$OUT/include/SDL2" "$OUT/include/AL" "$OUT/src"

echo "::group::Build SDL2 2.30.11 (iOS arm64 static)"
git clone --quiet --depth 1 --branch release-2.30.11 https://github.com/libsdl-org/SDL.git "$WORK/sdl"
cmake -S "$WORK/sdl" -B "$WORK/sdl-build" -G Ninja \
    -DCMAKE_SYSTEM_NAME=iOS \
    -DCMAKE_OSX_SYSROOT="$SDK" \
    -DCMAKE_OSX_ARCHITECTURES=arm64 \
    -DCMAKE_OSX_DEPLOYMENT_TARGET="$MIN_IOS" \
    -DCMAKE_BUILD_TYPE=Release \
    -DSDL_SHARED=OFF \
    -DSDL_STATIC=ON \
    -DSDL_TEST=OFF \
    -DSDL_TESTS=OFF \
    -DSDL_HAPTIC=OFF \
    -DSDL_METAL=ON \
    -DSDL_OPENGLES=ON
cmake --build "$WORK/sdl-build" --parallel
cp "$WORK/sdl-build/libSDL2.a" "$OUT/lib/libSDL2.a"
if [ -f "$WORK/sdl-build/libSDL2main.a" ]; then
    cp "$WORK/sdl-build/libSDL2main.a" "$OUT/lib/libSDL2main.a"
fi
cp "$WORK/sdl/include/"*.h "$OUT/include/SDL2/"
cp "$WORK/sdl-build/include/SDL_config.h" "$OUT/include/SDL2/" 2>/dev/null || true
cp "$WORK/sdl-build/include-config-release/SDL2/SDL_config.h" "$OUT/include/SDL2/" 2>/dev/null || true
echo "::endgroup::"

echo "::group::Build OpenAL-Soft 1.24.2 (iOS arm64 static)"
git clone --quiet --depth 1 --branch 1.24.2 https://github.com/kcat/openal-soft.git "$WORK/openal"
cmake -S "$WORK/openal" -B "$WORK/openal-build" -G Ninja \
    -DCMAKE_SYSTEM_NAME=iOS \
    -DCMAKE_OSX_SYSROOT="$SDK" \
    -DCMAKE_OSX_ARCHITECTURES=arm64 \
    -DCMAKE_OSX_DEPLOYMENT_TARGET="$MIN_IOS" \
    -DCMAKE_BUILD_TYPE=Release \
    -DLIBTYPE=STATIC \
    -DALSOFT_UTILS=OFF \
    -DALSOFT_EXAMPLES=OFF \
    -DALSOFT_TESTS=OFF \
    -DALSOFT_BACKEND_COREAUDIO=ON \
    -DALSOFT_EMBED_HRTF_DATA=OFF
cmake --build "$WORK/openal-build" --parallel
cp "$WORK/openal-build/libopenal.a" "$OUT/lib/libopenal.a"
cp "$WORK/openal/include/AL/"*.h "$OUT/include/AL/"
echo "::endgroup::"

echo "::group::Fetch LZ4 v1.10.0 source"
curl -fsSL --retry 5 -o "$OUT/src/lz4.c" https://raw.githubusercontent.com/lz4/lz4/v1.10.0/lib/lz4.c
curl -fsSL --retry 5 -o "$OUT/src/lz4.h" https://raw.githubusercontent.com/lz4/lz4/v1.10.0/lib/lz4.h
echo "::endgroup::"

ls -lh "$OUT/lib" "$OUT/src"
