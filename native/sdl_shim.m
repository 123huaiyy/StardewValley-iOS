// SDL2 DesktopGL -> iOS UIKit / OpenGL ES 3.0 & Touch Input shim for Stardew Valley 1.6.15.

#import <Foundation/Foundation.h>
#import <UIKit/UIKit.h>
#import <QuartzCore/QuartzCore.h>
#import <CoreFoundation/CoreFoundation.h>
#import <OpenGLES/ES3/gl.h>
#import <objc/runtime.h>

#include "sdl_shim.h"
#include "gl_shim.h"
#include "ui/SVOverlayBridge.h"

#include <SDL.h>
#include <SDL_syswm.h>
#include <math.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <unistd.h>

extern void sv_blog(const char *fmt, ...) __attribute__((format(printf, 1, 2)));

// ---- Shared Window & Input State --------------------------------------------

static SDL_Window *g_main_window = NULL;
static int g_drawable_w = 1280;
static int g_drawable_h = 720;
static _Atomic int g_drawable_gen = 1;
static _Atomic int g_bounds_dirty = 0;
static int g_orientation_observers_installed = 0;
static int g_portrait_retry_frames = 0;
static int g_portrait_retry_attempts = 0;
static int g_touch_diag_budget = 3;
static _Atomic int g_render_res_mode = 0; // 0=Balanced HD 2x, 1=~720p, 2=Native Full, 3=~600p Ultra-Cool, 4=~1080p Sharp
static CGFloat g_target_scale = 0.0;
static _Atomic int g_live_fps = 0;
static _Atomic int g_live_frame_ms = 0;
static uint64_t g_fps_window_ns = 0;
static int g_fps_frames = 0;
static int g_mouse_x = 640;
static int g_mouse_y = 360;
static uint32_t g_mouse_buttons = 0;
// 1-frame mouse press latch: guarantees fast taps and 2-finger right-clicks are NEVER
// swallowed before Game1.Update() polls SDL_GetGlobalMouseState() (even at 25fps or 120fps).
static uint32_t g_mouse_latch_mask = 0;
static int g_mouse_latch_x = 640;
static int g_mouse_latch_y = 360;
static int g_mouse_latch_swaps = 0;
static uint32_t g_logic_frame_counter = 1;
static volatile int g_has_controller = 0;
static volatile int g_resigning_active = 0;
static volatile int g_control_mode = 0; // 0=Hybrid, 1=VirtualPad, 2=TapToMove
static volatile int g_auto_attack = 1;
static _Atomic int g_menu_active = 0;
static _Atomic int g_menu_right_tap_mode = 0;
static _Atomic int g_menu_pending_click = 0; // 0=none, 1=pending deciding, 2=left-drag, 3=right-hold
static uint32_t g_menu_pending_start_ticks = 0;
static float g_menu_pending_start_x = 0.0f;
static float g_menu_pending_start_y = 0.0f;
static uint32_t g_menu_smart_right_latch = 0;
static _Atomic int g_target_fps_mode = 0; // 0=60 FPS, 1=120 FPS, 2=40 FPS, 3=30 FPS
static _Atomic int g_auto_thermal_guard = 1; // 1=Auto cap FPS on Serious/Critical thermal state
static _Atomic int g_thermal_state = 0;      // 0=Nominal, 1=Fair, 2=Serious, 3=Critical
static uint64_t g_last_thermal_poll_ns = 0;
static int g_max_display_fps = 60;
static int g_view_scale_preset = 0;     // 0=Auto, 1=Large, 2=Handheld, 3=Wide, 4=UltraWide, 5=Custom
static float g_custom_zoom_level = 1.15f;
static float g_custom_ui_scale = 1.00f;
static int g_view_scale_version = 1;
static _Atomic int g_view_scale_version_atomic = 1;

// Multi-touch gesture tracking
typedef struct {
    int active;
    SDL_FingerID id;
    float start_x;
    float start_y;
    float cur_x;
    float cur_y;
    uint32_t down_ticks;
    uint32_t last_ticks;
    int moved_beyond_deadzone;
} FingerSlot;

#define MAX_FINGERS 4
static FingerSlot g_fingers[MAX_FINGERS];
static int g_pinch_active = 0;
static float g_pinch_last_dist = 0.0f;
static float g_two_finger_last_mid_y = 0.0f;
static float g_two_finger_scroll_accum = 0.0f;
static int g_two_finger_tap_candidate = 0;
static uint32_t g_two_finger_start_ticks = 0;
static _Atomic int g_active_finger_count = 0;
static _Atomic int g_touch_down_gen = 0;
static _Atomic int g_touch_up_gen = 0;
static _Atomic int g_controller_move_active = 0;
static int g_controller_left_x = 0;
static int g_controller_left_y = 0;

// Ring buffer for synthetic SDL events (from SwiftUI virtual controls / text input)
#define SYNTH_QUEUE_CAP 256
static pthread_mutex_t g_input_lock = PTHREAD_MUTEX_INITIALIZER;
static SDL_Event g_synth_queue[SYNTH_QUEUE_CAP];
static int g_synth_head = 0;
static int g_synth_tail = 0;
static _Atomic int g_synth_count = 0;

// Tap queue for managed Tap-to-Move
typedef struct {
    float x;
    float y;
    int fingers;
} TapEvent;

#define TAP_QUEUE_CAP 32
static TapEvent g_tap_queue[TAP_QUEUE_CAP];
static int g_tap_head = 0;
static int g_tap_tail = 0;
static _Atomic int g_tap_count = 0;
static float g_pending_zoom_delta = 0.0f;
static _Atomic int g_has_zoom_delta = 0;

// Virtual joystick & D-Pad WASD state + 1-frame keyboard press latch
static int g_joy_w = 0, g_joy_a = 0, g_joy_s = 0, g_joy_d = 0;
static _Atomic int g_wasd_key_mask = 0;
static uint32_t g_key_down_frame[SDL_NUM_SCANCODES];
static uint8_t g_key_is_held[SDL_NUM_SCANCODES];
static int32_t g_key_held_sym[SDL_NUM_SCANCODES];
#define DEFERRED_KEYUP_CAP 32
static SDL_Event g_deferred_keyups[DEFERRED_KEYUP_CAP];
static int g_deferred_keyup_count = 0;

static void synth_push_locked(const SDL_Event *ev) {
    int next = (g_synth_tail + 1) % SYNTH_QUEUE_CAP;
    if (next == g_synth_head)
        return; // full
    g_synth_queue[g_synth_tail] = *ev;
    g_synth_tail = next;
    atomic_fetch_add_explicit(&g_synth_count, 1, memory_order_release);
}

static int synth_pop(SDL_Event *out) {
    if (atomic_load_explicit(&g_synth_count, memory_order_acquire) == 0)
        return 0;
    pthread_mutex_lock(&g_input_lock);
    if (g_synth_head == g_synth_tail) {
        atomic_store_explicit(&g_synth_count, 0, memory_order_release);
        pthread_mutex_unlock(&g_input_lock);
        return 0;
    }
    *out = g_synth_queue[g_synth_head];
    g_synth_head = (g_synth_head + 1) % SYNTH_QUEUE_CAP;
    atomic_fetch_sub_explicit(&g_synth_count, 1, memory_order_release);
    pthread_mutex_unlock(&g_input_lock);
    return 1;
}

static void tap_push(float x, float y, int fingers) {
    pthread_mutex_lock(&g_input_lock);
    int next = (g_tap_tail + 1) % TAP_QUEUE_CAP;
    if (next != g_tap_head) {
        g_tap_queue[g_tap_tail].x = x;
        g_tap_queue[g_tap_tail].y = y;
        g_tap_queue[g_tap_tail].fingers = fingers;
        g_tap_tail = next;
        atomic_fetch_add_explicit(&g_tap_count, 1, memory_order_release);
    }
    pthread_mutex_unlock(&g_input_lock);
}

static uint32_t main_window_id(void) {
    return g_main_window ? SDL_GetWindowID(g_main_window) : 1;
}

// ---- Public Virtual Input API (called from SwiftUI) -------------------------

static void update_wasd_mask(int sdl_scancode, int pressed) {
    int bit = 0;
    if (sdl_scancode == SDL_SCANCODE_W) bit = 1;
    else if (sdl_scancode == SDL_SCANCODE_A) bit = 2;
    else if (sdl_scancode == SDL_SCANCODE_S) bit = 4;
    else if (sdl_scancode == SDL_SCANCODE_D) bit = 8;
    if (bit != 0) {
        if (pressed)
            atomic_fetch_or_explicit(&g_wasd_key_mask, bit, memory_order_release);
        else
            atomic_fetch_and_explicit(&g_wasd_key_mask, ~bit, memory_order_release);
    }
}

void sv_input_push_key(int sdl_scancode, int sdl_keycode, int pressed) {
    update_wasd_mask(sdl_scancode, pressed);

    SDL_Event ev;
    memset(&ev, 0, sizeof(ev));
    ev.type = pressed ? SDL_KEYDOWN : SDL_KEYUP;
    ev.key.timestamp = SDL_GetTicks();
    ev.key.windowID = main_window_id();
    ev.key.state = pressed ? SDL_PRESSED : SDL_RELEASED;
    ev.key.repeat = 0;
    ev.key.keysym.scancode = (SDL_Scancode)sdl_scancode;
    ev.key.keysym.sym = (SDL_Keycode)sdl_keycode;
    ev.key.keysym.mod = KMOD_NONE;

    pthread_mutex_lock(&g_input_lock);
    if (sdl_scancode >= 0 && sdl_scancode < SDL_NUM_SCANCODES) {
        if (pressed) {
            // Remove any stale deferred keyup for this scancode so rapid re-taps stay crisp.
            for (int i = 0; i < g_deferred_keyup_count; ) {
                if ((int)g_deferred_keyups[i].key.keysym.scancode == sdl_scancode) {
                    g_deferred_keyups[i] = g_deferred_keyups[--g_deferred_keyup_count];
                } else {
                    i++;
                }
            }
            g_key_down_frame[sdl_scancode] = g_logic_frame_counter;
            g_key_is_held[sdl_scancode] = 1;
            g_key_held_sym[sdl_scancode] = sdl_keycode;
            synth_push_locked(&ev);
        } else {
            int same_frame = g_key_is_held[sdl_scancode] && (g_key_down_frame[sdl_scancode] == g_logic_frame_counter);
            g_key_is_held[sdl_scancode] = 0;
            if (same_frame && g_deferred_keyup_count < DEFERRED_KEYUP_CAP) {
                // Defer same-frame KEYUP until after Game1.Update() sees KEYDOWN so fast virtual taps NEVER drop!
                g_deferred_keyups[g_deferred_keyup_count++] = ev;
            } else {
                synth_push_locked(&ev);
            }
        }
    } else {
        synth_push_locked(&ev);
    }
    pthread_mutex_unlock(&g_input_lock);
}

static void update_mouse_pos_locked(float norm_x, float norm_y) {
    if (norm_x < 0.0f) norm_x = 0.0f;
    if (norm_y < 0.0f) norm_y = 0.0f;
    if (norm_x > 1.0f) norm_x = 1.0f;
    if (norm_y > 1.0f) norm_y = 1.0f;

    int px = (int)lroundf(norm_x * (float)g_drawable_w);
    int py = (int)lroundf(norm_y * (float)g_drawable_h);
    if (px < 0) px = 0;
    if (py < 0) py = 0;
    if (px >= g_drawable_w) px = g_drawable_w - 1;
    if (py >= g_drawable_h) py = g_drawable_h - 1;
    g_mouse_x = px;
    g_mouse_y = py;
}

void sv_input_push_mouse_move(float norm_x, float norm_y) {
    // MonoGame DesktopGL polls SDL_GetGlobalMouseState() directly and ignores SDL_MOUSEMOTION
    // in SDL_PollEvent; updating g_mouse_x/y directly eliminates 120Hz/240Hz queue flooding!
    pthread_mutex_lock(&g_input_lock);
    update_mouse_pos_locked(norm_x, norm_y);
    pthread_mutex_unlock(&g_input_lock);
}

void sv_input_push_mouse_button(int button, int pressed, int use_current_pos, float norm_x, float norm_y) {
    uint32_t mask = SDL_BUTTON(button);
    pthread_mutex_lock(&g_input_lock);
    if (!use_current_pos) {
        update_mouse_pos_locked(norm_x, norm_y);
    }
    if (pressed) {
        g_mouse_buttons |= mask;
        g_mouse_latch_mask |= mask;
        g_mouse_latch_x = g_mouse_x;
        g_mouse_latch_y = g_mouse_y;
        g_mouse_latch_swaps = 0;
        if (button == SDL_BUTTON_LEFT) {
            g_menu_smart_right_latch = 0;
        }
    } else {
        g_mouse_buttons &= ~mask;
    }
    pthread_mutex_unlock(&g_input_lock);
}

void sv_input_consume_frame_latches(void) {
    pthread_mutex_lock(&g_input_lock);
    g_logic_frame_counter++;
    g_mouse_latch_mask = 0;
    g_mouse_latch_swaps = 0;
    g_menu_smart_right_latch = 0;
    for (int i = 0; i < g_deferred_keyup_count; i++) {
        synth_push_locked(&g_deferred_keyups[i]);
    }
    g_deferred_keyup_count = 0;
    pthread_mutex_unlock(&g_input_lock);
}

