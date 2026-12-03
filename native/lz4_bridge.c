// LWJGL LZ4 JNI-signature bridge for Stardew Valley 1.6.15 on iOS arm64.
// PC Stardew Valley.dll P/Invokes these exact 3 entry points from liblwjgl_lz4.

#include "lz4.h"
#include <stdint.h>

int Java_org_lwjgl_util_lz4_LZ4_LZ4_1compressBound(void *env, void *clazz, int inputSize) {
    (void)env;
    (void)clazz;
    return LZ4_compressBound(inputSize);
}

int Java_org_lwjgl_util_lz4_LZ4_nLZ4_1compress_1default(
    void *env, void *clazz, const char *src, char *dst, int srcSize, int dstCapacity) {
    (void)env;
    (void)clazz;
    if (!src || !dst || srcSize < 0 || dstCapacity < 0)
        return 0;
    return LZ4_compress_default(src, dst, srcSize, dstCapacity);
}

int Java_org_lwjgl_util_lz4_LZ4_nLZ4_1decompress_1safe(
    void *env, void *clazz, const char *src, char *dst, int compressedSize, int dstCapacity) {
    (void)env;
    (void)clazz;
    if (!src || !dst || compressedSize < 0 || dstCapacity < 0)
        return -1;
    return LZ4_decompress_safe(src, dst, compressedSize, dstCapacity);
}
