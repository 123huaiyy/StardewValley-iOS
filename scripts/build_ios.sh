#!/usr/bin/env bash
# Builds StardewValley-iOS-Shell-unsigned.ipa + SVMono-dotnet-base.zip for iOS arm64.
# Contains ZERO copyrighted game files; game DLLs & Content are injected locally by scripts/package_local_ipa.ps1.
set -euo pipefail

NET_VERSION="${NET_VERSION:-9.0.22}"
SKIA_VERSION="${SKIA_VERSION:-2.88.9}"
SMAPI_VERSION="${SMAPI_VERSION:-4.5.2}"
BRIDGE_VERSION="${BRIDGE_VERSION:-dev}"
MIN_IOS="16.0"

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
WORK="$ROOT/work/ios-build"
OUT="$ROOT/out"
MONO_BUILD="$(cd "${MONO_BUILD:?set MONO_BUILD}" && pwd)"
DEPS_DIR="$(cd "${DEPS_DIR:?set DEPS_DIR}" && pwd)"
HARMONY_OUT="$(cd "${HARMONY_OUT:?set HARMONY_OUT}" && pwd)"
MANAGED_OUT="$(cd "${MANAGED_OUT:?set MANAGED_OUT}" && pwd)"

rm -rf "$WORK" "$OUT"
mkdir -p "$WORK" "$OUT/dotnet/smapi-internal" "$OUT/default_mods"

SDK="$(xcrun --sdk iphoneos --show-sdk-path)"
CC="$(xcrun --sdk iphoneos -f clang)"
SWIFTC="$(xcrun --sdk iphoneos -f swiftc)"
CFLAGS=(-isysroot "$SDK" -arch arm64 -miphoneos-version-min="$MIN_IOS")

fetch_nuget() {
    local id="$1" ver="$2" dest="$3"
    echo "::group::NuGet $id $ver"
    curl -fsSL --retry 5 -o "$WORK/$id.nupkg" \
        "https://api.nuget.org/v3-flatcontainer/$id/$ver/$id.$ver.nupkg"
    mkdir -p "$dest"
    unzip -q -o "$WORK/$id.nupkg" -d "$dest"
    echo "::endgroup::"
}

fetch_nuget microsoft.netcore.app.runtime.mono.ios-arm64 "$NET_VERSION" "$WORK/runtime"
fetch_nuget skiasharp "$SKIA_VERSION" "$WORK/skiasharp"
fetch_nuget skiasharp.nativeassets.ios "$SKIA_VERSION" "$WORK/skiasharp-ios"

NATIVE="$WORK/runtime/runtimes/ios-arm64/native"
LIB="$WORK/runtime/runtimes/ios-arm64/lib/net9.0"
MONO_LIB="$MONO_BUILD/lib"
AOT="$MONO_BUILD/cross/mono-aot-cross"
chmod +x "$MONO_BUILD/cross/"*

# ---- 1. Assemble SVMono-dotnet-base (BCL + SMAPI 4.5.2 patched + SVMono) -----
# Assemble managed DLLs FIRST so secondary arm64 AOT compiles the exact final MVIDs.
echo "::group::Assemble SVMono-dotnet-base + patched SMAPI $SMAPI_VERSION"
cp "$NATIVE/System.Private.CoreLib.dll" "$OUT/dotnet/"
cp "$LIB/"*.dll "$OUT/dotnet/"
cp "$HARMONY_OUT/0Harmony.dll" "$HARMONY_OUT/StS2Mono.Harmony.dll" "$OUT/dotnet/"
cp "$HARMONY_OUT/0Harmony.dll" "$HARMONY_OUT/StS2Mono.Harmony.dll" "$OUT/dotnet/smapi-internal/"
cp "$MANAGED_OUT/SVMono.Bootstrap.dll" "$MANAGED_OUT/SVMono.GameFixes.dll" "$OUT/dotnet/"
for cecil_dll in Mono.Cecil.dll Mono.Cecil.Rocks.dll Mono.Cecil.Mdb.dll Mono.Cecil.Pdb.dll; do
    if [ -f "$MANAGED_OUT/$cecil_dll" ]; then
        cp -f "$MANAGED_OUT/$cecil_dll" "$OUT/dotnet/$cecil_dll"
    elif [ -f "$MANAGED_OUT/patcher/$cecil_dll" ]; then
        cp -f "$MANAGED_OUT/patcher/$cecil_dll" "$OUT/dotnet/$cecil_dll"
    fi
