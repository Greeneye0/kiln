/* SPDX-License-Identifier: MIT
 * kiln.screen v1: full-screen effects at present: colour grading, tint, vignette, fades and flashes (docs/kiln/services/screen.md); since
 * 0.2.0-dev.32.2 also the backdrop behind Kiln's menus (blurred and dimmed, or dimmed; the appended slots at the end of the table). Client
 * only: a dedicated server has no picture, and the service is absent there. Kiln.Vfx's ScreenEffects relays server calls to Kiln clients.
 *
 * How: kiln.ui's pre-overlay callback (kiln_ui.h). While something plays, each present copies the frame the game is about to show, runs one
 * full-screen pass over it with Kiln's own shaders, and chains its work into the present through a semaphore. While nothing plays the present
 * passes through as if the service were not there. The pass runs after the game's UI is in the image, so it also draws over the game's UI.
 *
 * Threads: every function may be called from any thread.
 * Handles: Kiln's own (1..2^32-1, not reused in a process). A finished handle just reads as not playing.
 * Fail soft: a failed pipeline, a lost device or a swapchain that can't be read turns the service off with one log line, and presents go on
 *   untouched. Then play returns 0. kiln/config/screen.json {"enabled": false} keeps it off from the start: the service is not registered
 *   and the game's swapchain stays as the game asked for it.
 * Owners: the service cannot see owner_revoke: call stop_owner when an owner goes away (Kiln.Vfx does for mods). */
#ifndef KILN_SCREEN_H
#define KILN_SCREEN_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_SCREEN_SERVICE "kiln.screen"
#define KILN_SCREEN_VERSION 1u

/* How many effects can play at once. A play beyond it is refused (0, one log line). */
#define KILN_SCREEN_MAX_EFFECTS 8u

/* Values outside the ranges below are clamped, and a NaN reads as the field's "no change". KilnScreenEffect zeroed is not "no change":
 * start from kiln_screen_effect_defaults. Colours are sRGB, as in #rrggbb, 0..1. */
typedef struct KilnScreenEffect {
    uint32_t size;          /* sizeof(KilnScreenEffect) */
    int32_t order;          /* lower runs first; among equals, the older first */
    float strength;         /* 0..1: how much of the whole effect shows. 1 */
    float fade_in;          /* seconds to reach full, 0..60. 0 */
    float seconds;          /* seconds at full, 0..3600; less than 0: until stopped. -1 */
    float fade_out;         /* seconds to fade once it ends or is stopped, 0..60. 0 */
    float exposure;         /* stops, -8..8. 0 */
    float contrast;         /* around mid grey, 0.05..4. 1 */
    float saturation;       /* 0 is grey, 0..4. 1 */
    float gamma;            /* above 1 lifts the mid tones, 0.1..5. 1 */
    float temperature;      /* -1 cold .. 1 warm, keeping brightness. 0 */
    float tint[4];          /* rgb multiplies the picture, a how much (0..1). a = 0 */
    float vignette[4];      /* rgb the colour at the edges, a how much (0..1). a = 0 */
    float vignette_radius;  /* where it starts: 0 the centre, 1 the corners. 0.5 */
    float vignette_softness;/* how far past that it takes to reach full, 0.001..2. 0.5 */
    float fill[4];          /* rgb the whole picture goes to this colour, a how much (0..1): a fade or a flash. a = 0 */
} KilnScreenEffect;

typedef struct KilnScreenStatus {
    uint32_t size;          /* set to sizeof(KilnScreenStatus) before calling */
    uint8_t enabled;        /* not switched off, by the config or by a failure */
    uint8_t ready;          /* the pipeline exists: the next frame with an effect draws it */
    uint8_t transfer;       /* how the swapchain's values are read: 0 linear, 1 sRGB, 2 PQ */
    uint8_t reserved;
    uint32_t playing;       /* effects playing */
    uint32_t format;        /* VkFormat of the last swapchain drawn to */
    uint32_t width, height;
    uint64_t plays;         /* plays since start */
    uint64_t refused;
    uint64_t frames;        /* presents the pass drew into */
    uint64_t skipped;       /* frames left alone because the GPU had not finished that image's last 2 frames (its last 1 in 0.2.0-dev.33.18 and earlier) */
    double pipeline_ms;     /* how long the pipeline took to build */
    char reason[128];       /* why it is off, "" = it is not */
} KilnScreenStatus;

#define KILN_SCREEN_BACKDROP_NONE 0u
#define KILN_SCREEN_BACKDROP_BLUR 1u /* blurred and dimmed, like the game's frosted glass */
#define KILN_SCREEN_BACKDROP_DIM 2u  /* only dimmed: the world stays sharp */

