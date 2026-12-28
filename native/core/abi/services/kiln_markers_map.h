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
 * markers.map_pin_size.
 *
 * v5 (1.0, GitHub issue 453; check header.size before calling): rules for single markers of the game, a mod's own marker
 * kinds and the markers the player has not found, as a read. After Worst Map (GreeneyeDS, worst-map-mod-enshrouded, MIT).
 *   - A marker rule names the markers it is for by data (entity, place, type, name id, what the player knows of it) and
 *     says what changes: hidden, another picture, a title, a colour, faded, another size, or the marker's own picture
 *     kept where the game shows a quest's or a rumour's. Kiln matches a row when the row or the rules changed, never while
 *     the map draws. Rules count in this order: priority (higher first), then the newest set, then the later rule of a
 *     set. Each change comes from the first matching rule that has it; HIDE counts only from the very first one.
 *     Capability rows: markers.game_rules (HIDE and TITLE; TITLE also needs markers.map_text) and markers.marker_looks
 *     (the others: a hook on the game's icon draw, in while such a rule is set). Only the game's own markers of the
 *     normal map list are matched: a player's own pins and kiln.markers' rows are other lists and never change.
 *   - A kind is a marker type of a mod's own: kiln.markers draws a marker whose icon_type is the kind's type with the
 *     kind's picture, and the game's map filter lists it like a type of the game. The player's choice in the filter is
 *     Kiln's to keep: it never reaches the game's list, which is saved with the character. Capability row
 *     markers.types. Without it, and after the kind is gone, its markers draw as the base type.
 *   - Owners' rules, watches and kinds go when the owner retires. Nothing here is saved. */
#ifndef KILN_MARKERS_MAP_H
#define KILN_MARKERS_MAP_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_MARKERS_MAP_SERVICE "kiln.markers.map"
#define KILN_MARKERS_MAP_VERSION 5u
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

/* ---- v5 ---- */
#define KILN_MARKERS_MAP_MARKER_RULES_MAX 4096u /* rules one set (owner and group) may have */
#define KILN_MARKERS_MAP_KINDS_MAX 64u          /* kinds registered at one time, over all owners */

/* KilnMarkerRule.match: which fields must fit; all named ones must. 0 is refused. */
enum {
    KILN_MARKER_MATCH_ENTITY = 1u,     /* entity */
    KILN_MARKER_MATCH_POSITION = 2u,   /* position, radius: metres on the map (x and z; the height does not count) */
    KILN_MARKER_MATCH_TYPE = 4u,       /* type: the type the game wrote, never one a rule gave */
    KILN_MARKER_MATCH_LOCA = 8u,       /* loca_id: the marker's name id */
    KILN_MARKER_MATCH_VISIBILITY = 16u /* visibility: a mask of 1 << KILN_MARKER_GAME_* */
};

/* KilnMarkerRule.look: what changes. 0 is refused. */
enum {
    KILN_MARKER_LOOK_HIDE = 1u,      /* not drawn */
    KILN_MARKER_LOOK_ICON = 2u,      /* the picture of type `icon` (a catalog id or a kind's type) */
    KILN_MARKER_LOOK_IMAGE = 4u,     /* the picture `image` (the guid of a keen::UiTextureResource) */
    KILN_MARKER_LOOK_TITLE = 8u,     /* the tooltip's name */
    KILN_MARKER_LOOK_COLOR = 16u,    /* on a coloured pin, the nearest of the game's 8 colours to `rgba` */
    KILN_MARKER_LOOK_FADE = 32u,     /* drawn with `opacity` */
    KILN_MARKER_LOOK_SIZE = 64u,     /* `scale` times its size */
    KILN_MARKER_LOOK_KEEP_ICON = 128u /* its own type's picture where the game shows a quest's or a rumour's */
};

typedef struct KilnMarkerRule {
    uint32_t size;       /* sizeof(KilnMarkerRule) */
    uint32_t match;      /* KILN_MARKER_MATCH_* */
    uint32_t look;       /* KILN_MARKER_LOOK_*; at most one of ICON, IMAGE and KEEP_ICON, HIDE alone */
    int32_t priority;    /* higher first */
    KilnEntity entity;
    uint32_t type;
    uint32_t loca_id;
    uint32_t visibility; /* 1 << KILN_MARKER_GAME_HIDDEN .. 1 << KILN_MARKER_GAME_COMPLETED */
    KilnVec3 position;
    float radius;        /* above 0 */
    float opacity;       /* 0 to 1 */
    float scale;         /* above 0 */
    uint32_t rgba;       /* 0xRRGGBBAA, alpha is not used */
    uint32_t icon;
    uint32_t reserved;   /* 0 */
    uint8_t image[16];   /* the game's byte order (.NET Guid.ToByteArray()) */
    char title[136];     /* UTF-8 with its NUL, one line, 1 to 128 bytes */
} KilnMarkerRule; /* 232 bytes */

/* One rule that changes one marker of the map at the last client step. */
typedef struct KilnMarkerRuleHit {
    uint32_t size;     /* the caller sets hits[0].size to its stride; written hits keep it */
    KilnEntity entity; /* the marker's, 0 without one */
    uint32_t type;     /* the type the game wrote */
    uint32_t loca_id;
    KilnVec3 position;
    KilnOwner owner;   /* whose rule */
    uint32_t group;    /* the set it is in */
    uint32_t rule;     /* its place in that set, from 0 */
    uint32_t gives;    /* KILN_MARKER_LOOK_*: what of the marker's look comes from this rule */
    uint32_t row;      /* the marker's place in game_rows_detail's order of the same step */
} KilnMarkerRuleHit; /* 64 bytes */

/* KilnMarkerKind.flags */
enum {
    KILN_MARKER_KIND_IN_FILTER = 1u, /* the map's filter lists it */
    KILN_MARKER_KIND_ABOVE_FOG = 2u, /* drawn where the map is still covered, too */
    KILN_MARKER_KIND_IMAGE = 4u,     /* `image` is its picture; else the base type's */
    KILN_MARKER_KIND_DOT = 8u,       /* `rgba` is the colour of its dot when the map is zoomed out; else the base type's */
    KILN_MARKER_KIND_LISTED = 16u    /* out only: it is in the filter's list now (the list holds 40) */
};

typedef struct KilnMarkerKind {
    uint32_t size;       /* sizeof(KilnMarkerKind); kinds(): kinds[0].size is the caller's stride */
    uint32_t type;       /* out: the marker type id Kiln gave it; the same for the same key at every start */
    uint32_t base;       /* the game's type (a catalog id for the map) it behaves like and falls back to */
    uint32_t flags;      /* KILN_MARKER_KIND_* */
    float scale;         /* its size as a multiple of the base type's; above 0 */
    uint32_t rgba;       /* DOT: 0xRRGGBBAA */
    uint32_t category;   /* the filter's section: 1 to 4, 0 the base type's */
    uint32_t on;         /* in: whether the filter starts with it on; out: whether it is on */
    uint8_t image[16];
    KilnOwner owner;     /* out */
    char key[136];       /* NUL-terminated, 1 to 128 bytes: unique over all owners ("<mod>:<id>") */
    char name[136];      /* NUL-terminated UTF-8 on one line, 1 to 128 bytes: the tooltip of its markers without a text */
} KilnMarkerKind; /* 328 bytes */

/* The player (by_player 1) or a mod turned a kind on or off in the map's filter. On the client world's thread, at its
 * next step. */
typedef void(KILN_CALL* KilnMarkerKindFilterFn)(uint32_t type, uint32_t on, uint32_t by_player, void* user);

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

    /* ---- v5 (1.0): check header.size >= offsetof(KilnMarkersMapApi, marker_rules_order) + sizeof(void*) ---- */
    /* Replaces the rules `owner` set as `group` (count 0: none); its other groups stay. INVALID_ARGUMENT: owner 0, rules
     * null with count > 0, count above the maximum, a rule's size too small, or a field its match or look names is
     * outside what the struct says. NOT_FOUND: an ICON neither the loaded icon catalog nor the kinds have. UNAVAILABLE: a
     * dedicated server, rules without markers.game_rules, or an ENTITY rule whose world ended during the call. REVOKED: a
     * retired owner. Any thread; from the next client step, in every world: only a group with an ENTITY rule goes when the
     * client world ends (entity ids are used again). A look whose capability is off is left out, the rest of the rule counts. */
    KilnResult(KILN_CALL* set_marker_rules)(KilnOwner owner, uint32_t group, const KilnMarkerRule* rules, uint32_t count);
    /* The rules that change a marker of the map now, marker by marker in the list's order, the first rule first. Results
     * and snapshot as game_rows(): kept while asked for within the last 2 s, so the first call may find none. */
    KilnResult(KILN_CALL* marker_rule_hits)(KilnMarkerRuleHit* hits, uint32_t capacity, uint32_t* count, uint64_t* step);
    /* on 1: game_rows and game_rows_detail also list the markers this character has not found (visibility HIDDEN, flag
     * REMOVED: they are not drawn), until 0 or the owner retires. UNAVAILABLE: a dedicated server, or on without
     * markers.game_hidden. REVOKED: a retired owner. Any thread. */
    KilnResult(KILN_CALL* watch_hidden)(KilnOwner owner, uint32_t on);
    /* Adds a kind, or changes the owner's kind of that key (its type and the player's choice in the filter stay).
     * INVALID_ARGUMENT: owner 0, a size too small, an empty or too long key or name, text that is not one line of UTF-8, a
     * scale not above 0, a category above 4, a base that is not a map type of the loaded catalog, a key another owner has,
     * or more than KILN_MARKERS_MAP_KINDS_MAX kinds. UNAVAILABLE: a dedicated server, or the icon catalog is not loaded
     * yet (kiln.markers catalog_count). REVOKED: a retired owner. Without markers.types the kind is kept and its markers
     * draw as the base type. Any thread. */
    KilnResult(KILN_CALL* add_kind)(KilnOwner owner, const KilnMarkerKind* kind, uint32_t* type);
    /* NOT_FOUND: no such kind of the owner's. Markers that still name it draw as its base type. Any thread. */
    KilnResult(KILN_CALL* remove_kind)(KilnOwner owner, uint32_t type);
    /* Every kind, oldest first. Any thread. */
    KilnResult(KILN_CALL* kinds)(KilnMarkerKind* kinds, uint32_t capacity, uint32_t* count);
    /* Turns a kind on or off in the filter, as the player's click does. NOT_FOUND: no such kind. Any thread. */
    KilnResult(KILN_CALL* set_kind_on)(uint32_t type, uint32_t on);
    /* fn null: none. One callback per owner; it goes when the owner retires. Any thread. */
    KilnResult(KILN_CALL* subscribe_kind_filter)(KilnOwner owner, KilnMarkerKindFilterFn fn, void* user);
    /* The number of the set `owner` has as `group`: another one for every set_marker_rules, 0 while it has none (never set,
     * cleared, or gone with its world). INVALID_ARGUMENT: owner 0. Any thread. */
    KilnResult(KILN_CALL* marker_rules_order)(KilnOwner owner, uint32_t group, uint64_t* order);
} KilnMarkersMapApi;

