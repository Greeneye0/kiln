/* SPDX-License-Identifier: MIT
 * kiln.content v2: the game's content registries (Forge's registries + data packs) on the server: read and change
 * items, recipes, random-loot items and default-inventory drop tables at run time, reversibly.
 *
 * Registries (KILN_CONTENT_*):
 *  - ITEMS:   every ItemInfo of the server's item registry (g38_items::ItemRegistry), id = ItemId (FNV-1a-32 of the
 *             item GUID), name = the game's debug name ("Material_T1_Wood_Logs").
 *  - RECIPES: every RecipeInfo of g38_items::RecipeRegistry, id = RecipeId, name = the recipe's debug name.
 *  - LOOT:    every LootableItemInfo of the random-loot registry (containers, world pickups), id = the item's ItemId,
 *             name = the item's debug name.
 *  - DROPS:   default-inventory tables (enemy drops, fixed chests: keen::ecs::DefaultInventoryResource). The game
 *             loads them on demand, so this registry fills as the game uses them; id = FNV-1a-32 of the table GUID,
 *             name = the GUID ("xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx"). Data-pack rules for drop tables apply the
 *             moment the game first uses a table (before that roll).
 *  - LOOT_RULES (0.2.0-dev.32): the one keen::LootableItemsResource's head (the five world-wide rarity weights,
 *             globalRarityDropRates[0..4]), id = FNV-1a-32 of the resource GUID, name = the GUID. The registries'
 *             lootRules entry game:loot; data packs have no section of their own for it.
 *  - RANDOM_LOOT (0.2.0-dev.32): every random loot table (keen::LootSettingsResource fields, "modifier.level.mode",
 *             "modifier.rarities[2].value"): the label collection's tables (id = the table's own 32-bit id, name
 *             "labels_<id as 8 hex digits>"), then each keen::SceneRandomLootResource's, named after the smallest node
 *             id of the chests (lootContainer) that use the table (id = FNV-1a-32 of the resource GUID mixed with that
 *             node id, registry/element_num.h; name "world_<GUID's first 8 hex digits>_<node id as 8 hex digits>"). The
 *             registries' randomLoot entries game:labels_* / game:world_*. Server world only (rolled there).
 *
 * Fields: the layout of each registry's struct comes from the game's own reflection (keen::ItemInfo, keen::RecipeInfo,
 * keen::LootableItemInfo, keen::ecs::ItemStackInfoResource), flattened into dotted paths: "maxStackSize",
 * "damageSetup.dmgMod", "fuelSetup.burnTime", "perkIds[2]". Every scalar field (bool, integers, floats, enums, flag
 * sets, keen::Time) can be read; writable fields can be changed. Identity fields (ids, GUIDs) are read-only;
 * references (KILN_CONTENT_FIELD_REF, v4) are not values but can be pointed at other loaded resources with set_ref()
 * (new items freely, game items with KILN_CONTENT_REF_ALLOW_GAME). keen::Time values are seconds. Recipe
 * inputs/outputs and drop-table stacks go through stacks()/set_stacks().
 *
 * Changes are layered per owner: the game's original value is kept; each owner's change is a layer; the newest layer
 * wins (data packs in mod load order, then changes made by code in call order); revert_owner() removes an owner's
 * layers and puts back whatever is left (another owner's value or the original). Nothing is saved: the game data is
 * rebuilt from its files on every start, and kiln.content re-applies data packs at world load (mods re-apply their
 * code changes in the ready callback). See docs/kiln/services/content.md.
 *
 * Data packs: <game>/kiln/mods/<mod>/content/<file>.json, applied in mod load order (pack_mods; without it folder
 * order, skipping folders with a .disabled file) when the registries have loaded, re-applied when a file changes
 * (checked every ~2 s; a file of content/ or the mod's kiln.mod.json), the set of loaded mods changes, or a loaded mod is
 * loaded again (pack_mod_reloaded). A mod's packs apply whole from one version: when a file of a mod cannot be read or is
 * no pack, the mod keeps the packs it had (if this world applied them). Format: docs/kiln/services/content.md.
 *
 * Which world: the table works on the registries of the **server world** (a dedicated server, or a client while it
 * hosts), else, in a client joined to another machine's game, on the **client world**'s own registries
 * (g38_items::ItemRegistry / RecipeRegistry of the client world; random loot and drop tables are server-only, so they
 * stay unavailable there). When that world stops (KILN_WORLD_STOPPING), every layer is taken off while the world is
 * still intact and the service waits for the next world (ready subscribers run again at its load).
 *
 * Threads: every function except status() runs on the thread of that world only (KILN_ERR_WRONG_THREAD): the tick
 * thread for the server world, the game's main thread for the client world. Ready callbacks run there (Pre). Fail
 * soft: missing symbols or an unexpected layout make a registry (or the service) unavailable; nothing is written.
 *
 * Versions: v1 = up to pack_mods; v2 appends export_changes; v3 appends define /
 * definitions (new items and recipes); v4 appends set_ref / undefine_owner / info (kitbash references,
 * per-language texts, loot / drops / knowledge of new items, missing-content placeholders) and the field flag in
 * KilnContentField.reserved[0]; icon_alias, txn_begin / txn_end (0.2.0-dev.28) and text / text_info (0.2.0-dev.29.18:
 * the game's own texts on a client) and pack_mod_reloaded (0.2.0-dev.31.13) are appended to v4 (check header.size), and
 * since 0.2.0-dev.32.17 text_language / item_name (the language the game's texts really come in, an item's name from any
 * thread). Check header.version (or header.size) before calling an appended function. */
