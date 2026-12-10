// Desktop C unit tests for native/gl_shim.c (DXT1/DXT3/DXT5 software decoders & GLSL->GLES sanitizer).
#include "gl_shim.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static int failures = 0;

static void check(int cond, const char *msg) {
    if (!cond) {
        fprintf(stderr, "FAIL: %s\n", msg);
        failures++;
    } else {
        printf("PASS: %s\n", msg);
    }
}

static int ref_clamp255(int v) {
    if (v < 0) return 0;
    if (v > 255) return 255;
    return v;
}

static uint64_t ref_read_be64(const uint8_t b[8]) {
    return ((uint64_t)b[0] << 56) | ((uint64_t)b[1] << 48) | ((uint64_t)b[2] << 40) | ((uint64_t)b[3] << 32) |
           ((uint64_t)b[4] << 24) | ((uint64_t)b[5] << 16) | ((uint64_t)b[6] <<  8) | ((uint64_t)b[7]);
}

// Reference Khronos OpenGL ES 3.0 Spec Appendix C ETC2 RGB + EAC Alpha decoder for bit-exact verification.
static void ref_decode_etc2_block(const uint8_t *blk, int with_alpha, uint8_t out_rgba[4][4][4]) {
    static const int kEtcMod[8][4] = {
        { 2, 8, -2, -8 }, { 5, 17, -5, -17 }, { 9, 29, -9, -29 }, { 13, 42, -13, -42 },
        { 18, 60, -18, -60 }, { 24, 80, -24, -80 }, { 33, 106, -33, -106 }, { 47, 183, -47, -183 },
    };
    static const int kEacMod[16][8] = {
        { -3, -6, -9, -15, 2, 5, 8, 14 }, { -3, -7, -10, -13, 2, 6, 9, 12 },
        { -2, -5, -8, -13, 1, 4, 7, 12 }, { -2, -4, -6, -13, 1, 3, 5, 12 },
        { -3, -6, -8, -12, 2, 5, 7, 11 }, { -3, -7, -9, -11, 2, 6, 8, 10 },
        { -4, -7, -8, -11, 3, 6, 7, 10 }, { -3, -5, -8, -11, 2, 4, 7, 10 },
        { -2, -6, -8, -10, 1, 5, 7, 9 },  { -2, -5, -8, -10, 1, 4, 7, 9 },
        { -2, -4, -8, -10, 1, 3, 7, 9 },  { -2, -5, -7, -10, 1, 4, 6, 9 },
        { -3, -4, -7, -10, 2, 3, 6, 9 },  { -1, -2, -3, -10, 0, 1, 2, 9 },
        { -4, -6, -8, -9,  3, 5, 7, 8 },  { -3, -5, -7, -9,  2, 4, 6, 8 },
    };

    const uint8_t *rgb_blk = blk;
    if (with_alpha) {
        uint64_t aw = ref_read_be64(blk);
        int base = (int)((aw >> 56) & 0xFF);
        int mult = (int)((aw >> 52) & 0xF);
        int tbl  = (int)((aw >> 48) & 0xF);
        for (int px = 0; px < 4; px++) {
            for (int py = 0; py < 4; py++) {
                int i = px * 4 + py;
                int idx = (int)((aw >> (45 - 3 * i)) & 7);
                out_rgba[py][px][3] = (uint8_t)ref_clamp255(base + kEacMod[tbl][idx] * mult);
            }
        }
        rgb_blk = blk + 8;
    } else {
        for (int py = 0; py < 4; py++)
            for (int px = 0; px < 4; px++)
                out_rgba[py][px][3] = 255;
    }

    uint64_t rw = ref_read_be64(rgb_blk);
    int diff = (int)((rw >> 33) & 1);
    int flip = (int)((rw >> 32) & 1);
    int cw1  = (int)((rw >> 37) & 7);
    int cw2  = (int)((rw >> 34) & 7);
    int br[2], bg[2], bb[2];

    if (diff) {
        int r1 = (int)((rw >> 59) & 31);
        int dr = (int)((rw >> 56) & 7); if (dr >= 4) dr -= 8;
        int g1 = (int)((rw >> 51) & 31);
        int dg = (int)((rw >> 48) & 7); if (dg >= 4) dg -= 8;
        int b1 = (int)((rw >> 43) & 31);
        int db = (int)((rw >> 40) & 7); if (db >= 4) db -= 8;
        int r2 = r1 + dr, g2 = g1 + dg, b2 = b1 + db;
        // Verify encoder NEVER accidentally overflows into ETC2 T/H/Planar mode!
        check(r2 >= 0 && r2 <= 31 && g2 >= 0 && g2 <= 31 && b2 >= 0 && b2 <= 31,
              "ETC2 differential block stays strictly in valid [0..31] range");
        br[0] = (r1 << 3) | (r1 >> 2); bg[0] = (g1 << 3) | (g1 >> 2); bb[0] = (b1 << 3) | (b1 >> 2);
        br[1] = (r2 << 3) | (r2 >> 2); bg[1] = (g2 << 3) | (g2 >> 2); bb[1] = (b2 << 3) | (b2 >> 2);
    } else {
        int r1 = (int)((rw >> 60) & 15), r2 = (int)((rw >> 56) & 15);
        int g1 = (int)((rw >> 52) & 15), g2 = (int)((rw >> 48) & 15);
        int b1 = (int)((rw >> 44) & 15), b2 = (int)((rw >> 40) & 15);
        br[0] = (r1 << 4) | r1; bg[0] = (g1 << 4) | g1; bb[0] = (b1 << 4) | b1;
        br[1] = (r2 << 4) | r2; bg[1] = (g2 << 4) | g2; bb[1] = (b2 << 4) | b2;
    }

    for (int px = 0; px < 4; px++) {
        for (int py = 0; py < 4; py++) {
            int i = px * 4 + py;
            int msb = (int)((rw >> (16 + i)) & 1);
            int lsb = (int)((rw >> i) & 1);
            int sub = flip ? (py >= 2) : (px >= 2);
            int m = kEtcMod[sub ? cw2 : cw1][(msb << 1) | lsb];
            out_rgba[py][px][0] = (uint8_t)ref_clamp255(br[sub] + m);
            out_rgba[py][px][1] = (uint8_t)ref_clamp255(bg[sub] + m);
            out_rgba[py][px][2] = (uint8_t)ref_clamp255(bb[sub] + m);
        }
    }
}

