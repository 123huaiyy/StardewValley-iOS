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
void sv_gl_invalidate_state_cache(void);
void sv_gl_discard_default_depth_stencil(void);

// Signal when Title Screen startup is complete (switches ETC2 from UI-protective to full post-title mode),
// configure texture quality tier (0=HD 1x default, 1=Ultra Lossless, 2=Memory Saver),
// configure persistent on-disk ETC2 pre-cache directory, and query live VRAM telemetry.
void sv_gl_set_startup_complete(int complete);
void sv_gl_set_texture_quality_mode(int mode);
int sv_gl_get_texture_quality_mode(void);
void sv_gl_set_etc2_cache_dir(const char *dir_path);
void sv_gl_clear_etc2_cache(void);
void sv_gl_get_vram_stats_mb(int *out_compressed_mb, int *out_uncompressed_mb);

// Universal GLES 3.0 Shader & RenderTarget compatibility controls & telemetry.
void sv_gl_set_auto_repair_shaders(int enabled);
int sv_gl_get_auto_repair_shaders(void);
void sv_gl_mark_render_target(uint32_t tex_id);
void sv_gl_get_shader_compat_stats(int *out_translated, int *out_repaired, int *out_failed, int *out_rt_protected);
int sv_gl_has_r32f_rt(void);
void sv_gl_set_packed_depth_compat(int enabled);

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

// Detect monochrome/white-on-transparent glyph atlases (Chinese_0..3, SpriteFont1.zh-CN, SmallFont, mod fonts)
// so text textures always remain 100% lossless RGBA8 with zero downsampling or ETC2 block artifacts.
int sv_rgba8_is_font_atlas(const uint8_t *src, int width, int height, int row_stride_px, int is_bgra);

// Pure texture-quality policy helpers (unit-tested directly by test_gl_shim.c).
uint8_t sv_gl_choose_downsample_scale_for_mode(int quality_mode, int width, int height, int avail_mb, int max_tex_size);
int sv_gl_should_compress_etc2_for_mode(int quality_mode, int startup_complete, int is_font,
                                        int width, int height, int avail_mb, int live_raw_mb, int max_tex_size);

// Encode 32-bit RGBA8/BGRA8 pixels into OpenGL ES 3.0 core hardware ETC2 compressed blocks:
//   with_alpha == 0 -> GL_COMPRESSED_RGB8_ETC2      (4 bpp = 87.5% VRAM savings, 8 bytes / 4x4 block)
//   with_alpha != 0 -> GL_COMPRESSED_RGBA8_ETC2_EAC (8 bpp = 75.0% VRAM savings, 16 bytes / 4x4 block)
// row_stride_px == 0 means tightly packed rows of `width` pixels. Returns compressed byte size.
size_t sv_rgba8_to_etc2(const uint8_t *src, int width, int height, int row_stride_px,
                        int is_bgra, int with_alpha, uint8_t *dst);

// 2x2 and 4x4 box-filter downsamples (always output tightly-packed RGBA8 of size (width/scale) x (height/scale))
// used before ETC2 encoding for colossal HD portrait/animation sheets (16x..64x total VRAM reduction).
void sv_rgba8_downsample_2x(const uint8_t *src, int width, int height, int row_stride_px,
                            int is_bgra, uint8_t *dst_rgba);
void sv_rgba8_downsample_4x(const uint8_t *src, int width, int height, int row_stride_px,
                            int is_bgra, uint8_t *dst_rgba);

// Fast 128-bit content hash & 32-byte header codec for persistent on-disk ETC2 texture pre-cache.
void sv_rgba8_hash128(const uint8_t *src, int width, int height, int row_stride_px,
                      int is_bgra, uint8_t scale, uint64_t out_hash[2]);
int sv_etc2_cache_encode_header(uint8_t out_hdr[32], int orig_w, int orig_h,
                                int enc_w, int enc_h, int with_alpha, uint8_t scale, uint32_t data_size);
int sv_etc2_cache_decode_header(const uint8_t hdr[32], int expected_orig_w, int expected_orig_h,
                                uint8_t expected_scale, int *out_enc_w, int *out_enc_h,
                                int *out_with_alpha, uint32_t *out_data_size);

// IEEE-754 binary32 <-> binary16 (FP16) helpers used for bulletproof HalfFloat/Float readback & uploads.
uint16_t sv_f32_to_f16(float value);
float sv_f16_to_f32(uint16_t bits);

// Returns a newly malloc'd sanitized GLSL ES 3.00 shader string (caller frees).
char *sv_sanitize_glsl_for_gles(const char *src, int is_fragment_shader);

// Returns a newly malloc'd GLSL ES 1.00 fallback shader string (caller frees).
char *sv_sanitize_glsl_for_gles100(const char *src, int is_fragment_shader);

#ifdef __cplusplus
}
#endif

#endif // SVMONO_GL_SHIM_H
