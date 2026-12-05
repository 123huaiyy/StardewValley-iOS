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

echo "::group::Build static liblzma 5.6.4 + libarchive 3.7.7 (RAR4/RAR5/7Z/TAR/ZIP)"
XZ_VER="5.6.4"
LA_VER="3.7.7"
curl -fsSL --retry 5 -o "$WORK/xz.tar.gz" \
    "https://github.com/tukaani-project/xz/releases/download/v${XZ_VER}/xz-${XZ_VER}.tar.gz"
tar -xzf "$WORK/xz.tar.gz" -C "$WORK"
cmake -S "$WORK/xz-${XZ_VER}" -B "$WORK/xz-build" -G Ninja \
    -DCMAKE_SYSTEM_NAME=iOS \
    -DCMAKE_OSX_SYSROOT="$SDK" \
    -DCMAKE_OSX_ARCHITECTURES=arm64 \
    -DCMAKE_OSX_DEPLOYMENT_TARGET="$MIN_IOS" \
    -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_INSTALL_PREFIX="$OUT" \
    -DBUILD_SHARED_LIBS=OFF \
    -DBUILD_TESTING=OFF \
    -DXZ_TOOL_XZ=OFF \
    -DXZ_TOOL_XZDEC=OFF \
    -DXZ_TOOL_LZMADEC=OFF \
    -DXZ_TOOL_LZMAINFO=OFF \
    -DXZ_TOOL_SCRIPTS=OFF \
    -DXZ_DOC=OFF \
    -DXZ_NLS=OFF
cmake --build "$WORK/xz-build" --parallel
cmake --install "$WORK/xz-build"

curl -fsSL --retry 5 -o "$WORK/libarchive.tar.gz" \
    "https://github.com/libarchive/libarchive/releases/download/v${LA_VER}/libarchive-${LA_VER}.tar.gz"
tar -xzf "$WORK/libarchive.tar.gz" -C "$WORK"
cmake -S "$WORK/libarchive-${LA_VER}" -B "$WORK/la-build" -G Ninja \
    -DCMAKE_SYSTEM_NAME=iOS \
    -DCMAKE_OSX_SYSROOT="$SDK" \
    -DCMAKE_OSX_ARCHITECTURES=arm64 \
    -DCMAKE_OSX_DEPLOYMENT_TARGET="$MIN_IOS" \
    -DCMAKE_BUILD_TYPE=Release \
    -DBUILD_SHARED_LIBS=OFF \
    -DENABLE_TEST=OFF \
    -DENABLE_TAR=OFF \
    -DENABLE_CPIO=OFF \
    -DENABLE_CAT=OFF \
    -DENABLE_UNZIP=OFF \
    -DENABLE_ZLIB=ON \
    -DZLIB_INCLUDE_DIR="$SDK/usr/include" \
    -DZLIB_LIBRARY="$SDK/usr/lib/libz.tbd" \
    -DENABLE_LZMA=ON \
    -DLIBLZMA_INCLUDE_DIR="$OUT/include" \
    -DLIBLZMA_LIBRARY="$OUT/lib/liblzma.a" \
    -DENABLE_BZip2=OFF \
    -DENABLE_ICONV=OFF \
    -DENABLE_LIBXML2=OFF \
    -DENABLE_EXPAT=OFF \
    -DENABLE_OPENSSL=OFF \
    -DENABLE_NETTLE=OFF \
    -DENABLE_MBEDTLS=OFF \
    -DENABLE_CNG=OFF \
    -DENABLE_LZ4=OFF \
    -DENABLE_LZO=OFF \
    -DENABLE_ZSTD=OFF \
    -DENABLE_LIBB2=OFF \
    -DENABLE_PCREPOSIX=OFF \
    -DENABLE_PCRE2POSIX=OFF \
    -DENABLE_ACL=OFF \
    -DENABLE_XATTR=OFF \
    -DENABLE_WERROR=OFF
cmake --build "$WORK/la-build" --parallel --target archive_static
cp "$WORK/la-build/libarchive/libarchive.a" "$OUT/lib/libarchive.a"
cp "$WORK/libarchive-${LA_VER}/libarchive/archive.h" "$OUT/include/"
cp "$WORK/libarchive-${LA_VER}/libarchive/archive_entry.h" "$OUT/include/"
echo "::endgroup::"

ls -lh "$OUT/lib" "$OUT/src"
