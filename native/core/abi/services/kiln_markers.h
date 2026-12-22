/* SPDX-License-Identifier: MIT
 * kiln.markers v1 (kiln-markers.dll): session-only markers by key on the game's map, Kiln's drawn compass strip and
 * world labels, set locally by a client mod or sent by a server mod to Kiln clients; and the internal
 * kiln.markers.bridge v1 the managed built-in receiver (Kiln.Markers) uses to carry them. The ABI root table is
 * unchanged. Contract: dossier chapter 04 (§4, §5); guide: docs/kiln/services/markers.md.
 *
 * Session only. Nothing here is saved: client records clear when the client world stops, received records when the
 * link or the server world changes, sent records when the server world stops. Restarting does not restore anything.
 *
 * Publishers. A publisher binds one stable namespace (1 to 64 bytes of [A-Za-z0-9_.:-]) to its owner with bind_owner;
 * a managed mod is bound to its mod id by Kiln.Markers. Keys follow the same grammar. A record is identified by
 * (source, publisher generation, namespace, key): a remote publisher with the same namespace cannot overwrite a local
 * record. release_owner is mandatory before a native publisher unloads; Kiln.Markers calls it when a mod retires. Since
 * 0.2.0-dev.32.24 (bugs-1206) the service also sees core owner_revoke (kiln.hooks' owner cleanup: a mod unloading, a
 * plugin whose start failed, a stopped Greeneye generation): on the revoking thread, without waiting, the owner's
 * subscriptions take no new call, and its records, anchor references and namespace go as on release_owner (which may
 * still be called, before or after, and still waits for a running callback); from then on the owner's bind_owner and
 * subscribe answer KILN_ERR_REVOKED.
 *
 * Results (Kiln's one error rule). KILN_ERR_INVALID_ARGUMENT: a bad ABI size, identifier, UTF-8 text, coordinate,
 * icon or world kind (a KilnMarkerResult the call writes then holds the reason in words). KILN_ERR_WRONG_THREAD: a
 * synchronous capture or server operation on the wrong world thread. KILN_ERR_UNAVAILABLE: a capability is off (a
 * KilnMarkerResult the call writes then holds the capability's exact name as its reason, e.g. "markers.compass").
 * Every other answer is KILN_OK with result.status: ACCEPTED, or a refusal by the current game, store or peer state
 * (NOT_FOUND, FULL, NOT_READY, ...) with committed = 0 and the reason in words, unless a server store committed
 * before a delivery refusal (PARTIAL). Re-setting an identical value is ACCEPTED with affected = 0 and no event; a
 * clear of an empty scope likewise. Every caller sets the size of each struct it passes (input and output); a size
 * smaller than its v1 prefix is KILN_ERR_INVALID_ARGUMENT, a larger one is accepted. Optional tails are checked
 * field by field against size (Spec v1 prefix: 96 bytes; Peer v1 prefix: 40 bytes).
 *
 * Limits (policy, not engine limits): no count limit on local records (since 0.2.0-dev.32.24; 128 per namespace, 512
 * local and 1024 on a client in all before); 512 received records and 128 of one namespace (what kiln:markers v1
 * carries). Sent (send): 128 per mod per player, 512 per player in total (limits of the marker link; per player since
 * 0.2.0-dev.32.24, 128 per namespace across all players before): each player's view (the broadcast, which counts for
 * every player and later joins, with that player's layer over it) stays within them, else FULL for that call; at most 64 accepted changes of one publisher (256 of all) wait for the next client step's
 * dispatch, the next one is FULL; 64 distinct namespaces per process. Text is interned in a process-lifetime arena:
 * 4 MiB in all and 256 KiB of new text per namespace; the same text again costs nothing, and nothing is given back on
 * removal (FULL when exhausted). Nothing is ever evicted.
 *
 * World kinds are kiln_api.h's KILN_WORLD_* values: KILN_WORLD_SERVER (0), KILN_WORLD_CLIENT (2). KILN_WORLD_PREDICTION
 * (1) is refused (KILN_ERR_INVALID_ARGUMENT). (Chapter 04 §4.2 numbers client 1 and prediction 2; coordinator ruling 6
 * of the dev.28 wave keeps the tree's values.)
 *
 * Threads: catalog_count, catalog_at, catalog_resolve, world_epoch, release_anchor, the local mutations
 * (set_local, remove_local, clear_local), subscribe, unsubscribe, bind_owner and release_owner: any thread.
 * capture_anchor: the requested world's thread (between its steps). send, unsend, clear_sent, suppress_sent: the server
 * tick thread. The reads (since 1.0: get_local, list_client, list_sent): any thread. Events: see subscribe.
 *
 * Read it back (since 1.0). What set_local and the server layers hold reads back by the same key: get_local (an owner's
 * local record), list_client (every local and received record of a client) and list_sent (one of an owner's sent layers,
 * its suppressions included), each as a KilnMarkerRecord.
 *
 * Capabilities (kiln.caps rows): "kiln.markers" (this table), "markers.local" (the local store; needs
 * world.lifecycle; client side), "markers.catalog" (the icon catalog; readiness is catalog_count's generation),
 * "markers.map" (guarded native map icons), "markers.compass" (Kiln's drawn compass strip), "markers.world" (drawn
 * world labels), "markers.nameplates" (a world label that follows an entity), "markers.anchors.client",
 * "markers.anchors.server", "markers.send" (server layers and the built-in receiver's link), "markers.map_text"
 * (the game's map tooltip shows a NATIVE_TOOLTIP marker's text: markers.map and the game build's tooltip check, sigdb
 * markers.map_tooltip_text; WRONG_SIDE on a dedicated server), "markers.map_color" (a custom-pin map icon takes the
 * nearest of the game's 8 pin colours to rgba: markers.map and the game build's pin colour check, sigdb
 * markers.map_pin_color; never refuses, map pins stay white while it is off; WRONG_SIDE on a dedicated server),
 * "markers.map_delete" (since 0.2.0-dev.32.16: the game's own Remove of a custom-pin map marker is seen on a Kiln row:
 * markers.map and the game build's Remove check, sigdb markers.map_delete; on a dedicated server it says whether the
 * server takes its players' deletes over the marker link). A spec that asks for a surface whose row is off is
 * KILN_ERR_UNAVAILABLE naming that row; nothing is drawn partly. send takes NATIVE_TOOLTIP: each player whose client
 * cannot show it is refused for that spec (REQUIRES_CLIENT).
 *
 * Player deletes (since 0.2.0-dev.32.16, GitHub issue 163). A map marker whose icon is a custom-pin type offers the
 * game's Remove in the map's context menu. With markers.map_delete on, Remove on a Kiln marker removes that marker and
 * nothing else (the game's own pin removal is not run): a local record goes from the local store (one REMOVED, audience
 * LOCAL, cause PLAYER_DELETED, recipient the local player); a received one goes from that client (REMOVED, RECEIVED,
 * PLAYER_DELETED) and the server is told over the marker link, which suppresses it for that player alone, as
 * suppress_sent does, and notes REMOVED, SERVER_TARGET, recipient the player, cause PLAYER_DELETED, for the publisher.
 * Nothing re-adds it: set_local again adds the local record again; send to that player (or unsend / clear_sent of that
 * player's layer) shows a sent one again; a broadcast send alone does not. With the row off nothing is seen, and the
 * game's Remove runs as before.
 */
