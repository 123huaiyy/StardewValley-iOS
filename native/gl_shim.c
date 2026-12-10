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

// ---- IEEE-754 binary32 <-> binary16 (FP16) conversion helpers ---------------

uint16_t sv_f32_to_f16(float value) {
    uint32_t bits = 0;
    memcpy(&bits, &value, sizeof(bits));
    uint32_t sign = (bits >> 16) & 0x8000u;
    int32_t exp = (int32_t)((bits >> 23) & 0xFFu) - 127;
    uint32_t mant = bits & 0x007FFFFFu;

    if (exp == 128) { // Inf or NaN
        if (mant != 0)
            return (uint16_t)(sign | 0x7E00u | (mant >> 13));
        return (uint16_t)(sign | 0x7C00u);
    }
    if (exp > 15) { // Overflow -> Inf
        return (uint16_t)(sign | 0x7C00u);
    }
    if (exp < -14) { // Subnormal or underflow to zero
        if (exp < -24)
            return (uint16_t)sign;
        mant |= 0x00800000u;
        uint32_t shift = (uint32_t)(-14 - exp);
        uint32_t half_mant = mant >> (shift + 13);
        uint32_t rem = mant & ((1u << (shift + 13)) - 1u);
        uint32_t halfway = 1u << (shift + 12);
        if (rem > halfway || (rem == halfway && (half_mant & 1u)))
            half_mant++;
        return (uint16_t)(sign | half_mant);
    }
    uint32_t half_exp = (uint32_t)(exp + 15) << 10;
    uint32_t half_mant = mant >> 13;
    uint32_t rem = mant & 0x1FFFu;
    if (rem > 0x1000u || (rem == 0x1000u && (half_mant & 1u))) {
        half_mant++;
        if (half_mant == 0x400u) {
            half_mant = 0;
            half_exp += 0x400u;
            if (half_exp >= 0x7C00u)
                return (uint16_t)(sign | 0x7C00u);
        }
    }
    return (uint16_t)(sign | half_exp | half_mant);
}

float sv_f16_to_f32(uint16_t bits) {
    uint32_t sign = ((uint32_t)bits & 0x8000u) << 16;
    uint32_t exp = (bits >> 10) & 0x1Fu;
    uint32_t mant = bits & 0x03FFu;
    uint32_t out = 0;

    if (exp == 0) {
        if (mant == 0) {
            out = sign;
        } else {
            exp = 1;
            while ((mant & 0x0400u) == 0) {
                mant <<= 1;
                exp--;
            }
            mant &= 0x03FFu;
            out = sign | ((exp + 112u) << 23) | (mant << 13);
        }
    } else if (exp == 31) {
        out = sign | 0x7F800000u | (mant << 13);
    } else {
        out = sign | ((exp + 112u) << 23) | (mant << 13);
    }
    float f = 0.0f;
    memcpy(&f, &out, sizeof(f));
    return f;
}

// ---- Universal Desktop GLSL / ES 1.00 -> OpenGL ES 3.00 Translator ----------

typedef struct {
    char *data;
    size_t len;
    size_t cap;
    int oom;
} SvStrBuf;

static void sv_sb_init(SvStrBuf *sb, size_t initial_cap) {
    sb->len = 0;
    sb->cap = initial_cap < 256 ? 256 : initial_cap;
    sb->data = (char *)malloc(sb->cap);
    sb->oom = (sb->data == NULL);
    if (sb->data) sb->data[0] = '\0';
}

static void sv_sb_append_n(SvStrBuf *sb, const char *s, size_t n) {
    if (sb->oom || !s || n == 0) return;
    if (sb->len + n + 1 > sb->cap) {
        size_t new_cap = sb->cap * 2;
        while (new_cap < sb->len + n + 1)
            new_cap *= 2;
        char *nb = (char *)realloc(sb->data, new_cap);
        if (!nb) {
            sb->oom = 1;
            return;
        }
        sb->data = nb;
        sb->cap = new_cap;
    }
    memcpy(sb->data + sb->len, s, n);
    sb->len += n;
    sb->data[sb->len] = '\0';
}

static void sv_sb_append(SvStrBuf *sb, const char *s) {
    if (s) sv_sb_append_n(sb, s, strlen(s));
}

static int sv_sb_insert_before_last_brace(SvStrBuf *sb, const char *snippet) {
    if (sb->oom || !sb->data || !snippet) return 0;
    char *last_brace = strrchr(sb->data, '}');
    if (!last_brace) return 0;
    size_t prefix_len = (size_t)(last_brace - sb->data);
    size_t snip_len = strlen(snippet);
    size_t tail_len = sb->len - prefix_len;
    if (sb->len + snip_len + 1 > sb->cap) {
        size_t new_cap = sb->cap * 2;
        while (new_cap < sb->len + snip_len + 1)
            new_cap *= 2;
        char *nb = (char *)realloc(sb->data, new_cap);
        if (!nb) {
            sb->oom = 1;
            return 0;
        }
        sb->data = nb;
        sb->cap = new_cap;
    }
    memmove(sb->data + prefix_len + snip_len, sb->data + prefix_len, tail_len + 1);
    memcpy(sb->data + prefix_len, snippet, snip_len);
    sb->len += snip_len;
    return 1;
}

static void sv_sb_replace_from(SvStrBuf *sb, size_t start_offset, const char *needle, const char *repl) {
    if (sb->oom || !sb->data || !needle || !repl || start_offset >= sb->len)
        return;
    size_t nlen = strlen(needle);
    size_t rlen = strlen(repl);
    if (nlen == 0) return;
    SvStrBuf out;
    sv_sb_init(&out, sb->len + 256);
    if (out.oom) {
        sb->oom = 1;
        return;
    }
    sv_sb_append_n(&out, sb->data, start_offset);
    const char *cur = sb->data + start_offset;
    const char *end = sb->data + sb->len;
    while (cur < end) {
        const char *hit = strstr(cur, needle);
        if (!hit) {
            sv_sb_append_n(&out, cur, (size_t)(end - cur));
            break;
        }
        sv_sb_append_n(&out, cur, (size_t)(hit - cur));
        sv_sb_append_n(&out, repl, rlen);
        cur = hit + nlen;
    }
    if (out.oom) {
        free(out.data);
        sb->oom = 1;
        return;
    }
    free(sb->data);
    *sb = out;
}

static void sv_sb_putc(SvStrBuf *sb, char c) {
    sv_sb_append_n(sb, &c, 1);
}

static inline int sv_is_ident_start(char c) {
    return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_';
}

static inline int sv_is_ident_char(char c) {
    return sv_is_ident_start(c) || (c >= '0' && c <= '9');
}

static int sv_tok_eq(const char *tok, size_t len, const char *lit) {
    size_t llen = strlen(lit);
    return len == llen && memcmp(tok, lit, len) == 0;
}

static int sv_is_es3_reserved_word(const char *tok, size_t len) {
    static const char *const kReserved[] = {
        "sample", "filter", "patch", "common", "partition",
        "active", "resource", "superp", "input", "output",
    };
    for (size_t i = 0; i < sizeof(kReserved) / sizeof(kReserved[0]); i++) {
        if (sv_tok_eq(tok, len, kReserved[i]))
            return 1;
    }
    return 0;
}

static int sv_is_glsl_type_name(const char *tok, size_t len) {
    static const char *const kTypes[] = {
        "float", "int", "uint", "bool", "void",
        "vec2", "vec3", "vec4", "ivec2", "ivec3", "ivec4",
        "uvec2", "uvec3", "uvec4", "bvec2", "bvec3", "bvec4",
        "mat2", "mat3", "mat4", "mat2x2", "mat2x3", "mat2x4",
        "mat3x2", "mat3x3", "mat3x4", "mat4x2", "mat4x3", "mat4x4",
        "sampler2D", "samplerCube", "sampler3D", "sampler2DArray",
        "sampler2DShadow", "samplerCubeShadow", "sampler1D",
        "isampler2D", "usampler2D", "isampler3D", "usampler3D",
    };
    for (size_t i = 0; i < sizeof(kTypes) / sizeof(kTypes[0]); i++) {
        if (sv_tok_eq(tok, len, kTypes[i]))
            return 1;
    }
    return 0;
}

typedef struct {
    int has_frag_color;
    unsigned int frag_data_mask;
    int has_dyn_frag_data;
    int has_uniform_texture;
    int has_local_texture;
    char uniform_names[64][48];
    int uniform_count;
} SvGlslScanInfo;

static int sv_should_use_packed_depth_glsl(void);

static int sv_detect_packed_depth_role(const char *src, int is_fragment_shader, const SvGlslScanInfo *info) {
    if (!src || !info)
        return 0;
    if (!is_fragment_shader) {
        if (strstr(src, "vs_o2.x =") != NULL &&
            strstr(src, "* vs_v0.z;") != NULL &&
            strstr(src, "gl_Position.z = gl_Position.z * 2.0 - gl_Position.w;") != NULL &&
            strstr(src, "vFrontColor") == NULL) {
            return 1; // DynamicShader DepthVS
        }
        return 0;
    }
    if (!info->frag_data_mask && !info->has_dyn_frag_data &&
        strstr(src, "2048.0") != NULL &&
        strstr(src, "1024.0") != NULL &&
        strstr(src, "4096.0") != NULL &&
        strstr(src, "ps_oC0.x =") != NULL &&
        strstr(src, "ps_oC0.yzw =") != NULL) {
        return 2; // DynamicShader DepthPS
    }
    if (strstr(src, "uniform sampler2D ps_s1;") != NULL &&
        strstr(src, "1024.0") != NULL &&
        strstr(src, "0.125") != NULL &&
        strstr(src, "0.0625") != NULL &&
        strstr(src, "texture2D(ps_s1,") != NULL) {
        int is_dof_reader = (strstr(src, "ps_s2") == NULL);
        int is_extract_ps = (info->frag_data_mask == 0x3u &&
                             strstr(src, "0.2126") != NULL &&
                             strstr(src, "uniform sampler2D ps_s4;") != NULL &&
                             strstr(src, "uniform sampler2D ps_s3;") == NULL);
        if (is_dof_reader || is_extract_ps)
            return 3; // DynamicShader EmissionPS / PreparePS / SceneLighting ExtractPS (ps_s1)
    }
    if (!info->frag_data_mask && !info->has_dyn_frag_data &&
        strstr(src, "uniform sampler2D ps_s3;") != NULL &&
        strstr(src, "uniform sampler2D ps_s7;") != NULL &&
        strstr(src, "1024.0") != NULL &&
        strstr(src, "0.125") != NULL &&
        strstr(src, "0.0625") != NULL &&
        strstr(src, "0.2126") != NULL &&
        strstr(src, "texture2D(ps_s3,") != NULL) {
        return 4; // DynamicShader ScreenComposite CompositePS (ps_s3)
    }
    return 0;
}

static int sv_is_declared_uniform(const SvGlslScanInfo *info, const char *tok, size_t len) {
    for (int i = 0; i < info->uniform_count; i++) {
        if (sv_tok_eq(tok, len, info->uniform_names[i]))
            return 1;
    }
    return 0;
}

static void sv_scan_glsl(const char *src, SvGlslScanInfo *info) {
    memset(info, 0, sizeof(*info));
    const char *p = src;
    int in_block_comment = 0;
    int in_uniform_decl = 0;
    int saw_type_in_decl = 0;
    char prev_tok[48] = {0};
    char prev_nonspace_ch = 0;

    while (*p) {
        if (in_block_comment) {
            if (p[0] == '*' && p[1] == '/') {
                in_block_comment = 0;
                p += 2;
            } else {
                p++;
            }
            continue;
        }
        if (p[0] == '/' && p[1] == '/') {
            while (*p && *p != '\n') p++;
            continue;
        }
        if (p[0] == '/' && p[1] == '*') {
            in_block_comment = 1;
            p += 2;
            continue;
        }
        if (sv_is_ident_start(*p)) {
            const char *start = p;
            while (sv_is_ident_char(*p)) p++;
            size_t tlen = (size_t)(p - start);

            if (sv_tok_eq(start, tlen, "gl_FragColor")) {
                info->has_frag_color = 1;
            } else if (sv_tok_eq(start, tlen, "gl_FragData")) {
                const char *q = p;
                while (*q == ' ' || *q == '\t') q++;
                if (*q == '[') {
                    q++;
                    while (*q == ' ' || *q == '\t') q++;
                    if (*q >= '0' && *q <= '7') {
                        int idx = *q - '0';
                        q++;
                        while (*q == ' ' || *q == '\t') q++;
                        if (*q == ']')
                            info->frag_data_mask |= (1u << idx);
                        else
                            info->has_dyn_frag_data = 1;
                    } else {
                        info->has_dyn_frag_data = 1;
                    }
                } else {
                    info->has_dyn_frag_data = 1;
                }
            }

            if (sv_tok_eq(start, tlen, "uniform")) {
                in_uniform_decl = 1;
                saw_type_in_decl = 0;
            } else if (in_uniform_decl) {
                if (sv_tok_eq(start, tlen, "highp") || sv_tok_eq(start, tlen, "mediump") || sv_tok_eq(start, tlen, "lowp")) {
                    // precision qualifier before type
                } else if (!saw_type_in_decl) {
                    saw_type_in_decl = 1;
                } else {
                    if (info->uniform_count < 64 && tlen < sizeof(info->uniform_names[0])) {
                        memcpy(info->uniform_names[info->uniform_count], start, tlen);
                        info->uniform_names[info->uniform_count][tlen] = '\0';
                        info->uniform_count++;
                    }
                    if (sv_tok_eq(start, tlen, "texture"))
                        info->has_uniform_texture = 1;
                    in_uniform_decl = 0;
                }
            } else if (sv_tok_eq(start, tlen, "texture") && prev_nonspace_ch != '.') {
                const char *q = p;
                while (*q == ' ' || *q == '\t') q++;
                if (*q != '(' && sv_is_glsl_type_name(prev_tok, strlen(prev_tok)))
                    info->has_local_texture = 1;
            }

            size_t copy_len = tlen < sizeof(prev_tok) - 1 ? tlen : sizeof(prev_tok) - 1;
            memcpy(prev_tok, start, copy_len);
            prev_tok[copy_len] = '\0';
            prev_nonspace_ch = start[tlen - 1];
            continue;
        }
        if (*p == ';' || *p == '{' || *p == '}') {
            in_uniform_decl = 0;
            saw_type_in_decl = 0;
            prev_tok[0] = '\0';
        }
        if (*p != ' ' && *p != '\t' && *p != '\r' && *p != '\n')
            prev_nonspace_ch = *p;
        p++;
    }
}