/* Start from kiln_screen_backdrop_defaults: the game's frosted-glass values and the approved design's. Colours are sRGB 0..1. */
typedef struct KilnScreenBackdrop {
    uint32_t size;           /* sizeof(KilnScreenBackdrop) */
    uint32_t mode;           /* KILN_SCREEN_BACKDROP_BLUR or KILN_SCREEN_BACKDROP_DIM */
    float strength;          /* 0..1: how much of it shows. 1 */
    float fade_in;           /* seconds, 0..10. 0.22 */
    float fade_out;          /* seconds, 0..10. 0.15 */
    float saturation;        /* 0 is grey, 0..4. 0.72 */
    float tint[4];           /* rgb multiplies the picture, a how much (0..1): the game's frosted-glass tint #c0c0c0, a 1 */
    float darken[4];         /* rgb multiplies too, a how much: the game's menu darkener #909090, a 112/255 */
    float vignette[4];       /* rgb the colour at the edges, a how much: #10141e, a 0.53 */
    float vignette_radius;   /* where it starts: 0 the centre, 1 the corners. 0.3 */
    float vignette_softness; /* how far past that it takes to reach full, 0.001..2. 0.9 */
} KilnScreenBackdrop;

typedef struct KilnScreenBackdropStatus {
    uint32_t size;           /* set to sizeof(KilnScreenBackdropStatus) before calling */
    uint32_t asked;          /* the mode the latest owner asks for; NONE: nobody asks */
    uint32_t shown;          /* what the last present drew: NONE (nothing asked, faded out, still being built, or it cannot run), BLUR, DIM */
    uint32_t owners;         /* owners asking */
    uint8_t available;       /* 1: kiln.screen draws a backdrop here. 0: it cannot (switched off, failed, a swapchain it cannot read,
                              * too slow on this swapchain) */
    uint8_t blur;            /* 1: the blur runs here; 0: BLUR is drawn as DIM (reason says why) */
    uint8_t reserved[2];
    float level;             /* how far it is faded in at the last present, 0..1 (strength included) */
    uint64_t frames;         /* presents it was drawn in */
    uint32_t width, height;  /* the swapchain it was last drawn to */
    float gpu_ms;            /* the GPU time of the last frames with a backdrop (median of up to 31), 0 = not measured */
    uint32_t reserved2;
    char reason[128];        /* why it cannot run, or why the blur does not; "" = both run */
} KilnScreenBackdropStatus;

/* effect_info's phase (since 1.0): where an effect's envelope stood at the last frame drawn */
#define KILN_SCREEN_PHASE_WAITING 0u    /* no frame has drawn it yet: its clock starts at its first */
#define KILN_SCREEN_PHASE_FADING_IN 1u
#define KILN_SCREEN_PHASE_HOLDING 2u    /* at full: for its seconds, or until stopped */
#define KILN_SCREEN_PHASE_FADING_OUT 3u /* stopped or run out, fading by its fade_out */

/* One effect read back (effect_info, since 1.0). */
typedef struct KilnScreenEffectInfo {
    uint32_t size;      /* set to sizeof(KilnScreenEffectInfo) before calling */
    float strength;     /* what it plays at, 0..1: its effect's strength or the last set_strength (clamped as they were), not faded */
    float shown;        /* how much of it the last frame drawn showed, 0..1: the strength then times where its fade stood. 0 before
                         * its first frame */
    uint32_t phase;     /* KILN_SCREEN_PHASE_*, at the last frame drawn */
    double seconds_in;  /* seconds from its first frame to the last frame drawn; 0 before its first */
} KilnScreenEffectInfo;

