// DesktopGL -> iOS OpenGL ES 3.0 compatibility shim for MonoGame 3.8 (Stardew Valley 1.6.15).
// Translates desktop-only GL entry points (default FBO 0 remapping, glGetTexImage via FBO
// readback, S3TC/DXT1/3/5 software decoding, desktop GLSL -> GLSL ES sanitization, BGRA/format
// normalization, and GL_CLAMP -> GL_CLAMP_TO_EDGE) so PC Stardew Valley.dll + PC SMAPI mods
// run natively on Apple's OpenGL ES 3.0 driver without modifying game shaders or textures.

#include "gl_shim.h"

#include <ctype.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#ifndef SVMONO_GL_SHIM_TEST
#include <dirent.h>
#include <dlfcn.h>
#include <stdatomic.h>
#include <sys/stat.h>
#include <unistd.h>
#include <OpenGLES/ES3/gl.h>
#include <OpenGLES/ES3/glext.h>
#if defined(__APPLE__)
#include <dispatch/dispatch.h>
#endif
#endif

// ---- S3TC / DXT1 / DXT3 / DXT5 software decoders ----------------------------

static inline void rgb565_to_rgba(uint16_t c, uint8_t out[4]) {
    uint8_t r = (uint8_t)((c >> 11) & 0x1F);
    uint8_t g = (uint8_t)((c >> 5) & 0x3F);
    uint8_t b = (uint8_t)(c & 0x1F);
    out[0] = (uint8_t)((r << 3) | (r >> 2));
    out[1] = (uint8_t)((g << 2) | (g >> 4));
    out[2] = (uint8_t)((b << 3) | (b >> 2));
    out[3] = 255;
}

static void decode_dxt_color_block(const uint8_t *block, uint8_t palette[4][4], int allow_transparent) {
    uint16_t c0 = (uint16_t)(block[0] | ((uint16_t)block[1] << 8));
    uint16_t c1 = (uint16_t)(block[2] | ((uint16_t)block[3] << 8));
    rgb565_to_rgba(c0, palette[0]);
    rgb565_to_rgba(c1, palette[1]);
    if (!allow_transparent || c0 > c1) {
        for (int i = 0; i < 3; i++) {
            palette[2][i] = (uint8_t)((2 * palette[0][i] + palette[1][i] + 1) / 3);
            palette[3][i] = (uint8_t)((palette[0][i] + 2 * palette[1][i] + 1) / 3);
        }
        palette[2][3] = 255;
        palette[3][3] = 255;
    } else {
        for (int i = 0; i < 3; i++) {
            palette[2][i] = (uint8_t)((palette[0][i] + palette[1][i]) / 2);
            palette[3][i] = 0;
        }
        palette[2][3] = 255;
        palette[3][3] = 0;
    }
}

void sv_dxt1_decode_rgba(const uint8_t *src, int width, int height, uint8_t *dst_rgba) {
    int bw = (width + 3) / 4;
    int bh = (height + 3) / 4;
    const uint8_t *p = src;
    for (int by = 0; by < bh; by++) {
        for (int bx = 0; bx < bw; bx++) {
            uint8_t pal[4][4];
            decode_dxt_color_block(p, pal, 1);
            uint32_t bits = (uint32_t)p[4] | ((uint32_t)p[5] << 8) | ((uint32_t)p[6] << 16) | ((uint32_t)p[7] << 24);
            p += 8;
            for (int py = 0; py < 4; py++) {
                int y = by * 4 + py;
                for (int px = 0; px < 4; px++) {
                    int x = bx * 4 + px;
                    uint32_t idx = (bits >> (2 * (py * 4 + px))) & 0x3;
                    if (x < width && y < height) {
                        uint8_t *out = dst_rgba + ((size_t)y * (size_t)width + (size_t)x) * 4;
                        out[0] = pal[idx][0];
                        out[1] = pal[idx][1];
                        out[2] = pal[idx][2];
                        out[3] = pal[idx][3];
                    }
                }
            }
        }
    }
}

void sv_dxt3_decode_rgba(const uint8_t *src, int width, int height, uint8_t *dst_rgba) {
    int bw = (width + 3) / 4;
    int bh = (height + 3) / 4;
    const uint8_t *p = src;
    for (int by = 0; by < bh; by++) {
        for (int bx = 0; bx < bw; bx++) {
            const uint8_t *ablock = p;
            const uint8_t *cblock = p + 8;
            p += 16;
            uint8_t pal[4][4];
            decode_dxt_color_block(cblock, pal, 0);
            uint32_t bits = (uint32_t)cblock[4] | ((uint32_t)cblock[5] << 8) | ((uint32_t)cblock[6] << 16) | ((uint32_t)cblock[7] << 24);
            for (int py = 0; py < 4; py++) {
                int y = by * 4 + py;
                uint16_t arow = (uint16_t)(ablock[py * 2] | ((uint16_t)ablock[py * 2 + 1] << 8));
                for (int px = 0; px < 4; px++) {
                    int x = bx * 4 + px;
                    uint32_t idx = (bits >> (2 * (py * 4 + px))) & 0x3;
                    uint8_t a4 = (uint8_t)((arow >> (4 * px)) & 0xF);
                    uint8_t a8 = (uint8_t)((a4 << 4) | a4);
                    if (x < width && y < height) {
                        uint8_t *out = dst_rgba + ((size_t)y * (size_t)width + (size_t)x) * 4;
                        out[0] = pal[idx][0];
                        out[1] = pal[idx][1];
                        out[2] = pal[idx][2];
                        out[3] = a8;
                    }
                }
            }
        }
    }
}

void sv_dxt5_decode_rgba(const uint8_t *src, int width, int height, uint8_t *dst_rgba) {
    int bw = (width + 3) / 4;
    int bh = (height + 3) / 4;
    const uint8_t *p = src;
    for (int by = 0; by < bh; by++) {
        for (int bx = 0; bx < bw; bx++) {
            uint8_t a0 = p[0];
            uint8_t a1 = p[1];
            uint8_t alphas[8];
            alphas[0] = a0;
            alphas[1] = a1;
            if (a0 > a1) {
                for (int i = 1; i <= 6; i++)
                    alphas[1 + i] = (uint8_t)(((7 - i) * a0 + i * a1 + 3) / 7);
            } else {
                for (int i = 1; i <= 4; i++)
                    alphas[1 + i] = (uint8_t)(((5 - i) * a0 + i * a1 + 2) / 5);
                alphas[6] = 0;
                alphas[7] = 255;
            }
            uint64_t abits = 0;
            for (int i = 0; i < 6; i++)
                abits |= ((uint64_t)p[2 + i]) << (8 * i);

            const uint8_t *cblock = p + 8;
            p += 16;
            uint8_t pal[4][4];
            decode_dxt_color_block(cblock, pal, 0);
            uint32_t bits = (uint32_t)cblock[4] | ((uint32_t)cblock[5] << 8) | ((uint32_t)cblock[6] << 16) | ((uint32_t)cblock[7] << 24);
            for (int py = 0; py < 4; py++) {
                int y = by * 4 + py;
                for (int px = 0; px < 4; px++) {
                    int x = bx * 4 + px;
                    int pix = py * 4 + px;
                    uint32_t cidx = (bits >> (2 * pix)) & 0x3;
                    uint32_t aidx = (uint32_t)((abits >> (3 * pix)) & 0x7);
                    if (x < width && y < height) {
                        uint8_t *out = dst_rgba + ((size_t)y * (size_t)width + (size_t)x) * 4;
                        out[0] = pal[cidx][0];
                        out[1] = pal[cidx][1];
                        out[2] = pal[cidx][2];
                        out[3] = alphas[aidx];
                    }
                }
            }
        }
    }
}

// ---- 32-bit RGBA8/BGRA8 -> 16-bit GL_UNSIGNED_SHORT_4_4_4_4 (2x2 Bayer) ----

static inline uint8_t sv_quantize4_dither(uint8_t c, int bayer) {
    int q = ((int)c + bayer) / 17;
    if (q > 15) q = 15;
    return (uint8_t)q;
}

void sv_rgba8_to_rgba4444_dither(const uint8_t *src, int width, int height,
                                 int xoff, int yoff, int is_bgra, uint16_t *dst) {
    // Bayer 2x2 thresholds in [2, 6, 10, 14] around step/2 (= 8.5 for 255/15 = 17):
    // preserves exact 0 (pure black / full transparent), exact 255 (pure white / opaque),
    // and exact multiples of 17 with zero noise while smoothly dithering smooth gradients.
    static const int kBayer2x2[2][2] = {
        {  2, 10 },
        { 14,  6 },
    };
    if (!src || !dst || width <= 0 || height <= 0)
        return;

    for (int y = 0; y < height; y++) {
        int by = (y + yoff) & 1;
        const uint8_t *row_src = src + ((size_t)y * (size_t)width) * 4;
        uint16_t *row_dst = dst + ((size_t)y * (size_t)width);
        for (int x = 0; x < width; x++) {
            int b = kBayer2x2[by][(x + xoff) & 1];
            const uint8_t *p = row_src + (size_t)x * 4;
            uint8_t r8 = is_bgra ? p[2] : p[0];
            uint8_t g8 = p[1];
            uint8_t b8 = is_bgra ? p[0] : p[2];
            uint8_t a8 = p[3];
            uint16_t r4 = sv_quantize4_dither(r8, b);
            uint16_t g4 = sv_quantize4_dither(g8, b);
            uint16_t b4 = sv_quantize4_dither(b8, b);
            uint16_t a4 = sv_quantize4_dither(a8, b);
            row_dst[x] = (uint16_t)((r4 << 12) | (g4 << 8) | (b4 << 4) | a4);
        }
    }
}

// ---- OpenGL ES 3.0 Core Hardware ETC2 / EAC Compressor ----------------------
// Compresses 32-bit RGBA8/BGRA8 textures into:
//   * GL_COMPRESSED_RGB8_ETC2      (4 bpp = 87.5% VRAM savings) when fully opaque
//   * GL_COMPRESSED_RGBA8_ETC2_EAC (8 bpp = 75.0% VRAM savings) when transparent

static inline int sv_clamp255(int v) {
    if (v < 0) return 0;
    if (v > 255) return 255;
    return v;
}

static inline void sv_write_be64(uint8_t out[8], uint64_t v) {
    out[0] = (uint8_t)(v >> 56);
    out[1] = (uint8_t)(v >> 48);
    out[2] = (uint8_t)(v >> 40);
    out[3] = (uint8_t)(v >> 32);
    out[4] = (uint8_t)(v >> 24);
    out[5] = (uint8_t)(v >> 16);
    out[6] = (uint8_t)(v >>  8);
    out[7] = (uint8_t)(v);
}

int sv_rgba8_has_alpha(const uint8_t *src, int width, int height, int row_stride_px) {
    if (!src || width <= 0 || height <= 0)
        return 0;
    int stride = (row_stride_px > 0) ? row_stride_px : width;
    for (int y = 0; y < height; y++) {
        const uint8_t *row = src + ((size_t)y * (size_t)stride) * 4u;
        int x = 0;
        for (; x + 1 < width; x += 2) {
            uint64_t two_px;
            memcpy(&two_px, row + (size_t)x * 4u, 8);
            if ((two_px & 0xFF000000FF000000ULL) != 0xFF000000FF000000ULL)
                return 1;
        }
        if (x < width && row[(size_t)x * 4u + 3u] != 255)
            return 1;
    }
    return 0;
}

int sv_rgba8_is_font_atlas(const uint8_t *src, int width, int height, int row_stride_px, int is_bgra) {
    if (!src || width < 128 || height < 128 || width > 2048 || height > 2048)
        return 0;
    int stride = (row_stride_px > 0) ? row_stride_px : width;
    int step = (width >= 1024 || height >= 1024) ? 4 : 2;
    int r_off = is_bgra ? 2 : 0;
    int b_off = is_bgra ? 0 : 2;
    uint32_t total = 0;
    uint32_t transparent_cnt = 0;
    uint32_t visible_cnt = 0;
    uint32_t mono_cnt = 0;

    for (int y = 0; y < height; y += step) {
        const uint8_t *row = src + ((size_t)y * (size_t)stride) * 4u;
        for (int x = 0; x < width; x += step) {
            const uint8_t *p = row + (size_t)x * 4u;
            uint8_t a = p[3];
            total++;
            if (a == 0) {
                transparent_cnt++;
                continue;
            }
            if (a >= 16) {
                uint8_t r = p[r_off], g = p[1], b = p[b_off];
                int mn = r < g ? r : g; if (b < mn) mn = b;
                int mx = r > g ? r : g; if (b > mx) mx = b;
                visible_cnt++;
                if (mx - mn <= 10)
                    mono_cnt++;
            }
        }
    }
    if (total == 0 || transparent_cnt * 10u < total)
        return 0;
    if (visible_cnt < 16u)
        return 0;
    return (mono_cnt * 100u >= visible_cnt * 97u) ? 1 : 0;
}

uint8_t sv_gl_choose_downsample_scale_for_mode(int quality_mode, int width, int height, int avail_mb, int max_tex_size) {
    if (width <= 0 || height <= 0)
        return 1;
    // Hardware safety guard: never exceed OpenGL ES GL_MAX_TEXTURE_SIZE (prevents GL_INVALID_VALUE black textures).
    if (max_tex_size > 0 && (width > max_tex_size || height > max_tex_size)) {
        if ((width / 2) <= max_tex_size && (height / 2) <= max_tex_size)
            return 2;
        return 4;
    }
    // Never downsample pixel-art tilesheets (<= 512 wide), vanilla fonts, or LooseSprites/Cursors (704x2256).
    if (width < 960 || height < 960)
        return 1;

    uint64_t rgba8_bytes = (uint64_t)width * (uint64_t)height * 4ULL;

    if (quality_mode == 1) {
        // Mode 1: Ultra Lossless / Full 1x HD — only 2x-downscale giant >= 32 MB sheets under true OOM emergency.
        if (avail_mb > 0 && avail_mb < 1000 && rgba8_bytes >= (32ULL * 1024ULL * 1024ULL))
            return 2;
        return 1;
    }

    if (quality_mode == 2) {
        // Mode 2: Memory Saver (for 500+ mod packs or 4-6 GB RAM devices).
        if (width >= 1200 && height >= 1200 && rgba8_bytes >= (12ULL * 1024ULL * 1024ULL))
            return 4;
        if (rgba8_bytes >= (5632ULL * 1024ULL) && avail_mb > 0 && avail_mb < 2400)
            return 4;
        if (rgba8_bytes >= (3584ULL * 1024ULL))
            return 2;
        return 1;
    }

    // Mode 0 (Default): HD 1x — preserve full native resolution on all HD portraits & character sprite sheets
    // whenever free RAM is comfortable (>= 2.0 GB free), gracefully stepping down ONLY under real memory pressure!
    if (avail_mb > 0 && avail_mb < 1200) {
        if (width >= 1200 && height >= 1200 && rgba8_bytes >= (48ULL * 1024ULL * 1024ULL))
            return 4;
        if (rgba8_bytes >= (8ULL * 1024ULL * 1024ULL))
            return 2;
        return 1;
    }
    if (avail_mb > 0 && avail_mb < 2000) {
        if (rgba8_bytes >= (24ULL * 1024ULL * 1024ULL))
            return 2;
        return 1;
    }
    return 1;
}