static int sv_should_strip_extension_line(const char *line, size_t len) {
    // Strip desktop-only or ES1-only extensions that are rejected or core in GLSL ES 3.00.
    static const char *const kStrip[] = {
        "GL_ARB_", "GL_NV_", "GL_ATI_", "GL_AMD_",
        "GL_OES_standard_derivatives",
        "GL_EXT_shader_texture_lod",
        "GL_EXT_draw_buffers",
        "GL_EXT_frag_depth",
        "GL_OES_texture_3D",
        "GL_EXT_gpu_shader4",
    };
    for (size_t i = 0; i < sizeof(kStrip) / sizeof(kStrip[0]); i++) {
        size_t slen = strlen(kStrip[i]);
        if (len >= slen) {
            for (size_t j = 0; j + slen <= len; j++) {
                if (memcmp(line + j, kStrip[i], slen) == 0)
                    return 1;
            }
        }
    }
    return 0;
}

static int sv_is_fragcoord_layout_redecl(const char *line, size_t len) {
    int has_layout = 0, has_fragcoord = 0, has_semi = 0;
    for (size_t i = 0; i < len; i++) {
        if (line[i] == ';') has_semi = 1;
        if (i + 6 <= len && memcmp(line + i, "layout", 6) == 0) has_layout = 1;
        if (i + 12 <= len && memcmp(line + i, "gl_FragCoord", 12) == 0) has_fragcoord = 1;
    }
    return has_layout && has_fragcoord && has_semi;
}

// Promote `precision lowp/mediump float/int;` -> `highp` on Apple Silicon GPUs where mediump is
// true IEEE FP16 (10-bit mantissa) and mediump int is 16-bit (max 32767).
static void sv_emit_sanitized_tokens(SvStrBuf *sb, const char *seg, size_t seg_len,
                                     int is_fragment_shader, int target_es3,
                                     const SvGlslScanInfo *info, int *io_in_block_comment,
                                     int *io_in_io_decl, int skip_first_ident) {
    const char *p = seg;
    const char *end = seg + seg_len;
    char prev_nonspace = 0;
    int skipped_first = !skip_first_ident;

    while (p < end) {
        if (*io_in_block_comment) {
            if (p + 1 < end && p[0] == '*' && p[1] == '/') {
                sv_sb_append_n(sb, "*/", 2);
                *io_in_block_comment = 0;
                p += 2;
            } else {
                sv_sb_putc(sb, *p++);
            }
            continue;
        }
        if (p + 1 < end && p[0] == '/' && p[1] == '/') {
            sv_sb_append_n(sb, p, (size_t)(end - p));
            break;
        }
        if (p + 1 < end && p[0] == '/' && p[1] == '*') {
            sv_sb_append_n(sb, "/*", 2);
            *io_in_block_comment = 1;
            p += 2;
            continue;
        }

        if (sv_is_ident_start(*p)) {
            const char *tstart = p;
            while (p < end && sv_is_ident_char(*p)) p++;
            size_t tlen = (size_t)(p - tstart);

            if (!skipped_first) {
                skipped_first = 1;
                sv_sb_append_n(sb, tstart, tlen);
                prev_nonspace = tstart[tlen - 1];
                continue;
            }

            // Rewrite `precision lowp/mediump float/int` -> `precision highp float/int`
            if (sv_tok_eq(tstart, tlen, "precision")) {
                sv_sb_append_n(sb, tstart, tlen);
                const char *q = p;
                while (q < end && (*q == ' ' || *q == '\t')) q++;
                const char *qstart = q;
                while (q < end && sv_is_ident_char(*q)) q++;
                size_t qlen = (size_t)(q - qstart);
                if (sv_tok_eq(qstart, qlen, "mediump") || sv_tok_eq(qstart, qlen, "lowp")) {
                    sv_sb_append(sb, " highp");
                    p = q;
                    prev_nonspace = 'p';
                    continue;
                }
                prev_nonspace = 'n';
                continue;
            }

            if (target_es3 && prev_nonspace != '.') {
                if (sv_tok_eq(tstart, tlen, "noperspective")) {
                    while (p < end && (*p == ' ' || *p == '\t')) p++;
                    continue;
                }
                if (sv_tok_eq(tstart, tlen, "attribute") && !is_fragment_shader) {
                    sv_sb_append(sb, "in");
                    *io_in_io_decl = 1;
                    prev_nonspace = 'n';
                    continue;
                }
                if (sv_tok_eq(tstart, tlen, "varying")) {
                    sv_sb_append(sb, is_fragment_shader ? "in" : "out");
                    *io_in_io_decl = 1;
                    prev_nonspace = is_fragment_shader ? 'n' : 't';
                    continue;
                }
                if (sv_tok_eq(tstart, tlen, "in") || sv_tok_eq(tstart, tlen, "out")) {
                    *io_in_io_decl = 1;
                    sv_sb_append_n(sb, tstart, tlen);
                    prev_nonspace = tstart[tlen - 1];
                    continue;
                }
                if (*io_in_io_decl && (sv_tok_eq(tstart, tlen, "lowp") || sv_tok_eq(tstart, tlen, "mediump"))) {
                    while (p < end && (*p == ' ' || *p == '\t')) p++;
                    continue;
                }
                if (is_fragment_shader && sv_tok_eq(tstart, tlen, "gl_FragColor")) {
                    sv_sb_append(sb, "sv_FragColor");
                    prev_nonspace = 'r';
                    continue;
                }
                if (is_fragment_shader && sv_tok_eq(tstart, tlen, "gl_FragData")) {
                    if (!info->has_dyn_frag_data) {
                        const char *q = p;
                        while (q < end && (*q == ' ' || *q == '\t')) q++;
                        if (q < end && *q == '[') {
                            q++;
                            while (q < end && (*q == ' ' || *q == '\t')) q++;
                            if (q < end && *q >= '0' && *q <= '7') {
                                char digit = *q++;
                                while (q < end && (*q == ' ' || *q == '\t')) q++;
                                if (q < end && *q == ']') {
                                    sv_sb_append(sb, "sv_FragData_");
                                    sv_sb_putc(sb, digit);
                                    p = q + 1;
                                    prev_nonspace = digit;
                                    continue;
                                }
                            }
                        }
                    }
                    sv_sb_append(sb, "sv_FragData");
                    prev_nonspace = 'a';
                    continue;
                }
                if (info->has_local_texture && !info->has_uniform_texture && sv_tok_eq(tstart, tlen, "texture")) {
                    const char *q = p;
                    while (q < end && (*q == ' ' || *q == '\t')) q++;
                    if (q >= end || *q != '(') {
                        sv_sb_append(sb, "sv_id_texture");
                        prev_nonspace = 'e';
                        continue;
                    }
                }
                if (sv_is_es3_reserved_word(tstart, tlen) && !sv_is_declared_uniform(info, tstart, tlen)) {
                    sv_sb_append(sb, "sv_id_");
                    sv_sb_append_n(sb, tstart, tlen);
                    prev_nonspace = tstart[tlen - 1];
                    continue;
                }
            }

            sv_sb_append_n(sb, tstart, tlen);
            prev_nonspace = tstart[tlen - 1];
            continue;
        }

        if (*p == ';' || *p == '{' || *p == '}' || *p == ')')
            *io_in_io_decl = 0;
        if (*p != ' ' && *p != '\t' && *p != '\r' && *p != '\n')
            prev_nonspace = *p;
        sv_sb_putc(sb, *p++);
    }
}

char *sv_sanitize_glsl_for_gles100(const char *src, int is_fragment_shader) {
    if (!src)
        return strdup("");

    const char *p = src;
    if ((unsigned char)p[0] == 0xEF && (unsigned char)p[1] == 0xBB && (unsigned char)p[2] == 0xBF)
        p += 3;

    SvGlslScanInfo info;
    sv_scan_glsl(p, &info);

    SvStrBuf sb;
    sv_sb_init(&sb, strlen(p) + 512);
    if (sb.oom) return NULL;

    sv_sb_append(&sb, "#version 100\n");
    if (is_fragment_shader) {
        sv_sb_append(&sb,
            "#ifdef GL_OES_standard_derivatives\n#extension GL_OES_standard_derivatives : enable\n#endif\n"
            "#ifdef GL_EXT_shader_texture_lod\n#extension GL_EXT_shader_texture_lod : enable\n"
            "#define texture2DLod texture2DLodEXT\n#define textureCubeLod textureCubeLodEXT\n"
            "#define texture2DGrad texture2DGradEXT\n#endif\n"
            "#ifdef GL_EXT_draw_buffers\n#extension GL_EXT_draw_buffers : enable\n#endif\n"
            "#ifdef GL_EXT_frag_depth\n#extension GL_EXT_frag_depth : enable\n#define gl_FragDepth gl_FragDepthEXT\n#endif\n"
            "#ifdef GL_FRAGMENT_PRECISION_HIGH\nprecision highp float;\nprecision highp int;\n"
            "#else\nprecision mediump float;\nprecision mediump int;\n#endif\n");
    } else {
        sv_sb_append(&sb, "precision highp float;\nprecision highp int;\n");
    }

    int in_block_comment = 0;
    int in_io_decl = 0;
    const char *cur = p;
    while (*cur) {
        const char *nl = strchr(cur, '\n');
        size_t line_len = nl ? (size_t)(nl - cur) : strlen(cur);
        const char *trim = cur;
        while (trim < cur + line_len && (*trim == ' ' || *trim == '\t')) trim++;
        size_t trim_len = (size_t)((cur + line_len) - trim);

        if (!in_block_comment && trim_len >= 8 && memcmp(trim, "#version", 8) == 0) {
            // Dropped: header already provides #version 100
        } else if (!in_block_comment && trim_len >= 10 && memcmp(trim, "#extension", 10) == 0 &&
                   sv_should_strip_extension_line(trim, trim_len)) {
            // Dropped desktop-only extension
        } else {
            sv_emit_sanitized_tokens(&sb, cur, line_len, is_fragment_shader, 0, &info,
                                     &in_block_comment, &in_io_decl, 0);
            if (nl) sv_sb_putc(&sb, '\n');
        }
        cur = nl ? (nl + 1) : (cur + line_len);
    }

    if (sb.oom) {
        free(sb.data);
        return NULL;
    }
    return sb.data;
}

