/* SPDX-License-Identifier: MIT
 * kiln.markers.map v1 (kiln-markers.dll, game client only, since dev.32; GitHub issue 154): the markers kiln.markers put
 * on the game's world map at the last client step, read only, for the map's hit test (Kiln.Map: which marker is under
 * the cursor of a click). A separate table: kiln.markers v1 is unchanged.
 *
 * rows(): the rows admitted to the MAP surface at the last client world step (local and received, best first), with the
 * position the map shows each at (a followed marker's position at that step). Each row names its publisher's namespace
 * (a managed mod's id) and its key. Rows not on the map (another surface only, no room, a capability off) are not listed.
 * The list is cleared when the client world stops. Any thread (a copy under a lock).
 *
 * Results: KILN_ERR_INVALID_ARGUMENT for a null count, or rows with capacity > 0 and rows[0].size smaller than v1 (the
 * caller's stride). Otherwise KILN_OK: *count = the rows there are, min(capacity, *count) of them written at stride
 * rows[0].size, *step = the client step they are of (0 = none yet). KILN_ERR_UNAVAILABLE on a dedicated server.
 *
 * v2 (0.2.0-dev.32.13, lane gel-native-map; check header.size before calling set_game_rules or game_rows): the game's
 * own markers on its map. Guided by Worst Map (GreeneyeDS, worst-map-mod-enshrouded, MIT). The game fills the map's
 * normal marker list at every client step (replicate_map_markers_for_ui); after each client step, before kiln.markers'
 * own rows go in, the rules change the game's rows of that list: HIDE takes a type's rows out, RETYPE draws them with
 * another type's icon, SHOW keeps a type's rows the game hides (visibility Hidden) with the visibility the rule names.
 * Rules match the type the game wrote, never a type a rule gave; a type's newest rule (of every owner) wins. Nothing
 * is saved and nothing changes in the world: retiring the owner or an empty list gives the game's own rows back at the
 * next step. The compass, the world labels and the game's other lists (labels, special) are not changed.
 *   - Capability rows: markers.game_rows (rules and the snapshot: the map list's guards, markers.client_map, and the
 *     end of each client step, markers.client_map_steps, and markers.game_visibility's named per-build translation),
 *     markers.game_rules (writes: also needs kiln.map's shared map.markers.refresh and owner retirement), and
 *     markers.game_hidden (SHOW: a mid at the replicate's
 *     hidden test sends a hidden marker down the game's own path for a marker without visibility while a SHOW rule is
 *     set; the sigdb feature with its measured-build qualification). Without markers.game_hidden, SHOW rules are taken
 *     and kept but show nothing (the game never lists the hidden rows).
 *   - The list holds KILN_MARKERS_MAP_ROWS_MAX entries; with SHOW rules the game also lists its hidden markers until
 *     the rules take them out again, and what does not fit is left out in the game's own order.
 * v3 appends game_rows_detail: entity identity and a never-empty display name, without changing v2 rows.
 *
 * v4 (1.0, GitHub issue 330; check header.size before calling set_pin_scale or pin_scale): the size of the player's own
 * map pins. After Worst Map (GreeneyeDS, worst-map-mod-enshrouded, MIT). A hook on the game's pin draw multiplies the
 * size of each pin the player placed; Kiln's rows and the game's markers are untouched, also with a pin icon. The newest
 * set scale counts; retiring its owner brings the one before back, else 1. Nothing is stored. Capability row
 * markers.map_pin_size. */
#ifndef KILN_MARKERS_MAP_H
#define KILN_MARKERS_MAP_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_MARKERS_MAP_SERVICE "kiln.markers.map"
#define KILN_MARKERS_MAP_VERSION 4u
#define KILN_MARKERS_MAP_ROWS_MAX 1024u

typedef struct KilnMarkerMapRow {
    uint32_t size;      /* the caller sets rows[0].size to its stride (>= sizeof v1); written rows keep the caller's size */
    uint32_t source;    /* KILN_MARKER_LOCAL (0) or KILN_MARKER_RECEIVED (3), kiln_markers.h */
    uint32_t icon_type; /* the map icon (a catalog id) */
    uint32_t reserved;
    KilnVec3 position;  /* metres, where the map shows it at that step */
    char owner[65];     /* the publisher's namespace, NUL-terminated (a managed mod: its mod id) */
    char key[65];       /* the marker's key, NUL-terminated */
    uint8_t pad[6];
} KilnMarkerMapRow; /* 176 bytes */

