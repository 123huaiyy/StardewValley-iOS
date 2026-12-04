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

// Touch / gesture state queried by managed SVMono.GameFixes.MobileTouchController.
int sv_touch_pop_tap(float *out_x, float *out_y, int *out_fingers);
float sv_touch_consume_zoom_delta(void);
void sv_touch_get_drawable_size(int *out_w, int *out_h);
int sv_touch_has_controller(void);
int sv_touch_get_control_mode(void); // 0=Hybrid, 1=VirtualPad, 2=TapToMove
void sv_touch_set_control_mode(int mode);
int sv_touch_get_auto_attack(void);
void sv_touch_set_auto_attack(int enabled);

// Screen / lifecycle & live FPS telemetry.
void sv_sdl_notify_app_resign_active(int resigning);
int sv_sdl_is_resigning_active(void);
void sv_sdl_wait_until_active(void);
void sv_sdl_get_fps_snapshot(int *out_fps, int *out_frame_ms);

#ifdef __cplusplus
}
#endif

#endif // SVMONO_SDL_SHIM_H