char *sv_sanitize_glsl_for_gles(const char *src, int is_fragment_shader) {
    if (!src)
        return strdup("");

    const char *p = src;
    if ((unsigned char)p[0] == 0xEF && (unsigned char)p[1] == 0xBB && (unsigned char)p[2] == 0xBF)
        p += 3;

    SvGlslScanInfo info;
    sv_scan_glsl(p, &info);

    // Rare desktop GLSL 120 shader declaring `uniform sampler2D texture;` cannot shadow ES 3.00
    // built-in `texture()` without breaking glGetUniformLocation("texture") -> emit clean ES 1.00.
    if (info.has_uniform_texture)
        return sv_sanitize_glsl_for_gles100(p, is_fragment_shader);

    SvStrBuf sb;
    sv_sb_init(&sb, strlen(p) + 768);
    if (sb.oom) return NULL;

    // Unified #version 300 es header guarantees 100% VS/FS version match (SpriteEffect VS + any mod FS)
    // and unlocks native GLES 3.0 core features: dynamic loops, fragment textureLod, dFdx/dFdy/fwidth,
    // textureGrad, texelFetch, MRT outputs, highp int/bitwise ops, and 1.0f literals.
    sv_sb_append(&sb,
        "#version 300 es\n"
        "precision highp float;\n"
        "precision highp int;\n"
        "precision highp sampler2D;\n"
        "precision highp samplerCube;\n"
        "precision highp sampler3D;\n"
        "precision highp sampler2DShadow;\n"
        "#define texture2D texture\n"
        "#define texture2DProj textureProj\n"
        "#define texture2DLod textureLod\n"
        "#define texture2DLodEXT textureLod\n"
        "#define texture2DProjLod textureProjLod\n"
        "#define texture2DGrad textureGrad\n"
        "#define texture2DGradEXT textureGrad\n"
        "#define textureCube texture\n"
        "#define textureCubeLod textureLod\n"
        "#define textureCubeLodEXT textureLod\n"
        "#define texture3D texture\n"
        "#define texture3DLod textureLod\n"
        "#define texture1D(s,c) texture((s), vec2((c), 0.5))\n"
        "#define shadow2D(s,p) vec4(texture((s), (p)))\n"
        "#define gl_FragDepthEXT gl_FragDepth\n");

    if (strstr(p, "log2") != NULL) {
        sv_sb_append(&sb,
            "float sv_safe_log2(float x) { return log2(max(x, 1e-10)); }\n"
            "vec2 sv_safe_log2(vec2 x) { return log2(max(x, vec2(1e-10))); }\n"
            "vec3 sv_safe_log2(vec3 x) { return log2(max(x, vec3(1e-10))); }\n"
            "vec4 sv_safe_log2(vec4 x) { return log2(max(x, vec4(1e-10))); }\n"
            "#define log2 sv_safe_log2\n");
    }
    if (strstr(p, "inversesqrt") != NULL) {
        sv_sb_append(&sb,
            "float sv_safe_invsqrt(float x) { return inversesqrt(max(x, 1e-12)); }\n"
            "vec2 sv_safe_invsqrt(vec2 x) { return inversesqrt(max(x, vec2(1e-12))); }\n"
            "vec3 sv_safe_invsqrt(vec3 x) { return inversesqrt(max(x, vec3(1e-12))); }\n"
            "vec4 sv_safe_invsqrt(vec4 x) { return inversesqrt(max(x, vec4(1e-12))); }\n"
            "#define inversesqrt sv_safe_invsqrt\n");
    }

    int packed_depth_role = sv_should_use_packed_depth_glsl()
        ? sv_detect_packed_depth_role(p, is_fragment_shader, &info)
        : 0;
    if (packed_depth_role == 3 || packed_depth_role == 4) {
        sv_sb_append(&sb,
            "vec4 sv_unpack_depth_rgba8(sampler2D s, vec2 uv) {\n"
            "    vec4 c = texture(s, uv);\n"
            "    float b0 = floor(c.r * 255.0 + 0.5);\n"
            "    float b1 = floor(c.g * 255.0 + 0.5);\n"
            "    float b2 = floor(c.b * 255.0 + 0.5);\n"
            "    return vec4(b0 * 65536.0 + b1 * 256.0 + b2, 0.0, 0.0, 1.0);\n"
            "}\n");
    }

    if (is_fragment_shader) {
        if (info.has_frag_color) {
            sv_sb_append(&sb, "layout(location = 0) out vec4 sv_FragColor;\n");
        } else if (info.has_dyn_frag_data) {
            sv_sb_append(&sb, "layout(location = 0) out vec4 sv_FragData[4];\n");
        } else if (info.frag_data_mask != 0) {
            for (int k = 0; k < 8; k++) {
                if (info.frag_data_mask & (1u << k)) {
                    char decl[64];
                    snprintf(decl, sizeof(decl), "layout(location = %d) out vec4 sv_FragData_%d;\n", k, k);
                    sv_sb_append(&sb, decl);
                }
            }
        }
    }

    size_t body_offset = sb.len;

    int in_block_comment = 0;
    int in_io_decl = 0;
    const char *cur = p;
    while (*cur) {
        const char *nl = strchr(cur, '\n');
        size_t line_len = nl ? (size_t)(nl - cur) : strlen(cur);
        const char *trim = cur;
        while (trim < cur + line_len && (*trim == ' ' || *trim == '\t')) trim++;
        size_t trim_len = (size_t)((cur + line_len) - trim);

        if (!in_block_comment && trim_len > 0 && trim[0] == '#') {
            if (trim_len >= 8 && memcmp(trim, "#version", 8) == 0) {
                // Dropped: unified header already starts with #version 300 es
            } else if (trim_len >= 10 && memcmp(trim, "#extension", 10) == 0 &&
                       sv_should_strip_extension_line(trim, trim_len)) {
                // Dropped desktop-only / ES1-only extension
            } else if (trim_len >= 7 && memcmp(trim, "#define", 7) == 0 &&
                       (trim_len == 7 || trim[7] == ' ' || trim[7] == '\t')) {
                // Keep `#define <MACRO_NAME>` untouched, translate macro body (e.g. `#define ps_oC0 gl_FragColor`).
                size_t prefix_len = (size_t)((trim + 7) - cur);
                sv_sb_append_n(&sb, cur, prefix_len);
                sv_emit_sanitized_tokens(&sb, cur + prefix_len, line_len - prefix_len,
                                         is_fragment_shader, 1, &info,
                                         &in_block_comment, &in_io_decl, 1);
                if (nl) sv_sb_putc(&sb, '\n');
            } else {
                sv_sb_append_n(&sb, cur, line_len);
                if (nl) sv_sb_putc(&sb, '\n');
            }
        } else if (!in_block_comment && is_fragment_shader && sv_is_fragcoord_layout_redecl(trim, trim_len)) {
            // Dropped desktop `layout(origin_upper_left) in vec4 gl_FragCoord;`
        } else {
            sv_emit_sanitized_tokens(&sb, cur, line_len, is_fragment_shader, 1, &info,
                                     &in_block_comment, &in_io_decl, 0);
            if (nl) sv_sb_putc(&sb, '\n');
        }
        cur = nl ? (nl + 1) : (cur + line_len);
    }

    if (packed_depth_role == 1) {
        sv_sb_insert_before_last_brace(&sb,
            "\t{ float sv_d = max(vTexCoord1.x, 0.25); float sv_z01 = clamp(1.0 - 0.25 / sv_d, 0.0, 0.9999); gl_Position.z = (sv_z01 * 2.0 - 1.0) * gl_Position.w; }\n");
    } else if (packed_depth_role == 2) {
        sv_sb_insert_before_last_brace(&sb,
            "\t{ float sv_v = clamp(floor(sv_FragColor.x + 0.5), 0.0, 16777215.0); float sv_b0 = floor(sv_v * (1.0 / 65536.0)); float sv_rem = sv_v - sv_b0 * 65536.0; float sv_b1 = floor(sv_rem * (1.0 / 256.0)); float sv_b2 = sv_rem - sv_b1 * 256.0; sv_FragColor = vec4(sv_b0 * (1.0 / 255.0), sv_b1 * (1.0 / 255.0), sv_b2 * (1.0 / 255.0), 1.0); }\n");
    } else if (packed_depth_role == 3) {
        sv_sb_replace_from(&sb, body_offset, "texture2D(ps_s1,", "sv_unpack_depth_rgba8(ps_s1,");
    } else if (packed_depth_role == 4) {
        sv_sb_replace_from(&sb, body_offset, "texture2D(ps_s3,", "sv_unpack_depth_rgba8(ps_s3,");
    }

    if (sb.oom) {
        free(sb.data);
        return NULL;
    }
    return sb.data;
}

#ifdef SVMONO_GL_SHIM_TEST
static int g_test_packed_depth_compat = 0;
void sv_gl_set_packed_depth_compat(int enabled) {
    g_test_packed_depth_compat = enabled ? 1 : 0;
}
int sv_gl_has_r32f_rt(void) {
    return g_test_packed_depth_compat ? 0 : 1;
}
static int sv_should_use_packed_depth_glsl(void) {
    return g_test_packed_depth_compat;
}
#endif

#ifndef SVMONO_GL_SHIM_TEST

// ---- iOS OpenGL ES 3.0 runtime state & shims --------------------------------

#define GL_DESKTOP_CLAMP                  0x2900
#define GL_DESKTOP_CLAMP_TO_BORDER        0x812D
#define GL_DESKTOP_TEXTURE_BORDER_COLOR   0x1004
#define GL_DESKTOP_TEXTURE_SWIZZLE_RGBA   0x8E46
#define GL_DESKTOP_BGRA                   0x80E1
#define GL_DESKTOP_ALPHA8                 0x803C
#define GL_DESKTOP_LUMINANCE8             0x8040
#define GL_DESKTOP_SRGB                   0x8C40
#define GL_DESKTOP_SRGB_ALPHA             0x8C42
#define GL_DESKTOP_RGBA16                 0x805B
#define GL_DESKTOP_RG16                   0x822C
#define GL_DESKTOP_RG16UI                 0x823A
#define GL_DESKTOP_RG8I                   0x8237
#define GL_DESKTOP_RGBA8I                 0x8D8E
#define GL_DESKTOP_RGB10_A2UI             0x906F
#define GL_DESKTOP_UNSIGNED_INT_10_10_10_2 0x8036
#define GL_DESKTOP_DEPTH_STENCIL          0x84F9
#define GL_DESKTOP_DEPTH_COMPONENT        0x1902
#define GL_DESKTOP_TEXTURE_LOD_BIAS       0x8501
#define GL_DESKTOP_TEXTURE_WIDTH          0x1000
#define GL_DESKTOP_TEXTURE_HEIGHT         0x1001
#define GL_DESKTOP_TEXTURE_INTERNAL_FMT   0x1003
#define GL_DESKTOP_COMPRESSED_RGB_S3TC_DXT1   0x83F0
#define GL_DESKTOP_COMPRESSED_RGBA_S3TC_DXT1  0x83F1
#define GL_DESKTOP_COMPRESSED_RGBA_S3TC_DXT3  0x83F2
#define GL_DESKTOP_COMPRESSED_RGBA_S3TC_DXT5  0x83F3
#define GL_DESKTOP_BACK                   0x0405
#define GL_DESKTOP_FRONT                  0x0404
#define GL_DESKTOP_FRONT_AND_BACK         0x0408
#define GL_DESKTOP_DEPTH_CLAMP            0x864F
#define GL_DESKTOP_FRAMEBUFFER_SRGB       0x8DB9
#define GL_DESKTOP_MULTISAMPLE            0x809D
#define GL_DESKTOP_ALPHA_TEST             0x0BC0
#define GL_DESKTOP_LINE_SMOOTH            0x0B20
#define GL_DESKTOP_PROGRAM_POINT_SIZE     0x8642
#define GL_DESKTOP_CLIP_DISTANCE0         0x3000
#define GL_DESKTOP_CLIP_DISTANCE7         0x3007
#define GL_DESKTOP_COLOR_DEFAULT          0x1800
#define GL_DESKTOP_DEPTH_DEFAULT          0x1801
#define GL_DESKTOP_STENCIL_DEFAULT        0x1802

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

#define SV_TEX_FLAG_RENDER_TARGET  0x01u
#define SV_TEX_FLAG_DYNAMIC        0x02u
#define SV_TEX_FLAG_NO_COMPRESS    0x04u
#define SV_TEX_FLAG_FLOAT_PROMOTED 0x08u
#define SV_TEX_FLAG_FLOAT32        0x10u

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
    GLenum internalformat;
    uint8_t tex_mode;
    uint8_t tex_scale; // 1 = native pixels, 2/4 = box-downsampled GPU storage (logical WxH preserved)
    uint8_t flags;     // SV_TEX_FLAG_*
    uint16_t update_count;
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
static _Atomic int g_max_samples = 0;
static _Atomic int g_auto_repair_shaders = 1;
static _Atomic int g_shaders_translated = 0;
static _Atomic int g_shaders_repaired = 0;
static _Atomic int g_shaders_failed = 0;
static _Atomic int g_rt_protected_count = 0;
static _Atomic uint32_t g_lossless_font_count = 0;
static _Atomic uint64_t g_live_compressed_bytes = 0;
static _Atomic uint64_t g_live_uncompressed_bytes = 0;

// Hardware float render-target capability probe (lazily initialized on active EAGL GLES 3.0 context).
static int g_float_caps_probed = 0;
static int g_has_float_linear = 0;
static int g_rgba32f_rt_ok = 0;
static int g_rg32f_rt_ok = 0;
static int g_r32f_rt_ok = 0;
static int g_r32f_max_blend_ok = 0;
static int g_force_packed_depth_override = -1; // -1 = auto from hardware probe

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

__attribute__((visibility("default")))
void sv_gl_set_auto_repair_shaders(int enabled) {
    atomic_store(&g_auto_repair_shaders, enabled ? 1 : 0);
}

__attribute__((visibility("default")))
int sv_gl_get_auto_repair_shaders(void) {
    return atomic_load(&g_auto_repair_shaders);
}

__attribute__((visibility("default")))
void sv_gl_get_shader_compat_stats(int *out_translated, int *out_repaired, int *out_failed, int *out_rt_protected) {
    if (out_translated) *out_translated = atomic_load(&g_shaders_translated);
    if (out_repaired) *out_repaired = atomic_load(&g_shaders_repaired);
    if (out_failed) *out_failed = atomic_load(&g_shaders_failed);
    if (out_rt_protected) *out_rt_protected = atomic_load(&g_rt_protected_count);
}

