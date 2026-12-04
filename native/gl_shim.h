#ifndef SVMONO_GL_SHIM_H
#define SVMONO_GL_SHIM_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

// Configure iOS EAGL default framebuffer IDs captured from SDL_GetWindowWMInfo.
void sv_gl_set_default_fbo(uint32_t fbo, uint32_t resolve_fbo);
void sv_gl_set_drawable_size(int width, int height);

// Signal when Title Screen startup is complete (switches ETC2 from UI-protective to full post-title mode)
// and query live compressed vs uncompressed GPU texture residency in MB for bridge.log telemetry.
void sv_gl_set_startup_complete(int complete);
void sv_gl_get_vram_stats_mb(int *out_compressed_mb, int *out_uncompressed_mb);

// Intercepted SDL_GL_GetProcAddress entry point for MonoGame DesktopGL -> iOS OpenGL ES 3.0.
void *sv_gl_get_proc_address(const char *proc_name);

// Pure C helpers exposed for automated desktop unit tests.
void sv_dxt1_decode_rgba(const uint8_t *src, int width, int height, uint8_t *dst_rgba);
void sv_dxt3_decode_rgba(const uint8_t *src, int width, int height, uint8_t *dst_rgba);
void sv_dxt5_decode_rgba(const uint8_t *src, int width, int height, uint8_t *dst_rgba);

// Pack 32-bit RGBA8/BGRA8 pixels into 16-bit GL_UNSIGNED_SHORT_4_4_4_4 with 2x2 Bayer ordered dithering
// (cuts live GPU VRAM in half for giant HD mod textures while preserving exact pixel dimensions).
void sv_rgba8_to_rgba4444_dither(const uint8_t *src, int width, int height, int xoff, int yoff, int is_bgra, uint16_t *dst);

// Check whether any pixel in an RGBA8/BGRA8 buffer has alpha < 255 (1 = has transparency, 0 = fully opaque).
int sv_rgba8_has_alpha(const uint8_t *src, int width, int height, int row_stride_px);

// Encode 32-bit RGBA8/BGRA8 pixels into OpenGL ES 3.0 core hardware ETC2 compressed blocks:
//   with_alpha == 0 -> GL_COMPRESSED_RGB8_ETC2      (4 bpp = 87.5% VRAM savings, 8 bytes / 4x4 block)
//   with_alpha != 0 -> GL_COMPRESSED_RGBA8_ETC2_EAC (8 bpp = 75.0% VRAM savings, 16 bytes / 4x4 block)
// row_stride_px == 0 means tightly packed rows of `width` pixels. Returns compressed byte size.
size_t sv_rgba8_to_etc2(const uint8_t *src, int width, int height, int row_stride_px,
                        int is_bgra, int with_alpha, uint8_t *dst);

// 2x2 box-filter downsample (always outputs tightly-packed RGBA8 of size (width/2) x (height/2))
// used before ETC2 encoding for colossal >= 24 MB HD portrait/animation sheets (16x total VRAM reduction).
void sv_rgba8_downsample_2x(const uint8_t *src, int width, int height, int row_stride_px,
                            int is_bgra, uint8_t *dst_rgba);

// Returns a newly malloc'd sanitized GLSL ES shader string (caller frees).
char *sv_sanitize_glsl_for_gles(const char *src, int is_fragment_shader);

#ifdef __cplusplus
}
#endif

#endif // SVMONO_GL_SHIM_H