int sv_gl_should_compress_etc2_for_mode(int quality_mode, int startup_complete, int is_font,
                                        int width, int height, int avail_mb, int live_raw_mb, int max_tex_size) {
    if (width <= 0 || height <= 0)
        return 0;
    // Oversized textures must go through the ETC2/downscale pipeline so they fit hardware GL_MAX_TEXTURE_SIZE.
    if (max_tex_size > 0 && (width > max_tex_size || height > max_tex_size))
        return 1;

    uint64_t rgba8_bytes = (uint64_t)width * (uint64_t)height * 4ULL;

    // Keep all detected font/text glyph atlases (Chinese_0..3 1024x1024, SpriteFont1.zh-CN, SmallFont, mod fonts)
    // in 100% lossless RGBA8 across ALL quality modes so Chinese & UI text is always razor-sharp!
    if (is_font && rgba8_bytes <= (16ULL * 1024ULL * 1024ULL) && live_raw_mb < 420 && (avail_mb == 0 || avail_mb >= 800))
        return 0;

    if (quality_mode == 1) {
        // Mode 1: Ultra Lossless — keep <= 8 MB textures (all characters, UI, and medium HD portraits)
        // in lossless RGBA8 while RAM is comfortable; compress > 8 MB sheets at 1x full HD ETC2.
        if ((avail_mb == 0 || avail_mb >= 1800) && live_raw_mb < 1200)
            return (rgba8_bytes > (8ULL * 1024ULL * 1024ULL)) ? 1 : 0;
        if ((avail_mb == 0 || avail_mb >= 1200) && live_raw_mb < 700)
            return (rgba8_bytes >= (512ULL * 1024ULL)) ? 1 : 0;
        return (rgba8_bytes >= (128ULL * 1024ULL)) ? 1 : 0;
    }

    if (quality_mode == 2) {
        // Mode 2: Memory Saver — aggressive ETC2 compression for 500+ mod packs / low-RAM devices.
        if (rgba8_bytes >= (1024ULL * 1024ULL))
            return 1;
        if (startup_complete)
            return (rgba8_bytes >= (16ULL * 1024ULL)) ? 1 : 0;
        if (rgba8_bytes >= (512ULL * 1024ULL) && avail_mb > 0 && avail_mb < 4200)
            return 1;
        return 0;
    }

    // Mode 0 (Default): HD 1x — keep core pre-title UI/menu/character sheets (<= 8 MB, including
    // LooseSprites/Cursors 704x2256 = 6.05 MB, TitleButtons, Clouds, Farmer) and post-title pixel
    // sprites/portraits (< 1 MB when RAM is comfortable) in 100% lossless RGBA8, while encoding large
    // mod portrait/expansion sheets in premultiplied-alpha-safe 1x full-resolution ETC2.
    if (!startup_complete) {
        if ((avail_mb == 0 || avail_mb >= 2000) && live_raw_mb < 260)
            return (rgba8_bytes > (8ULL * 1024ULL * 1024ULL)) ? 1 : 0;
        if (rgba8_bytes >= (1024ULL * 1024ULL))
            return 1;
        if (rgba8_bytes >= (512ULL * 1024ULL) && avail_mb > 0 && avail_mb < 2200)
            return 1;
        return 0;
    }
    if ((avail_mb == 0 || avail_mb >= 2400) && live_raw_mb < 360)
        return (rgba8_bytes >= (1024ULL * 1024ULL)) ? 1 : 0;
    if ((avail_mb == 0 || avail_mb >= 2200) && live_raw_mb < 600)
        return (rgba8_bytes >= (512ULL * 1024ULL)) ? 1 : 0;
    if ((avail_mb == 0 || avail_mb >= 1400) && live_raw_mb < 420)
        return (rgba8_bytes >= (128ULL * 1024ULL)) ? 1 : 0;
    return (rgba8_bytes >= (16ULL * 1024ULL)) ? 1 : 0;
}

static const int kEtcModTable[8][4] = {
    // Indexed by (msb << 1) | lsb per OpenGL ES 3.0 Spec Tables C.4 & C.5:
    // 00 -> +small, 01 -> +large, 10 -> -small, 11 -> -large
    {   2,   8,  -2,   -8 },
    {   5,  17,  -5,  -17 },
    {   9,  29,  -9,  -29 },
    {  13,  42, -13,  -42 },
    {  18,  60, -18,  -60 },
    {  24,  80, -24,  -80 },
    {  33, 106, -33, -106 },
    {  47, 183, -47, -183 },
};

static uint32_t encode_etc_subblock(const uint8_t rgb[16][3], const uint8_t idx[8],
                                    int br, int bg, int bb,
                                    uint32_t *out_msb, uint32_t *out_lsb) {
    int delta3[8];
    for (int k = 0; k < 8; k++) {
        int i = idx[k];
        delta3[k] = ((int)rgb[i][0] - br) + ((int)rgb[i][1] - bg) + ((int)rgb[i][2] - bb);
    }

    int best_cw = 0;
    int best_err = 0x7FFFFFFF;
    uint8_t best_codes[8] = {0};

    for (int cw = 0; cw < 8; cw++) {
        int mid3 = (3 * (kEtcModTable[cw][0] + kEtcModTable[cw][1])) >> 1;
        int err = 0;
        uint8_t codes[8];
        for (int k = 0; k < 8; k++) {
            int i = idx[k];
            int d = delta3[k];
            uint8_t code;
            if (d > 0)
                code = (d > mid3) ? 1u : 0u;
            else if (d < 0)
                code = (-d > mid3) ? 3u : 2u;
            else
                code = (rgb[i][0] == 0 && rgb[i][1] == 0 && rgb[i][2] == 0) ? 2u : 0u;
            codes[k] = code;
            int m = kEtcModTable[cw][code];
            int er = sv_clamp255(br + m) - (int)rgb[i][0];
            int eg = sv_clamp255(bg + m) - (int)rgb[i][1];
            int eb = sv_clamp255(bb + m) - (int)rgb[i][2];
            err += er * er + eg * eg + eb * eb;
            if (err >= best_err)
                break;
        }
        if (err < best_err) {
            best_err = err;
            best_cw = cw;
            memcpy(best_codes, codes, 8);
            if (err == 0)
                break;
        }
    }

    uint32_t msb = *out_msb;
    uint32_t lsb = *out_lsb;
    for (int k = 0; k < 8; k++) {
        uint8_t code = best_codes[k];
        uint32_t bit = 1u << idx[k];
        if (code & 2u) msb |= bit;
        if (code & 1u) lsb |= bit;
    }
    *out_msb = msb;
    *out_lsb = lsb;
    return (uint32_t)best_cw;
}

static void encode_etc2_rgb_block(const uint8_t rgb[16][3], uint8_t out[8]) {
    // IMPORTANT: MonoGame/Stardew Valley uses PREMULTIPLIED ALPHA (GL_ONE, GL_ONE_MINUS_SRC_ALPHA).
    // Every pixel (including transparent (0,0,0,0) pixels!) MUST be faithfully encoded so alpha==0
    // texels always decode near (0,0,0) and never leak additive bright boxes onto the framebuffer.
    int r0 = rgb[0][0], g0 = rgb[0][1], b0 = rgb[0][2];
    int all_same = 1;
    for (int i = 1; i < 16; i++) {
        if (rgb[i][0] != r0 || rgb[i][1] != g0 || rgb[i][2] != b0) {
            all_same = 0;
            break;
        }
    }
    if (all_same) {
        if (r0 == 0 && g0 == 0 && b0 == 0) {
            // Exact pure black: base=(0,0,0), cw=0, mod=00(+2) -> wait: use mod=10(-2) clamped to 0!
            sv_write_be64(out, (1ULL << 33) | (0xFFFFULL << 16));
            return;
        }
        int r5 = (r0 * 31 + 127) / 255;
        int g5 = (g0 * 31 + 127) / 255;
        int b5 = (b0 * 31 + 127) / 255;
        int br = (r5 << 3) | (r5 >> 2);
        int bg = (g5 << 3) | (g5 >> 2);
        int bb = (b5 << 3) | (b5 >> 2);
        int best_code = 0;
        int best_err = 0x7FFFFFFF;
        for (int c = 0; c < 4; c++) {
            int m = kEtcModTable[0][c];
            int er = sv_clamp255(br + m) - r0;
            int eg = sv_clamp255(bg + m) - g0;
            int eb = sv_clamp255(bb + m) - b0;
            int err = er * er + eg * eg + eb * eb;
            if (err < best_err) {
                best_err = err;
                best_code = c;
            }
        }
        uint64_t hi = ((uint64_t)r5 << 59) | ((uint64_t)g5 << 51) | ((uint64_t)b5 << 43) | (1ULL << 33);
        uint32_t msb = (best_code & 2) ? 0xFFFFu : 0u;
        uint32_t lsb = (best_code & 1) ? 0xFFFFu : 0u;
        sv_write_be64(out, hi | ((uint64_t)msb << 16) | (uint64_t)lsb);
        return;
    }

    static const uint8_t kVertSub[2][8] = {
        { 0, 1, 2, 3, 4, 5, 6, 7 },
        { 8, 9, 10, 11, 12, 13, 14, 15 },
    };
    static const uint8_t kHorizSub[2][8] = {
        { 0, 1, 4, 5, 8, 9, 12, 13 },
        { 2, 3, 6, 7, 10, 11, 14, 15 },
    };

    // Choose vertical (flip=0) vs horizontal (flip=1) 2-subblock split across all 16 pixels.
    int v_avg[2][3] = {{0}}, h_avg[2][3] = {{0}};
    for (int s = 0; s < 2; s++) {
        int vr = 0, vg = 0, vb = 0, hr = 0, hg = 0, hb = 0;
        for (int k = 0; k < 8; k++) {
            int vi = kVertSub[s][k];
            vr += rgb[vi][0]; vg += rgb[vi][1]; vb += rgb[vi][2];
            int hi = kHorizSub[s][k];
            hr += rgb[hi][0]; hg += rgb[hi][1]; hb += rgb[hi][2];
        }
        v_avg[s][0] = (vr + 4) >> 3;
        v_avg[s][1] = (vg + 4) >> 3;
        v_avg[s][2] = (vb + 4) >> 3;
        h_avg[s][0] = (hr + 4) >> 3;
        h_avg[s][1] = (hg + 4) >> 3;
        h_avg[s][2] = (hb + 4) >> 3;
    }

    int v_spread = 0, h_spread = 0;
    for (int s = 0; s < 2; s++) {
        for (int k = 0; k < 8; k++) {
            int vi = kVertSub[s][k];
            v_spread += abs((int)rgb[vi][0] - v_avg[s][0]) + abs((int)rgb[vi][1] - v_avg[s][1]) + abs((int)rgb[vi][2] - v_avg[s][2]);
            int hi = kHorizSub[s][k];
            h_spread += abs((int)rgb[hi][0] - h_avg[s][0]) + abs((int)rgb[hi][1] - h_avg[s][1]) + abs((int)rgb[hi][2] - h_avg[s][2]);
        }
    }

    int flip = (h_spread < v_spread) ? 1 : 0;
    const uint8_t (*subs)[8] = flip ? kHorizSub : kVertSub;
    int (*avg)[3] = flip ? h_avg : v_avg;

    int r1_5 = (avg[0][0] * 31 + 127) / 255;
    int g1_5 = (avg[0][1] * 31 + 127) / 255;
    int b1_5 = (avg[0][2] * 31 + 127) / 255;
    int r2_5 = (avg[1][0] * 31 + 127) / 255;
    int g2_5 = (avg[1][1] * 31 + 127) / 255;
    int b2_5 = (avg[1][2] * 31 + 127) / 255;
    int dr = r2_5 - r1_5;
    int dg = g2_5 - g1_5;
    int db = b2_5 - b1_5;

    uint64_t header;
    int br1, bg1, bb1, br2, bg2, bb2;
    // Differential mode (5:5:5 base colors) whenever deltas fit [-4..+3] (guarantees no ETC2 T/H/Planar overflow).
    if (dr >= -4 && dr <= 3 && dg >= -4 && dg <= 3 && db >= -4 && db <= 3) {
        br1 = (r1_5 << 3) | (r1_5 >> 2);
        bg1 = (g1_5 << 3) | (g1_5 >> 2);
        bb1 = (b1_5 << 3) | (b1_5 >> 2);
        br2 = (r2_5 << 3) | (r2_5 >> 2);
        bg2 = (g2_5 << 3) | (g2_5 >> 2);
        bb2 = (b2_5 << 3) | (b2_5 >> 2);
        header = ((uint64_t)r1_5 << 59) | ((uint64_t)(dr & 7) << 56) |
                 ((uint64_t)g1_5 << 51) | ((uint64_t)(dg & 7) << 48) |
                 ((uint64_t)b1_5 << 43) | ((uint64_t)(db & 7) << 40) |
                 (1ULL << 33) | ((uint64_t)flip << 32);
    } else {
        // Individual mode (two independent 4:4:4 base colors) for sharp high-contrast edges.
        int r1_4 = (avg[0][0] * 15 + 127) / 255;
        int g1_4 = (avg[0][1] * 15 + 127) / 255;
        int b1_4 = (avg[0][2] * 15 + 127) / 255;
        int r2_4 = (avg[1][0] * 15 + 127) / 255;
        int g2_4 = (avg[1][1] * 15 + 127) / 255;
        int b2_4 = (avg[1][2] * 15 + 127) / 255;
        br1 = (r1_4 << 4) | r1_4;
        bg1 = (g1_4 << 4) | g1_4;
        bb1 = (b1_4 << 4) | b1_4;
        br2 = (r2_4 << 4) | r2_4;
        bg2 = (g2_4 << 4) | g2_4;
        bb2 = (b2_4 << 4) | b2_4;
        header = ((uint64_t)r1_4 << 60) | ((uint64_t)r2_4 << 56) |
                 ((uint64_t)g1_4 << 52) | ((uint64_t)g2_4 << 48) |
                 ((uint64_t)b1_4 << 44) | ((uint64_t)b2_4 << 40) |
                 ((uint64_t)flip << 32);
    }

    uint32_t msb = 0, lsb = 0;
    uint32_t cw1 = encode_etc_subblock(rgb, subs[0], br1, bg1, bb1, &msb, &lsb);
    uint32_t cw2 = encode_etc_subblock(rgb, subs[1], br2, bg2, bb2, &msb, &lsb);

    uint64_t word = header | ((uint64_t)cw1 << 37) | ((uint64_t)cw2 << 34) |
                    ((uint64_t)msb << 16) | (uint64_t)lsb;
    sv_write_be64(out, word);
}

static void encode_eac_alpha_block(const uint8_t a[16], uint8_t out[8]) {
    int amin = a[0], amax = a[0];
    for (int i = 1; i < 16; i++) {
        if (a[i] < amin) amin = a[i];
        if (a[i] > amax) amax = a[i];
    }
    // Constant alpha (100% opaque or 100% transparent block): exact representation.
    if (amin == amax) {
        sv_write_be64(out, (uint64_t)amin << 56);
        return;
    }

    // Selected EAC modifier tables from OpenGL ES 3.0 Spec Table C.12:
    //   Table  0: full-range span=29 (hits exact 0 & 255 with mult=9)
    //   Table 13: sharp cutout with zero step (span=19)
    //   Table 15: uniform smooth gradient (span=17)
    static const int kCandTblIdx[3] = { 0, 13, 15 };
    static const int kCandMods[3][8] = {
        { -3, -6, -9, -15, 2, 5, 8, 14 },
        { -1, -2, -3, -10, 0, 1, 2,  9 },
        { -3, -5, -7,  -9, 2, 4, 6,  8 },
    };
    static const int kCandMin[3] = { -15, -10, -9 };
    static const int kCandMax[3] = {  14,   9,  8 };

    int best_err = 0x7FFFFFFF;
    uint64_t best_word = 0;

    for (int c = 0; c < 3; c++) {
        int span = kCandMax[c] - kCandMin[c];
        // Ceiling division guarantees the multiplier covers the full [amin..amax] range,
        // so transparent (0) and opaque (255) sprite cutouts clamp to exact 0 and 255 with zero halos!
        int mult = ((amax - amin) + span - 1) / span;
        if (mult < 1) mult = 1;
        if (mult > 15) mult = 15;
        int base = (amin + amax - (kCandMin[c] + kCandMax[c]) * mult) / 2;
        base = sv_clamp255(base);

        int vals[8];
        for (int j = 0; j < 8; j++)
            vals[j] = sv_clamp255(base + kCandMods[c][j] * mult);

        int err = 0;
        uint64_t indices = 0;
        for (int i = 0; i < 16; i++) {
            int ai = (int)a[i];
            int best_j = 0;
            int best_d = abs(vals[0] - ai);
            for (int j = 1; j < 8; j++) {
                int d = abs(vals[j] - ai);
                if (d < best_d) {
                    best_d = d;
                    best_j = j;
                }
            }
            err += best_d * best_d;
            if ((ai == 0 && vals[best_j] != 0) || (ai == 255 && vals[best_j] != 255))
                err += 4096;
            indices |= ((uint64_t)best_j << (45 - 3 * i));
            if (err >= best_err)
                break;
        }

        if (err < best_err) {
            best_err = err;
            best_word = ((uint64_t)base << 56) | ((uint64_t)mult << 52) |
                        ((uint64_t)kCandTblIdx[c] << 48) | indices;
            if (err == 0)
                break;
        }
    }

    sv_write_be64(out, best_word);
}

static void encode_etc2_row_slice(const uint8_t *src, int width, int height, int stride,
                                  int is_bgra, int with_alpha, int bw, int by_start, int by_end,
                                  uint8_t *dst) {
    size_t blk_bytes = with_alpha ? 16u : 8u;
    for (int by = by_start; by < by_end; by++) {
        uint8_t *out = dst + ((size_t)by * (size_t)bw) * blk_bytes;
        for (int bx = 0; bx < bw; bx++) {
            uint8_t rgb[16][3];
            uint8_t alpha[16];
            for (int px = 0; px < 4; px++) {
                int sx = bx * 4 + px;
                if (sx >= width) sx = width - 1;
                for (int py = 0; py < 4; py++) {
                    int sy = by * 4 + py;
                    if (sy >= height) sy = height - 1;
                    const uint8_t *p = src + ((size_t)sy * (size_t)stride + (size_t)sx) * 4;
                    int idx = px * 4 + py; // Column-major order required by ETC2/EAC spec
                    rgb[idx][0] = is_bgra ? p[2] : p[0];
                    rgb[idx][1] = p[1];
                    rgb[idx][2] = is_bgra ? p[0] : p[2];
                    alpha[idx] = p[3];
                }
            }
            if (with_alpha) {
                encode_eac_alpha_block(alpha, out);
                out += 8;
            }
            encode_etc2_rgb_block(rgb, out);
            out += 8;
        }
    }
}