void sv_input_push_mouse_wheel(int wheel_y) {
    SDL_Event ev;
    memset(&ev, 0, sizeof(ev));
    ev.type = SDL_MOUSEWHEEL;
    ev.wheel.timestamp = SDL_GetTicks();
    ev.wheel.windowID = main_window_id();
    ev.wheel.which = 0;
    ev.wheel.x = 0;
    ev.wheel.y = wheel_y;
    ev.wheel.direction = SDL_MOUSEWHEEL_NORMAL;
    pthread_mutex_lock(&g_input_lock);
    synth_push_locked(&ev);
    pthread_mutex_unlock(&g_input_lock);
}

void sv_input_push_text(const char *utf8_text) {
    if (!utf8_text || !utf8_text[0])
        return;
    size_t len = strlen(utf8_text);
    size_t off = 0;
    while (off < len) {
        SDL_Event ev;
        memset(&ev, 0, sizeof(ev));
        ev.type = SDL_TEXTINPUT;
        ev.text.timestamp = SDL_GetTicks();
        ev.text.windowID = main_window_id();
        size_t chunk = len - off;
        if (chunk > sizeof(ev.text.text) - 1)
            chunk = sizeof(ev.text.text) - 1;
        // Avoid splitting a multi-byte UTF-8 sequence.
        while (chunk > 1 && off + chunk < len && (((unsigned char)utf8_text[off + chunk]) & 0xC0) == 0x80)
            chunk--;
        memcpy(ev.text.text, utf8_text + off, chunk);
        ev.text.text[chunk] = '\0';
        pthread_mutex_lock(&g_input_lock);
        synth_push_locked(&ev);
        pthread_mutex_unlock(&g_input_lock);
        off += chunk;
    }
}

void sv_input_set_joystick(float dx, float dy) {
    const float deadzone = 0.28f;
    int nw = (dy < -deadzone) ? 1 : 0;
    int ns = (dy > deadzone) ? 1 : 0;
    int na = (dx < -deadzone) ? 1 : 0;
    int nd = (dx > deadzone) ? 1 : 0;

    if (nw != g_joy_w) { g_joy_w = nw; sv_input_push_key(SDL_SCANCODE_W, SDLK_w, nw); }
    if (ns != g_joy_s) { g_joy_s = ns; sv_input_push_key(SDL_SCANCODE_S, SDLK_s, ns); }
    if (na != g_joy_a) { g_joy_a = na; sv_input_push_key(SDL_SCANCODE_A, SDLK_a, na); }
    if (nd != g_joy_d) { g_joy_d = nd; sv_input_push_key(SDL_SCANCODE_D, SDLK_d, nd); }
}

void sv_input_add_zoom_delta(float delta) {
    pthread_mutex_lock(&g_input_lock);
    g_pending_zoom_delta += delta;
    atomic_store_explicit(&g_has_zoom_delta, 1, memory_order_release);
    pthread_mutex_unlock(&g_input_lock);
}

int sv_touch_pop_tap(float *out_x, float *out_y, int *out_fingers) {
    if (atomic_load_explicit(&g_tap_count, memory_order_acquire) == 0)
        return 0;
    pthread_mutex_lock(&g_input_lock);
    if (g_tap_head == g_tap_tail) {
        atomic_store_explicit(&g_tap_count, 0, memory_order_release);
        pthread_mutex_unlock(&g_input_lock);
        return 0;
    }
    TapEvent t = g_tap_queue[g_tap_head];
    g_tap_head = (g_tap_head + 1) % TAP_QUEUE_CAP;
    atomic_fetch_sub_explicit(&g_tap_count, 1, memory_order_release);
    pthread_mutex_unlock(&g_input_lock);
    if (out_x) *out_x = t.x;
    if (out_y) *out_y = t.y;
    if (out_fingers) *out_fingers = t.fingers;
    return 1;
}

float sv_touch_consume_zoom_delta(void) {
    if (atomic_load_explicit(&g_has_zoom_delta, memory_order_acquire) == 0)
        return 0.0f;
    pthread_mutex_lock(&g_input_lock);
    float d = g_pending_zoom_delta;
    g_pending_zoom_delta = 0.0f;
    atomic_store_explicit(&g_has_zoom_delta, 0, memory_order_release);
    pthread_mutex_unlock(&g_input_lock);
    return d;
}

void sv_touch_get_drawable_size(int *out_w, int *out_h) {
    if (out_w) *out_w = g_drawable_w;
    if (out_h) *out_h = g_drawable_h;
}

int sv_touch_get_drawable_generation(void) {
    return atomic_load_explicit(&g_drawable_gen, memory_order_acquire);
}

int sv_touch_has_controller(void) { return g_has_controller; }
int sv_touch_is_movement_active(void) {
    return (g_joy_w || g_joy_a || g_joy_s || g_joy_d
            || atomic_load_explicit(&g_wasd_key_mask, memory_order_acquire) != 0
            || atomic_load_explicit(&g_controller_move_active, memory_order_acquire) != 0) ? 1 : 0;
}
int sv_touch_get_active_finger_count(void) {
    return atomic_load_explicit(&g_active_finger_count, memory_order_acquire);
}
int sv_touch_get_down_generation(void) {
    return atomic_load_explicit(&g_touch_down_gen, memory_order_acquire);
}
int sv_touch_get_up_generation(void) {
    return atomic_load_explicit(&g_touch_up_gen, memory_order_acquire);
}
void sv_touch_get_mouse_pos(int *out_x, int *out_y) {
    pthread_mutex_lock(&g_input_lock);
    int mx = g_mouse_x;
    int my = g_mouse_y;
    pthread_mutex_unlock(&g_input_lock);
    if (out_x) *out_x = mx;
    if (out_y) *out_y = my;
}
void sv_input_park_mouse_cursor(void) {
    pthread_mutex_lock(&g_input_lock);
    if (g_mouse_buttons == 0 && g_mouse_latch_mask == 0) {
        g_mouse_x = 0;
        g_mouse_y = 0;
    }
    pthread_mutex_unlock(&g_input_lock);
}
int sv_touch_get_control_mode(void) { return g_control_mode; }
void sv_touch_set_control_mode(int mode) { g_control_mode = mode; }
int sv_touch_get_auto_attack(void) { return g_auto_attack; }
void sv_touch_set_auto_attack(int enabled) { g_auto_attack = enabled ? 1 : 0; }
void sv_touch_set_menu_active(int active) {
    int norm = active ? 1 : 0;
    int prev = atomic_exchange_explicit(&g_menu_active, norm, memory_order_acq_rel);
    if (!norm) {
        atomic_store_explicit(&g_menu_right_tap_mode, 0, memory_order_release);
        if (atomic_load_explicit(&g_menu_pending_click, memory_order_acquire) == 3) {
            sv_input_push_mouse_button(SDL_BUTTON_RIGHT, 0, 1, 0, 0);
        }
        atomic_store_explicit(&g_menu_pending_click, 0, memory_order_release);
    }
    if (prev != norm) {
        sv_overlay_notify_menu_active(norm);
    }
}
int sv_touch_get_menu_active(void) {
    return atomic_load_explicit(&g_menu_active, memory_order_acquire);
}
void sv_touch_set_menu_right_tap_mode(int enabled) {
    atomic_store_explicit(&g_menu_right_tap_mode, enabled ? 1 : 0, memory_order_release);
}
int sv_touch_get_menu_right_tap_mode(void) {
    return atomic_load_explicit(&g_menu_right_tap_mode, memory_order_acquire);
}
int sv_touch_consume_smart_right_tap(int *out_x, int *out_y) {
    int hit = 0;
    int rx = 0, ry = 0;
    pthread_mutex_lock(&g_input_lock);
    if (g_menu_smart_right_latch != 0 && (g_mouse_latch_mask & SDL_BUTTON(SDL_BUTTON_RIGHT)) != 0) {
        g_menu_smart_right_latch = 0;
        rx = g_mouse_latch_x;
        ry = g_mouse_latch_y;
        hit = 1;
    } else {
        g_menu_smart_right_latch = 0;
    }
    pthread_mutex_unlock(&g_input_lock);
    if (hit) {
        if (out_x) *out_x = rx;
        if (out_y) *out_y = ry;
    }
    return hit;
}
void sv_touch_rewrite_latched_right_to_left(void) {
    pthread_mutex_lock(&g_input_lock);
    if (g_mouse_latch_mask & SDL_BUTTON(SDL_BUTTON_RIGHT)) {
        g_mouse_latch_mask &= ~SDL_BUTTON(SDL_BUTTON_RIGHT);
        g_mouse_latch_mask |= SDL_BUTTON(SDL_BUTTON_LEFT);
    }
    g_menu_smart_right_latch = 0;
    pthread_mutex_unlock(&g_input_lock);
}
static uint64_t sv_monotonic_ns(void) {
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (uint64_t)ts.tv_sec * 1000000000ULL + (uint64_t)ts.tv_nsec;
}

static int sv_refresh_thermal_state(void) {
    NSProcessInfoThermalState state = [[NSProcessInfo processInfo] thermalState];
    int s = (int)state;
    if (s < 0) s = 0;
    if (s > 3) s = 3;
    atomic_store_explicit(&g_thermal_state, s, memory_order_release);
    return s;
}

static CFRunLoopRef g_pacer_runloop = NULL;
static CFRunLoopSourceRef g_main_vsync_source = NULL;
static pthread_mutex_t g_pace_mutex = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t  g_pace_cond  = PTHREAD_COND_INITIALIZER;
static uint64_t        g_vsync_seq = 0;
static _Atomic uint64_t g_vsync_seq_atomic = 0;
static uint64_t        g_served_vsync_seq = 0;
static uint64_t        g_last_pace_wake_ns = 0;
static _Atomic int     g_pacer_started = 0;
static _Atomic int     g_pacer_ready = 0;
static _Atomic int     g_last_frame_paced = 0;
static _Atomic int     g_main_waiting_vsync = 0;
static _Atomic int     g_modal_active = 0;
static _Atomic int     g_modal_resumed = 0;
static _Atomic int     g_swap_interval = 1;
static int             g_pacer_applied_fps = 0;

static void sv_noop_vsync_source_perform(void *info) { (void)info; }

static void sv_ensure_main_vsync_source(void) {
    if (g_main_vsync_source != NULL)
        return;
    CFRunLoopSourceContext ctx;
    memset(&ctx, 0, sizeof(ctx));
    ctx.perform = sv_noop_vsync_source_perform;
    CFRunLoopSourceRef src = CFRunLoopSourceCreate(kCFAllocatorDefault, 0, &ctx);
    if (src) {
        CFRunLoopAddSource(CFRunLoopGetMain(), src, kCFRunLoopCommonModes);
        g_main_vsync_source = src;
    }
}

static void sv_wake_display_pacer_runloop(void) {
    CFRunLoopRef rl = g_pacer_runloop;
    if (rl) {
        CFRunLoopWakeUp(rl);
    }
}

static void sv_wake_display_pacer_waiters(void) {
    pthread_mutex_lock(&g_pace_mutex);
    pthread_cond_broadcast(&g_pace_cond);
    pthread_mutex_unlock(&g_pace_mutex);
    if (g_main_vsync_source) {
        CFRunLoopSourceSignal(g_main_vsync_source);
        CFRunLoopWakeUp(CFRunLoopGetMain());
    }
    sv_wake_display_pacer_runloop();
}

void sv_touch_set_target_fps_mode(int mode) {
    if (mode < 0 || mode > 3) mode = 0;
    atomic_store_explicit(&g_target_fps_mode, mode, memory_order_release);
    sv_wake_display_pacer_runloop();
}
int sv_touch_get_target_fps_mode(void) {
    return atomic_load_explicit(&g_target_fps_mode, memory_order_acquire);
}
int sv_sdl_get_max_display_fps(void) {
    return g_max_display_fps > 0 ? g_max_display_fps : 60;
}
void sv_touch_set_auto_thermal_guard(int enabled) {
    atomic_store_explicit(&g_auto_thermal_guard, enabled ? 1 : 0, memory_order_release);
    sv_wake_display_pacer_runloop();
}
int sv_touch_get_auto_thermal_guard(void) {
    return atomic_load_explicit(&g_auto_thermal_guard, memory_order_acquire);
}
int sv_sdl_get_thermal_state(void) {
    return atomic_load_explicit(&g_thermal_state, memory_order_acquire);
}
int sv_sdl_get_effective_target_fps(void) {
    int mode = atomic_load_explicit(&g_target_fps_mode, memory_order_acquire);
    int fps = 60;
    if (mode == 1) fps = 120;
    else if (mode == 2) fps = 40;
    else if (mode == 3) fps = 30;
    int max_disp = g_max_display_fps > 0 ? g_max_display_fps : 60;
    if (fps > max_disp) fps = max_disp;
    if (atomic_load_explicit(&g_auto_thermal_guard, memory_order_acquire)) {
        int th = atomic_load_explicit(&g_thermal_state, memory_order_acquire);
        if (th >= 3 && fps > 30) {
            fps = 30;
        } else if (th == 2 && fps > 40) {
            fps = 40;
        }
    }
    return fps;
}
int sv_touch_get_view_scale_version(void) {
    return atomic_load_explicit(&g_view_scale_version_atomic, memory_order_acquire);
}

