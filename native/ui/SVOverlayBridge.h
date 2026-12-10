#ifndef SVMONO_OVERLAY_BRIDGE_H
#define SVMONO_OVERLAY_BRIDGE_H

#include <stddef.h>

#ifdef __cplusplus
extern "C" {
#endif

// Attach native SwiftUI floating HUD + Mod Manager overlay to SDL's UIWindow.
void sv_overlay_attach_to_window(void *ui_window_ptr);

// Ensure the SwiftUI overlay stays above SDL_uikitopenglview after GL context creation or foregrounding.
void sv_overlay_bring_to_front(void *ui_window_ptr);

// Programmatically open the SwiftUI Mod Manager sheet.
void sv_overlay_open_mod_manager(void);

// Notify SwiftUI overlay when physical MFi/Bluetooth gamepads connect/disconnect.
void sv_overlay_notify_controller_changed(int connected);

// Show/hide native iOS text input helper when a Stardew Valley TextBox focuses.
void sv_overlay_set_text_input_active(int active);

// Request an interactive text input alert/sheet from managed code (returns immediately; sends SDL_TEXTINPUT).
void sv_overlay_prompt_text_input(const char *title, const char *initial_text);

// Update the non-blocking startup / mod-loading progress banner (pass "" to hide).
void sv_overlay_set_loading_status(const char *status_utf8);
void sv_overlay_set_loading_progress(float progress, const char *status_utf8);
void sv_overlay_set_loading_progress_i(int permille, const char *status_utf8);
void sv_overlay_notify_game_loop_started(void);
void sv_overlay_show_toast(const char *message_utf8);
void sv_overlay_sync_view_scale(int preset, float custom_zoom, float custom_ui);
void sv_overlay_notify_menu_active(int active);
void sv_overlay_haptic_light(void);

// Helper exports for SwiftUI to query app directories, live memory/VRAM, and request deep memory purge.
const char *sv_bridge_get_documents_dir(void);
const char *sv_bridge_get_mods_dir(void);
const char *sv_bridge_get_dotnet_dir(void);
void sv_bridge_get_memory_snapshot(int *out_footprint_mb, int *out_total_mb);
void sv_bridge_get_vram_snapshot(int *out_etc2_mb, int *out_raw_mb);
int sv_bridge_is_jit_enabled(void);
const char *sv_bridge_get_jit_status_text(void);
void sv_bridge_get_fps_snapshot(int *out_fps, int *out_frame_ms);
int sv_bridge_get_thermal_state(void);
int sv_bridge_get_effective_target_fps(void);
void sv_bridge_request_memory_purge(void);
int sv_bridge_consume_memory_purge_request(void);
void sv_bridge_log_line(const char *msg);
void sv_gl_clear_etc2_cache(void);
void sv_gl_set_auto_repair_shaders(int enabled);
void sv_gl_get_shader_compat_stats(int *out_translated, int *out_repaired, int *out_failed, int *out_rt_protected);

#ifdef __cplusplus
}
#endif

#endif // SVMONO_OVERLAY_BRIDGE_H