done
[ -f "$OUT/dotnet/Mono.Cecil.Rocks.dll" ] || { echo "Mono.Cecil.Rocks.dll missing!" >&2; exit 1; }

# Copy portable SkiaSharp.dll (2.88.9) from NuGet — strictly net6.0 / netstandard2.0 (NEVER net6.0-tvos/ios!)
SKIA_DLL=""
for cand in \
    "$WORK/skiasharp/lib/net6.0/SkiaSharp.dll" \
    "$WORK/skiasharp/lib/net8.0/SkiaSharp.dll" \
    "$WORK/skiasharp/lib/netstandard2.0/SkiaSharp.dll"; do
    if [ -f "$cand" ]; then
        SKIA_DLL="$cand"
        break
    fi
done
[ -n "$SKIA_DLL" ] || { echo "Portable SkiaSharp.dll not found in NuGet!" >&2; ls -R "$WORK/skiasharp/lib"; exit 1; }
echo "Using portable SkiaSharp.dll: $SKIA_DLL"
cp "$SKIA_DLL" "$OUT/dotnet/SkiaSharp.dll"

# Fetch official SMAPI 4.5.2 installer and extract macOS bundle
curl -fsSL --retry 5 -o "$WORK/smapi.zip" \
    "https://github.com/Pathoschild/SMAPI/releases/download/$SMAPI_VERSION/SMAPI-$SMAPI_VERSION-installer.zip"
mkdir -p "$WORK/smapi-inst" "$WORK/smapi-unix"
unzip -q -o "$WORK/smapi.zip" -d "$WORK/smapi-inst"
INSTALL_DAT="$(find "$WORK/smapi-inst" -path '*internal/macOS/install.dat' | head -n 1)"
[ -f "$INSTALL_DAT" ] || INSTALL_DAT="$(find "$WORK/smapi-inst" -path '*internal/linux/install.dat' | head -n 1)"
[ -f "$INSTALL_DAT" ] || { echo "install.dat not found in SMAPI installer" >&2; exit 1; }
echo "Using SMAPI payload: $INSTALL_DAT"
unzip -q -o "$INSTALL_DAT" -d "$WORK/smapi-unix"

# Copy smapi-internal deps (preserving our interpreter-patched 0Harmony.dll!)
cp -R "$WORK/smapi-unix/smapi-internal/"* "$OUT/dotnet/smapi-internal/"
cp -f "$HARMONY_OUT/0Harmony.dll" "$OUT/dotnet/smapi-internal/0Harmony.dll"
cp -f "$HARMONY_OUT/StS2Mono.Harmony.dll" "$OUT/dotnet/smapi-internal/StS2Mono.Harmony.dll"
# Also copy Mono.Cecil from smapi-internal to dotnet root if not already present
cp -n "$OUT/dotnet/smapi-internal/Mono.Cecil"*.dll "$OUT/dotnet/" 2>/dev/null || true

# Copy default SMAPI mods (ConsoleCommands, SaveBackup)
if [ -d "$WORK/smapi-unix/Mods" ]; then
    cp -R "$WORK/smapi-unix/Mods/"* "$OUT/default_mods/"
fi

# Patch official StardewModdingAPI.dll with SVMono.SmapiPatcher!
dotnet "$MANAGED_OUT/patcher/SVMono.SmapiPatcher.dll" patch-smapi \
    "$WORK/smapi-unix/StardewModdingAPI.dll" \
    "$OUT/dotnet/SVMono.GameFixes.dll" \
    "$OUT/dotnet/StardewModdingAPI.dll"

# Copy SMAPI runtime metadata/config files if present at root
for f in StardewModdingAPI.deps.json StardewModdingAPI.runtimeconfig.json; do
    [ -f "$WORK/smapi-unix/$f" ] && cp "$WORK/smapi-unix/$f" "$OUT/dotnet/" || true
done