#ifndef KILN_MARKERS_H
#define KILN_MARKERS_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_MARKERS_VERSION 1u
#define KILN_MARKERS_BRIDGE_VERSION 1u
#define KILN_MARKERS_SERVICE "kiln.markers"
#define KILN_MARKERS_BRIDGE_SERVICE "kiln.markers.bridge"

/* KilnMarkerSpec.surfaces and the masks of KilnMarkerVisibility (a nonzero mask of these bits only) */
enum { KILN_MARKER_MAP = 1, KILN_MARKER_COMPASS = 2, KILN_MARKER_WORLD = 4 };

/* KilnMarkerResult.status, KilnMarkerAnchorResult.status */
enum {
    KILN_MARKER_ACCEPTED = 0,          /* stored (also when identical: affected 0) */
    KILN_MARKER_NOT_FOUND = 1,         /* no record of that key, no such entity, no such icon */
    KILN_MARKER_FULL = 2,              /* a count, queue or text limit (header comment) would be exceeded */
    KILN_MARKER_REQUIRES_CLIENT = 3,   /* a recipient runs no Kiln (vanilla), has no marker channel, or cannot show what
                                          the spec asks for (the map, NATIVE_TOOLTIP) */
    KILN_MARKER_NOT_READY = 4,         /* no world of the needed kind, owner not ready, a peer's handshake pending */
    KILN_MARKER_PARTIAL = 5,           /* a server store committed; some recipients queued, some refused */
    KILN_MARKER_INVALID_ANCHOR = 6,    /* the follow handle is not a live lease of this owner and world */
    KILN_MARKER_CATALOG_NOT_READY = 7, /* the icon catalog is still warming up */
    KILN_MARKER_AMBIGUOUS = 8,         /* catalog_resolve: the alias names several icons; use the canonical key */
};