#ifdef __cplusplus
}
static_assert(sizeof(KilnMarkerMapRow) == 176 && offsetof(KilnMarkerMapRow, position) == 16 &&
                  offsetof(KilnMarkerMapRow, owner) == 40 && offsetof(KilnMarkerMapRow, key) == 105,
              "KilnMarkerMapRow v1 layout");
static_assert(offsetof(KilnMarkersMapApi, rows) == 8, "KilnMarkersMapApi v1 layout");
static_assert(offsetof(KilnMarkersMapApi, set_game_rules) == 16 && offsetof(KilnMarkersMapApi, game_rows) == 24,
              "KilnMarkersMapApi v2 prefix");
static_assert(sizeof(KilnMarkersMapApi) == 128 && offsetof(KilnMarkersMapApi, set_marker_rules) == 56 &&
                  offsetof(KilnMarkersMapApi, subscribe_kind_filter) == 112 &&
                  offsetof(KilnMarkersMapApi, marker_rules_order) == 120,
              "KilnMarkersMapApi v5 layout");
static_assert(sizeof(KilnMarkerRule) == 232 && offsetof(KilnMarkerRule, position) == 32 &&
                  offsetof(KilnMarkerRule, image) == 80 && offsetof(KilnMarkerRule, title) == 96,
              "KilnMarkerRule v5 layout");
static_assert(sizeof(KilnMarkerRuleHit) == 64 && offsetof(KilnMarkerRuleHit, owner) == 40, "KilnMarkerRuleHit v5 layout");
static_assert(sizeof(KilnMarkerKind) == 328 && offsetof(KilnMarkerKind, owner) == 48 &&
                  offsetof(KilnMarkerKind, key) == 56 && offsetof(KilnMarkerKind, name) == 192,
              "KilnMarkerKind v5 layout");
static_assert(offsetof(KilnMarkersMapApi, set_pin_scale) == 40 && offsetof(KilnMarkersMapApi, pin_scale) == 48,
              "KilnMarkersMapApi v4 layout");
static_assert(offsetof(KilnMarkersMapApi, game_rows_detail) == 32 && sizeof(KilnMarkerGameRowDetail) == 312, "map details v3 layout");
static_assert(sizeof(KilnMarkerGameRule) == 16, "KilnMarkerGameRule v2 layout");
static_assert(sizeof(KilnMarkerGameRow) == 48 && offsetof(KilnMarkerGameRow, loca_id) == 20 &&
                  offsetof(KilnMarkerGameRow, position) == 24,
              "KilnMarkerGameRow v2 layout");
#endif
#endif
