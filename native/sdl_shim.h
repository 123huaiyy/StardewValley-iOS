#ifndef SVMONO_SDL_SHIM_H
#define SVMONO_SDL_SHIM_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

// Look up a shimmed SDL2 function by name; returns NULL if callers should use the real SDL symbol.
void *sv_sdl_shim_lookup(const char *symbol);

// Virtual input injection called from the SwiftUI touch HUD / keyboard bridge.
void sv_input_push_key(int sdl_scancode, int sdl_keycode, int pressed);
void sv_input_push_mouse_button(int button, int pressed, int use_current_pos, float norm_x, float norm_y);
void sv_input_push_mouse_move(float norm_x, float norm_y);
void sv_input_push_mouse_wheel(int wheel_y);
void sv_input_push_text(const char *utf8_text);
void sv_input_set_joystick(float dx, float dy);
void sv_input_add_zoom_delta(float delta);
void sv_input_consume_frame_latches(void);

// Touch / gesture state queried by managed SVMono.GameFixes.MobileTouchController.
int sv_touch_pop_tap(float *out_x, float *out_y, int *out_fingers);
float sv_touch_consume_zoom_delta(void);
void sv_touch_get_drawable_size(int *out_w, int *out_h);
int sv_touch_get_drawable_generation(void);
int sv_touch_has_controller(void);
int sv_touch_is_movement_active(void);
int sv_touch_get_active_finger_count(void);
int sv_touch_get_down_generation(void);
int sv_touch_get_up_generation(void);
void sv_touch_get_mouse_pos(int *out_x, int *out_y);
void sv_input_park_mouse_cursor(void);
int sv_touch_get_control_mode(void); // 0=Hybrid, 1=VirtualPad, 2=TapToMove
void sv_touch_set_control_mode(int mode);
int sv_touch_get_auto_attack(void);
void sv_touch_set_auto_attack(int enabled);
void sv_touch_set_menu_active(int active);
int sv_touch_get_menu_active(void);
void sv_touch_set_menu_right_tap_mode(int enabled);
int sv_touch_get_menu_right_tap_mode(void);
int sv_touch_consume_smart_right_tap(int *out_x, int *out_y);
void sv_touch_rewrite_latched_right_to_left(void);

// Live target FPS mode:
//   0 = 60 FPS standard (60Hz logic + 60Hz VSync draw)
//   1 = 120 FPS ProMotion smooth (60Hz logic + 120Hz interpolated draw)
//   2 = 40 FPS power-save (60Hz logic + 40Hz draw, ~33% less GPU/draw work)
//   3 = 30 FPS ultra-cool (60Hz logic + 30Hz draw, ~50% less GPU/draw work)
void sv_touch_set_target_fps_mode(int mode);
int sv_touch_get_target_fps_mode(void);
int sv_sdl_get_max_display_fps(void);
int sv_sdl_get_effective_target_fps(void);

// Auto thermal guard (caps FPS smoothly to 40/30 FPS when NSProcessInfo.thermalState >= Serious/Critical).
void sv_touch_set_auto_thermal_guard(int enabled);
int sv_touch_get_auto_thermal_guard(void);
int sv_sdl_get_thermal_state(void);

// Lock-free view-scale version check & native sleep/VSync pacing helpers for MonoGame Game.Tick().
int sv_touch_get_view_scale_version(void);
void sv_sdl_sleep_us(int microseconds);
int sv_sdl_consume_frame_paced(void);

// Live view-zoom & UI-scale presets (applied immediately without restarting).
// preset: 0=Auto, 1=Large/Close, 2=Handheld, 3=Wide, 4=UltraWide/PC, 5=Custom sliders
void sv_touch_set_view_scale_preset(int preset, float custom_zoom, float custom_ui);
int sv_touch_get_view_scale_config(int *out_preset, float *out_custom_zoom, float *out_custom_ui, int *out_version);
int sv_touch_sync_view_scale_from_game(int preset, float custom_zoom, float custom_ui);

// Live & persistent render resolution tiers:
//   0 = 2x Balanced HD (default), 1 = ~720p Power-Save, 2 = Native Full Retina,
//   3 = ~600p Ultra-Cool Low-Power, 4 = ~1080p Crisp FHD
void sv_touch_set_render_resolution_mode(int mode);
int sv_touch_get_render_resolution_mode(void);
void sv_sdl_get_resolution_preview(int mode, int *out_w, int *out_h, float *out_scale);

// Screen / lifecycle & live FPS telemetry.
void sv_sdl_notify_app_resign_active(int resigning);
void sv_sdl_notify_window_bounds_changed(void);
void sv_sdl_reset_touches(void);
void sv_sdl_set_modal_active(int active);
int sv_sdl_consume_modal_resumed(void);
int sv_sdl_is_resigning_active(void);
void sv_sdl_wait_until_active(void);
void sv_sdl_get_fps_snapshot(int *out_fps, int *out_frame_ms);

#ifdef __cplusplus
}
#endif

#endif // SVMONO_SDL_SHIM_H