static void ensure_float_rt_caps_probed(void);

__attribute__((visibility("default")))
void sv_gl_set_packed_depth_compat(int enabled) {
    g_force_packed_depth_override = enabled ? 1 : 0;
}

__attribute__((visibility("default")))
int sv_gl_has_r32f_rt(void) {
    ensure_float_rt_caps_probed();
    return (g_r32f_rt_ok && g_r32f_max_blend_ok) ? 1 : 0;
}

static int sv_should_use_packed_depth_glsl(void) {
    if (g_force_packed_depth_override >= 0)
        return g_force_packed_depth_override;
    return sv_gl_has_r32f_rt() ? 0 : 1;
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

static SvTexInfo *tex_table_find_entry(GLuint id) {
    if (!id) return NULL;
    uint32_t slot = id % SV_TEX_SLOTS;
    for (uint32_t i = 0; i < SV_TEX_SLOTS; i++) {
        uint32_t idx = (slot + i) % SV_TEX_SLOTS;
        GLuint cur = g_tex_table[idx].id;
        if (cur == 0)
            return NULL;
        if (cur == id)
            return &g_tex_table[idx];
    }
    return NULL;
}

static void tex_table_set_ex(GLuint id, int w, int h, GLenum fmt, GLenum internalfmt,
                             uint8_t tex_mode, uint8_t tex_scale, uint32_t gpu_bytes,
                             uint8_t add_flags, int reset_updates) {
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
            g_tex_table[idx].internalformat = internalfmt;
            g_tex_table[idx].tex_mode = tex_mode;
            g_tex_table[idx].tex_scale = tex_scale ? tex_scale : 1;
            g_tex_table[idx].flags |= add_flags;
            if (reset_updates)
                g_tex_table[idx].update_count = 0;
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
            g_tex_table[dst].internalformat = internalfmt;
            g_tex_table[dst].tex_mode = tex_mode;
            g_tex_table[dst].tex_scale = tex_scale ? tex_scale : 1;
            g_tex_table[dst].flags = add_flags;
            g_tex_table[dst].update_count = 0;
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
        g_tex_table[first_tombstone].internalformat = internalfmt;
        g_tex_table[first_tombstone].tex_mode = tex_mode;
        g_tex_table[first_tombstone].tex_scale = tex_scale ? tex_scale : 1;
        g_tex_table[first_tombstone].flags = add_flags;
        g_tex_table[first_tombstone].update_count = 0;
        g_tex_table[first_tombstone].gpu_bytes = gpu_bytes;
        vram_account_add(tex_mode, gpu_bytes);
    }
}

static void tex_table_set(GLuint id, int w, int h, GLenum fmt, uint8_t tex_mode, uint8_t tex_scale, uint32_t gpu_bytes) {
    tex_table_set_ex(id, w, h, fmt, fmt, tex_mode, tex_scale, gpu_bytes, 0, 0);
}

static int tex_table_get(GLuint id, int *w, int *h, GLenum *fmt, uint8_t *tex_mode, uint8_t *tex_scale) {
    SvTexInfo *e = tex_table_find_entry(id);
    if (!e) return 0;
    if (w) *w = e->width;
    if (h) *h = e->height;
    if (fmt) *fmt = e->format;
    if (tex_mode) *tex_mode = e->tex_mode;
    if (tex_scale) *tex_scale = e->tex_scale ? e->tex_scale : 1;
    return 1;
}

static void tex_table_add_flags(GLuint id, uint8_t flags) {
    if (!id || !flags) return;
    SvTexInfo *e = tex_table_find_entry(id);
    if (e) {
        e->flags |= flags;
        return;
    }
    // Pre-register flag even before glTexImage2D runs
    tex_table_set_ex(id, 0, 0, GL_RGBA, GL_RGBA8, SV_TEX_MODE_RGBA8, 1, 0, flags, 0);
}

