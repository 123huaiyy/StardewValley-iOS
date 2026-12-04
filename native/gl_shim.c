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
#include <dlfcn.h>
#include <OpenGLES/ES3/gl.h>
#include <OpenGLES/ES3/glext.h>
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

// ---- Desktop GLSL -> OpenGL ES GLSL sanitizer -------------------------------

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

    // Already valid GLSL ES (100 or 300 es): ensure fragment shader has precision.
    if (is_already_es || (version_num == 100 && has_precision)) {
        if (is_fragment_shader && !has_precision) {
            const char *hdr = (version_num >= 300)
                ? "#version 300 es\nprecision highp float;\nprecision highp int;\n"
                : "#version 100\nprecision mediump float;\nprecision mediump int;\n";
            size_t out_len = strlen(hdr) + strlen(body) + 1;
            char *out = (char *)malloc(out_len);
            if (!out) return NULL;
            snprintf(out, out_len, "%s%s", hdr, body);
            return out;
        }
        return strdup(src);
    }

    // No #version directive (MonoGame built-in & ShadowRemove shaders): keep GLSL ES 1.00.
    if (version_num == 0) {
        if (has_precision || !is_fragment_shader)
            return strdup(src);
        const char *hdr = "#ifdef GL_ES\nprecision mediump float;\nprecision mediump int;\n#endif\n";
        size_t out_len = strlen(hdr) + strlen(src) + 1;
        char *out = (char *)malloc(out_len);
        if (!out) return NULL;
        snprintf(out, out_len, "%s%s", hdr, src);
        return out;
    }

    // Desktop GLSL 110 / 120 -> GLSL ES 1.00 (no #version needed, just precision).
    if (version_num <= 120) {
        const char *hdr = has_precision
            ? ""
            : "#ifdef GL_ES\nprecision mediump float;\nprecision mediump int;\n#endif\n";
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

static GLuint g_default_fbo = 0;
static GLuint g_resolve_fbo = 0;
static GLuint g_bound_draw_fbo = 0;
static GLuint g_bound_read_fbo = 0;
static GLuint g_readback_fbo = 0;
static GLuint g_bound_tex_2d[32] = {0};
static int g_active_tex_unit = 0;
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
    uint8_t is_rgba4;
} SvTexInfo;

#define SV_TEX_SLOTS 65536
static SvTexInfo g_tex_table[SV_TEX_SLOTS];
static uint64_t g_vram_saved_bytes = 0;
static uint64_t g_vram_last_logged_mb = 0;
static uint32_t g_vram_compressed_count = 0;

static void tex_table_set(GLuint id, int w, int h, GLenum fmt, uint8_t is_rgba4) {
    if (!id) return;
    uint32_t slot = id % SV_TEX_SLOTS;
    uint32_t first_tombstone = SV_TEX_SLOTS;
    for (uint32_t i = 0; i < SV_TEX_SLOTS; i++) {
        uint32_t idx = (slot + i) % SV_TEX_SLOTS;
        GLuint cur = g_tex_table[idx].id;
        if (cur == id) {
            g_tex_table[idx].width = w;
            g_tex_table[idx].height = h;
            g_tex_table[idx].format = fmt;
            g_tex_table[idx].is_rgba4 = is_rgba4;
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
            g_tex_table[dst].is_rgba4 = is_rgba4;
            return;
        }
    }
    if (first_tombstone != SV_TEX_SLOTS) {
        g_tex_table[first_tombstone].id = id;
        g_tex_table[first_tombstone].width = w;
        g_tex_table[first_tombstone].height = h;
        g_tex_table[first_tombstone].format = fmt;
        g_tex_table[first_tombstone].is_rgba4 = is_rgba4;
    }
}

static int tex_table_get(GLuint id, int *w, int *h, GLenum *fmt, uint8_t *is_rgba4) {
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
            if (is_rgba4) *is_rgba4 = g_tex_table[idx].is_rgba4;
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
            g_tex_table[idx].id = 0xFFFFFFFFu; // tombstone (reused by tex_table_set)
            g_tex_table[idx].width = 0;
            g_tex_table[idx].height = 0;
            g_tex_table[idx].is_rgba4 = 0;
            return;
        }
    }
}

void sv_gl_set_default_fbo(uint32_t fbo, uint32_t resolve_fbo) {
    g_default_fbo = (GLuint)fbo;
    g_resolve_fbo = (GLuint)resolve_fbo;
    g_bound_draw_fbo = g_default_fbo;
    g_bound_read_fbo = g_default_fbo;
}