#ifndef KILN_CONTENT_H
#define KILN_CONTENT_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_CONTENT_SERVICE "kiln.content"
#define KILN_CONTENT_VERSION 4u

enum {
    KILN_CONTENT_ITEMS = 1,
    KILN_CONTENT_RECIPES = 2,
    KILN_CONTENT_LOOT = 3,
    KILN_CONTENT_DROPS = 4,
    KILN_CONTENT_LOOT_RULES = 5,   /* 0.2.0-dev.32: check status().registries for KILN_CONTENT_HAS_LOOT_RULES */
    KILN_CONTENT_RANDOM_LOOT = 6,  /* 0.2.0-dev.32: KILN_CONTENT_HAS_RANDOM_LOOT */
};

/* KilnContentValue.type / KilnContentField.value_type */
enum {
    KILN_CV_NONE = 0,
    KILN_CV_BOOL = 1,
    KILN_CV_INT = 2,    /* integers, enums, flag sets: `i` (u64 fields: the bit pattern) */
    KILN_CV_FLOAT = 3,  /* f32 / f64: `f` */
    KILN_CV_TIME = 4,   /* keen::Time: `f` in seconds (`i` = nanoseconds) */
    KILN_CV_GUID = 5,   /* read-only: `guid` */
};

typedef struct KilnContentValue {
    uint32_t type;      /* KILN_CV_* */
    uint32_t reserved;
    int64_t i;          /* BOOL (0/1), INT, TIME (ns) */
    double f;           /* FLOAT, TIME (s); INT and BOOL also as a double */
    uint8_t guid[16];   /* GUID */
} KilnContentValue;

/* KilnContentField.enum_kind */
enum { KILN_CONTENT_PLAIN = 0, KILN_CONTENT_ENUM = 1, KILN_CONTENT_FLAGS = 2 };

typedef struct KilnContentField {
    uint32_t size;        /* in: sizeof(KilnContentField) */
    uint32_t index;
    KilnStr path;         /* "damageSetup.dmgMod"; Kiln's copy, valid for the life of the process */
    KilnStr type_name;    /* the game's type, e.g. "keen::float32", "keen::ItemRarity" */
    uint32_t offset;      /* from the start of the struct */
    uint8_t bytes;        /* 1, 2, 4, 8 or 16 */
    uint8_t value_type;   /* KILN_CV_* */
    uint8_t is_signed;
    uint8_t writable;
    uint8_t enum_kind;    /* KILN_CONTENT_PLAIN / ENUM / FLAGS (names: enum_name) */
    uint8_t reserved[3];  /* v4: reserved[0] = KILN_CONTENT_FIELD_* flags */
    uint32_t enum_count;
} KilnContentField;

/* KilnContentField.reserved[0] (v4) */
enum { KILN_CONTENT_FIELD_REF = 0x1u /* a reference (16-byte GUID, value_type GUID): settable through set_ref */ };

/* set_ref() flags (v4) */
enum { KILN_CONTENT_REF_ALLOW_GAME = 0x1u /* allow changing a reference of a game item (opt-in; new items need none) */ };

/* KilnContentEntry.flags */
enum { KILN_CONTENT_MODIFIED = 0x1u /* at least one field differs from the game's original */ };

typedef struct KilnContentEntry {
    uint32_t size;        /* in: sizeof(KilnContentEntry) */
    uint32_t kind;
    uint32_t id;
    uint32_t flags;
    KilnStr name;         /* Kiln's copy, valid for the life of the process */
    uint64_t address;     /* the struct in game memory (diagnostics only) */
    uint8_t guid[16];     /* items: the item GUID; recipes: the recipe GUID; drops: the table GUID; loot: the item GUID */
} KilnContentEntry;

/* export_changes() kinds (v4): also the gamedata sections (templates, arsenals, sequences, buffs, perks, skills) and
 * item config paths, when the build has them (kiln.gamedata) */
#define KILN_CONTENT_EXPORT_GAMEDATA (1u << 16)