__attribute__((visibility("default")))
void sv_gl_mark_render_target(uint32_t tex_id) {
    if (!tex_id) return;
    SvTexInfo *e = tex_table_find_entry((GLuint)tex_id);
    int newly_marked = (!e || (e->flags & SV_TEX_FLAG_RENDER_TARGET) == 0);
    tex_table_add_flags((GLuint)tex_id, SV_TEX_FLAG_RENDER_TARGET | SV_TEX_FLAG_NO_COMPRESS);
    if (newly_marked)
        atomic_fetch_add(&g_rt_protected_count, 1);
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
            g_tex_table[idx].format = 0;
            g_tex_table[idx].internalformat = 0;
            g_tex_table[idx].tex_mode = SV_TEX_MODE_RGBA8;
            g_tex_table[idx].tex_scale = 1;
            g_tex_table[idx].flags = 0;
            g_tex_table[idx].update_count = 0;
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

// Invalidate depth & stencil attachments on the iOS EAGL default framebuffer right before
// presentRenderbuffer so Apple's TBDR GPU does not flush unused Depth24/Stencil8 tiles to DRAM.
void sv_gl_discard_default_depth_stencil(void) {
    if (g_default_fbo == 0)
        return;
    GLuint prev_draw = g_bound_draw_fbo;
    GLuint prev_read = g_bound_read_fbo;
    int had_shadow = g_fbo_shadow_valid;
    if (!had_shadow || prev_draw != g_default_fbo) {
        glBindFramebuffer(GL_FRAMEBUFFER, g_default_fbo);
        g_bound_draw_fbo = g_default_fbo;
        g_bound_read_fbo = g_default_fbo;
        g_fbo_shadow_valid = 1;
    }
    static const GLenum kDiscardAttachments[2] = { GL_DEPTH_ATTACHMENT, GL_STENCIL_ATTACHMENT };
    glInvalidateFramebuffer(GL_FRAMEBUFFER, 2, kDiscardAttachments);
    if (had_shadow && prev_draw != g_default_fbo) {
        glBindFramebuffer(GL_DRAW_FRAMEBUFFER, prev_draw);
        glBindFramebuffer(GL_READ_FRAMEBUFFER, prev_read);
        g_bound_draw_fbo = prev_draw;
        g_bound_read_fbo = prev_read;
    }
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

static GLuint sv_get_current_bound_tex_2d(void) {
    if (g_active_tex_unit_valid && g_active_tex_unit >= 0 && g_active_tex_unit < 32 &&
        g_bound_tex_2d_valid[g_active_tex_unit]) {
        return g_bound_tex_2d[g_active_tex_unit];
    }
    GLint b = 0;
    glGetIntegerv(GL_TEXTURE_BINDING_2D, &b);
    return (GLuint)b;
}

static void sv_glBindTexture(GLenum target, GLuint texture) {
    if (target == GL_TEXTURE_2D && g_active_tex_unit_valid && g_active_tex_unit >= 0 && g_active_tex_unit < 32) {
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

static _Atomic uint32_t g_gl_err_logged = 0;
static _Thread_local char g_last_gl_op[128] = "";

static inline void sv_trace_gl_op(const char *op, uint32_t a, uint32_t b, uint32_t c) {
    snprintf(g_last_gl_op, sizeof(g_last_gl_op), "%s(0x%X,0x%X,0x%X)", op, a, b, c);
}

static GLenum sv_glGetError(void) {
    GLenum err = glGetError();
    if (err != GL_NO_ERROR) {
        uint32_t n = atomic_fetch_add(&g_gl_err_logged, 1) + 1;
        if (n <= 24) {
            char msg[240];
            snprintf(msg, sizeof(msg), "gl_shim: glGetError() -> 0x%X (#%u, last_shimmed=%s)",
                     (unsigned)err, n, g_last_gl_op[0] ? g_last_gl_op : "none");
            sv_bridge_log_line(msg);
        }
    }
    return err;
}

static int sv_is_desktop_only_enable_cap(GLenum cap) {
    if (cap == GL_DESKTOP_DEPTH_CLAMP ||
        cap == GL_DESKTOP_FRAMEBUFFER_SRGB ||
        cap == GL_DESKTOP_MULTISAMPLE ||
        cap == GL_TEXTURE_2D ||
        cap == GL_DESKTOP_ALPHA_TEST ||
        cap == GL_DESKTOP_LINE_SMOOTH ||
        cap == GL_DESKTOP_PROGRAM_POINT_SIZE)
        return 1;
    if (cap >= GL_DESKTOP_CLIP_DISTANCE0 && cap <= GL_DESKTOP_CLIP_DISTANCE7)
        return 1;
    return 0;
}

static GLint sv_glEnable(GLenum cap) {
    if (sv_is_desktop_only_enable_cap(cap))
        return 0;
    sv_trace_gl_op("glEnable", (uint32_t)cap, 0, 0);
    glEnable(cap);
    return 0;
}

static GLint sv_glDisable(GLenum cap) {
    if (sv_is_desktop_only_enable_cap(cap))
        return 0;
    sv_trace_gl_op("glDisable", (uint32_t)cap, 0, 0);
    glDisable(cap);
    return 0;
}

// NOTE: Do NOT export "glClearDepth" in g_gl_shims!
// MonoGame's GL.ClearDepthDelegate has C# signature `(Single depth)` (float in ARM64 s0) and calls
// LoadFunction("glClearDepth") before falling back to LoadFunction("glClearDepthf"). If a
// `glClearDepth(double)` wrapper is exported, ARM64 reads d0 (0x000000003F800000 ≈ 0.0) instead of
// s0 (1.0f), clearing Depth24 buffers to 0.0 and causing every depth-tested outdoor draw (e.g.
// DynamicShader Perspective Depth Buffer) to fail depth test and render solid black!
// Returning NULL for "glClearDepth" matches real OpenGL ES 3.0 and binds GL.ClearDepth directly to
// native glClearDepthf(GLfloat).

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
    sv_trace_gl_op("glDrawBuffer", (uint32_t)mode, (uint32_t)mapped, 0);
    glDrawBuffers(1, &mapped);
}

static void sv_glDrawBuffers(GLsizei n, const GLenum *bufs) {
    if (n <= 0 || !bufs) return;
    GLenum tmp[16];
    GLsizei count = n > 16 ? 16 : n;
    for (GLsizei i = 0; i < count; i++)
        tmp[i] = remap_fbo_buffer(bufs[i]);
    sv_trace_gl_op("glDrawBuffers", (uint32_t)count, (uint32_t)tmp[0], 0);
    glDrawBuffers(count, tmp);
}

static void sv_glReadBuffer(GLenum mode) {
    GLenum mapped = remap_fbo_buffer(mode);
    sv_trace_gl_op("glReadBuffer", (uint32_t)mode, (uint32_t)mapped, 0);
    glReadBuffer(mapped);
}

static void sv_glBlitFramebuffer(GLint srcX0, GLint srcY0, GLint srcX1, GLint srcY1,
                                 GLint dstX0, GLint dstY0, GLint dstX1, GLint dstY1,
                                 GLbitfield mask, GLenum filter) {
    // OpenGL ES 3.0 requires GL_NEAREST whenever GL_DEPTH_BUFFER_BIT or GL_STENCIL_BUFFER_BIT is blitted.
    if ((mask & (GL_DEPTH_BUFFER_BIT | GL_STENCIL_BUFFER_BIT)) != 0)
        filter = GL_NEAREST;
    sv_trace_gl_op("glBlitFramebuffer", (uint32_t)mask, (uint32_t)filter, 0);
    glBlitFramebuffer(srcX0, srcY0, srcX1, srcY1, dstX0, dstY0, dstX1, dstY1, mask, filter);
}

static void sv_glInvalidateFramebuffer(GLenum target, GLsizei numAttachments, const GLenum *attachments) {
    if (numAttachments <= 0 || !attachments) return;
    GLenum tmp[16];
    GLsizei count = numAttachments > 16 ? 16 : numAttachments;
    for (GLsizei i = 0; i < count; i++) {
        GLenum a = attachments[i];
        if (a == GL_DESKTOP_COLOR_DEFAULT) a = GL_COLOR_ATTACHMENT0;
        else if (a == GL_DESKTOP_DEPTH_DEFAULT) a = GL_DEPTH_ATTACHMENT;
        else if (a == GL_DESKTOP_STENCIL_DEFAULT) a = GL_STENCIL_ATTACHMENT;
        tmp[i] = a;
    }
    sv_trace_gl_op("glInvalidateFramebuffer", (uint32_t)target, (uint32_t)tmp[0], (uint32_t)count);
    glInvalidateFramebuffer(target, count, tmp);
}

static GLint sv_clamp_float32_filter(GLenum target, GLenum pname, GLint param) {
    if (g_has_float_linear || target != GL_TEXTURE_2D)
        return param;
    if (pname != GL_TEXTURE_MIN_FILTER && pname != GL_TEXTURE_MAG_FILTER)
        return param;
    if (param != GL_LINEAR && param != GL_LINEAR_MIPMAP_NEAREST && param != GL_LINEAR_MIPMAP_LINEAR &&
        param != GL_NEAREST_MIPMAP_LINEAR)
        return param;
    GLuint bound = sv_get_current_bound_tex_2d();
    SvTexInfo *e = bound ? tex_table_find_entry(bound) : NULL;
    if (!e || (e->flags & SV_TEX_FLAG_FLOAT32) == 0)
        return param;
    if (param == GL_LINEAR)
        return GL_NEAREST;
    return GL_NEAREST_MIPMAP_NEAREST;
}

static void sv_glTexParameteri(GLenum target, GLenum pname, GLint param) {
    if (pname == GL_DESKTOP_TEXTURE_LOD_BIAS || pname == GL_DESKTOP_TEXTURE_BORDER_COLOR)
        return;
    if ((pname == GL_TEXTURE_WRAP_S || pname == GL_TEXTURE_WRAP_T || pname == GL_TEXTURE_WRAP_R) &&
        (param == GL_DESKTOP_CLAMP || param == GL_DESKTOP_CLAMP_TO_BORDER))
        param = GL_CLAMP_TO_EDGE;
    param = sv_clamp_float32_filter(target, pname, param);
    sv_trace_gl_op("glTexParameteri", (uint32_t)target, (uint32_t)pname, (uint32_t)param);
    glTexParameteri(target, pname, param);
}

static void sv_glTexParameterf(GLenum target, GLenum pname, GLfloat param) {
    if (pname == GL_DESKTOP_TEXTURE_LOD_BIAS || pname == GL_DESKTOP_TEXTURE_BORDER_COLOR)
        return;
    if ((pname == GL_TEXTURE_WRAP_S || pname == GL_TEXTURE_WRAP_T || pname == GL_TEXTURE_WRAP_R) &&
        ((GLint)param == GL_DESKTOP_CLAMP || (GLint)param == GL_DESKTOP_CLAMP_TO_BORDER))
        param = (GLfloat)GL_CLAMP_TO_EDGE;
    if (pname == GL_TEXTURE_MIN_FILTER || pname == GL_TEXTURE_MAG_FILTER)
        param = (GLfloat)sv_clamp_float32_filter(target, pname, (GLint)param);
    sv_trace_gl_op("glTexParameterf", (uint32_t)target, (uint32_t)pname, (uint32_t)(GLint)param);
    glTexParameterf(target, pname, param);
}

static void sv_glTexParameterfv(GLenum target, GLenum pname, const GLfloat *params) {
    if (pname == GL_DESKTOP_TEXTURE_LOD_BIAS || pname == GL_DESKTOP_TEXTURE_BORDER_COLOR)
        return;
    sv_trace_gl_op("glTexParameterfv", (uint32_t)target, (uint32_t)pname, 0);
    glTexParameterfv(target, pname, params);
}

static void sv_glTexParameteriv(GLenum target, GLenum pname, const GLint *params) {
    if (pname == GL_DESKTOP_TEXTURE_LOD_BIAS || pname == GL_DESKTOP_TEXTURE_BORDER_COLOR)
        return;
    if (pname == GL_DESKTOP_TEXTURE_SWIZZLE_RGBA && params) {
        sv_trace_gl_op("glTexParameteriv_swizzle", (uint32_t)target, (uint32_t)params[0], (uint32_t)params[3]);
        glTexParameteri(target, GL_TEXTURE_SWIZZLE_R, params[0]);
        glTexParameteri(target, GL_TEXTURE_SWIZZLE_G, params[1]);
        glTexParameteri(target, GL_TEXTURE_SWIZZLE_B, params[2]);
        glTexParameteri(target, GL_TEXTURE_SWIZZLE_A, params[3]);
        return;
    }
    if (params && (pname == GL_TEXTURE_WRAP_S || pname == GL_TEXTURE_WRAP_T || pname == GL_TEXTURE_WRAP_R) &&
        (*params == GL_DESKTOP_CLAMP || *params == GL_DESKTOP_CLAMP_TO_BORDER)) {
        GLint mapped = GL_CLAMP_TO_EDGE;
        glTexParameteriv(target, pname, &mapped);
        return;
    }
    if (params && (pname == GL_TEXTURE_MIN_FILTER || pname == GL_TEXTURE_MAG_FILTER)) {
        GLint mapped = sv_clamp_float32_filter(target, pname, *params);
        if (mapped != *params) {
            glTexParameteriv(target, pname, &mapped);
            return;
        }
    }
    sv_trace_gl_op("glTexParameteriv", (uint32_t)target, (uint32_t)pname, params ? (uint32_t)*params : 0);
    glTexParameteriv(target, pname, params);
}

static GLenum normalize_renderbuffer_format(GLenum internalformat) {
    if (internalformat == GL_DESKTOP_DEPTH_STENCIL)
        return GL_DEPTH24_STENCIL8;
    if (internalformat == GL_DESKTOP_DEPTH_COMPONENT)
        return GL_DEPTH_COMPONENT24;
    if (internalformat == GL_RGBA || internalformat == GL_DESKTOP_BGRA)
        return GL_RGBA8;
    if (internalformat == GL_RGB)
        return GL_RGB8;
    if (internalformat == GL_DESKTOP_SRGB || internalformat == GL_DESKTOP_SRGB_ALPHA)
        return GL_SRGB8_ALPHA8;
    return internalformat;
}

static int sv_gl_get_max_samples(void) {
    int cached = atomic_load(&g_max_samples);
    if (cached > 0) return cached;
    GLint ms = 4;
    glGetIntegerv(GL_MAX_SAMPLES, &ms);
    if (ms < 1) ms = 1;
    atomic_store(&g_max_samples, (int)ms);
    return (int)ms;
}

static void sv_glRenderbufferStorage(GLenum target, GLenum internalformat, GLsizei width, GLsizei height) {
    glRenderbufferStorage(target, normalize_renderbuffer_format(internalformat), width, height);
}

static void sv_glRenderbufferStorageMultisample(GLenum target, GLsizei samples, GLenum internalformat, GLsizei width, GLsizei height) {
    int max_s = sv_gl_get_max_samples();
    if (samples > max_s) samples = max_s;
    if (samples < 0) samples = 0;
    glRenderbufferStorageMultisample(target, samples, normalize_renderbuffer_format(internalformat), width, height);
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
    GLint prev_draw_i = 0, prev_read_i = 0;
    glGetIntegerv(GL_DRAW_FRAMEBUFFER_BINDING, &prev_draw_i);
    glGetIntegerv(GL_READ_FRAMEBUFFER_BINDING, &prev_read_i);
    GLuint prev_draw = (GLuint)prev_draw_i;
    GLuint prev_read = (GLuint)prev_read_i;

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

// Decompress an ETC2 or downsampled texture back into full logical-resolution lossless GL_RGBA8 in-place.
// Guarantees FBO attachment (RenderTarget2D), glGenerateMipmap, and dynamic per-frame SetData textures
// NEVER fail with GL_FRAMEBUFFER_INCOMPLETE_ATTACHMENT or suffer lossy compression corruption!
static void sv_ensure_texture_uncompressed_rgba8(GLuint texId, uint8_t add_flags) {
    if (!texId) return;
    SvTexInfo *e = tex_table_find_entry(texId);
    if (!e) {
        if (add_flags)
            tex_table_add_flags(texId, add_flags);
        return;
    }
    e->flags |= add_flags;
    if (e->tex_mode == SV_TEX_MODE_RGBA8 && e->tex_scale <= 1)
        return;
    int w = e->width;
    int h = e->height;
    if (w <= 0 || h <= 0)
        return;

    uint8_t *rgba = (uint8_t *)malloc((size_t)w * (size_t)h * 4u);
    if (!rgba)
        return;

    int ok = sv_readback_texture_rgba8(texId, 0, w, h, rgba);
    GLint prev_active = GL_TEXTURE0, prev_tex = 0, prev_unpack = 4, prev_rowlen = 0;
    glGetIntegerv(GL_ACTIVE_TEXTURE, &prev_active);
    glActiveTexture(GL_TEXTURE0);
    glGetIntegerv(GL_TEXTURE_BINDING_2D, &prev_tex);
    glGetIntegerv(GL_UNPACK_ALIGNMENT, &prev_unpack);
    glGetIntegerv(GL_UNPACK_ROW_LENGTH, &prev_rowlen);

    glBindTexture(GL_TEXTURE_2D, texId);
    glPixelStorei(GL_UNPACK_ALIGNMENT, 1);
    glPixelStorei(GL_UNPACK_ROW_LENGTH, 0);
    glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA8, w, h, 0, GL_RGBA, GL_UNSIGNED_BYTE, ok ? rgba : NULL);
    glPixelStorei(GL_UNPACK_ALIGNMENT, prev_unpack);
    glPixelStorei(GL_UNPACK_ROW_LENGTH, prev_rowlen);
    glBindTexture(GL_TEXTURE_2D, (GLuint)prev_tex);
    glActiveTexture((GLenum)prev_active);
    g_active_tex_unit_valid = 0;
    g_bound_tex_2d_valid[0] = 0;

    free(rgba);
    tex_table_set_ex(texId, w, h, GL_RGBA, GL_RGBA8, SV_TEX_MODE_RGBA8, 1,
                     (uint32_t)((size_t)w * (size_t)h * 4u), add_flags | SV_TEX_FLAG_NO_COMPRESS, 0);
}

static int probe_single_fbo_format(GLenum internalfmt, GLenum fmt, GLenum type) {
    GLuint tex = 0;
    glGenTextures(1, &tex);
    glBindTexture(GL_TEXTURE_2D, tex);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    glTexImage2D(GL_TEXTURE_2D, 0, (GLint)internalfmt, 4, 4, 0, fmt, type, NULL);
    GLenum err = glGetError();
    int complete = 0;
    if (err == GL_NO_ERROR) {
        glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, tex, 0);
        complete = (glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE);
        glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, 0, 0);
    }
    glDeleteTextures(1, &tex);
    while (glGetError() != GL_NO_ERROR) {}
    return complete;
}

static int probe_r32f_max_blend(void) {
    if (!ensure_blit_pipeline())
        return -1;
    GLuint tex = 0;
    glGenTextures(1, &tex);
    glBindTexture(GL_TEXTURE_2D, tex);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    glTexImage2D(GL_TEXTURE_2D, 0, GL_R32F, 4, 4, 0, GL_RED, GL_FLOAT, NULL);
    int ok = 0;
    if (glGetError() == GL_NO_ERROR) {
        glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, tex, 0);
        if (glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE) {
            GLint prev_prog = 0, prev_vao = 0, prev_vp[4] = {0}, prev_eq_rgb = GL_FUNC_ADD, prev_eq_a = GL_FUNC_ADD;
            GLboolean prev_blend = glIsEnabled(GL_BLEND);
            GLboolean prev_scissor = glIsEnabled(GL_SCISSOR_TEST);
            GLboolean prev_depth = glIsEnabled(GL_DEPTH_TEST);
            GLboolean prev_stencil = glIsEnabled(GL_STENCIL_TEST);
            GLboolean prev_cull = glIsEnabled(GL_CULL_FACE);
            glGetIntegerv(GL_CURRENT_PROGRAM, &prev_prog);
            glGetIntegerv(GL_VERTEX_ARRAY_BINDING, &prev_vao);
            glGetIntegerv(GL_VIEWPORT, prev_vp);
            glGetIntegerv(GL_BLEND_EQUATION_RGB, &prev_eq_rgb);
            glGetIntegerv(GL_BLEND_EQUATION_ALPHA, &prev_eq_a);

            if (prev_scissor) glDisable(GL_SCISSOR_TEST);
            if (prev_depth) glDisable(GL_DEPTH_TEST);
            if (prev_stencil) glDisable(GL_STENCIL_TEST);
            if (prev_cull) glDisable(GL_CULL_FACE);
            glViewport(0, 0, 4, 4);
            glEnable(GL_BLEND);
            glBlendEquation(GL_MAX);
            glBindTexture(GL_TEXTURE_2D, 0);
            glUseProgram(g_blit_prog);
            glBindVertexArray(g_blit_vao);
            while (glGetError() != GL_NO_ERROR) {}
            glDrawArrays(GL_TRIANGLES, 0, 3);
            ok = (glGetError() == GL_NO_ERROR) ? 1 : 0;

            glBlendEquationSeparate((GLenum)prev_eq_rgb, (GLenum)prev_eq_a);
            if (!prev_blend) glDisable(GL_BLEND);
            if (prev_scissor) glEnable(GL_SCISSOR_TEST);
            if (prev_depth) glEnable(GL_DEPTH_TEST);
            if (prev_stencil) glEnable(GL_STENCIL_TEST);
            if (prev_cull) glEnable(GL_CULL_FACE);
            glViewport(prev_vp[0], prev_vp[1], prev_vp[2], prev_vp[3]);
            glBindVertexArray((GLuint)prev_vao);
            glUseProgram((GLuint)prev_prog);
            g_bound_elem_buf_valid = 0;
            g_attrib_divisor_valid = 0;
        }
        glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, 0, 0);
    }
    glDeleteTextures(1, &tex);
    while (glGetError() != GL_NO_ERROR) {}
    return ok;
}