void sv_touch_set_view_scale_preset(int preset, float custom_zoom, float custom_ui) {
    pthread_mutex_lock(&g_input_lock);
    if (preset < 0 || preset > 5) preset = 0;
    if (custom_zoom < 0.75f) custom_zoom = 0.75f;
    if (custom_zoom > 2.00f) custom_zoom = 2.00f;
    if (custom_ui < 0.75f) custom_ui = 0.75f;
    if (custom_ui > 1.50f) custom_ui = 1.50f;
    g_view_scale_preset = preset;
    g_custom_zoom_level = custom_zoom;
    g_custom_ui_scale = custom_ui;
    g_view_scale_version++;
    atomic_store_explicit(&g_view_scale_version_atomic, g_view_scale_version, memory_order_release);
    pthread_mutex_unlock(&g_input_lock);
}

int sv_touch_get_view_scale_config(int *out_preset, float *out_custom_zoom, float *out_custom_ui, int *out_version) {
    pthread_mutex_lock(&g_input_lock);
    if (out_preset) *out_preset = g_view_scale_preset;
    if (out_custom_zoom) *out_custom_zoom = g_custom_zoom_level;
    if (out_custom_ui) *out_custom_ui = g_custom_ui_scale;
    if (out_version) *out_version = g_view_scale_version;
    pthread_mutex_unlock(&g_input_lock);
    return 1;
}

int sv_touch_sync_view_scale_from_game(int preset, float custom_zoom, float custom_ui) {
    pthread_mutex_lock(&g_input_lock);
    if (preset < 0 || preset > 5) preset = 5;
    if (custom_zoom < 0.75f) custom_zoom = 0.75f;
    if (custom_zoom > 2.00f) custom_zoom = 2.00f;
    if (custom_ui < 0.75f) custom_ui = 0.75f;
    if (custom_ui > 1.50f) custom_ui = 1.50f;
    g_view_scale_preset = preset;
    g_custom_zoom_level = custom_zoom;
    g_custom_ui_scale = custom_ui;
    int new_ver = ++g_view_scale_version;
    atomic_store_explicit(&g_view_scale_version_atomic, new_ver, memory_order_release);
    int sp = g_view_scale_preset;
    float sz = g_custom_zoom_level;
    float su = g_custom_ui_scale;
    pthread_mutex_unlock(&g_input_lock);
    sv_overlay_sync_view_scale(sp, sz, su);
    return new_ver;
}

void sv_touch_set_render_resolution_mode(int mode) {
    if (mode < 0 || mode > 4) mode = 0;
    atomic_store_explicit(&g_render_res_mode, mode, memory_order_release);
    atomic_store_explicit(&g_bounds_dirty, 1, memory_order_release);
}

int sv_touch_get_render_resolution_mode(void) {
    return atomic_load_explicit(&g_render_res_mode, memory_order_acquire);
}
// Forward declarations for orientation & drawable sync helpers.
static void sv_reset_touch_state(void);
static void sv_sync_window_and_drawable(SDL_Window *window, int emit_resize_if_changed);
static void sv_request_landscape_orientation(UIWindow *uiWin, int wait_ms);

static UIWindow *sv_get_uikit_window(SDL_Window *window) {
    SDL_Window *w = window ? window : g_main_window;
    if (!w) return nil;
    SDL_SysWMinfo wm;
    SDL_VERSION(&wm.version);
    if (SDL_GetWindowWMInfo(w, &wm) && wm.subsystem == SDL_SYSWM_UIKIT)
        return wm.info.uikit.window;
    return nil;
}

static void bring_overlay_to_front_for_window(SDL_Window *window) {
    UIWindow *uiWin = sv_get_uikit_window(window);
    sv_overlay_bring_to_front(uiWin ? (__bridge void *)uiWin : NULL);
}

// ---- Forced Landscape Orientation (iOS 16-27 & LiveContainer) ---------------

static Class g_hooked_delegate_cls = Nil;
static Class g_hooked_vc_cls = Nil;

static UIInterfaceOrientationMask sv_app_supported_orientations_imp(
    id self, SEL _cmd, UIApplication *application, UIWindow *window)
{
    (void)self; (void)_cmd; (void)application; (void)window;
    return UIInterfaceOrientationMaskLandscape;
}

static UIInterfaceOrientation sv_vc_preferred_orientation_imp(id self, SEL _cmd) {
    (void)self; (void)_cmd;
    return UIInterfaceOrientationLandscapeRight;
}

static void sv_install_landscape_delegate_hook(void) {
    if (!pthread_main_np()) return;
    @autoreleasepool {
        id<UIApplicationDelegate> delegate = [UIApplication sharedApplication].delegate;
        if (!delegate) return;
        Class cls = object_getClass(delegate);
        if (!cls || cls == g_hooked_delegate_cls) return;
        SEL sel = @selector(application:supportedInterfaceOrientationsForWindow:);
        char types[32];
        snprintf(types, sizeof(types), "%s@:@@", @encode(UIInterfaceOrientationMask));
        class_replaceMethod(cls, sel, (IMP)sv_app_supported_orientations_imp, types);
        g_hooked_delegate_cls = cls;
        sv_blog("sv_orientation: installed Landscape-only delegate hook on %s", class_getName(cls));
    }
}

static void sv_install_vc_orientation_hook(UIViewController *vc) {
    if (!vc || !pthread_main_np()) return;
    Class cls = object_getClass(vc);
    if (!cls || cls == g_hooked_vc_cls) return;
    SEL prefSel = @selector(preferredInterfaceOrientationForPresentation);
    char types[32];
    snprintf(types, sizeof(types), "%s@:", @encode(UIInterfaceOrientation));
    class_replaceMethod(cls, prefSel, (IMP)sv_vc_preferred_orientation_imp, types);
    g_hooked_vc_cls = cls;
}

static UIWindowScene *sv_ensure_window_scene(UIWindow *uiWin) {
    if (uiWin && uiWin.windowScene)
        return uiWin.windowScene;
    UIWindowScene *best = nil;
    for (UIScene *s in [UIApplication sharedApplication].connectedScenes) {
        if (![s isKindOfClass:[UIWindowScene class]]) continue;
        UIWindowScene *ws = (UIWindowScene *)s;
        if (!best || ws.activationState == UISceneActivationStateForegroundActive) {
            best = ws;
            if (ws.activationState == UISceneActivationStateForegroundActive)
                break;
        }
    }
    if (uiWin && !uiWin.windowScene && best) {
        uiWin.windowScene = best;
    }
    return best;
}

static void sv_install_orientation_observers(void) {
    if (g_orientation_observers_installed || !pthread_main_np())
        return;
    g_orientation_observers_installed = 1;
    NSNotificationCenter *nc = [NSNotificationCenter defaultCenter];
    [nc addObserverForName:UIDeviceOrientationDidChangeNotification
                    object:nil
                     queue:NSOperationQueue.mainQueue
                usingBlock:^(NSNotification *note) {
        (void)note;
        atomic_store_explicit(&g_bounds_dirty, 1, memory_order_release);
    }];
    [nc addObserverForName:UISceneDidActivateNotification
                    object:nil
                     queue:NSOperationQueue.mainQueue
                usingBlock:^(NSNotification *note) {
        (void)note;
        atomic_store_explicit(&g_bounds_dirty, 1, memory_order_release);
    }];
}

static void sv_request_landscape_orientation(UIWindow *uiWin, int wait_ms) {
    if (!pthread_main_np()) return;
    @autoreleasepool {
        sv_install_landscape_delegate_hook();
        if (uiWin && uiWin.rootViewController) {
            sv_install_vc_orientation_hook(uiWin.rootViewController);
        }
        UIWindowScene *scene = sv_ensure_window_scene(uiWin);
        if (uiWin && uiWin.rootViewController) {
            if (@available(iOS 16.0, *)) {
                [uiWin.rootViewController setNeedsUpdateOfSupportedInterfaceOrientations];
            }
        }

        BOOL sceneLandscape = (scene != nil) && UIInterfaceOrientationIsLandscape(scene.interfaceOrientation);
        BOOL winLandscape = (uiWin != nil) && (uiWin.bounds.size.width > uiWin.bounds.size.height);
        if (sceneLandscape && (!uiWin || winLandscape)) {
            return;
        }

        if (@available(iOS 16.0, *)) {
            if (scene) {
                // When currently portrait (e.g. LiveContainer host scene or iOS Portrait Lock ON),
                // requesting LandscapeRight immediately rotates out of portrait while
                // supportedInterfaceOrientations still allows both LandscapeLeft and LandscapeRight.
                UIInterfaceOrientationMask firstMask = (wait_ms > 0)
                    ? UIInterfaceOrientationMaskLandscape
                    : UIInterfaceOrientationMaskLandscapeRight;
                UIWindowSceneGeometryPreferencesIOS *prefs =
                    [[UIWindowSceneGeometryPreferencesIOS alloc] initWithInterfaceOrientations:firstMask];
                [scene requestGeometryUpdateWithPreferences:prefs errorHandler:^(NSError *error) {
                    if (error) {
                        sv_blog("sv_orientation: geometry update (mask=0x%lx) note: %s",
                                (unsigned long)firstMask, error.localizedDescription.UTF8String);
                    }
                }];
            }
        }

        if (wait_ms > 0 && uiWin) {
            int elapsed = 0;
            int escalated = 0;
            while (elapsed < wait_ms) {
                CFRunLoopRunInMode(kCFRunLoopDefaultMode, 0.01, false);
                elapsed += 10;

                if (scene) {
                    id<UICoordinateSpace> cs = scene.coordinateSpace;
                    CGRect sb = cs ? cs.bounds : CGRectZero;
                    if (sb.size.width > 0 && sb.size.height > 0 && !CGRectEqualToRect(uiWin.frame, sb)) {
                        uiWin.frame = sb;
                        [uiWin layoutIfNeeded];
                    }
                }

                BOOL nowSceneLand = (scene == nil) || UIInterfaceOrientationIsLandscape(scene.interfaceOrientation);
                BOOL nowWinLand = (uiWin.bounds.size.width > uiWin.bounds.size.height);
                if (nowSceneLand && nowWinLand) {
                    break;
                }

                // If generic Landscape mask didn't break Portrait Orientation Lock within 80ms,
                // escalate once to explicit LandscapeRight.
                if (!escalated && elapsed >= 80 && scene) {
                    escalated = 1;
                    if (@available(iOS 16.0, *)) {
                        if (uiWin.rootViewController) {
                            [uiWin.rootViewController setNeedsUpdateOfSupportedInterfaceOrientations];
                        }
                        UIWindowSceneGeometryPreferencesIOS *prefsR =
                            [[UIWindowSceneGeometryPreferencesIOS alloc]
                                initWithInterfaceOrientations:UIInterfaceOrientationMaskLandscapeRight];
                        [scene requestGeometryUpdateWithPreferences:prefsR errorHandler:^(NSError *error) {
                            if (error) {
                                sv_blog("sv_orientation: LandscapeRight escalation note: %s",
                                        error.localizedDescription.UTF8String);
                            }
                        }];
                    }
                }
            }
            sv_blog("sv_orientation: post-request win=%.0fx%.0f sceneOrient=%ld waited=%dms",
                    (double)uiWin.bounds.size.width, (double)uiWin.bounds.size.height,
                    scene ? (long)scene.interfaceOrientation : -1L, elapsed);
        }
    }
}

void sv_sdl_notify_window_bounds_changed(void) {
    atomic_store_explicit(&g_bounds_dirty, 1, memory_order_release);
}

void sv_sdl_reset_touches(void) {
    if (pthread_main_np()) {
        sv_reset_touch_state();
    } else {
        dispatch_async(dispatch_get_main_queue(), ^{
            sv_reset_touch_state();
        });
    }
}

void sv_sdl_set_modal_active(int active) {
    int prev = atomic_exchange_explicit(&g_modal_active, active ? 1 : 0, memory_order_acq_rel);
    if (active) {
        sv_sdl_reset_touches();
        sv_wake_display_pacer_runloop();
    } else if (prev) {
        g_last_pace_wake_ns = 0;
        atomic_store_explicit(&g_modal_resumed, 1, memory_order_release);
        atomic_store_explicit(&g_bounds_dirty, 1, memory_order_release);
        sv_sdl_reset_touches();
        sv_wake_display_pacer_waiters();
    }
}

int sv_sdl_consume_modal_resumed(void) {
    return atomic_exchange_explicit(&g_modal_resumed, 0, memory_order_acq_rel);
}

void sv_sdl_notify_app_resign_active(int resigning) {
    if (resigning) {
        g_resigning_active = 1;
        sv_wake_display_pacer_waiters();
        sv_sdl_reset_touches();
        // Drain any pending OpenGL ES work immediately on the main thread while GPU access is still allowed.
        if (pthread_main_np() && SDL_GL_GetCurrentContext() != NULL) {
            glFinish();
        }
    } else {
        g_resigning_active = 0;
        sv_refresh_thermal_state();
        atomic_store_explicit(&g_bounds_dirty, 1, memory_order_release);
        sv_wake_display_pacer_waiters();
        if (pthread_main_np()) {
            [UIApplication sharedApplication].idleTimerDisabled = YES;
            UIWindow *uiWin = sv_get_uikit_window(g_main_window);
            sv_request_landscape_orientation(uiWin, 0);
            sv_sync_window_and_drawable(g_main_window, 1);
            bring_overlay_to_front_for_window(g_main_window);
        } else {
            dispatch_async(dispatch_get_main_queue(), ^{
                [UIApplication sharedApplication].idleTimerDisabled = YES;
                UIWindow *uiWin = sv_get_uikit_window(g_main_window);
                sv_request_landscape_orientation(uiWin, 0);
                sv_sync_window_and_drawable(g_main_window, 1);
                bring_overlay_to_front_for_window(g_main_window);
            });
        }
    }
}