/* KilnMarkerChange.kind */
enum { KILN_MARKER_ADDED = 0, KILN_MARKER_UPDATED = 1, KILN_MARKER_REMOVED = 2, KILN_MARKER_CLEARED = 3 };

/* KilnMarkerChange.audience, KilnMarkerVisibility.audience: the record's source */
enum { KILN_MARKER_LOCAL = 0, KILN_MARKER_SERVER_BROADCAST = 1, KILN_MARKER_SERVER_TARGET = 2, KILN_MARKER_RECEIVED = 3 };

/* KilnMarkerChange.cause */
enum {
    KILN_MARKER_API = 0,           /* a call of this table */
    KILN_MARKER_OWNER_RETIRED = 1, /* release_owner */
    KILN_MARKER_WORLD_STOPPED = 2, /* the world of the records stopped */
    KILN_MARKER_PEER_LEFT = 3,     /* a recipient or the server link went */
    KILN_MARKER_SNAPSHOT = 4,      /* a received snapshot replaced the view */
    KILN_MARKER_LINK_STALE = 5,    /* the link's lease ran out */
    KILN_MARKER_PLAYER_DELETED = 6, /* the player removed it with the game's own map Remove (since 0.2.0-dev.32.16) */
};

/* KilnMarkerVisibility.reason[] per surface (MAP, COMPASS, WORLD) */
enum {
    KILN_MARKER_READY = 0,
    KILN_MARKER_MAP_CAPACITY = 1,
    KILN_MARKER_SURFACE_BUDGET = 2,
    KILN_MARKER_NO_CAMERA = 3,
    KILN_MARKER_BEHIND = 4,
    KILN_MARKER_OUT_OF_RANGE = 5,
    KILN_MARKER_FOLLOW_MISSING = 6,
    KILN_MARKER_ANCHOR_ENDED = 7,
    KILN_MARKER_NO_WORLD = 8,
    KILN_MARKER_CAPABILITY_OFF = 9,
    KILN_MARKER_SOURCE_STALE = 10,
    KILN_MARKER_BAD_POSITION = 11,
    KILN_MARKER_VIS_REMOVED = 12,
    KILN_MARKER_NOT_REQUESTED = 13,
};

/* KilnMarkerSpec.map_label_mode. NATIVE_TOOLTIP: the text is also the title of the game's map tooltip; it needs the MAP
 * surface and, for set_local, the markers.map_text row. */
enum { KILN_MARKER_LABEL_NONE = 0, KILN_MARKER_LABEL_NATIVE_TOOLTIP = 1 };

/* KilnMarkerIcon.flags (catalog metadata) */
enum {
    KILN_MARKER_ICON_IMAGE = 1,       /* the type has an icon image (every catalog row) */
    KILN_MARKER_ICON_SHOW_LABEL = 2,
    KILN_MARKER_ICON_SHOW_RANGE = 4,
    KILN_MARKER_ICON_ABOVE_FOG = 8,
    KILN_MARKER_ICON_CUSTOM = 16,     /* the game's custom-pin types */
    KILN_MARKER_ICON_FAST_TRAVEL = 32, /* listed with surfaces 0: refused on the map until its interaction is checked */
};

/* Opaque, owner-bound lease from capture_anchor, valid for the process and that world; 0 = a fixed position. Never
 * an entity id, never persisted or sent. */
typedef uint64_t KilnMarkerAnchor;