int main(void) {
    // 1. DXT1 solid red block: c0 = 0xF800 (red), c1 = 0x001F (blue), all indices = 0 (c0)
    uint8_t dxt1[8] = { 0x00, 0xF8, 0x1F, 0x00, 0x00, 0x00, 0x00, 0x00 };
    uint8_t rgba[4 * 4 * 4];
    memset(rgba, 0, sizeof(rgba));
    sv_dxt1_decode_rgba(dxt1, 4, 4, rgba);
    check(rgba[0] == 255 && rgba[1] == 0 && rgba[2] == 0 && rgba[3] == 255, "DXT1 solid red pixel decoded accurately");
    check(rgba[60] == 255 && rgba[61] == 0 && rgba[62] == 0 && rgba[63] == 255, "DXT1 last pixel (3,3) decoded accurately");

    // 2. DXT3 explicit alpha = 0x88 (~136) + green block (0x07E0)
    uint8_t dxt3[16] = {
        0x88, 0x88, 0x88, 0x88, 0x88, 0x88, 0x88, 0x88,
        0xE0, 0x07, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
    };
    memset(rgba, 0, sizeof(rgba));
    sv_dxt3_decode_rgba(dxt3, 4, 4, rgba);
    check(rgba[0] == 0 && rgba[1] == 255 && rgba[2] == 0 && rgba[3] == 0x88, "DXT3 green + 4-bit alpha decoded accurately");

    // 3. DXT5 interpolated alpha (a0=200, a1=100, all indices=0 -> alpha=200) + blue (0x001F)
    uint8_t dxt5[16] = {
        200, 100, 0, 0, 0, 0, 0, 0,
        0x1F, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
    };
    memset(rgba, 0, sizeof(rgba));
    sv_dxt5_decode_rgba(dxt5, 4, 4, rgba);
    check(rgba[0] == 0 && rgba[1] == 0 && rgba[2] == 255 && rgba[3] == 200, "DXT5 blue + interpolated alpha decoded accurately");

    // 4. Unified GLSL ES 3.00 translator: MonoGame built-in SpriteEffect FS & VS -> #version 300 es
    //    (attribute->in, varying->out/in, gl_FragColor->sv_FragColor, mediump float & int -> highp)
    const char *mg_frag =
        "#ifdef GL_ES\n"
        "precision mediump float;\n"
        "precision mediump int;\n"
        "#endif\n"
        "uniform sampler2D ps_s0;\n"
        "varying mediump vec4 vFrontColor;\n"
        "varying vec4 vTexCoord0;\n"
        "#define ps_oC0 gl_FragColor\n"
        "void main() { ps_oC0 = texture2D(ps_s0, vTexCoord0.xy) * vFrontColor; }\n";
    char *s1 = sv_sanitize_glsl_for_gles(mg_frag, 1);
    check(s1 != NULL &&
          strncmp(s1, "#version 300 es\n", 16) == 0 &&
          strstr(s1, "precision highp float;") != NULL &&
          strstr(s1, "precision highp int;") != NULL &&
          strstr(s1, "precision mediump float;") == NULL &&
          strstr(s1, "precision mediump int;") == NULL &&
          strstr(s1, "layout(location = 0) out vec4 sv_FragColor;") != NULL &&
          strstr(s1, "in vec4 vFrontColor;") != NULL &&
          strstr(s1, "in vec4 vTexCoord0;") != NULL &&
          strstr(s1, "#define ps_oC0 sv_FragColor") != NULL &&
          strstr(s1, "gl_FragColor") == NULL,
          "MonoGame SpriteEffect FS unified to #version 300 es (highp float/int, in varyings, sv_FragColor)");
    free(s1);

    const char *mg_vert =
        "#ifdef GL_ES\nprecision mediump float;\n#endif\n"
        "attribute vec4 vs_v0;\n"
        "varying vec4 vTexCoord0;\n"
        "void main() { vTexCoord0 = vs_v0; gl_Position = vs_v0; }\n";
    char *s1v = sv_sanitize_glsl_for_gles(mg_vert, 0);
    check(s1v != NULL &&
          strncmp(s1v, "#version 300 es\n", 16) == 0 &&
          strstr(s1v, "in vec4 vs_v0;") != NULL &&
          strstr(s1v, "out vec4 vTexCoord0;") != NULL &&
          strstr(s1v, "precision mediump float;") == NULL &&
          strstr(s1v, "sv_FragColor") == NULL,
          "MonoGame SpriteEffect VS unified to #version 300 es (attribute->in, varying->out, no FragColor)");
    free(s1v);

    // 5. Desktop GLSL 120 / ps_3_0 lighting & Radiance shader:
    //    strips #version 120 & #extension GL_ARB_*, strips noperspective, renames ES3 reserved word `sample`,
    //    maps texture2DLod + MRT gl_FragData[0..1] -> layout(location=0/1) out vec4 sv_FragData_0/1!
    const char *rad_mrt =
        "#version 120\n"
        "#extension GL_ARB_shader_texture_lod : enable\n"
        "#extension GL_EXT_draw_buffers : require\n"
        "uniform sampler2D ps_s0;\n"
        "uniform int steps;\n"
        "noperspective varying vec2 v_uv;\n"
        "#define ps_oC0 gl_FragData[0]\n"
        "#define ps_oC1 gl_FragData[1]\n"
        "void main() {\n"
        "  vec4 sample = vec4(0.0);\n"
        "  for (int i = 0; i < steps; i++) { sample += texture2DLod(ps_s0, v_uv, float(i)); }\n"
        "  ps_oC0 = sample;\n"
        "  ps_oC1 = vec4(dFdx(v_uv.x), dFdy(v_uv.y), 0.0, 1.0);\n"
        "}\n";
    char *s2 = sv_sanitize_glsl_for_gles(rad_mrt, 1);
    check(s2 != NULL &&
          strncmp(s2, "#version 300 es\n", 16) == 0 &&
          strstr(s2, "#version 120") == NULL &&
          strstr(s2, "GL_ARB_shader_texture_lod") == NULL &&
          strstr(s2, "GL_EXT_draw_buffers") == NULL &&
          strstr(s2, "noperspective") == NULL &&
          strstr(s2, "in vec2 v_uv;") != NULL &&
          strstr(s2, "layout(location = 0) out vec4 sv_FragData_0;") != NULL &&
          strstr(s2, "layout(location = 1) out vec4 sv_FragData_1;") != NULL &&
          strstr(s2, "#define ps_oC0 sv_FragData_0") != NULL &&
          strstr(s2, "#define ps_oC1 sv_FragData_1") != NULL &&
          strstr(s2, "vec4 sv_id_sample = vec4(0.0);") != NULL &&
          strstr(s2, "ps_oC0 = sv_id_sample;") != NULL &&
          strstr(s2, "#define texture2DLod textureLod") != NULL,
          "Desktop ps_3_0 / Radiance MRT shader cleanly translated to #version 300 es with reserved-word safety");
    free(s2);

    // 6. Desktop #version 330 core with explicit out vec4 + layout(origin_upper_left) gl_FragCoord
    const char *desk330 =
        "#version 330 core\n"
        "layout(origin_upper_left) in vec4 gl_FragCoord;\n"
        "out vec4 fragColor;\n"
        "void main() { fragColor = vec4(1.0); }\n";
    char *s3 = sv_sanitize_glsl_for_gles(desk330, 1);
    check(s3 != NULL &&
          strncmp(s3, "#version 300 es\n", 16) == 0 &&
          strstr(s3, "origin_upper_left") == NULL &&
          strstr(s3, "sv_FragColor") == NULL &&
          strstr(s3, "out vec4 fragColor;") != NULL,
          "Desktop #version 330 core keeps explicit out vec4 and strips unsupported gl_FragCoord layout");
    free(s3);

    // 6b. Rare `uniform sampler2D texture;` collision safely routes to ES 1.00 fallback (preserves uniform location!)
    const char *uni_tex =
        "#version 120\n"
        "uniform sampler2D texture;\n"
        "varying vec2 uv;\n"
        "void main() { gl_FragColor = texture2D(texture, uv); }\n";
    char *s4 = sv_sanitize_glsl_for_gles(uni_tex, 1);
    check(s4 != NULL &&
          strncmp(s4, "#version 100\n", 13) == 0 &&
          strstr(s4, "uniform sampler2D texture;") != NULL &&
          strstr(s4, "precision highp float;") != NULL,
          "Rare `uniform sampler2D texture;` shader safely routes to GLSL ES 1.00 fallback");
    free(s4);

    // 6c. IEEE-754 float32 <-> binary16 (FP16) conversion codec (used for HalfVector4 readback fallback)
    check(sv_f32_to_f16(0.0f) == 0x0000 &&
          sv_f32_to_f16(1.0f) == 0x3C00 &&
          sv_f32_to_f16(-1.0f) == 0xBC00 &&
          sv_f32_to_f16(0.5f) == 0x3800 &&
          sv_f32_to_f16(2.5f) == 0x4100 &&
          sv_f16_to_f32(0x3C00) == 1.0f &&
          sv_f16_to_f32(0xBC00) == -1.0f &&
          sv_f16_to_f32(0x3800) == 0.5f &&
          sv_f16_to_f32(sv_f32_to_f16(123.5f)) == 123.5f,
          "IEEE-754 FP32 <-> FP16 codec round-trips exact HalfFloat values cleanly");

    // 7. RGBA8/BGRA8 -> RGBA4444 Bayer 2x2 dither packer (VRAM 50% compression)
    uint8_t src4[2 * 2 * 4] = {
        0, 0, 0, 0,           // (0,0) transparent black -> 0x0000
        255, 255, 255, 255,   // (1,0) opaque white      -> 0xFFFF
        255, 0, 0, 255,       // (0,1) RGBA red          -> 0xF00F
        128, 128, 128, 255,   // (1,1) mid-gray (bayer=6 -> (128+6)/17 = 7) -> 0x777F
    };
    uint16_t dst4[4] = {0};
    sv_rgba8_to_rgba4444_dither(src4, 2, 2, 0, 0, 0, dst4);
    check(dst4[0] == 0x0000 && dst4[1] == 0xFFFF && dst4[2] == 0xF00F && dst4[3] == 0x777F,
          "RGBA8 -> RGBA4444 dither preserves black/white/alpha/red and dithers mid-gray");

    // 8. BGRA swizzle + sub-rect Bayer phase alignment (xoff=1, yoff=0 -> bayer=10 -> (128+10)/17 = 8)
    uint8_t bgra1[4] = { 255, 0, 0, 255 }; // BGRA blue -> RGBA (0,0,255,255) -> 0x00FF
    uint16_t dst_bgra = 0;
    sv_rgba8_to_rgba4444_dither(bgra1, 1, 1, 0, 0, 1, &dst_bgra);
    check(dst_bgra == 0x00FF, "BGRA8 -> RGBA4444 swizzles B/R channels accurately");

    uint8_t gray1[4] = { 128, 128, 128, 255 };
    uint16_t dst_sub = 0;
    sv_rgba8_to_rgba4444_dither(gray1, 1, 1, 1, 0, 0, &dst_sub);
    check(dst_sub == 0x888F, "RGBA4444 sub-rect Bayer phase (xoff=1,yoff=0) aligns seamlessly");

    // 9. ETC2 RGB8 (4 bpp = 87.5% savings): solid black, solid white, asymmetric vertical split, BGRA swizzle
    uint8_t solid_blk[4 * 4 * 4];
    for (int i = 0; i < 16; i++) { solid_blk[i*4+0] = 0; solid_blk[i*4+1] = 0; solid_blk[i*4+2] = 0; solid_blk[i*4+3] = 255; }
    check(sv_rgba8_has_alpha(solid_blk, 4, 4, 0) == 0, "Opaque 4x4 block detected as has_alpha == 0");
    uint8_t etc_rgb[8];
    uint8_t dec[4][4][4];
    check(sv_rgba8_to_etc2(solid_blk, 4, 4, 0, 0, 0, etc_rgb) == 8, "ETC2 RGB8 4x4 block is 8 bytes (4 bpp)");
    ref_decode_etc2_block(etc_rgb, 0, dec);
    check(dec[0][0][0] == 0 && dec[0][0][1] == 0 && dec[0][0][2] == 0 && dec[3][3][3] == 255,
          "ETC2 RGB8 encodes pure black bit-accurately");

    for (int i = 0; i < 16; i++) { solid_blk[i*4+0] = 255; solid_blk[i*4+1] = 255; solid_blk[i*4+2] = 255; solid_blk[i*4+3] = 255; }
    sv_rgba8_to_etc2(solid_blk, 4, 4, 0, 0, 0, etc_rgb);
    ref_decode_etc2_block(etc_rgb, 0, dec);
    check(dec[2][1][0] == 255 && dec[2][1][1] == 255 && dec[2][1][2] == 255,
          "ETC2 RGB8 encodes pure white bit-accurately");

    // Asymmetric vertical split (left half red, right half blue) -> verifies column-major pixel ordering!
    uint8_t split_v[4 * 4 * 4];
    for (int y = 0; y < 4; y++) {
        for (int x = 0; x < 4; x++) {
            uint8_t *p = split_v + (y * 4 + x) * 4;
            p[0] = (x < 2) ? 240 : 16;
            p[1] = 20;
            p[2] = (x < 2) ? 16 : 240;
            p[3] = 255;
        }
    }
    sv_rgba8_to_etc2(split_v, 4, 4, 0, 0, 0, etc_rgb);
    ref_decode_etc2_block(etc_rgb, 0, dec);
    check(dec[0][0][0] > 220 && dec[0][0][2] < 40 && dec[3][1][0] > 220 &&
          dec[0][2][2] > 220 && dec[0][2][0] < 40 && dec[3][3][2] > 220,
          "ETC2 RGB8 vertical high-contrast split preserves column-major orientation");

    // 10. ETC2 RGBA8 EAC (8 bpp = 75% savings): horizontal alpha cutout + BGRA input + non-multiple-of-4 size (5x7)
    uint8_t split_a[4 * 4 * 4];
    for (int y = 0; y < 4; y++) {
        for (int x = 0; x < 4; x++) {
            uint8_t *p = split_a + (y * 4 + x) * 4;
            // BGRA: blue=240 on top 2 rows (opaque), green=220 on bottom 2 rows (alpha=0 for y=3, alpha=128 for y=2)
            p[0] = (y < 2) ? 240 : 0;   // B
            p[1] = (y < 2) ? 10 : 220;  // G
            p[2] = 0;                   // R
            p[3] = (y < 2) ? 255 : ((y == 2) ? 128 : 0);
        }
    }
    check(sv_rgba8_has_alpha(split_a, 4, 4, 0) == 1, "Translucent 4x4 block detected as has_alpha == 1");
    uint8_t etc_rgba[16];
    check(sv_rgba8_to_etc2(split_a, 4, 4, 0, 1, 1, etc_rgba) == 16, "ETC2 RGBA8 EAC 4x4 block is 16 bytes (8 bpp)");
    ref_decode_etc2_block(etc_rgba, 1, dec);
    check(dec[0][3][2] > 220 && dec[0][3][0] < 30 && dec[0][3][3] == 255 &&
          dec[2][1][1] > 190 && abs((int)dec[2][1][3] - 128) <= 32 &&
          dec[3][2][3] == 0,
          "ETC2 RGBA8 EAC preserves BGRA swizzle, exact 0/255 alpha cutouts, and mid alpha");

    // Non-multiple-of-4 dimensions (5x7 -> 2x2 = 4 blocks -> 64 bytes RGBA8_ETC2_EAC)
    uint8_t odd5x7[5 * 7 * 4];
    memset(odd5x7, 200, sizeof(odd5x7));
    uint8_t etc_odd[4 * 16];
    check(sv_rgba8_to_etc2(odd5x7, 5, 7, 0, 0, 1, etc_odd) == 64, "ETC2 handles odd 5x7 non-multiple-of-4 dimensions");

    // 11. 2x2 box-filter downsample (used before ETC2 on colossal >= 24 MB HD portrait sheets)
    uint8_t ds_src[4 * 2 * 4] = {
        // Row 0: (255,0,0,255), (255,0,0,255), | (0,0,255,255), (0,0,0,0)
        255, 0, 0, 255,  255, 0, 0, 255,    0, 0, 255, 255,  0, 0, 0, 0,
        // Row 1: (255,0,0,255), (255,0,0,255), | (0,0,255,255), (0,0,0,0)
        255, 0, 0, 255,  255, 0, 0, 255,    0, 0, 255, 255,  0, 0, 0, 0,
    };
    uint8_t ds_out[2 * 1 * 4] = {0};
    sv_rgba8_downsample_2x(ds_src, 4, 2, 0, 0, ds_out);
    check(ds_out[0] == 255 && ds_out[1] == 0 && ds_out[2] == 0 && ds_out[3] == 255 &&
          ds_out[4] == 0 && ds_out[5] == 0 && ds_out[6] == 128 && ds_out[7] == 128,
          "2x box-filter downsample preserves exact opaque color and premultiplied 50% alpha edge");

    // BGRA input to 2x downsample swaps R/B cleanly into RGBA output
    uint8_t ds_bgra[2 * 2 * 4] = {
        200, 100, 40, 255,  200, 100, 40, 255,
        200, 100, 40, 255,  200, 100, 40, 255,
    };
    uint8_t ds_bgra_out[4] = {0};
    sv_rgba8_downsample_2x(ds_bgra, 2, 2, 0, 1, ds_bgra_out);
    check(ds_bgra_out[0] == 40 && ds_bgra_out[1] == 100 && ds_bgra_out[2] == 200 && ds_bgra_out[3] == 255,
          "2x box-filter downsample swizzles BGRA -> RGBA accurately");

    // 11b. 4x4 box-filter downsample (used before ETC2 on colossal >= 12 MB HD portrait sheets like 2160x15120)
    uint8_t ds4_src[8 * 4 * 4];
    for (int y = 0; y < 4; y++) {
        for (int x = 0; x < 8; x++) {
            uint8_t *p = ds4_src + (y * 8 + x) * 4;
            if (x < 4) {
                // Left 4x4 block: solid RGBA green (0, 240, 0, 255)
                p[0] = 0; p[1] = 240; p[2] = 0; p[3] = 255;
            } else {
                // Right 4x4 block: half opaque red (255,0,0,255), half transparent (0,0,0,0) -> (128,0,0,128)
                int on = ((x + y) & 1) == 0;
                p[0] = on ? 255 : 0; p[1] = 0; p[2] = 0; p[3] = on ? 255 : 0;
            }
        }
    }
    uint8_t ds4_out[2 * 1 * 4] = {0};
    sv_rgba8_downsample_4x(ds4_src, 8, 4, 0, 0, ds4_out);
    check(ds4_out[0] == 0 && ds4_out[1] == 240 && ds4_out[2] == 0 && ds4_out[3] == 255 &&
          ds4_out[4] == 128 && ds4_out[5] == 0 && ds4_out[6] == 0 && ds4_out[7] == 128,
          "4x box-filter downsample preserves solid block and exact 50% checkerboard alpha average");

    // BGRA input to 4x downsample swaps R/B cleanly into RGBA output
    uint8_t ds4_bgra[4 * 4 * 4];
    for (int i = 0; i < 16; i++) {
        ds4_bgra[i * 4 + 0] = 220; // B
        ds4_bgra[i * 4 + 1] = 80;  // G
        ds4_bgra[i * 4 + 2] = 30;  // R
        ds4_bgra[i * 4 + 3] = 255; // A
    }
    uint8_t ds4_bgra_out[4] = {0};
    sv_rgba8_downsample_4x(ds4_bgra, 4, 4, 0, 1, ds4_bgra_out);
    check(ds4_bgra_out[0] == 30 && ds4_bgra_out[1] == 80 && ds4_bgra_out[2] == 220 && ds4_bgra_out[3] == 255,
          "4x box-filter downsample swizzles BGRA -> RGBA accurately");

    // 12. 128-bit pixel content hash & ETC2 disk cache header codec
    uint64_t h_a[2] = {0}, h_b[2] = {0}, h_c[2] = {0};
    sv_rgba8_hash128(split_a, 4, 4, 0, 1, 1, h_a);
    sv_rgba8_hash128(split_a, 4, 4, 4, 1, 1, h_b);
    check(h_a[0] == h_b[0] && h_a[1] == h_b[1] && (h_a[0] != 0 || h_a[1] != 0),
          "128-bit pixel hash is deterministic across tightly-packed and explicit stride");
    uint8_t split_mut[4 * 4 * 4];
    memcpy(split_mut, split_a, sizeof(split_mut));
    split_mut[63] ^= 1;
    sv_rgba8_hash128(split_mut, 4, 4, 0, 1, 1, h_c);
    check(h_c[0] != h_a[0] || h_c[1] != h_a[1],
          "128-bit pixel hash changes on single-bit pixel modification");
    sv_rgba8_hash128(split_a, 4, 4, 0, 1, 2, h_c);
    check(h_c[0] != h_a[0] || h_c[1] != h_a[1],
          "128-bit pixel hash distinguishes 1x vs 2x downsample scale");

    uint8_t hdr[32];
    int enc_w = 0, enc_h = 0, wa = 0;
    uint32_t dsz = 0;
    check(sv_etc2_cache_encode_header(hdr, 2000, 10800, 1000, 5400, 1, 2, 250 * 1350 * 16) == 1,
          "ETC2 cache header encodes valid 2x-downsampled metadata");
    check(sv_etc2_cache_decode_header(hdr, 2000, 10800, 2, &enc_w, &enc_h, &wa, &dsz) == 1 &&
          enc_w == 1000 && enc_h == 5400 && wa == 1 && dsz == 250u * 1350u * 16u,
          "ETC2 cache header round-trips exact dimensions, alpha flag, and byte size");
    check(sv_etc2_cache_decode_header(hdr, 2000, 10800, 1, &enc_w, &enc_h, &wa, &dsz) == 0,
          "ETC2 cache header rejects mismatched scale");
    check(sv_etc2_cache_encode_header(hdr, 2160, 15120, 540, 3780, 1, 4, 135u * 945u * 16u) == 1 &&
          sv_etc2_cache_decode_header(hdr, 2160, 15120, 4, &enc_w, &enc_h, &wa, &dsz) == 1 &&
          enc_w == 540 && enc_h == 3780 && wa == 1 && dsz == 135u * 945u * 16u,
          "ETC2 cache header round-trips 4x-downsampled 2160x15120 -> 540x3780 metadata");
    hdr[0] ^= 0xFF;
    check(sv_etc2_cache_decode_header(hdr, 2000, 10800, 2, &enc_w, &enc_h, &wa, &dsz) == 0,
          "ETC2 cache header rejects corrupted magic");

    // 13. Premultiplied-alpha ETC2 invariant (MonoGame BlendState.AlphaBlend = GL_ONE, GL_ONE_MINUS_SRC_ALPHA):
    // Transparent (0,0,0,0) pixels MUST decode near (0,0,0) and NEVER leak bright RGB boxes onto the framebuffer!
    uint8_t premul_blk[4 * 4 * 4];
    memset(premul_blk, 0, sizeof(premul_blk));
    for (int y = 0; y < 2; y++) {
        for (int x = 0; x < 4; x++) {
            uint8_t *p = premul_blk + (y * 4 + x) * 4;
            p[0] = 248; p[1] = 212; p[2] = 184; p[3] = 255;
        }
    }
    uint8_t etc_premul[16];
    sv_rgba8_to_etc2(premul_blk, 4, 4, 0, 0, 1, etc_premul);
    ref_decode_etc2_block(etc_premul, 1, dec);
    check(abs((int)dec[0][0][0] - 248) <= 20 && abs((int)dec[0][0][1] - 212) <= 20 &&
          abs((int)dec[0][0][2] - 184) <= 20 && dec[0][0][3] == 255 &&
          dec[3][3][3] == 0 && dec[3][3][0] == 0 && dec[3][3][1] == 0 && dec[3][3][2] == 0 &&
          dec[2][1][3] == 0 && dec[2][1][0] == 0 && dec[2][1][1] == 0 && dec[2][1][2] == 0,
          "Premultiplied-alpha ETC2 keeps alpha==0 texels strictly black (0,0,0) with zero additive box bleed");

    // Mixed single-row opaque + 3-row transparent block: transparent rows must STILL stay dark (<= 24)
    uint8_t edge_blk[4 * 4 * 4];
    memset(edge_blk, 0, sizeof(edge_blk));
    for (int x = 0; x < 4; x++) {
        uint8_t *p = edge_blk + x * 4;
        p[0] = 255; p[1] = 255; p[2] = 255; p[3] = 255;
    }
    sv_rgba8_to_etc2(edge_blk, 4, 4, 0, 0, 1, etc_premul);
    ref_decode_etc2_block(etc_premul, 1, dec);
    check(dec[0][0][0] >= 220 && dec[0][0][3] == 255 &&
          dec[1][0][0] <= 24 && dec[1][0][1] <= 24 && dec[1][0][2] <= 24 && dec[1][0][3] == 0 &&
          dec[3][3][0] == 0 && dec[3][3][1] == 0 && dec[3][3][2] == 0 && dec[3][3][3] == 0,
          "Premultiplied-alpha ETC2 prevents bright white additive bleed on 1-row sprite edges");

    // 14. Monochrome font atlas auto-detection (Chinese_0..3 1024x1024 pattern vs colorful HD portrait)
    uint8_t *font_buf = (uint8_t *)calloc(256u * 256u, 4u);
    uint8_t *port_buf = (uint8_t *)calloc(256u * 256u, 4u);
    for (int y = 16; y < 120; y++) {
        for (int x = 16; x < 240; x++) {
            if (((x ^ y) & 7) < 3) {
                uint8_t *fp = font_buf + ((size_t)y * 256u + (size_t)x) * 4u;
                fp[0] = 255; fp[1] = 255; fp[2] = 255; fp[3] = (y & 1) ? 255 : 140;
            }
            uint8_t *pp = port_buf + ((size_t)y * 256u + (size_t)x) * 4u;
            pp[0] = (x < 128) ? 245 : 70;
            pp[1] = (x < 128) ? 200 : 130;
            pp[2] = (x < 128) ? 175 : 225;
            pp[3] = 255;
        }
    }
    check(sv_rgba8_is_font_atlas(font_buf, 256, 256, 0, 0) == 1,
          "Monochrome white-on-transparent glyph sheet detected as font atlas");
    check(sv_rgba8_is_font_atlas(port_buf, 256, 256, 0, 0) == 0,
          "Colorful portrait sheet is NOT misclassified as font atlas");
    free(font_buf);
    free(port_buf);

    // 15. Texture quality tier policies (Mode 0=HD 1x, Mode 1=Ultra Lossless, Mode 2=Memory Saver)
    check(sv_gl_should_compress_etc2_for_mode(0, 1, 1, 1024, 1024, 3800, 120, 16384) == 0 &&
          sv_gl_should_compress_etc2_for_mode(1, 1, 1, 1024, 1024, 3800, 120, 16384) == 0 &&
          sv_gl_should_compress_etc2_for_mode(2, 1, 1, 1024, 1024, 3800, 120, 16384) == 0,
          "1024x1024 Chinese font atlas stays 100% lossless RGBA8 across all 3 quality modes");
    check(sv_gl_should_compress_etc2_for_mode(0, 0, 0, 704, 2256, 5000, 40, 16384) == 0 &&
          sv_gl_should_compress_etc2_for_mode(0, 1, 0, 128, 384, 3800, 200, 16384) == 0 &&
          sv_gl_choose_downsample_scale_for_mode(0, 1200, 3000, 3800, 16384) == 1 &&
          sv_gl_choose_downsample_scale_for_mode(0, 2496, 2496, 3800, 16384) == 1 &&
          sv_gl_choose_downsample_scale_for_mode(0, 2000, 10800, 3800, 16384) == 1,
          "Mode 0 (HD 1x): pre-title Cursors (704x2256) & pixel characters stay lossless and HD portrait sheets stay 1x");
    check(sv_gl_choose_downsample_scale_for_mode(0, 2000, 7000, 900, 16384) == 4 &&
          sv_gl_choose_downsample_scale_for_mode(0, 1200, 3000, 900, 16384) == 2 &&
          sv_gl_choose_downsample_scale_for_mode(0, 2000, 10800, 3800, 8192) == 2,
          "Mode 0 anti-OOM pressure fallback and GL_MAX_TEXTURE_SIZE hardware cap work cleanly");
    check(sv_gl_should_compress_etc2_for_mode(1, 1, 0, 1024, 1536, 3800, 300, 16384) == 0 &&
          sv_gl_should_compress_etc2_for_mode(1, 1, 0, 2000, 5000, 3800, 300, 16384) == 1 &&
          sv_gl_choose_downsample_scale_for_mode(1, 2000, 10800, 3800, 16384) == 1,
          "Mode 1 (Ultra): <=8MB HD portraits stay lossless RGBA8 and giant sheets stay 1x");
    check(sv_gl_choose_downsample_scale_for_mode(2, 2000, 5000, 3800, 16384) == 4,
          "Mode 2 (Memory Saver): giant sheets still 4x-downsample for 500+ mod packs");

    // 16. GLSL NaN guards (sv_safe_log2 / sv_safe_invsqrt) and DynamicShader packed RGBA8 depth compat
    sv_gl_set_packed_depth_compat(1);
    const char *ds_depth_vs =
        "#ifdef GL_ES\nprecision highp float;\n#endif\n"
        "uniform vec4 vs_uniforms_vec4[5];\nuniform vec4 posFixup;\n"
        "const vec4 vs_c5 = vec4(1.0, 0.0, -2.0, 0.0);\n"
        "#define vs_c0 vs_uniforms_vec4[0]\n"
        "attribute vec4 vs_v0;\n#define vs_o0 gl_Position\n"
        "varying vec4 vTexCoord1;\n#define vs_o2 vTexCoord1\n"
        "void main() {\n"
        "  vs_o2.x = vs_c5.z * vs_v0.z;\n"
        "  gl_Position.z = gl_Position.z * 2.0 - gl_Position.w;\n"
        "}\n";
    char *tds_vs = sv_sanitize_glsl_for_gles(ds_depth_vs, 0);
    check(tds_vs != NULL &&
          strstr(tds_vs, "sv_z01 = clamp(1.0 - 0.25 / sv_d") != NULL &&
          strstr(tds_vs, "gl_Position.z = (sv_z01 * 2.0 - 1.0) * gl_Position.w;") != NULL,
          "DynamicShader DepthVS writes monotonic hardware Depth24 Z when R32F unavailable");
    free(tds_vs);

    const char *ds_depth_ps =
        "#ifdef GL_ES\nprecision mediump float;\n#endif\n"
        "const vec4 ps_c0 = vec4(-0.5, -0.25, 1024.0, 4096.0);\n"
        "const vec4 ps_c2 = vec4(16.0, 8.0, 0.0, 2048.0);\n"
        "const vec4 ps_c3 = vec4(0.0, 1.0, 0.0, 0.0);\n"
        "vec4 ps_r0;\n#define ps_oC0 gl_FragColor\n"
        "void main() {\n"
        "  ps_oC0.x = ps_r0.z + ps_r0.x;\n"
        "  ps_oC0.yzw = ps_c3.xxy;\n"
        "}\n";
    char *tds_ps = sv_sanitize_glsl_for_gles(ds_depth_ps, 1);
    check(tds_ps != NULL &&
          strstr(tds_ps, "sv_b0 = floor(sv_v * (1.0 / 65536.0))") != NULL &&
          strstr(tds_ps, "sv_FragColor = vec4(sv_b0 * (1.0 / 255.0)") != NULL,
          "DynamicShader DepthPS packs 24-bit integer depth into RGBA8 bytes cleanly");
    free(tds_ps);

    const char *ds_composite_ps =
        "#ifdef GL_ES\nprecision mediump float;\n#endif\n"
        "const vec4 ps_c34 = vec4(0.125, 0.0625, 8.0, 16.0);\n"
        "const vec4 ps_c35 = vec4(-0.2, 5.0, 0.2, 1024.0);\n"
        "const vec4 ps_c40 = vec4(0.2126, 0.7152, 0.0722, 1.428571);\n"
        "vec4 ps_r0, ps_r5;\n"
        "uniform sampler2D ps_s0;\nuniform sampler2D ps_s3;\nuniform sampler2D ps_s7;\n"
        "#define ps_oC0 gl_FragColor\n"
        "void main() {\n"
        "  ps_r0.x = log2(max(ps_r0.x, 0.0));\n"
        "  ps_r5 = texture2D(ps_s3, ps_r5.xy);\n"
        "  ps_oC0 = vec4(1.0 / inversesqrt(ps_r0.x));\n"
        "}\n";
    char *tds_comp = sv_sanitize_glsl_for_gles(ds_composite_ps, 1);
    check(tds_comp != NULL &&
          strstr(tds_comp, "sv_safe_log2") != NULL &&
          strstr(tds_comp, "sv_safe_invsqrt") != NULL &&
          strstr(tds_comp, "sv_unpack_depth_rgba8(sampler2D s, vec2 uv)") != NULL &&
          strstr(tds_comp, "ps_r5 = sv_unpack_depth_rgba8(ps_s3, ps_r5.xy);") != NULL,
          "DynamicShader ScreenComposite unpacks RGBA8 depth & guards log2/inversesqrt against NaN");
    free(tds_comp);
    sv_gl_set_packed_depth_compat(0);

    printf(failures == 0 ? "\nALL GL_SHIM TESTS PASSED!\n" : "\n%d GL_SHIM TEST(S) FAILED!\n", failures);
    return failures == 0 ? 0 : 1;
}
