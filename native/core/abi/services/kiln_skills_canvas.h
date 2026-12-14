/* SPDX-License-Identifier: MIT
 * kiln.skills.canvas v2 (since 0.2.0-dev.32.14; v2's labels since 0.2.0-dev.33.4): the game's own skill-tree page as
 * this client draws it: where its view is (zoom, centre, the view's rectangle in UI units), the nodes the page shows
 * with their canvas positions, its spec labels (v2), and a glide of the view to a canvas point with the game's own
 * glide. Served by kiln-skills.dll on the game client.
 * Capability: skills.canvas (sigdb client.d/skills-canvas.json). Managed face: Kiln.Skills' SkillTreeCanvas (which also
 * draws the highlights, on Kiln's overlay). Guide: docs/kiln/services/skills.md ("The game's skill-tree page").
 *
 * How the game keeps the page (from GreeneyeDS' Find mod, find-enshrouded src/skills.cpp, MIT): the page keeps two
 * blocks in the UI's hash-keyed state store, the skill tree (its node entries, each pointing at the node's record with
 * its id, type, name and uiPosition) and the zoomable canvas (zoom, the centre drawn, the zoom pivot, the view's size and
 * middle, the start of a glide). A node shows at view origin + middle + pivot - zoom * centre + zoom * uiPosition (UI
 * units); writing the glide's start time, its from point (the centre drawn) and the new centre makes the game glide
 * there in its own 0.65 s.
 *
 * When it reads: kiln-skills links the page's draw function (skills/TreePage). While a caller read in the last
 * KILN_SKILLS_CANVAS_DEMAND_MS milliseconds, or a glide waits, the link finds the two blocks before the page draws (they
 * are the previous frame's, kept while the page draws every frame), copies the numbers and the nodes, applies a waiting
 * glide, and lets the page draw. Nothing else is written; no game pointer leaves the link.
 *
 *   state   what the page showed when it was last drawn. open = the page drew in the last KILN_SKILLS_CANVAS_OPEN_MS.
 *           KILN_ERR_NOT_FOUND: on, but no copy yet (the page not drawn since the first read, or its blocks not found).
 *           KILN_ERR_UNAVAILABLE: skills.canvas is off (detail says why), or this is no game client.
 *   nodes   the nodes of the last copy (page order). More than capacity: the first capacity rows and
 *           KILN_ERR_BUFFER_TOO_SMALL; capacity 0 with out NULL asks for the count.
 *   glide   asks the game's own glide to canvas point (x, y) at the page's next draw, for `owner`. One glide waits at a
 *           time (a newer one replaces it); one the page does not draw within KILN_SKILLS_CANVAS_GLIDE_WAIT_MS is dropped.
 *           KILN_ERR_NOT_FOUND: the page is not open now (nothing waits). KILN_ERR_INVALID_ARGUMENT: x or y not finite.
 *           state's glides_done / glides_dropped count what became of them.
 *   cancel  drops the glide of `owner` that waits (its mod unloads, the world was left). KILN_OK also when none waited.
 *   labels  (v2, 0.2.0-dev.33.4, kiln#283) the page's spec labels as it draws them: the game's (as mods moved, recoloured,
 *           retexted or hid them) in the game's order, then the mods' own ("gameTree": {"labels"}), each with its canvas
 *           point. Read from the UI bundle, so they answer with the page closed. More than capacity: the first
 *           capacity rows and KILN_ERR_BUFFER_TOO_SMALL; capacity 0 with out NULL asks for the count.
 *           KILN_ERR_UNAVAILABLE: skills.labels is off (sigdb client.d/skills-look.json) or this is no game client.
 *           KILN_ERR_NOT_FOUND: the game's UI is not loaded yet.
 * Threads: every function on any thread; the copy is taken on the game's UI thread. */
#ifndef KILN_SKILLS_CANVAS_H
#define KILN_SKILLS_CANVAS_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_SKILLS_CANVAS_SERVICE "kiln.skills.canvas"
#define KILN_SKILLS_CANVAS_VERSION 2u /* 2 since 0.2.0-dev.33.4: labels */
#define KILN_SKILLS_CANVAS_DEMAND_MS 5000u
#define KILN_SKILLS_CANVAS_OPEN_MS 250u
#define KILN_SKILLS_CANVAS_GLIDE_WAIT_MS 2000u
#define KILN_SKILLS_CANVAS_MAX_NODES 4096u /* 1024 before 0.2.0-dev.33 (skills.page_overflow); size buffers from nodes' count */

typedef struct KilnSkillsCanvasNode {
    uint32_t id;    /* 0: the game's SkillNodeId */
    uint32_t type;  /* 4: the game's SkillNodeType of the node's record */
    float x, y;     /* 8, 12: its uiPosition (canvas units) */
} KilnSkillsCanvasNode; /* 16 */