int sv_sdl_is_resigning_active(void) { return g_resigning_active; }

void sv_sdl_get_fps_snapshot(int *out_fps, int *out_frame_ms) {
    if (out_fps) *out_fps = atomic_load(&g_live_fps);
    if (out_frame_ms) *out_frame_ms = atomic_load(&g_live_frame_ms);
}

static int sv_load_render_res_mode(void) {
    @autoreleasepool {
        const char *docs = sv_bridge_get_documents_dir();
        if (!docs || !docs[0]) return 0;
        NSString *path = [[NSString stringWithUTF8String:docs] stringByAppendingPathComponent:@"sv_touch_config.json"];
        NSData *data = [NSData dataWithContentsOfFile:path];
        if (!data) return 0;
        NSDictionary *dict = [NSJSONSerialization JSONObjectWithData:data options:0 error:nil];
        if ([dict isKindOfClass:[NSDictionary class]]) {
            NSNumber *n = dict[@"renderResolutionMode"];
            if ([n isKindOfClass:[NSNumber class]]) {
                int v = n.intValue;
                if (v >= 0 && v <= 4) return v;
            }
        }
    }
    return 0;
}

static CGFloat sv_compute_target_scale_for_mode(int mode, UIScreen *scr) {
    if (!scr) scr = [UIScreen mainScreen];
    CGFloat nativeScale = scr.nativeScale > 0.0 ? scr.nativeScale : scr.scale;
    if (nativeScale <= 0.0) nativeScale = 2.0;
    CGRect pts = scr.bounds;
    CGFloat ptsH = fmin(pts.size.width, pts.size.height);
    if (ptsH < 240.0) ptsH = 440.0;

    if (mode == 2) {
        // Mode 2: Native full Retina (e.g. 3x -> ~1320p on Pro Max, 2x -> ~828p on 2x devices)
        return nativeScale;
    }
    if (mode == 4) {
        // Mode 4: Crisp ~1080p FHD (middle tier on 3x Pro screens; caps at nativeScale on 2x devices)
        CGFloat desired = round((1080.0 / ptsH) * 20.0) / 20.0;
        CGFloat floor2x = fmin(2.0, nativeScale);
        if (desired < floor2x) desired = floor2x;
        if (desired > nativeScale) desired = nativeScale;
        return desired;
    }
    if (mode == 1) {
        // Mode 1: Power-save ~720p (effective on BOTH 2x and 3x screens)
        CGFloat desired = round((720.0 / ptsH) * 20.0) / 20.0;
        if (desired < 1.0) desired = 1.0;
        if (desired > nativeScale) desired = nativeScale;
        return desired;
    }
    if (mode == 3) {
        // Mode 3: Ultra-cool ~600p (minimum vertical height keeping Stardew menus unclipped at 0.75 UI scale)
        CGFloat desired = round((600.0 / ptsH) * 20.0) / 20.0;
        if (desired < 1.0) desired = 1.0;
        if ((ptsH * desired) < 596.0 && (ptsH * nativeScale) >= 600.0) {
            desired = ceil((600.0 / ptsH) * 20.0) / 20.0;
        }
        if (desired > nativeScale) desired = nativeScale;
        return desired;
    }
    // Mode 0 (Default: Balanced HD 2x):
    return fmin(2.0, nativeScale);
}

static CGFloat sv_compute_target_scale_for_screen(UIScreen *scr) {
    int mode = atomic_load_explicit(&g_render_res_mode, memory_order_acquire);
    return sv_compute_target_scale_for_mode(mode, scr);
}

void sv_sdl_get_resolution_preview(int mode, int *out_w, int *out_h, float *out_scale) {
    @autoreleasepool {
        UIScreen *scr = [UIScreen mainScreen];
        CGRect pts = scr.bounds;
        CGFloat pw = fmax(pts.size.width, pts.size.height);
        CGFloat ph = fmin(pts.size.width, pts.size.height);
        CGFloat sc = sv_compute_target_scale_for_mode(mode, scr);
        int rw = (int)llround(pw * sc);
        int rh = (int)llround(ph * sc);
        if (out_w) *out_w = rw;
        if (out_h) *out_h = rh;
        if (out_scale) *out_scale = (float)sc;
    }
}

static CGFloat sv_compute_target_scale(void) {
    return sv_compute_target_scale_for_screen([UIScreen mainScreen]);
}

static UIView *sv_find_eagl_view(UIView *root) {
    if (!root) return nil;
    if ([root.layer isKindOfClass:[CAEAGLLayer class]])
        return root;
    for (UIView *sub in root.subviews) {
        UIView *hit = sv_find_eagl_view(sub);
        if (hit) return hit;
    }
    return nil;
}

static void sv_push_synthetic_window_resize(SDL_Window *window, int w, int h) {
    if (!window || w <= 0 || h <= 0) return;
    uint32_t winId = SDL_GetWindowID(window);
    uint32_t now = SDL_GetTicks();

    SDL_Event ev1;
    memset(&ev1, 0, sizeof(ev1));
    ev1.type = SDL_WINDOWEVENT;
    ev1.window.timestamp = now;
    ev1.window.windowID = winId;
    ev1.window.event = SDL_WINDOWEVENT_SIZE_CHANGED;
    ev1.window.data1 = w;
    ev1.window.data2 = h;

    SDL_Event ev2 = ev1;
    ev2.window.event = SDL_WINDOWEVENT_RESIZED;

    pthread_mutex_lock(&g_input_lock);
    synth_push_locked(&ev1);
    synth_push_locked(&ev2);
    pthread_mutex_unlock(&g_input_lock);
}

static void sv_sync_window_and_drawable(SDL_Window *window, int emit_resize_if_changed) {
    SDL_Window *win = window ? window : g_main_window;
    if (!win) return;
    if (atomic_load_explicit(&g_modal_active, memory_order_acquire))
        return;
    atomic_store_explicit(&g_bounds_dirty, 0, memory_order_release);

    @autoreleasepool {
        SDL_SysWMinfo wm;
        SDL_VERSION(&wm.version);
        int hasWm = (SDL_GetWindowWMInfo(win, &wm) && wm.subsystem == SDL_SYSWM_UIKIT);
        UIWindow *uiWin = hasWm ? wm.info.uikit.window : nil;
        UIWindowScene *scene = uiWin ? sv_ensure_window_scene(uiWin) : nil;

        if (uiWin && scene) {
            id<UICoordinateSpace> cs = scene.coordinateSpace;
            CGRect sb = cs ? cs.bounds : CGRectZero;
            if (sb.size.width > 0.0 && sb.size.height > 0.0 &&
                (fabs(uiWin.frame.size.width - sb.size.width) > 0.5 ||
                 fabs(uiWin.frame.size.height - sb.size.height) > 0.5 ||
                 fabs(uiWin.frame.origin.x - sb.origin.x) > 0.5 ||
                 fabs(uiWin.frame.origin.y - sb.origin.y) > 0.5)) {
                uiWin.frame = sb;
                [uiWin layoutIfNeeded];
            }
        }

        CGFloat desiredScale = sv_compute_target_scale_for_screen(uiWin ? uiWin.screen : [UIScreen mainScreen]);
        if (desiredScale > 0.0) {
            g_target_scale = desiredScale;
        }

        UIView *glView = nil;
        if (uiWin) {
            glView = sv_find_eagl_view(uiWin.rootViewController.view);
            if (!glView)
                glView = sv_find_eagl_view(uiWin);
        }

        int dw = 0, dh = 0;
        if (glView && glView.window != nil && uiWin) {
            CGRect targetFrame = glView.superview ? glView.superview.bounds : uiWin.bounds;
            BOOL frameChanged = NO;
            if (targetFrame.size.width > 0.0 && targetFrame.size.height > 0.0 &&
                (fabs(glView.frame.size.width - targetFrame.size.width) > 0.5 ||
                 fabs(glView.frame.size.height - targetFrame.size.height) > 0.5 ||
                 fabs(glView.frame.origin.x - targetFrame.origin.x) > 0.5 ||
                 fabs(glView.frame.origin.y - targetFrame.origin.y) > 0.5)) {
                glView.frame = targetFrame;
                [glView setNeedsLayout];
                [glView layoutIfNeeded];
                frameChanged = YES;
            }

            BOOL scaleChanged = NO;
            if (g_target_scale > 0.0 &&
                (fabs(glView.contentScaleFactor - g_target_scale) > 0.01 ||
                 fabs(glView.layer.contentsScale - g_target_scale) > 0.01)) {
                glView.contentScaleFactor = g_target_scale;
                glView.layer.contentsScale = g_target_scale;
                glView.layer.magnificationFilter = kCAFilterLinear;
                scaleChanged = YES;
            }

            SDL_GL_GetDrawableSize(win, &dw, &dh);
            int expW = (int)llround(glView.bounds.size.width * glView.contentScaleFactor);
            int expH = (int)llround(glView.bounds.size.height * glView.contentScaleFactor);
            if (!g_resigning_active && SDL_GL_GetCurrentContext() != NULL &&
                (frameChanged || scaleChanged ||
                 (expW > 0 && expH > 0 && (abs(dw - expW) > 2 || abs(dh - expH) > 2)))) {
                SEL updSel = NSSelectorFromString(@"updateFrame");
                if ([glView respondsToSelector:updSel]) {
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Warc-performSelector-leaks"
                    [glView performSelector:updSel];
#pragma clang diagnostic pop
                }
                sv_gl_invalidate_state_cache();
                SDL_GL_GetDrawableSize(win, &dw, &dh);
                SDL_VERSION(&wm.version);
                hasWm = (SDL_GetWindowWMInfo(win, &wm) && wm.subsystem == SDL_SYSWM_UIKIT);
            }
            // IMPORTANT: Once SDL_uikitopenglview exists, ALWAYS trust its real EAGL backing
            // dimensions (NEVER swap dw/dh!). Lying about portrait vs landscape causes MonoGame
            // to render a landscape viewport into a portrait renderbuffer (left half-screen clip)
            // and shifts touch coordinates off-axis.
        } else {
            // Before SDL_GL_CreateContext creates the EAGL renderbuffer, use the real UIWindow
            // bounds if already landscape, else landscape screen dimensions so GraphicsAdapter
            // seeds landscape display modes from frame 0.
            CGRect pts = (uiWin && uiWin.bounds.size.width > 0.0 && uiWin.bounds.size.height > 0.0)
                ? uiWin.bounds
                : [UIScreen mainScreen].bounds;
            CGFloat sc = g_target_scale > 0.0 ? g_target_scale : [UIScreen mainScreen].nativeScale;
            dw = (int)llround(fmax(pts.size.width, pts.size.height) * sc);
            dh = (int)llround(fmin(pts.size.width, pts.size.height) * sc);
        }

        if (hasWm && wm.info.uikit.framebuffer != 0) {
            sv_gl_set_default_fbo(wm.info.uikit.framebuffer, wm.info.uikit.resolveFramebuffer);
        }

        if (dw > 0 && dh > 0) {
            int changed = (dw != g_drawable_w || dh != g_drawable_h);
            int old_w = g_drawable_w;
            int old_h = g_drawable_h;
            g_drawable_w = dw;
            g_drawable_h = dh;
            sv_gl_set_drawable_size(dw, dh);
            if (g_mouse_x >= dw) g_mouse_x = dw - 1;
            if (g_mouse_y >= dh) g_mouse_y = dh - 1;
            if (g_mouse_x < 0) g_mouse_x = 0;
            if (g_mouse_y < 0) g_mouse_y = 0;

            if (changed) {
                atomic_fetch_add_explicit(&g_drawable_gen, 1, memory_order_release);
                g_touch_diag_budget = 3;
                sv_reset_touch_state();
                if (uiWin) {
                    sv_overlay_bring_to_front((__bridge void *)uiWin);
                }
                sv_blog("sv_sync_drawable: %dx%d -> %dx%d (win=%.0fx%.0f, gl=%.0fx%.0f, scale=%.2fx, orient=%ld)",
                        old_w, old_h, dw, dh,
                        uiWin ? (double)uiWin.bounds.size.width : 0.0,
                        uiWin ? (double)uiWin.bounds.size.height : 0.0,
                        glView ? (double)glView.bounds.size.width : 0.0,
                        glView ? (double)glView.bounds.size.height : 0.0,
                        glView ? (double)glView.contentScaleFactor : (double)g_target_scale,
                        scene ? (long)scene.interfaceOrientation : -1L);
                if (emit_resize_if_changed) {
                    sv_push_synthetic_window_resize(win, dw, dh);
                }
            }
        }
    }
}

void sv_sdl_wait_until_active(void) {
    if (!g_resigning_active)
        return;
    if (pthread_main_np()) {
        if (SDL_GL_GetCurrentContext() != NULL) {
            glFinish();
        }
        sv_blog("pausing GL/game loop while app is inactive or in background");
        int steady_active_ticks = 0;
        while (g_resigning_active) {
            @autoreleasepool {
                CFRunLoopRunInMode(kCFRunLoopDefaultMode, 0.05, false);
                if ([UIApplication sharedApplication].applicationState == UIApplicationStateActive) {
                    if (++steady_active_ticks >= 8) {
                        g_resigning_active = 0;
                        break;
                    }
                } else {
                    steady_active_ticks = 0;
                }
            }
        }
        sv_blog("resuming GL/game loop after returning to foreground");
        [UIApplication sharedApplication].idleTimerDisabled = YES;
        UIWindow *uiWin = sv_get_uikit_window(g_main_window);
        sv_request_landscape_orientation(uiWin, 0);
        sv_sync_window_and_drawable(g_main_window, 1);
        bring_overlay_to_front_for_window(g_main_window);
    } else {
        while (g_resigning_active) {
            usleep(50000);
        }
    }
}