echo "$NET_VERSION+smapi-$SMAPI_VERSION+b$BRIDGE_VERSION" > "$OUT/dotnet/BUNDLE_STAMP.txt"
echo "::endgroup::"

# ---- 2. Multi-assembly arm64 AOT compilation (with interpreter support) ------
# AOT-compiles CoreLib + hot open-source BCL / JSON / XML / Regex / Cecil / GameFixes
# assemblies into native arm64 machine code while keeping game/SMAPI/mod DLLs interpreted
# so Harmony's mono_interp_redirect_method remains 100% intact.
echo "::group::AOT-compile CoreLib + hot open-source BCL/JSON/XML/GameFixes"
mkdir -p "$WORK/aot-out"
AOT_OBJS=()
AOT_SYMS=()
AOT_MONO_PATH="$OUT/dotnet:$OUT/dotnet/smapi-internal"

# 2a. Primary CoreLib (carries shared trampoline tables)
CORE_AOT_ARGS="static,asmonly,direct-icalls,full,interp,mtriple=arm64-ios"
CORE_AOT_ARGS+=",ntrampolines=16384,nrgctx-trampolines=16384,nimt-trampolines=2048"
CORE_AOT_ARGS+=",ngsharedvt-trampolines=16384,nftnptr-arg-trampolines=8192,nunbox-arbitrary-trampolines=4096"
CORE_AOT_ARGS+=",outfile=$WORK/aot-out/System.Private.CoreLib.dll.s"
MONO_PATH="$AOT_MONO_PATH" "$AOT" --aot="$CORE_AOT_ARGS" "$OUT/dotnet/System.Private.CoreLib.dll"
"$CC" "${CFLAGS[@]}" -c "$WORK/aot-out/System.Private.CoreLib.dll.s" -o "$WORK/aot-out/System.Private.CoreLib.o"
CORE_SYM="$(nm -gU "$WORK/aot-out/System.Private.CoreLib.o" | awk '/_mono_aot_module_.*_info$/ { sub(/^_/, "", $3); print $3; exit }')"
[ -n "$CORE_SYM" ] || { echo "Failed to extract CoreLib AOT symbol!" >&2; exit 1; }
AOT_OBJS+=("$WORK/aot-out/System.Private.CoreLib.o")
AOT_SYMS+=("$CORE_SYM")
echo "  AOT [core]: System.Private.CoreLib.dll -> $CORE_SYM"

# 2b. Secondary hot open-source assemblies (massive speedup for LINQ, JSON, SaveGame XML, Regex, Collections, Cecil, GameFixes)
SECONDARY_AOT_DLLS=(
    "$OUT/dotnet/System.Linq.dll"
    "$OUT/dotnet/System.Collections.dll"
    "$OUT/dotnet/System.Collections.Concurrent.dll"
    "$OUT/dotnet/System.Collections.Immutable.dll"
    "$OUT/dotnet/System.Memory.dll"
    "$OUT/dotnet/System.Text.RegularExpressions.dll"
    "$OUT/dotnet/System.Text.Json.dll"
    "$OUT/dotnet/System.Private.Xml.dll"
    "$OUT/dotnet/System.Private.Xml.Linq.dll"
    "$OUT/dotnet/System.IO.Compression.dll"
    "$OUT/dotnet/System.Runtime.Numerics.dll"
    "$OUT/dotnet/System.Private.Uri.dll"
    "$OUT/dotnet/System.Linq.Expressions.dll"
    "$OUT/dotnet/smapi-internal/Newtonsoft.Json.dll"
    "$OUT/dotnet/smapi-internal/StardewModdingAPI.Toolkit.CoreInterfaces.dll"
    "$OUT/dotnet/smapi-internal/StardewModdingAPI.Toolkit.dll"
    "$OUT/dotnet/Mono.Cecil.dll"
    "$OUT/dotnet/Mono.Cecil.Rocks.dll"
    "$OUT/dotnet/SVMono.GameFixes.dll"
)