typedef struct KilnMarkerSpec {
    uint32_t size;           /* sizeof(KilnMarkerSpec) */
    uint32_t surfaces;       /* KILN_MARKER_MAP | _COMPASS | _WORLD, nonzero */
    KilnStr key;             /* 1 to 64 bytes of [A-Za-z0-9_.:-] */
    KilnVec3 position;       /* metres, x and z in [-1000, 12000], y in [-1000, 5000]; finite but ignored with follow */
    KilnMarkerAnchor follow; /* 0: fixed at position */
    float height;            /* metres above the point for world labels, finite, [-128, 128] (default 0) */
    float max_distance;      /* metres, finite, [0, 100000]; 0 = unlimited (default) */
    uint32_t icon_type;      /* a catalog id whose surfaces include MAP when MAP is asked for; else 0 */
    uint32_t rgba;           /* colour of drawn glyphs and text (compass, world), 0xRRGGBBAA; default 0xffffffff; on the
                              * map the nearest of the game's 8 pin colours for a custom-pin icon type (markers.map_color) */
    int32_t priority;        /* [-32768, 32767], higher first when a surface has no room (default 0) */
    uint32_t map_label_mode; /* KILN_MARKER_LABEL_*, default NONE */
    KilnStr text;            /* strict UTF-8, at most 128 bytes, one line, no U+0000-001F or U+007F-009F; may be empty */
    /* Since 0.2.0-dev.32.2: optional, independently size-checked tail. Older producers default to 0 / 1.
     * World surface only; compass and map unchanged. Styles match KILN_TEXT_STYLE_* (0..8). */
    uint32_t text_style;     /* 0: existing look; 1..8: game's named text style, default size */
    uint8_t show_icon;       /* 0: hide the world diamond; 1: show it (default) */
} KilnMarkerSpec;

/* Optional appearance API (0.2.0-dev.32.23). Existing specs and slots keep their layout.
 * Images are borrowed kiln.ui image_load handles: keep them alive while a local marker uses them. A process-local
 * image is never put on the wire. DISTANCE and BAR draw below the world label; SHAPE selects the glyph instead of
 * the legacy diamond (0 diamond, 1 circle, 2 square, 3 none). MINIMAP is retained for canvas renderers; no built-in
 * minimap is supplied by this service. Other surfaces retain their existing presentation. */
enum { KILN_MARKER_APPEAR_DISTANCE = 1, KILN_MARKER_APPEAR_BAR = 2, KILN_MARKER_APPEAR_SHAPE = 4,
       KILN_MARKER_APPEAR_MINIMAP = 8 };
typedef struct KilnMarkerSpecEx {
    KilnMarkerSpec base; /* base.size = sizeof(KilnMarkerSpecEx) */
    uint32_t appearance;
    float bar;          /* finite [0,1] when BAR is set */
    KilnHandle image;    /* world glyph: 0 = shape; local only (send_ex requires 0) */
    uint32_t shape;
    uint32_t reserved;   /* 0 */
} KilnMarkerSpecEx;


typedef struct KilnMarkerResult {
    uint32_t size;      /* set by the caller: sizeof(KilnMarkerResult) */
    uint32_t status;    /* KILN_MARKER_ACCEPTED, ... */
    uint32_t committed; /* 1: the store holds the request (also when identical) */
    uint32_t queued;    /* server sends: recipients whose update is admitted to their link */
    uint32_t refused;   /* server sends: connected recipients that cannot take it */
    uint32_t affected;  /* records changed (0 for an identical value or an empty clear) */
    char reason[256];   /* NUL-terminated words; empty when accepted. See the header comment for errors */
} KilnMarkerResult;

typedef struct KilnMarkerAnchorResult {
    uint32_t size;          /* set by the caller */
    uint32_t status;        /* ACCEPTED, NOT_FOUND (no such entity or transform: no lease), NOT_READY (epoch mismatch) */
    KilnMarkerAnchor anchor; /* the caller's lease (release it with release_anchor); 0 unless accepted */
    uint64_t world_epoch, incarnation; /* diagnostic; since 1.0 also KilnMarkerRecord.follow of a record set with it */
    uint32_t world_kind;    /* KILN_WORLD_SERVER or KILN_WORLD_CLIENT */
    uint32_t entity;        /* diagnostic: the entity of that world */
    KilnVec3 position;      /* where it was at capture */
    char reason[256];
} KilnMarkerAnchorResult;

typedef struct KilnMarkerIcon {
    uint32_t size;             /* set by the caller */
    uint32_t id;               /* the game's marker type id */
    uint32_t flags;            /* KILN_MARKER_ICON_* */
    uint32_t surfaces;         /* KILN_MARKER_MAP, or 0 (listed, not usable on the map) */
    uint8_t texture_guid[16];  /* the icon image, game byte order (.NET Guid.ToByteArray()) */
    char key[14];              /* canonical "type:" + eight lower-case hex digits, NUL-terminated */
    char alias[129];           /* the texture name without a leading "mapmarker_", ASCII lower-cased */
    char texture_name[129];    /* the texture's debug name, UTF-8 */
} KilnMarkerIcon;

