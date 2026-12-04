// SDL2 DesktopGL -> iOS UIKit / OpenGL ES 3.0 & Touch Input shim for Stardew Valley 1.6.15.

#import <Foundation/Foundation.h>
#import <UIKit/UIKit.h>
#import <QuartzCore/QuartzCore.h>
#import <OpenGLES/ES3/gl.h>

#include "sdl_shim.h"
#include "gl_shim.h"
#include "ui/SVOverlayBridge.h"

#include <SDL.h>
#include <SDL_syswm.h>
#include <math.h>
#include <pthread.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

extern void sv_blog(const char *fmt, ...) __attribute__((format(printf, 1, 2)));

// ---- Shared Window & Input State --------------------------------------------

static SDL_Window *g_main_window = NULL;
static int g_drawable_w = 1280;
static int g_drawable_h = 720;
static int g_mouse_x = 640;
static int g_mouse_y = 360;
static uint32_t g_mouse_buttons = 0;
static volatile int g_has_controller = 0;
static volatile int g_resigning_active = 0;
static volatile int g_control_mode = 0; // 0=Hybrid, 1=VirtualPad, 2=TapToMove
static volatile int g_auto_attack = 1;

// Multi-touch gesture tracking
typedef struct {
    int active;
    SDL_FingerID id;
    float start_x;
    float start_y;
    float cur_x;
    float cur_y;
    uint32_t down_ticks;
} FingerSlot;

#define MAX_FINGERS 4
static FingerSlot g_fingers[MAX_FINGERS];
static int g_pinch_active = 0;
static float g_pinch_last_dist = 0.0f;
static int g_two_finger_tap_candidate = 0;
static uint32_t g_two_finger_start_ticks = 0;

// Ring buffer for synthetic SDL events (from SwiftUI virtual controls / text input)
#define SYNTH_QUEUE_CAP 256
static pthread_mutex_t g_input_lock = PTHREAD_MUTEX_INITIALIZER;
static SDL_Event g_synth_queue[SYNTH_QUEUE_CAP];
static int g_synth_head = 0;
static int g_synth_tail = 0;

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
static float g_pending_zoom_delta = 0.0f;

// Virtual joystick WASD state
static int g_joy_w = 0, g_joy_a = 0, g_joy_s = 0, g_joy_d = 0;

static void synth_push_locked(const SDL_Event *ev) {
    int next = (g_synth_tail + 1) % SYNTH_QUEUE_CAP;
    if (next == g_synth_head)
        return; // full
    g_synth_queue[g_synth_tail] = *ev;
    g_synth_tail = next;
}

static int synth_pop(SDL_Event *out) {
    pthread_mutex_lock(&g_input_lock);
    if (g_synth_head == g_synth_tail) {
        pthread_mutex_unlock(&g_input_lock);
        return 0;
    }
    *out = g_synth_queue[g_synth_head];
    g_synth_head = (g_synth_head + 1) % SYNTH_QUEUE_CAP;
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
    }
    pthread_mutex_unlock(&g_input_lock);
}

static uint32_t main_window_id(void) {
    return g_main_window ? SDL_GetWindowID(g_main_window) : 1;
}

// ---- Public Virtual Input API (called from SwiftUI) -------------------------

void sv_input_push_key(int sdl_scancode, int sdl_keycode, int pressed) {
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
    synth_push_locked(&ev);
    pthread_mutex_unlock(&g_input_lock);
}

void sv_input_push_mouse_move(float norm_x, float norm_y) {
    int px = (int)(norm_x * (float)g_drawable_w);
    int py = (int)(norm_y * (float)g_drawable_h);
    if (px < 0) px = 0;
    if (py < 0) py = 0;
    if (px >= g_drawable_w) px = g_drawable_w - 1;
    if (py >= g_drawable_h) py = g_drawable_h - 1;

    int dx = px - g_mouse_x;
    int dy = py - g_mouse_y;
    g_mouse_x = px;
    g_mouse_y = py;

    SDL_Event ev;
    memset(&ev, 0, sizeof(ev));
    ev.type = SDL_MOUSEMOTION;
    ev.motion.timestamp = SDL_GetTicks();
    ev.motion.windowID = main_window_id();
    ev.motion.which = 0;
    ev.motion.state = g_mouse_buttons;
    ev.motion.x = px;
    ev.motion.y = py;
    ev.motion.xrel = dx;
    ev.motion.yrel = dy;

    pthread_mutex_lock(&g_input_lock);
    synth_push_locked(&ev);
    pthread_mutex_unlock(&g_input_lock);
}