// ---- Finger Gesture -> Mouse / Pinch / Tap Translation ----------------------

static void sv_reset_touch_state(void) {
    memset(g_fingers, 0, sizeof(g_fingers));
    atomic_store_explicit(&g_active_finger_count, 0, memory_order_release);
    g_pinch_active = 0;
    g_two_finger_scroll_accum = 0.0f;
    g_two_finger_tap_candidate = 0;
    atomic_store_explicit(&g_menu_pending_click, 0, memory_order_release);
    sv_input_set_joystick(0.0f, 0.0f);
    atomic_store_explicit(&g_wasd_key_mask, 0, memory_order_release);

    pthread_mutex_lock(&g_input_lock);
    g_mouse_buttons = 0;
    g_mouse_latch_mask = 0;
    g_mouse_latch_swaps = 0;
    g_menu_smart_right_latch = 0;
    for (int i = 0; i < g_deferred_keyup_count; i++) {
        synth_push_locked(&g_deferred_keyups[i]);
    }
    g_deferred_keyup_count = 0;
    uint32_t now_ts = SDL_GetTicks();
    uint32_t win_id = main_window_id();
    for (int sc = 0; sc < SDL_NUM_SCANCODES; sc++) {
        if (g_key_is_held[sc]) {
            g_key_is_held[sc] = 0;
            SDL_Event ev;
            memset(&ev, 0, sizeof(ev));
            ev.type = SDL_KEYUP;
            ev.key.timestamp = now_ts;
            ev.key.windowID = win_id;
            ev.key.state = SDL_RELEASED;
            ev.key.repeat = 0;
            ev.key.keysym.scancode = (SDL_Scancode)sc;
            ev.key.keysym.sym = (SDL_Keycode)g_key_held_sym[sc];
            ev.key.keysym.mod = KMOD_NONE;
            synth_push_locked(&ev);
        }
    }
    pthread_mutex_unlock(&g_input_lock);
}

static int count_active_fingers(void) {
    int n = 0;
    for (int i = 0; i < MAX_FINGERS; i++)
        if (g_fingers[i].active) n++;
    return n;
}

static void prune_stale_fingers(SDL_TouchID touch_id, SDL_FingerID ignore_id, uint32_t now_ticks) {
    int live_count = (touch_id != 0) ? SDL_GetNumTouchFingers(touch_id) : -1;
    int pruned = 0;
    for (int i = 0; i < MAX_FINGERS; i++) {
        if (!g_fingers[i].active)
            continue;
        if (g_fingers[i].id == ignore_id)
            continue;
        int still_live = 0;
        if (live_count >= 0) {
            for (int j = 0; j < live_count; j++) {
                SDL_Finger *f = SDL_GetTouchFinger(touch_id, j);
                if (f && f->id == g_fingers[i].id) {
                    still_live = 1;
                    break;
                }
            }
            if (!still_live) {
                g_fingers[i].active = 0;
                pruned = 1;
                continue;
            }
        }
        if ((uint32_t)(now_ticks - g_fingers[i].last_ticks) > 1500u) {
            g_fingers[i].active = 0;
            pruned = 1;
        }
    }
    if (pruned) {
        int remaining = count_active_fingers();
        atomic_store_explicit(&g_active_finger_count, remaining, memory_order_release);
        if (remaining < 2) {
            g_pinch_active = 0;
            g_two_finger_scroll_accum = 0.0f;
            g_two_finger_tap_candidate = 0;
        }
    }
}

static int find_finger(SDL_FingerID id) {
    for (int i = 0; i < MAX_FINGERS; i++)
        if (g_fingers[i].active && g_fingers[i].id == id) return i;
    return -1;
}

static int alloc_finger(SDL_FingerID id) {
    for (int i = 0; i < MAX_FINGERS; i++) {
        if (!g_fingers[i].active) {
            memset(&g_fingers[i], 0, sizeof(g_fingers[i]));
            g_fingers[i].active = 1;
            g_fingers[i].id = id;
            return i;
        }
    }
    return -1;
}

static float two_finger_dist(void) {
    int idx[2] = {-1, -1};
    int k = 0;
    for (int i = 0; i < MAX_FINGERS && k < 2; i++)
        if (g_fingers[i].active) idx[k++] = i;
    if (k < 2) return 0.0f;
    float dx = g_fingers[idx[0]].cur_x - g_fingers[idx[1]].cur_x;
    float dy = g_fingers[idx[0]].cur_y - g_fingers[idx[1]].cur_y;
    return sqrtf(dx * dx + dy * dy);
}

static float two_finger_mid_y(void) {
    int idx[2] = {-1, -1};
    int k = 0;
    for (int i = 0; i < MAX_FINGERS && k < 2; i++)
        if (g_fingers[i].active) idx[k++] = i;
    if (k < 2) return 0.0f;
    return 0.5f * (g_fingers[idx[0]].cur_y + g_fingers[idx[1]].cur_y);
}

static float normalized_touch_dist_min_axis(float x1, float y1, float x2, float y2) {
    float w = (g_drawable_w > 0) ? (float)g_drawable_w : 1280.0f;
    float h = (g_drawable_h > 0) ? (float)g_drawable_h : 720.0f;
    float min_dim = (w < h) ? w : h;
    float dx_px = (x2 - x1) * w;
    float dy_px = (y2 - y1) * h;
    return hypotf(dx_px, dy_px) / min_dim;
}

static void check_menu_long_press(void) {
    if (atomic_load_explicit(&g_menu_pending_click, memory_order_acquire) != 1)
        return;
    if (atomic_load_explicit(&g_menu_active, memory_order_acquire) == 0) {
        atomic_store_explicit(&g_menu_pending_click, 0, memory_order_release);
        return;
    }
    if (count_active_fingers() != 1 || g_pinch_active)
        return;
    uint32_t held_ms = SDL_GetTicks() - g_menu_pending_start_ticks;
    if (held_ms >= 240u) {
        atomic_store_explicit(&g_menu_pending_click, 3, memory_order_release);
        sv_input_push_mouse_button(SDL_BUTTON_RIGHT, 1, 0, g_menu_pending_start_x, g_menu_pending_start_y);
        sv_overlay_haptic_light();
    }
}

static void handle_finger_event(const SDL_Event *ev) {
    uint32_t now = SDL_GetTicks();
    if (ev->type == SDL_FINGERDOWN) {
        prune_stale_fingers(ev->tfinger.touchId, ev->tfinger.fingerId, now);
        int slot = find_finger(ev->tfinger.fingerId);
        if (slot < 0) slot = alloc_finger(ev->tfinger.fingerId);
        if (slot < 0) return;

        g_fingers[slot].start_x = ev->tfinger.x;
        g_fingers[slot].start_y = ev->tfinger.y;
        g_fingers[slot].cur_x = ev->tfinger.x;
        g_fingers[slot].cur_y = ev->tfinger.y;
        g_fingers[slot].down_ticks = now;
        g_fingers[slot].last_ticks = now;
        g_fingers[slot].moved_beyond_deadzone = 0;

        int active = count_active_fingers();
        atomic_store_explicit(&g_active_finger_count, active, memory_order_release);
        atomic_fetch_add_explicit(&g_touch_down_gen, 1, memory_order_release);
        if (active == 1) {
            g_pinch_active = 0;
            g_two_finger_scroll_accum = 0.0f;
            g_two_finger_tap_candidate = 0;
            if (atomic_load_explicit(&g_menu_active, memory_order_acquire) != 0) {
                // Inside item/inventory/chest/shop menus: defer Left-Click until quick lift (< 260ms)
                // or drag (>= 0.015), so long-press can trigger clean Right-Click (1-by-1 pickup)
                // without first grabbing the whole stack!
                sv_input_push_mouse_move(ev->tfinger.x, ev->tfinger.y);
                g_menu_pending_start_ticks = now;
                g_menu_pending_start_x = ev->tfinger.x;
                g_menu_pending_start_y = ev->tfinger.y;
                atomic_store_explicit(&g_menu_pending_click, 1, memory_order_release);
            } else {
                atomic_store_explicit(&g_menu_pending_click, 0, memory_order_release);
                // Direct single-finger mouse down for universal UI / menu / toolbar interaction.
                sv_input_push_mouse_button(SDL_BUTTON_LEFT, 1, 0, ev->tfinger.x, ev->tfinger.y);
            }
            if (g_touch_diag_budget > 0) {
                g_touch_diag_budget--;
                UIWindow *uiWin = sv_get_uikit_window(g_main_window);
                UIView *glView = uiWin ? (sv_find_eagl_view(uiWin.rootViewController.view) ?: sv_find_eagl_view(uiWin)) : nil;
                UIWindowScene *scene = uiWin ? uiWin.windowScene : nil;
                sv_blog("sv_touch: norm=(%.3f,%.3f) -> mouse=(%d,%d) drawable=%dx%d win=%.0fx%.0f gl=%.0fx%.0f scale=%.2f orient=%ld",
                        ev->tfinger.x, ev->tfinger.y, g_mouse_x, g_mouse_y, g_drawable_w, g_drawable_h,
                        uiWin ? (double)uiWin.bounds.size.width : 0.0,
                        uiWin ? (double)uiWin.bounds.size.height : 0.0,
                        glView ? (double)glView.bounds.size.width : 0.0,
                        glView ? (double)glView.bounds.size.height : 0.0,
                        glView ? (double)glView.contentScaleFactor : (double)g_target_scale,
                        scene ? (long)scene.interfaceOrientation : -1L);
            }
        } else if (active == 2) {
            int prev_pending = atomic_exchange_explicit(&g_menu_pending_click, 0, memory_order_acq_rel);
            if (prev_pending == 3) {
                sv_input_push_mouse_button(SDL_BUTTON_RIGHT, 0, 1, 0, 0);
            }
            // Release left button so two-finger pinch/scroll or two-finger right-click doesn't drag.
            if (g_mouse_buttons & SDL_BUTTON_LMASK)
                sv_input_push_mouse_button(SDL_BUTTON_LEFT, 0, 1, 0, 0);
            // If finger 1 landed just before finger 2 (< 75ms), also clear any unconsumed
            // 1-frame left-click latch so two-finger taps don't accidentally left-click first.
            for (int i = 0; i < MAX_FINGERS; i++) {
                if (g_fingers[i].active && g_fingers[i].id != ev->tfinger.fingerId) {
                    if ((now - g_fingers[i].down_ticks) < 75u) {
                        pthread_mutex_lock(&g_input_lock);
                        g_mouse_latch_mask &= ~SDL_BUTTON(SDL_BUTTON_LEFT);
                        pthread_mutex_unlock(&g_input_lock);
                    }
                    break;
                }
            }
            g_pinch_active = 1;
            g_pinch_last_dist = two_finger_dist();
            g_two_finger_last_mid_y = two_finger_mid_y();
            g_two_finger_scroll_accum = 0.0f;
            g_two_finger_tap_candidate = 1;
            g_two_finger_start_ticks = now;
        }
    } else if (ev->type == SDL_FINGERMOTION) {
        int slot = find_finger(ev->tfinger.fingerId);
        if (slot < 0) return;
        g_fingers[slot].cur_x = ev->tfinger.x;
        g_fingers[slot].cur_y = ev->tfinger.y;
        g_fingers[slot].last_ticks = now;

        int active = count_active_fingers();
        if (active == 1 && !g_pinch_active) {
            int pending = atomic_load_explicit(&g_menu_pending_click, memory_order_acquire);
            if (pending == 1) {
                float drag_dist = normalized_touch_dist_min_axis(g_menu_pending_start_x, g_menu_pending_start_y, ev->tfinger.x, ev->tfinger.y);
                int right_tap_mode = (atomic_load_explicit(&g_menu_right_tap_mode, memory_order_acquire) != 0);
                float drag_threshold = right_tap_mode ? 0.070f : 0.045f;
                if (drag_dist >= drag_threshold) {
                    atomic_store_explicit(&g_menu_pending_click, 2, memory_order_release);
                    g_fingers[slot].moved_beyond_deadzone = 1;
                    sv_input_push_mouse_button(SDL_BUTTON_LEFT, 1, 0, g_menu_pending_start_x, g_menu_pending_start_y);
                    sv_input_push_mouse_move(ev->tfinger.x, ev->tfinger.y);
                }
            } else if (pending == 3) {
                // Keep right-hold pinned to the initial item slot against fingertip wobble;
                // only move the cursor if the finger deliberately slides >= 4.5% of screen height.
                if (!g_fingers[slot].moved_beyond_deadzone) {
                    float move_dist = normalized_touch_dist_min_axis(g_menu_pending_start_x, g_menu_pending_start_y, ev->tfinger.x, ev->tfinger.y);
                    if (move_dist >= 0.045f) {
                        g_fingers[slot].moved_beyond_deadzone = 1;
                    }
                }
                if (g_fingers[slot].moved_beyond_deadzone) {
                    sv_input_push_mouse_move(ev->tfinger.x, ev->tfinger.y);
                }
            } else {
                // Filter fingertip micro-jitter during quick taps (< 160ms & < 0.008 normalized)
                // so tapping small Toolbar / Inventory / Menu buttons never drifts off-target.
                if (!g_fingers[slot].moved_beyond_deadzone) {
                    float move_dist = hypotf(ev->tfinger.x - g_fingers[slot].start_x, ev->tfinger.y - g_fingers[slot].start_y);
                    uint32_t held_ms = now - g_fingers[slot].down_ticks;
                    if (move_dist >= 0.008f || held_ms >= 160u) {
                        g_fingers[slot].moved_beyond_deadzone = 1;
                    }
                }
                if (g_fingers[slot].moved_beyond_deadzone) {
                    sv_input_push_mouse_move(ev->tfinger.x, ev->tfinger.y);
                }
            }
        } else if (active >= 2 && g_pinch_active) {
            float d = two_finger_dist();
            float mid_y = two_finger_mid_y();
            float delta_d = d - g_pinch_last_dist;
            float delta_y = mid_y - g_two_finger_last_mid_y;
            if (fabsf(delta_d) > 0.014f && fabsf(delta_d) > fabsf(delta_y) * 1.15f) {
                g_two_finger_tap_candidate = 0;
                sv_input_add_zoom_delta(delta_d * 2.2f);
                g_pinch_last_dist = d;
                g_two_finger_last_mid_y = mid_y;
                g_two_finger_scroll_accum = 0.0f;
            } else if (fabsf(delta_y) > 0.004f) {
                g_two_finger_scroll_accum += delta_y;
                g_two_finger_last_mid_y = mid_y;
                const float scroll_step = 0.042f;
                while (fabsf(g_two_finger_scroll_accum) >= scroll_step) {
                    g_two_finger_tap_candidate = 0;
                    int dir = (g_two_finger_scroll_accum > 0.0f) ? 1 : -1;
                    sv_input_push_mouse_wheel(dir);
                    g_two_finger_scroll_accum -= (float)dir * scroll_step;
                }
            }
        }
    } else if (ev->type == SDL_FINGERUP) {
        int slot = find_finger(ev->tfinger.fingerId);
        if (slot < 0) return;
        float sx = g_fingers[slot].start_x;
        float sy = g_fingers[slot].start_y;
        float cx = ev->tfinger.x;
        float cy = ev->tfinger.y;
        int moved = g_fingers[slot].moved_beyond_deadzone;
        uint32_t dt = now - g_fingers[slot].down_ticks;
        g_fingers[slot].active = 0;

        int remaining = count_active_fingers();
        atomic_store_explicit(&g_active_finger_count, remaining, memory_order_release);
        if (g_two_finger_tap_candidate && remaining == 1) {
            uint32_t two_dt = now - g_two_finger_start_ticks;
            if (two_dt < 260) {
                // Two-finger quick tap -> Right-click at midpoint!
                int other = -1;
                for (int i = 0; i < MAX_FINGERS; i++)
                    if (g_fingers[i].active) { other = i; break; }
                float mx = other >= 0 ? 0.5f * (cx + g_fingers[other].cur_x) : cx;
                float my = other >= 0 ? 0.5f * (cy + g_fingers[other].cur_y) : cy;
                sv_input_push_mouse_button(SDL_BUTTON_RIGHT, 1, 0, mx, my);
                sv_input_push_mouse_button(SDL_BUTTON_RIGHT, 0, 1, 0, 0);
                tap_push(mx * (float)g_drawable_w, my * (float)g_drawable_h, 2);
            }
            g_two_finger_tap_candidate = 0;
        } else if (!g_pinch_active && remaining == 0) {
            int pending = atomic_exchange_explicit(&g_menu_pending_click, 0, memory_order_acq_rel);
            if (pending == 1) {
                int use_right = (atomic_load_explicit(&g_menu_right_tap_mode, memory_order_acquire) != 0);
                int btn = use_right ? SDL_BUTTON_RIGHT : SDL_BUTTON_LEFT;
                sv_input_push_mouse_button(btn, 1, 0, g_menu_pending_start_x, g_menu_pending_start_y);
                if (use_right) {
                    pthread_mutex_lock(&g_input_lock);
                    g_menu_smart_right_latch = 1;
                    pthread_mutex_unlock(&g_input_lock);
                }
                sv_input_push_mouse_button(btn, 0, 1, 0, 0);
            } else if (pending == 3) {
                if (moved)
                    sv_input_push_mouse_move(cx, cy);
                sv_input_push_mouse_button(SDL_BUTTON_RIGHT, 0, 1, 0, 0);
            } else {
                if (moved) {
                    sv_input_push_mouse_move(cx, cy);
                }
                if (g_mouse_buttons & SDL_BUTTON_LMASK)
                    sv_input_push_mouse_button(SDL_BUTTON_LEFT, 0, 1, 0, 0);
                float move_dist = hypotf(cx - sx, cy - sy);
                if (dt < 320 && move_dist < 0.045f) {
                    float tap_x = moved ? cx : sx;
                    float tap_y = moved ? cy : sy;
                    tap_push(tap_x * (float)g_drawable_w, tap_y * (float)g_drawable_h, 1);
                }
            }
        }
        if (remaining == 0) {
            atomic_store_explicit(&g_menu_pending_click, 0, memory_order_release);
            g_pinch_active = 0;
            g_two_finger_scroll_accum = 0.0f;
            g_two_finger_tap_candidate = 0;
            atomic_fetch_add_explicit(&g_touch_up_gen, 1, memory_order_release);
        }
    }
}