for dll in "${SECONDARY_AOT_DLLS[@]}"; do
    if [ ! -f "$dll" ]; then
        echo "  AOT [skip missing]: $dll"
        continue
    fi
    base="$(basename "$dll" .dll)"
    s_file="$WORK/aot-out/${base}.dll.s"
    o_file="$WORK/aot-out/${base}.o"
    if MONO_PATH="$AOT_MONO_PATH" "$AOT" \
        --aot="static,asmonly,direct-icalls,full,interp,mtriple=arm64-ios,outfile=$s_file" \
        "$dll" >"$WORK/aot-out/${base}.log" 2>&1 \
        && "$CC" "${CFLAGS[@]}" -c "$s_file" -o "$o_file"; then
        sym="$(nm -gU "$o_file" | awk '/_mono_aot_module_.*_info$/ { sub(/^_/, "", $3); print $3; exit }')"
        if [ -n "$sym" ]; then
            AOT_OBJS+=("$o_file")
            AOT_SYMS+=("$sym")
            echo "  AOT [ok]: ${base}.dll -> $sym ($(du -h "$o_file" | awk '{print $1}'))"
        else
            echo "  AOT [warn no symbol]: ${base}.dll"
        fi
    else
        echo "  AOT [warn fallback to interp]: ${base}.dll ($(tail -n 2 "$WORK/aot-out/${base}.log" | tr '\n' ' '))"
    fi
done

cat > "$WORK/aot_modules.c" <<'EOF'
extern void mono_aot_register_module(void **aot_info);
EOF
for sym in "${AOT_SYMS[@]}"; do
    echo "extern void *${sym};" >> "$WORK/aot_modules.c"
done
echo "int sv_register_aot_modules(void) {" >> "$WORK/aot_modules.c"
for sym in "${AOT_SYMS[@]}"; do
    echo "    mono_aot_register_module((void **)${sym});" >> "$WORK/aot_modules.c"
done
echo "    return ${#AOT_SYMS[@]};" >> "$WORK/aot_modules.c"
echo "}" >> "$WORK/aot_modules.c"
"$CC" "${CFLAGS[@]}" -O2 -c "$WORK/aot_modules.c" -o "$WORK/aot_modules.o"
echo "Total AOT arm64 modules linked: ${#AOT_SYMS[@]}"
echo "::endgroup::"

# ---- 3. Detect SkiaSharp static vs dynamic framework -------------------------
SKIA_FW="$WORK/skiasharp-ios/runtimes/ios/native/libSkiaSharp.framework"
SKIA_BIN="$SKIA_FW/libSkiaSharp"
SKIA_IS_STATIC=0
if file "$SKIA_BIN" | grep -qi "ar archive"; then
    SKIA_IS_STATIC=1
    echo "SkiaSharp iOS native binary is a static archive"
else
    echo "SkiaSharp iOS native binary is a dynamic framework (will embed in App/Frameworks)"
fi

# ---- 3. Generate sorted compile-time symbol tables (native_syms.c) -----------
echo "::group::Generate native symbol tables"
BCL_LIBS=(
    "$NATIVE/libSystem.Native.a"
    "$NATIVE/libSystem.IO.Compression.Native.a"
    "$NATIVE/libSystem.Security.Cryptography.Native.Apple.a"
)

emit_table() {
    local tbl_name="$1" pattern="$2"
    shift 2
    local tmp_syms="$WORK/${tbl_name}.txt"
    : > "$tmp_syms"
    for lib in "$@"; do
        [ -f "$lib" ] && nm -gU "$lib" 2>/dev/null | awk '$2 == "T" { print $3 }' >> "$tmp_syms" || true
    done
    sed 's/^_//' "$tmp_syms" | grep -E "$pattern" | grep -v -E '^(_Z|__)' | LC_ALL=C sort -u > "${tmp_syms}.sorted"
    local count
    count=$(wc -l < "${tmp_syms}.sorted" | tr -d ' ')
    echo "$tbl_name: $count symbols"
    while read -r s; do
        [ -n "$s" ] && echo "extern void $s(void);"
    done < "${tmp_syms}.sorted" >> "$WORK/native_syms.c"
    echo "const sv_sym ${tbl_name}[] = {" >> "$WORK/native_syms.c"
    while read -r s; do
        [ -n "$s" ] && echo "    { \"$s\", (void *)$s },"
    done < "${tmp_syms}.sorted" >> "$WORK/native_syms.c"
    echo "};" >> "$WORK/native_syms.c"
    echo "const size_t ${tbl_name}_count = sizeof(${tbl_name}) / sizeof(${tbl_name}[0]);" >> "$WORK/native_syms.c"
}

