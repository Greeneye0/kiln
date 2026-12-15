// SPDX-License-Identifier: MIT
// gate: binder hosted (kiln-emf: a private service table; it writes no game memory)
// kiln.emf.hud v1: the lines of EMF's hud_set for Kiln's line boxes (managed Kiln.Ui, services/Kiln.Ui/EmfHudLines.cs holds the
// matching `internal struct Table` and `KilnEmfHudLine`). Private to the two sides, like kiln.emf.settings (settings_service.h):
// not in core/abi/services and not in include/emf. Kiln.Ui finds it with Services.Get<Table>("kiln.emf.hud", 1) and checks
// header.size and header.version; kiln-emf registers it in kiln_plugin_main. A core or a kiln-emf without it: the lines are
// drawn by kiln-emf itself, at fixed places (api_game.cpp hud_frame).
//
// The consumer rule. kiln-emf draws the lines itself unless a consumer holds a claim. `claim(1)` holds it for
// KILN_EMF_HUD_CLAIM_MS from the call (kiln-emf's own clock); the consumer repeats it before that runs out, as long as it draws
// the lines. `claim(0)` gives it up at once. A claim that is not renewed (the consumer is gone, or never got as far as drawing)
// runs out and kiln-emf draws the lines again from the next frame. The notes (`notify`) are always drawn by kiln-emf.
//
// Every function may be called from any thread. The lines are the model of hud_set (id 1-48 bytes of A-Za-z0-9_.-, text cut to
// 160 bytes at a character boundary, at most 32 lines, empty text removes the line); hud_set may be called from game threads,
// so the model is behind one mutex that snapshot takes; generation() is a lock-free read.
#pragma once
#include <stdint.h>

#include "kiln_api.h"

#define KILN_EMF_HUD_SERVICE "kiln.emf.hud"
#define KILN_EMF_HUD_VERSION 1u

#define KILN_EMF_HUD_MAX_LINES 32u   /* lines at most; a snapshot buffer of this many entries always fits */
#define KILN_EMF_HUD_ID_MAX 48u      /* bytes of an id */
#define KILN_EMF_HUD_TEXT_MAX 160u   /* bytes of a line's text */
#define KILN_EMF_HUD_CLAIM_MS 5000u  /* how long a claim holds without being renewed */

/* One line, 224 bytes. place: 0 top right, 1 bottom right, 2 bottom left (EMF_HUD_*). rgba: 0xRRGGBBAA, 0 = no colour given.
 * id and text are UTF-8 (the id ASCII) with their lengths, without a NUL; bytes past the length are 0. */
typedef struct KilnEmfHudLine {
    uint32_t place;
    uint32_t rgba;
    uint32_t id_len;
    uint32_t text_len;
    char id[KILN_EMF_HUD_ID_MAX];
    char text[KILN_EMF_HUD_TEXT_MAX];
} KilnEmfHudLine;

typedef struct KilnEmfHudApi {
    KilnServiceHeader header; /* { sizeof(KilnEmfHudApi), KILN_EMF_HUD_VERSION } */

    /* Goes up by one whenever a line is added, changed or removed (a hud_set that changes nothing leaves it). It starts at 0.
     * A lock-free read: the UI tick may call it every frame. */
    uint32_t(KILN_CALL* generation)(void);

    /* Copies the lines into out[0..*out_count), ordered by place (0, 1, 2), then by the id's bytes, as EMF orders them.
     * *out_count is the number of lines; *out_generation (optional) is the generation of exactly these lines.
     * KILN_ERR_BUFFER_TOO_SMALL: capacity is below the number of lines (*out_count says how many), out is untouched; a capacity
     * of KILN_EMF_HUD_MAX_LINES never is. KILN_ERR_INVALID_ARGUMENT: out_count null, or out null with a capacity. */
    KilnResult(KILN_CALL* snapshot)(KilnEmfHudLine* out, uint32_t capacity, uint32_t* out_count, uint32_t* out_generation);

    /* on != 0: the consumer draws the lines and kiln-emf does not, for KILN_EMF_HUD_CLAIM_MS from this call (a renewal is the
     * same call). on == 0: the consumer stops drawing them; kiln-emf draws them again. */
    void(KILN_CALL* claim)(uint32_t on);
} KilnEmfHudApi;

namespace kemf {
static_assert(sizeof(KilnEmfHudLine) == 224, "KilnEmfHudLine ABI size");
const KilnEmfHudApi* hud_service();  // api_game.cpp
}
