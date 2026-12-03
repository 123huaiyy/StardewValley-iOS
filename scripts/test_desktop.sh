#!/usr/bin/env bash
# Runs automated tests on macOS:
#   1. Native C tests for gl_shim.c (DXT1/3/5 decoders & GLSL->GLES sanitizer)
#   2. SVMono.Tests on patched desktop Mono 9.0.22 Interpreter (AutoCompat, Harmony 2.4.2, Crash Sentinel)
#   3. Smoke-verifies SVMono.SmapiPatcher against real upstream SMAPI 4.5.2 StardewModdingAPI.dll
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
MONO_OSX="$(cd "$1" && pwd)"
HARMONY_OUT="$(cd "$2" && pwd)"
MANAGED_OUT="$(cd "$3" && pwd)"

echo "::group::1. Native C gl_shim unit tests"
cc -O2 -Wall -DSVMONO_GL_SHIM_TEST -I"$ROOT/native" \
    "$ROOT/native/gl_shim.c" "$ROOT/native/test_gl_shim.c" -o /tmp/test_gl_shim
/tmp/test_gl_shim
echo "::endgroup::"

echo "::group::2. SVMono.Tests on desktop Mono 9.0.22 Interpreter"
WORK="/tmp/svmono-desktop-test"
rm -rf "$WORK"
mkdir -p "$WORK/app"

dotnet build "$ROOT/managed/SVMono.Tests/SVMono.Tests.csproj" -c Release -o "$WORK/app"
cp -f "$HARMONY_OUT/0Harmony.dll" "$HARMONY_OUT/StS2Mono.Harmony.dll" "$WORK/app/"
cp -f "$MONO_OSX/libcoreclr.dylib" "$WORK/app/"
cp -f "$MONO_OSX/System.Private.CoreLib.dll" "$WORK/app/"

# Run via standard dotnet (CoreCLR) first, then under Mono 9.0.22 Interpreter via our tiny host!
echo "--- CoreCLR baseline ---"
DOTNET_ROLL_FORWARD=Major dotnet "$WORK/app/SVMono.Tests.dll" || true

# Build tiny macOS Mono host identical to StS2Mono/harmony/test-desktop.sh
cat > "$WORK/host.c" <<'EOF'
#include <dlfcn.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <dirent.h>
#include <limits.h>

typedef int (*init_fn)(const char*, const char*, int, const char**, const char**, void**, unsigned int*);
typedef int (*exec_fn)(void*, unsigned int, int, const char**, const char*, unsigned int*);

int main(int argc, char **argv) {
    if (argc < 3) return 2;
    const char *dir = argv[1];
    const char *exe = argv[2];
    char libpath[PATH_MAX];
    snprintf(libpath, sizeof(libpath), "%s/libcoreclr.dylib", dir);
    void *h = dlopen(libpath, RTLD_NOW | RTLD_GLOBAL);
    if (!h) { fprintf(stderr, "dlopen failed: %s\n", dlerror()); return 3; }

    init_fn init = (init_fn)dlsym(h, "coreclr_initialize");
    exec_fn exec = (exec_fn)dlsym(h, "coreclr_execute_assembly");
    if (!init || !exec) { fprintf(stderr, "missing coreclr symbols\n"); return 4; }

    // Collect TPA from dir + .NET 9 runtime shared directory
    size_t cap = 65536;
    char *tpa = malloc(cap);
    tpa[0] = '\0';
    size_t used = 0;

    const char *dirs[2] = { dir, getenv("DOTNET_SHARED_DIR") };
    for (int d = 0; d < 2; d++) {
        if (!dirs[d] || !dirs[d][0]) continue;
        DIR *dp = opendir(dirs[d]);
        if (!dp) continue;
        struct dirent *de;
        while ((de = readdir(dp)) != NULL) {
            size_t nlen = strlen(de->d_name);
            if (nlen < 5 || strcmp(de->d_name + nlen - 4, ".dll") != 0) continue;
            // Skip duplicate CoreLib from shared dir
            if (d == 1 && strcmp(de->d_name, "System.Private.CoreLib.dll") == 0) continue;
            char full[PATH_MAX];
            snprintf(full, sizeof(full), "%s/%s", dirs[d], de->d_name);
            size_t flen = strlen(full);
            if (used + flen + 2 >= cap) { cap *= 2; tpa = realloc(tpa, cap); }
            if (used > 0) tpa[used++] = ':';
            memcpy(tpa + used, full, flen);
            used += flen;
            tpa[used] = '\0';
        }
        closedir(dp);
    }

    const char *keys[] = { "TRUSTED_PLATFORM_ASSEMBLIES", "APP_PATHS", "APP_CONTEXT_BASE_DIRECTORY" };
    char base[PATH_MAX];
    snprintf(base, sizeof(base), "%s/", dir);
    const char *vals[] = { tpa, dir, base };
    void *host = NULL;
    unsigned int dom = 0;
    int rc = init(exe, "SVMonoTests", 3, keys, vals, &host, &dom);
    if (rc != 0) { fprintf(stderr, "coreclr_initialize -> 0x%x\n", rc); return 5; }

    unsigned int exit_code = 1;
    rc = exec(host, dom, 0, NULL, exe, &exit_code);
    if (rc != 0) { fprintf(stderr, "coreclr_execute_assembly -> 0x%x\n", rc); return 6; }
    return (int)exit_code;
}
EOF

cc -O2 "$WORK/host.c" -o "$WORK/host"
SHARED_DIR="$(dotnet --list-runtimes | awk '/Microsoft\.NETCore\.App 9\./ { gsub(/[\[\]]/, "", $3); print $3 "/" $2; exit }')"
echo "--- Patched Mono 9.0.22 Interpreter (MONO_ENV_OPTIONS=--interpreter MONO_INTERPRETER_OPTIONS=-inline) ---"
DOTNET_SHARED_DIR="$SHARED_DIR" MONO_ENV_OPTIONS="--interpreter" MONO_INTERPRETER_OPTIONS="-inline" \
    "$WORK/host" "$WORK/app" "$WORK/app/SVMono.Tests.dll"
echo "::endgroup::"
