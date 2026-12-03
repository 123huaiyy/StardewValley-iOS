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

    // 4. GLSL sanitizer: MonoGame built-in GL_ES shader remains intact
    const char *mg_frag = "#ifdef GL_ES\nprecision mediump float;\n#endif\nvarying vec4 vColor;\nvoid main() { gl_FragColor = vColor; }\n";
    char *s1 = sv_sanitize_glsl_for_gles(mg_frag, 1);
    check(s1 != NULL && strcmp(s1, mg_frag) == 0, "MonoGame GL_ES shader preserved verbatim");
    free(s1);

    // 5. GLSL sanitizer: Desktop #version 120 fragment shader stripped + precision injected
    const char *desk120 = "#version 120\nuniform sampler2D tex;\nvoid main() { gl_FragColor = texture2D(tex, vec2(0.0)); }\n";
    char *s2 = sv_sanitize_glsl_for_gles(desk120, 1);
    check(s2 != NULL && strstr(s2, "#version 120") == NULL && strstr(s2, "precision mediump float") != NULL,
          "Desktop #version 120 fragment shader converted for GLES");
    free(s2);

    // 6. GLSL sanitizer: Desktop #version 330 core -> #version 300 es + precision highp
    const char *desk330 = "#version 330 core\nout vec4 fragColor;\nvoid main() { fragColor = vec4(1.0); }\n";
    char *s3 = sv_sanitize_glsl_for_gles(desk330, 1);
    check(s3 != NULL && strncmp(s3, "#version 300 es", 15) == 0 && strstr(s3, "precision highp float") != NULL,
          "Desktop #version 330 core upgraded to #version 300 es");
    free(s3);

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

    printf(failures == 0 ? "\nALL GL_SHIM TESTS PASSED!\n" : "\n%d GL_SHIM TEST(S) FAILED!\n", failures);
    return failures == 0 ? 0 : 1;
}