typedef struct KilnMarkerChange {
    uint32_t size;      /* sizeof(KilnMarkerChange) of the service */
    uint32_t kind;      /* KILN_MARKER_ADDED, ... */
    uint32_t audience;  /* KILN_MARKER_LOCAL, ... */
    uint32_t recipient; /* the player a target-layer change is for (PLAYER_DELETED: the player who removed it, also
                           on a client: the local player); 0 otherwise */
    uint64_t world_epoch, peer_generation, publisher_generation, sequence;
    uint32_t affected;  /* records: 1, or the count a CLEARED summary stands for */
    uint32_t cause;     /* KILN_MARKER_API, ... */
    char owner[65];     /* the publisher's namespace */
    char key[65];       /* empty for CLEARED */
} KilnMarkerChange;

typedef struct KilnMarkerVisibility {
    uint32_t size, audience, recipient, initial;
    uint64_t world_epoch, peer_generation, publisher_generation, sequence;
    uint32_t requested, before, after;
    uint32_t reason[3]; /* MAP, COMPASS, WORLD; READY exactly when that bit of `after` is set */
    char owner[65], key[65];
} KilnMarkerVisibility;

typedef struct KilnMarkerCatalogChange {
    uint32_t size;
    uint32_t role;       /* 0 server, 1 client */
    uint32_t ready;
    uint32_t count;
    uint64_t generation;
    char reason[256];    /* empty, or why native map icons stay off with a ready catalog */
} KilnMarkerCatalogChange;

/* KilnMarkerRecord.flags (since 1.0) */
enum {
    KILN_MARKER_RECORD_FOLLOWS = 1,    /* the record follows an entity (set or sent with a follow lease): position is not
                                          its place (see position) */
    KILN_MARKER_RECORD_SUPPRESSED = 2, /* list_sent: a suppression in a player's layer (suppress_sent, or that player's own
                                          map Remove): it hides the key from that player and has no value (every value
                                          field 0, text empty) */
};

/* One marker record read back (since 1.0; get_local, list_client, list_sent): whose it is and its value as the store
 * keeps it (validated and normalized: -0 as +0, a followed record's position as below). Strings are NUL-terminated
 * UTF-8 and never cut (the store keeps at most 64 bytes of a namespace or key and 128 of text). The values are those of
 * KilnMarkerSpec / KilnMarkerSpecEx with the same names and units. Growth: the 1.0 record is 392 bytes and a later
 * field goes after pad, at 392 or above; the service writes only the caller's size of it and takes any size >= 392. */
typedef struct KilnMarkerRecord {
    uint32_t size;                 /*   0  set by the caller: sizeof(KilnMarkerRecord) (>= 392); a list's out[0].size is its
                                    *      stride, and each written record keeps it */
    uint32_t source;               /*   4  KILN_MARKER_LOCAL, _SERVER_BROADCAST, _SERVER_TARGET or _RECEIVED */
    uint32_t recipient;            /*   8  SERVER_TARGET: the player whose layer holds it; 0 otherwise */
    uint32_t flags;                /*  12  KILN_MARKER_RECORD_* */
    KilnOwner owner;               /*  16  the publisher's owner; 0 for a RECEIVED record (the server's) */
    uint64_t publisher_generation; /*  24  as KilnMarkerChange.publisher_generation (RECEIVED: the receiver's virtual one) */
    uint64_t follow;               /*  32  FOLLOWS on this process's side: the followed incarnation, as the
                                    *      KilnMarkerAnchorResult.incarnation of the lease it was set or sent with; else 0 */
    uint32_t follow_entity;        /*  40  that incarnation's entity in its world (KilnMarkerAnchorResult.entity); 0 when
                                    *      fixed, RECEIVED, or the incarnation is no longer watched */
    uint32_t surfaces;             /*  44  KILN_MARKER_MAP | _COMPASS | _WORLD; 0 for a suppression */
    KilnVec3 position;             /*  48  fixed: where it was set; FOLLOWS: 0 for a local or sent record (it follows its
                                    *      entity), the last position the server sent for a RECEIVED one */
    float height, max_distance;    /*  72 */
    uint32_t icon_type, rgba;      /*  80 */
    int32_t priority;              /*  88 */
    uint32_t map_label_mode;       /*  92  KILN_MARKER_LABEL_* */
    uint32_t text_style;           /*  96 */
    uint32_t show_icon;            /* 100  0 or 1 */
    uint32_t appearance;           /* 104  KILN_MARKER_APPEAR_* (0 when set without the appearance tail) */
    float bar;                     /* 108  with APPEAR_BAR; else 0 */
    KilnHandle image;              /* 112  set_local_ex's image; else 0 */
    uint32_t shape;                /* 120  with APPEAR_SHAPE; else 0 */
    uint32_t reserved;             /* 124  0 */
    char ns[65];                   /* 128  the publisher's namespace (a mod's id) */
    char key[65];                  /* 193  the key */
    char text[129];                /* 258  the text, at most 128 bytes */
    uint8_t pad[5];                /* 387  0 */
} KilnMarkerRecord;                /* 392 bytes */