/* ---- v2 ---- */
#define KILN_MARKERS_MAP_RULES_MAX 256u /* rules one owner may set */

/* KilnMarkerGameRule.action */
enum { KILN_MARKER_GAME_HIDE = 1u, KILN_MARKER_GAME_SHOW = 2u, KILN_MARKER_GAME_RETYPE = 3u };

/* Kiln's stable public visibility protocol. Translated to/from the running build's game byte using the qualified
 * markers/visibility.* sigdb constants (markers.game_visibility), never written as a raw ordinal. */
enum {
    KILN_MARKER_GAME_HIDDEN = 0u,
    KILN_MARKER_GAME_HINT = 1u,
    KILN_MARKER_GAME_VISIBLE = 2u,
    KILN_MARKER_GAME_COMPLETED = 3u,
};

typedef struct KilnMarkerGameRule {
    uint32_t size;   /* sizeof(KilnMarkerGameRule) */
    uint32_t action; /* KILN_MARKER_GAME_HIDE, _SHOW or _RETYPE */
    uint32_t type;   /* the game's marker type id the rule is for (a catalog id: Kiln.MarkerIcon.Id); not 0 */
    uint32_t value;  /* RETYPE: the type id it draws as (not 0; a catalog id when the catalog is loaded); SHOW: the
                        visibility it shows with (HINT, VISIBLE or COMPLETED); HIDE: 0 */
} KilnMarkerGameRule; /* 16 bytes */

/* KilnMarkerGameRow.flags */
enum {
    KILN_MARKER_GAME_ROW_REMOVED = 1u, /* a rule (HIDE, or a hidden row no SHOW rule keeps) took it out */
    KILN_MARKER_GAME_ROW_RETYPED = 2u, /* drawn as shown_type */
    KILN_MARKER_GAME_ROW_SHOWN = 4u,   /* a hidden row a SHOW rule keeps */
};

typedef struct KilnMarkerGameRow {
    uint32_t size;       /* the caller sets rows[0].size to its stride (>= sizeof v2); written rows keep it */
    uint32_t type;       /* the type the game wrote */
    uint32_t shown_type; /* the type it is drawn as (type unless RETYPED; 0 when REMOVED) */
    uint32_t visibility; /* public KILN_MARKER_GAME_* visibility, translated from the game's original byte */
    uint32_t flags;      /* KILN_MARKER_GAME_ROW_* */
    uint32_t loca_id;    /* the marker's loca id (the game's key for its name; 0 none) */
    KilnVec3 position;   /* metres */
} KilnMarkerGameRow; /* 48 bytes */

/* v3: identity and player-facing name, without changing the v2 row or its stride. */
typedef struct KilnMarkerGameRowDetail {
    uint32_t size;                /* caller's stride; >= sizeof(KilnMarkerGameRowDetail) */
    KilnEntity entity;            /* the game's entity; 0 for a row not attached to an entity */
    KilnMarkerGameRow marker;     /* the original v2 values; marker.size = sizeof(KilnMarkerGameRow) */
    char display_name[256];       /* never empty: game text, catalog alias, then a derived readable name */
} KilnMarkerGameRowDetail;