void sv_input_push_mouse_button(int button, int pressed, int use_current_pos, float norm_x, float norm_y) {
    if (!use_current_pos) {
        sv_input_push_mouse_move(norm_x, norm_y);
    }
    uint32_t mask = SDL_BUTTON(button);
    if (pressed)
        g_mouse_buttons |= mask;
    else
        g_mouse_buttons &= ~mask;

    SDL_Event ev;
    memset(&ev, 0, sizeof(ev));
    ev.type = pressed ? SDL_MOUSEBUTTONDOWN : SDL_MOUSEBUTTONUP;
    ev.button.timestamp = SDL_GetTicks();
    ev.button.windowID = main_window_id();
    ev.button.which = 0;
    ev.button.button = (Uint8)button;
    ev.button.state = pressed ? SDL_PRESSED : SDL_RELEASED;
    ev.button.clicks = 1;
    ev.button.x = g_mouse_x;
    ev.button.y = g_mouse_y;

    pthread_mutex_lock(&g_input_lock);
    synth_push_locked(&ev);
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
    pthread_mutex_unlock(&g_input_lock);
}

int sv_touch_pop_tap(float *out_x, float *out_y, int *out_fingers) {
    pthread_mutex_lock(&g_input_lock);
    if (g_tap_head == g_tap_tail) {
        pthread_mutex_unlock(&g_input_lock);
        return 0;
    }
    TapEvent t = g_tap_queue[g_tap_head];
    g_tap_head = (g_tap_head + 1) % TAP_QUEUE_CAP;
    pthread_mutex_unlock(&g_input_lock);
    if (out_x) *out_x = t.x;
    if (out_y) *out_y = t.y;
    if (out_fingers) *out_fingers = t.fingers;
    return 1;
}

float sv_touch_consume_zoom_delta(void) {
    pthread_mutex_lock(&g_input_lock);
    float d = g_pending_zoom_delta;
    g_pending_zoom_delta = 0.0f;
    pthread_mutex_unlock(&g_input_lock);
    return d;
}

void sv_touch_get_drawable_size(int *out_w, int *out_h) {
    if (out_w) *out_w = g_drawable_w;
    if (out_h) *out_h = g_drawable_h;
}

int sv_touch_has_controller(void) { return g_has_controller; }
int sv_touch_get_control_mode(void) { return g_control_mode; }
void sv_touch_set_control_mode(int mode) { g_control_mode = mode; }
int sv_touch_get_auto_attack(void) { return g_auto_attack; }
void sv_touch_set_auto_attack(int enabled) { g_auto_attack = enabled ? 1 : 0; }
static void bring_overlay_to_front_for_window(SDL_Window *window) {
    SDL_Window *w = window ? window : g_main_window;
    if (!w) {
        sv_overlay_bring_to_front(NULL);
        return;
    }
    SDL_SysWMinfo wm;
    SDL_VERSION(&wm.version);
    if (SDL_GetWindowWMInfo(w, &wm) && wm.subsystem == SDL_SYSWM_UIKIT && wm.info.uikit.window) {
        sv_overlay_bring_to_front((__bridge void *)wm.info.uikit.window);
    } else {
        sv_overlay_bring_to_front(NULL);
    }
}

void sv_sdl_notify_app_resign_active(int resigning) {
    if (resigning) {
        g_resigning_active = 1;
        // Drain any pending OpenGL ES work immediately on the main thread while GPU access is still allowed.
        if (pthread_main_np() && SDL_GL_GetCurrentContext() != NULL) {
            glFinish();
        }
    } else {
        g_resigning_active = 0;
        if (pthread_main_np()) {
            [UIApplication sharedApplication].idleTimerDisabled = YES;
            bring_overlay_to_front_for_window(g_main_window);
        } else {
            dispatch_async(dispatch_get_main_queue(), ^{
                [UIApplication sharedApplication].idleTimerDisabled = YES;
                bring_overlay_to_front_for_window(g_main_window);
            });
        }
    }
}