/* stacks(): which list */
enum {
    KILN_CONTENT_INPUTS = 0,   /* recipes: ingredients */
    KILN_CONTENT_OUTPUTS = 1,  /* recipes: results */
    KILN_CONTENT_DROP_STACKS = 2, /* drops: every stack of the table's group tree, depth first */
};

typedef struct KilnContentStack {
    uint32_t item;        /* ItemId (0 for a category input) */
    uint32_t category;    /* recipe inputs: RecipeInputCategoryId when the input is "any item of a category" */
    uint32_t count;       /* recipes: amount; drops: countMin */
    uint32_t count_max;   /* drops: countMax (recipes: = count) */
    float chance;         /* drops: spawnProbability (recipes: 1) */
    float weight;         /* drops: weight in a selector group (recipes: 0) */
    uint32_t group;       /* drops: index of the group in the tree, depth first (read-only); recipes: 0 */
    uint32_t reserved;
} KilnContentStack;

/* KilnContentStatus.registries bits: which registries work on this build */
enum { KILN_CONTENT_HAS_ITEMS = 1, KILN_CONTENT_HAS_RECIPES = 2, KILN_CONTENT_HAS_LOOT = 4, KILN_CONTENT_HAS_DROPS = 8,
       KILN_CONTENT_HAS_LOOT_RULES = 16, KILN_CONTENT_HAS_RANDOM_LOOT = 32 };

typedef struct KilnContentStatus {
    uint32_t size;          /* in: sizeof(KilnContentStatus) */
    uint8_t ready;          /* registries loaded and data packs applied */
    uint8_t registries;     /* KILN_CONTENT_HAS_* */
    uint8_t stack_guard;    /* 1: stacks above an item's max are kept (not cut down by the game) */
    uint8_t reload_pending; /* 1: a data-pack re-application is queued for the next Pre (pack_mods changed, pack_mod_reloaded) */
    uint32_t items, recipes, loot, drops;
    uint32_t packs;         /* data-pack files applied */
    uint32_t pack_errors;   /* problems in the last application (see report()) */
    uint32_t conflicts;     /* fields set by more than one owner to different values */
    uint32_t changed;       /* fields currently differing from the game's original */
    uint64_t generation;    /* +1 per application (world load, pack reload) */
    char detail[160];
} KilnContentStatus;

/* reason of a ready callback */
enum { KILN_CONTENT_WORLD_LOADED = 0, KILN_CONTENT_PACKS_RELOADED = 1 };
typedef void(KILN_CALL* KilnContentReadyFn)(uint64_t generation, uint32_t reason, void* user);

/* text_info() (since 0.2.0-dev.29.18). state / reason: the values of KILN_CAP_* / KILN_CAP_REASON_* (kiln_caps.h). */
typedef struct KilnContentTextInfo {
    uint32_t size;          /* in: sizeof(KilnContentTextInfo) */
    uint32_t state;         /* 0 unavailable, 1 available, 2 pending (as the row content.text) */
    uint32_t reason;        /* KILN_CAP_REASON_* (0 when available) */
    uint32_t language;      /* keen::LanguageId the game shows its texts in now (1 en-us, 3 de-de, ...); 0 = none or unknown */
    char language_key[16];  /* that language's key from the game's reflection ("de-de"), NUL-terminated; "" when unknown */
    char detail[160];       /* the row's text, NUL-terminated */
} KilnContentTextInfo;

/* text_language() (since 0.2.0-dev.32.17): the game's text pool's languages (game client). The game keeps the selected
 * language's table and a fallback language's table (En_Us, set when the game makes the pool); its lookup searches the
 * selected one first, then the fallback one. A selected language with no table loaded (a language the game ships no
 * texts for, or one still loading) shows the fallback language's texts. */
enum {
    KILN_CONTENT_TEXT_SELECTED_LOADED = 1u, /* the selected language's table is loaded */
    KILN_CONTENT_TEXT_FALLBACK_LOADED = 2u, /* the fallback language's table is loaded */
    KILN_CONTENT_TEXT_ITEM_NAMES = 4u,      /* item_name() answers for these tables now (its copy is made) */
};
typedef struct KilnContentTextLanguage {
    uint32_t size;          /* in: sizeof(KilnContentTextLanguage) */
    uint32_t state;         /* KILN_CAP_*: the row content.text_language */
    uint32_t reason;        /* KILN_CAP_REASON_* (0 when available) */
    uint32_t flags;         /* KILN_CONTENT_TEXT_* */
    uint32_t selected;      /* keen::LanguageId the player chose (1 en-us, 3 de-de, ...); 0 none or unknown */
    uint32_t effective;     /* the language the game's texts come in: `selected` while its table is loaded, else `fallback`;
                               0 unknown */
    uint32_t fallback;      /* the game's fallback language; 0 unknown */
    uint32_t items;         /* items item_name() knows a name of now (0 while its copy is being made) */
    uint64_t generation;    /* changes whenever the selected language or a table changes (a cache key); 0 while unknown */
    char selected_key[16];  /* the languages' keys from the game's reflection ("de-de"), NUL-terminated; "" when unknown */
    char effective_key[16];
    char fallback_key[16];
    char detail[160];       /* the row's text, NUL-terminated */
} KilnContentTextLanguage;