typedef struct KilnMarkersMapApi {
    KilnServiceHeader header; /* { sizeof(KilnMarkersMapApi), KILN_MARKERS_MAP_VERSION } */
    KilnResult(KILN_CALL* rows)(KilnMarkerMapRow* rows, uint32_t capacity, uint32_t* count, uint64_t* step);

    /* ---- v2 (0.2.0-dev.32.13): check header.size >= offsetof(KilnMarkersMapApi, game_rows) + sizeof(void*) ---- */
    /* Replaces `owner`'s rules with `rules` (count 0: none). INVALID_ARGUMENT: owner 0, rules null with count > 0,
     * count above KILN_MARKERS_MAP_RULES_MAX, a rule's size too small, an unknown action, type 0, a RETYPE to 0 or a
     * SHOW visibility outside HINT..COMPLETED, two rules for one type. NOT_FOUND: a RETYPE to a type the loaded icon
     * catalog does not have. UNAVAILABLE: a dedicated server, or nonempty rules without markers.game_rows and
     * markers.game_rules (qualified visibility translation, owner retirement and map.markers.refresh). The capability
     * rows say why: Retype, Hide and Show all need the cache refresh and never guess a missing build's values. Empty
     * rules may always clear a live client's owner, even after a feature went off. REVOKED: a retired owner (checked
     * atomically with publication against mark/drop). Any thread; they apply from the next client step. */
    KilnResult(KILN_CALL* set_game_rules)(KilnOwner owner, const KilnMarkerGameRule* rules, uint32_t count);
    /* The game's rows of the normal map list at the last client step, as the game wrote them, with what the rules did
     * (flags, shown_type). Results as rows(): rows[0].size the stride (>= sizeof KilnMarkerGameRow), *count the rows
     * there are, *step their client step (0 = none yet). Kept only while some owner has rules or asked within the
     * last 2 s (the first call starts it: the next step has them). UNAVAILABLE: a dedicated server or
     * markers.game_rows off. Any thread. */
    KilnResult(KILN_CALL* game_rows)(KilnMarkerGameRow* rows, uint32_t capacity, uint32_t* count, uint64_t* step);
    /* ---- v3 (upcoming mod API): check header.size before calling. Any thread, same lazy snapshot and admission as
     * game_rows, but the stride is KilnMarkerGameRowDetail. KILN_ERR_UNAVAILABLE when markers.game_identity is off
     * (also needs markers.game_rows). No game pointers escape. Existing v1/v2 tables/rows retain their layouts. */
    KilnResult(KILN_CALL* game_rows_detail)(KilnMarkerGameRowDetail* rows, uint32_t capacity, uint32_t* count, uint64_t* step);

    /* ---- v4 (1.0): check header.size >= offsetof(KilnMarkersMapApi, pin_scale) + sizeof(void*) ---- */
    /* `owner`'s size for the player's own map pins (1: the game's size), in place of the one it set before; 0 takes it
     * away. INVALID_ARGUMENT: owner 0, or a scale below 0, not finite, or not 0 and outside what a float holds.
     * UNAVAILABLE: a dedicated server, or a scale above 0 without markers.map_pin_size (0 is always taken on a client).
     * REVOKED: a retired owner (checked atomically with publication against retirement). Any thread; the next draw of
     * the map has it. */
    KilnResult(KILN_CALL* set_pin_scale)(KilnOwner owner, double scale);
    /* The scale in force. UNAVAILABLE (and 1) on a dedicated server or without markers.map_pin_size. Any thread. */
    KilnResult(KILN_CALL* pin_scale)(double* scale);
} KilnMarkersMapApi;

#ifdef __cplusplus
}
static_assert(sizeof(KilnMarkerMapRow) == 176 && offsetof(KilnMarkerMapRow, position) == 16 &&
                  offsetof(KilnMarkerMapRow, owner) == 40 && offsetof(KilnMarkerMapRow, key) == 105,
              "KilnMarkerMapRow v1 layout");
static_assert(offsetof(KilnMarkersMapApi, rows) == 8, "KilnMarkersMapApi v1 layout");
static_assert(sizeof(KilnMarkersMapApi) == 56 && offsetof(KilnMarkersMapApi, set_game_rules) == 16 &&
                  offsetof(KilnMarkersMapApi, game_rows) == 24,
              "KilnMarkersMapApi v2 prefix");
static_assert(offsetof(KilnMarkersMapApi, set_pin_scale) == 40 && offsetof(KilnMarkersMapApi, pin_scale) == 48,
              "KilnMarkersMapApi v4 layout");
static_assert(offsetof(KilnMarkersMapApi, game_rows_detail) == 32 && sizeof(KilnMarkerGameRowDetail) == 312, "map details v3 layout");
static_assert(sizeof(KilnMarkerGameRule) == 16, "KilnMarkerGameRule v2 layout");
static_assert(sizeof(KilnMarkerGameRow) == 48 && offsetof(KilnMarkerGameRow, loca_id) == 20 &&
                  offsetof(KilnMarkerGameRow, position) == 24,
              "KilnMarkerGameRow v2 layout");
#endif
#endif