// ---- Wrapped SDL2 Functions -------------------------------------------------

static int sv_SDL_Init(Uint32 flags) {
    // Seed target render pixel dimensions immediately so GraphicsAdapter sees true landscape size before CreateWindow.
    @autoreleasepool {
        [UIApplication sharedApplication].idleTimerDisabled = YES;
        sv_install_landscape_delegate_hook();
        sv_install_orientation_observers();
        NSInteger maxFps = [UIScreen mainScreen].maximumFramesPerSecond;
        g_max_display_fps = (maxFps >= 90) ? (int)maxFps : 60;
        atomic_store_explicit(&g_render_res_mode, sv_load_render_res_mode(), memory_order_release);
        g_target_scale = sv_compute_target_scale();
        CGRect pts = [UIScreen mainScreen].bounds;
        CGFloat pw = fmax(pts.size.width, pts.size.height);
        CGFloat ph = fmin(pts.size.width, pts.size.height);
        int sw = (int)llround(pw * g_target_scale);
        int sh = (int)llround(ph * g_target_scale);
        if (sw >= 320 && sh >= 240) {
            g_drawable_w = sw;
            g_drawable_h = sh;
            g_mouse_x = sw / 2;
            g_mouse_y = sh / 2;
            sv_gl_set_drawable_size(sw, sh);
        }
    }
    SDL_SetHint(SDL_HINT_ORIENTATIONS, "LandscapeLeft LandscapeRight");
    SDL_SetHint(SDL_HINT_IOS_HIDE_HOME_INDICATOR, "2");
    SDL_SetHint(SDL_HINT_TOUCH_MOUSE_EVENTS, "0");
    SDL_SetHint(SDL_HINT_MOUSE_TOUCH_EVENTS, "0");
    SDL_SetHint(SDL_HINT_ACCELEROMETER_AS_JOYSTICK, "0");
    SDL_SetHint(SDL_HINT_GAMECONTROLLER_USE_BUTTON_LABELS, "1");
    // Strip haptic if unavailable on iOS without CoreHaptics init issues.
    Uint32 safe_flags = flags & ~SDL_INIT_HAPTIC;
    int rc = SDL_Init(safe_flags);
    sv_blog("sv_SDL_Init(0x%x -> 0x%x) => %d (screen=%dx%d, scale=%.2fx, mode=%d)",
            flags, safe_flags, rc, g_drawable_w, g_drawable_h, (double)g_target_scale,
            atomic_load_explicit(&g_render_res_mode, memory_order_acquire));
    return rc;
}

static int sv_SDL_GL_SetAttribute(SDL_GLattr attr, int value) {
    switch (attr) {
        case SDL_GL_CONTEXT_PROFILE_MASK:
            return SDL_GL_SetAttribute(attr, SDL_GL_CONTEXT_PROFILE_ES);
        case SDL_GL_CONTEXT_MAJOR_VERSION:
            return SDL_GL_SetAttribute(attr, 3);
        case SDL_GL_CONTEXT_MINOR_VERSION:
            return SDL_GL_SetAttribute(attr, 0);
        case SDL_GL_CONTEXT_FLAGS:
            return 0; // ignore desktop forward-compatible flags
        case SDL_GL_DEPTH_SIZE:
            return SDL_GL_SetAttribute(attr, value > 0 ? 24 : 0);
        case SDL_GL_STENCIL_SIZE:
            return SDL_GL_SetAttribute(attr, value > 0 ? 8 : 0);
        default:
            return SDL_GL_SetAttribute(attr, value);
    }
}

static SDL_Window *sv_SDL_CreateWindow(const char *title, int x, int y, int w, int h, Uint32 flags) {
    (void)x; (void)y; (void)w; (void)h; (void)flags;
    sv_install_landscape_delegate_hook();
    SDL_GL_SetAttribute(SDL_GL_CONTEXT_PROFILE_MASK, SDL_GL_CONTEXT_PROFILE_ES);
    SDL_GL_SetAttribute(SDL_GL_CONTEXT_MAJOR_VERSION, 3);
    SDL_GL_SetAttribute(SDL_GL_CONTEXT_MINOR_VERSION, 0);
    SDL_GL_SetAttribute(SDL_GL_DOUBLEBUFFER, 1);
    SDL_GL_SetAttribute(SDL_GL_DEPTH_SIZE, 24);
    SDL_GL_SetAttribute(SDL_GL_STENCIL_SIZE, 8);

    Uint32 ios_flags = SDL_WINDOW_OPENGL | SDL_WINDOW_FULLSCREEN | SDL_WINDOW_SHOWN | SDL_WINDOW_ALLOW_HIGHDPI | SDL_WINDOW_RESIZABLE;
    SDL_Window *win = SDL_CreateWindow(title ? title : "Stardew Valley", 0, 0, 0, 0, ios_flags);
    g_main_window = win;

    if (win) {
        UIWindow *uiWin = sv_get_uikit_window(win);
        if (uiWin) {
            // Proactively rotate the active UIWindowScene to Landscape BEFORE GL context creation
            // so even LiveContainer launches (which start in Portrait) get a full Landscape window.
            sv_request_landscape_orientation(uiWin, 260);
            sv_overlay_attach_to_window((__bridge void *)uiWin);
        }
        sv_sync_window_and_drawable(win, 0);
        sv_blog("sv_SDL_CreateWindow -> %p (drawable=%dx%d, win=%.0fx%.0f)",
                (void *)win, g_drawable_w, g_drawable_h,
                uiWin ? (double)uiWin.bounds.size.width : 0.0,
                uiWin ? (double)uiWin.bounds.size.height : 0.0);
    }
    return win;
}

static SDL_GLContext sv_SDL_GL_CreateContext(SDL_Window *window) {
    if (window) {
        UIWindow *preWin = sv_get_uikit_window(window);
        if (preWin && preWin.bounds.size.height > preWin.bounds.size.width) {
            sv_request_landscape_orientation(preWin, 180);
        }
    }
    SDL_GLContext ctx = SDL_GL_CreateContext(window);
    if (ctx && window) {
        g_portrait_retry_frames = 0;
        g_portrait_retry_attempts = 0;
        sv_sync_window_and_drawable(window, 0);

        SDL_SysWMinfo wm;
        SDL_VERSION(&wm.version);
        if (SDL_GetWindowWMInfo(window, &wm) && wm.subsystem == SDL_SYSWM_UIKIT) {
            sv_gl_set_default_fbo(wm.info.uikit.framebuffer, wm.info.uikit.resolveFramebuffer);
            // CRITICAL: SDL_GL_CreateContext attaches SDL_uikitopenglview as rootViewController.view
            // on TOP of existing UIWindow subviews. Re-attach / raise the SwiftUI HUD overlay NOW
            // so virtual controls & floating gear stay visually and interactively above the GL view!
            UIWindow *uiWin = wm.info.uikit.window;
            UIView *glView = uiWin ? (sv_find_eagl_view(uiWin.rootViewController.view) ?: sv_find_eagl_view(uiWin)) : nil;
            if (glView) {
                glView.multipleTouchEnabled = YES;
                glView.exclusiveTouch = NO;
            }
            if (uiWin) {
                sv_overlay_attach_to_window((__bridge void *)uiWin);
                sv_overlay_bring_to_front((__bridge void *)uiWin);
            }
            sv_blog("sv_SDL_GL_CreateContext -> %p (default_fbo=%u, resolve_fbo=%u, drawable=%dx%d, win=%.0fx%.0f, gl=%.0fx%.0f, scale=%.2fx)",
                    (void *)ctx, wm.info.uikit.framebuffer, wm.info.uikit.resolveFramebuffer,
                    g_drawable_w, g_drawable_h,
                    uiWin ? (double)uiWin.bounds.size.width : 0.0,
                    uiWin ? (double)uiWin.bounds.size.height : 0.0,
                    glView ? (double)glView.bounds.size.width : 0.0,
                    glView ? (double)glView.bounds.size.height : 0.0,
                    glView ? (double)glView.contentScaleFactor : (double)g_target_scale);
        } else {
            sv_blog("sv_SDL_GL_CreateContext -> %p (WMInfo unavailable, drawable=%dx%d)", (void *)ctx, g_drawable_w, g_drawable_h);
        }
    }
    return ctx;
}

@interface SVDisplayPacerTarget : NSObject
- (void)threadMain:(id)unused;
- (void)onDisplayLink:(CADisplayLink *)link;
@end