typedef void(KILN_CALL* KilnMarkerChangedFn)(const KilnMarkerChange* change, void* user);
typedef void(KILN_CALL* KilnMarkerVisibilityFn)(const KilnMarkerVisibility* visibility, void* user);
typedef void(KILN_CALL* KilnMarkerCatalogFn)(const KilnMarkerCatalogChange* catalog, void* user);

typedef struct KilnMarkersApi {
    KilnServiceHeader header; /* { sizeof(KilnMarkersApi), KILN_MARKERS_VERSION } */

    /* bind_owner: KILN_OK (also again with the same namespace); KILN_ERR_INVALID_ARGUMENT: owner 0, a namespace
     *   outside the grammar, this owner bound to another namespace, or the namespace bound to another live owner;
     *   KILN_ERR_BUFFER_TOO_SMALL: 64 distinct namespaces were bound in this process and this one is new;
     *   KILN_ERR_REVOKED (since 0.2.0-dev.32.24, bugs-1206): the core revoked the owner (see Publishers above).
     * release_owner: clears the owner's local and sent records (one CLEARED per nonempty scope, cause OWNER_RETIRED,
     *   dispatched at the next step), releases its anchor references, removes its subscriptions (waits for one of
     *   their callbacks running on another thread) and frees the namespace. KILN_OK also when nothing was bound. */
    KilnResult(KILN_CALL* bind_owner)(KilnOwner owner, KilnStr stable_namespace);
    KilnResult(KILN_CALL* release_owner)(KilnOwner owner);

    /* The icon catalog: 0 and 0 while it warms up. catalog_at: KILN_ERR_NOT_FOUND past the end. catalog_resolve:
     * 1 to 128 printable ASCII bytes without surrounding spaces, ASCII lower-cased, then exactly "type:" and eight hex
     * digits, or an exact alias (no prefix stripping, no fuzzy match); anything else is KILN_ERR_INVALID_ARGUMENT.
     * Status ACCEPTED (icon filled), NOT_FOUND, AMBIGUOUS (an alias of several types) or CATALOG_NOT_READY. */
    KilnResult(KILN_CALL* catalog_count)(uint32_t* count, uint64_t* generation);
    KilnResult(KILN_CALL* catalog_at)(uint32_t index, KilnMarkerIcon* out);
    KilnResult(KILN_CALL* catalog_resolve)(KilnStr name, KilnMarkerIcon* out, KilnMarkerResult* result);

    /* world_epoch: the service's epoch of that world kind's current world, 0 when there is none. A new world of any
     *   kind takes the next number; it is never reused. Any thread. */
    KilnResult(KILN_CALL* world_epoch)(uint32_t world_kind, uint64_t* epoch);
    KilnResult(KILN_CALL* capture_anchor)(KilnOwner owner, uint32_t world_kind, uint64_t expected_epoch, KilnEntity entity,
                                          KilnMarkerAnchorResult* out);
    KilnResult(KILN_CALL* release_anchor)(KilnOwner owner, KilnMarkerAnchor anchor);

    /* The local store (client): validate, reserve, intern and commit under a short lock; no game call, no callback.
     * NOT_READY without a client world. remove_local of an absent key: NOT_FOUND. clear_local: one CLEARED for a
     * nonempty scope. The owner must be bound (else KILN_ERR_INVALID_ARGUMENT). */
    KilnResult(KILN_CALL* set_local)(KilnOwner owner, const KilnMarkerSpec* spec, KilnMarkerResult* result);
    KilnResult(KILN_CALL* remove_local)(KilnOwner owner, KilnStr key, KilnMarkerResult* result);
    KilnResult(KILN_CALL* clear_local)(KilnOwner owner, KilnMarkerResult* result);

    /* Server layers (recipient 0 = the broadcast layer). */
    KilnResult(KILN_CALL* send)(KilnOwner owner, KilnEntity recipient, const KilnMarkerSpec* spec, KilnMarkerResult* result);
    KilnResult(KILN_CALL* unsend)(KilnOwner owner, KilnEntity recipient, KilnStr key, KilnMarkerResult* result);
    KilnResult(KILN_CALL* clear_sent)(KilnOwner owner, KilnEntity recipient, KilnMarkerResult* result);
    KilnResult(KILN_CALL* suppress_sent)(KilnOwner owner, KilnEntity recipient, KilnStr key, KilnMarkerResult* result);

    /* subscribe: every change of every publisher, as immutable copies valid for the call. Any callback may be NULL.
     * Logical changes arrive in accepted order at the next step of their world (client changes: the client world's
     * Post); a change a callback makes arrives in the next dispatch. When a world stops, its final notifications are
     * delivered before the stop returns, on the stopping thread: do not call game code then. No callback runs under a
     * lock of the service. A callback that faults is unsubscribed. Catalog changes: once when it becomes ready; not
     * replayed for a later subscriber (read catalog_count first).
     * A callback must return: while one hangs, the other world's changes wait too (a stopping world waits 2 s) and
     * arrive later, in order, at a step of their world or of the next one (since 1.0; before, its thread waited).
     * unsubscribe, release_owner: from outside the callback they wait for a running one (from inside they return at
     *   once), so do not call them while you hold a lock the callback takes.
     * subscribe answers KILN_ERR_REVOKED (since 0.2.0-dev.32.24, bugs-1206) once the core revoked `owner`. */
    KilnResult(KILN_CALL* subscribe)(KilnOwner owner, KilnMarkerChangedFn changed, KilnMarkerVisibilityFn visibility,
                                     KilnMarkerCatalogFn catalog, void* user, KilnHandle* out);
    KilnResult(KILN_CALL* unsubscribe)(KilnHandle handle);
    /* Optional tail: atomic appearance-bearing counterparts. Same owners, thread rules, results and capabilities as
     * set_local/send; no additional registration/count limits. Short specs/unknown flags/non-finite bar/shape > 3:
     * INVALID_ARGUMENT, no change. Image is local-only: send_ex rejects nonzero image (handles are not portable).
     * Network schema 3 carries appearance/bar/shape; older peers retain their legacy presentation. */
    KilnResult(KILN_CALL* set_local_ex)(KilnOwner owner, const KilnMarkerSpecEx* spec, KilnMarkerResult* result);
    KilnResult(KILN_CALL* send_ex)(KilnOwner owner, KilnEntity recipient, const KilnMarkerSpecEx* spec, KilnMarkerResult* result);

    /* ---- since 1.0: the records read back (appended; a reader checks header.size >= 184, offsetof(KilnMarkersApi,
     * list_sent) + sizeof(void*), and uses none of these with a smaller table: an older kiln.markers has no read) ----
     * Any thread: each takes the store's or the link's lock only, never calls a game function or a callback, and copies
     * what it answers. An owner the core revoked reads as having nothing from the moment the revoke began (also before
     * the release it starts has finished). A list answers KILN_OK with *count the records there are and min(capacity,
     * *count) of them written at stride out[0].size (the caller's tail of each stays); a smaller capacity is no error.
     * Each answer is one snapshot (one hold of the lock), so the records written are all of one moment; the list can grow
     * or shrink before the next call: call again with a capacity of at least the *count answered (a reader that wants
     * the whole list loops while *count > capacity). KILN_ERR_INVALID_ARGUMENT: count NULL, or capacity > 0 with out
     * NULL or out[0].size smaller than 392 (the 1.0 KilnMarkerRecord).
     * get_local: the owner's local record of key (set_local, set_local_ex). KILN_OK with *out filled (out->size kept);
     *   KILN_ERR_NOT_FOUND: there is none (never set, removed, cleared, the player removed it with the map's Remove, the
     *   client world stopped, the owner was released, revoked or never bound, or no local store here: a dedicated
     *   server); KILN_ERR_INVALID_ARGUMENT: owner 0, a key outside the grammar, out NULL or out->size too small.
     * list_client: every record of this client's store: the local ones of every publisher (by namespace, then key), then
     *   the received ones (by namespace, then key; owner 0, source RECEIVED). Count 0 without a client world.
     * list_sent: one of the owner's sent layers (send, send_ex, unsend, clear_sent, suppress_sent), by key: recipient 0
     *   the broadcast layer (source SERVER_BROADCAST); a player, that player's own layer on their current connection
     *   (source SERVER_TARGET, recipient the player): the values sent to them alone and, flagged SUPPRESSED, the keys
     *   hidden from them. Count 0 when nothing is stored there: no server world, the player is not connected (a layer
     *   ends with its connection), the owner is not bound. KILN_ERR_INVALID_ARGUMENT also for owner 0. */
    KilnResult(KILN_CALL* get_local)(KilnOwner owner, KilnStr key, KilnMarkerRecord* out);
    KilnResult(KILN_CALL* list_client)(KilnMarkerRecord* out, uint32_t capacity, uint32_t* count);
    KilnResult(KILN_CALL* list_sent)(KilnOwner owner, KilnEntity recipient, KilnMarkerRecord* out, uint32_t capacity, uint32_t* count);
} KilnMarkersApi;