/* item_name() flags (since 0.2.0-dev.32.17) */
enum {
    KILN_CONTENT_ITEM_NAME_FALLBACK = 1u, /* the name in the fallback language (En_Us) instead of the language shown */
};

typedef struct KilnContentApi {
    KilnServiceHeader header; /* { sizeof(KilnContentApi), KILN_CONTENT_VERSION } */

    KilnResult(KILN_CALL* status)(KilnContentStatus* out); /* any thread */

    /* Registries. count() is 0 until ready. find: debug name (exact, then case-insensitive), "0x1234abcd" / decimal
     * id, or (drops) the table GUID. */
    uint32_t(KILN_CALL* count)(uint32_t kind);
    KilnResult(KILN_CALL* entry_at)(uint32_t kind, uint32_t index, KilnContentEntry* out);
    KilnResult(KILN_CALL* find)(uint32_t kind, KilnStr key, KilnContentEntry* out);

    /* Field schema of a registry (from the game's reflection). */
    uint32_t(KILN_CALL* field_count)(uint32_t kind);
    KilnResult(KILN_CALL* field_at)(uint32_t kind, uint32_t index, KilnContentField* out);
    KilnResult(KILN_CALL* field_find)(uint32_t kind, KilnStr path, KilnContentField* out);
    KilnResult(KILN_CALL* enum_name)(uint32_t kind, uint32_t field, uint32_t index, KilnStr* name, int64_t* value);

    /* Values. get: current (and, optional, the game's original). set: a layer of `owner`; INT/FLOAT/TIME/BOOL values
     * are converted to the field's type (rounded, range-checked: KILN_ERR_INVALID_ARGUMENT when out of range).
     * reset: removes `owner`'s layer of that field. */
    KilnResult(KILN_CALL* get)(uint32_t kind, uint32_t id, KilnStr path, KilnContentValue* current,
                               KilnContentValue* original);
    KilnResult(KILN_CALL* set)(KilnOwner owner, uint32_t kind, uint32_t id, KilnStr path, const KilnContentValue* value);
    KilnResult(KILN_CALL* reset)(KilnOwner owner, uint32_t kind, uint32_t id, KilnStr path);

    /* Recipe inputs / outputs, drop-table stacks. *out_count = the list's length (more than cap: the first cap are
     * written, KILN_ERR_BUFFER_TOO_SMALL). set_stacks: recipes: replaces the whole list (1..32 entries; items must
     * exist; a category input keeps its category); drops: changes count/count_max/chance/weight of the existing stacks
     * (same length and order as stacks() returned; items cannot change). */
    KilnResult(KILN_CALL* stacks)(uint32_t kind, uint32_t id, uint32_t which, KilnContentStack* out, uint32_t cap,
                                  uint32_t* out_count);
    KilnResult(KILN_CALL* set_stacks)(KilnOwner owner, uint32_t kind, uint32_t id, uint32_t which,
                                      const KilnContentStack* stacks, uint32_t count);

    /* A data-pack document (the content/<file>.json format) applied as `owner`'s layers. `source` names it in reports.
     * report (optional): JSON {"applied":n,"errors":[...],"conflicts":[...]} (NUL-terminated, cut at cap).
     * KILN_ERR_INVALID_ARGUMENT: not JSON / not a pack (nothing applied). */
    KilnResult(KILN_CALL* apply_json)(KilnOwner owner, KilnStr json, KilnStr source, char* report, size_t cap,
                                      size_t* out_len);
    /* Removes every layer of `owner` (fields, stacks, drop rules); returns how many fields were put back. */
    uint32_t(KILN_CALL* revert_owner)(KilnOwner owner);

    /* Writes every registry (schema + entries with their non-zero fields, stacks, originals of changed fields) as
     * JSON to `path` (empty: <game>/kiln/data/content/dump.json). *written = the path written (NUL-terminated). */
    KilnResult(KILN_CALL* dump)(KilnStr path, char* written, size_t cap, size_t* out_len);
    /* Re-reads every mod folder's content/<file>.json now (also happens when a file changes). */
    KilnResult(KILN_CALL* reload_packs)(void);
    /* JSON report of the last data-pack application: generation, packs, errors, conflicts, skipped, and setApart (the mods a
     * pack of which threw while it applied: [{"mod", "file", "reason", "previous"}], previous = their packs from before apply
     * again). NUL-terminated, cut at cap (*out_len: the whole length). */
    KilnResult(KILN_CALL* report)(char* buffer, size_t cap, size_t* out_len);

    /* fn runs after every application (world load, pack reload), on the tick thread (Pre), after the data packs:
     * code changes made there are layered on top. Subscribing after the world loaded: fn runs in the next Pre (reason
     * WORLD_LOADED). Removed when `owner` is revoked (checked every ~1 s) or by unsubscribe_ready. */
    KilnResult(KILN_CALL* subscribe_ready)(KilnOwner owner, KilnContentReadyFn fn, void* user, KilnHandle* out);
    KilnResult(KILN_CALL* unsubscribe_ready)(KilnHandle handle);

    /* The stack guard: while on, the game no longer cuts a stack down to its item's max stack size (its
     * "[inventory] Deleted %k items from stack" check). Switched on automatically when an item's max stack size is
     * raised, so reverting a raise does not delete items; it stays on until the server restarts. mode: -1 query,
     * 0 off, 1 on. KILN_ERR_UNAVAILABLE: not on this build. */
    KilnResult(KILN_CALL* stack_guard)(int32_t mode, uint8_t* out_on);

    /* Names `owner` in reports and conflict lines (e.g. "mod bigstacks"). Any thread. */
    KilnResult(KILN_CALL* label_owner)(KilnOwner owner, KilnStr label);

    /* Which mods' data packs apply, in which order: a JSON array of mod ids in load order (Kiln.Content passes the
     * loaded mods from Kiln.Host's mod list, so a pack follows its mod: unload reverts it; each mod keeps the place it
     * first had, so a reload keeps the list as it is, and Kiln.Content also calls pack_mod_reloaded, which re-applies it).
     * "null" (the default) = every mod folder without a .disabled file, in folder order. A change after the world
     * loaded re-applies the packs at the next Pre. Any thread. */
    KilnResult(KILN_CALL* pack_mods)(KilnStr json);

    /* ---- v2 ---- */

    /* The effective changes as a data-pack document with absolute values (Kiln.Network's content sync sends it to
     * clients): every field whose current value differs from the game's original, and the whole current list of every
     * changed recipe input / output list. `kinds`: bit mask of (1u << KILN_CONTENT_*); 0 = items and recipes. Entries
     * are keyed by id ("0x2b0cf1d5") with their debug name in "@name"; values are raw numbers (enums and flag sets as
     * integers, keen::Time in seconds). Drop tables are not exported (their changes are rules applied on the server).
     * Document: {"format":1,"@fields":n,"items":{...},"recipes":{...},"loot":{...}}. *out_len = its length
     * (NUL-terminated, cut at cap: KILN_ERR_BUFFER_TOO_SMALL). Tick thread (of the table's world). */
    KilnResult(KILN_CALL* export_changes)(uint32_t kinds, char* buffer, size_t cap, size_t* out_len);

    /* ---- v3: new items and recipes (Forge's DeferredRegister) ---- */

    /* Defines a new item (kind KILN_CONTENT_ITEMS) or recipe (KILN_CONTENT_RECIPES) as `owner`'s, from a JSON object
     * (the same object as an entry of a data pack's "items": {"add": [...]} / "recipes": {"add": [...]} list):
     *   item:   {"guid": fixed GUID, "name": debug name, "base": item to clone (name | "0x" id | GUID),
     *            "displayName", "description", "lore" (texts; shown by the client), "fields": {"<path>": value}}
     *   recipe: {"guid", "name", "base": recipe to copy and/or "station": a recipe whose station to use | "0x" workshop
     *            id | "hand", "inputs": [{"item"|"category", "count"}], "outputs": [{"item", "count"}],
     *            "duration": s, "unlock": "always" (default: no knowledge needed) | "base", "displayName", "fields"}
     * id = FNV-1a over the GUID's 16 bytes (the game's own ItemId / RecipeId), so every process that defines the same
     * GUID agrees. The definition is inserted into the registries of every world that runs here (the server world,
     * and a client's own world) as soon as they have loaded, before the save is read; defined after that, it is in
     * at the next Pre (on the active world's thread: at once). Defining a GUID again by the same owner (or after its
     * owner went away: a reload) updates / adopts it. When the owner goes away the item stays registered until the
     * process ends (saved stacks are never cut); recipes leave their station's list. report (optional): JSON
     * {"ok", "guid", "id", "name", "state": defined | unchanged | redefined | adopted, "error" | "warning"}.
     * KILN_ERR_INVALID_ARGUMENT: a bad definition (report says why); KILN_ERR_UNAVAILABLE: not on this build. Any
     * thread. */
    KilnResult(KILN_CALL* define)(KilnOwner owner, uint32_t kind, KilnStr json, char* report, size_t cap,
                                  size_t* out_len);
    /* Every definition as a JSON array: {kind, guid, id, name, base, owner, source, state: pending | registered |
     * orphaned | error, worlds: ["server", "client"], version, error?, listed? (recipes: on its station)}. Any thread. */
    KilnResult(KILN_CALL* definitions)(char* buffer, size_t cap, size_t* out_len);

    /* ---- v4: kitbash references, texts per language, distribution, placeholders ---- */

    /* Points reference fields of a registered item at resources the game already loaded ("kitbash"), as `owner`'s
     * layers (reverted like any field: revert_owner, reset). kind: KILN_CONTENT_ITEMS. key: "model" (a bundle:
     * visual entity, models, model setup, hide mask, collection model), "visual", "perks", "weaponType", "impact",
     * "program", "animation", "collectionModel", "iconModel", "refs" ({"<path>": value}), or the path of a reference
     * field ("equipment.visualEntity"). value_json: a JSON value: "item:<name>" (that item's value of the same field /
     * bundle), "item:<name>.<path>", a GUID that some loaded item uses in a field of the same reference type (a template
     * the engine loaded, for template references), "none"; perks: a list of up to 5 (null = keep the slot) or
     * "item:<name>". Items defined with define() need no flag; game items need KILN_CONTENT_REF_ALLOW_GAME.
     * report (optional): JSON {"ok", "problems": [...]}. KILN_ERR_INVALID_ARGUMENT: nothing applied (problems say why).
     * Tick thread (of the table's world). The same keys work in data-pack item rules ("@refs": true / "options":
     * {"refs": true} for game items) and in definitions. */
    KilnResult(KILN_CALL* set_ref)(KilnOwner owner, uint32_t kind, uint32_t id, KilnStr key, KilnStr value_json,
                                   uint32_t flags, char* report, size_t cap, size_t* out_len);
    /* Sets every definition of `owner` aside as if the owner had gone away (items stay registered until the process
     * ends, recipes leave their station; defining them again adopts them). Returns how many. Any thread. */
    uint32_t(KILN_CALL* undefine_owner)(KilnOwner owner);
    /* JSON: {"languages": [game language keys by keen::LanguageId], "textLanguage": bool (the hooks answer per
     * language), "refs": {pools per reference type}, "placeholders": [...], "distribution": {...}}. Any thread. */
    KilnResult(KILN_CALL* info)(char* buffer, size_t cap, size_t* out_len);

    /* ---- appended to v4 (check header.size) ---- */

    /* icon_alias: the UI looks the texture key `from` up as `to` for as long as kiln.assets does not serve an icon
     * under `from` (icon_state != KILN_ICON_SERVED), the way a new item's icon falls back to its base item's. For a
     * UiTexture GUID of a mod's own (a status's or a perk's PNG icon registered with kiln.assets) named in game data
     * before the UI cache knows it: a key the cache lacks stops the game. Stays for the session. Client; harmless on a
     * server. Returns KILN_ERR_UNAVAILABLE when the UI texture hook is off; in that case callers must keep the
     * original texture until the new one is SERVED. Any thread. */
    KilnResult(KILN_CALL* icon_alias)(const uint8_t from[16], const uint8_t to[16]);

    /* ---- appended to v4 since 0.2.0-dev.28 (check header.size): content transactions ---- */

    /* txn_begin sets every layer of `owner` aside (its fields, list headers and the ids that follow a reference), so
     * that what the owner applies next (apply_json, set, reset) can be taken back whole. One open transaction per
     * owner; at most 64 open. KILN_ERR_INVALID_ARGUMENT: owner 0 or one is open for it already (or 64 are open).
     * txn_end commit (rollback 0): keeps what was written and forgets the snapshot. Rollback (1): puts the owner's
     * layers back exactly as they were at txn_begin (layers written since come off, layers taken off come back in their
     * order), writes them, then reads every touched field back from memory. When a field does not read back, every
     * layer of the owner is taken off (as revert_owner) and the result is KILN_ERR_REVOKED. report (optional): JSON
     * {"outcome": "committed" | "restored" | "revoked" | "cancelled", "fields": n, "error"?: text}. KILN_ERR_NOT_FOUND:
     * no such transaction ("cancelled": the owner's layers were taken off meanwhile, by revert_owner, the owner going
     * away or the world's reset; nothing is put back). A data-pack document's "add" lists, drop rules, options and
     * other services' sections are not covered: apply only field rules inside a transaction. Tick thread. */
    KilnResult(KILN_CALL* txn_begin)(KilnOwner owner, uint64_t* out_txn);
    KilnResult(KILN_CALL* txn_end)(uint64_t txn, uint32_t rollback, char* report, size_t cap, size_t* out_len);

    /* ---- appended to v4 since 0.2.0-dev.29.18 (check header.size): the game's own texts (game client) ---- */

    /* text: the game's text of a loca tag id in the language the game shows its texts in now, the way the game's UI
     * gets it: Kiln's own texts of new content first (their tags answer per language as the UI sees them), then the
     * game's tables. loca_id = FNV-1a-32 over the 16 bytes of a LocaTag GUID (ItemInfo.name, a uiValues row's locaId).
     * UTF-8 with the game's markup, copied into buffer (NUL-terminated, cut at cap); *out_len = the whole text's length
     * (KILN_ERR_BUFFER_TOO_SMALL when it did not fit). Nothing is cached: every call asks the game, so a language
     * change applies at the next call. KILN_ERR_NOT_FOUND: no table has the id (or id 0). KILN_ERR_UNAVAILABLE: not
     * here or not yet (text_info says why: a dedicated server, the hook is off, the game has not looked up a text yet,
     * its English table is still loading). KILN_ERR_WRONG_THREAD: call it on the game client's main thread (the thread
     * of the game's UI frame and the client world's step: kiln.ui's UI ticks, a client-world tick, post_world). */
    KilnResult(KILN_CALL* text)(uint32_t loca_id, char* buffer, size_t cap, size_t* out_len);
    /* text_info: whether text() works here (the capability row content.text) and the game's text language now. Any
     * thread. KILN_ERR_INVALID_ARGUMENT: out NULL or out->size smaller than this struct. */
    KilnResult(KILN_CALL* text_info)(KilnContentTextInfo* out);

    /* ---- appended to v4, since 0.2.0-dev.31.13 ---- */

    /* A mod of the pack_mods list was loaded again while the list stayed the same (a reload, or an unload and a load
     * between two pack_mods calls; Kiln.Content tells it from the mod's load, not its id): its data packs come off and
     * its current files apply at the next Pre, as after an unload and a load, with one line "mod <mod> <reason>:
     * re-applying data packs" (reason e.g. "was reloaded (1.0.0 -> 1.0.1)"). Nothing is queued before the world's
     * registries are ready (the world load applies the current files), for a mod that is not in the list, or applied
     * for a mod that has no data packs now and had none in the last application. Any thread. KILN_ERR_INVALID_ARGUMENT:
     * no mod id. */
    KilnResult(KILN_CALL* pack_mod_reloaded)(KilnStr mod, KilnStr reason);

    /* ---- appended to v4, since 0.2.0-dev.32.17 (check header.size): text languages and item names (game client) ---- */

    /* text_language: the selected, effective and fallback languages of the game's texts and whether their tables are
     * loaded (the row content.text_language), read from the game's text pool now. Any thread. KILN_ERR_INVALID_ARGUMENT:
     * out NULL or out->size smaller than this struct. KILN_OK also when the row is not available: state, reason and
     * detail say why (a dedicated server, this build's pool layout did not resolve, the game has not looked a text up
     * yet), and the languages are 0. */
    KilnResult(KILN_CALL* text_language)(KilnContentTextLanguage* out);
    /* item_name: the name of an item of the client world's item registry (its ItemInfo.name tag's text) as the game
     * shows it: in the effective language (Kiln's own texts of new items first, then the game's tables, as text()), or
     * with KILN_CONTENT_ITEM_NAME_FALLBACK in the fallback language (En_Us). UTF-8 with the game's markup, copied into
     * buffer (NUL-terminated, cut at cap); *out_len = the whole name's length (KILN_ERR_BUFFER_TOO_SMALL when it did not
     * fit). Any thread: kiln.content copies every item's names on the game client's main thread (the client world's
     * Pre) when the client world's items, the selected language, a table or one of Kiln's texts change, a few hundred
     * items a step, and answers from that copy (the row content.item_names; after a text change the last copy answers
     * until the next is made). KILN_ERR_NOT_FOUND: no such item, or the item has no name or
     * no text in that language. KILN_ERR_UNAVAILABLE: not here or not now (a dedicated server, no client world, the
     * row is off, the copy for the current tables is still being made: text_language's KILN_CONTENT_TEXT_ITEM_NAMES).
     * KILN_ERR_INVALID_ARGUMENT: unknown flags. */
    KilnResult(KILN_CALL* item_name)(uint32_t item_id, uint32_t flags, char* buffer, size_t cap, size_t* out_len);

    /* ---- appended to v4, since 0.2.0-dev.32.37 (check header.size): Kiln's own texts by loca tag, on any side ---- */

    /* own_text: the text Kiln itself gives a loca tag id: the names and descriptions of new content (kiln.content's items, a
     * registry entry's add, kiln.gamedata's perk and buff clones), never the game's own tables (text(), Content.TextIn read
     * those). language: a key ("de", "de-de", "pt-br"), picked as the game's UI picks it (that key, its primary language, then
     * "en", then every language's "*"); empty: the fallback ("en", then "*"); "*": every language's text. Any thread, any side:
     * a dedicated server has the texts its definitions give, though only a client shows them. UTF-8, copied into buffer
     * (NUL-terminated, cut at cap); *out_len = the whole text's length (KILN_ERR_BUFFER_TOO_SMALL when it did not fit).
     * KILN_ERR_NOT_FOUND: Kiln gives the id no text in that language nor a fallback (or id 0); then *stands_for (may be NULL) is
     * the tag the id stands in for, whose text a client shows instead (a clone's name or description tag: its base's of that
     * slot, the game's or Kiln's; 0: none), else 0. KILN_ERR_INVALID_ARGUMENT: a language that is no key. */
    KilnResult(KILN_CALL* own_text)(uint32_t loca_id, KilnStr language, char* buffer, size_t cap, size_t* out_len, uint32_t* stands_for);

    /* ---- appended to v4, since dev.33 (check header.size) ---- */

    /* dev.33: replace the active custom-offer text snapshot in the client process (thread-safe). JSON array of
     * {"id": uint32, "text": string}. Pass {NULL, 0} to check readiness without changing the active texts.
     * KILN_OK requires both offer lookups. An empty JSON array clears the active texts. Existing game/content tags take
     * precedence. The table keeps at most 128 active tags and 4096 stable text views over the process lifetime. */
    KilnResult(KILN_CALL* replace_offer_texts)(KilnStr snapshot);

    /* Stock text overrides. Check header.size for each tail. Any thread. Return a copy as for own_text, or NOT_FOUND
     * to use the shipped translation. description selects the name/description pair for the supplied registry number:
     * 0/1 items, 2/3 perks, 4/5 buffs. With 6, item_id is a private tag ID and the result is its original tag ID
     * in decimal (0 for none). Older implementations reject codes above 1 with INVALID_ARGUMENT. */
    KilnResult(KILN_CALL* game_item_text)(uint32_t item_id, uint32_t description, KilnStr language, char* buffer, size_t cap, size_t* out_len);
    /* Content sync. Export server contributions as [mod,stable id,slot,translations] rows. Replace with filtered
     * [stable id,slot,translations] rows for the given client session. Perks, buffs and lore notes insert the registry
     * name before the stable id in either direction. [] withdraws every registry. Never accepts a tag or address. */
    KilnResult(KILN_CALL* export_game_texts)(char* buffer, size_t cap, size_t* out_len);
    KilnResult(KILN_CALL* replace_game_texts)(uint32_t session, KilnStr snapshot);

    /* ---- appended to v4, since 1.0 (check header.size) ---- */

    /* item_definition_version: whether an item has a definition here, and how old a copy of it may be. item_id: KILN_OK and the
     * version at which that item's definition last changed: added, redefined, set aside (its owner went away, undefine_owner, a
     * pack that dropped it), taken back (a pack that threw), given another owner label or source, or given another base item,
     * icon or root base by the world that built it. Versions only grow and are shared by all items, so an item that did not
     * change keeps its version while others are added; they are this process's own (never store one). item_id 0: KILN_OK and
     * the newest version of all, recipes included. An item counts by any front-end (define, a registry add, a data pack, server
     * sync), also one set aside, as definitions() lists it. KILN_ERR_NOT_FOUND (out_version untouched): every other id (a game
     * item, an unknown id, a recipe's, an item taken out: a boot generation that was not published). KILN_ERR_INVALID_ARGUMENT:
     * out_version NULL. Any thread, a draw callback too: it never waits for a definition, a world's build, a data pack or
     * definitions(). */
    KilnResult(KILN_CALL* item_definition_version)(uint32_t item_id, uint64_t* out_version);
    /* item_definitions: what item_definition_version tells of, for names and icons, with the same promise: it never waits for a
     * definition, a world's build, a data pack or definitions(). JSON array, the oldest change first, of the item's definition
     * when it is newer than `since` (else []), or for item_id 0 of every item's that is: {"kind": "item", "id", "guid",
     * "name" (its internal name), "mod", "iconFile"?, "definition": {"displayName"?, "description"?, "texts"?, "registryId"?, "registryKind"?}, "baseGuid"?,
     * "iconGuid"?, "rootBase"?, "version"}, each part as in definitions(); baseGuid, iconGuid and rootBase once a world built
     * the item. For item_id 0 also {"id", "gone": true, "version"} for an item taken out. *out_version (set with KILN_OK only):
     * pass it as the next call's `since` with the same item_id. UTF-8, copied into buffer (NUL-terminated, cut at cap);
     * *out_len = the whole length (KILN_ERR_BUFFER_TOO_SMALL when it did not fit). KILN_ERR_NOT_FOUND: as item_definition_version.
     * KILN_ERR_INVALID_ARGUMENT: out_version NULL. Any thread. */
    KilnResult(KILN_CALL* item_definitions)(uint32_t item_id, uint64_t since, char* buffer, size_t cap, size_t* out_len,
                                            uint64_t* out_version);
} KilnContentApi;


#ifdef __cplusplus
}
#endif
#endif