void sv_gl_set_drawable_size(int width, int height) {
    if (width > 0 && height > 0) {
        g_drawable_w = width;
        g_drawable_h = height;
    }
}

static void sv_glActiveTexture(GLenum texture) {
    int unit = (int)(texture - GL_TEXTURE0);
    if (unit >= 0 && unit < 32)
        g_active_tex_unit = unit;
    glActiveTexture(texture);
}

static void sv_glBindTexture(GLenum target, GLuint texture) {
    if (target == GL_TEXTURE_2D && g_active_tex_unit >= 0 && g_active_tex_unit < 32)
        g_bound_tex_2d[g_active_tex_unit] = texture;
    glBindTexture(target, texture);
}

static void sv_glDeleteTextures(GLsizei n, const GLuint *textures) {
    if (textures) {
        for (GLsizei i = 0; i < n; i++) {
            tex_table_remove(textures[i]);
            for (int u = 0; u < 32; u++) {
                if (g_bound_tex_2d[u] == textures[i])
                    g_bound_tex_2d[u] = 0;
            }
        }
    }
    glDeleteTextures(n, textures);
}

static void sv_glBindFramebuffer(GLenum target, GLuint framebuffer) {
    GLuint actual = (framebuffer == 0) ? g_default_fbo : framebuffer;
    if (target == GL_FRAMEBUFFER) {
        g_bound_draw_fbo = actual;
        g_bound_read_fbo = actual;
    } else if (target == GL_DRAW_FRAMEBUFFER) {
        g_bound_draw_fbo = actual;
    } else if (target == GL_READ_FRAMEBUFFER) {
        g_bound_read_fbo = actual;
    }
    glBindFramebuffer(target, actual);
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

static void sv_glTexImage2D(GLenum target, GLint level, GLint internalformat,
                            GLsizei width, GLsizei height, GLint border,
                            GLenum format, GLenum type, const void *pixels) {
    if (sv_sdl_is_resigning_active())
        sv_sdl_wait_until_active();

    uint8_t *swizzled = NULL;
    const void *upload_ptr = pixels;
    int orig_is_bgra = (format == GL_DESKTOP_BGRA);
    uint8_t use_rgba4 = 0;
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

    // Adaptive 16-bit GL_RGBA4 compression (50% GPU VRAM reduction) for giant/HD mod textures!
    // Keeps Title Screen / vanilla UI textures (loaded while avail >= 4500 MB) in lossless RGBA8,
    // preserves exact pixel (width, height), never touches RenderTarget2D (pixels == NULL) or
    // small textures (< 1 MB), and scales threshold down smoothly as available iOS RAM tightens.
    if (target == GL_TEXTURE_2D && pixels != NULL && width > 0 && height > 0 &&
        type == GL_UNSIGNED_BYTE && (format == GL_RGBA || orig_is_bgra) &&
        (internalformat == GL_RGBA || internalformat == GL_RGBA8 || internalformat == GL_DESKTOP_BGRA)) {
        GLint row_len = 0;
        glGetIntegerv(GL_UNPACK_ROW_LENGTH, &row_len);
        if (row_len == 0) {
            if (level == 0) {
                size_t rgba8_bytes = (size_t)width * (size_t)height * 4;
                int avail_mb = sv_bridge_get_available_memory_mb();
                if (rgba8_bytes >= (16u * 1024u * 1024u) ||
                    (rgba8_bytes >= (4u * 1024u * 1024u) && avail_mb > 0 && avail_mb < 4500) ||
                    (rgba8_bytes >= (2u * 1024u * 1024u) && avail_mb > 0 && avail_mb < 3800) ||
                    (rgba8_bytes >= (1u * 1024u * 1024u) && avail_mb > 0 && avail_mb < 2800)) {
                    use_rgba4 = 1;
                }
            } else if (bound_tex) {
                uint8_t base_rgba4 = 0;
                if (tex_table_get(bound_tex, NULL, NULL, NULL, &base_rgba4) && base_rgba4)
                    use_rgba4 = 1;
            }
        }
    }

    if (use_rgba4) {
        size_t px = (size_t)width * (size_t)height;
        uint16_t *packed = (uint16_t *)malloc(px * sizeof(uint16_t));
        if (packed) {
            sv_rgba8_to_rgba4444_dither((const uint8_t *)pixels, width, height, 0, 0, orig_is_bgra, packed);
            GLint prev_unpack = 4;
            glGetIntegerv(GL_UNPACK_ALIGNMENT, &prev_unpack);
            if (prev_unpack != 1)
                glPixelStorei(GL_UNPACK_ALIGNMENT, 1);
            glTexImage2D(target, level, GL_RGBA4, width, height, 0, GL_RGBA, GL_UNSIGNED_SHORT_4_4_4_4, packed);
            if (prev_unpack != 1)
                glPixelStorei(GL_UNPACK_ALIGNMENT, prev_unpack);
            free(packed);
            if (level == 0) {
                if (bound_tex)
                    tex_table_set(bound_tex, width, height, GL_RGBA, 1);
                g_vram_saved_bytes += px * 2;
                g_vram_compressed_count++;
                uint64_t saved_mb = g_vram_saved_bytes >> 20;
                if (saved_mb >= g_vram_last_logged_mb + 64 || g_vram_compressed_count == 1) {
                    g_vram_last_logged_mb = saved_mb;
                    char msg[160];
                    snprintf(msg, sizeof(msg),
                             "gl_shim: RGBA4 auto-compressed %u giant textures (saved ~%llu MB VRAM, latest %dx%d)",
                             g_vram_compressed_count, (unsigned long long)saved_mb, (int)width, (int)height);
                    sv_bridge_log_line(msg);
                }
            }
            return;
        }
        use_rgba4 = 0;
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
        tex_table_set(bound_tex, width, height, format, 0);
    }
}

static void sv_glTexSubImage2D(GLenum target, GLint level, GLint xoffset, GLint yoffset,
                               GLsizei width, GLsizei height, GLenum format, GLenum type, const void *pixels) {
    if (sv_sdl_is_resigning_active())
        sv_sdl_wait_until_active();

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
        uint8_t is_rgba4 = 0;
        if (bound_tex && tex_table_get(bound_tex, NULL, NULL, NULL, &is_rgba4) && is_rgba4) {
            size_t px = (size_t)width * (size_t)height;
            uint16_t *packed = (uint16_t *)malloc(px * sizeof(uint16_t));
            if (packed) {
                GLint prev_unpack = 4;
                GLint prev_row_len = 0;
                glGetIntegerv(GL_UNPACK_ALIGNMENT, &prev_unpack);
                glGetIntegerv(GL_UNPACK_ROW_LENGTH, &prev_row_len);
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
        tex_table_set(g_bound_tex_2d[g_active_tex_unit], width, height, GL_RGBA, 0);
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

// Emulate desktop glGetTexImage via a temporary FBO + glReadPixels on OpenGL ES 3.0.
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
    if (!tex_table_get(texId, &w, &h, &fmt, NULL) || w <= 0 || h <= 0)
        return;
    int lw = w >> level;
    int lh = h >> level;
    if (lw < 1) lw = 1;
    if (lh < 1) lh = 1;

    if (!g_readback_fbo)
        glGenFramebuffers(1, &g_readback_fbo);

    GLuint prev_draw = g_bound_draw_fbo;
    GLuint prev_read = g_bound_read_fbo;
    GLint prev_pack = 4;
    glGetIntegerv(GL_PACK_ALIGNMENT, &prev_pack);

    glBindFramebuffer(GL_FRAMEBUFFER, g_readback_fbo);
    glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, texId, level);
    if (glCheckFramebufferStatus(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE) {
        glPixelStorei(GL_PACK_ALIGNMENT, 1);
        if (format == GL_RGBA && type == GL_UNSIGNED_BYTE) {
            glReadPixels(0, 0, lw, lh, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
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
    { "glBindFramebuffer", (void *)sv_glBindFramebuffer },
    { "glBindFramebufferEXT", (void *)sv_glBindFramebuffer },
    { "glBindFramebufferOES", (void *)sv_glBindFramebuffer },
    { "glBindTexture", (void *)sv_glBindTexture },
    { "glClearDepth", (void *)sv_glClearDepth },
    { "glClearDepthf", (void *)glClearDepthf },
    { "glCompressedTexImage2D", (void *)sv_glCompressedTexImage2D },
    { "glCompressedTexSubImage2D", (void *)sv_glCompressedTexSubImage2D },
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
    { "glShaderSource", (void *)sv_glShaderSource },
    { "glTexImage2D", (void *)sv_glTexImage2D },
    { "glTexParameterf", (void *)sv_glTexParameterf },
    { "glTexParameteri", (void *)sv_glTexParameteri },
    { "glTexSubImage2D", (void *)sv_glTexSubImage2D },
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