/* Internal bridge of the built-in receiver (Kiln.Markers). No public managed member exposes this table. All bytes are
 * copied. role 0 = server, 1 = client; route 1 = Network, 2 = hosted loopback. peer_up, peer_down and pump run on that
 * role's thread; receive is any thread and only enqueues (applied at the role's next step); attach is startup only.
 * pump calls its send callback outside locks and never re-enters author code. */
typedef struct KilnMarkerPeer {
    uint32_t size, role, peer, route, entity, max_message_bytes, flags, reserved;
    uint64_t generation;
    /* Since 0.2.0-dev.32.2: peer's markersSchema handshake property (clamped to 1..3). New receivers advertise 3.
     * Size below this field defaults to 1. Hosted loopback uses 3. Older consumers ignore this tail. */
    uint32_t record_schema;
} KilnMarkerPeer;

typedef struct KilnMarkerEnvelope {
    uint32_t size, role, peer, message;
    uint64_t peer_generation;
    const uint8_t* bytes;
    uint32_t length, reserved;
} KilnMarkerEnvelope;

typedef uint8_t(KILN_CALL* KilnMarkerSendFn)(const KilnMarkerEnvelope* envelope, void* user);

typedef struct KilnMarkersBridgeApi {
    KilnServiceHeader header; /* { sizeof(KilnMarkersBridgeApi), KILN_MARKERS_BRIDGE_VERSION } */
    KilnResult(KILN_CALL* attach)(KilnOwner owner);
    KilnResult(KILN_CALL* peer_up)(const KilnMarkerPeer* peer);
    KilnResult(KILN_CALL* peer_down)(uint32_t role, uint32_t peer, uint64_t generation);
    KilnResult(KILN_CALL* receive)(const KilnMarkerEnvelope* envelope);
    KilnResult(KILN_CALL* pump)(uint32_t role, uint32_t max_packets, KilnMarkerSendFn send, void* user, uint32_t* processed);
} KilnMarkersBridgeApi;

