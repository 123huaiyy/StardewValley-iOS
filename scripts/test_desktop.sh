#!/usr/bin/env bash
# Runs automated tests on macOS:
#   1. Native C tests for gl_shim.c (DXT1/3/5 decoders & GLSL->GLES sanitizer)
#   2. StS2Mono's full Harmony + DriftMod interpreter test suite
#   3. SVMono.Tests on patched desktop Mono 9.0.22 Interpreter (AutoCompat, Harmony 2.4.2, Crash Sentinel)
set -euo pipefail

NET_VERSION="${NET_VERSION:-9.0.22}"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
MONO_OSX="$(cd "$1" && pwd)"
HARMONY_OUT="$(cd "$2" && pwd)"
MANAGED_OUT="$(cd "$3" && pwd)"

echo "::group::1. Native C gl_shim unit tests"
cc -O2 -Wall -DSVMONO_GL_SHIM_TEST -I"$ROOT/native" \
    "$ROOT/native/gl_shim.c" "$ROOT/native/test_gl_shim.c" -o /tmp/test_gl_shim
/tmp/test_gl_shim
echo "::endgroup::"

echo "::group::2a. SVMono.Tests on patched desktop Mono 9.0.22 STRICT DUAL-MAPPED RX/RW ARM64 JIT"
APP="$ROOT/work/svmono-tests"
rm -rf "$APP"
dotnet publish "$ROOT/managed/SVMono.Tests/SVMono.Tests.csproj" -c Release -r osx-arm64 --self-contained \
    -p:RuntimeFrameworkVersion="$NET_VERSION" -o "$APP" --nologo
cp -f "$MONO_OSX/libcoreclr.dylib" "$APP/libcoreclr.dylib"
cp -f "$MONO_OSX/System.Private.CoreLib.dll" "$APP/System.Private.CoreLib.dll"
cp -f "$HARMONY_OUT/0Harmony.dll" "$HARMONY_OUT/StS2Mono.Harmony.dll" "$APP/"

SVMONO_TEST_DUALMAP_JIT=1 "$APP/SVMono.Tests"
echo "::endgroup::"

echo "::group::2b. SVMono.Tests on patched desktop Mono 9.0.22 STANDARD ARM64 JIT"
"$APP/SVMono.Tests"
echo "::endgroup::"

echo "::group::2c. SVMono.Tests on patched desktop Mono 9.0.22 INTERPRETER fallback"
MONO_ENV_OPTIONS="--interpreter" MONO_INTERPRETER_OPTIONS="-inline" "$APP/SVMono.Tests"
echo "::endgroup::"