static void ensure_float_rt_caps_probed(void) {
    if (g_float_caps_probed)
        return;
    g_float_caps_probed = 1;

    // Inspect real GLES 3.0 extensions for 32-bit float filtering, renderability, and blending.
    int has_float_linear = 0, has_cbf = 0, has_cbhf = 0, has_float_blend = 0;
    GLint num = 0;
    glGetIntegerv(GL_NUM_EXTENSIONS, &num);
    for (GLint i = 0; i < num; i++) {
        const char *e = (const char *)glGetStringi(GL_EXTENSIONS, (GLuint)i);
        if (!e) continue;
        if (strcmp(e, "GL_OES_texture_float_linear") == 0) has_float_linear = 1;
        else if (strcmp(e, "GL_EXT_color_buffer_float") == 0) has_cbf = 1;
        else if (strcmp(e, "GL_EXT_color_buffer_half_float") == 0) has_cbhf = 1;
        else if (strcmp(e, "GL_EXT_float_blend") == 0) has_float_blend = 1;
    }
    g_has_float_linear = has_float_linear;
    while (glGetError() != GL_NO_ERROR) {}

    if (!g_readback_fbo)
        glGenFramebuffers(1, &g_readback_fbo);

    GLint prev_tex = 0, prev_draw_i = 0, prev_read_i = 0;
    glGetIntegerv(GL_TEXTURE_BINDING_2D, &prev_tex);
    glGetIntegerv(GL_DRAW_FRAMEBUFFER_BINDING, &prev_draw_i);
    glGetIntegerv(GL_READ_FRAMEBUFFER_BINDING, &prev_read_i);

    glBindFramebuffer(GL_FRAMEBUFFER, g_readback_fbo);
    // CRITICAL: Probe 32F FBO renderability INDEPENDENTLY of OES_texture_float_linear!
    // Shaders like DynamicShader DepthOfField pack 24-bit integer values (> 2,000,000) into
    // point-sampled GL_R32F targets; downgrading R32F -> R16F (max 65,504) overflows to +Inf/NaN!
    // When float_linear==0, sv_glTexImage2D + sv_glTexParameter* clamp 32F filters to GL_NEAREST.
    g_rgba32f_rt_ok = probe_single_fbo_format(GL_RGBA32F, GL_RGBA, GL_FLOAT);
    g_rg32f_rt_ok = probe_single_fbo_format(GL_RG32F, GL_RG, GL_FLOAT);
    g_r32f_rt_ok = probe_single_fbo_format(GL_R32F, GL_RED, GL_FLOAT);
    int r32f_blend_ok = g_r32f_rt_ok ? probe_r32f_max_blend() : 0;
    g_r32f_max_blend_ok = r32f_blend_ok;
    int rgba16f_ok = probe_single_fbo_format(GL_RGBA16F, GL_RGBA, GL_HALF_FLOAT);
    int rg16f_ok = probe_single_fbo_format(GL_RG16F, GL_RG, GL_HALF_FLOAT);
    int r16f_ok = probe_single_fbo_format(GL_R16F, GL_RED, GL_HALF_FLOAT);
    int r8_ok = probe_single_fbo_format(GL_R8, GL_RED, GL_UNSIGNED_BYTE);

    glBindTexture(GL_TEXTURE_2D, (GLuint)prev_tex);
    glBindFramebuffer(GL_DRAW_FRAMEBUFFER, (GLuint)prev_draw_i);
    glBindFramebuffer(GL_READ_FRAMEBUFFER, (GLuint)prev_read_i);
    g_fbo_shadow_valid = 0;
    memset(g_bound_tex_2d_valid, 0, sizeof(g_bound_tex_2d_valid));

    char msg[280];
    snprintf(msg, sizeof(msg),
             "gl_shim: GLES 3.0 RT probe: float_lin=%d ext(cbf=%d,cbhf=%d,fblend=%d) 32F(RGBA=%d,RG=%d,R=%d,blend=%d) 16F(RGBA=%d,RG=%d,R=%d) R8=%d",
             has_float_linear, has_cbf, has_cbhf, has_float_blend,
             g_rgba32f_rt_ok, g_rg32f_rt_ok, g_r32f_rt_ok, r32f_blend_ok,
             rgba16f_ok, rg16f_ok, r16f_ok, r8_ok);
    sv_bridge_log_line(msg);
}

static void sv_glFramebufferTexture2D(GLenum target, GLenum attachment, GLenum textarget, GLuint texture, GLint level) {
    if (texture != 0 && textarget == GL_TEXTURE_2D) {
        SvTexInfo *e = tex_table_find_entry(texture);
        int newly_marked = (!e || (e->flags & SV_TEX_FLAG_RENDER_TARGET) == 0);
        sv_ensure_texture_uncompressed_rgba8(texture, SV_TEX_FLAG_RENDER_TARGET | SV_TEX_FLAG_NO_COMPRESS);
        if (newly_marked)
            atomic_fetch_add(&g_rt_protected_count, 1);
    }
    glFramebufferTexture2D(target, attachment, textarget, texture, level);
}

static void sv_glGenerateMipmap(GLenum target) {
    if (target == GL_TEXTURE_2D) {
        GLuint bound = sv_get_current_bound_tex_2d();
        if (bound)
            sv_ensure_texture_uncompressed_rgba8(bound, SV_TEX_FLAG_NO_COMPRESS);
    }
    glGenerateMipmap(target);
}

static void sv_glGetTexLevelParameteriv(GLenum target, GLint level, GLenum pname, GLint *params) {
    if (!params) return;
    *params = 0;
    if (target != GL_TEXTURE_2D) return;
    GLuint texId = sv_get_current_bound_tex_2d();
    SvTexInfo *e = tex_table_find_entry(texId);
    if (!e) return;
    int lw = e->width >> level; if (lw < 1) lw = 1;
    int lh = e->height >> level; if (lh < 1) lh = 1;
    if (pname == GL_DESKTOP_TEXTURE_WIDTH) *params = lw;
    else if (pname == GL_DESKTOP_TEXTURE_HEIGHT) *params = lh;
    else if (pname == GL_DESKTOP_TEXTURE_INTERNAL_FMT) *params = (GLint)(e->internalformat ? e->internalformat : GL_RGBA8);
}