int sv_sdl_is_resigning_active(void) { return g_resigning_active; }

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
        bring_overlay_to_front_for_window(g_main_window);
    } else {
        while (g_resigning_active) {
            usleep(50000);
        }
    }
}

// ---- Finger Gesture -> Mouse / Pinch / Tap Translation ----------------------

static int count_active_fingers(void) {
    int n = 0;
    for (int i = 0; i < MAX_FINGERS; i++)
        if (g_fingers[i].active) n++;
    return n;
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

static void handle_finger_event(const SDL_Event *ev) {
    if (ev->type == SDL_FINGERDOWN) {
        int slot = find_finger(ev->tfinger.fingerId);
        if (slot < 0) slot = alloc_finger(ev->tfinger.fingerId);
        if (slot < 0) return;

        g_fingers[slot].start_x = ev->tfinger.x;
        g_fingers[slot].start_y = ev->tfinger.y;
        g_fingers[slot].cur_x = ev->tfinger.x;
        g_fingers[slot].cur_y = ev->tfinger.y;
        g_fingers[slot].down_ticks = SDL_GetTicks();

        int active = count_active_fingers();
        if (active == 1) {
            g_pinch_active = 0;
            g_two_finger_tap_candidate = 0;
            // Direct single-finger mouse down for universal UI / menu / toolbar interaction.
            sv_input_push_mouse_button(SDL_BUTTON_LEFT, 1, 0, ev->tfinger.x, ev->tfinger.y);
        } else if (active == 2) {
            // Release left button so two-finger pinch or two-finger right-click doesn't drag.
            if (g_mouse_buttons & SDL_BUTTON_LMASK)
                sv_input_push_mouse_button(SDL_BUTTON_LEFT, 0, 1, 0, 0);
            g_pinch_active = 1;
            g_pinch_last_dist = two_finger_dist();
            g_two_finger_tap_candidate = 1;
            g_two_finger_start_ticks = SDL_GetTicks();
        }
    } else if (ev->type == SDL_FINGERMOTION) {
        int slot = find_finger(ev->tfinger.fingerId);
        if (slot < 0) return;
        g_fingers[slot].cur_x = ev->tfinger.x;
        g_fingers[slot].cur_y = ev->tfinger.y;

        int active = count_active_fingers();
        if (active == 1 && !g_pinch_active) {
            sv_input_push_mouse_move(ev->tfinger.x, ev->tfinger.y);
        } else if (active >= 2 && g_pinch_active) {
            float d = two_finger_dist();
            float delta = d - g_pinch_last_dist;
            if (fabsf(delta) > 0.012f) {
                g_two_finger_tap_candidate = 0;
                sv_input_add_zoom_delta(delta * 2.2f);
                g_pinch_last_dist = d;
            }
        }
    } else if (ev->type == SDL_FINGERUP) {
        int slot = find_finger(ev->tfinger.fingerId);
        if (slot < 0) return;
        float sx = g_fingers[slot].start_x;
        float sy = g_fingers[slot].start_y;
        float cx = ev->tfinger.x;
        float cy = ev->tfinger.y;
        uint32_t dt = SDL_GetTicks() - g_fingers[slot].down_ticks;
        g_fingers[slot].active = 0;

        int remaining = count_active_fingers();
        if (g_two_finger_tap_candidate && remaining == 1) {
            uint32_t two_dt = SDL_GetTicks() - g_two_finger_start_ticks;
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
            sv_input_push_mouse_move(cx, cy);
            if (g_mouse_buttons & SDL_BUTTON_LMASK)
                sv_input_push_mouse_button(SDL_BUTTON_LEFT, 0, 1, 0, 0);
            float move_dist = hypotf(cx - sx, cy - sy);
            if (dt < 320 && move_dist < 0.045f) {
                tap_push(cx * (float)g_drawable_w, cy * (float)g_drawable_h, 1);
            }
        }
        if (remaining == 0) {
            g_pinch_active = 0;
            g_two_finger_tap_candidate = 0;
        }
    }
}

// ---- Wrapped SDL2 Functions -------------------------------------------------

static int sv_SDL_Init(Uint32 flags) {
    // Seed real iOS native screen pixel dimensions immediately so GraphicsAdapter sees true landscape size before CreateWindow.
    @autoreleasepool {
        [UIApplication sharedApplication].idleTimerDisabled = YES;
        CGRect nb = [UIScreen mainScreen].nativeBounds;
        int sw = (int)llround(nb.size.width);
        int sh = (int)llround(nb.size.height);
        if (sh > sw) { int t = sw; sw = sh; sh = t; }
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
    sv_blog("sv_SDL_Init(0x%x -> 0x%x) => %d (screen=%dx%d)", flags, safe_flags, rc, g_drawable_w, g_drawable_h);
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

static void refresh_drawable_size(SDL_Window *window) {
    if (!window) return;
    int dw = 0, dh = 0;
    SDL_GL_GetDrawableSize(window, &dw, &dh);
    if (dw <= 0 || dh <= 0)
        SDL_GetWindowSize(window, &dw, &dh);

    // Before SDL_GL_CreateContext creates the HighDPI EAGL renderbuffer, SDL_GL_GetDrawableSize
    // returns UIKit logical points (e.g. 956x440) instead of physical pixels (2868x1320).
    // Keep physical nativeBounds pixel dimensions until a real GL context exists so MonoGame
    // ClientBounds matches the backbuffer 1:1 from frame 0.
    if (SDL_GL_GetCurrentContext() == NULL) {
        @autoreleasepool {
            CGRect nb = [UIScreen mainScreen].nativeBounds;
            int sw = (int)llround(nb.size.width);
            int sh = (int)llround(nb.size.height);
            if (sh > sw) { int t = sw; sw = sh; sh = t; }
            if (sw > dw || sh > dh) {
                dw = sw;
                dh = sh;
            }
        }
    }

    if (dw > 0 && dh > 0) {
        // Ensure landscape width >= height if iOS briefly reports portrait dimensions during boot.
        if (dh > dw) {
            int t = dw; dw = dh; dh = t;
        }
        g_drawable_w = dw;
        g_drawable_h = dh;
        sv_gl_set_drawable_size(dw, dh);
    }
    // Keep default FBO synchronized if SDL_uikitopenglview recreated its framebuffer on rotation/resize.
    SDL_SysWMinfo wm;
    SDL_VERSION(&wm.version);
    if (SDL_GetWindowWMInfo(window, &wm) && wm.subsystem == SDL_SYSWM_UIKIT && wm.info.uikit.framebuffer != 0) {
        sv_gl_set_default_fbo(wm.info.uikit.framebuffer, wm.info.uikit.resolveFramebuffer);
    }
}

static SDL_Window *sv_SDL_CreateWindow(const char *title, int x, int y, int w, int h, Uint32 flags) {
    (void)x; (void)y; (void)w; (void)h; (void)flags;
    SDL_GL_SetAttribute(SDL_GL_CONTEXT_PROFILE_MASK, SDL_GL_CONTEXT_PROFILE_ES);
    SDL_GL_SetAttribute(SDL_GL_CONTEXT_MAJOR_VERSION, 3);
    SDL_GL_SetAttribute(SDL_GL_CONTEXT_MINOR_VERSION, 0);
    SDL_GL_SetAttribute(SDL_GL_DOUBLEBUFFER, 1);
    SDL_GL_SetAttribute(SDL_GL_DEPTH_SIZE, 24);
    SDL_GL_SetAttribute(SDL_GL_STENCIL_SIZE, 8);

    Uint32 ios_flags = SDL_WINDOW_OPENGL | SDL_WINDOW_FULLSCREEN | SDL_WINDOW_SHOWN | SDL_WINDOW_ALLOW_HIGHDPI | SDL_WINDOW_RESIZABLE;
    SDL_Window *win = SDL_CreateWindow(title ? title : "Stardew Valley", 0, 0, 0, 0, ios_flags);
    g_main_window = win;
    refresh_drawable_size(win);
    sv_blog("sv_SDL_CreateWindow -> %p (drawable=%dx%d)", (void *)win, g_drawable_w, g_drawable_h);

    if (win) {
        SDL_SysWMinfo wm;
        SDL_VERSION(&wm.version);
        if (SDL_GetWindowWMInfo(win, &wm) && wm.subsystem == SDL_SYSWM_UIKIT) {
            UIWindow *uiWin = wm.info.uikit.window;
            sv_overlay_attach_to_window((__bridge void *)uiWin);
        }
    }
    return win;
}

static SDL_GLContext sv_SDL_GL_CreateContext(SDL_Window *window) {
    SDL_GLContext ctx = SDL_GL_CreateContext(window);
    if (ctx && window) {
        SDL_SysWMinfo wm;
        SDL_VERSION(&wm.version);
        if (SDL_GetWindowWMInfo(window, &wm) && wm.subsystem == SDL_SYSWM_UIKIT) {
            sv_gl_set_default_fbo(wm.info.uikit.framebuffer, wm.info.uikit.resolveFramebuffer);
            refresh_drawable_size(window);
            // CRITICAL: SDL_GL_CreateContext attaches SDL_uikitopenglview as rootViewController.view
            // on TOP of existing UIWindow subviews. Re-attach / raise the SwiftUI HUD overlay NOW
            // so virtual controls & floating gear stay visually and interactively above the GL view!
            if (wm.info.uikit.window) {
                sv_overlay_attach_to_window((__bridge void *)wm.info.uikit.window);
                sv_overlay_bring_to_front((__bridge void *)wm.info.uikit.window);
            }
            sv_blog("sv_SDL_GL_CreateContext -> %p (default_fbo=%u, resolve_fbo=%u, drawable=%dx%d)",
                    (void *)ctx, wm.info.uikit.framebuffer, wm.info.uikit.resolveFramebuffer, g_drawable_w, g_drawable_h);
        } else {
            refresh_drawable_size(window);
            sv_blog("sv_SDL_GL_CreateContext -> %p (WMInfo unavailable, drawable=%dx%d)", (void *)ctx, g_drawable_w, g_drawable_h);
        }
    }
    return ctx;
}

static void sv_SDL_GL_SwapWindow(SDL_Window *window) {
    if (g_resigning_active) {
        sv_sdl_wait_until_active();
        return;
    }
    SDL_GL_SwapWindow(window);
}

static void *sv_SDL_GL_GetProcAddress(const char *proc) {
    return sv_gl_get_proc_address(proc);
}

static void sv_SDL_GetWindowSize(SDL_Window *window, int *w, int *h) {
    refresh_drawable_size(window);
    if (w) *w = g_drawable_w;
    if (h) *h = g_drawable_h;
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
    if (x) *x = g_mouse_x;
    if (y) *y = g_mouse_y;
    return g_mouse_buttons;
}

static Uint32 sv_SDL_GetGlobalMouseState(int *x, int *y) {
    if (x) *x = g_mouse_x;
    if (y) *y = g_mouse_y;
    return g_mouse_buttons;
}

static int sv_SDL_ShowCursor(int toggle) {
    (void)toggle;
    return SDL_DISABLE;
}

static void sv_SDL_WarpMouseInWindow(SDL_Window *window, int x, int y) {
    (void)window;
    g_mouse_x = x;
    g_mouse_y = y;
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
                    refresh_drawable_size(g_main_window);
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
                sv_overlay_notify_controller_changed(g_has_controller);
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
    { "SDL_GL_SetAttribute", (void *)sv_SDL_GL_SetAttribute },
    { "SDL_GL_SwapWindow", (void *)sv_SDL_GL_SwapWindow },
    { "SDL_GetCurrentDisplayMode", (void *)sv_SDL_GetCurrentDisplayMode },
    { "SDL_GetDisplayBounds", (void *)sv_SDL_GetDisplayBounds },
    { "SDL_GetDisplayMode", (void *)sv_SDL_GetDisplayMode },
    { "SDL_GetGlobalMouseState", (void *)sv_SDL_GetGlobalMouseState },
    { "SDL_GetMouseState", (void *)sv_SDL_GetMouseState },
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