cat > "$WORK/native_syms.c" <<'EOF'
#include <stddef.h>
typedef struct { const char *name; void *fn; } sv_sym;
EOF

emit_table "sv_bcl_syms" '^(SystemNative_|CompressionNative_|Brotli|AppleCryptoNative_)' "${BCL_LIBS[@]}"
emit_table "sv_sdl_syms" '^SDL_' "$DEPS_DIR/lib/libSDL2.a"
emit_table "sv_openal_syms" '^(al[A-Z0-9]|alc[A-Z0-9])' "$DEPS_DIR/lib/libopenal.a"
if [ "$SKIA_IS_STATIC" -eq 1 ]; then
    emit_table "sv_skia_syms" '^(sk_|gr_|skottie_)' "$SKIA_BIN"
else
    cat >> "$WORK/native_syms.c" <<'EOF'
const sv_sym sv_skia_syms[] = { { "", NULL } };
const size_t sv_skia_syms_count = 0;
EOF
fi
echo "::endgroup::"

# ---- 4. Compile C / Objective-C / SwiftUI ------------------------------------
echo "::group::Compile native C / ObjC / SwiftUI"
"$CC" "${CFLAGS[@]}" -O2 -Wall -I"$ROOT/native" -I"$DEPS_DIR/src" \
    -c "$DEPS_DIR/src/lz4.c" -o "$WORK/lz4.o"
"$CC" "${CFLAGS[@]}" -O2 -Wall -I"$ROOT/native" -I"$DEPS_DIR/src" \
    -c "$ROOT/native/lz4_bridge.c" -o "$WORK/lz4_bridge.o"
"$CC" "${CFLAGS[@]}" -O2 -Wall -DGLES_SILENCE_DEPRECATION -I"$ROOT/native" \
    -c "$ROOT/native/gl_shim.c" -o "$WORK/gl_shim.o"
"$CC" "${CFLAGS[@]}" -O2 -Wall -I"$ROOT/native" \
    -c "$ROOT/native/SVZipArchive.c" -o "$WORK/SVZipArchive.o"
"$CC" "${CFLAGS[@]}" -fobjc-arc -O2 -Wall -I"$ROOT/native" -I"$DEPS_DIR/include/SDL2" \
    -c "$ROOT/native/sdl_shim.m" -o "$WORK/sdl_shim.o"
"$CC" "${CFLAGS[@]}" -fobjc-arc -O2 -Wall -I"$ROOT/native" -I"$DEPS_DIR/include/SDL2" -I"$NATIVE/include/mono-2.0" \
    -DBRIDGE_VERSION="\"$BRIDGE_VERSION\"" -DRUNTIME_VERSION="\"$NET_VERSION+svmono\"" \
    -c "$ROOT/native/bridge.m" -o "$WORK/bridge.o"
"$CC" "${CFLAGS[@]}" -O2 -c "$WORK/native_syms.c" -o "$WORK/native_syms.o"

"$SWIFTC" -target "arm64-apple-ios${MIN_IOS}" -sdk "$SDK" -O \
    -import-objc-header "$ROOT/native/ui/SVMono-Bridging-Header.h" \
    -I "$ROOT/native" -I "$ROOT/native/ui" \
    -parse-as-library -whole-module-optimization \
    -emit-object -o "$WORK/sv_ui.o" \
    "$ROOT/native/ui/SVOverlayHost.swift" \
    "$ROOT/native/ui/SVTouchOverlay.swift" \
    "$ROOT/native/ui/SVModManagerView.swift" \
    "$ROOT/native/ui/SVWorkshopView.swift"
echo "::endgroup::"

# ---- 5. Link native StardewValley iOS arm64 executable -----------------------
echo "::group::Link StardewValley executable"
SWIFT_TOOLCHAIN_LIB="$(dirname "$SWIFTC")/../lib/swift/iphoneos"
LINK_EXTRA=()
if [ -f "$DEPS_DIR/lib/libSDL2main.a" ]; then
    LINK_EXTRA+=("-Wl,-force_load,$DEPS_DIR/lib/libSDL2main.a")