@implementation SVDisplayPacerTarget

static void sv_apply_link_fps(CADisplayLink *link, int fps) {
    if (@available(iOS 15.0, *)) {
        if (fps >= 120) {
            link.preferredFrameRateRange = CAFrameRateRangeMake(80.0f, 120.0f, 120.0f);
        } else if (fps == 40 && g_max_display_fps < 90) {
            link.preferredFrameRateRange = CAFrameRateRangeMake(30.0f, 60.0f, 40.0f);
        } else {
            link.preferredFrameRateRange = CAFrameRateRangeMake((float)fps, (float)fps, (float)fps);
        }
    } else {
        link.preferredFramesPerSecond = fps;
    }
}

- (void)threadMain:(id)unused {
    (void)unused;
    @autoreleasepool {
        NSRunLoop *rl = [NSRunLoop currentRunLoop];
        g_pacer_runloop = [rl getCFRunLoop];
        CADisplayLink *link = [CADisplayLink displayLinkWithTarget:self selector:@selector(onDisplayLink:)];
        int initFps = sv_sdl_get_effective_target_fps();
        g_pacer_applied_fps = initFps;
        sv_apply_link_fps(link, initFps);
        [link addToRunLoop:rl forMode:NSRunLoopCommonModes];
        atomic_store_explicit(&g_pacer_ready, 1, memory_order_release);

        while (1) {
            @autoreleasepool {
                BOOL paused = (g_resigning_active != 0 || atomic_load_explicit(&g_modal_active, memory_order_acquire) != 0);
                if (link.paused != paused) {
                    link.paused = paused;
                }
                if (!paused) {
                    int wantedFps = sv_sdl_get_effective_target_fps();
                    if (wantedFps != g_pacer_applied_fps) {
                        g_pacer_applied_fps = wantedFps;
                        sv_apply_link_fps(link, wantedFps);
                    }
                }
                [rl runMode:NSDefaultRunLoopMode beforeDate:[NSDate dateWithTimeIntervalSinceNow:(paused ? 0.5 : 0.25)]];
            }
        }
    }
}

- (void)onDisplayLink:(CADisplayLink *)link {
    int wantedFps = sv_sdl_get_effective_target_fps();
    if (wantedFps != g_pacer_applied_fps) {
        g_pacer_applied_fps = wantedFps;
        sv_apply_link_fps(link, wantedFps);
    }
    if (g_resigning_active || atomic_load_explicit(&g_modal_active, memory_order_acquire)) {
        link.paused = YES;
    }
    pthread_mutex_lock(&g_pace_mutex);
    g_vsync_seq++;
    atomic_store_explicit(&g_vsync_seq_atomic, g_vsync_seq, memory_order_release);
    pthread_cond_broadcast(&g_pace_cond);
    pthread_mutex_unlock(&g_pace_mutex);
    if (g_main_vsync_source && atomic_load_explicit(&g_main_waiting_vsync, memory_order_acquire)) {
        CFRunLoopSourceSignal(g_main_vsync_source);
        CFRunLoopWakeUp(CFRunLoopGetMain());
    }
}

@end

static void sv_ensure_display_pacer(void) {
    if (pthread_main_np()) {
        sv_ensure_main_vsync_source();
    }
    if (atomic_exchange_explicit(&g_pacer_started, 1, memory_order_acq_rel) == 0) {
        sv_refresh_thermal_state();
        SVDisplayPacerTarget *target = [[SVDisplayPacerTarget alloc] init];
        NSThread *thread = [[NSThread alloc] initWithTarget:target selector:@selector(threadMain:) object:nil];
        thread.name = @"SVDisplayLinkPacer";
        thread.threadPriority = 0.85;
        [thread start];
    }
}

static void sv_sdl_wait_while_modal_open(void) {
    if (!atomic_load_explicit(&g_modal_active, memory_order_acquire))
        return;
    if (pthread_main_np()) {
        if (SDL_GL_GetCurrentContext() != NULL) {
            glFinish();
        }
        while (atomic_load_explicit(&g_modal_active, memory_order_acquire) && !g_resigning_active) {
            @autoreleasepool {
                CFRunLoopRunInMode(kCFRunLoopDefaultMode, 0.05, true);
            }
        }
        if (!g_resigning_active) {
            sv_reset_touch_state();
            atomic_store_explicit(&g_modal_resumed, 1, memory_order_release);
            g_last_pace_wake_ns = 0;
            atomic_store_explicit(&g_bounds_dirty, 1, memory_order_release);
        }
    } else {
        while (atomic_load_explicit(&g_modal_active, memory_order_acquire) && !g_resigning_active) {
            usleep(20000);
        }
    }
}

void sv_sdl_sleep_us(int microseconds) {
    if (microseconds <= 0)
        return;
    if (microseconds > 250000)
        microseconds = 250000;
    if (pthread_main_np()) {
        if (atomic_load_explicit(&g_modal_active, memory_order_acquire)) {
            sv_sdl_wait_while_modal_open();
            return;
        }
        // Pump the Main UIKit RunLoop while sleeping so SwiftUI/UIKit gestures, scrolling, and modals stay 120Hz smooth!
        uint64_t end_ns = sv_monotonic_ns() + (uint64_t)microseconds * 1000ULL;
        while (!g_resigning_active) {
            if (atomic_load_explicit(&g_modal_active, memory_order_acquire)) {
                sv_sdl_wait_while_modal_open();
                return;
            }
            uint64_t now_ns = sv_monotonic_ns();
            if (now_ns >= end_ns)
                break;
            double rem_sec = (double)(end_ns - now_ns) / 1000000000.0;
            if (rem_sec > 0.05) rem_sec = 0.05;
            @autoreleasepool {
                CFRunLoopRunInMode(kCFRunLoopDefaultMode, rem_sec, true);
            }
        }
        return;
    }
    struct timespec req;
    req.tv_sec = microseconds / 1000000;
    req.tv_nsec = (long)(microseconds % 1000000) * 1000L;
    nanosleep(&req, NULL);
}

int sv_sdl_consume_frame_paced(void) {
    return atomic_exchange_explicit(&g_last_frame_paced, 0, memory_order_acq_rel);
}

static void sv_sdl_pace_frame(void) {
    sv_ensure_display_pacer();
    if (g_resigning_active || atomic_load_explicit(&g_modal_active, memory_order_acquire))
        return;

    int target_fps = sv_sdl_get_effective_target_fps();
    uint64_t period_ns = 1000000000ULL / (uint64_t)(target_fps > 0 ? target_fps : 60);
    uint64_t min_wait_ns = (period_ns > 1500000ULL) ? (period_ns - 1500000ULL) : 0ULL;

    uint64_t now_ns = sv_monotonic_ns();
    if (g_last_pace_wake_ns == 0) {
        g_last_pace_wake_ns = now_ns;
        atomic_store_explicit(&g_last_frame_paced, 1, memory_order_release);
        return;
    }

    int pacer_ok = atomic_load_explicit(&g_pacer_ready, memory_order_acquire);
    if (pthread_main_np()) {
        // Sleep inside Main CFRunLoop so UIKit touch delivery, virtual controls, and SwiftUI animations never freeze.
        atomic_store_explicit(&g_main_waiting_vsync, 1, memory_order_release);
        uint64_t deadline_mono = g_last_pace_wake_ns + period_ns + 25000000ULL;
        while (!g_resigning_active && !atomic_load_explicit(&g_modal_active, memory_order_acquire)) {
            now_ns = sv_monotonic_ns();
            uint64_t elapsed = (now_ns >= g_last_pace_wake_ns) ? (now_ns - g_last_pace_wake_ns) : period_ns;
            uint64_t cur_seq = atomic_load_explicit(&g_vsync_seq_atomic, memory_order_acquire);
            if (elapsed >= period_ns + 2000000ULL)
                break;
            if (elapsed >= min_wait_ns && (cur_seq != g_served_vsync_seq || !pacer_ok))
                break;
            if (now_ns >= deadline_mono)
                break;

            uint64_t target_ns = pacer_ok ? (period_ns + 4000000ULL) : min_wait_ns;
            uint64_t rem_ns = (elapsed < target_ns) ? (target_ns - elapsed) : 1000000ULL;
            if (rem_ns > 20000000ULL) rem_ns = 20000000ULL;
            CFRunLoopRunInMode(kCFRunLoopDefaultMode, (double)rem_ns / 1000000000.0, true);
        }
        atomic_store_explicit(&g_main_waiting_vsync, 0, memory_order_release);
        g_served_vsync_seq = atomic_load_explicit(&g_vsync_seq_atomic, memory_order_acquire);
    } else if (pacer_ok) {
        pthread_mutex_lock(&g_pace_mutex);
        int waited = 0;
        uint64_t deadline_mono = g_last_pace_wake_ns + period_ns + 40000000ULL;
        while (!g_resigning_active && !atomic_load_explicit(&g_modal_active, memory_order_acquire)) {
            now_ns = sv_monotonic_ns();
            uint64_t elapsed = (now_ns >= g_last_pace_wake_ns) ? (now_ns - g_last_pace_wake_ns) : period_ns;
            if (elapsed >= period_ns + 2000000ULL)
                break;
            if (elapsed >= min_wait_ns && (g_vsync_seq != g_served_vsync_seq || waited > 0))
                break;
            if (now_ns >= deadline_mono || waited >= 4)
                break;

            struct timespec abs_rt;
            clock_gettime(CLOCK_REALTIME, &abs_rt);
            uint64_t rem_ns = (elapsed < period_ns) ? (period_ns - elapsed + 20000000ULL) : 20000000ULL;
            if (rem_ns > 45000000ULL) rem_ns = 45000000ULL;
            abs_rt.tv_nsec += (long)(rem_ns % 1000000000ULL);
            abs_rt.tv_sec  += (time_t)(rem_ns / 1000000000ULL);
            if (abs_rt.tv_nsec >= 1000000000L) {
                abs_rt.tv_sec += 1;
                abs_rt.tv_nsec -= 1000000000L;
            }
            pthread_cond_timedwait(&g_pace_cond, &g_pace_mutex, &abs_rt);
            waited++;
        }
        g_served_vsync_seq = g_vsync_seq;
        pthread_mutex_unlock(&g_pace_mutex);
    } else {
        uint64_t elapsed = (now_ns >= g_last_pace_wake_ns) ? (now_ns - g_last_pace_wake_ns) : period_ns;
        if (elapsed < min_wait_ns) {
            sv_sdl_sleep_us((int)((min_wait_ns - elapsed) / 1000ULL));
        }
    }

    g_last_pace_wake_ns = sv_monotonic_ns();
    atomic_store_explicit(&g_last_frame_paced, 1, memory_order_release);
}

static int sv_SDL_GL_SetSwapInterval(int interval) {
    atomic_store_explicit(&g_swap_interval, interval, memory_order_release);
    return 0;
}

static int sv_SDL_GL_GetSwapInterval(void) {
    return atomic_load_explicit(&g_swap_interval, memory_order_acquire);
}

static void sv_SDL_GL_SwapWindow(SDL_Window *window) {
    if (g_resigning_active) {
        sv_sdl_wait_until_active();
        return;
    }
    if (atomic_load_explicit(&g_modal_active, memory_order_acquire)) {
        sv_sdl_wait_while_modal_open();
        return;
    }
    // Discard depth & stencil on EAGL default framebuffer before present so Apple's TBDR GPU
    // never stores unused Depth24/Stencil8 tile memory back out to DRAM.
    sv_gl_discard_default_depth_stencil();
    SDL_GL_SwapWindow(window);
    // Keep GL state-dedup shadows synchronized after SDL2's internal EAGL presentRenderbuffer.
    sv_gl_invalidate_state_cache();

    // Sleep efficiently in kernel waiting for hardware CADisplayLink VSync at the effective FPS cap.
    sv_sdl_pace_frame();

    // Safety fallback: if OnAfterGameUpdate hasn't run for 3 consecutive swaps (loading/title edge cases),
    // drain any latched mouse/keyboard press so an input can never appear stuck.
    if (g_mouse_latch_mask != 0 || g_deferred_keyup_count > 0) {
        if (++g_mouse_latch_swaps >= 3) {
            sv_input_consume_frame_latches();
        }
    }

    // Fast 1-instruction atomic check: re-sync EAGL view & drawable size on rotation / resize.
    if (atomic_load_explicit(&g_bounds_dirty, memory_order_acquire)) {
        sv_sync_window_and_drawable(window ? window : g_main_window, 1);
    } else if (g_drawable_h > g_drawable_w && g_portrait_retry_attempts < 15) {
        // Deferred startup recovery if LiveContainer/iOS scene became active after CreateWindow.
        if (++g_portrait_retry_frames >= 20) {
            g_portrait_retry_frames = 0;
            g_portrait_retry_attempts++;
            UIWindow *uiWin = sv_get_uikit_window(window ? window : g_main_window);
            sv_request_landscape_orientation(uiWin, 0);
            sv_sync_window_and_drawable(window ? window : g_main_window, 1);
        }
    }

    // Lightweight rolling 1-second FPS & thermal tracker (zero alloc, zero locks).
    uint64_t now_ns = sv_monotonic_ns();
    if (g_last_thermal_poll_ns == 0 || (now_ns - g_last_thermal_poll_ns) >= 1000000000ULL) {
        g_last_thermal_poll_ns = now_ns;
        sv_refresh_thermal_state();
    }
    if (g_fps_window_ns == 0) {
        g_fps_window_ns = now_ns;
        g_fps_frames = 1;
    } else {
        g_fps_frames++;
        uint64_t elapsed_ns = now_ns - g_fps_window_ns;
        if (elapsed_ns >= 1000000000ULL) {
            int fps = (int)((uint64_t)g_fps_frames * 1000000000ULL / elapsed_ns);
            int avg_ms = (int)(elapsed_ns / ((uint64_t)g_fps_frames * 1000000ULL));
            atomic_store(&g_live_fps, fps);
            atomic_store(&g_live_frame_ms, avg_ms);
            g_fps_window_ns = now_ns;
            g_fps_frames = 0;
        }
    }
}