/* v1 layouts (64-bit): a reader of a table checks header.size, a writer of a struct checks size. */
#if defined(__cplusplus)
#define KILN_MARKERS_SIZE(type, bytes) static_assert(sizeof(type) == (bytes), #type " is " #bytes " bytes in v1")
#elif defined(__STDC_VERSION__) && __STDC_VERSION__ >= 201112L
#define KILN_MARKERS_SIZE(type, bytes) _Static_assert(sizeof(type) == (bytes), #type " is " #bytes " bytes in v1")
#else
#define KILN_MARKERS_SIZE(type, bytes)
#endif
#if UINTPTR_MAX == 0xffffffffffffffffu
KILN_MARKERS_SIZE(KilnMarkerSpec, 104);
KILN_MARKERS_SIZE(KilnMarkerResult, 280);
KILN_MARKERS_SIZE(KilnMarkerAnchorResult, 320);
KILN_MARKERS_SIZE(KilnMarkerIcon, 304);
KILN_MARKERS_SIZE(KilnMarkerChange, 192);
KILN_MARKERS_SIZE(KilnMarkerVisibility, 208);
KILN_MARKERS_SIZE(KilnMarkerCatalogChange, 280);
KILN_MARKERS_SIZE(KilnMarkersApi, 184);  /* 160 before 1.0 (to send_ex); 1.0 appends get_local, list_client, list_sent */
KILN_MARKERS_SIZE(KilnMarkerSpecEx, 128);
KILN_MARKERS_SIZE(KilnMarkerRecord, 392);
KILN_MARKERS_SIZE(KilnMarkerPeer, 48);
KILN_MARKERS_SIZE(KilnMarkerEnvelope, 40);
KILN_MARKERS_SIZE(KilnMarkersBridgeApi, 48);
#endif
#undef KILN_MARKERS_SIZE

#ifdef __cplusplus
}
#endif
#endif /* KILN_MARKERS_H */