fi
if [ "$SKIA_IS_STATIC" -eq 1 ]; then
    LINK_EXTRA+=("$SKIA_BIN")
else
    LINK_EXTRA+=("-F$WORK/skiasharp-ios/runtimes/ios/native" "-framework" "libSkiaSharp" "-Wl,-rpath,@executable_path/Frameworks")
fi

APP_DIR="$WORK/Payload/StardewValley.app"
mkdir -p "$APP_DIR/Frameworks"

"$CC" "${CFLAGS[@]}" -Wl,-pie -Wl,-export_dynamic -o "$APP_DIR/StardewValley" \
    "$WORK/bridge.o" "$WORK/sdl_shim.o" "$WORK/gl_shim.o" "$WORK/lz4.o" "$WORK/lz4_bridge.o" \
    "$WORK/SVZipArchive.o" "$WORK/native_syms.o" "$WORK/aot_modules.o" "$WORK/sv_ui.o" \
    "${AOT_OBJS[@]}" \
    "${LINK_EXTRA[@]}" \
    "$DEPS_DIR/lib/libSDL2.a" \
    "$DEPS_DIR/lib/libopenal.a" \
    "$MONO_LIB/libmonosgen-2.0.a" \
    "$MONO_LIB/libmono-component-marshal-ilgen-static.a" \
    "$MONO_LIB/libmono-component-hot_reload-stub-static.a" \
    "$MONO_LIB/libmono-component-debugger-stub-static.a" \
    "$MONO_LIB/libmono-component-diagnostics_tracing-stub-static.a" \
    "${BCL_LIBS[@]}" \
    -L "$SDK/usr/lib/swift" -L "$SWIFT_TOOLCHAIN_LIB" -Wl,-rpath,/usr/lib/swift \
    -framework Foundation -framework UIKit -framework SwiftUI -framework WebKit \
    -framework UniformTypeIdentifiers -framework QuartzCore -framework OpenGLES \
    -framework Metal -framework CoreGraphics -framework CoreAudio -framework AudioToolbox \
    -framework AVFoundation -framework GameController -framework CoreBluetooth -framework CoreHaptics -framework CoreMotion \
    -framework Security -framework CryptoKit -framework SystemConfiguration -framework CoreText -framework ImageIO \
    -lc++ -lz -liconv

if [ "$SKIA_IS_STATIC" -eq 0 ]; then
    cp -R "$SKIA_FW" "$APP_DIR/Frameworks/"
    codesign --force --sign - "$APP_DIR/Frameworks/libSkiaSharp.framework/libSkiaSharp" || true
fi

cp "$ROOT/native/Info.plist" "$APP_DIR/Info.plist"
printf 'APPL????' > "$APP_DIR/PkgInfo"
codesign --force --sign - "$APP_DIR/StardewValley" || true

echo "=== otool -L StardewValley ==="
otool -L "$APP_DIR/StardewValley"
echo "=== key exports check ==="
nm -gU "$APP_DIR/StardewValley" | grep -E ' _(main|SDL_main|mono_interp_redirect_method|sv_register_aot_modules|sv_overlay_attach_to_window|sv_gl_set_etc2_cache_dir|sv_gl_clear_etc2_cache)$' || true
echo "=== linked AOT modules ==="
nm -gU "$APP_DIR/StardewValley" | grep -E ' _mono_aot_module_.*_info$' || true
nm "$APP_DIR/StardewValley" | grep -E ' [Tt] _main$'
echo "::endgroup::"

# ---- 6. Pack Shell IPA and dotnet-base ZIP -----------------------------------
echo "::group::Package shell IPA & dotnet-base ZIP"
(cd "$WORK" && zip -q -r "$OUT/StardewValley-iOS-Shell-unsigned.ipa" Payload)
(cd "$OUT" && zip -q -r "$OUT/SVMono-dotnet-base.zip" dotnet default_mods)
ls -lh "$OUT/StardewValley-iOS-Shell-unsigned.ipa" "$OUT/SVMono-dotnet-base.zip"
echo "::endgroup::"
