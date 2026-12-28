/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with the build stamp, never an ABI promise.
 *
 * kiln.internal.ui.glyphs v1 (client): letters as small pictures, for text Kiln.Ui puts on a render texture (a sign's text
 * on a scene surface). The overlay's own fonts, so a letter looks as it does in Kiln's windows and has the same fallbacks.
 *
 * read(font, em, glyphs, count, coverage, capacity, used, line): inside a draw callback only (KILN_ERR_WRONG_THREAD
 * elsewhere). font: KILN_UI_FONT_*; em: pixels per em, 4..128. For each glyphs[i].codepoint it fills the rest and appends
 * width x height bytes of coverage (0..255, rows top down) at glyphs[i].offset. A glyph that no longer fits in `capacity` ends
 * the call: *done says how many were filled, the caller asks again with the rest. line: {ascent, line height} in pixels.
 */
#pragma once
#include <stdint.h>

#include "kiln_api.h"

#ifdef __cplusplus
extern "C" {
#endif

enum {
    KILN_GLYPH_FOUND = 1u,      /* some font of the overlay has the letter */
    KILN_GLYPH_INK = 2u,        /* it has a picture (a space has none) */
    KILN_GLYPH_OTHER_FACE = 4u, /* not from the font asked for: that one lacks it, or is not loaded yet */
};

typedef struct KilnGlyphPicture {
    uint32_t codepoint;     /*  0 in */
    uint32_t flags;         /*  4 KILN_GLYPH_* */
    float advance;          /*  8 pixels to the next letter */
    float left, top;        /* 12 the picture's top left from the pen and the line's top */
    uint32_t width, height; /* 20 */
    uint32_t offset;        /* 28 in the coverage buffer */
} KilnGlyphPicture;         /* 32 bytes */

typedef struct KilnUiGlyphsApi {
    KilnServiceHeader header; /* { sizeof(KilnUiGlyphsApi), 1 } */
    KilnResult(KILN_CALL* read)(uint32_t font, float em, KilnGlyphPicture* glyphs, uint32_t count, uint8_t* coverage,
                                uint32_t capacity, uint32_t* done, float line[2]);
    uint64_t(KILN_CALL* generation)(void);  /* font and look changes, any thread */
    uint32_t(KILN_CALL* field_wrap)(void); /* draw callback, just before a multi-line text field: its long lines break at its edge */
    /* The next two: draw callback, just after a text field, in UTF-8 bytes of its text; 0: not now. */
    uint32_t(KILN_CALL* field_marked)(uint32_t* from, uint32_t* to); /* what is marked while it takes the keys */
    uint32_t(KILN_CALL* field_mark)(uint32_t from, uint32_t to);     /* marks it (past the end: the end) and takes a changed text */
} KilnUiGlyphsApi;

#ifdef __cplusplus
}
#endif