static void *sv_SDL_GL_GetProcAddress(const char *proc) {
    return sv_gl_get_proc_address(proc);
}

static void sv_SDL_GetWindowSize(SDL_Window *window, int *w, int *h) {
    sv_sync_window_and_drawable(window, 0);
    if (w) *w = g_drawable_w;
    if (h) *h = g_drawable_h;
}

static void sv_SDL_GetWindowPosition(SDL_Window *window, int *x, int *y) {
    (void)window;
    // Always report (0, 0) so MonoGame's Mouse.PlatformGetState (globalMouse - ClientBounds.X/Y)
    // NEVER subtracts a non-zero offset from touch coordinates.
    if (x) *x = 0;
    if (y) *y = 0;
}

static int sv_SDL_GetWindowBordersSize(SDL_Window *window, int *top, int *left, int *bottom, int *right) {
    (void)window;
    if (top) *top = 0;
    if (left) *left = 0;
    if (bottom) *bottom = 0;
    if (right) *right = 0;
    return 0;
}

static Uint32 sv_SDL_GetWindowFlags(SDL_Window *window) {
    Uint32 f = SDL_GetWindowFlags(window);
    if (window && window == g_main_window && !g_resigning_active) {
        f |= (SDL_WINDOW_SHOWN | SDL_WINDOW_INPUT_FOCUS | SDL_WINDOW_MOUSE_FOCUS);
    }
    return f;
}

static void sv_SDL_SetWindowSize(SDL_Window *window, int w, int h) {
    (void)window; (void)w; (void)h;
    // Keep native fullscreen drawable size on iOS.
}

static int sv_SDL_SetWindowFullscreen(SDL_Window *window, Uint32 flags) {
    (void)window; (void)flags;
    return 0;
}

static void sv_SDL_SetWindowPosition(SDL_Window *window, int x, int y) {
    (void)window; (void)x; (void)y;
}

static void sv_SDL_SetWindowBordered(SDL_Window *window, SDL_bool bordered) {
    (void)window; (void)bordered;
}

static void sv_SDL_SetWindowResizable(SDL_Window *window, SDL_bool resizable) {
    (void)window; (void)resizable;
}

static void sv_SDL_SetWindowIcon(SDL_Window *window, SDL_Surface *icon) {
    (void)window; (void)icon;
}

static int sv_SDL_GetDisplayBounds(int displayIndex, SDL_Rect *rect) {
    (void)displayIndex;
    if (rect) {
        rect->x = 0;
        rect->y = 0;
        rect->w = g_drawable_w;
        rect->h = g_drawable_h;
    }
    return 0;
}

static int sv_SDL_GetCurrentDisplayMode(int displayIndex, SDL_DisplayMode *mode) {
    int rc = SDL_GetCurrentDisplayMode(displayIndex, mode);
    if (mode) {
        mode->w = g_drawable_w;
        mode->h = g_drawable_h;
        if (mode->refresh_rate <= 0) mode->refresh_rate = 60;
    }
    return rc;
}

static int sv_SDL_GetDisplayMode(int displayIndex, int modeIndex, SDL_DisplayMode *mode) {
    int rc = SDL_GetDisplayMode(displayIndex, modeIndex, mode);
    if (mode) {
        mode->w = g_drawable_w;
        mode->h = g_drawable_h;
        if (mode->refresh_rate <= 0) mode->refresh_rate = 60;
    }
    return rc;
}

static Uint32 sv_SDL_GetMouseState(int *x, int *y) {
    pthread_mutex_lock(&g_input_lock);
    uint32_t eff = g_mouse_buttons | g_mouse_latch_mask;
    int rx = (g_mouse_latch_mask != 0 && g_mouse_buttons == 0) ? g_mouse_latch_x : g_mouse_x;
    int ry = (g_mouse_latch_mask != 0 && g_mouse_buttons == 0) ? g_mouse_latch_y : g_mouse_y;
    pthread_mutex_unlock(&g_input_lock);
    if (x) *x = rx;
    if (y) *y = ry;
    return eff;
}

static Uint32 sv_SDL_GetGlobalMouseState(int *x, int *y) {
    return sv_SDL_GetMouseState(x, y);
}

static int sv_SDL_ShowCursor(int toggle) {
    (void)toggle;
    return SDL_DISABLE;
}

static void sv_warp_mouse_pixels(int x, int y) {
    pthread_mutex_lock(&g_input_lock);
    if (x < 0) x = 0;
    if (y < 0) y = 0;
    if (g_drawable_w > 0 && x >= g_drawable_w) x = g_drawable_w - 1;
    if (g_drawable_h > 0 && y >= g_drawable_h) y = g_drawable_h - 1;
    g_mouse_x = x;
    g_mouse_y = y;
    if (g_mouse_latch_mask == 0) {
        g_mouse_latch_x = x;
        g_mouse_latch_y = y;
    }
    pthread_mutex_unlock(&g_input_lock);
}

static void sv_SDL_WarpMouseInWindow(SDL_Window *window, int x, int y) {
    (void)window;
    sv_warp_mouse_pixels(x, y);
}

static int sv_SDL_WarpMouseGlobal(int x, int y) {
    sv_warp_mouse_pixels(x, y);
    return 0;
}

static void sv_SDL_StartTextInput(void) {
    sv_overlay_set_text_input_active(1);
}

static void sv_SDL_StopTextInput(void) {
    sv_overlay_set_text_input_active(0);
}

static int sv_SDL_PollEvent(SDL_Event *event) {
    if (!event)
        return SDL_PollEvent(NULL);

    // Pause game loop while fullscreen SwiftUI Workshop / Editor sheet covers the screen so
    // SwiftUI/UIKit gets 100% of the Main Thread RunLoop (zero lag & zero heat while browsing mods).
    if (atomic_load_explicit(&g_modal_active, memory_order_acquire)) {
        sv_sdl_wait_while_modal_open();
    }

    // 0. If UIKit notified a rotation / scene bounds change, sync drawable BEFORE handling touches!
    if (atomic_load_explicit(&g_bounds_dirty, memory_order_acquire)) {
        sv_sync_window_and_drawable(g_main_window, 1);
    }

    // 0.5. Convert resting menu finger holds (>= 260ms) to Right-Click even when no motion event arrives.
    check_menu_long_press();

    // 1. Drain synthetic events from SwiftUI HUD / touch translation first.
    if (synth_pop(event))
        return 1;

    // 2. Poll real SDL iOS events (pumps CFRunLoop natively).
    while (SDL_PollEvent(event)) {
        switch (event->type) {
            case SDL_FINGERDOWN:
            case SDL_FINGERMOTION:
            case SDL_FINGERUP:
                handle_finger_event(event);
                if (synth_pop(event))
                    return 1;
                continue;

            case SDL_WINDOWEVENT:
                if (event->window.event == SDL_WINDOWEVENT_SIZE_CHANGED ||
                    event->window.event == SDL_WINDOWEVENT_RESIZED ||
                    event->window.event == SDL_WINDOWEVENT_SHOWN) {
                    if (event->window.event == SDL_WINDOWEVENT_SHOWN) {
                        UIWindow *uiWin = sv_get_uikit_window(g_main_window);
                        if (uiWin && uiWin.bounds.size.height > uiWin.bounds.size.width) {
                            sv_request_landscape_orientation(uiWin, 0);
                        }
                    }
                    sv_sync_window_and_drawable(g_main_window, 0);
                    bring_overlay_to_front_for_window(g_main_window);
                    if (event->window.event != SDL_WINDOWEVENT_SHOWN) {
                        event->window.data1 = g_drawable_w;
                        event->window.data2 = g_drawable_h;
                    }
                }
                return 1;

            case SDL_APP_WILLENTERBACKGROUND:
                if ([UIApplication sharedApplication].applicationState != UIApplicationStateActive) {
                    sv_sdl_notify_app_resign_active(1);
                }
                sv_blog("SDL_APP_WILLENTERBACKGROUND");
                return 1;

            case SDL_APP_DIDENTERFOREGROUND:
                sv_sdl_notify_app_resign_active(0);
                sv_blog("SDL_APP_DIDENTERFOREGROUND");
                return 1;

            case SDL_CONTROLLERDEVICEADDED:
                g_has_controller = 1;
                sv_overlay_notify_controller_changed(1);
                return 1;

            case SDL_CONTROLLERDEVICEREMOVED:
                g_has_controller = SDL_NumJoysticks() > 0 ? 1 : 0;
                if (!g_has_controller) {
                    g_controller_left_x = 0;
                    g_controller_left_y = 0;
                    atomic_store_explicit(&g_controller_move_active, 0, memory_order_release);
                }
                sv_overlay_notify_controller_changed(g_has_controller);
                return 1;

            case SDL_CONTROLLERAXISMOTION:
                if (event->caxis.axis == SDL_CONTROLLER_AXIS_LEFTX) {
                    g_controller_left_x = event->caxis.value;
                    atomic_store_explicit(&g_controller_move_active,
                        (abs(g_controller_left_x) > 8000 || abs(g_controller_left_y) > 8000) ? 1 : 0,
                        memory_order_release);
                } else if (event->caxis.axis == SDL_CONTROLLER_AXIS_LEFTY) {
                    g_controller_left_y = event->caxis.value;
                    atomic_store_explicit(&g_controller_move_active,
                        (abs(g_controller_left_x) > 8000 || abs(g_controller_left_y) > 8000) ? 1 : 0,
                        memory_order_release);
                }
                return 1;

            default:
                return 1;
        }
    }

    if (synth_pop(event))
        return 1;

    // Never return into MonoGame's Game.Draw() while app is inactive/in background;
    // executing OpenGL ES commands in background causes an immediate iOS SIGKILL.
    if (g_resigning_active) {
        sv_sdl_wait_until_active();
    }

    return 0;
}

typedef struct {
    const char *name;
    void *fn;
} SdlShimEntry;

static const SdlShimEntry g_sdl_shims[] = {
    { "SDL_CreateWindow", (void *)sv_SDL_CreateWindow },
    { "SDL_GL_CreateContext", (void *)sv_SDL_GL_CreateContext },
    { "SDL_GL_GetProcAddress", (void *)sv_SDL_GL_GetProcAddress },
    { "SDL_GL_GetSwapInterval", (void *)sv_SDL_GL_GetSwapInterval },
    { "SDL_GL_SetAttribute", (void *)sv_SDL_GL_SetAttribute },
    { "SDL_GL_SetSwapInterval", (void *)sv_SDL_GL_SetSwapInterval },
    { "SDL_GL_SwapWindow", (void *)sv_SDL_GL_SwapWindow },
    { "SDL_GetCurrentDisplayMode", (void *)sv_SDL_GetCurrentDisplayMode },
    { "SDL_GetDisplayBounds", (void *)sv_SDL_GetDisplayBounds },
    { "SDL_GetDisplayMode", (void *)sv_SDL_GetDisplayMode },
    { "SDL_GetGlobalMouseState", (void *)sv_SDL_GetGlobalMouseState },
    { "SDL_GetMouseState", (void *)sv_SDL_GetMouseState },
    { "SDL_GetWindowBordersSize", (void *)sv_SDL_GetWindowBordersSize },
    { "SDL_GetWindowFlags", (void *)sv_SDL_GetWindowFlags },
    { "SDL_GetWindowPosition", (void *)sv_SDL_GetWindowPosition },
    { "SDL_GetWindowSize", (void *)sv_SDL_GetWindowSize },
    { "SDL_Init", (void *)sv_SDL_Init },
    { "SDL_PollEvent", (void *)sv_SDL_PollEvent },
    { "SDL_SetWindowBordered", (void *)sv_SDL_SetWindowBordered },
    { "SDL_SetWindowFullscreen", (void *)sv_SDL_SetWindowFullscreen },
    { "SDL_SetWindowIcon", (void *)sv_SDL_SetWindowIcon },
    { "SDL_SetWindowPosition", (void *)sv_SDL_SetWindowPosition },
    { "SDL_SetWindowResizable", (void *)sv_SDL_SetWindowResizable },
    { "SDL_SetWindowSize", (void *)sv_SDL_SetWindowSize },
    { "SDL_ShowCursor", (void *)sv_SDL_ShowCursor },
    { "SDL_StartTextInput", (void *)sv_SDL_StartTextInput },
    { "SDL_StopTextInput", (void *)sv_SDL_StopTextInput },
    { "SDL_WarpMouseGlobal", (void *)sv_SDL_WarpMouseGlobal },
    { "SDL_WarpMouseInWindow", (void *)sv_SDL_WarpMouseInWindow },
};

void *sv_sdl_shim_lookup(const char *symbol) {
    if (!symbol)
        return NULL;
    for (size_t i = 0; i < sizeof(g_sdl_shims) / sizeof(g_sdl_shims[0]); i++) {
        if (strcmp(symbol, g_sdl_shims[i].name) == 0)
            return g_sdl_shims[i].fn;
    }
    return NULL;
}