#if defined(__APPLE__) && !defined(SVMONO_GL_SHIM_TEST)
typedef struct {
    const uint8_t *src;
    uint8_t *dst;
    int width;
    int height;
    int stride;
    int is_bgra;
    int with_alpha;
    int bw;
    int bh;
    int rows_per_slice;
} SvEtc2ParallelCtx;

static void sv_etc2_parallel_worker(void *raw_ctx, size_t slice_idx) {
    const SvEtc2ParallelCtx *c = (const SvEtc2ParallelCtx *)raw_ctx;
    int by_start = (int)slice_idx * c->rows_per_slice;
    int by_end = by_start + c->rows_per_slice;
    if (by_end > c->bh) by_end = c->bh;
    if (by_start < by_end) {
        encode_etc2_row_slice(c->src, c->width, c->height, c->stride,
                              c->is_bgra, c->with_alpha, c->bw, by_start, by_end, c->dst);
    }
}
#endif

size_t sv_rgba8_to_etc2(const uint8_t *src, int width, int height, int row_stride_px,
                        int is_bgra, int with_alpha, uint8_t *dst) {
    if (!src || !dst || width <= 0 || height <= 0)
        return 0;
    int stride = (row_stride_px > 0) ? row_stride_px : width;
    int bw = (width + 3) / 4;
    int bh = (height + 3) / 4;
    size_t total_bytes = (size_t)bw * (size_t)bh * (with_alpha ? 16u : 8u);

#if defined(__APPLE__) && !defined(SVMONO_GL_SHIM_TEST)
    if ((size_t)bw * (size_t)bh >= 256u && bh >= 16) {
        int rows_per_slice = (bh >= 128) ? 8 : 4;
        size_t slices = (size_t)((bh + rows_per_slice - 1) / rows_per_slice);
        SvEtc2ParallelCtx ctx = {
            .src = src,
            .dst = dst,
            .width = width,
            .height = height,
            .stride = stride,
            .is_bgra = is_bgra,
            .with_alpha = with_alpha,
            .bw = bw,
            .bh = bh,
            .rows_per_slice = rows_per_slice,
        };
        dispatch_apply_f(slices, dispatch_get_global_queue(QOS_CLASS_USER_INTERACTIVE, 0),
                         &ctx, sv_etc2_parallel_worker);
        return total_bytes;
    }
#endif

    encode_etc2_row_slice(src, width, height, stride, is_bgra, with_alpha, bw, 0, bh, dst);
    return total_bytes;
}

static void downsample_2x_row_slice(const uint8_t *src, int stride, int out_w,
                                    int r_off, int b_off, int oy_start, int oy_end,
                                    uint8_t *dst_rgba) {
    for (int oy = oy_start; oy < oy_end; oy++) {
        const uint8_t *row0 = src + ((size_t)(oy * 2)     * (size_t)stride) * 4;
        const uint8_t *row1 = src + ((size_t)(oy * 2 + 1) * (size_t)stride) * 4;
        uint8_t *dst = dst_rgba + ((size_t)oy * (size_t)out_w) * 4;
        for (int ox = 0; ox < out_w; ox++) {
            const uint8_t *p00 = row0 + (size_t)(ox * 2)     * 4;
            const uint8_t *p10 = row0 + (size_t)(ox * 2 + 1) * 4;
            const uint8_t *p01 = row1 + (size_t)(ox * 2)     * 4;
            const uint8_t *p11 = row1 + (size_t)(ox * 2 + 1) * 4;
            dst[0] = (uint8_t)(((unsigned)p00[r_off] + p10[r_off] + p01[r_off] + p11[r_off] + 2u) >> 2);
            dst[1] = (uint8_t)(((unsigned)p00[1]     + p10[1]     + p01[1]     + p11[1]     + 2u) >> 2);
            dst[2] = (uint8_t)(((unsigned)p00[b_off] + p10[b_off] + p01[b_off] + p11[b_off] + 2u) >> 2);
            dst[3] = (uint8_t)(((unsigned)p00[3]     + p10[3]     + p01[3]     + p11[3]     + 2u) >> 2);
            dst += 4;
        }
    }
}

#if defined(__APPLE__) && !defined(SVMONO_GL_SHIM_TEST)
typedef struct {
    const uint8_t *src;
    uint8_t *dst_rgba;
    int stride;
    int out_w;
    int out_h;
    int r_off;
    int b_off;
    int rows_per_slice;
} SvDownsampleParallelCtx;

static void sv_downsample_parallel_worker(void *raw_ctx, size_t slice_idx) {
    const SvDownsampleParallelCtx *c = (const SvDownsampleParallelCtx *)raw_ctx;
    int y0 = (int)slice_idx * c->rows_per_slice;
    int y1 = y0 + c->rows_per_slice;
    if (y1 > c->out_h) y1 = c->out_h;
    if (y0 < y1) {
        downsample_2x_row_slice(c->src, c->stride, c->out_w, c->r_off, c->b_off, y0, y1, c->dst_rgba);
    }
}
#endif

void sv_rgba8_downsample_2x(const uint8_t *src, int width, int height, int row_stride_px,
                            int is_bgra, uint8_t *dst_rgba) {
    if (!src || !dst_rgba || width < 2 || height < 2)
        return;
    int stride = (row_stride_px > 0) ? row_stride_px : width;
    int out_w = width / 2;
    int out_h = height / 2;
    int r_off = is_bgra ? 2 : 0;
    int b_off = is_bgra ? 0 : 2;

#if defined(__APPLE__) && !defined(SVMONO_GL_SHIM_TEST)
    if ((size_t)out_w * (size_t)out_h >= 65536u && out_h >= 128) {
        int rows_per_slice = 64;
        size_t slices = (size_t)((out_h + rows_per_slice - 1) / rows_per_slice);
        SvDownsampleParallelCtx ctx = {
            .src = src,
            .dst_rgba = dst_rgba,
            .stride = stride,
            .out_w = out_w,
            .out_h = out_h,
            .r_off = r_off,
            .b_off = b_off,
            .rows_per_slice = rows_per_slice,
        };
        dispatch_apply_f(slices, dispatch_get_global_queue(QOS_CLASS_USER_INTERACTIVE, 0),
                         &ctx, sv_downsample_parallel_worker);
        return;
    }
#endif

    downsample_2x_row_slice(src, stride, out_w, r_off, b_off, 0, out_h, dst_rgba);
}

static void downsample_4x_row_slice(const uint8_t *src, int stride, int out_w,
                                    int r_off, int b_off, int oy_start, int oy_end,
                                    uint8_t *dst_rgba) {
    for (int oy = oy_start; oy < oy_end; oy++) {
        const uint8_t *row0 = src + ((size_t)(oy * 4)     * (size_t)stride) * 4;
        const uint8_t *row1 = src + ((size_t)(oy * 4 + 1) * (size_t)stride) * 4;
        const uint8_t *row2 = src + ((size_t)(oy * 4 + 2) * (size_t)stride) * 4;
        const uint8_t *row3 = src + ((size_t)(oy * 4 + 3) * (size_t)stride) * 4;
        uint8_t *dst = dst_rgba + ((size_t)oy * (size_t)out_w) * 4;
        for (int ox = 0; ox < out_w; ox++) {
            size_t x0 = (size_t)(ox * 4) * 4;
            unsigned sr = 0, sg = 0, sb = 0, sa = 0;
            const uint8_t *rows[4] = { row0 + x0, row1 + x0, row2 + x0, row3 + x0 };
            for (int r = 0; r < 4; r++) {
                const uint8_t *p = rows[r];
                sr += (unsigned)p[r_off] + p[4 + r_off] + p[8 + r_off] + p[12 + r_off];
                sg += (unsigned)p[1]     + p[5]         + p[9]         + p[13];
                sb += (unsigned)p[b_off] + p[4 + b_off] + p[8 + b_off] + p[12 + b_off];
                sa += (unsigned)p[3]     + p[7]         + p[11]        + p[15];
            }
            dst[0] = (uint8_t)((sr + 8u) >> 4);
            dst[1] = (uint8_t)((sg + 8u) >> 4);
            dst[2] = (uint8_t)((sb + 8u) >> 4);
            dst[3] = (uint8_t)((sa + 8u) >> 4);
            dst += 4;
        }
    }
}

#if defined(__APPLE__) && !defined(SVMONO_GL_SHIM_TEST)
static void sv_downsample4x_parallel_worker(void *raw_ctx, size_t slice_idx) {
    const SvDownsampleParallelCtx *c = (const SvDownsampleParallelCtx *)raw_ctx;
    int y0 = (int)slice_idx * c->rows_per_slice;
    int y1 = y0 + c->rows_per_slice;
    if (y1 > c->out_h) y1 = c->out_h;
    if (y0 < y1) {
        downsample_4x_row_slice(c->src, c->stride, c->out_w, c->r_off, c->b_off, y0, y1, c->dst_rgba);
    }
}
#endif

void sv_rgba8_downsample_4x(const uint8_t *src, int width, int height, int row_stride_px,
                            int is_bgra, uint8_t *dst_rgba) {
    if (!src || !dst_rgba || width < 4 || height < 4)
        return;
    int stride = (row_stride_px > 0) ? row_stride_px : width;
    int out_w = width / 4;
    int out_h = height / 4;
    int r_off = is_bgra ? 2 : 0;
    int b_off = is_bgra ? 0 : 2;

#if defined(__APPLE__) && !defined(SVMONO_GL_SHIM_TEST)
    if ((size_t)out_w * (size_t)out_h >= 65536u && out_h >= 128) {
        int rows_per_slice = 64;
        size_t slices = (size_t)((out_h + rows_per_slice - 1) / rows_per_slice);
        SvDownsampleParallelCtx ctx = {
            .src = src,
            .dst_rgba = dst_rgba,
            .stride = stride,
            .out_w = out_w,
            .out_h = out_h,
            .r_off = r_off,
            .b_off = b_off,
            .rows_per_slice = rows_per_slice,
        };
        dispatch_apply_f(slices, dispatch_get_global_queue(QOS_CLASS_USER_INTERACTIVE, 0),
                         &ctx, sv_downsample4x_parallel_worker);
        return;
    }
#endif

    downsample_4x_row_slice(src, stride, out_w, r_off, b_off, 0, out_h, dst_rgba);
}

// ---- Fast 128-bit Pixel Hash & On-Disk ETC2 Pre-Cache Codec -----------------

static inline uint64_t sv_rotl64(uint64_t x, int k) {
    return (x << k) | (x >> (64 - k));
}

static inline uint64_t sv_fmix64(uint64_t k) {
    k ^= k >> 33;
    k *= 0xFF51AFD7ED558CCDULL;
    k ^= k >> 33;
    k *= 0xC4CEB9FE1A85EC53ULL;
    k ^= k >> 33;
    return k;
}

static void hash_bytes_chunk(const uint8_t *p, size_t len, uint64_t *h1, uint64_t *h2) {
    uint64_t a = *h1;
    uint64_t b = *h2;
    const uint64_t c1 = 0x87C37B91114253D5ULL;
    const uint64_t c2 = 0x4CF5AD432745937FULL;

    while (len >= 16) {
        uint64_t k1, k2;
        memcpy(&k1, p, 8);
        memcpy(&k2, p + 8, 8);
        k1 *= c1; k1 = sv_rotl64(k1, 31); k1 *= c2;
        a ^= k1; a = sv_rotl64(a, 27); a += b; a = a * 5 + 0x52DCE729ULL;
        k2 *= c2; k2 = sv_rotl64(k2, 33); k2 *= c1;
        b ^= k2; b = sv_rotl64(b, 31); b += a; b = b * 5 + 0x38495AB5ULL;
        p += 16;
        len -= 16;
    }
    if (len > 0) {
        uint64_t tail[2] = { 0, 0 };
        memcpy(tail, p, len);
        uint64_t k1 = tail[0] * c1; k1 = sv_rotl64(k1, 31); k1 *= c2; a ^= k1;
        uint64_t k2 = tail[1] * c2; k2 = sv_rotl64(k2, 33); k2 *= c1; b ^= k2;
    }
    *h1 = a;
    *h2 = b;
}

void sv_rgba8_hash128(const uint8_t *src, int width, int height, int row_stride_px,
                      int is_bgra, uint8_t scale, uint64_t out_hash[2]) {
    if (!out_hash) return;
    out_hash[0] = 0;
    out_hash[1] = 0;
    if (!src || width <= 0 || height <= 0) return;

    int stride = (row_stride_px > 0) ? row_stride_px : width;
    uint64_t meta = ((uint64_t)(uint32_t)width << 32) | (uint64_t)(uint32_t)height;
    uint64_t flags = ((uint64_t)(is_bgra ? 1u : 0u) << 8) | (uint64_t)scale;
    uint64_t h1 = sv_fmix64(meta ^ 0x5356455443325631ULL);
    uint64_t h2 = sv_fmix64(flags ^ (meta * 0x9E3779B97F4A7C15ULL));

    size_t row_bytes = (size_t)width * 4u;
    if (stride == width) {
        hash_bytes_chunk(src, row_bytes * (size_t)height, &h1, &h2);
    } else {
        for (int y = 0; y < height; y++) {
            const uint8_t *row = src + ((size_t)y * (size_t)stride) * 4u;
            hash_bytes_chunk(row, row_bytes, &h1, &h2);
        }
    }

    size_t total_len = row_bytes * (size_t)height;
    h1 ^= (uint64_t)total_len;
    h2 ^= (uint64_t)total_len;
    h1 += h2;
    h2 += h1;
    h1 = sv_fmix64(h1);
    h2 = sv_fmix64(h2);
    h1 += h2;
    h2 += h1;
    out_hash[0] = h1;
    out_hash[1] = h2;
}

static inline void sv_write_le32(uint8_t *p, uint32_t v) {
    p[0] = (uint8_t)(v & 0xFFu);
    p[1] = (uint8_t)((v >> 8) & 0xFFu);
    p[2] = (uint8_t)((v >> 16) & 0xFFu);
    p[3] = (uint8_t)((v >> 24) & 0xFFu);
}