static void sv_glTexImage2D(GLenum target, GLint level, GLint internalformat,
                            GLsizei width, GLsizei height, GLint border,
                            GLenum format, GLenum type, const void *pixels) {
    if (sv_sdl_is_resigning_active())
        sv_sdl_wait_until_active();

    if (type == 0x8D61u) // GL_HALF_FLOAT_OES -> GLES 3.0 core GL_HALF_FLOAT
        type = GL_HALF_FLOAT;
    if (type == GL_DESKTOP_UNSIGNED_INT_10_10_10_2)
        type = GL_UNSIGNED_INT_2_10_10_10_REV;

    uint8_t *swizzled = NULL;
    uint16_t *norm16_fp16 = NULL;
    const void *upload_ptr = pixels;
    int orig_is_bgra = (format == GL_DESKTOP_BGRA);
    uint8_t target_mode = SV_TEX_MODE_RGBA8;
    uint8_t target_scale = 1;
    uint8_t extra_flags = 0;
    GLuint bound_tex = (target == GL_TEXTURE_2D) ? sv_get_current_bound_tex_2d() : 0;

    if (internalformat == GL_DESKTOP_ALPHA8)
        internalformat = GL_ALPHA;
    else if (internalformat == GL_DESKTOP_LUMINANCE8)
        internalformat = GL_LUMINANCE;
    else if (internalformat == GL_DESKTOP_DEPTH_STENCIL)
        internalformat = GL_DEPTH24_STENCIL8;
    else if (internalformat == GL_DESKTOP_DEPTH_COMPONENT) {
        if (type == GL_UNSIGNED_SHORT) internalformat = GL_DEPTH_COMPONENT16;
        else if (type == GL_FLOAT) internalformat = GL_DEPTH_COMPONENT32F;
        else internalformat = GL_DEPTH_COMPONENT24;
    } else if (internalformat == GL_RED) {
        if (type == GL_HALF_FLOAT) internalformat = GL_R16F;
        else if (type == GL_FLOAT) internalformat = GL_R32F;
        else internalformat = GL_R8;
    } else if (internalformat == GL_RG) {
        if (type == GL_HALF_FLOAT) internalformat = GL_RG16F;
        else if (type == GL_FLOAT) internalformat = GL_RG32F;
        else internalformat = GL_RG8;
    } else if (internalformat == GL_DESKTOP_SRGB || internalformat == GL_DESKTOP_SRGB_ALPHA)
        internalformat = (format == GL_RGB) ? GL_SRGB8 : GL_SRGB8_ALPHA8;
    else if (internalformat == GL_DESKTOP_RGB10_A2UI && format == GL_RGBA)
        internalformat = GL_RGB10_A2;
    else if (internalformat == GL_DESKTOP_RG8I && format == GL_RG)
        internalformat = GL_RG8_SNORM;
    else if (internalformat == GL_DESKTOP_RGBA8I && format == GL_RGBA)
        internalformat = GL_RGBA8_SNORM;

    // Auto-adapt desktop 16-bit normalized formats (GL_RGBA16 / GL_RG16 / MonoGame Rg32 GL_RG16UI)
    // to native GLES 3.0 HalfFloat.
    if (internalformat == GL_DESKTOP_RGBA16 || internalformat == GL_DESKTOP_RG16 ||
        (internalformat == GL_DESKTOP_RG16UI && format == GL_RG)) {
        int comps = (internalformat == GL_DESKTOP_RGBA16) ? 4 : 2;
        internalformat = (comps == 4) ? GL_RGBA16F : GL_RG16F;
        if (type == GL_UNSIGNED_SHORT) {
            type = GL_HALF_FLOAT;
            if (pixels && width > 0 && height > 0) {
                size_t total_elems = (size_t)width * (size_t)height * (size_t)comps;
                norm16_fp16 = (uint16_t *)malloc(total_elems * sizeof(uint16_t));
                if (norm16_fp16) {
                    const uint16_t *src16 = (const uint16_t *)pixels;
                    for (size_t i = 0; i < total_elems; i++)
                        norm16_fp16[i] = sv_f32_to_f16((float)src16[i] * (1.0f / 65535.0f));
                    upload_ptr = norm16_fp16;
                }
            }
        }
        extra_flags |= SV_TEX_FLAG_NO_COMPRESS;
    }

    // Preserve true 32-bit float textures/RTs whenever hardware FBO renderability is supported
    // (critical for packed 24-bit integer-in-float targets like DynamicShader DepthTexture > 2,000,000!).
    // Only downgrade 32F -> 16F if the hardware genuinely fails 32F FBO completeness.
    if (internalformat == GL_RGBA32F || internalformat == GL_RG32F || internalformat == GL_R32F || internalformat == GL_RGB32F) {
        ensure_float_rt_caps_probed();
        if (atomic_load(&g_auto_repair_shaders)) {
            if (internalformat == GL_RGBA32F && !g_rgba32f_rt_ok) {
                internalformat = GL_RGBA16F;
                extra_flags |= SV_TEX_FLAG_FLOAT_PROMOTED | SV_TEX_FLAG_NO_COMPRESS;
            } else if (internalformat == GL_RG32F && !g_rg32f_rt_ok) {
                internalformat = GL_RG16F;
                extra_flags |= SV_TEX_FLAG_FLOAT_PROMOTED | SV_TEX_FLAG_NO_COMPRESS;
            } else if (internalformat == GL_R32F && !g_r32f_rt_ok) {
                internalformat = GL_R16F;
                extra_flags |= SV_TEX_FLAG_FLOAT_PROMOTED | SV_TEX_FLAG_NO_COMPRESS;
            } else {
                extra_flags |= SV_TEX_FLAG_FLOAT32 | SV_TEX_FLAG_NO_COMPRESS;
            }
        } else {
            extra_flags |= SV_TEX_FLAG_FLOAT32 | SV_TEX_FLAG_NO_COMPRESS;
        }
    }

    // Never compress textures flagged as RenderTarget2D, Dynamic, or NoCompress.
    SvTexInfo *existing_info = (target == GL_TEXTURE_2D && bound_tex) ? tex_table_find_entry(bound_tex) : NULL;
    uint8_t cur_flags = existing_info ? existing_info->flags : 0;
    int compress_forbidden = ((cur_flags | extra_flags) & (SV_TEX_FLAG_RENDER_TARGET | SV_TEX_FLAG_DYNAMIC | SV_TEX_FLAG_NO_COMPRESS)) != 0;

    // Adaptive OpenGL ES 3.0 Hardware ETC2 Compression (+ 2x box-downsample for >= 24 MB HD sheets):
    //   * Opaque textures  -> GL_COMPRESSED_RGB8_ETC2      (4 bpp = 87.5% VRAM reduction!)
    //   * Alpha textures   -> GL_COMPRESSED_RGBA8_ETC2_EAC (8 bpp = 75.0% VRAM reduction!)
    //   * Colossal >=24MB  -> 2x downsample + ETC2         (2 bpp effective = 93.75% reduction!)
    // Logical C# (width, height) stay 100% unchanged; OpenGL samples normalized UVs [0..1] seamlessly
    // and GPU shader blit readback restores full logical dimensions on glGetTexImage.
    if (!compress_forbidden && target == GL_TEXTURE_2D && pixels != NULL && width > 0 && height > 0 &&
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

    sv_trace_gl_op("glTexImage2D", (uint32_t)internalformat, (uint32_t)format, (uint32_t)type);
    glTexImage2D(target, level, internalformat, width, height, 0, format, type, upload_ptr);
    // OpenGL ES 3.0 without OES_texture_float_linear marks any 32-bit float texture with GL_LINEAR
    // filtering as INCOMPLETE (sampling solid black!). MonoGame's GenerateGLTextureIfRequired sets
    // GL_LINEAR BEFORE glTexImage2D, so clamp 32F textures to GL_NEAREST right after allocation.
    if (target == GL_TEXTURE_2D && (extra_flags & SV_TEX_FLAG_FLOAT32) != 0 && !g_has_float_linear) {
        glTexParameteri(target, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
        glTexParameteri(target, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    }
    if (swizzled)
        free(swizzled);
    if (norm16_fp16)
        free(norm16_fp16);

    if (target == GL_TEXTURE_2D && level == 0 && bound_tex) {
        uint32_t bpp = 4u;
        if (internalformat == GL_RGBA32F) bpp = 16u;
        else if (internalformat == GL_RGBA16F || internalformat == GL_RG32F) bpp = 8u;
        else if (internalformat == GL_R16F || internalformat == GL_RG8) bpp = 2u;
        else if (internalformat == GL_R8) bpp = 1u;
        uint32_t raw_bytes = (width > 0 && height > 0) ? (uint32_t)((size_t)width * (size_t)height * bpp) : 0;
        tex_table_set_ex(bound_tex, width, height, format, (GLenum)internalformat,
                         SV_TEX_MODE_RGBA8, 1, raw_bytes, extra_flags, 1);
    }
}

static void sv_glTexSubImage2D(GLenum target, GLint level, GLint xoffset, GLint yoffset,
                               GLsizei width, GLsizei height, GLenum format, GLenum type, const void *pixels) {
    if (sv_sdl_is_resigning_active())
        sv_sdl_wait_until_active();

    if (type == 0x8D61u) // GL_HALF_FLOAT_OES -> GLES 3.0 core GL_HALF_FLOAT
        type = GL_HALF_FLOAT;
    if (type == GL_DESKTOP_UNSIGNED_INT_10_10_10_2)
        type = GL_UNSIGNED_INT_2_10_10_10_REV;

    uint8_t *swizzled = NULL;
    const void *upload_ptr = pixels;
    int orig_is_bgra = (format == GL_DESKTOP_BGRA);

    if (target == GL_TEXTURE_2D && pixels != NULL && width > 0 && height > 0 &&
        type == GL_UNSIGNED_BYTE && (format == GL_RGBA || orig_is_bgra)) {
        GLuint bound_tex = sv_get_current_bound_tex_2d();
        SvTexInfo *tinfo = bound_tex ? tex_table_find_entry(bound_tex) : NULL;
        if (tinfo && tinfo->width > 0 && tinfo->height > 0) {
            int tex_w = tinfo->width;
            int tex_h = tinfo->height;
            uint8_t tex_mode = tinfo->tex_mode;
            uint8_t tex_scale = tinfo->tex_scale ? tinfo->tex_scale : 1;
            if (tinfo->update_count < 65535u)
                tinfo->update_count++;

            int is_rt_or_protected = (tinfo->flags & (SV_TEX_FLAG_RENDER_TARGET | SV_TEX_FLAG_DYNAMIC | SV_TEX_FLAG_NO_COMPRESS)) != 0;
            // Repeated full/partial updates at runtime (e.g. dynamic lightmaps, water masks, reflections,
            // minimaps, animated data textures) must stay lossless RGBA8 to avoid corruption & re-encode lag!
            if (level == 0 && tinfo->update_count >= 2 && atomic_load(&g_startup_complete)) {
                tinfo->flags |= SV_TEX_FLAG_DYNAMIC | SV_TEX_FLAG_NO_COMPRESS;
                is_rt_or_protected = 1;
                if (tex_mode == SV_TEX_MODE_ETC2_RGB || tex_mode == SV_TEX_MODE_ETC2_RGBA) {
                    sv_ensure_texture_uncompressed_rgba8(bound_tex, SV_TEX_FLAG_DYNAMIC | SV_TEX_FLAG_NO_COMPRESS);
                    tex_mode = SV_TEX_MODE_RGBA8;
                    tex_scale = 1;
                }
            }

            GLint prev_row_len = 0;
            glGetIntegerv(GL_UNPACK_ROW_LENGTH, &prev_row_len);

            // First-time full-texture SetData upload on an uncompressed static Texture2D -> route to ETC2 compression!
            if (!is_rt_or_protected && tex_mode == SV_TEX_MODE_RGBA8 && level == 0 && tinfo->update_count == 1 &&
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
    GLuint texId = sv_get_current_bound_tex_2d();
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

    GLint prev_draw_i = 0, prev_read_i = 0, prev_pack = 4;
    glGetIntegerv(GL_DRAW_FRAMEBUFFER_BINDING, &prev_draw_i);
    glGetIntegerv(GL_READ_FRAMEBUFFER_BINDING, &prev_read_i);
    GLuint prev_draw = (GLuint)prev_draw_i;
    GLuint prev_read = (GLuint)prev_read_i;
    glGetIntegerv(GL_PACK_ALIGNMENT, &prev_pack);

    glBindFramebuffer(GL_FRAMEBUFFER, g_readback_fbo);
    glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, texId, level);
    int direct_ok = (glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE);
    if (direct_ok) {
        if (type == 0x8D61u) // GL_HALF_FLOAT_OES -> GLES 3.0 core GL_HALF_FLOAT
            type = GL_HALF_FLOAT;
        glPixelStorei(GL_PACK_ALIGNMENT, 1);
        size_t count = (size_t)lw * (size_t)lh;
        while (glGetError() != GL_NO_ERROR) {}

        if (format == GL_RGBA && type == GL_UNSIGNED_BYTE) {
            glReadPixels(0, 0, lw, lh, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
        } else if (format == GL_RGBA && type == GL_HALF_FLOAT) {
            glReadPixels(0, 0, lw, lh, GL_RGBA, GL_HALF_FLOAT, pixels);
            if (glGetError() != GL_NO_ERROR) {
                // Apple GLES 3.0 fallback: read as GL_FLOAT and pack IEEE-754 binary16!
                float *tmp_f = (float *)malloc(count * 4u * sizeof(float));
                if (tmp_f) {
                    glReadPixels(0, 0, lw, lh, GL_RGBA, GL_FLOAT, tmp_f);
                    if (glGetError() == GL_NO_ERROR) {
                        uint16_t *dst16 = (uint16_t *)pixels;
                        for (size_t i = 0; i < count * 4u; i++)
                            dst16[i] = sv_f32_to_f16(tmp_f[i]);
                    } else {
                        uint8_t *tmp8 = (uint8_t *)malloc(count * 4u);
                        if (tmp8) {
                            glReadPixels(0, 0, lw, lh, GL_RGBA, GL_UNSIGNED_BYTE, tmp8);
                            uint16_t *dst16 = (uint16_t *)pixels;
                            for (size_t i = 0; i < count * 4u; i++)
                                dst16[i] = sv_f32_to_f16((float)tmp8[i] * (1.0f / 255.0f));
                            free(tmp8);
                        }
                    }
                    free(tmp_f);
                }
            }
        } else if (format == GL_RGBA && type == GL_FLOAT) {
            glReadPixels(0, 0, lw, lh, GL_RGBA, GL_FLOAT, pixels);
            if (glGetError() != GL_NO_ERROR) {
                uint16_t *tmp16 = (uint16_t *)malloc(count * 4u * sizeof(uint16_t));
                if (tmp16) {
                    glReadPixels(0, 0, lw, lh, GL_RGBA, GL_HALF_FLOAT, tmp16);
                    if (glGetError() == GL_NO_ERROR) {
                        float *dstf = (float *)pixels;
                        for (size_t i = 0; i < count * 4u; i++)
                            dstf[i] = sv_f16_to_f32(tmp16[i]);
                    }
                    free(tmp16);
                }
            }
        } else if ((format == GL_RED || format == GL_RG) && (type == GL_HALF_FLOAT || type == GL_FLOAT)) {
            int comps = (format == GL_RG) ? 2 : 1;
            float *tmp_f = (float *)malloc(count * 4u * sizeof(float));
            if (tmp_f) {
                glReadPixels(0, 0, lw, lh, GL_RGBA, GL_FLOAT, tmp_f);
                if (glGetError() != GL_NO_ERROR) {
                    uint16_t *tmp16 = (uint16_t *)malloc(count * 4u * sizeof(uint16_t));
                    if (tmp16) {
                        glReadPixels(0, 0, lw, lh, GL_RGBA, GL_HALF_FLOAT, tmp16);
                        for (size_t i = 0; i < count * 4u; i++)
                            tmp_f[i] = sv_f16_to_f32(tmp16[i]);
                        free(tmp16);
                    }
                }
                if (type == GL_FLOAT) {
                    float *dst = (float *)pixels;
                    for (size_t i = 0; i < count; i++) {
                        dst[i * comps + 0] = tmp_f[i * 4 + 0];
                        if (comps == 2) dst[i * comps + 1] = tmp_f[i * 4 + 1];
                    }
                } else {
                    uint16_t *dst = (uint16_t *)pixels;
                    for (size_t i = 0; i < count; i++) {
                        dst[i * comps + 0] = sv_f32_to_f16(tmp_f[i * 4 + 0]);
                        if (comps == 2) dst[i * comps + 1] = sv_f32_to_f16(tmp_f[i * 4 + 1]);
                    }
                }
                free(tmp_f);
            }
        } else {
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
                } else if (format == GL_RED && type == GL_UNSIGNED_BYTE) {
                    uint8_t *dst = (uint8_t *)pixels;
                    for (size_t i = 0; i < count; i++)
                        dst[i] = tmp[i * 4 + 0];
                } else if (format == GL_RG && type == GL_UNSIGNED_BYTE) {
                    uint8_t *dst = (uint8_t *)pixels;
                    for (size_t i = 0; i < count; i++) {
                        dst[i * 2 + 0] = tmp[i * 4 + 0];
                        dst[i * 2 + 1] = tmp[i * 4 + 1];
                    }
                } else {
                    memcpy(pixels, tmp, count * 4);
                }
                free(tmp);
            }
        }
        while (glGetError() != GL_NO_ERROR) {}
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

// ---- Self-Healing Shader Compiler & Program Linker --------------------------

#define SV_SHADER_SLOTS 2048
#define SV_PROG_SLOTS   1024

typedef struct {
    GLuint id;
    int is_fragment;
    int compiled_ver; // 300 or 100
    char *orig_src;
} SvShaderRec;

typedef struct {
    GLuint id;
    GLuint shaders[4];
    int count;
} SvProgRec;

static SvShaderRec g_shader_recs[SV_SHADER_SLOTS];
static SvProgRec g_prog_recs[SV_PROG_SLOTS];

static SvShaderRec *shader_rec_find(GLuint id, int create) {
    if (!id) return NULL;
    SvShaderRec *empty = NULL;
    for (int i = 0; i < SV_SHADER_SLOTS; i++) {
        if (g_shader_recs[i].id == id)
            return &g_shader_recs[i];
        if (!empty && g_shader_recs[i].id == 0)
            empty = &g_shader_recs[i];
    }
    if (create && empty) {
        memset(empty, 0, sizeof(*empty));
        empty->id = id;
        return empty;
    }
    return NULL;
}

static SvProgRec *prog_rec_find(GLuint id, int create) {
    if (!id) return NULL;
    SvProgRec *empty = NULL;
    for (int i = 0; i < SV_PROG_SLOTS; i++) {
        if (g_prog_recs[i].id == id)
            return &g_prog_recs[i];
        if (!empty && g_prog_recs[i].id == 0)
            empty = &g_prog_recs[i];
    }
    if (create && empty) {
        memset(empty, 0, sizeof(*empty));
        empty->id = id;
        return empty;
    }
    return NULL;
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
    int is_frag = (stype == GL_FRAGMENT_SHADER);

    int auto_repair = atomic_load(&g_auto_repair_shaders);
    char *sanitized = auto_repair
        ? sv_sanitize_glsl_for_gles(joined, is_frag)
        : sv_sanitize_glsl_for_gles100(joined, is_frag);

    SvShaderRec *rec = shader_rec_find(shader, 1);
    if (rec) {
        free(rec->orig_src);
        rec->orig_src = joined;
        rec->is_fragment = is_frag;
        rec->compiled_ver = (sanitized && strncmp(sanitized, "#version 300 es", 15) == 0) ? 300 : 100;
    } else {
        free(joined);
    }

    if (sanitized) {
        atomic_fetch_add(&g_shaders_translated, 1);
        const GLchar *srcPtr = sanitized;
        glShaderSource(shader, 1, &srcPtr, NULL);
        free(sanitized);
    }
}

static void sv_glCompileShader(GLuint shader) {
    glCompileShader(shader);
    GLint ok = 0;
    glGetShaderiv(shader, GL_COMPILE_STATUS, &ok);
    if (ok == GL_TRUE)
        return;

    char err_log[512] = {0};
    glGetShaderInfoLog(shader, (GLsizei)sizeof(err_log) - 1, NULL, err_log);
    SvShaderRec *rec = shader_rec_find(shader, 0);

    char msg[700];
    snprintf(msg, sizeof(msg), "gl_shim: shader %u (%s ES%d) compile failed: %.420s",
             (unsigned)shader,
             (rec && rec->is_fragment) ? "FS" : "VS",
             rec ? rec->compiled_ver : 0,
             err_log);
    sv_bridge_log_line(msg);

    if (rec && rec->orig_src && atomic_load(&g_auto_repair_shaders)) {
        int alt_ver = (rec->compiled_ver == 300) ? 100 : 300;
        char *alt_src = (alt_ver == 100)
            ? sv_sanitize_glsl_for_gles100(rec->orig_src, rec->is_fragment)
            : sv_sanitize_glsl_for_gles(rec->orig_src, rec->is_fragment);
        if (alt_src) {
            const GLchar *ptr = alt_src;
            glShaderSource(shader, 1, &ptr, NULL);
            free(alt_src);
            glCompileShader(shader);
            GLint ok2 = 0;
            glGetShaderiv(shader, GL_COMPILE_STATUS, &ok2);
            if (ok2 == GL_TRUE) {
                rec->compiled_ver = alt_ver;
                atomic_fetch_add(&g_shaders_repaired, 1);
                snprintf(msg, sizeof(msg), "gl_shim: shader %u (%s) AUTO-REPAIRED via ES%d fallback!",
                         (unsigned)shader, rec->is_fragment ? "FS" : "VS", alt_ver);
                sv_bridge_log_line(msg);
                return;
            }
            char err_log2[384] = {0};
            glGetShaderInfoLog(shader, (GLsizei)sizeof(err_log2) - 1, NULL, err_log2);
            snprintf(msg, sizeof(msg), "gl_shim: shader %u ES%d fallback also failed: %.300s",
                     (unsigned)shader, alt_ver, err_log2);
            sv_bridge_log_line(msg);
        }
    }
    atomic_fetch_add(&g_shaders_failed, 1);
}

static void sv_glDeleteShader(GLuint shader) {
    SvShaderRec *rec = shader_rec_find(shader, 0);
    if (rec) {
        free(rec->orig_src);
        memset(rec, 0, sizeof(*rec));
    }
    glDeleteShader(shader);
}

static void sv_glAttachShader(GLuint program, GLuint shader) {
    SvProgRec *prec = prog_rec_find(program, 1);
    if (prec) {
        int found = 0;
        for (int i = 0; i < prec->count; i++) {
            if (prec->shaders[i] == shader) { found = 1; break; }
        }
        if (!found && prec->count < 4)
            prec->shaders[prec->count++] = shader;
    }
    glAttachShader(program, shader);
}

static void sv_glDetachShader(GLuint program, GLuint shader) {
    SvProgRec *prec = prog_rec_find(program, 0);
    if (prec) {
        for (int i = 0; i < prec->count; i++) {
            if (prec->shaders[i] == shader) {
                prec->shaders[i] = prec->shaders[prec->count - 1];
                prec->count--;
                break;
            }
        }
    }
    glDetachShader(program, shader);
}

static void sv_glDeleteProgram(GLuint program) {
    SvProgRec *prec = prog_rec_find(program, 0);
    if (prec)
        memset(prec, 0, sizeof(*prec));
    glDeleteProgram(program);
}

static void sv_glLinkProgram(GLuint program) {
    SvProgRec *prec = prog_rec_find(program, 0);
    if (prec && prec->count >= 2 && atomic_load(&g_auto_repair_shaders)) {
        int has100 = 0, has300 = 0;
        for (int i = 0; i < prec->count; i++) {
            SvShaderRec *sr = shader_rec_find(prec->shaders[i], 0);
            if (!sr) continue;
            if (sr->compiled_ver == 100) has100 = 1;
            else if (sr->compiled_ver == 300) has300 = 1;
        }
        // Automatically align mismatched VS/FS versions (e.g. ES300 SpriteEffect VS + ES100 fallback FS)
        // so glLinkProgram NEVER fails with version mismatch!
        if (has100 && has300) {
            for (int i = 0; i < prec->count; i++) {
                SvShaderRec *sr = shader_rec_find(prec->shaders[i], 0);
                if (sr && sr->compiled_ver == 300 && sr->orig_src) {
                    char *es100 = sv_sanitize_glsl_for_gles100(sr->orig_src, sr->is_fragment);
                    if (es100) {
                        const GLchar *ptr = es100;
                        glShaderSource(sr->id, 1, &ptr, NULL);
                        free(es100);
                        glCompileShader(sr->id);
                        GLint ok = 0;
                        glGetShaderiv(sr->id, GL_COMPILE_STATUS, &ok);
                        if (ok == GL_TRUE) {
                            sr->compiled_ver = 100;
                            atomic_fetch_add(&g_shaders_repaired, 1);
                            char msg[160];
                            snprintf(msg, sizeof(msg),
                                     "gl_shim: program %u aligned %s shader %u ES300->ES100 for link compatibility",
                                     (unsigned)program, sr->is_fragment ? "FS" : "VS", (unsigned)sr->id);
                            sv_bridge_log_line(msg);
                        }
                    }
                }
            }
        }
    }

    glLinkProgram(program);
    GLint ok = 0;
    glGetProgramiv(program, GL_LINK_STATUS, &ok);
    if (ok != GL_TRUE) {
        char logbuf[512] = {0};
        glGetProgramInfoLog(program, (GLsizei)sizeof(logbuf) - 1, NULL, logbuf);
        char msg[640];
        snprintf(msg, sizeof(msg), "gl_shim: program %u link failed: %.420s", (unsigned)program, logbuf);
        sv_bridge_log_line(msg);
        atomic_fetch_add(&g_shaders_failed, 1);
    }
}

static void sv_glPushDebugGroup(GLenum source, GLuint id, GLsizei length, const GLchar *message) {
    (void)source; (void)id; (void)length; (void)message;
}
static void sv_glPopDebugGroup(void) {}
static void sv_glObjectLabel(GLenum identifier, GLuint name, GLsizei length, const GLchar *label) {
    (void)identifier; (void)name; (void)length; (void)label;
}
static void sv_glDebugMessageCallback(void *cb, const void *userParam) {
    (void)cb; (void)userParam;
}
static void sv_glDebugMessageControl(GLenum source, GLenum type, GLenum severity, GLsizei count, const GLuint *ids, GLboolean enabled) {
    (void)source; (void)type; (void)severity; (void)count; (void)ids; (void)enabled;
}

static const GLubyte *sv_glGetString(GLenum name) {
    if (name == GL_EXTENSIONS) {
        if (!g_cached_extensions) {
            const char *real_ext = (const char *)glGetString(GL_EXTENSIONS);
            const char *extra = " GL_ARB_framebuffer_object GL_EXT_framebuffer_object"
                                " GL_ARB_texture_float GL_ARB_half_float_pixel"
                                " GL_EXT_color_buffer_half_float GL_EXT_color_buffer_float"
                                " GL_OES_texture_half_float_linear GL_OES_texture_float_linear"
                                " GL_EXT_texture_sRGB GL_EXT_framebuffer_sRGB"
                                " GL_EXT_texture_norm16"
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
    { "glAttachShader", (void *)sv_glAttachShader },
    { "glBindBuffer", (void *)sv_glBindBuffer },
    { "glBindFramebuffer", (void *)sv_glBindFramebuffer },
    { "glBindFramebufferEXT", (void *)sv_glBindFramebuffer },
    { "glBindFramebufferOES", (void *)sv_glBindFramebuffer },
    { "glBindTexture", (void *)sv_glBindTexture },
    { "glBindVertexArray", (void *)sv_glBindVertexArray },
    { "glBindVertexArrayOES", (void *)sv_glBindVertexArray },
    { "glBlitFramebuffer", (void *)sv_glBlitFramebuffer },
    { "glBlitFramebufferEXT", (void *)sv_glBlitFramebuffer },
    { "glBlitFramebufferNV", (void *)sv_glBlitFramebuffer },
    // Intentionally omit "glClearDepth" so MonoGame's ClearDepthDelegate(float) binds native glClearDepthf(float).
    { "glClearDepthf", (void *)glClearDepthf },
    { "glCompileShader", (void *)sv_glCompileShader },
    { "glCompressedTexImage2D", (void *)sv_glCompressedTexImage2D },
    { "glCompressedTexSubImage2D", (void *)sv_glCompressedTexSubImage2D },
    { "glDebugMessageCallback", (void *)sv_glDebugMessageCallback },
    { "glDebugMessageControl", (void *)sv_glDebugMessageControl },
    { "glDeleteBuffers", (void *)sv_glDeleteBuffers },
    { "glDeleteFramebuffers", (void *)sv_glDeleteFramebuffers },
    { "glDeleteFramebuffersEXT", (void *)sv_glDeleteFramebuffers },
    { "glDeleteFramebuffersOES", (void *)sv_glDeleteFramebuffers },
    { "glDeleteProgram", (void *)sv_glDeleteProgram },
    { "glDeleteShader", (void *)sv_glDeleteShader },
    { "glDeleteTextures", (void *)sv_glDeleteTextures },
    { "glDepthRange", (void *)sv_glDepthRange },
    { "glDepthRangef", (void *)glDepthRangef },
    { "glDetachShader", (void *)sv_glDetachShader },
    { "glDisable", (void *)sv_glDisable },
    { "glDiscardFramebufferEXT", (void *)sv_glInvalidateFramebuffer },
    { "glDrawBuffer", (void *)sv_glDrawBuffer },
    { "glDrawBuffers", (void *)sv_glDrawBuffers },
    { "glEnable", (void *)sv_glEnable },
    { "glFramebufferTexture2D", (void *)sv_glFramebufferTexture2D },
    { "glFramebufferTexture2DEXT", (void *)sv_glFramebufferTexture2D },
    { "glFramebufferTexture2DOES", (void *)sv_glFramebufferTexture2D },
    { "glGenerateMipmap", (void *)sv_glGenerateMipmap },
    { "glGenerateMipmapEXT", (void *)sv_glGenerateMipmap },
    { "glGenerateMipmapOES", (void *)sv_glGenerateMipmap },
    { "glGetCompressedTexImage", (void *)sv_glGetCompressedTexImage },
    { "glGetError", (void *)sv_glGetError },
    { "glGetIntegerv", (void *)sv_glGetIntegerv },
    { "glGetString", (void *)sv_glGetString },
    { "glGetTexImage", (void *)sv_glGetTexImage },
    { "glGetTexLevelParameteriv", (void *)sv_glGetTexLevelParameteriv },
    { "glInvalidateFramebuffer", (void *)sv_glInvalidateFramebuffer },
    { "glLinkProgram", (void *)sv_glLinkProgram },
    { "glObjectLabel", (void *)sv_glObjectLabel },
    { "glPolygonMode", (void *)sv_glPolygonMode },
    { "glPopDebugGroup", (void *)sv_glPopDebugGroup },
    { "glPushDebugGroup", (void *)sv_glPushDebugGroup },
    { "glReadBuffer", (void *)sv_glReadBuffer },
    { "glRenderbufferStorage", (void *)sv_glRenderbufferStorage },
    { "glRenderbufferStorageEXT", (void *)sv_glRenderbufferStorage },
    { "glRenderbufferStorageOES", (void *)sv_glRenderbufferStorage },
    { "glRenderbufferStorageMultisample", (void *)sv_glRenderbufferStorageMultisample },
    { "glScissor", (void *)sv_glScissor },
    { "glShaderSource", (void *)sv_glShaderSource },
    { "glTexImage2D", (void *)sv_glTexImage2D },
    { "glTexParameterf", (void *)sv_glTexParameterf },
    { "glTexParameterfv", (void *)sv_glTexParameterfv },
    { "glTexParameteri", (void *)sv_glTexParameteri },
    { "glTexParameteriv", (void *)sv_glTexParameteriv },
    { "glTexSubImage2D", (void *)sv_glTexSubImage2D },
    { "glVertexAttribDivisor", (void *)sv_glVertexAttribDivisor },
    { "glVertexAttribDivisorARB", (void *)sv_glVertexAttribDivisor },
    { "glVertexAttribDivisorEXT", (void *)sv_glVertexAttribDivisor },
};

void *sv_gl_get_proc_address(const char *proc_name) {
    if (!proc_name)
        return NULL;
    // Never resolve desktop glClearDepth(double): MonoGame's ClearDepthDelegate passes float (s0)
    // and falls back to glClearDepthf(GLfloat) whenever glClearDepth returns NULL.
    if (strcmp(proc_name, "glClearDepth") == 0)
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