typedef struct KilnSkillsCanvasState {
    uint32_t size;         /* 0: sizeof(KilnSkillsCanvasState), set by the caller */
    uint8_t on;            /* 4: skills.canvas resolved and qualified here, its link is in, nothing faulted */
    uint8_t open;          /* 5: the page drew in the last KILN_SKILLS_CANVAS_OPEN_MS */
    uint8_t reading;       /* 6: a caller read in the last KILN_SKILLS_CANVAS_DEMAND_MS (the link copies) */
    uint8_t glide_waiting; /* 7: a glide waits for the page's next draw */
    float zoom;            /* 8: UI units per canvas unit */
    float centre_x, centre_y;  /* 12: the centre drawn (canvas units) */
    float scaled_x, scaled_y;  /* 20: zoom * the centre drawn, as the game keeps it (UI units) */
    float pivot_x, pivot_y;    /* 28: the zoom pivot (UI units) */
    float middle_x, middle_y;  /* 36: the view's middle (UI units, from its top left) */
    float view_x, view_y;      /* 44: the view's top left (UI units, the game's canvas) */
    float view_w, view_h;      /* 52: the view's size (UI units) */
    uint32_t nodes;            /* 60: nodes in the copy */
    uint64_t draws;            /* 64: the page's draws Kiln saw since boot */
    uint64_t copies;           /* 72: copies taken since boot */
    int64_t age_ms;            /* 80: since the copy was taken */
    uint32_t glides_done;      /* 88: glides written to the page since boot */
    uint32_t glides_dropped;   /* 92: glides dropped (the page not drawn in time, its blocks not found, cancelled) */
    char detail[128];          /* 96: why it is off; while on without a copy, why the last read took none; "" else */
} KilnSkillsCanvasState;       /* 224 */

/* v2: a spec label of the page (the game's keen::UiSkillTreeClassHint as drawn, kiln#283) */
#define KILN_SKILLS_LABEL_GAME 0u    /* the game's own, unchanged */
#define KILN_SKILLS_LABEL_CHANGED 1u /* the game's, changed by a mod */
#define KILN_SKILLS_LABEL_MOD 2u     /* a mod's own */
typedef struct KilnSkillsCanvasLabel {
    uint32_t tag;          /* 0: the LocaTagId of the text drawn (FNV-1a-32 of guid) */
    uint32_t game_tag;     /* 4: a game label's own tag id (how mods name it); 0 for a mod's label */
    uint8_t guid[16];      /* 8: the LocaTagReference GUID drawn (.NET byte order) */
    float x, y;            /* 24, 28: its canvas point (the tree's units, like a node's uiPosition) */
    int32_t direction;     /* 32: the game's directionDegrees */
    float distance;        /* 36: the game's distanceFromRing (canvas units) */
    uint32_t color;        /* 40: the UiColor drawn, 0xAABBGGRR */
    float intensity;       /* 44: its intensity */
    uint8_t primary;       /* 48: the game's isPrimary (which open fade it follows) */
    uint8_t source;        /* 49: KILN_SKILLS_LABEL_* */
    uint8_t reserved[2];   /* 50 */
    char mod[68];          /* 52: the mod that added it or changed it last, UTF-8, NUL-terminated ("" for the game's) */
} KilnSkillsCanvasLabel;   /* 120 */
typedef struct KilnSkillsCanvasApi {
    KilnServiceHeader header;  /* KILN_SKILLS_CANVAS_VERSION; append-only */
    KilnResult(KILN_CALL* state)(KilnSkillsCanvasState* out);
    KilnResult(KILN_CALL* nodes)(KilnSkillsCanvasNode* out, uint32_t capacity, uint32_t* out_count);
    KilnResult(KILN_CALL* glide)(KilnOwner owner, float x, float y);
    KilnResult(KILN_CALL* cancel)(KilnOwner owner);
    /* v2 (0.2.0-dev.33.4) */
    KilnResult(KILN_CALL* labels)(KilnSkillsCanvasLabel* out, uint32_t capacity, uint32_t* out_count);
} KilnSkillsCanvasApi;

#ifdef __cplusplus
}
#endif

#ifdef __cplusplus
static_assert(sizeof(KilnSkillsCanvasNode) == 16 && offsetof(KilnSkillsCanvasNode, x) == 8, "KilnSkillsCanvasNode");
static_assert(sizeof(KilnSkillsCanvasState) == 224 && offsetof(KilnSkillsCanvasState, draws) == 64, "KilnSkillsCanvasState");
static_assert(offsetof(KilnSkillsCanvasState, detail) == 96 && offsetof(KilnSkillsCanvasState, view_w) == 52, "state tail");
static_assert(sizeof(KilnSkillsCanvasLabel) == 120 && offsetof(KilnSkillsCanvasLabel, x) == 24 &&
                  offsetof(KilnSkillsCanvasLabel, color) == 40 && offsetof(KilnSkillsCanvasLabel, mod) == 52, "KilnSkillsCanvasLabel");
static_assert(sizeof(KilnSkillsCanvasApi) == 48, "KilnSkillsCanvasApi is 48 bytes on x64 (40 in v1)");
#endif

#endif /* KILN_SKILLS_CANVAS_H */