static inline uint32_t sv_read_le32(const uint8_t *p) {
    return (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}

#define SV_ETC2_CACHE_MAGIC   0x32455653u /* "SVE2" */
#define SV_ETC2_CACHE_VERSION 3u /* v3: premultiplied-alpha safe crisp ETC2 + 1x HD default */

int sv_etc2_cache_encode_header(uint8_t out_hdr[32], int orig_w, int orig_h,
                                int enc_w, int enc_h, int with_alpha, uint8_t scale, uint32_t data_size) {
    if (!out_hdr || orig_w <= 0 || orig_h <= 0 || enc_w <= 0 || enc_h <= 0 || data_size == 0)
        return 0;
    memset(out_hdr, 0, 32);
    sv_write_le32(out_hdr + 0, SV_ETC2_CACHE_MAGIC);
    sv_write_le32(out_hdr + 4, SV_ETC2_CACHE_VERSION);
    sv_write_le32(out_hdr + 8, (uint32_t)orig_w);
    sv_write_le32(out_hdr + 12, (uint32_t)orig_h);
    sv_write_le32(out_hdr + 16, (uint32_t)enc_w);
    sv_write_le32(out_hdr + 20, (uint32_t)enc_h);
    out_hdr[24] = with_alpha ? 1u : 0u;
    out_hdr[25] = scale ? scale : 1u;
    out_hdr[26] = 0;
    out_hdr[27] = 0;
    sv_write_le32(out_hdr + 28, data_size);
    return 1;
}

int sv_etc2_cache_decode_header(const uint8_t hdr[32], int expected_orig_w, int expected_orig_h,
                                uint8_t expected_scale, int *out_enc_w, int *out_enc_h,
                                int *out_with_alpha, uint32_t *out_data_size) {
    if (!hdr) return 0;
    if (sv_read_le32(hdr + 0) != SV_ETC2_CACHE_MAGIC) return 0;
    if (sv_read_le32(hdr + 4) != SV_ETC2_CACHE_VERSION) return 0;
    int ow = (int)sv_read_le32(hdr + 8);
    int oh = (int)sv_read_le32(hdr + 12);
    int ew = (int)sv_read_le32(hdr + 16);
    int eh = (int)sv_read_le32(hdr + 20);
    uint8_t wa = hdr[24];
    uint8_t sc = hdr[25];
    uint32_t sz = sv_read_le32(hdr + 28);
    if (ow != expected_orig_w || oh != expected_orig_h) return 0;
    if (sc != expected_scale || (wa != 0 && wa != 1)) return 0;
    if (ew <= 0 || eh <= 0) return 0;
    uint64_t expected_sz = (uint64_t)((ew + 3) / 4) * (uint64_t)((eh + 3) / 4) * (wa ? 16ULL : 8ULL);
    if (expected_sz == 0 || expected_sz != (uint64_t)sz) return 0;
    if (out_enc_w) *out_enc_w = ew;
    if (out_enc_h) *out_enc_h = eh;
    if (out_with_alpha) *out_with_alpha = (int)wa;
    if (out_data_size) *out_data_size = sz;
    return 1;
}

// ---- Desktop GLSL -> OpenGL ES GLSL sanitizer -------------------------------

// Promote `precision mediump float;` -> `highp float` on Apple Silicon GPUs where mediump is
// true IEEE FP16 (10-bit mantissa, 1/2048 step near 1.0). MonoGame's built-in SpriteEffect.ogl.mgfxo
// ships with hardcoded `precision mediump float;` in its fragment shader, which quantizes UVs on
// >512px textures (e.g. causing a 31px dark-blue bar on TitleMenu's 703/704 sky column and sub-texel
// blur on 704x2256 Cursors, 1024x1024 Chinese font atlases, and 2048px+ HD portraits).
static char *sv_promote_mediump_float(const char *src, int is_fragment_shader) {
    static const char kNeedle[] = "precision mediump float;";
    const char *hit = strstr(src, kNeedle);
    if (!hit)
        return strdup(src);
    const char *rep = is_fragment_shader
        ? "#ifdef GL_FRAGMENT_PRECISION_HIGH\nprecision highp float;\n#else\nprecision mediump float;\n#endif"
        : "precision highp float;";
    size_t needle_len = sizeof(kNeedle) - 1;
    size_t rep_len = strlen(rep);
    size_t count = 0;
    const char *scan = src;
    while ((scan = strstr(scan, kNeedle)) != NULL) {
        count++;
        scan += needle_len;
    }
    size_t src_len = strlen(src);
    size_t out_len = (rep_len >= needle_len)
        ? (src_len + count * (rep_len - needle_len) + 1)
        : (src_len - count * (needle_len - rep_len) + 1);
    char *out = (char *)malloc(out_len);
    if (!out)
        return strdup(src);
    char *dst = out;
    const char *cur = src;
    while ((hit = strstr(cur, kNeedle)) != NULL) {
        size_t chunk = (size_t)(hit - cur);
        memcpy(dst, cur, chunk);
        dst += chunk;
        memcpy(dst, rep, rep_len);
        dst += rep_len;
        cur = hit + needle_len;
    }
    strcpy(dst, cur);
    return out;
}

char *sv_sanitize_glsl_for_gles(const char *src, int is_fragment_shader) {
    if (!src)
        return strdup("");

    // Skip leading UTF-8 BOM or whitespace when inspecting #version.
    const char *p = src;
    if ((unsigned char)p[0] == 0xEF && (unsigned char)p[1] == 0xBB && (unsigned char)p[2] == 0xBF)
        p += 3;
    while (*p == ' ' || *p == '\t' || *p == '\r' || *p == '\n')
        p++;

    int version_num = 0;
    int is_already_es = 0;
    const char *body = src;

    if (strncmp(p, "#version", 8) == 0) {
        const char *line_end = strchr(p, '\n');
        const char *v = p + 8;
        while (*v == ' ' || *v == '\t')
            v++;
        version_num = atoi(v);
        if (line_end) {
            size_t line_len = (size_t)(line_end - p);
            char line[128];
            if (line_len >= sizeof(line))
                line_len = sizeof(line) - 1;
            memcpy(line, p, line_len);
            line[line_len] = '\0';
            if (strstr(line, " es") != NULL)
                is_already_es = 1;
            body = line_end + 1;
        }
    }

    int has_precision = (strstr(body, "precision ") != NULL);

    // Already valid GLSL ES (100 or 300 es): ensure highp float precision.
    if (is_already_es || (version_num == 100 && has_precision)) {
        if (is_fragment_shader && !has_precision) {
            const char *hdr = (version_num >= 300)
                ? "#version 300 es\nprecision highp float;\nprecision highp int;\n"
                : "#version 100\n#ifdef GL_FRAGMENT_PRECISION_HIGH\nprecision highp float;\nprecision highp int;\n#else\nprecision mediump float;\nprecision mediump int;\n#endif\n";
            size_t out_len = strlen(hdr) + strlen(body) + 1;
            char *out = (char *)malloc(out_len);
            if (!out) return NULL;
            snprintf(out, out_len, "%s%s", hdr, body);
            return out;
        }
        return sv_promote_mediump_float(src, is_fragment_shader);
    }

    // No #version directive (MonoGame built-in & ShadowRemove shaders): keep GLSL ES 1.00 with highp float.
    if (version_num == 0) {
        if (has_precision || !is_fragment_shader)
            return sv_promote_mediump_float(src, is_fragment_shader);
        const char *hdr = "#ifdef GL_ES\n#ifdef GL_FRAGMENT_PRECISION_HIGH\nprecision highp float;\nprecision highp int;\n#else\nprecision mediump float;\nprecision mediump int;\n#endif\n#endif\n";
        size_t out_len = strlen(hdr) + strlen(src) + 1;
        char *out = (char *)malloc(out_len);
        if (!out) return NULL;
        snprintf(out, out_len, "%s%s", hdr, src);
        return out;
    }

    // Desktop GLSL 110 / 120 -> GLSL ES 1.00 (no #version needed, inject/promote highp precision).
    if (version_num <= 120) {
        if (has_precision)
            return sv_promote_mediump_float(body, is_fragment_shader);
        const char *hdr = "#ifdef GL_ES\n#ifdef GL_FRAGMENT_PRECISION_HIGH\nprecision highp float;\nprecision highp int;\n#else\nprecision mediump float;\nprecision mediump int;\n#endif\n#endif\n";
        size_t out_len = strlen(hdr) + strlen(body) + 1;
        char *out = (char *)malloc(out_len);
        if (!out) return NULL;
        snprintf(out, out_len, "%s%s", hdr, body);
        return out;
    }

    // Desktop GLSL 130+ (130 / 140 / 150 / 330 / 4xx) -> GLSL ES 3.00 es.
    const char *hdr_es3 = is_fragment_shader
        ? "#version 300 es\nprecision highp float;\nprecision highp int;\n"
          "#define texture2D texture\n#define textureCube texture\n"
        : "#version 300 es\nprecision highp float;\nprecision highp int;\n"
          "#define texture2D texture\n";
    size_t out_len = strlen(hdr_es3) + strlen(body) + 1;
    char *out = (char *)malloc(out_len);
    if (!out) return NULL;
    snprintf(out, out_len, "%s%s", hdr_es3, body);
    return out;
}

#ifndef SVMONO_GL_SHIM_TEST

// ---- iOS OpenGL ES 3.0 runtime state & shims --------------------------------

#define GL_DESKTOP_CLAMP                  0x2900
#define GL_DESKTOP_BGRA                   0x80E1
#define GL_DESKTOP_ALPHA8                 0x803C
#define GL_DESKTOP_LUMINANCE8             0x8040
#define GL_DESKTOP_DEPTH_STENCIL          0x84F9
#define GL_DESKTOP_DEPTH_COMPONENT        0x1902
#define GL_DESKTOP_TEXTURE_LOD_BIAS       0x8501
#define GL_DESKTOP_COMPRESSED_RGB_S3TC_DXT1   0x83F0
#define GL_DESKTOP_COMPRESSED_RGBA_S3TC_DXT1  0x83F1
#define GL_DESKTOP_COMPRESSED_RGBA_S3TC_DXT3  0x83F2
#define GL_DESKTOP_COMPRESSED_RGBA_S3TC_DXT5  0x83F3
#define GL_DESKTOP_BACK                   0x0405
#define GL_DESKTOP_FRONT                  0x0404
#define GL_DESKTOP_FRONT_AND_BACK         0x0408

#ifndef GL_COMPRESSED_RGB8_ETC2
#define GL_COMPRESSED_RGB8_ETC2           0x9274
#endif
#ifndef GL_COMPRESSED_RGBA8_ETC2_EAC
#define GL_COMPRESSED_RGBA8_ETC2_EAC      0x9278
#endif

#define SV_TEX_MODE_RGBA8     0
#define SV_TEX_MODE_RGBA4     1
#define SV_TEX_MODE_ETC2_RGB  2
#define SV_TEX_MODE_ETC2_RGBA 3

static GLuint g_default_fbo = 0;
static GLuint g_resolve_fbo = 0;
static GLuint g_bound_draw_fbo = 0;
static GLuint g_bound_read_fbo = 0;
static int g_fbo_shadow_valid = 0;
static GLuint g_readback_fbo = 0;
static GLuint g_blit_prog = 0;
static GLuint g_blit_vao = 0;
static GLuint g_blit_sampler = 0;
static GLint g_blit_loc_tex = -1;
static GLint g_blit_loc_level = -1;
static GLuint g_bound_tex_2d[32] = {0};
static uint8_t g_bound_tex_2d_valid[32] = {0};
static int g_active_tex_unit = 0;
static int g_active_tex_unit_valid = 0;
static GLuint g_bound_array_buf = 0;
static int g_bound_array_buf_valid = 0;
static GLuint g_bound_elem_buf = 0;
static int g_bound_elem_buf_valid = 0;
static GLuint g_attrib_divisor[16] = {0};
static uint32_t g_attrib_divisor_valid = 0;
static GLint g_scissor_rect[4] = {0, 0, 0, 0};
static int g_scissor_valid = 0;
static int g_drawable_w = 1280;
static int g_drawable_h = 720;
static void *g_gles_handle = NULL;
static char *g_cached_extensions = NULL;

// External memory, lifecycle & logging hooks exported by native/bridge.m and native/sdl_shim.m
extern int sv_bridge_get_available_memory_mb(void);
extern void sv_bridge_log_line(const char *msg);
extern int sv_sdl_is_resigning_active(void);
extern void sv_sdl_wait_until_active(void);

typedef struct {
    GLuint id;
    int width;
    int height;
    GLenum format;
    uint8_t tex_mode;
    uint8_t tex_scale; // 1 = native pixels, 2 = 2x box-downsampled GPU storage (logical WxH preserved)
    uint32_t gpu_bytes;
} SvTexInfo;

#define SV_TEX_SLOTS 65536
static SvTexInfo g_tex_table[SV_TEX_SLOTS];
static uint64_t g_vram_saved_bytes = 0;
static uint64_t g_vram_last_logged_mb = 0;
static uint32_t g_vram_compressed_count = 0;
static uint32_t g_vram_cache_hits = 0;
static _Atomic int g_startup_complete = 0;
static _Atomic int g_tex_quality_mode = 0; // 0=HD 1x (default), 1=Ultra Lossless, 2=Memory Saver
static _Atomic int g_max_tex_size = 0;
static _Atomic uint32_t g_lossless_font_count = 0;
static _Atomic uint64_t g_live_compressed_bytes = 0;
static _Atomic uint64_t g_live_uncompressed_bytes = 0;

// Persistent on-disk ETC2 texture pre-cache (Documents/svetc2_cache, bounded at 1280 MB for crisp 1x HD sheets).
#define SV_ETC2_CACHE_MAX_BYTES (1280ULL * 1024ULL * 1024ULL)
#define SV_ETC2_CACHE_MIN_RGBA_BYTES (512u * 1024u)
static char g_etc2_cache_dir[1024] = {0};
static _Atomic uint64_t g_etc2_cache_bytes = 0;

__attribute__((visibility("default")))
void sv_gl_set_startup_complete(int complete) {
    atomic_store(&g_startup_complete, complete ? 1 : 0);
}

__attribute__((visibility("default")))
void sv_gl_set_texture_quality_mode(int mode) {
    if (mode < 0 || mode > 2) mode = 0;
    atomic_store(&g_tex_quality_mode, mode);
}

__attribute__((visibility("default")))
int sv_gl_get_texture_quality_mode(void) {
    return atomic_load(&g_tex_quality_mode);
}

static int sv_gl_get_max_tex_size(void) {
    int cached = atomic_load(&g_max_tex_size);
    if (cached > 0)
        return cached;
    GLint max_sz = 0;
    glGetIntegerv(GL_MAX_TEXTURE_SIZE, &max_sz);
    if (max_sz < 4096)
        max_sz = 4096;
    atomic_store(&g_max_tex_size, (int)max_sz);
    return (int)max_sz;
}

__attribute__((visibility("default")))
void sv_gl_set_etc2_cache_dir(const char *dir_path) {
    if (!dir_path || !dir_path[0]) {
        g_etc2_cache_dir[0] = '\0';
        atomic_store(&g_etc2_cache_bytes, 0);
        return;
    }
    snprintf(g_etc2_cache_dir, sizeof(g_etc2_cache_dir), "%s", dir_path);
    mkdir(g_etc2_cache_dir, 0755);

    uint64_t total = 0;
    uint32_t count = 0;
    uint32_t pruned = 0;
    DIR *d = opendir(g_etc2_cache_dir);
    if (d) {
        struct dirent *ent;
        char full[1400];
        while ((ent = readdir(d)) != NULL) {
            if (ent->d_name[0] == '.') continue;
            size_t nlen = strlen(ent->d_name);
            snprintf(full, sizeof(full), "%s/%s", g_etc2_cache_dir, ent->d_name);
            if (nlen > 4 && strcmp(ent->d_name + nlen - 4, ".tmp") == 0) {
                unlink(full);
                continue;
            }
            struct stat st;
            if (stat(full, &st) == 0 && S_ISREG(st.st_mode)) {
                // Prune legacy pre-v3 ETC2 cache files (including broken v2 alpha-ignoring blocks) so
                // upgraded builds immediately regenerate premultiplied-alpha-safe 1x HD textures.
                int should_prune = 0;
                if (st.st_size < 32) {
                    should_prune = 1;
                } else {
                    FILE *cf = fopen(full, "rb");
                    if (cf) {
                        uint8_t hdr[32];
                        if (fread(hdr, 1, 32, cf) != 32 ||
                            sv_read_le32(hdr + 0) != SV_ETC2_CACHE_MAGIC ||
                            sv_read_le32(hdr + 4) != SV_ETC2_CACHE_VERSION) {
                            should_prune = 1;
                        }
                        fclose(cf);
                    }
                }
                if (should_prune) {
                    unlink(full);
                    pruned++;
                    continue;
                }
                total += (uint64_t)st.st_size;
                count++;
            }
        }
        closedir(d);
    }
    atomic_store(&g_etc2_cache_bytes, total);
    char msg[260];
    snprintf(msg, sizeof(msg), "gl_shim: ETC2 disk cache ready (v%u, mode=%d, %u files, %llu MB / %llu MB max, pruned %u legacy)",
             SV_ETC2_CACHE_VERSION, atomic_load(&g_tex_quality_mode), count,
             (unsigned long long)(total >> 20), (unsigned long long)(SV_ETC2_CACHE_MAX_BYTES >> 20), pruned);
    sv_bridge_log_line(msg);
}

__attribute__((visibility("default")))
void sv_gl_clear_etc2_cache(void) {
    if (!g_etc2_cache_dir[0]) return;
    DIR *d = opendir(g_etc2_cache_dir);
    if (d) {
        struct dirent *ent;
        char full[1400];
        while ((ent = readdir(d)) != NULL) {
            if (ent->d_name[0] == '.') continue;
            snprintf(full, sizeof(full), "%s/%s", g_etc2_cache_dir, ent->d_name);
            unlink(full);
        }
        closedir(d);
    }
    atomic_store(&g_etc2_cache_bytes, 0);
}

static void etc2_cache_build_path(const uint64_t hash[2], char *out, size_t out_sz) {
    snprintf(out, out_sz, "%s/%016llx_%016llx.etc2",
             g_etc2_cache_dir,
             (unsigned long long)hash[0],
             (unsigned long long)hash[1]);
}

static uint8_t *etc2_cache_try_load(const uint64_t hash[2], int orig_w, int orig_h, uint8_t scale,
                                    int *out_enc_w, int *out_enc_h, int *out_with_alpha, size_t *out_size) {
    char path[1200];
    etc2_cache_build_path(hash, path, sizeof(path));
    FILE *f = fopen(path, "rb");
    if (!f) return NULL;

    uint8_t hdr[32];
    if (fread(hdr, 1, 32, f) != 32) {
        fclose(f);
        return NULL;
    }
    int ew = 0, eh = 0, wa = 0;
    uint32_t data_sz = 0;
    if (!sv_etc2_cache_decode_header(hdr, orig_w, orig_h, scale, &ew, &eh, &wa, &data_sz)) {
        fclose(f);
        unlink(path);
        return NULL;
    }
    uint8_t *buf = (uint8_t *)malloc(data_sz);
    if (!buf) {
        fclose(f);
        return NULL;
    }
    if (fread(buf, 1, data_sz, f) != data_sz) {
        free(buf);
        fclose(f);
        unlink(path);
        return NULL;
    }
    fclose(f);
    *out_enc_w = ew;
    *out_enc_h = eh;
    *out_with_alpha = wa;
    *out_size = (size_t)data_sz;
    return buf;
}

static void etc2_cache_store(const uint64_t hash[2], int orig_w, int orig_h, int enc_w, int enc_h,
                             int with_alpha, uint8_t scale, const uint8_t *etc_buf, size_t etc_size) {
    if (!g_etc2_cache_dir[0] || !etc_buf || etc_size == 0 || etc_size > 0x7FFFFFFFu)
        return;
    uint64_t cur = atomic_load(&g_etc2_cache_bytes);
    if (cur + 32u + etc_size > SV_ETC2_CACHE_MAX_BYTES)
        return;

    uint8_t hdr[32];
    if (!sv_etc2_cache_encode_header(hdr, orig_w, orig_h, enc_w, enc_h, with_alpha, scale, (uint32_t)etc_size))
        return;

    char path[1200], tmp_path[1220];
    etc2_cache_build_path(hash, path, sizeof(path));
    snprintf(tmp_path, sizeof(tmp_path), "%s.tmp", path);

    FILE *f = fopen(tmp_path, "wb");
    if (!f) return;
    int ok = (fwrite(hdr, 1, 32, f) == 32 && fwrite(etc_buf, 1, etc_size, f) == etc_size);
    if (fclose(f) != 0) ok = 0;
    if (ok && rename(tmp_path, path) == 0) {
        atomic_fetch_add(&g_etc2_cache_bytes, 32u + (uint64_t)etc_size);
    } else {
        unlink(tmp_path);
    }
}

__attribute__((visibility("default")))
void sv_gl_get_vram_stats_mb(int *out_compressed_mb, int *out_uncompressed_mb) {
    if (out_compressed_mb)
        *out_compressed_mb = (int)(atomic_load(&g_live_compressed_bytes) >> 20);
    if (out_uncompressed_mb)
        *out_uncompressed_mb = (int)(atomic_load(&g_live_uncompressed_bytes) >> 20);
}

static void vram_account_sub(uint8_t mode, uint32_t bytes) {
    if (!bytes) return;
    _Atomic uint64_t *ctr = (mode != SV_TEX_MODE_RGBA8) ? &g_live_compressed_bytes : &g_live_uncompressed_bytes;
    uint64_t cur = atomic_load(ctr);
    while (cur > 0) {
        uint64_t next = (cur > bytes) ? (cur - bytes) : 0;
        if (atomic_compare_exchange_weak(ctr, &cur, next))
            break;
    }
}

static void vram_account_add(uint8_t mode, uint32_t bytes) {
    if (!bytes) return;
    _Atomic uint64_t *ctr = (mode != SV_TEX_MODE_RGBA8) ? &g_live_compressed_bytes : &g_live_uncompressed_bytes;
    atomic_fetch_add(ctr, (uint64_t)bytes);
}

static void tex_table_set(GLuint id, int w, int h, GLenum fmt, uint8_t tex_mode, uint8_t tex_scale, uint32_t gpu_bytes) {
    if (!id) return;
    uint32_t slot = id % SV_TEX_SLOTS;
    uint32_t first_tombstone = SV_TEX_SLOTS;
    for (uint32_t i = 0; i < SV_TEX_SLOTS; i++) {
        uint32_t idx = (slot + i) % SV_TEX_SLOTS;
        GLuint cur = g_tex_table[idx].id;
        if (cur == id) {
            vram_account_sub(g_tex_table[idx].tex_mode, g_tex_table[idx].gpu_bytes);
            g_tex_table[idx].width = w;
            g_tex_table[idx].height = h;
            g_tex_table[idx].format = fmt;
            g_tex_table[idx].tex_mode = tex_mode;
            g_tex_table[idx].tex_scale = tex_scale ? tex_scale : 1;
            g_tex_table[idx].gpu_bytes = gpu_bytes;
            vram_account_add(tex_mode, gpu_bytes);
            return;
        }
        if (cur == 0xFFFFFFFFu) {
            if (first_tombstone == SV_TEX_SLOTS)
                first_tombstone = idx;
            continue;
        }
        if (cur == 0) {
            uint32_t dst = (first_tombstone != SV_TEX_SLOTS) ? first_tombstone : idx;
            g_tex_table[dst].id = id;
            g_tex_table[dst].width = w;
            g_tex_table[dst].height = h;
            g_tex_table[dst].format = fmt;
            g_tex_table[dst].tex_mode = tex_mode;
            g_tex_table[dst].tex_scale = tex_scale ? tex_scale : 1;
            g_tex_table[dst].gpu_bytes = gpu_bytes;
            vram_account_add(tex_mode, gpu_bytes);
            return;
        }
    }
    if (first_tombstone != SV_TEX_SLOTS) {
        g_tex_table[first_tombstone].id = id;
        g_tex_table[first_tombstone].width = w;
        g_tex_table[first_tombstone].height = h;
        g_tex_table[first_tombstone].format = fmt;
        g_tex_table[first_tombstone].tex_mode = tex_mode;
        g_tex_table[first_tombstone].tex_scale = tex_scale ? tex_scale : 1;
        g_tex_table[first_tombstone].gpu_bytes = gpu_bytes;
        vram_account_add(tex_mode, gpu_bytes);
    }
}

static int tex_table_get(GLuint id, int *w, int *h, GLenum *fmt, uint8_t *tex_mode, uint8_t *tex_scale) {
    if (!id) return 0;
    uint32_t slot = id % SV_TEX_SLOTS;
    for (uint32_t i = 0; i < SV_TEX_SLOTS; i++) {
        uint32_t idx = (slot + i) % SV_TEX_SLOTS;
        GLuint cur = g_tex_table[idx].id;
        if (cur == 0)
            return 0;
        if (cur == id) {
            if (w) *w = g_tex_table[idx].width;
            if (h) *h = g_tex_table[idx].height;
            if (fmt) *fmt = g_tex_table[idx].format;
            if (tex_mode) *tex_mode = g_tex_table[idx].tex_mode;
            if (tex_scale) *tex_scale = g_tex_table[idx].tex_scale ? g_tex_table[idx].tex_scale : 1;
            return 1;
        }
    }
    return 0;
}

static void tex_table_remove(GLuint id) {
    if (!id) return;
    uint32_t slot = id % SV_TEX_SLOTS;
    for (uint32_t i = 0; i < SV_TEX_SLOTS; i++) {
        uint32_t idx = (slot + i) % SV_TEX_SLOTS;
        if (g_tex_table[idx].id == 0)
            return;
        if (g_tex_table[idx].id == id) {
            vram_account_sub(g_tex_table[idx].tex_mode, g_tex_table[idx].gpu_bytes);
            g_tex_table[idx].id = 0xFFFFFFFFu; // tombstone (reused by tex_table_set)
            g_tex_table[idx].width = 0;
            g_tex_table[idx].height = 0;
            g_tex_table[idx].tex_mode = SV_TEX_MODE_RGBA8;
            g_tex_table[idx].tex_scale = 1;
            g_tex_table[idx].gpu_bytes = 0;
            return;
        }
    }
}

void sv_gl_set_default_fbo(uint32_t fbo, uint32_t resolve_fbo) {
    GLuint prev = g_default_fbo;
    g_default_fbo = (GLuint)fbo;
    g_resolve_fbo = (GLuint)resolve_fbo;
    if (prev == 0 || prev != g_default_fbo) {
        g_bound_draw_fbo = g_default_fbo;
        g_bound_read_fbo = g_default_fbo;
        g_fbo_shadow_valid = 0;
    }
}

void sv_gl_set_drawable_size(int width, int height) {
    if (width > 0 && height > 0) {
        g_drawable_w = width;
        g_drawable_h = height;
    }
}

void sv_gl_invalidate_state_cache(void) {
    g_fbo_shadow_valid = 0;
    g_active_tex_unit_valid = 0;
    memset(g_bound_tex_2d_valid, 0, sizeof(g_bound_tex_2d_valid));
    g_bound_array_buf_valid = 0;
    g_bound_elem_buf_valid = 0;
    g_attrib_divisor_valid = 0;
    g_scissor_valid = 0;
}

static void sv_glActiveTexture(GLenum texture) {
    int unit = (int)(texture - GL_TEXTURE0);
    if (unit >= 0 && unit < 32) {
        if (g_active_tex_unit_valid && g_active_tex_unit == unit)
            return;
        g_active_tex_unit = unit;
        g_active_tex_unit_valid = 1;
    } else {
        g_active_tex_unit_valid = 0;
    }
    glActiveTexture(texture);
}

static void sv_glBindTexture(GLenum target, GLuint texture) {
    if (target == GL_TEXTURE_2D && g_active_tex_unit >= 0 && g_active_tex_unit < 32) {
        if (g_bound_tex_2d_valid[g_active_tex_unit] && g_bound_tex_2d[g_active_tex_unit] == texture)
            return;
        g_bound_tex_2d[g_active_tex_unit] = texture;
        g_bound_tex_2d_valid[g_active_tex_unit] = 1;
    }
    glBindTexture(target, texture);
}

static void sv_glDeleteTextures(GLsizei n, const GLuint *textures) {
    if (textures) {
        for (GLsizei i = 0; i < n; i++) {
            tex_table_remove(textures[i]);
            for (int u = 0; u < 32; u++) {
                if (g_bound_tex_2d[u] == textures[i]) {
                    g_bound_tex_2d[u] = 0;
                    g_bound_tex_2d_valid[u] = 0;
                }
            }
        }
    }
    glDeleteTextures(n, textures);
}

static void sv_glBindFramebuffer(GLenum target, GLuint framebuffer) {
    GLuint actual = (framebuffer == 0) ? g_default_fbo : framebuffer;
    if (target == GL_FRAMEBUFFER) {
        if (g_fbo_shadow_valid && g_bound_draw_fbo == actual && g_bound_read_fbo == actual)
            return;
        g_bound_draw_fbo = actual;
        g_bound_read_fbo = actual;
        g_fbo_shadow_valid = 1;
    } else if (target == GL_DRAW_FRAMEBUFFER) {
        if (g_fbo_shadow_valid && g_bound_draw_fbo == actual)
            return;
        g_bound_draw_fbo = actual;
    } else if (target == GL_READ_FRAMEBUFFER) {
        if (g_fbo_shadow_valid && g_bound_read_fbo == actual)
            return;
        g_bound_read_fbo = actual;
    }
    glBindFramebuffer(target, actual);
}

static void sv_glDeleteFramebuffers(GLsizei n, const GLuint *framebuffers) {
    if (framebuffers) {
        for (GLsizei i = 0; i < n; i++) {
            if (framebuffers[i] != 0 && (framebuffers[i] == g_bound_draw_fbo || framebuffers[i] == g_bound_read_fbo))
                g_fbo_shadow_valid = 0;
        }
    }
    glDeleteFramebuffers(n, framebuffers);
}

static void sv_glBindBuffer(GLenum target, GLuint buffer) {
    if (target == GL_ARRAY_BUFFER) {
        if (g_bound_array_buf_valid && g_bound_array_buf == buffer)
            return;
        g_bound_array_buf = buffer;
        g_bound_array_buf_valid = 1;
    } else if (target == GL_ELEMENT_ARRAY_BUFFER) {
        if (g_bound_elem_buf_valid && g_bound_elem_buf == buffer)
            return;
        g_bound_elem_buf = buffer;
        g_bound_elem_buf_valid = 1;
    }
    glBindBuffer(target, buffer);
}

static void sv_glDeleteBuffers(GLsizei n, const GLuint *buffers) {
    if (buffers) {
        for (GLsizei i = 0; i < n; i++) {
            if (buffers[i] != 0) {
                if (buffers[i] == g_bound_array_buf) g_bound_array_buf_valid = 0;
                if (buffers[i] == g_bound_elem_buf) g_bound_elem_buf_valid = 0;
            }
        }
    }
    glDeleteBuffers(n, buffers);
}

static void sv_glBindVertexArray(GLuint array) {
    // GL_ELEMENT_ARRAY_BUFFER binding and vertex attribute divisors are per-VAO state.
    g_bound_elem_buf_valid = 0;
    g_attrib_divisor_valid = 0;
    glBindVertexArray(array);
}

static void sv_glVertexAttribDivisor(GLuint index, GLuint divisor) {
    if (index < 16u) {
        uint32_t bit = 1u << index;
        if ((g_attrib_divisor_valid & bit) && g_attrib_divisor[index] == divisor)
            return;
        g_attrib_divisor[index] = divisor;
        g_attrib_divisor_valid |= bit;
    }
    glVertexAttribDivisor(index, divisor);
}

static void sv_glScissor(GLint x, GLint y, GLsizei width, GLsizei height) {
    if (g_scissor_valid &&
        g_scissor_rect[0] == x && g_scissor_rect[1] == y &&
        g_scissor_rect[2] == width && g_scissor_rect[3] == height)
        return;
    g_scissor_rect[0] = x;
    g_scissor_rect[1] = y;
    g_scissor_rect[2] = width;
    g_scissor_rect[3] = height;
    g_scissor_valid = 1;
    glScissor(x, y, width, height);
}

static void sv_glGetIntegerv(GLenum pname, GLint *params) {
    glGetIntegerv(pname, params);
    if (!params) return;
    if (pname == GL_FRAMEBUFFER_BINDING || pname == GL_DRAW_FRAMEBUFFER_BINDING || pname == GL_READ_FRAMEBUFFER_BINDING) {
        if ((GLuint)(*params) == g_default_fbo)
            *params = 0;
    }
}

static void sv_glClearDepth(double depth) {
    glClearDepthf((GLfloat)depth);
}

static void sv_glDepthRange(double nearVal, double farVal) {
    glDepthRangef((GLfloat)nearVal, (GLfloat)farVal);
}

static void sv_glPolygonMode(GLenum face, GLenum mode) {
    (void)face;
    (void)mode;
}

static GLenum remap_fbo_buffer(GLenum buf) {
    if (buf == GL_DESKTOP_BACK || buf == GL_DESKTOP_FRONT || buf == GL_DESKTOP_FRONT_AND_BACK)
        return GL_COLOR_ATTACHMENT0;
    return buf;
}

static void sv_glDrawBuffer(GLenum mode) {
    GLenum mapped = remap_fbo_buffer(mode);
    glDrawBuffers(1, &mapped);
}

static void sv_glDrawBuffers(GLsizei n, const GLenum *bufs) {
    if (n <= 0 || !bufs) return;
    GLenum tmp[16];
    GLsizei count = n > 16 ? 16 : n;
    for (GLsizei i = 0; i < count; i++)
        tmp[i] = remap_fbo_buffer(bufs[i]);
    glDrawBuffers(count, tmp);
}

static void sv_glReadBuffer(GLenum mode) {
    glReadBuffer(remap_fbo_buffer(mode));
}

static void sv_glTexParameteri(GLenum target, GLenum pname, GLint param) {
    if (pname == GL_DESKTOP_TEXTURE_LOD_BIAS)
        return;
    if ((pname == GL_TEXTURE_WRAP_S || pname == GL_TEXTURE_WRAP_T || pname == GL_TEXTURE_WRAP_R) && param == GL_DESKTOP_CLAMP)
        param = GL_CLAMP_TO_EDGE;
    glTexParameteri(target, pname, param);
}

static void sv_glTexParameterf(GLenum target, GLenum pname, GLfloat param) {
    if (pname == GL_DESKTOP_TEXTURE_LOD_BIAS)
        return;
    glTexParameterf(target, pname, param);
}

static void sv_glRenderbufferStorage(GLenum target, GLenum internalformat, GLsizei width, GLsizei height) {
    if (internalformat == GL_DESKTOP_DEPTH_STENCIL)
        internalformat = GL_DEPTH24_STENCIL8;
    else if (internalformat == GL_DESKTOP_DEPTH_COMPONENT)
        internalformat = GL_DEPTH_COMPONENT24;
    glRenderbufferStorage(target, internalformat, width, height);
}

static void sv_glRenderbufferStorageMultisample(GLenum target, GLsizei samples, GLenum internalformat, GLsizei width, GLsizei height) {
    if (internalformat == GL_DESKTOP_DEPTH_STENCIL)
        internalformat = GL_DEPTH24_STENCIL8;
    else if (internalformat == GL_DESKTOP_DEPTH_COMPONENT)
        internalformat = GL_DEPTH_COMPONENT24;
    glRenderbufferStorageMultisample(target, samples, internalformat, width, height);
}

static uint8_t *swizzle_bgra_to_rgba(const uint8_t *src, int width, int height) {
    size_t count = (size_t)width * (size_t)height;
    uint8_t *dst = (uint8_t *)malloc(count * 4);
    if (!dst) return NULL;
    for (size_t i = 0; i < count; i++) {
        dst[i * 4 + 0] = src[i * 4 + 2];
        dst[i * 4 + 1] = src[i * 4 + 1];
        dst[i * 4 + 2] = src[i * 4 + 0];
        dst[i * 4 + 3] = src[i * 4 + 3];
    }
    return dst;
}

static int ensure_blit_pipeline(void) {
    if (g_blit_prog)
        return 1;
    static const char *kBlitVS =
        "#version 300 es\n"
        "out vec2 v_uv;\n"
        "void main() {\n"
        "    vec2 p = vec2((gl_VertexID == 1) ? 3.0 : -1.0, (gl_VertexID == 2) ? 3.0 : -1.0);\n"
        "    v_uv = p * 0.5 + 0.5;\n"
        "    gl_Position = vec4(p, 0.0, 1.0);\n"
        "}\n";
    static const char *kBlitFS =
        "#version 300 es\n"
        "precision highp float;\n"
        "uniform sampler2D u_tex;\n"
        "uniform float u_level;\n"
        "in vec2 v_uv;\n"
        "out vec4 o_color;\n"
        "void main() {\n"
        "    o_color = textureLod(u_tex, v_uv, u_level);\n"
        "}\n";

    GLuint vs = glCreateShader(GL_VERTEX_SHADER);
    glShaderSource(vs, 1, &kBlitVS, NULL);
    glCompileShader(vs);
    GLint ok = 0;
    glGetShaderiv(vs, GL_COMPILE_STATUS, &ok);
    if (!ok) { glDeleteShader(vs); return 0; }

    GLuint fs = glCreateShader(GL_FRAGMENT_SHADER);
    glShaderSource(fs, 1, &kBlitFS, NULL);
    glCompileShader(fs);
    ok = 0;
    glGetShaderiv(fs, GL_COMPILE_STATUS, &ok);
    if (!ok) { glDeleteShader(vs); glDeleteShader(fs); return 0; }

    GLuint prog = glCreateProgram();
    glAttachShader(prog, vs);
    glAttachShader(prog, fs);
    glLinkProgram(prog);
    glDeleteShader(vs);
    glDeleteShader(fs);
    ok = 0;
    glGetProgramiv(prog, GL_LINK_STATUS, &ok);
    if (!ok) { glDeleteProgram(prog); return 0; }

    g_blit_prog = prog;
    g_blit_loc_tex = glGetUniformLocation(prog, "u_tex");
    g_blit_loc_level = glGetUniformLocation(prog, "u_level");
    glGenVertexArrays(1, &g_blit_vao);
    glGenSamplers(1, &g_blit_sampler);
    glSamplerParameteri(g_blit_sampler, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    glSamplerParameteri(g_blit_sampler, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    glSamplerParameteri(g_blit_sampler, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
    glSamplerParameteri(g_blit_sampler, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
    return 1;
}

// GPU-accelerated readback of ANY GL_TEXTURE_2D (including non-color-renderable ETC2 compressed textures)
// into tightly-packed RGBA8 bytes, preserving all MonoGame OpenGL state.
static int sv_readback_texture_rgba8(GLuint texId, GLint level, int lw, int lh, uint8_t *out_rgba) {
    if (!texId || !out_rgba || lw <= 0 || lh <= 0)
        return 0;
    if (!ensure_blit_pipeline())
        return 0;
    if (!g_readback_fbo)
        glGenFramebuffers(1, &g_readback_fbo);

    GLint prev_prog = 0, prev_vao = 0, prev_active_tex = GL_TEXTURE0, prev_tex0 = 0;
    GLint prev_sampler0 = 0, prev_rb = 0, prev_pack = 4;
    GLint prev_vp[4] = {0};
    GLboolean prev_colormask[4] = {GL_TRUE, GL_TRUE, GL_TRUE, GL_TRUE};
    GLuint prev_draw = g_bound_draw_fbo;
    GLuint prev_read = g_bound_read_fbo;

    glGetIntegerv(GL_CURRENT_PROGRAM, &prev_prog);
    glGetIntegerv(GL_VERTEX_ARRAY_BINDING, &prev_vao);
    glGetIntegerv(GL_ACTIVE_TEXTURE, &prev_active_tex);
    glGetIntegerv(GL_RENDERBUFFER_BINDING, &prev_rb);
    glGetIntegerv(GL_VIEWPORT, prev_vp);
    glGetIntegerv(GL_PACK_ALIGNMENT, &prev_pack);
    glGetBooleanv(GL_COLOR_WRITEMASK, prev_colormask);
    GLboolean prev_scissor = glIsEnabled(GL_SCISSOR_TEST);
    GLboolean prev_blend = glIsEnabled(GL_BLEND);
    GLboolean prev_depth = glIsEnabled(GL_DEPTH_TEST);
    GLboolean prev_stencil = glIsEnabled(GL_STENCIL_TEST);
    GLboolean prev_cull = glIsEnabled(GL_CULL_FACE);

    glActiveTexture(GL_TEXTURE0);
    glGetIntegerv(GL_TEXTURE_BINDING_2D, &prev_tex0);
    glGetIntegerv(GL_SAMPLER_BINDING, &prev_sampler0);

    GLuint rb = 0;
    glGenRenderbuffers(1, &rb);
    glBindRenderbuffer(GL_RENDERBUFFER, rb);
    glRenderbufferStorage(GL_RENDERBUFFER, GL_RGBA8, lw, lh);

    glBindFramebuffer(GL_FRAMEBUFFER, g_readback_fbo);
    glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, 0, 0);
    glFramebufferRenderbuffer(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_RENDERBUFFER, rb);

    int ok = 0;
    if (glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE) {
        if (prev_scissor) glDisable(GL_SCISSOR_TEST);
        if (prev_blend) glDisable(GL_BLEND);
        if (prev_depth) glDisable(GL_DEPTH_TEST);
        if (prev_stencil) glDisable(GL_STENCIL_TEST);
        if (prev_cull) glDisable(GL_CULL_FACE);
        glColorMask(GL_TRUE, GL_TRUE, GL_TRUE, GL_TRUE);
        glViewport(0, 0, lw, lh);

        glUseProgram(g_blit_prog);
        glBindVertexArray(g_blit_vao);
        glBindTexture(GL_TEXTURE_2D, texId);
        glBindSampler(0, g_blit_sampler);
        glUniform1i(g_blit_loc_tex, 0);
        glUniform1f(g_blit_loc_level, (GLfloat)level);
        glDrawArrays(GL_TRIANGLES, 0, 3);

        glPixelStorei(GL_PACK_ALIGNMENT, 1);
        glReadPixels(0, 0, lw, lh, GL_RGBA, GL_UNSIGNED_BYTE, out_rgba);
        glPixelStorei(GL_PACK_ALIGNMENT, prev_pack);
        ok = 1;
    }

    glFramebufferRenderbuffer(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_RENDERBUFFER, 0);
    glBindRenderbuffer(GL_RENDERBUFFER, (GLuint)prev_rb);
    glDeleteRenderbuffers(1, &rb);

    glBindSampler(0, (GLuint)prev_sampler0);
    glBindTexture(GL_TEXTURE_2D, (GLuint)prev_tex0);
    glActiveTexture((GLenum)prev_active_tex);
    glBindVertexArray((GLuint)prev_vao);
    glUseProgram((GLuint)prev_prog);
    glViewport(prev_vp[0], prev_vp[1], prev_vp[2], prev_vp[3]);
    glColorMask(prev_colormask[0], prev_colormask[1], prev_colormask[2], prev_colormask[3]);
    if (prev_scissor) glEnable(GL_SCISSOR_TEST);
    if (prev_blend) glEnable(GL_BLEND);
    if (prev_depth) glEnable(GL_DEPTH_TEST);
    if (prev_stencil) glEnable(GL_STENCIL_TEST);
    if (prev_cull) glEnable(GL_CULL_FACE);
    glBindFramebuffer(GL_DRAW_FRAMEBUFFER, prev_draw);
    glBindFramebuffer(GL_READ_FRAMEBUFFER, prev_read);
    g_bound_elem_buf_valid = 0;
    g_attrib_divisor_valid = 0;
    g_fbo_shadow_valid = 0;
    g_active_tex_unit_valid = 0;
    g_bound_tex_2d_valid[0] = 0;
    return ok;
}

static uint8_t should_compress_texture_etc2(const void *pixels, GLsizei width, GLsizei height,
                                            int row_stride_px, int is_bgra) {
    int mode = atomic_load(&g_tex_quality_mode);
    int startup_done = atomic_load(&g_startup_complete);
    int avail_mb = sv_bridge_get_available_memory_mb();
    int live_raw_mb = (int)(atomic_load(&g_live_uncompressed_bytes) >> 20);
    int max_tex = sv_gl_get_max_tex_size();

    // Only run the fast font-atlas scan when a texture is in the font size range (128..2048) and
    // would otherwise be compressed. Keeps Chinese_0..3 (1024x1024), SpriteFont1.zh-CN, SmallFont,
    // and mod custom fonts 100% lossless RGBA8!
    int is_font = 0;
    if (pixels && width >= 128 && height >= 128 && width <= 2048 && height <= 2048 &&
        sv_gl_should_compress_etc2_for_mode(mode, startup_done, 0, width, height, avail_mb, live_raw_mb, max_tex)) {
        is_font = sv_rgba8_is_font_atlas((const uint8_t *)pixels, width, height, row_stride_px, is_bgra);
        if (is_font) {
            uint32_t fc = atomic_fetch_add(&g_lossless_font_count, 1) + 1;
            if (fc <= 8) {
                char fmsg[160];
                snprintf(fmsg, sizeof(fmsg), "gl_shim: kept font/text atlas %dx%d lossless RGBA8 (#%u)",
                         (int)width, (int)height, fc);
                sv_bridge_log_line(fmsg);
            }
        }
    }

    return (uint8_t)sv_gl_should_compress_etc2_for_mode(
        mode, startup_done, is_font, width, height, avail_mb, live_raw_mb, max_tex);
}

static uint8_t choose_etc2_downsample_scale(GLsizei width, GLsizei height) {
    int mode = atomic_load(&g_tex_quality_mode);
    int avail_mb = sv_bridge_get_available_memory_mb();
    int max_tex = sv_gl_get_max_tex_size();
    return sv_gl_choose_downsample_scale_for_mode(mode, width, height, avail_mb, max_tex);
}

static void sv_glTexImage2D(GLenum target, GLint level, GLint internalformat,
                            GLsizei width, GLsizei height, GLint border,
                            GLenum format, GLenum type, const void *pixels) {
    if (sv_sdl_is_resigning_active())
        sv_sdl_wait_until_active();

    if (type == 0x8D61u) // GL_HALF_FLOAT_OES -> GLES 3.0 core GL_HALF_FLOAT
        type = GL_HALF_FLOAT;

    uint8_t *swizzled = NULL;
    const void *upload_ptr = pixels;
    int orig_is_bgra = (format == GL_DESKTOP_BGRA);
    uint8_t target_mode = SV_TEX_MODE_RGBA8;
    uint8_t target_scale = 1;
    GLuint bound_tex = (target == GL_TEXTURE_2D && g_active_tex_unit >= 0 && g_active_tex_unit < 32)
        ? g_bound_tex_2d[g_active_tex_unit] : 0;
    if (target == GL_TEXTURE_2D && !bound_tex) {
        GLint b = 0;
        glGetIntegerv(GL_TEXTURE_BINDING_2D, &b);
        bound_tex = (GLuint)b;
    }

    if (internalformat == GL_DESKTOP_ALPHA8)
        internalformat = GL_ALPHA;
    else if (internalformat == GL_DESKTOP_LUMINANCE8)
        internalformat = GL_LUMINANCE;
    else if (internalformat == GL_DESKTOP_DEPTH_STENCIL)
        internalformat = GL_DEPTH24_STENCIL8;

    // Adaptive OpenGL ES 3.0 Hardware ETC2 Compression (+ 2x box-downsample for >= 24 MB HD sheets):
    //   * Opaque textures  -> GL_COMPRESSED_RGB8_ETC2      (4 bpp = 87.5% VRAM reduction!)
    //   * Alpha textures   -> GL_COMPRESSED_RGBA8_ETC2_EAC (8 bpp = 75.0% VRAM reduction!)
    //   * Colossal >=24MB  -> 2x downsample + ETC2         (2 bpp effective = 93.75% reduction!)
    // Logical C# (width, height) stay 100% unchanged; OpenGL samples normalized UVs [0..1] seamlessly
    // and GPU shader blit readback restores full logical dimensions on glGetTexImage.
    if (target == GL_TEXTURE_2D && pixels != NULL && width > 0 && height > 0 &&
        type == GL_UNSIGNED_BYTE && (format == GL_RGBA || orig_is_bgra) &&
        (internalformat == GL_RGBA || internalformat == GL_RGBA8 || internalformat == GL_DESKTOP_BGRA)) {
        GLint row_len = 0;
        glGetIntegerv(GL_UNPACK_ROW_LENGTH, &row_len);
        int want_etc2 = 0;
        if (level == 0) {
            if (should_compress_texture_etc2(pixels, width, height, row_len, orig_is_bgra)) {
                want_etc2 = 1;
                target_scale = choose_etc2_downsample_scale(width, height);
            }
        } else if (bound_tex) {
            uint8_t base_mode = SV_TEX_MODE_RGBA8;
            uint8_t base_scale = 1;
            if (tex_table_get(bound_tex, NULL, NULL, NULL, &base_mode, &base_scale) && base_mode != SV_TEX_MODE_RGBA8) {
                want_etc2 = 1;
                target_mode = base_mode;
                if (base_scale == 4 && width >= 4 && height >= 4)
                    target_scale = 4;
                else if (base_scale >= 2 && width >= 2 && height >= 2)
                    target_scale = 2;
                else
                    target_scale = 1;
            }
        }

        if (want_etc2) {
            size_t rgba8_bytes = (size_t)width * (size_t)height * 4u;
            int use_disk_cache = (level == 0 && g_etc2_cache_dir[0] != '\0' && rgba8_bytes >= SV_ETC2_CACHE_MIN_RGBA_BYTES);
            uint64_t cache_hash[2] = { 0, 0 };
            int enc_w = width;
            int enc_h = height;
            int with_alpha = 1;
            uint8_t *etc_buf = NULL;
            size_t etc_size = 0;
            int cache_hit = 0;

            if (use_disk_cache) {
                sv_rgba8_hash128((const uint8_t *)pixels, width, height, row_len, orig_is_bgra, target_scale, cache_hash);
                etc_buf = etc2_cache_try_load(cache_hash, width, height, target_scale,
                                              &enc_w, &enc_h, &with_alpha, &etc_size);
                if (etc_buf) {
                    cache_hit = 1;
                    target_mode = with_alpha ? SV_TEX_MODE_ETC2_RGBA : SV_TEX_MODE_ETC2_RGB;
                    g_vram_cache_hits++;
                }
            }

            if (!etc_buf) {
                if (level == 0) {
                    with_alpha = sv_rgba8_has_alpha((const uint8_t *)pixels, width, height, row_len);
                    target_mode = with_alpha ? SV_TEX_MODE_ETC2_RGBA : SV_TEX_MODE_ETC2_RGB;
                } else {
                    with_alpha = (target_mode == SV_TEX_MODE_ETC2_RGBA);
                }

                int enc_stride = row_len;
                int enc_bgra = orig_is_bgra;
                const uint8_t *enc_src = (const uint8_t *)pixels;
                uint8_t *down_buf = NULL;

                if (target_scale == 4 && width >= 4 && height >= 4) {
                    enc_w = width / 4;
                    enc_h = height / 4;
                    down_buf = (uint8_t *)malloc((size_t)enc_w * (size_t)enc_h * 4u);
                    if (down_buf) {
                        sv_rgba8_downsample_4x((const uint8_t *)pixels, width, height, row_len, orig_is_bgra, down_buf);
                        enc_src = down_buf;
                        enc_stride = enc_w;
                        enc_bgra = 0;
                    } else {
                        target_scale = 1;
                        enc_w = width;
                        enc_h = height;
                    }
                } else if (target_scale == 2 && width >= 2 && height >= 2) {
                    enc_w = width / 2;
                    enc_h = height / 2;
                    down_buf = (uint8_t *)malloc((size_t)enc_w * (size_t)enc_h * 4u);
                    if (down_buf) {
                        sv_rgba8_downsample_2x((const uint8_t *)pixels, width, height, row_len, orig_is_bgra, down_buf);
                        enc_src = down_buf;
                        enc_stride = enc_w;
                        enc_bgra = 0;
                    } else {
                        target_scale = 1;
                        enc_w = width;
                        enc_h = height;
                    }
                }

                size_t bw = (size_t)((enc_w + 3) / 4);
                size_t bh = (size_t)((enc_h + 3) / 4);
                etc_size = bw * bh * (with_alpha ? 16u : 8u);
                etc_buf = (uint8_t *)malloc(etc_size);
                if (etc_buf) {
                    sv_rgba8_to_etc2(enc_src, enc_w, enc_h, enc_stride, enc_bgra, with_alpha, etc_buf);
                    if (use_disk_cache) {
                        etc2_cache_store(cache_hash, width, height, enc_w, enc_h, with_alpha, target_scale, etc_buf, etc_size);
                    }
                }
                if (down_buf) free(down_buf);
            }

            if (etc_buf) {
                GLenum etc_fmt = with_alpha ? GL_COMPRESSED_RGBA8_ETC2_EAC : GL_COMPRESSED_RGB8_ETC2;
                glCompressedTexImage2D(target, level, etc_fmt, enc_w, enc_h, 0, (GLsizei)etc_size, etc_buf);
                free(etc_buf);
                if (level == 0) {
                    if (bound_tex)
                        tex_table_set(bound_tex, width, height, GL_RGBA, target_mode, target_scale, (uint32_t)etc_size);
                    if (rgba8_bytes > etc_size)
                        g_vram_saved_bytes += (rgba8_bytes - etc_size);
                    g_vram_compressed_count++;
                    uint64_t saved_mb = g_vram_saved_bytes >> 20;
                    if (saved_mb >= g_vram_last_logged_mb + 64 || g_vram_compressed_count == 1) {
                        g_vram_last_logged_mb = saved_mb;
                        int live_etc = 0, live_raw = 0;
                        sv_gl_get_vram_stats_mb(&live_etc, &live_raw);
                        char msg[240];
                        snprintf(msg, sizeof(msg),
                                 "gl_shim: ETC2 %u tex (hits=%u, saved ~%llu MB, live %d MB etc2 + %d MB raw, latest %dx%d %s%s%s)",
                                 g_vram_compressed_count, g_vram_cache_hits, (unsigned long long)saved_mb,
                                 live_etc, live_raw, (int)width, (int)height,
                                 with_alpha ? "RGBA8bpp" : "RGB4bpp",
                                 target_scale == 4 ? " 4x-down" : (target_scale == 2 ? " 2x-down" : ""),
                                 cache_hit ? " [cache]" : "");
                        sv_bridge_log_line(msg);
                    }
                }
                return;
            }
            target_mode = SV_TEX_MODE_RGBA8;
            target_scale = 1;
        }
    }

    if (orig_is_bgra) {
        format = GL_RGBA;
        if (internalformat == GL_DESKTOP_BGRA)
            internalformat = GL_RGBA;
        if (pixels && type == GL_UNSIGNED_BYTE && width > 0 && height > 0) {
            swizzled = swizzle_bgra_to_rgba((const uint8_t *)pixels, width, height);
            if (swizzled)
                upload_ptr = swizzled;
        }
    }

    glTexImage2D(target, level, internalformat, width, height, 0, format, type, upload_ptr);
    if (swizzled)
        free(swizzled);

    if (target == GL_TEXTURE_2D && level == 0 && bound_tex) {
        uint32_t raw_bytes = (width > 0 && height > 0) ? (uint32_t)((size_t)width * (size_t)height * 4) : 0;
        tex_table_set(bound_tex, width, height, format, SV_TEX_MODE_RGBA8, 1, raw_bytes);
    }
}

static void sv_glTexSubImage2D(GLenum target, GLint level, GLint xoffset, GLint yoffset,
                               GLsizei width, GLsizei height, GLenum format, GLenum type, const void *pixels) {
    if (sv_sdl_is_resigning_active())
        sv_sdl_wait_until_active();

    if (type == 0x8D61u) // GL_HALF_FLOAT_OES -> GLES 3.0 core GL_HALF_FLOAT
        type = GL_HALF_FLOAT;

    uint8_t *swizzled = NULL;
    const void *upload_ptr = pixels;
    int orig_is_bgra = (format == GL_DESKTOP_BGRA);

    if (target == GL_TEXTURE_2D && pixels != NULL && width > 0 && height > 0 &&
        type == GL_UNSIGNED_BYTE && (format == GL_RGBA || orig_is_bgra) &&
        g_active_tex_unit >= 0 && g_active_tex_unit < 32) {
        GLuint bound_tex = g_bound_tex_2d[g_active_tex_unit];
        if (!bound_tex) {
            GLint b = 0;
            glGetIntegerv(GL_TEXTURE_BINDING_2D, &b);
            bound_tex = (GLuint)b;
        }
        int tex_w = 0, tex_h = 0;
        uint8_t tex_mode = SV_TEX_MODE_RGBA8;
        uint8_t tex_scale = 1;
        if (bound_tex && tex_table_get(bound_tex, &tex_w, &tex_h, NULL, &tex_mode, &tex_scale)) {
            GLint prev_row_len = 0;
            glGetIntegerv(GL_UNPACK_ROW_LENGTH, &prev_row_len);

            // Full-texture SetData(rect) upload on an uncompressed Texture2D -> route to ETC2 compression!
            if (tex_mode == SV_TEX_MODE_RGBA8 && level == 0 &&
                xoffset == 0 && yoffset == 0 && width == tex_w && height == tex_h &&
                should_compress_texture_etc2(pixels, width, height, prev_row_len, orig_is_bgra)) {
                sv_glTexImage2D(target, 0, GL_RGBA, width, height, 0, format, type, pixels);
                return;
            }

            if (tex_mode == SV_TEX_MODE_ETC2_RGB || tex_mode == SV_TEX_MODE_ETC2_RGBA) {
                int lw = tex_w >> level; if (lw < 1) lw = 1;
                int lh = tex_h >> level; if (lh < 1) lh = 1;

                // Full-level overwrite: re-encode directly without needing GPU readback!
                if (xoffset == 0 && yoffset == 0 && width == lw && height == lh) {
                    sv_glTexImage2D(target, level, GL_RGBA, width, height, 0, format, type, pixels);
                    return;
                }

                int sub_has_alpha = (tex_mode == SV_TEX_MODE_ETC2_RGB)
                    ? sv_rgba8_has_alpha((const uint8_t *)pixels, width, height, prev_row_len)
                    : 1;
                int aligned = (tex_scale == 1) &&
                              ((xoffset & 3) == 0) && ((yoffset & 3) == 0) &&
                              (((width & 3) == 0) || (xoffset + width == lw)) &&
                              (((height & 3) == 0) || (yoffset + height == lh));

                // Fast path: full-res 4x4 block-aligned sub-rect with matching alpha capability -> glCompressedTexSubImage2D!
                if (aligned && (tex_mode == SV_TEX_MODE_ETC2_RGBA || !sub_has_alpha)) {
                    int with_alpha = (tex_mode == SV_TEX_MODE_ETC2_RGBA);
                    size_t bw = (size_t)((width + 3) / 4);
                    size_t bh = (size_t)((height + 3) / 4);
                    size_t etc_size = bw * bh * (with_alpha ? 16u : 8u);
                    uint8_t *etc_buf = (uint8_t *)malloc(etc_size);
                    if (etc_buf) {
                        sv_rgba8_to_etc2((const uint8_t *)pixels, width, height, prev_row_len, orig_is_bgra, with_alpha, etc_buf);
                        GLenum etc_fmt = with_alpha ? GL_COMPRESSED_RGBA8_ETC2_EAC : GL_COMPRESSED_RGB8_ETC2;
                        glCompressedTexSubImage2D(target, level, xoffset, yoffset, width, height, etc_fmt, (GLsizei)etc_size, etc_buf);
                        free(etc_buf);
                        return;
                    }
                }

                // Low-peak fallback for unaligned sub-rects, 2x/4x-downsampled sheets, or opaque->alpha patches:
                // read back directly at the encoded GPU resolution (enc_w x enc_h, up to 16x smaller than lw x lh!),
                // patch the incoming sub-rect directly into enc_rgba, and re-encode ETC2 without 260 MB RAM spikes!
                uint8_t new_scale = (tex_scale == 4 && lw >= 4 && lh >= 4) ? 4
                                  : ((tex_scale >= 2 && lw >= 2 && lh >= 2) ? 2 : 1);
                int enc_w = lw / new_scale;
                int enc_h = lh / new_scale;
                uint8_t *enc_rgba = (uint8_t *)malloc((size_t)enc_w * (size_t)enc_h * 4u);
                if (enc_rgba && sv_readback_texture_rgba8(bound_tex, level, enc_w, enc_h, enc_rgba)) {
                    int src_stride = (prev_row_len > 0) ? prev_row_len : width;
                    const uint8_t *src_bytes = (const uint8_t *)pixels;
                    int r_off = orig_is_bgra ? 2 : 0;
                    int b_off = orig_is_bgra ? 0 : 2;
                    if (new_scale == 1) {
                        for (int row = 0; row < height; row++) {
                            int dy = yoffset + row;
                            if (dy < 0 || dy >= enc_h) continue;
                            uint8_t *dst_row = enc_rgba + ((size_t)dy * (size_t)enc_w) * 4u;
                            const uint8_t *src_row = src_bytes + ((size_t)row * (size_t)src_stride) * 4u;
                            for (int col = 0; col < width; col++) {
                                int dx = xoffset + col;
                                if (dx < 0 || dx >= enc_w) continue;
                                dst_row[(size_t)dx * 4u + 0] = src_row[(size_t)col * 4u + r_off];
                                dst_row[(size_t)dx * 4u + 1] = src_row[(size_t)col * 4u + 1];
                                dst_row[(size_t)dx * 4u + 2] = src_row[(size_t)col * 4u + b_off];
                                dst_row[(size_t)dx * 4u + 3] = src_row[(size_t)col * 4u + 3];
                            }
                        }
                    } else {
                        int y_min = yoffset / (int)new_scale;
                        int y_max = (yoffset + height - 1) / (int)new_scale;
                        int x_min = xoffset / (int)new_scale;
                        int x_max = (xoffset + width - 1) / (int)new_scale;
                        if (y_min < 0) y_min = 0;
                        if (y_max >= enc_h) y_max = enc_h - 1;
                        if (x_min < 0) x_min = 0;
                        if (x_max >= enc_w) x_max = enc_w - 1;
                        for (int oy = y_min; oy <= y_max; oy++) {
                            int sy_start = oy * (int)new_scale;
                            int sy_end = sy_start + (int)new_scale;
                            if (sy_start < yoffset) sy_start = yoffset;
                            if (sy_end > yoffset + height) sy_end = yoffset + height;
                            for (int ox = x_min; ox <= x_max; ox++) {
                                int sx_start = ox * (int)new_scale;
                                int sx_end = sx_start + (int)new_scale;
                                if (sx_start < xoffset) sx_start = xoffset;
                                if (sx_end > xoffset + width) sx_end = xoffset + width;
                                unsigned sr = 0, sg = 0, sb = 0, sa = 0, cnt = 0;
                                for (int sy = sy_start; sy < sy_end; sy++) {
                                    const uint8_t *srow = src_bytes + ((size_t)(sy - yoffset) * (size_t)src_stride) * 4u;
                                    for (int sx = sx_start; sx < sx_end; sx++) {
                                        const uint8_t *p = srow + (size_t)(sx - xoffset) * 4u;
                                        sr += p[r_off]; sg += p[1]; sb += p[b_off]; sa += p[3];
                                        cnt++;
                                    }
                                }
                                if (cnt > 0) {
                                    uint8_t *dp = enc_rgba + ((size_t)oy * (size_t)enc_w + (size_t)ox) * 4u;
                                    dp[0] = (uint8_t)((sr + cnt / 2u) / cnt);
                                    dp[1] = (uint8_t)((sg + cnt / 2u) / cnt);
                                    dp[2] = (uint8_t)((sb + cnt / 2u) / cnt);
                                    dp[3] = (uint8_t)((sa + cnt / 2u) / cnt);
                                }
                            }
                        }
                    }
                    int with_alpha = (tex_mode == SV_TEX_MODE_ETC2_RGBA) || sub_has_alpha;
                    size_t bw = (size_t)((enc_w + 3) / 4);
                    size_t bh = (size_t)((enc_h + 3) / 4);
                    size_t etc_size = bw * bh * (with_alpha ? 16u : 8u);
                    uint8_t *etc_buf = (uint8_t *)malloc(etc_size);
                    if (etc_buf) {
                        sv_rgba8_to_etc2(enc_rgba, enc_w, enc_h, enc_w, 0, with_alpha, etc_buf);
                        GLenum etc_fmt = with_alpha ? GL_COMPRESSED_RGBA8_ETC2_EAC : GL_COMPRESSED_RGB8_ETC2;
                        glCompressedTexImage2D(target, level, etc_fmt, enc_w, enc_h, 0, (GLsizei)etc_size, etc_buf);
                        free(etc_buf);
                        if (level == 0)
                            tex_table_set(bound_tex, lw, lh, GL_RGBA, with_alpha ? SV_TEX_MODE_ETC2_RGBA : SV_TEX_MODE_ETC2_RGB, new_scale, (uint32_t)etc_size);
                    }
                    free(enc_rgba);
                    return;
                }
                if (enc_rgba)
                    free(enc_rgba);
            }

            if (tex_mode == SV_TEX_MODE_RGBA4) {
                size_t px = (size_t)width * (size_t)height;
                uint16_t *packed = (uint16_t *)malloc(px * sizeof(uint16_t));
                if (packed) {
                    GLint prev_unpack = 4;
                    glGetIntegerv(GL_UNPACK_ALIGNMENT, &prev_unpack);
                    if (prev_row_len > 0) {
                        const uint8_t *src_bytes = (const uint8_t *)pixels;
                        for (int row = 0; row < height; row++) {
                            sv_rgba8_to_rgba4444_dither(
                                src_bytes + ((size_t)row * (size_t)prev_row_len) * 4,
                                width, 1, xoffset, yoffset + row, orig_is_bgra,
                                packed + (size_t)row * (size_t)width);
                        }
                        glPixelStorei(GL_UNPACK_ROW_LENGTH, 0);
                    } else {
                        sv_rgba8_to_rgba4444_dither((const uint8_t *)pixels, width, height, xoffset, yoffset, orig_is_bgra, packed);
                    }
                    if (prev_unpack != 1)
                        glPixelStorei(GL_UNPACK_ALIGNMENT, 1);
                    glTexSubImage2D(target, level, xoffset, yoffset, width, height, GL_RGBA, GL_UNSIGNED_SHORT_4_4_4_4, packed);
                    if (prev_unpack != 1)
                        glPixelStorei(GL_UNPACK_ALIGNMENT, prev_unpack);
                    if (prev_row_len > 0)
                        glPixelStorei(GL_UNPACK_ROW_LENGTH, prev_row_len);
                    free(packed);
                    return;
                }
            }
        }
    }

    if (orig_is_bgra) {
        format = GL_RGBA;
        if (pixels && type == GL_UNSIGNED_BYTE && width > 0 && height > 0) {
            swizzled = swizzle_bgra_to_rgba((const uint8_t *)pixels, width, height);
            if (swizzled)
                upload_ptr = swizzled;
        }
    }
    glTexSubImage2D(target, level, xoffset, yoffset, width, height, format, type, upload_ptr);
    if (swizzled)
        free(swizzled);
}

static void sv_glCompressedTexImage2D(GLenum target, GLint level, GLenum internalformat,
                                      GLsizei width, GLsizei height, GLint border,
                                      GLsizei imageSize, const void *data) {
    if (sv_sdl_is_resigning_active())
        sv_sdl_wait_until_active();
    if (internalformat == GL_DESKTOP_COMPRESSED_RGB_S3TC_DXT1 ||
        internalformat == GL_DESKTOP_COMPRESSED_RGBA_S3TC_DXT1 ||
        internalformat == GL_DESKTOP_COMPRESSED_RGBA_S3TC_DXT3 ||
        internalformat == GL_DESKTOP_COMPRESSED_RGBA_S3TC_DXT5) {
        if (width <= 0 || height <= 0)
            return;
        uint8_t *rgba = (uint8_t *)calloc((size_t)width * (size_t)height, 4);
        if (!rgba)
            return;
        if (data) {
            if (internalformat == GL_DESKTOP_COMPRESSED_RGB_S3TC_DXT1 ||
                internalformat == GL_DESKTOP_COMPRESSED_RGBA_S3TC_DXT1)
                sv_dxt1_decode_rgba((const uint8_t *)data, width, height, rgba);
            else if (internalformat == GL_DESKTOP_COMPRESSED_RGBA_S3TC_DXT3)
                sv_dxt3_decode_rgba((const uint8_t *)data, width, height, rgba);
            else
                sv_dxt5_decode_rgba((const uint8_t *)data, width, height, rgba);
        }
        sv_glTexImage2D(target, level, GL_RGBA, width, height, 0, GL_RGBA, GL_UNSIGNED_BYTE, rgba);
        free(rgba);
        return;
    }
    glCompressedTexImage2D(target, level, internalformat, width, height, 0, imageSize, data);
    if (target == GL_TEXTURE_2D && level == 0 && g_active_tex_unit >= 0 && g_active_tex_unit < 32)
        tex_table_set(g_bound_tex_2d[g_active_tex_unit], width, height, GL_RGBA, SV_TEX_MODE_RGBA8, 1, imageSize > 0 ? (uint32_t)imageSize : 0);
}

static void sv_glCompressedTexSubImage2D(GLenum target, GLint level, GLint xoffset, GLint yoffset,
                                         GLsizei width, GLsizei height, GLenum format,
                                         GLsizei imageSize, const void *data) {
    if (sv_sdl_is_resigning_active())
        sv_sdl_wait_until_active();
    if (format == GL_DESKTOP_COMPRESSED_RGB_S3TC_DXT1 ||
        format == GL_DESKTOP_COMPRESSED_RGBA_S3TC_DXT1 ||
        format == GL_DESKTOP_COMPRESSED_RGBA_S3TC_DXT3 ||
        format == GL_DESKTOP_COMPRESSED_RGBA_S3TC_DXT5) {
        if (width <= 0 || height <= 0 || !data)
            return;
        uint8_t *rgba = (uint8_t *)calloc((size_t)width * (size_t)height, 4);
        if (!rgba)
            return;
        if (format == GL_DESKTOP_COMPRESSED_RGB_S3TC_DXT1 ||
            format == GL_DESKTOP_COMPRESSED_RGBA_S3TC_DXT1)
            sv_dxt1_decode_rgba((const uint8_t *)data, width, height, rgba);
        else if (format == GL_DESKTOP_COMPRESSED_RGBA_S3TC_DXT3)
            sv_dxt3_decode_rgba((const uint8_t *)data, width, height, rgba);
        else
            sv_dxt5_decode_rgba((const uint8_t *)data, width, height, rgba);
        sv_glTexSubImage2D(target, level, xoffset, yoffset, width, height, GL_RGBA, GL_UNSIGNED_BYTE, rgba);
        free(rgba);
        return;
    }
    glCompressedTexSubImage2D(target, level, xoffset, yoffset, width, height, format, imageSize, data);
}

// Emulate desktop glGetTexImage via FBO + glReadPixels (with automatic GPU blit decode for ETC2 textures).
// Essential for Stardew Valley, SMAPI IRawTextureData, Content Patcher, and SpaceCore!
static void sv_glGetTexImage(GLenum target, GLint level, GLenum format, GLenum type, void *pixels) {
    if (sv_sdl_is_resigning_active())
        sv_sdl_wait_until_active();
    if (!pixels || target != GL_TEXTURE_2D)
        return;
    GLuint texId = (g_active_tex_unit >= 0 && g_active_tex_unit < 32) ? g_bound_tex_2d[g_active_tex_unit] : 0;
    if (!texId) {
        GLint bound = 0;
        glGetIntegerv(GL_TEXTURE_BINDING_2D, &bound);
        texId = (GLuint)bound;
    }
    int w = 0, h = 0;
    GLenum fmt = GL_RGBA;
    uint8_t tex_mode = SV_TEX_MODE_RGBA8;
    uint8_t tex_scale = 1;
    if (!tex_table_get(texId, &w, &h, &fmt, &tex_mode, &tex_scale) || w <= 0 || h <= 0)
        return;
    int lw = w >> level;
    int lh = h >> level;
    if (lw < 1) lw = 1;
    if (lh < 1) lh = 1;

    // Fast GPU-accelerated textured-quad blit readback for ETC2 or 2x-downsampled textures!
    if (tex_mode == SV_TEX_MODE_ETC2_RGB || tex_mode == SV_TEX_MODE_ETC2_RGBA || tex_scale != 1) {
        if (format == GL_RGBA && type == GL_UNSIGNED_BYTE) {
            sv_readback_texture_rgba8(texId, level, lw, lh, (uint8_t *)pixels);
        } else {
            size_t count = (size_t)lw * (size_t)lh;
            uint8_t *tmp = (uint8_t *)malloc(count * 4);
            if (tmp) {
                if (sv_readback_texture_rgba8(texId, level, lw, lh, tmp)) {
                    if (format == GL_DESKTOP_BGRA && type == GL_UNSIGNED_BYTE) {
                        uint8_t *dst = (uint8_t *)pixels;
                        for (size_t i = 0; i < count; i++) {
                            dst[i * 4 + 0] = tmp[i * 4 + 2];
                            dst[i * 4 + 1] = tmp[i * 4 + 1];
                            dst[i * 4 + 2] = tmp[i * 4 + 0];
                            dst[i * 4 + 3] = tmp[i * 4 + 3];
                        }
                    } else if (format == GL_RGB && type == GL_UNSIGNED_BYTE) {
                        uint8_t *dst = (uint8_t *)pixels;
                        for (size_t i = 0; i < count; i++) {
                            dst[i * 3 + 0] = tmp[i * 4 + 0];
                            dst[i * 3 + 1] = tmp[i * 4 + 1];
                            dst[i * 3 + 2] = tmp[i * 4 + 2];
                        }
                    } else {
                        memcpy(pixels, tmp, count * 4);
                    }
                }
                free(tmp);
            }
        }
        return;
    }

    if (!g_readback_fbo)
        glGenFramebuffers(1, &g_readback_fbo);

    GLuint prev_draw = g_bound_draw_fbo;
    GLuint prev_read = g_bound_read_fbo;
    GLint prev_pack = 4;
    glGetIntegerv(GL_PACK_ALIGNMENT, &prev_pack);

    glBindFramebuffer(GL_FRAMEBUFFER, g_readback_fbo);
    glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, texId, level);
    int direct_ok = (glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE);
    if (direct_ok) {
        if (type == 0x8D61u) // GL_HALF_FLOAT_OES -> GLES 3.0 core GL_HALF_FLOAT
            type = GL_HALF_FLOAT;
        glPixelStorei(GL_PACK_ALIGNMENT, 1);
        if (format == GL_RGBA && (type == GL_UNSIGNED_BYTE || type == GL_HALF_FLOAT || type == GL_FLOAT)) {
            glReadPixels(0, 0, lw, lh, GL_RGBA, type, pixels);
        } else {
            size_t count = (size_t)lw * (size_t)lh;
            uint8_t *tmp = (uint8_t *)malloc(count * 4);
            if (tmp) {
                glReadPixels(0, 0, lw, lh, GL_RGBA, GL_UNSIGNED_BYTE, tmp);
                if (format == GL_DESKTOP_BGRA && type == GL_UNSIGNED_BYTE) {
                    uint8_t *dst = (uint8_t *)pixels;
                    for (size_t i = 0; i < count; i++) {
                        dst[i * 4 + 0] = tmp[i * 4 + 2];
                        dst[i * 4 + 1] = tmp[i * 4 + 1];
                        dst[i * 4 + 2] = tmp[i * 4 + 0];
                        dst[i * 4 + 3] = tmp[i * 4 + 3];
                    }
                } else if (format == GL_RGB && type == GL_UNSIGNED_BYTE) {
                    uint8_t *dst = (uint8_t *)pixels;
                    for (size_t i = 0; i < count; i++) {
                        dst[i * 3 + 0] = tmp[i * 4 + 0];
                        dst[i * 3 + 1] = tmp[i * 4 + 1];
                        dst[i * 3 + 2] = tmp[i * 4 + 2];
                    }
                } else {
                    memcpy(pixels, tmp, count * 4);
                }
                free(tmp);
            }
        }
        glPixelStorei(GL_PACK_ALIGNMENT, prev_pack);
    }
    glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, 0, 0);
    glBindFramebuffer(GL_DRAW_FRAMEBUFFER, prev_draw);
    glBindFramebuffer(GL_READ_FRAMEBUFFER, prev_read);
    g_fbo_shadow_valid = 0;
    if (!direct_ok && format == GL_RGBA && type == GL_UNSIGNED_BYTE) {
        sv_readback_texture_rgba8(texId, level, lw, lh, (uint8_t *)pixels);
    }
}

static void sv_glGetCompressedTexImage(GLenum target, GLint level, void *img) {
    (void)target;
    (void)level;
    (void)img;
}

static void sv_glShaderSource(GLuint shader, GLsizei count, const GLchar *const *string, const GLint *length) {
    if (count <= 0 || !string) {
        glShaderSource(shader, count, string, length);
        return;
    }
    size_t total = 0;
    for (GLsizei i = 0; i < count; i++) {
        if (!string[i]) continue;
        size_t len = (length && length[i] >= 0) ? (size_t)length[i] : strlen(string[i]);
        total += len;
    }
    char *joined = (char *)malloc(total + 1);
    if (!joined) {
        glShaderSource(shader, count, string, length);
        return;
    }
    size_t pos = 0;
    for (GLsizei i = 0; i < count; i++) {
        if (!string[i]) continue;
        size_t len = (length && length[i] >= 0) ? (size_t)length[i] : strlen(string[i]);
        memcpy(joined + pos, string[i], len);
        pos += len;
    }
    joined[pos] = '\0';

    GLint stype = 0;
    glGetShaderiv(shader, GL_SHADER_TYPE, &stype);
    char *sanitized = sv_sanitize_glsl_for_gles(joined, stype == GL_FRAGMENT_SHADER);
    free(joined);
    if (sanitized) {
        const GLchar *srcPtr = sanitized;
        glShaderSource(shader, 1, &srcPtr, NULL);
        free(sanitized);
    }
}

static const GLubyte *sv_glGetString(GLenum name) {
    if (name == GL_EXTENSIONS) {
        if (!g_cached_extensions) {
            const char *real_ext = (const char *)glGetString(GL_EXTENSIONS);
            const char *extra = " GL_ARB_framebuffer_object GL_EXT_framebuffer_object"
                                " GL_ARB_texture_float GL_ARB_half_float_pixel"
                                " GL_EXT_texture_compression_s3tc GL_OES_texture_compression_S3TC"
                                " GL_EXT_texture_compression_dxt1 GL_EXT_texture_compression_dxt3"
                                " GL_EXT_texture_compression_dxt5";
            if (real_ext && real_ext[0]) {
                size_t len = strlen(real_ext) + strlen(extra) + 1;
                g_cached_extensions = (char *)malloc(len);
                if (g_cached_extensions)
                    snprintf(g_cached_extensions, len, "%s%s", real_ext, extra);
            } else {
                // GLES 3.0 core contexts may return NULL for glGetString(GL_EXTENSIONS);
                // gather indexed extensions via glGetStringi.
                GLint num = 0;
                glGetIntegerv(GL_NUM_EXTENSIONS, &num);
                size_t cap = 4096;
                size_t used = 0;
                g_cached_extensions = (char *)malloc(cap);
                if (g_cached_extensions) {
                    g_cached_extensions[0] = '\0';
                    for (GLint i = 0; i < num; i++) {
                        const char *e = (const char *)glGetStringi(GL_EXTENSIONS, (GLuint)i);
                        if (!e) continue;
                        size_t elen = strlen(e);
                        if (used + elen + 2 >= cap) {
                            cap *= 2;
                            char *nb = (char *)realloc(g_cached_extensions, cap);
                            if (!nb) break;
                            g_cached_extensions = nb;
                        }
                        if (used > 0) g_cached_extensions[used++] = ' ';
                        memcpy(g_cached_extensions + used, e, elen);
                        used += elen;
                        g_cached_extensions[used] = '\0';
                    }
                    size_t extra_len = strlen(extra);
                    if (used + extra_len + 1 >= cap) {
                        char *nb = (char *)realloc(g_cached_extensions, used + extra_len + 1);
                        if (nb) g_cached_extensions = nb;
                    }
                    memcpy(g_cached_extensions + used, extra, extra_len + 1);
                }
            }
            // Clear any GL_INVALID_ENUM if glGetString(GL_EXTENSIONS) complained in ES3.
            while (glGetError() != GL_NO_ERROR) {}
        }
        return (const GLubyte *)g_cached_extensions;
    }
    return glGetString(name);
}

typedef struct {
    const char *name;
    void *fn;
} GlShimEntry;

static const GlShimEntry g_gl_shims[] = {
    { "glActiveTexture", (void *)sv_glActiveTexture },
    { "glBindBuffer", (void *)sv_glBindBuffer },
    { "glBindFramebuffer", (void *)sv_glBindFramebuffer },
    { "glBindFramebufferEXT", (void *)sv_glBindFramebuffer },
    { "glBindFramebufferOES", (void *)sv_glBindFramebuffer },
    { "glBindTexture", (void *)sv_glBindTexture },
    { "glBindVertexArray", (void *)sv_glBindVertexArray },
    { "glBindVertexArrayOES", (void *)sv_glBindVertexArray },
    { "glClearDepth", (void *)sv_glClearDepth },
    { "glClearDepthf", (void *)glClearDepthf },
    { "glCompressedTexImage2D", (void *)sv_glCompressedTexImage2D },
    { "glCompressedTexSubImage2D", (void *)sv_glCompressedTexSubImage2D },
    { "glDeleteBuffers", (void *)sv_glDeleteBuffers },
    { "glDeleteFramebuffers", (void *)sv_glDeleteFramebuffers },
    { "glDeleteFramebuffersEXT", (void *)sv_glDeleteFramebuffers },
    { "glDeleteFramebuffersOES", (void *)sv_glDeleteFramebuffers },
    { "glDeleteTextures", (void *)sv_glDeleteTextures },
    { "glDepthRange", (void *)sv_glDepthRange },
    { "glDepthRangef", (void *)glDepthRangef },
    { "glDrawBuffer", (void *)sv_glDrawBuffer },
    { "glDrawBuffers", (void *)sv_glDrawBuffers },
    { "glGetCompressedTexImage", (void *)sv_glGetCompressedTexImage },
    { "glGetIntegerv", (void *)sv_glGetIntegerv },
    { "glGetString", (void *)sv_glGetString },
    { "glGetTexImage", (void *)sv_glGetTexImage },
    { "glPolygonMode", (void *)sv_glPolygonMode },
    { "glReadBuffer", (void *)sv_glReadBuffer },
    { "glRenderbufferStorage", (void *)sv_glRenderbufferStorage },
    { "glRenderbufferStorageEXT", (void *)sv_glRenderbufferStorage },
    { "glRenderbufferStorageOES", (void *)sv_glRenderbufferStorage },
    { "glRenderbufferStorageMultisample", (void *)sv_glRenderbufferStorageMultisample },
    { "glScissor", (void *)sv_glScissor },
    { "glShaderSource", (void *)sv_glShaderSource },
    { "glTexImage2D", (void *)sv_glTexImage2D },
    { "glTexParameterf", (void *)sv_glTexParameterf },
    { "glTexParameteri", (void *)sv_glTexParameteri },
    { "glTexSubImage2D", (void *)sv_glTexSubImage2D },
    { "glVertexAttribDivisor", (void *)sv_glVertexAttribDivisor },
    { "glVertexAttribDivisorARB", (void *)sv_glVertexAttribDivisor },
    { "glVertexAttribDivisorEXT", (void *)sv_glVertexAttribDivisor },
};

void *sv_gl_get_proc_address(const char *proc_name) {
    if (!proc_name)
        return NULL;
    for (size_t i = 0; i < sizeof(g_gl_shims) / sizeof(g_gl_shims[0]); i++) {
        if (strcmp(proc_name, g_gl_shims[i].name) == 0)
            return g_gl_shims[i].fn;
    }
    if (!g_gles_handle) {
        g_gles_handle = dlopen("/System/Library/Frameworks/OpenGLES.framework/OpenGLES", RTLD_LAZY | RTLD_GLOBAL);
    }
    void *sym = g_gles_handle ? dlsym(g_gles_handle, proc_name) : NULL;
    if (!sym)
        sym = dlsym(RTLD_DEFAULT, proc_name);
    // Fallback for EXT / OES / ARB suffixes (e.g., glGenFramebuffersOES -> glGenFramebuffers).
    if (!sym) {
        size_t len = strlen(proc_name);
        if (len > 3 && (strcmp(proc_name + len - 3, "EXT") == 0 ||
                        strcmp(proc_name + len - 3, "OES") == 0 ||
                        strcmp(proc_name + len - 3, "ARB") == 0)) {
            char stripped[128];
            if (len - 3 < sizeof(stripped)) {
                memcpy(stripped, proc_name, len - 3);
                stripped[len - 3] = '\0';
                for (size_t i = 0; i < sizeof(g_gl_shims) / sizeof(g_gl_shims[0]); i++) {
                    if (strcmp(stripped, g_gl_shims[i].name) == 0)
                        return g_gl_shims[i].fn;
                }
                sym = g_gles_handle ? dlsym(g_gles_handle, stripped) : dlsym(RTLD_DEFAULT, stripped);
            }
        }
    }
    return sym;
}

#endif // SVMONO_GL_SHIM_TEST
