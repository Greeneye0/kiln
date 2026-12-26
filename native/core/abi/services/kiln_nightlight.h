/* SPDX-License-Identifier: MIT
 * kiln.nightlight v1: how bright the game's night is drawn, since 0.2.0-dev.33.34 (docs/kiln/services/nightlight.md). Client only: a
 * dedicated server draws nothing. Kiln.Vfx's NightLight and ClientNightLight keep the holds and send one set of values here. Experimental:
 * the adjustment for overhead cover since 1.0 still needs a check in a running game.
 *
 * The night's own light comes from one moon colour in the game's code. Kiln scales what the game computed from it for the picture being
 * drawn, weighted by the game's own fade of the moon, so the day is untouched. Torches, lanterns, spells and the HUD have light of their own.
 * The game's automatic exposure would take the darkness back, so while darkened it gets an upper limit at night.
 *
 * Threads: every function may be called from any thread. The game is changed on the thread that draws the frame (the light and exposure
 *   levers) and on the thread that updates the fog (the fog glow), through kiln.hooks mid links placed at the first set.
 * Off: a game build Kiln has not read this on has no levers (status.available 0 and a reason); set then returns KILN_ERR_UNAVAILABLE. A
 *   value in the game's memory that can't be what it should be turns the levers off for the session, with the reason in status and kiln.log. */
#ifndef KILN_NIGHTLIGHT_H
#define KILN_NIGHTLIGHT_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_NIGHTLIGHT_SERVICE "kiln.nightlight"
#define KILN_NIGHTLIGHT_VERSION 1u

/* The night as asked for. 1 is the game's own, 0 near black, above 1 brighter. NaN, infinite and negative values are refused. */
typedef struct KilnNightLight {
    uint32_t size;          /* sizeof(KilnNightLight) */
    float moon;             /* moonlight on the ground and the clouds */
    float sky;              /* the moon's light in the visible sky and the sky cube */
    float ambient;          /* the sky light bounced into shade */
    float fog_glow;         /* the light the fog gives off by itself */
    float eye_limit;        /* the highest exposure the game's automatic exposure may reach at night; 0 or less: Kiln's default, which
                             * never takes more from the exposure than the strengths above take from the night's light */
} KilnNightLight;

/* Since 1.0, status.reserved[0] explains the limit. For SKY, reserved[1] gives the smoothed open sky percentage.
 * Older clients leave these bytes zero. The status layout and the nightlight channel stay at version 1. */
#define KILN_NIGHT_LIMIT_NONE 0u
#define KILN_NIGHT_LIMIT_MOD 1u
#define KILN_NIGHT_LIMIT_SKY 2u
#define KILN_NIGHT_LIMIT_DEFAULT 3u /* no view or no loaded cells */

typedef struct KilnNightLightStatus {
    uint32_t size;          /* set to sizeof(KilnNightLightStatus) before calling */
    uint8_t available;      /* this game build has the moon, sky, ambient and exposure levers */
    uint8_t fog_available;  /* and the fog glow lever */
    uint8_t hooked;         /* the hooks are placed (from the first set on); 0 with available 1 after a set: call set again */
    uint8_t drawing;        /* a picture of the world went through them in the last second */
    float moon, sky, ambient, fog_glow; /* the values drawn now (they ease after a set); 1 where a lever is off or not hooked yet */
    float eye_limit;        /* the exposure limit in force now, as set or adjusted for overhead cover */
    float eye_share;        /* how much of the limit applies, 0 none .. 1 all */
    float night;            /* 0 day .. 1 night in the last picture of the world; -1: none seen */
    float eye_brightness;   /* the game's average picture brightness (log2), of the last picture of the world */
    float eye_exposure;     /* the exposure the game chose for it, before Kiln's limit */
    float eye_used;         /* the exposure the picture was drawn with */
    float eye_black;        /* the part of the picture that was black, 0..1: the game counts black as bright once it is over 28 % */
    uint8_t eye_known;      /* 1: the four numbers above were read */
    uint8_t reserved[3];
    char reason[160];       /* why something is off; empty when nothing is */
} KilnNightLightStatus;

typedef struct KilnNightLightApi {
    KilnServiceHeader header;
    /* The night to draw from now on, reached linearly over fade_seconds (0..3600, clamped). values NULL: the game's own night.
     * KILN_OK, KILN_ERR_INVALID_ARGUMENT, or KILN_ERR_UNAVAILABLE (the levers are off; status.reason says why). */
    KilnResult(KILN_CALL* set)(const KilnNightLight* values, float fade_seconds);
    KilnResult(KILN_CALL* status)(KilnNightLightStatus* out);
} KilnNightLightApi;

#ifdef __cplusplus
}
#endif
#endif