typedef struct KilnScreenApi {
    KilnServiceHeader header; /* { sizeof(KilnScreenApi), KILN_SCREEN_VERSION } */
    KilnResult(KILN_CALL* status)(KilnScreenStatus* out);
    /* 0: refused (off, or KILN_SCREEN_MAX_EFFECTS already playing). */
    uint32_t(KILN_CALL* play)(KilnOwner owner, const KilnScreenEffect* effect);
    /* immediate: gone from the next frame. Otherwise it fades by its fade_out from where it is. KILN_ERR_NOT_FOUND: it had already ended. */
    KilnResult(KILN_CALL* stop)(uint32_t handle, int32_t immediate);
    /* Changes `strength` while it plays: for what follows a value (health, depth). */
    KilnResult(KILN_CALL* set_strength)(uint32_t handle, float strength);
    /* 1 while it plays (fading out counts), else 0. */
    int32_t(KILN_CALL* is_playing)(uint32_t handle);
    /* Stops all of an owner's effects, fading unless immediate. Returns how many. Since 0.2.0-dev.32.2 it also lets go of the owner's
     * backdrop (below), fading by its fade_out (at once when immediate). */
    uint32_t(KILN_CALL* stop_owner)(KilnOwner owner, int32_t immediate);

    /* ---- the backdrop (appended in 0.2.0-dev.32.2, experimental: fields and defaults may still change; check
     * header.size >= offsetof(KilnScreenApi, backdrop_status) + sizeof(void*) before calling these) ----
     * The world behind Kiln's menu and windows, calmed like behind the game's own tabbed menus: blurred with the game's frosted-glass
     * recipe (three halvings, a Gaussian of sigma 1.2 at an eighth of the size, highlights soft-clipped from 0.6 with a 0.4 shoulder),
     * then dimmed (less colour, the grey tint and the darkener multiply, darker edges); or only dimmed. Kiln.Ui asks for it while Kiln's
     * menu, a Kiln screen that dims its background or a Kiln window that takes input is open and the player's setting "Blur behind
     * menus" is On (DimOnly is Kiln's own plain dim, no GPU pass); a native plugin may ask too.
     * It is drawn at present after the screen effects (they are blurred with the picture, the game's HUD too) and under Kiln's overlay.
     * One backdrop shows while any owner asks for it, with the parameters of the latest call among them; it fades in by fade_in from
     * the first frame it can draw, and out by fade_out once nobody asks. BLUR is drawn as DIM where the blur cannot run (its images
     * could not be made). Where it costs too much (the fastest of 31 frames over 3 ms) it steps aside on that swapchain: available 0,
     * draw your own dim (backdrop_status says why). Nothing asks: no cost at all, as with no effect playing.
     * backdrop: b set: the owner asks (again: new parameters); b NULL: the owner lets go. Any thread. KILN_ERR_INVALID_ARGUMENT: b too
     *   small or mode not BLUR or DIM; KILN_ERR_UNAVAILABLE: kiln.screen is off or cannot draw this swapchain (draw your own dim).
     *   Values out of range are clamped as for effects, a NaN reads as the field's default.
     * backdrop_status: what the backdrop does (set out->size first). Any thread. */
    KilnResult(KILN_CALL* backdrop)(KilnOwner owner, const KilnScreenBackdrop* b);
    KilnResult(KILN_CALL* backdrop_status)(KilnScreenBackdropStatus* out);

    /* ---- since 1.0 (appended; check header.size >= offsetof(KilnScreenApi, effect_info) + sizeof(void*)) ----
     * effect_info: what an effect plays at (the get of play's strength and set_strength) and how much of it the last frame drawn
     *   showed (set out->size first). Any thread. KILN_ERR_NOT_FOUND: no such effect, or it has ended (faded out, stopped at once,
     *   its length and fade out run); one fading out still answers, as is_playing says 1. KILN_ERR_INVALID_ARGUMENT: out NULL or
     *   out->size too small. */
    KilnResult(KILN_CALL* effect_info)(uint32_t handle, KilnScreenEffectInfo* out);
} KilnScreenApi;

/* The game's frosted glass (its RenderSystemResource and menu bundle) with the approved design's saturation and edges. */
static inline KilnScreenBackdrop kiln_screen_backdrop_defaults(void) {
    KilnScreenBackdrop b;
    b.size = sizeof(KilnScreenBackdrop);
    b.mode = KILN_SCREEN_BACKDROP_BLUR;
    b.strength = 1.0f;
    b.fade_in = 0.22f;
    b.fade_out = 0.15f;
    b.saturation = 0.72f;
    b.tint[0] = b.tint[1] = b.tint[2] = 192.0f / 255.0f;
    b.tint[3] = 1.0f;
    b.darken[0] = b.darken[1] = b.darken[2] = 144.0f / 255.0f;
    b.darken[3] = 112.0f / 255.0f;
    b.vignette[0] = 16.0f / 255.0f;
    b.vignette[1] = 20.0f / 255.0f;
    b.vignette[2] = 30.0f / 255.0f;
    b.vignette[3] = 0.53f;
    b.vignette_radius = 0.3f;
    b.vignette_softness = 0.9f;
    return b;
}

/* What "no change" is for every field. */
static inline KilnScreenEffect kiln_screen_effect_defaults(void) {
    KilnScreenEffect e;
    e.size = sizeof(KilnScreenEffect);
    e.order = 0;
    e.strength = 1.0f;
    e.fade_in = 0.0f;
    e.seconds = -1.0f;
    e.fade_out = 0.0f;
    e.exposure = 0.0f;
    e.contrast = 1.0f;
    e.saturation = 1.0f;
    e.gamma = 1.0f;
    e.temperature = 0.0f;
    e.tint[0] = e.tint[1] = e.tint[2] = 1.0f;
    e.tint[3] = 0.0f;
    e.vignette[0] = e.vignette[1] = e.vignette[2] = 0.0f;
    e.vignette[3] = 0.0f;
    e.vignette_radius = 0.5f;
    e.vignette_softness = 0.5f;
    e.fill[0] = e.fill[1] = e.fill[2] = 0.0f;
    e.fill[3] = 0.0f;
    return e;
}

#ifdef __cplusplus
}
#endif
#endif
