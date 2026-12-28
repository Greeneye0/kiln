// SPDX-License-Identifier: MIT
// gate: binder definitions (the creatures, impacts, buffs, perks and abilities entries' back-end: registry AddLike lowers into clones_define, and every front-end's clone is a registry entry too, registry_entries.h; clones keep their store layers)
// kiln.content gamedata: clones into new GUIDs ("add" lists of the sections, define()): templates, sequences, perks,
// buffs.
//
// A template clone (docs/re/gamedata.md "Clones"):
//  1. the base TemplateResource's bytes (the struct and its blob data; every offset inside is self-relative, so a
//     copy is valid as it is), the new name appended as the BlobString `name`;
//  2. served by kiln.assets as a NEW resource under the clone's GUID (createEntity locks the template resource by
//     GUID through the resource service, server 0x5f3aa0), so it is also in ResourcesByType: worlds created later
//     register it themselves in their template-info init (0x667c10);
//  3. registered in the running world: RegisterTemplateInfo(world + world.storage, data, &guid, false) (0x6671d0),
//     the function the init calls per template. Its TemplateInfo array is inline in the ecs storage and moves when it
//     grows, so Kiln only appends while count < capacity (13,000 on 1285601 for 12,269 game templates);
//  4. the definition's field values as layers of an internal owner (the original = the base's values; mods' layers
//     sit on top), so every path, config add and tooltip rule of the templates section works on clones too.
// A clone stays registered until the process ends (TemplateInfos cannot be removed). Clients need the same
// definition: the content sync sends every definition as the section's "add" list.
//
// A perk clone: the base keen::Perk resource copied (debugName = the clone's name, its own name / description loca
// tags when the definition has texts), served by kiln.assets as a NEW resource, and inserted into each world's
// PerkRegistry id map (FNV-1a(GUID) -> Perk*, the map PerkRegistryFind 0x93f8e0 reads; items carry the GUID in
// perkReferences[i] and the id in perkIds[i]).
//
// A buff clone: buffs are records of the one BuffTypeCollectionResource (buffMap: a static hash map buffTypeId ->
// index, buffs: the records); the game finds one with getBuffType(id, BuffRegistry) (server 0x933700), which reads the
// collection through BuffRegistry+0x20. There is no runtime map to insert into, so Kiln serves the collection from its
// own copy once a buff clone exists: the game's records mirrored at the same indices (every self-relative offset
// rebased to point at the game's blob data), the clones after them, and a rebuilt map; each world's BuffRegistry
// pointer is swapped to it (the game's collection stays valid for anything that kept a pointer). The game's records
// stay where kiln.content's layers write (buff tweaks, config adds, tooltips work as before): buffs_sync copies them
// into the mirror after every change. buffTypeId = FNV-1a(GUID), as the game pairs its BuffTypeReferences and ids.
//
// Texts (perks, buffs): "displayName" / "description" and "texts" {"<language>": {"name", "description"}} give the
// clone new loca tags (GUIDs derived from its GUID); kiln.content's loca hooks answer them on clients
// (kc_nc_set_texts, newcontent.cpp). Placeholders ("placeholder": {...}, made by Kiln.Content for a recorded clone
// whose mod is gone): the base's record made inert (no program, no configs, no VFX) under the same GUID.
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cctype>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <memory>
#include <mutex>
#include <optional>
#include <set>
#include <unordered_set>

#include "../../core/src/services/animation_sequences.h"
#include "../assets/kiln_assets_internal.h"
#include "game_build.h"
#include "gamedata.h"
#include "gamedata_buff_capture.h"
#include "gamedata_copier.h"
#include "gamedata_span_arena.h"
#include "gamedata_template_room.h"
#include "ground_start.h"
#include "template_flags.h"
#include "nearmem.h"
#ifdef _WIN32
#include "nearwin.h"
#endif
#include "game_functions/gamedata.g.h"
#include "registry_entries.h"
#include "resource_read.h"
#include "services/kiln_capacity.h"
#include "services/kiln_capacity_util.hpp"
#include "services/kiln_caps.h"
#include "services/kiln_creatures.h"
#include "services/kiln_hit_shapes_internal.h"
#include "services/kiln_hooks.h"
#include "services/kiln_spawn.h"
#include "services/kiln_world.h"

// kiln.content's loca texts (newcontent.cpp): `json` = "text" or {"en": "...", "de": "..."}. Linked weakly: without
// it (an older newcontent.cpp) the stub below answers and clones keep the base's texts.
extern "C" void kc_nc_set_texts(uint32_t tag, const char* json, size_t len);
namespace {
std::atomic<bool> g_texts_absent{false};
}
extern "C" void kc_nc_set_texts_absent(uint32_t, const char*, size_t) { g_texts_absent.store(true); }
#pragma comment(linker, "/alternatename:kc_nc_set_texts=kc_nc_set_texts_absent")
// The tag a clone's own loca tag stands in for (its base's), which the languages its texts do not give show (newcontent.cpp, 32.37).
// Weak as kc_nc_set_texts: an older newcontent.cpp leaves those languages without a text, as before.
extern "C" void kc_nc_set_text_fallback(uint32_t tag, uint32_t fallback);
extern "C" void kc_nc_set_text_fallback_absent(uint32_t, uint32_t) {}
#pragma comment(linker, "/alternatename:kc_nc_set_text_fallback=kc_nc_set_text_fallback_absent")

namespace kc::gd {

namespace {

#if defined(_MSC_VER) || (defined(__clang__) && defined(_WIN32))
#define KC_NOINLINE __declspec(noinline)
#else
#define KC_NOINLINE
#endif

// Buff clones per process: records in Kiln's copy of the collection (chapter 17.2). Kiln's own quota, not the game's: the
// game finds a buff by its u32 id through the collection's map, and a buff on an entity or in a save carries that id, never
// a record index. The larger room is reserved up front at the first world; when the address space near the game's
// collection cannot give it, the room is the fallback (0.2.0-dev.28's). Fixed for the process: a restart changes it.
constexpr uint32_t kBuffRoomExpanded = 4096;
constexpr uint32_t kBuffRoomFallback = 1024;
// The most bytes one block of the copy (its records, or a header with its map) may take: sizes are computed in 64 bits
// and checked against this before near memory is asked, so no count can wrap into a small allocation.
constexpr uint64_t kBuffBlockMax = 64ull << 20;

// An event "addEvents" put into a sequence clone's bytes: the clone's sub-sequence, the event's type, which entry of the list
// asked for it, and where its data is in the bytes (a clone of the clone copies them, so the place holds there too).
struct AddedEvent {
    uint32_t into = 0, type = 0, spec = 0;
    size_t payload = 0;
    gjson fields = gjson::object();  // the entry's own "fields", as built
};

struct Def {
    uint32_t section = 0;
    KilnOwner owner = 0;
    std::string source;
    uint8_t guid[16] = {};
    std::string name, base;
    std::string resolved_base;  // templates: root game template's lower-case GUID, once resolved (for registry adoption)
    gjson fields = gjson::object();
    gjson body;               // the definition as given (sent to clients)
    gjson applied_fields;     // last successful field chain; null after an apply refusal or a placeholder rebuild
    uintptr_t applied_addr = 0;
    uint64_t applied_failures = 0;
    uint64_t applied_reg_gen = 0;
    std::string applied_mod;
    gjson texts = gjson::object();  // perks, buffs: {"<language>": {"name", "description"}}
    std::string state = "pending", problem;
    std::vector<std::string> warnings;
    std::vector<std::string> parse_notes;
    std::string room_note;    // a warning: perks: past the game's own perk room (0.2.0-dev.33); buffs: lists still the base's for want of room (33.33)
    uintptr_t data = 0;       // the clone's live bytes (what kiln.assets served when this world began; buffs: its record in Kiln's collection)
    uintptr_t own = 0;        // the block Kiln made for it, own_size bytes: not `data` while another mod's override is served in its place
    size_t own_size = 0;
    std::set<uintptr_t> was;  // what `data` was before (follow_served). kiln.assets frees no bytes it served
    std::set<uintptr_t> worlds;
    std::vector<AddedEvent> added;            // sequences: the events "addEvents" put in
    std::string added_shape;                  // what of "addEvents" the bytes were built from (added_shape_of)
    std::vector<std::string> added_notes;     // warnings from building them
    bool shape_told = false;                  // the log said once that the list is another one now
    std::set<uint32_t> layered_subs;          // sub-sequences whose entries hold field layers of the added events
    struct Registration { std::string reason; unsigned attempts = 0; bool permanent = false; };
    std::map<uintptr_t, Registration> sequence_failures;
    bool orphan = false;
    bool placeholder = false; // made inert (Kiln.Content's missing-content record)
    bool keeps = false;       // only while this world needs the refused buff in character saves
    std::shared_ptr<const Def> refused_buff;  // retry the mod's definition, not this world's stand-in, in the next world
    bool starts_on_ground = false;  // templates: "startsOnGround", a new body with Flying starts in NotFlying (ground_start.h)
    bool strip_combat_colliders = false;  // templates: "stripCombatColliders", clears Combat flag from root ColliderResourceComponent shapes (v1-hit-shapes)
    bool stand_in_told = false;  // templates: the log said once that the stand-in stays for this run
    bool rebuild = false;     // a placeholder taken over by its mod: build the record again from the base
    std::string mod;          // the owning mod ("pack <mod>" / "mod <mod>" owners; placeholders: the recorded mod)
    uint32_t slot = UINT32_MAX;  // buffs: the record index in Kiln's collection
    uint32_t refusal = 0;        // buffs: why the last registration failed, as a KILN_DEFINE_* code (kiln_capacity.h); 0 = it did not
    bool await_header = false;   // buffs: registered in a batch, waits for the batch's header (batch_finish)
    std::array<uint8_t, 16> reg_id{};  // buffs: the registration id of the result-bearing definition it is (0: none)
    std::set<uintptr_t> lookup_found;  // successful ordinary lookups, per live world (diagnostic snapshot)
    std::set<uintptr_t> probed;  // buffs: worlds where the game's own lookup was checked
    uint64_t version = 0;
    mutable uint64_t export_version = ~0ull, export_body = 0;  // cached body hash: an identical redefinition moves no export input
    std::string listed;          // its entry in definitions(), as of listed_as (a fingerprint of what the entry shows)
    uint64_t listed_as = 0;
};

// json's numeric equality casts integers to double and equates signed zeros. Cache keys and undo must preserve
// exact field values instead: a u64 above 2^53 can otherwise disappear into a nearby, different floating value.
bool same_definition_json(const gjson& a, const gjson& b) {
    if (a.type() != b.type() || a.size() != b.size()) return false;
    if (a.is_structured()) {
        auto left = a.begin(), right = b.begin();
        for (; left != a.end(); ++left, ++right)
            if ((a.is_object() && left.key() != right.key()) || !same_definition_json(*left, *right)) return false;
        return true;
    }
    if (a.is_number_float()) {
        const auto left = a.get<gjson::number_float_t>(), right = b.get<gjson::number_float_t>();
        return std::memcmp(&left, &right, sizeof left) == 0;
    }
    return a == b;
}

std::recursive_mutex g_mu;
std::vector<Def> g_defs;
std::map<uint32_t, Def> g_animation_sequences;  // pinned assets; discovered independently in each live action registry
std::atomic<uint64_t> g_export_changes{0};  // written under g_mu: actual body/exportability mutations, not listing-version churn
// g_defs by GUID: the place of each clone (registry-fixes item 4: a pack's every definition and its journal's rollback looked
// each GUID up in every clone, quadratic per mod). Kept with g_defs (define_parsed adds, clones_forget_unbound rebuilds).
struct GuidHash {
    size_t operator()(const std::array<uint8_t, 16>& g) const {
        uint64_t a, b;
        std::memcpy(&a, g.data(), 8), std::memcpy(&b, g.data() + 8, 8);
        return std::hash<uint64_t>{}(a ^ (b * 0x9E3779B97F4A7C15ull));
    }
};
using GuidKey = std::array<uint8_t, 16>;
GuidKey guid_key(const uint8_t guid[16]) {
    GuidKey k;
    std::memcpy(k.data(), guid, 16);
    return k;
}
std::unordered_map<GuidKey, size_t, GuidHash> g_def_at;
std::vector<Def>::iterator find_def(const uint8_t guid[16]) {
    const auto f = g_def_at.find(guid_key(guid));
    return f == g_def_at.end() || f->second >= g_defs.size() || std::memcmp(g_defs[f->second].guid, guid, 16) != 0 ? g_defs.end()
                                                                                                                  : g_defs.begin() + f->second;
}
void index_defs() {
    g_def_at.clear();
    for (size_t i = 0; i < g_defs.size(); ++i) g_def_at.emplace(guid_key(g_defs[i].guid), i);
}
void publish_budget();  // the buff budget and the receipts, after a change (g_mu held)
// Bumped whenever a template clone goes into a world's table: kiln.content then resolves the item references that named
// it before it was there (an item's equipment.placedEntity), at once instead of at its next periodic retry.
std::atomic<uint64_t> g_template_gen{0};
uint64_t g_clone_reg_gen = 0;  // bumped when a new clone joins T/S/P/B so pending forward references in earlier clones retry

// Registering many at once (a world's load, one section of a data pack, the content sync's definitions): the writes and the
// event order are done once per turn of the store lock instead of once per clone, and the buff collection's header once per
// batch (under store_mutex). A header per clone would leave one retired header per clone in near memory, none of which can
// be freed while a reader may hold it (chapter 17.2 section 4: about 220 MB for 4,096 clones one at a time).
bool g_batch = false;
bool g_batch_changes = false;         // after_changes() is owed
std::unordered_set<uint64_t> g_defs_layered;  // section << 32 | id: entries with layers of g_defs_owner in this world

void changed() {
    if (g_batch) g_batch_changes = true;
    else after_changes();
}

namespace gf = kiln::gate::functions;

int64_t g_storage = 0, g_tarr = 0, g_tcap = 0, g_tcount = 0;
bool g_templates = false;
KilnOwner g_defs_owner = 0;
std::set<std::string> g_seen_pack;  // pack definitions (guid text) seen in the current pack application
// One mod's pack application (clones_pack_mark .. clones_pack_unmark): each clone the owner's packs added or changed since
// the mark, in the order of its first change, whether the packs added it, and whether a pack of this application had already
// defined it (g_seen_pack). packs.cpp marks every mod at every application, so this runs for every clone a pack applies again:
// membership is a hash lookup, and a copy from before is kept only when a definition changes the clone (registry-fixes
// item 4: before, a copy of each and a scan of what the journal held). By GUID: g_defs is a vector of values. Under g_mu.
struct PackJournal {
    struct Touch {
        std::array<uint8_t, 16> guid{};
        bool added = false;      // the packs added it
        std::optional<Def> was;  // as at the mark, copied at the first definition that changes it; none: unchanged so far
        bool seen = false;
    };
    KilnOwner owner = 0;
    std::vector<Touch> touched;
    std::unordered_map<GuidKey, size_t, GuidHash> at;  // touched by GUID
    size_t copies = 0;                                  // clones copied (tests)
};
PackJournal g_pack_journal;
// Before a pack of the marked owner defines the clone `guid` (now: the clone as it is, null: none yet); `changes`: the
// definition changes what a rollback puts back, so a copy is kept, once.
void journal_touch(KilnOwner owner, const uint8_t guid[16], const Def* now, bool seen, bool changes = true) {
    if (!owner || owner != g_pack_journal.owner) return;
    const auto [at, fresh] = g_pack_journal.at.try_emplace(guid_key(guid), g_pack_journal.touched.size());
    if (fresh) {
        PackJournal::Touch t;
        std::memcpy(t.guid.data(), guid, 16);
        t.added = !now;
        t.seen = seen;
        g_pack_journal.touched.push_back(std::move(t));
    }
    PackJournal::Touch& t = g_pack_journal.touched[at->second];
    if (now && changes && !t.added && !t.was) {
        t.was = *now;
        ++g_pack_journal.copies;
    }
}

bool g_can_get_buff = false;     // optional (gamedata/GetBuffType): the game's own lookup, for the self-check
int64_t g_buff_slot_sig = -1;    // gamedata/buffreg.collection when the sigdb has it (checked against the scan)

bool valid_name(const std::string& n) {
    if (n.empty() || n.size() > 128) return false;
    for (char c : n)
        if (!(std::isalnum(static_cast<unsigned char>(c)) || c == '_' || c == '-' || c == '.')) return false;
    return true;
}

const char* wname(uintptr_t world) { return world == g_api->world(KILN_WORLD_CLIENT) ? "client" : "server"; }

std::string mod_of_label(const std::string& label) {
    // "boot:<mod>": a boot generation's definitions; "blocks:<mod>" (or "blocks:<mod>:kind:<plan>"): Kiln.Blocks data files;
    // "pending <mod>": a buff a mod stored for this start
    if (label.rfind("blocks:", 0) == 0) {
        static constexpr size_t kFrom = sizeof "blocks:" - 1;
        return label.substr(kFrom, label.find(':', kFrom) - kFrom);
    }
    for (const char* p : {"mod ", "pack ", "boot:", "bootpack:", "pending "})
        if (label.rfind(p, 0) == 0) return label.substr(std::strlen(p));
    return {};
}

uintptr_t call_register(uintptr_t holder, const void* data, const uint8_t* guid) {
    const auto r = gf::gamedata::registerTemplateInfo::call(g_owner, reinterpret_cast<void*>(holder), data, guid, 0);
    return r.ok() ? reinterpret_cast<uintptr_t>(r.value) : 0u;
}

uintptr_t call_get_buff(uint32_t id, uintptr_t reg) {
    const auto r = gf::gamedata::getBuffType::call(g_owner, id, reinterpret_cast<void*>(reg));
    return r.ok() ? reinterpret_cast<uintptr_t>(r.value) : 1u;
}

// A GUID derived from another one (the loca tags of a clone): stable, v4-shaped, never a game GUID by chance.
void derive_guid(const uint8_t base[16], const char* salt, uint8_t out[16]) {
    uint64_t a = 0xcbf29ce484222325ull, b = 0x84222325cbf29ce4ull;
    auto eat = [&](uint8_t c) {
        a = (a ^ c) * 0x100000001b3ull;
        b = (b ^ (c + 0x5bu)) * 0x100000001b3ull;
    };
    for (int i = 0; i < 16; ++i) eat(base[i]);
    for (const char* p = salt; *p; ++p) eat(static_cast<uint8_t>(*p));
    std::memcpy(out, &a, 8);
    std::memcpy(out + 8, &b, 8);
    out[7] = static_cast<uint8_t>((out[7] & 0x0F) | 0x40);
}

bool has_text(const Def& d, const char* slot) {
    for (auto& [lang, t] : d.texts.items())
        if (t.is_object() && t.contains(slot)) return true;
    return false;
}

// Registers the clone's texts with kiln.content's loca hooks (process-wide; the hooks run on clients only). A slot's tag is derived from the clone's GUID
// and "kiln:<slot>": a perk's or buff's name and description, a template's own slots (an interaction's prompt), which its fields name by that tag.
void publish_texts(const Def& d) {
    std::set<std::string> slots;
    for (auto& [lang, t] : d.texts.items())
        if (t.is_object())
            for (auto& [slot, text] : t.items()) slots.insert(slot);
    for (const std::string& slot : slots) {
        gjson per = gjson::object();
        for (auto& [lang, t] : d.texts.items())
            if (t.is_object() && t.contains(slot) && t[slot].is_string()) per[lang] = t[slot];
        uint8_t tag[16];
        derive_guid(d.guid, ("kiln:" + slot).c_str(), tag);
        const std::string s = per.dump();
        kc_nc_set_texts(fnv1a(tag, 16), s.data(), s.size());
    }
    static std::atomic<bool> warned{false};
    if (g_texts_absent.load() && !warned.exchange(true))
        LOGW("gamedata: this kiln.content has no kc_nc_set_texts: perk / buff clones show their base's texts");
}

// The clone's record: its loca tags (when it has texts) and, for a placeholder, nothing that acts: no program, no
// configs, no tooltips values, no VFX, no follow-up buff. `rec` is Kiln's memory (a copy).
void dress(const Def& d, const TType* t, uint8_t* rec, size_t n) {
    for (const char* slot : {"name", "description"})
        if (has_text(d, slot))
            if (const TField* f = t->field(slot); f && f->offset + 16 <= n) {
                // the base's tag (the copy still holds it): what the clone's own tag shows in a language its texts do not give
                static const uint8_t none[16] = {};
                const uint32_t base_tag = std::memcmp(rec + f->offset, none, 16) ? fnv1a(rec + f->offset, 16) : 0;
                derive_guid(d.guid, std::strcmp(slot, "name") == 0 ? "kiln:name" : "kiln:description", rec + f->offset);
                kc_nc_set_text_fallback(fnv1a(rec + f->offset, 16), base_tag);
            }
    if (!d.placeholder) return;
    std::function<void(const TType*, uint32_t, int)> inert = [&](const TType* st, uint32_t base, int depth) {
        if (depth > 6) return;
        for (const TField& f : st->fields) {
            const TType* ft = f.type() ? f.type()->resolved() : nullptr;
            const uint32_t o = base + f.offset;
            if (!ft || o + ft->size > n) continue;
            if (f.name == "impact" || f.name == "onTimeout") std::memset(rec + o, 0, ft->size);
            else if (ft->kind == K_BLOBARRAY) std::memset(rec + o + 4, 0, 4);  // count 0 (the offset stays)
            else if ((f.name == "simpleAttributeBuff" || f.name == "onTimeoutIsSet" || f.name == "isSet") && ft->size == 1) rec[o] = 0;
            else if (ft->kind == K_STRUCT && f.name != "name" && f.name != "description" && f.name != "icon") inert(ft, o, depth + 1);
        }
    };
    inert(t, 0, 0);
    // A missing mod's buff placeholder must never re-save or appear as a visible / death-surviving junk effect. One whose mod is
    // here and was refused holds the saved effect's place until the mod is right again: it saves, and ends on death as that did.
    if (d.section == KILN_GD_BUFFS) {
        auto set_u8 = [&](const char* field_name, uint8_t val) {
            if (const TField* f = t->field(field_name); f && f->offset + 1 <= n) rec[f->offset] = val;
        };
        set_u8("isSaved", d.keeps);
        set_u8("hideInUi", 1);
        set_u8("showAsTag", 0);
        set_u8("requiresSameGemForDisplay", 0);
        set_u8("hideDurationInUi", 1);
        const gjson kept = d.keeps ? d.body["placeholder"]["kept"] : gjson::object();
        if (!d.keeps) set_u8("despawnOnDeath", 1);
        else if (kept.contains("despawnOnDeath")) set_u8("despawnOnDeath", buff_capture::json_sets_bool_true(kept["despawnOnDeath"]));
        // RestoreOne selects a slot from this byte. A saved Debuff may be based on a Buff (or even Rested).
        // New records give the effective group. Older definitions may spell the enum by name or use a set operation.
        if (const auto group = kept.find("slot"); group != kept.end()) {
            const auto& slot = group->contains("set") ? (*group)["set"] : *group;
            const TField* field = t->field("slot");
            const TType* type = field && field->type() ? field->type()->resolved() : nullptr;
            if (type && type->en && type->size == 1) {
                for (const auto& [name, value] : type->en->values) {
                    if (value < 0 || value > UINT8_MAX) continue;
                    if (slot.is_string()) {
                        const auto& text = slot.get_ref<const std::string&>();
                        if (!std::equal(name.begin(), name.end(), text.begin(), text.end(),
                                        [](unsigned char a, unsigned char b) { return std::tolower(a) == std::tolower(b); })) continue;
                    } else if (!slot.is_number_integer() || slot != value) continue;
                    set_u8("slot", static_cast<uint8_t>(value));
                    break;
                }
            }
        }
        if (const TField* f = t->field("color"); f && f->offset + 4 <= n) std::memset(rec + f->offset, 0, 4);
    }
}

// Spare room at the end of a clone's resource, for the lists its rules add: inside its own block they are always in reach, wherever kiln.assets put it.
constexpr size_t kCloneRoom = 8192;

// A resource clone's bytes: the base resource copied, the clone's name appended as the BlobString `name_field`, then kCloneRoom.
bool build_bytes(const Def& d, const GEntry& base, const TType* type, const char* name_field, std::vector<uint8_t>* out,
                 std::string* err) {
    uint64_t size = 0;
    const uintptr_t src = res_data(base.guid, type->hash, &size);
    if (!src || size < type->size || size > (64u << 20)) {
        *err = "the base's resource is not readable";
        return false;
    }
    const size_t name_at = (static_cast<size_t>(size) + 7) & ~size_t(7);
    out->assign(name_at + d.name.size() + 8 + kCloneRoom, 0);
    if (!rd(src, out->data(), static_cast<size_t>(size))) {
        *err = "the base's resource is not readable";
        return false;
    }
    store_originals(src, static_cast<size_t>(size), out->data());  // what rules changed on the base is not the clone's (see apply_fields)
    if (d.section == KILN_GD_PERKS && !base.clone && kc::game_text_strip_originals)
        kc::game_text_strip_originals(kGameTextPerks, fnv1a(base.guid, 16), src, out->data(), static_cast<size_t>(size));
    std::memcpy(out->data() + name_at, d.name.data(), d.name.size());
    if (const TField* nf = type->field(name_field)) {
        const int32_t rel = static_cast<int32_t>(name_at - nf->offset);
        const uint32_t len = static_cast<uint32_t>(d.name.size());
        std::memcpy(out->data() + nf->offset, &rel, 4);
        std::memcpy(out->data() + nf->offset + 4, &len, 4);
    }
    return true;
}

// The definition of the clone a definition is based on; nullptr when its base is the game's.
const Def* clone_base(const Def& d) {
    const GEntry* base = greg(d.section).lookup(d.base);
    if (!base || !base->clone) return nullptr;
    for (const Def& x : g_defs)
        if (&x != &d && x.section == d.section && std::memcmp(x.guid, base->guid, 16) == 0) return &x;
    return nullptr;
}

uint32_t sub_id_of(const uint8_t g[16], int k);

// ---- "addEvents": events copied into a sequence clone -----------------------------------------------------------
// A sequence resource is a list of sub-sequences (72 B), each with a list of events: 12-byte variants {type hash, offset from
// that word, size}, in time order (the game's walker stops at the first event past its window, docs/re/gamedata.md section 3).
// An added event is a deep copy of one from the same or another sequence (every list, string and reference with it), put into
// the list by its time. Nothing the game has names an event by its place in the list: loops and scopes are spans of time, a
// follow-up and an attack's collider name their event by its "eventGuid".
struct EventSpec {
    std::string from;  // a sub-sequence: its name, a sequence's GUID, "<guid>#k" or "item:<name>"; empty: the clone's base
    std::string kind;  // "SpawnImpact" or "keen::actor::SpawnImpact"
    uint32_t nth = 0;  // which of that kind, from 0
    uint32_t into = 0;  // the clone's sub-sequence
    double time = -1;  // seconds; below 0: the copied event's own
    bool extend = false;
    gjson fields = gjson::object();
};

// The definition's "addEvents" as specs; false + *why for a malformed list.
bool parse_add_events(const gjson& list, std::vector<EventSpec>* out, std::string* why) {
    out->clear();
    const auto fail = [&](size_t i, const std::string& what) {
        *why = "\"addEvents\"[" + std::to_string(i) + "]: " + what;
        return false;
    };
    if (!list.is_array()) return *why = "\"addEvents\" must be a list of {\"event\": \"<Type>\", ...}", false;
    for (size_t i = 0; i < list.size(); ++i) {
        const gjson& j = list[i];
        if (!j.is_object()) return fail(i, "an object {\"event\": \"<Type>\", ...}");
        EventSpec e;
        for (auto& [key, v] : j.items()) {
            if (key == "comment") continue;
            if (key == "from") {
                if (!v.is_string() || v.get<std::string>().empty()) return fail(i, "\"from\" is a sequence's name or GUID");
                e.from = v.get<std::string>();
            } else if (key == "event") {
                if (!v.is_string()) return fail(i, "\"event\" is an event type, with which of that type (\"SpawnImpact#1\")");
                std::string s = v.get<std::string>();
                if (const size_t at = s.rfind('#'); at != std::string::npos) {
                    const std::string n = s.substr(at + 1);
                    if (n.empty() || n.size() > 6 || !std::all_of(n.begin(), n.end(), [](char c) { return c >= '0' && c <= '9'; }))
                        return fail(i, "\"event\": the number after # counts from 0");
                    e.nth = static_cast<uint32_t>(std::stoul(n));
                    s.resize(at);
                }
                if (s.empty()) return fail(i, "\"event\": an event type is required");
                e.kind = s;
            } else if (key == "time") {
                if (!v.is_number() || !(v.get<double>() >= 0) || v.get<double>() > 1e6) return fail(i, "\"time\" is in seconds, 0 or more");
                e.time = v.get<double>();
            } else if (key == "subSequence") {
                if (!v.is_number_integer() || v.get<int64_t>() < 0 || v.get<int64_t>() > 63) return fail(i, "\"subSequence\" counts the clone's sub-sequences from 0");
                e.into = static_cast<uint32_t>(v.get<int64_t>());
            } else if (key == "extend") {
                if (!v.is_boolean()) return fail(i, "\"extend\" is true or false");
                e.extend = v.get<bool>();
            } else if (key == "fields") {
                if (!v.is_object()) return fail(i, "\"fields\": an object of paths inside the event");
                for (auto& [path, value] : v.items()) {
                    if (path.empty() || path[0] == '@') return fail(i, "\"fields\": an object of paths inside the event");
                    if (lower(path.substr(0, path.find('.'))) == "time") return fail(i, "give the time as the entry's own \"time\", not in \"fields\"");
                }
                e.fields = v;
            } else {
                return fail(i, "unknown key \"" + key + "\" (from, event, time, subSequence, extend, fields)");
            }
        }
        if (e.kind.empty()) return fail(i, "\"event\": an event type is required");
        out->push_back(std::move(e));
    }
    return true;
}

// What of a definition's "addEvents" goes into the bytes (all but the fields, which are layers): empty when it has none.
std::string added_shape_of(const gjson& body) {
    const auto f = body.find("addEvents");
    if (f == body.end()) return {};
    std::vector<EventSpec> specs;
    std::string why, out;
    if (!parse_add_events(*f, &specs, &why)) return f->dump();
    for (const EventSpec& e : specs)
        out += e.from + "|" + e.kind + "#" + std::to_string(e.nth) + "|" + std::to_string(e.into) + "|" + std::to_string(e.time) +
               (e.extend ? "|x;" : "|;");
    return out;
}

std::string kind_brief(uint32_t type) {
    const TType* t = type_hash(type);
    return t ? t->brief : "?";
}
bool is_kind(uint32_t type, const std::string& kind) {
    const TType* t = type_hash(type);
    return t && lower(kind.find("::") != std::string::npos ? t->name : t->brief) == lower(kind);  // as a path's [Type#k]
}
// ---- the added events in a world: their fields, and the clone's own paths ----------------------------------------
// The events of a sub-sequence: {type, where the data is}. In the order the game has them now or, `built`, in the one its bytes were
// made with, before a rule moved any in time.
std::vector<std::pair<uint32_t, uintptr_t>> live_events(const TType* sub, uintptr_t at, bool built = false) {
    std::vector<std::pair<uint32_t, uintptr_t>> out;
    const TField* ev = sub ? sub->field("events") : nullptr;
    uint8_t h[8] = {};
    if (!ev || !rd(at + ev->offset, h, 8)) return out;
    if (built) store_originals(at + ev->offset, 8, h);
    int32_t list = 0;
    uint32_t n = 0;
    std::memcpy(&list, h, 4), std::memcpy(&n, h + 4, 4);
    if (!list || n > 100000) return out;
    for (uint32_t i = 0; i < n; ++i) {
        const uintptr_t el = at + ev->offset + static_cast<intptr_t>(list) + uintptr_t{i} * 12;
        uint32_t type = 0;
        int32_t rel = 0;
        if (!rd(el, &type, 4) || !rd(el + 4, &rel, 4)) return {};
        out.emplace_back(type, el + 4 + static_cast<intptr_t>(rel));
    }
    return out;
}
// Whether rules moved events of the sub-sequence at `at`: its list is a sorted copy then.
bool events_moved(const TType* sub, uintptr_t at) {
    const TField* ev = sub ? sub->field("events") : nullptr;
    uint8_t now[8] = {}, built[8] = {};
    if (!ev || !rd(at + ev->offset, now, 8)) return false;
    std::memcpy(built, now, 8);
    store_originals(at + ev->offset, 8, built);
    return std::memcmp(now, built, 8) != 0;
}

// A "fields" path into the events list: "events[<which>]<rest>", <which> one of "<n>", "<Type>", "<Type>#<n>", "*", "<Type>#*".
struct EventPath {
    std::string kind;  // empty: of any type
    bool all = false;
    uint32_t nth = 0;
    std::string rest;  // ".scale.x"
};
bool parse_event_path(const std::string& path, EventPath* out) {
    const size_t close = path.find(']');
    if (close == std::string::npos || lower(path.substr(0, 7)) != "events[") return false;
    const auto digits = [](const std::string& s) {
        return !s.empty() && s.size() <= 6 && std::all_of(s.begin(), s.end(), [](char c) { return c >= '0' && c <= '9'; });
    };
    const std::string which = path.substr(7, close - 7);
    const size_t hash = which.rfind('#');
    std::string nth;
    if (hash != std::string::npos) out->kind = which.substr(0, hash), nth = which.substr(hash + 1);
    else if (which == "*" || digits(which)) nth = which;
    else if (std::isalpha(static_cast<unsigned char>(which.c_str()[0])) && which.find('-') == std::string::npos) out->kind = which, nth = "0";
    if ((hash != std::string::npos && out->kind.empty()) || (nth != "*" && !digits(nth))) return false;  // the resolver says what is wrong
    out->all = nth == "*";
    if (!out->all) out->nth = static_cast<uint32_t>(std::stoul(nth));
    out->rest = path.substr(close + 1);
    return true;
}

// A path of `part`'s own "fields" into the events counts the ones part's base has, in the order they were built: an event part adds
// takes its values from its entry's "fields", and one a rule moved in time keeps its number. The paths that name the same events in
// `d`, the clone they are applied to (part itself, or a clone of it): one, or as many as "*" stands for.
std::vector<std::string> own_event_paths(const Def& d, const Def& part, const std::string& path, std::vector<std::string>* errs) {
    EventPath p;
    if (!parse_event_path(path, &p)) return {path};
    const GRegistry& S = greg(KILN_GD_SEQUENCES);
    const GEntry* theirs = S.get(sub_id_of(part.guid, 0));
    const GEntry* mine = S.get(sub_id_of(d.guid, 0));
    if (!theirs || !mine || !part.data || !d.data) return {path};
    std::set<size_t> added, named;  // by where the data is in the bytes: a clone of part has it at the same place
    if (part.own == part.data)
        for (const AddedEvent& a : part.added)
            if (a.into == 0) added.insert(a.payload);
    uint32_t n = 0;
    for (const auto& [type, at] : live_events(S.type, theirs->addr, true)) {
        const size_t off = static_cast<size_t>(at - part.data);
        if (added.count(off) || (!p.kind.empty() && !is_kind(type, p.kind))) continue;
        if (p.all || n == p.nth) named.insert(off);
        ++n;
    }
    if (named.empty()) {
        if (!p.all)
            errs->push_back("sequences " + part.name + "." + path + ": its base has " + std::to_string(n) + " " + (p.kind.empty() ? "event" : p.kind) +
                            (n == 1 ? "" : "s") + ", counted from 0 (an added event takes its values from its own \"fields\")");
        return {};
    }
    std::vector<std::string> out;
    uint32_t i = 0;
    for (const auto& [type, at] : live_events(S.type, mine->addr)) {
        if (!p.kind.empty() && !is_kind(type, p.kind)) continue;
        if (named.count(static_cast<size_t>(at - d.data)))
            out.push_back("events[" + (p.kind.empty() ? "" : p.kind + "#") + std::to_string(i) + "]" + p.rest);
        ++i;
    }
    return out.empty() ? std::vector<std::string>{path} : out;  // empty: another mod's bytes are served for d
}

// The "fields" of the events `part` added, on those events where they are in the clone `d` now. A redefinition's fields
// count when its list is the one the bytes were built from; else the fields it had then.
void apply_added_fields(Def& d, const Def& part, std::vector<std::string>* errs) {
    if (part.added.empty()) return;
    if (!d.data || !part.data || d.own != d.data) {
        errs->push_back("another mod's override is served for " + d.name + ": the fields of its added events are left out");
        return;
    }
    std::vector<EventSpec> now;
    std::string why;
    const auto f = part.body.find("addEvents");
    const bool same = f != part.body.end() && added_shape_of(part.body) == part.added_shape && parse_add_events(*f, &now, &why);
    const GRegistry& S = greg(KILN_GD_SEQUENCES);
    for (const AddedEvent& a : part.added) {
        const gjson& fields = same && a.spec < now.size() ? now[a.spec].fields : a.fields;
        if (fields.empty()) continue;
        const uint32_t id = sub_id_of(d.guid, static_cast<int>(a.into));
        const GEntry* sub = S.get(id);
        const TType* vt = type_hash(a.type);
        size_t k = 0;
        bool found = false;
        if (sub && vt)
            for (const auto& [type, at] : live_events(S.type, sub->addr)) {
                if (static_cast<size_t>(at - d.data) == a.payload) {
                    found = true;
                    break;
                }
                if (type == a.type) ++k;
            }
        if (!found) {
            errs->push_back("\"addEvents\"[" + std::to_string(a.spec) + "]: the added event is not in " + d.name + "'s list any more");
            continue;
        }
        const std::string at = "events[" + vt->brief + "#" + std::to_string(k) + "].";
        const size_t said = errs->size();
        for (auto& [path, v] : fields.items())
            if (apply_value(g_defs_owner, 1, d.section, *sub, at + path, v, "definition " + d.name, errs))
                g_defs_layered.insert((uint64_t(d.section) << 32) | id), d.layered_subs.insert(a.into);
        for (size_t i = said; i < errs->size(); ++i) (*errs)[i] += " (\"addEvents\"[" + std::to_string(a.spec) + "])";
    }
}

void apply_fields(Def& d, const GEntry& e) {
    PhaseTimer pt(PH_GD_FIELDS);
    // Compare the effective fields, including ancestors, before removing any layer. Identical live redefinitions otherwise
    // restore the base in one flush and apply the same values in another: that dirties the export every time despite no change.
    // dress() has already disarmed a missing buff. Neither its base's layers nor its own may reactivate it.
    std::vector<const Def*> chain;
    if (d.section != KILN_GD_BUFFS || !d.placeholder) chain.push_back(&d);
    while (!chain.empty() && chain.size() < 16)
        if (const Def* b = clone_base(*chain.back())) chain.push_back(b);
        else break;
    gjson inputs = gjson::array();
    for (const Def* part : chain) {
        inputs.push_back(part->fields);
        if (const auto f = part->body.find("addEvents"); f != part->body.end()) inputs.push_back(*f);
    }
    const uint64_t failures = store_failed_flush_revision();
    const uint64_t key = (uint64_t(d.section) << 32) | e.id;
    // the clone's entries the definitions wrote to: sub-sequence 0, and those whose added events have fields
    std::set<uint32_t> ids{e.id};
    for (uint32_t sub : d.layered_subs) ids.insert(sub_id_of(d.guid, static_cast<int>(sub)));
    bool layered = false;
    for (uint32_t id : ids) layered = layered || g_defs_layered.count((uint64_t(d.section) << 32) | id);
    // "addEvents" that changed after the bytes were built, and what building them said: not a refused field
    const auto notes = [&] {
        if (!d.room_note.empty()) d.warnings.push_back(d.room_note);
        d.warnings.insert(d.warnings.end(), d.added_notes.begin(), d.added_notes.end());
        if (d.section == KILN_GD_SEQUENCES && added_shape_of(d.body) != d.added_shape) {
            d.warnings.push_back("\"addEvents\" changed after this sequence was built: the new list is in the game from the next start");
            // a joined player's too: the server's list can be another one than the last server's
            if (!std::exchange(d.shape_told, true)) LOGW("gamedata: clone %s: %s", d.name.c_str(), d.warnings.back().c_str());
        }
    };
    if (layered && d.applied_addr == e.addr && d.applied_failures == failures && d.applied_mod == d.mod &&
        same_definition_json(d.applied_fields, inputs)) {
        d.warnings = d.parse_notes;
        notes();
        return;
    }
    // A redefinition: the old definition's layers come off first (an entry the definitions never wrote to in this world has none).
    if (layered) {
        std::vector<uintptr_t> mine;
        store_for_each([&](uintptr_t a, const Slot& s) {
            if (s.kind == GD_KIND_BASE + d.section && ids.count(s.id))
                for (const Layer& l : s.layers)
                    if (l.owner == g_defs_owner) mine.push_back(a);
        });
        for (uintptr_t a : mine) {
            store_drop(g_defs_owner, a);
            forget_added(g_defs_owner, a);
        }
        // Before the rules resolve: they must see the clone without the old definition. A config it added is still in memory until the flush; a rule would change that element, and the flush would then take it away.
        std::string flushed;
        store_flush(&flushed);
    }
    // A clone of a clone takes what the definitions before it say, oldest first, then its own.
    std::vector<std::string> errs;
    const LayerModScope as_mod(d.mod);  // the definitions' owner is shared: these layers are d's mod's
    const DefiningMod defining(d.mod);
    // a sequence whose list is not the one its base had: its "fields" count the base's events (own_event_paths)
    bool recount = false;
    if (d.section == KILN_GD_SEQUENCES) {
        recount = events_moved(greg(d.section).type, e.addr);
        for (const Def* part : chain) recount = recount || !part->added.empty();
    }
    const auto put_field = [&](const Def& part, const std::string& path, const gjson& v) {
        const auto one = [&](const std::string& at) {
            if (apply_value(g_defs_owner, 1, d.section, e, at, v, "definition " + d.name, &errs)) g_defs_layered.insert(key);
        };
        if (!recount) return one(path);
        for (const std::string& at : own_event_paths(d, part, path, &errs)) {
            const size_t said = errs.size();
            one(at);
            if (at != path)
                for (size_t i = said; i < errs.size(); ++i) errs[i] += " (\"" + path + "\" in the definition)";
        }
    };
    for (auto c = chain.rbegin(); c != chain.rend(); ++c) {
        forget_named_ids(g_defs_owner);  // an id a definition before this one names gives way to this one's reference
        for (auto& [path, v] : (*c)->fields.items()) {
            if (path.empty() || path[0] == '@') continue;
            if (recount && lower(path) == "events" && v.is_object() && !v.contains("mul") && !v.contains("set") && !v.contains("reset")) {
                for (auto& [k, x] : v.items())  // {"events": {"[SpawnImpact#1]": {...}}}, as apply_value takes it
                    if (!k.empty() && k[0] != '@') put_field(**c, path + (k[0] == '[' ? "" : ".") + k, x);
                continue;
            }
            put_field(**c, path, v);
        }
        if (d.section == KILN_GD_SEQUENCES) apply_added_fields(d, **c, &errs);
    }
    d.applied_fields = errs.empty() ? std::move(inputs) : gjson{};
    d.applied_addr = e.addr;
    d.applied_mod = d.mod;
    d.applied_failures = failures;  // read before writing: a refused flush during or after this apply invalidates it
    d.applied_reg_gen = g_clone_reg_gen;
    d.warnings = std::move(errs);
    for (const std::string& w : d.warnings) LOGW("gamedata: clone %s: %s", d.name.c_str(), w.c_str());
    d.warnings.insert(d.warnings.end(), d.parse_notes.begin(), d.parse_notes.end());
    notes();
}

// Template places a stand-in never takes: mods that define templates only after the world is read (on a timer, in a
// WorldLoadedEvent handler, in a reloaded pack) still find room. The game's own table has about 550 free places.
constexpr uint64_t kStandInReserve = 64;
static_assert(kStandInReserve <= template_room::kSpare, "stand-ins that find no place must bring the larger table at the next load");

// Tells RegisterTemplateInfo's detour (ground_start.h) what the definition says now. Only for a clone whose resource Kiln serves:
// a definition may name a game template's GUID, which register_template refuses only once a world is there, and a mark made before
// that would change the game's own creature. The mark outlives the mod, as the clone does: the next world registers it by itself.
void note_ground_start(const Def& d) {
    if (d.section == KILN_GD_TEMPLATES && d.data) ground_start::mark(d.guid, d.starts_on_ground && !d.placeholder);
}

// Why the world's template table takes no new template; empty: it takes one, or `guid` is in it already (a clone the game's
// own loop registered into this world, gamedata_template_room.h), or the table cannot be read (has_template_room says that).
// `keep`: the last places this template leaves free.
std::string table_full(uintptr_t world, const uint8_t* guid, uint64_t keep = 0) {
    uintptr_t storage = 0;
    uint64_t count = 0, cap = 0;
    if (!rdv(world + static_cast<uintptr_t>(g_storage), storage) || !storage || !rdv(storage + g_tarr + g_tcount, count) ||
        !rdv(storage + g_tarr + g_tcap, cap) || count + 1 + keep <= cap)
        return {};
    const auto holds = template_room::bridge().holds.load(std::memory_order_acquire);
    if (holds && holds(storage, guid)) return {};
    const auto reason = template_room::bridge().full_reason.load(std::memory_order_acquire);
    return "the world's template table is full (" + std::to_string(count) + " of " + std::to_string(cap) + ")" +
           (keep ? "; its last " + std::to_string(keep) + " places are kept for mods that are loaded" : "") +
           (g_creature_users ? g_creature_users(world, KILN_GD_TEMPLATES) : std::string()) + (reason ? reason(storage) : std::string());
}

// The last places a definition leaves free (a joined client takes every stand-in its server has: the server kept the room).
uint64_t places_kept(bool placeholder, KilnOwner owner) {
    return placeholder && owner_label(owner) != "server sync" ? kStandInReserve : 0;
}

// d can't be made: the reason goes into its state and, when it is a new one, into the log. A mod that defines in OnLoad hears nothing
// back (no world is there yet), so the log is where its author looks.
void refuse(Def& d, std::string why) {
    if (d.problem != why || d.state == "waiting") LOGW("gamedata: clone %s is not made: %s", d.name.c_str(), why.c_str());
    d.state = "error", d.problem = std::move(why);
}

// Whether the world's template table has a place for the clone. false + d.state "error" when it has not.
bool has_template_room(Def& d, uintptr_t world, uintptr_t* storage, uint64_t* cap) {
    if (!rdv(world + static_cast<uintptr_t>(g_storage), *storage) || !*storage || !rdv(*storage + g_tarr + g_tcap, *cap)) {
        refuse(d, "the world's template storage is not readable");
        return false;
    }
    if (std::string full = table_full(world, d.guid, places_kept(d.placeholder, d.owner)); !full.empty()) {
        refuse(d, std::move(full));
        return false;
    }
    return true;
}

// The clone's TemplateInfo in one world (its own thread). false + d.state "error" when it cannot be added.
bool ensure_info(Def& d, uintptr_t world, const std::string& base_name) {
    if (!d.worlds.count(world)) {
        uintptr_t storage = 0;
        uint64_t cap = 0;
        const uintptr_t holder = world + static_cast<uintptr_t>(g_storage);
        if (!has_template_room(d, world, &storage, &cap)) return false;
        std::string span_err;
        if (!span_arena::prepare_for_runtime_clone(holder, d.data, &span_err)) {
            refuse(d, span_err.empty() ? "the world's template span arena is full" : std::move(span_err));
            return false;
        }
        uintptr_t info = 0;
        {
            PhaseTimer rt(PH_GAME_REGISTER);
            info = call_register(holder, reinterpret_cast<const void*>(d.data), d.guid);
        }
        if (!info) {
            refuse(d, "the game did not register the template (RegisterTemplateInfo returned nothing)");
            return false;
        }
        // The detour did this already (AlreadyApplied), unless its hook is not in: the clone then gets it here at least.
        bool grounded = false;
        if (d.starts_on_ground && !d.placeholder) {
            const auto o = ground_start::after_register(holder, info);
            grounded = o == ground_start::Outcome::Applied || o == ground_start::Outcome::AlreadyApplied;
        }
        uint64_t after = 0;
        rdv(storage + g_tarr + g_tcount, after);
        d.worlds.insert(world);
        g_template_gen.fetch_add(1, std::memory_order_relaxed);
        LOGI("gamedata: template %s (%s, clone of %s) registered in the %s world: TemplateInfo %p, %llu of %llu template infos%s",
             d.name.c_str(), guid_text(d.guid).c_str(), base_name.c_str(), wname(world),
             reinterpret_cast<void*>(info), static_cast<unsigned long long>(after), static_cast<unsigned long long>(cap),
             grounded ? ", starts on the ground" : "");
    }
    return true;
}

// ---- the game's id maps (engine HashMap u32 -> u64: ActionSequenceRegistry, PerkRegistry) ----
// Kiln finds a registry's map without a fixed offset: the HashMap in the registry object whose entries are exactly the
// resources' data (FNV-1a(GUID) -> resource), and checks that before it inserts anything (docs/re/gamedata.md 5).
struct IdMap {
    uintptr_t world = 0, map = 0;
};
std::vector<IdMap> g_seq_maps, g_perk_maps;

struct MapView {
    uint64_t cap = 0;
    uint32_t count = 0;
    uint64_t* bits = nullptr;
    uint32_t* keys = nullptr;
    uint64_t* values = nullptr;
};
bool map_view(uintptr_t map, MapView* m) {
    uintptr_t b = 0, k = 0, v = 0;
    if (!rdv(map + E.hm_cap, m->cap) || !rdv(map + E.hm_count, m->count) || !rdv(map + E.hm_bits, b) ||
        !rdv(map + E.hm_keys, k) || !rdv(map + E.hm_values, v))
        return false;
    m->bits = reinterpret_cast<uint64_t*>(b), m->keys = reinterpret_cast<uint32_t*>(k), m->values = reinterpret_cast<uint64_t*>(v);
    return m->cap && (m->cap & (m->cap - 1)) == 0 && m->cap <= (1ull << 24) && m->count <= m->cap && b && k && v;
}
// The bytes map_view reads from a candidate header: where its farthest field ends, from the build's content/hmap.* captures
// (the u32 count at +0x54 on every build so far: 0x58). Since 0.2.0-dev.32.16 the id-map scan's candidate size; 0: a field
// before the header's start, nothing to scan.
uintptr_t map_header_extent() {
    const MapView m;
    const int64_t fields[][2] = {{E.hm_cap, sizeof m.cap}, {E.hm_count, sizeof m.count}, {E.hm_bits, sizeof m.bits},
                                 {E.hm_keys, sizeof m.keys}, {E.hm_values, sizeof m.values}};
    int64_t end = 0;
    for (const auto& f : fields) {
        if (f[0] < 0) return 0;
        end = std::max(end, f[0] + f[1]);
    }
    return static_cast<uintptr_t>(end);
}
// Inserts (or replaces the value of) key; refuses beyond half the capacity (the game's own load factor).
// Return values: 1 updated/inserted/unchanged, 2 existing different value with !replace, 0 full, -1 write faulted.
KC_NOINLINE int map_put_guarded(uintptr_t map, const MapView& m, uint32_t key, uint64_t value, bool replace) {
    __try {
        uint64_t i = key & (m.cap - 1);
        for (uint64_t n = 0; n < m.cap; ++n) {
            if (!((m.bits[i >> 6] >> (i & 63)) & 1)) break;
            if (m.keys[i] == key) {
                if (!replace) return m.values[i] == value ? 1 : 2;
                reinterpret_cast<volatile uint64_t*>(m.values)[i] = value;
                return 1;
            }
            i = i + 1 < m.cap ? i + 1 : 0;
        }
        if (static_cast<uint64_t>(m.count) + 1 > m.cap / 2) return 0;
        // value, key, then the bit and the count (a reader sees the slot only when it is complete)
        reinterpret_cast<volatile uint64_t*>(m.values)[i] = value;
        m.keys[i] = key;
        _InterlockedOr64(reinterpret_cast<volatile long long*>(&m.bits[i >> 6]), static_cast<long long>(1ull << (i & 63)));
        *reinterpret_cast<volatile uint32_t*>(map + E.hm_count) = m.count + 1;
        return 1;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}

// The value the map holds under key, or 0.
KC_NOINLINE uint64_t map_get_guarded(const MapView& m, uint32_t key) {
    __try {
        uint64_t i = key & (m.cap - 1);
        for (uint64_t n = 0; n < m.cap; ++n) {
            if (!((m.bits[i >> 6] >> (i & 63)) & 1)) break;
            if (m.keys[i] == key) return m.values[i];
            i = i + 1 < m.cap ? i + 1 : 0;
        }
        return 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}

bool map_put(uintptr_t map, uint32_t key, uint64_t value, const char* what, std::string* err, bool replace = true) {
    MapView m;
    if (!map_view(map, &m)) {
        *err = std::string("the ") + what + "'s map is not readable";
        return false;
    }
    const int r = map_put_guarded(map, m, key, value, replace);
    if (r == 1) return true;
    if (r == 2) {
        *err = std::string("an existing entry has this id in the ") + what;
        return false;
    }
    *err = std::string(r == 0 ? "the " : "writing the ") + what + (r == 0 ? " is full" : " faulted");
    return false;
}

uintptr_t id_map_of(std::vector<IdMap>& cache, uintptr_t world, const char* singleton, const char* what,
                    const std::unordered_map<uint32_t, uintptr_t>& want, std::string* err) {
    for (const IdMap& x : cache)
        if (x.world == world) return x.map;
    const uintptr_t reg = g_api->singleton(world, KilnStr{singleton, std::strlen(singleton)});
    if (!reg) {
        *err = std::string("no ") + singleton + " in this world";
        return 0;
    }
    std::vector<uint32_t> keys;
    std::vector<uint64_t> vals;
    const uintptr_t extent = map_header_extent();
    for (uintptr_t off = 0; extent && off + extent <= 0x400; off += 8) {
        // a candidate header's arrays must be readable at both ends before map_read walks them: clang-cl's __try does
        // not cover plain loads (only calls), so a junk pointer would fault the tick (rd() copies through a call)
        MapView m;
        if (!map_view(reg + off, &m) || m.count < want.size() / 2) continue;
        uint64_t probe = 0;
        const uintptr_t b = reinterpret_cast<uintptr_t>(m.bits), k = reinterpret_cast<uintptr_t>(m.keys), v = reinterpret_cast<uintptr_t>(m.values);
        if (!rd(b, &probe, 8) || !rd(b + ((m.cap + 63) / 64 - 1) * 8, &probe, 8) || !rd(k, &probe, 4) || !rd(k + (m.cap - 1) * 4, &probe, 4) ||
            !rd(v, &probe, 8) || !rd(v + (m.cap - 1) * 8, &probe, 8))
            continue;
        if (!map_read(reg + off, &keys, &vals) || keys.size() < want.size() / 2 || keys.empty()) continue;
        size_t match = 0;
        for (size_t i = 0; i < keys.size(); ++i)
            if (auto it = want.find(keys[i]); it != want.end() && it->second == vals[i]) ++match;
        if (match * 10 >= keys.size() * 9) {  // at least 90 % are exactly the resources
            cache.push_back(IdMap{world, reg + off});
            LOGI("gamedata: the %s world's %s: id map at +0x%llx, %zu entries (%zu checked against the resources)", wname(world),
                 what, static_cast<unsigned long long>(off), keys.size(), match);
            return reg + off;
        }
    }
    *err = std::string("the ") + what + "'s id map was not found (its entries did not match the resources)";
    return 0;
}

// ---- sequences: the world's ActionSequenceRegistry (docs/re/gamedata.md section 5) ----
uintptr_t seq_map_of(uintptr_t world, std::string* err) {
    for (const IdMap& x : g_seq_maps)
        if (x.world == world) return x.map;
    const GRegistry& S = greg(KILN_GD_SEQUENCES);
    const TType* st = type_named("keen::actor::ActorSequenceResource");
    if (!st) {
        *err = "keen::actor::ActorSequenceResource is not in the reflection";
        return 0;
    }
    std::unordered_map<uint32_t, uintptr_t> want;  // FNV(guid) -> resource data
    for (const GEntry& e : S.entries)
        if (e.sub == 0 && !e.clone) want.emplace(fnv1a(e.guid, 16), res_data(e.guid, st->hash));
    return id_map_of(g_seq_maps, world, "ActionSequenceRegistry", "sequence registry", want, err);
}

// A clone's id in the game's registries is a 32-bit hash of its GUID, so two GUIDs can have the same one, and a registry holds
// one of them. The refusal names both: d, and the holder by Kiln's definition of it or the store's entry.
std::string id_taken(const Def& d, const uint8_t holder[16]) {
    std::string name;
    for (const Def& x : g_defs)
        if (name.empty() && x.section == d.section && !std::memcmp(x.guid, holder, 16)) name = x.name;
    if (d.section == KILN_GD_SEQUENCES)
        for (const auto& [key, x] : g_animation_sequences)
            if (name.empty() && !std::memcmp(x.guid, holder, 16)) name = x.name;
    for (const GEntry& e : greg(d.section).entries)
        if (name.empty() && !std::memcmp(e.guid, holder, 16)) name = e.name;
    char id[11];
    std::snprintf(id, sizeof id, "0x%08x", fnv1a(d.guid, 16));
    const std::string what = d.section == KILN_GD_PERKS ? "perk " : "sequence ";
    return "the id " + std::string(id) + " of " + what + d.name + " (" + guid_text(d.guid) + ") is already " + what +
           (name.empty() ? std::string("?") : name) + "'s (" + guid_text(holder) +
           "): an id is a hash of the GUID, so one of the two needs another GUID";
}
// The map holds another sequence's resource under d's id: a put would replace it, the game's or a mod's. An earlier resource
// of d's own GUID (the sequence defined again) is d's to replace, also another mod's override that was served for it and names
// another GUID inside, and so is one that cannot be read: nothing says it is another's. *holder: the other GUID.
bool sequence_id_held(uintptr_t map, const Def& d, uint8_t holder[16]) {
    MapView m;
    if (!map_view(map, &m)) return false;  // map_put says so
    const uint64_t held = map_get_guarded(m, fnv1a(d.guid, 16));
    if (!held || held == d.data || d.was.count(held)) return false;
    const TType* st = type_named("keen::actor::ActorSequenceResource");
    const TField* rf = st ? st->field("resourceId") : nullptr;
    return rd(held + (rf ? rf->offset : 0), holder, 16) && std::memcmp(holder, d.guid, 16) != 0;
}
// The same clash in Kiln's store or among the mods' animations, seen before anything is made for d: why d cannot be made.
// Empty: the id is d's or free.
std::string store_clash(const Def& d, const GRegistry& R) {
    const uint32_t id = fnv1a(d.guid, 16);
    if (const GEntry* e = R.get(id); e && std::memcmp(e->guid, d.guid, 16)) return id_taken(d, e->guid);
    if (d.section == KILN_GD_SEQUENCES)
        if (const auto a = g_animation_sequences.find(id); a != g_animation_sequences.end() && std::memcmp(a->second.guid, d.guid, 16))
            return id_taken(d, a->second.guid);
    return {};
}
// d is refused for it, said once. True: refused.
bool refuse_clash(Def& d, const GRegistry& R) {
    std::string taken = store_clash(d, R);
    if (taken.empty()) return false;
    refuse(d, std::move(taken));
    return true;
}
// The sequence room ("id map room" below): room for `need` more ids in `world`'s sequence map. false: *err says why, and
// *wait that only the moment is wrong (not Kiln's Pre of that world: clones_tick tries again).
bool seq_map_room(uintptr_t world, uintptr_t map, uint64_t need, std::string* err, bool* wait);
std::atomic<uint32_t> g_seq_wait{0};  // 1: a sequence went "waiting" for a quiet point since the last retry (the cheap check of every Pre)

// How many ids this world's map may still be asked for: every sequence definition and animation not in it yet (one growth
// for a whole batch).
uint64_t seq_need(uintptr_t world) {
    uint64_t n = 0;
    for (const Def& x : g_defs)
        if (x.section == KILN_GD_SEQUENCES && !x.orphan && !x.worlds.count(world)) ++n;
    for (const auto& [id, x] : g_animation_sequences) n += x.worlds.count(world) ? 0 : 1;
    return std::max<uint64_t>(n, 1);
}

// true: d is in `world`'s sequence map. false: it is not, and d.state says which way: "waiting" (the map grows at the world's
// next step and d is tried again then) or "error" (retried later while the failure is not a permanent one).
bool ensure_seq(Def& d, uintptr_t world, bool replace = true) {
    if (d.worlds.count(world)) return true;
    auto& outcome = d.sequence_failures[world];
    if (outcome.permanent) return false;
    std::string err;
    const uintptr_t map = seq_map_of(world, &err);
    uint8_t holder[16] = {};
    const bool taken = map && sequence_id_held(map, d, holder);
    if (taken) err = id_taken(d, holder);
    bool put = map && !taken && map_put(map, fnv1a(d.guid, 16), d.data, "sequence registry", &err, replace);
    bool full = false;  // no room, and none can be made
    if (!put && !taken && err == "the sequence registry is full") {
        // make room for every sequence this world is still to register, then once more
        bool wait = false;
        std::string why;
        if (seq_map_room(world, map, seq_need(world), &why, &wait)) {
            put = map_put(map, fnv1a(d.guid, 16), d.data, "sequence registry", &err, replace);
        } else if (wait) {
            d.sequence_failures.erase(world);  // not a failure: "pending" in the listing, and no retry is spent
            d.state = "waiting", d.problem = std::string(wname(world)) + " world: " + why;
            g_seq_wait.store(1, std::memory_order_relaxed);
            return false;
        } else {
            err = why, full = true;
        }
    }
    if (!put) {
        const std::string users = full && g_creature_users ? g_creature_users(world, KILN_GD_SEQUENCES) : std::string();
        // one line per world and reason (refuse() compares with the last world's)
        if (outcome.reason != err) LOGW("gamedata: sequence %s in %s world: %s%s", d.name.c_str(), wname(world), err.c_str(), users.c_str());
        outcome.reason = err;
        // A full map that cannot grow stays full; a taken id stays taken; a missing reflected type cannot appear in this
        // session. Discovery/read failures can recover while a world's registries load. Bound those retries too.
        outcome.permanent = taken || full || err.find("not in the reflection") != std::string::npos || ++outcome.attempts >= 20;
        d.state = "error", d.problem = std::string(wname(world)) + " world: " + err + users;
        return false;
    }
    d.sequence_failures.erase(world);
    d.worlds.insert(world);
    if (replace)
        LOGI("gamedata: sequence %s (%s, clone of %s) registered in the %s world's sequence registry", d.name.c_str(),
             guid_text(d.guid).c_str(), d.base.c_str(), wname(world));
    else
        LOGI("gamedata: generated sequence %s registered in the %s world's sequence registry", d.name.c_str(), wname(world));
    return true;
}

uint32_t sub_id_of(const uint8_t g[16], int k) {
    return k == 0 ? fnv1a(g, 16) : fnv1a(g, 16) ^ (static_cast<uint32_t>(k) * 0x9E3779B1u);
}

KilnResult put_new(const KilnAssetsApi* A, const KilnAssetKey* key, const std::vector<uint8_t>& bytes) {
    PhaseTimer pt(PH_ASSET_PUT);
    return A->resource_put(g_owner, key, bytes.data(), bytes.size(), KILN_ASSET_PUT_NEW);
}

// Equal bytes can belong to another mod. Only our copy has spare room we may give out.
bool serves_clone(const KilnAssetsApi* A, const KilnAssetKey* key, const Def& d, const uint8_t* original = nullptr) {
    const auto* t = g_api && g_api->service ? static_cast<const KilnAssetsInternalApi*>(
        g_api->service(KilnStr{KILN_ASSETS_INTERNAL_SERVICE, sizeof(KILN_ASSETS_INTERNAL_SERVICE) - 1}, KILN_ASSETS_INTERNAL_VERSION)) : nullptr;
    if (!t || t->header.size < offsetof(KilnAssetsInternalApi, serves) + sizeof(void*) || !t->serves)
        return original && std::memcmp(reinterpret_cast<const void*>(d.data), original, d.own_size) == 0;
    if (!t->serves(g_owner, key)) return false;
    // serves can retire a covering layer. Check that this is still the same block.
    const void* p = nullptr;
    size_t n = 0;
    return A->resource_data(key, &p, &n) == KILN_OK && reinterpret_cast<uintptr_t>(p) == d.data && n == d.own_size;
}

// Puts a clone's resource; d.data is what the game gets for it. That is another mod's override when one waited for this key, and only
// a block of our own ends in kCloneRoom and is ours to write again (d.own).
bool put_clone(const KilnAssetsApi* A, const KilnAssetKey* key, const std::vector<uint8_t>& bytes, Def& d) {
    const void* p = nullptr;
    size_t n = 0;
    if (put_new(A, key, bytes) != KILN_OK || A->resource_data(key, &p, &n) != KILN_OK || !p) return false;
    d.data = reinterpret_cast<uintptr_t>(p);
    d.own_size = bytes.size();
    if (n == d.own_size && n >= kCloneRoom && serves_clone(A, key, d, bytes.data())) {
        d.own = d.data;
        near_alloc_add(d.data + n - kCloneRoom, kCloneRoom);
    }
    return true;
}

// A clone of an earlier world, in the world that begins: kiln.assets may serve other bytes for it by now (another mod's override came,
// changed or went between the worlds). The game's registries must get the bytes the registry entry and the rules have. A world that
// was given the earlier ones (a hosted client's step between two turns of clones_world_ready) is given these at its next try.
void follow_served(Def& d, uintptr_t now) {
    if (!now || now == d.data) return;
    if (d.data) d.was.insert(d.data);
    d.data = now;
    d.worlds.clear();
}

bool assets_ok(const KilnAssetsApi* A) {
    return A && A->header.size >= offsetof(KilnAssetsApi, resource_data) + sizeof(void*) && A->resource_data;
}

// "base": "item:<name>": the sequence that item casts (its first, sequences[0].sequence). A spell like a game channel spell
// with a delivery of Kiln's clones that spell's own cast and re-points its spawn events (32.37, Kiln.Blocks DefineSpell).
// *ready: the item is there, so a failure won't change with time.
const GEntry* sequence_of_item(const std::string& item, bool* ready, std::string* err) {
    const Entry* e = reg(KILN_CONTENT_ITEMS).lookup(item);
    const GRegistry& I = greg(KILN_GD_ITEMS);
    if (!e) {
        *err = no_named("item", item);  // b-332 (game_build.h)
        return nullptr;
    }
    *ready = true;
    if (!I.type) {
        *err = "item configurations are not available on this build";
        return nullptr;
    }
    std::vector<Resolved> at;
    std::string why;
    if (!resolve(Root::Plain, Node{I.type, e->addr}, "sequences[0].sequence", &at, &why) || at.size() != 1) {
        *err = "the item " + item + " casts no sequence" + (why.empty() ? "" : " (" + why + ")");
        return nullptr;
    }
    uint8_t g[16] = {};
    if (!rd(at[0].node.addr, g, 16)) {
        *err = "the item " + item + " is not readable";
        return nullptr;
    }
    const GEntry* s = greg(KILN_GD_SEQUENCES).get(fnv1a(g, 16));
    if (!s) *err = "the item " + item + " casts the sequence " + guid_text(g) + ", which is not in the sequence registry";
    return s;
}

KilnResult KILN_CALL stage_animation_sequence(const uint8_t guid[16]) {
    if (!guid || !fnv1a(guid, 16)) return KILN_ERR_INVALID_ARGUMENT;
    if (g_api->world(KILN_WORLD_SERVER) || g_api->world(KILN_WORLD_CLIENT)) return KILN_ERR_UNAVAILABLE;
    const auto* assets = assets_api();
    if (!assets_ok(assets)) return KILN_ERR_UNAVAILABLE;
    const uint32_t id = fnv1a(guid, 16);
    KilnAssetKey key{};
    std::memcpy(key.guid, guid, 16);
    key.type = fnv1a("keen::actor::ActorSequenceResource");
    const void* data = nullptr;
    size_t length = 0;
    if (assets->resource_data(&key, &data, &length) != KILN_OK || !data || length < 16 ||
        std::memcmp(guid, data, 16)) return KILN_ERR_NOT_FOUND;
    std::lock_guard lock(g_mu);
    if (auto it = g_animation_sequences.find(id); it != g_animation_sequences.end())
        return std::memcmp(it->second.guid, guid, 16) ? KILN_ERR_INVALID_ARGUMENT : KILN_OK;
    if (g_animation_sequences.size() >= 1025) return KILN_ERR_BUFFER_TOO_SMALL;
    auto& d = g_animation_sequences[id];
    std::memcpy(d.guid, guid, 16);
    d.name = guid_text(d.guid);
    d.data = reinterpret_cast<uintptr_t>(data);
    return KILN_OK;
}

bool KILN_CALL animation_sequence_ready(uint32_t id, uintptr_t world) {
    if (!world) return false;
    std::lock_guard lock(g_mu);
    const auto it = g_animation_sequences.find(id);
    return it != g_animation_sequences.end() && it->second.worlds.contains(world);
}

const kiln::animation::Bridge kAnimationBridge{
    {sizeof(kiln::animation::Bridge), 1}, &stage_animation_sequence, &animation_sequence_ready,
};

void register_animation_sequences(uintptr_t world) {
    // Client Pre can precede build_sections. Without reference entries, discovery cannot
    // match the action registry and must not consume any of the world's bounded retries.
    if (g_animation_sequences.empty() || greg(KILN_GD_SEQUENCES).entries.empty()) return;
    for (auto& [id, definition] : g_animation_sequences)
        ensure_seq(definition, world, false);
}

struct SeqLayout {
    uint32_t subs = 0, events = 0, length = 0, stride = 0;
};
bool seq_layout(const TType* st, SeqLayout* L, std::string* why) {
    const TField* subs = st ? st->field("subSequences") : nullptr;
    const TType* list = subs && subs->type() ? subs->type()->resolved() : nullptr;
    const TType* sub = list && list->inner() ? list->inner()->resolved() : nullptr;
    const TField* ev = sub ? sub->field("events") : nullptr;
    const TField* len = sub ? sub->field("length") : nullptr;
    if (!ev || !len || subs->offset + 8ull > st->size || ev->offset + 8ull > sub->size || len->offset + 8ull > sub->size)
        return *why = "the sequence types of this game build are not the ones Kiln knows", false;
    L->subs = subs->offset, L->events = ev->offset, L->length = len->offset, L->stride = sub->size;
    return true;
}

struct EventAt {
    uint32_t type = 0, size = 0;
    int64_t payload = 0;  // in the resource's bytes
};
// Sub-sequence `k` of the resource `b`: how many it has, where this one is, and its events.
bool read_sub(const uint8_t* b, size_t len, const SeqLayout& L, uint32_t k, uint32_t* subs, size_t* sub_at, std::vector<EventAt>* out,
              std::string* why) {
    const auto word = [&](int64_t at, void* v) {
        if (at < 0 || static_cast<uint64_t>(at) + 4 > len) return false;
        std::memcpy(v, b + at, 4);
        return true;
    };
    int32_t rel = 0;
    uint32_t n = 0;
    if (!word(L.subs, &rel) || !word(L.subs + 4ll, &n) || n > 64) return *why = "its sub-sequences are not readable", false;
    *subs = n;
    if (k >= n) return *why = "it has " + std::to_string(n) + " sub-sequence(s), counted from 0: there is no " + std::to_string(k), false;
    const int64_t first = static_cast<int64_t>(L.subs) + rel;
    if (!rel || first < 0 || static_cast<uint64_t>(first) + uint64_t{n} * L.stride > len)
        return *why = "its sub-sequences are not readable", false;
    const int64_t at = first + int64_t{k} * L.stride;
    *sub_at = static_cast<size_t>(at);
    const int64_t header = at + L.events;
    int32_t erel = 0;
    uint32_t count = 0;
    if (!word(header, &erel) || !word(header + 4, &count) || count > 100000 || (count && !erel))
        return *why = "its events are not readable", false;
    out->clear();
    for (uint32_t i = 0; i < count; ++i) {
        const int64_t el = header + erel + int64_t{i} * 12;
        EventAt e;
        int32_t r = 0;
        if (!word(el, &e.type) || !word(el + 4, &r) || !word(el + 8, &e.size)) return *why = "its events are not readable", false;
        e.payload = el + 4 + r;
        if ((!r && e.size) || e.payload < 0 || static_cast<uint64_t>(e.payload) + e.size > len) return *why = "an event of it is not readable", false;
        out->push_back(e);
    }
    return true;
}

// "SfxNotifierEvent x3, SpawnImpact x1"
std::string kinds_of(const std::vector<EventAt>& events) {
    std::map<std::string, int> n;
    for (const EventAt& e : events) ++n[kind_brief(e.type)];
    std::string out;
    for (const auto& [kind, c] : n) out += (out.empty() ? "" : ", ") + kind + (c > 1 ? " x" + std::to_string(c) : "");
    return out.empty() ? "no events" : out;
}

// A member of an event's data: its offset, or false (not this type's, or outside `size`).
bool event_member(uint32_t type, const char* name, uint32_t size, uint32_t bytes, uint32_t* offset) {
    const TType* t = type_hash(type);
    const TField* f = t ? t->field(name) : nullptr;
    if (!f || f->offset + uint64_t{bytes} > size) return false;
    *offset = f->offset;
    return true;
}
int64_t event_time(const uint8_t* b, const EventAt& e, const char* name = "time") {
    uint32_t at = 0;
    int64_t v = 0;
    if (event_member(e.type, name, e.size, 8, &at)) std::memcpy(&v, b + e.payload + at, 8);
    return v;  // keen::Time: nanoseconds
}
std::string seconds_text(int64_t ns) {
    char b[32];
    std::snprintf(b, sizeof b, "%g s", static_cast<double>(ns) / 1e9);
    return b;
}

// The "length" a definition of the chain writes over sub-sequence 0 (a plain number), in nanoseconds; -1: none says one.
int64_t length_by_fields(const Def& d) {
    const Def* part = &d;
    for (int i = 0; part && i < 16; ++i, part = clone_base(*part)) {
        const auto f = part->fields.find("length");
        if (f != part->fields.end() && f->is_number()) return std::llround(f->get<double>() * 1e9);
    }
    return -1;
}

constexpr size_t kSequenceMax = 16u << 20;  // what Kiln reads of a sequence resource (register_sequence)
// "extend" ends the sub-sequence this long after an event's start at least: the game's walker returns at the first event at or
// after its window's end (docs/re/gamedata.md), so one at the very end may never run.
constexpr int64_t kExtendAtLeast = 100'000'000;  // 0.1 s

// The clone's "addEvents" into its bytes (`bytes` ends in kCloneRoom). false: *err says why; *wait: only that a sequence it
// copies from is not there yet. Nothing of d changes unless everything went in.
bool add_events(Def& d, uintptr_t world, const GEntry& base, const TType* st, std::vector<uint8_t>* bytes, bool* wait, std::string* err) {
    *wait = false;
    const auto want = d.body.find("addEvents");
    if (want == d.body.end()) return true;
    std::vector<EventSpec> specs;
    if (!parse_add_events(*want, &specs, err)) return false;
    if (specs.empty()) return true;
    SeqLayout L;
    if (!seq_layout(st, &L, err)) return false;
    const size_t head = bytes->size() - kCloneRoom;
    bytes->resize(head);
    size_t budget = kSequenceMax > head + kCloneRoom ? kSequenceMax - head - kCloneRoom : 0;

    GRegistry& S = greg(KILN_GD_SEQUENCES);
    struct Source { std::vector<uint8_t> bytes; std::set<size_t> lists; };  // lists: headers a clone's definition put another list at
    std::map<GuidKey, Source> sources;
    struct List { std::vector<EventAt> events; size_t sub_at = 0; bool read = false; };
    std::map<uint32_t, List> lists;  // the clone's sub-sequences that get events
    struct Added { uint32_t spec, into, type; size_t at; };
    std::vector<Added> added;
    std::vector<std::string> notes;

    for (uint32_t i = 0; i < specs.size(); ++i) {
        const EventSpec& spec = specs[i];
        const std::string label = "\"addEvents\"[" + std::to_string(i) + "]";
        const auto fail = [&](const std::string& why) {
            *err = label + ": " + why;
            return false;
        };
        const std::string key = spec.from.empty() ? d.base : spec.from;
        const GEntry* src = nullptr;
        uint32_t src_sub = 0;
        std::string why;
        if (spec.from.empty()) {
            src = &base, src_sub = spec.into;  // the sequence being cloned: the same sub-sequence as the one added to
        } else if (key.rfind("item:", 0) == 0) {
            bool ready = false;
            src = sequence_of_item(key.substr(5), &ready, &why);
            if (!src) {
                *wait = !ready && reg(KILN_CONTENT_ITEMS).entries.empty();
                return fail(why);
            }
        } else {
            src = S.lookup(key);
            if (src) src_sub = static_cast<uint32_t>(std::max<int32_t>(src->sub, 0));
        }
        if (src && std::memcmp(src->guid, d.guid, 16) == 0) return fail("an event is not copied from the clone itself: leave \"from\" out");
        // Another clone: it has to be in this world first, with what its definition sets. One whose mod comes later is waited for.
        const Def* clone = nullptr;
        const std::string wanted = lower(key.substr(0, key.find('#')));
        for (const Def& x : g_defs)
            if (x.section == KILN_GD_SEQUENCES && &x != &d &&
                (src ? std::memcmp(x.guid, src->guid, 16) == 0 : lower(x.name) == wanted || lower(guid_text(x.guid)) == wanted))
                clone = &x;
        if (clone && !clone->worlds.count(world)) {
            *wait = clone->state != "error" && !clone->orphan;
            return fail("the sequence " + key + (*wait ? " is not built yet: this one waits for it" : " is not in this world") +
                        (*wait || clone->problem.empty() ? "" : " (" + clone->problem + ")"));
        }
        if (!src) return fail("there is no sequence " + key);
        Source& source = sources[guid_key(src->guid)];
        std::vector<uint8_t>& from = source.bytes;
        if (from.empty()) {
            uint64_t size = 0;
            const uintptr_t at = res_data(src->guid, st->hash, &size);
            if (at && size >= st->size && size <= kSequenceMax) from.resize(static_cast<size_t>(size));
            if (from.empty() || !rd(at, from.data(), from.size())) return fail("the sequence " + key + " is not readable");
            store_originals(at, from.size(), from.data());  // what rules changed on it does not come along,
            if (clone)                                      // what makes a clone the sequence it is does: its definition's values
                store_for_each([&](uintptr_t a, const Slot& s) {
                    if (a < at || a + s.n > at + from.size()) return;
                    for (const Layer& l : s.layers) {
                        if (l.owner != g_defs_owner) continue;
                        if (s.sub == kGdSubAdd || s.sub == kGdSubUi) source.lists.insert(static_cast<size_t>(a - at));  // the list is elsewhere
                        else std::memcpy(from.data() + (a - at), l.bytes, s.n);
                    }
                });
        }
        uint32_t nsubs = 0;
        size_t src_sub_at = 0;
        std::vector<EventAt> theirs;
        if (!read_sub(from.data(), from.size(), L, src_sub, &nsubs, &src_sub_at, &theirs, &why)) return fail(key + ": " + why);
        const EventAt* pick = nullptr;
        uint32_t seen = 0;
        for (const EventAt& e : theirs)
            if (is_kind(e.type, spec.kind) && seen++ == spec.nth) {
                pick = &e;
                break;
            }
        if (!pick)
            return fail((spec.from.empty() ? "the base " + d.base : key) + " has no " + spec.kind + "#" + std::to_string(spec.nth) +
                        (seen ? " (it has " + std::to_string(seen) + " of that kind, counted from 0)" : " (it has: " + kinds_of(theirs) + ")"));
        const TType* vt = type_hash(pick->type);
        const TType* vr = vt ? vt->resolved() : nullptr;
        uint32_t time_at = 0;
        if (!vr || pick->size < vr->size || !event_member(pick->type, "time", pick->size, 8, &time_at))
            return fail("this game build's " + spec.kind + " is not an event Kiln can copy");

        List& to = lists[spec.into];
        if (!to.read) {
            if (!read_sub(bytes->data(), head, L, spec.into, &nsubs, &to.sub_at, &to.events, &why)) return fail("the clone: " + why);
            to.read = true;
        }
        const int64_t time = spec.time >= 0 ? std::llround(spec.time * 1e9) : event_time(from.data(), *pick);
        const int64_t duration = event_time(from.data(), *pick, "duration");
        int64_t length = 0;
        std::memcpy(&length, bytes->data() + to.sub_at + L.length, 8);
        const int64_t written = spec.into == 0 ? length_by_fields(d) : -1;
        const int64_t now = written >= 0 ? written : length;
        if (to.events.size() >= 100000) return fail("the sub-sequence would have more than 100000 events");
        if (spec.extend && (time >= now || (duration > 0 && (time > INT64_MAX - duration || time + duration > now)))) {
            const int64_t span = std::max(duration, kExtendAtLeast);
            if (time > INT64_MAX - span) return fail("the event ends beyond the range of the sequence's length");
            const int64_t needed = time + span;
            if (written >= 0)
                return fail("\"extend\": \"fields\" sets \"length\" to " + seconds_text(written) + ", shorter than the " + seconds_text(needed) +
                            " the event needs");
            length = needed;
            std::memcpy(bytes->data() + to.sub_at + L.length, &length, 8);
        }
        const int64_t end = written >= 0 ? written : length;
        if (time > end)
            return fail("its time " + seconds_text(time) + " is past the end of sub-sequence " + std::to_string(spec.into) + " (" +
                        seconds_text(end) + "): take an earlier \"time\", add \"extend\": true" +
                        (spec.into == 0 ? ", or set \"length\" in \"fields\"" : ""));
        if (time == end) notes.push_back(label + ": at the very end of the sequence (" + seconds_text(end) + ") it may never run");
        if (const auto l = source.lists.lower_bound(static_cast<size_t>(pick->payload));
            l != source.lists.end() && *l < static_cast<size_t>(pick->payload) + pick->size)
            notes.push_back(label + ": what " + key + " adds to a list of this event does not come along: give it in this entry's \"fields\"");

        Copier cp{from.data(), from.size(), bytes, &why, &budget, "sequence"};
        size_t at = 0;
        if (!cp.place(pick->payload, pick->size, &at, vr->brief) || !cp.fix(vr, pick->payload, at, at + pick->size, 0)) return fail(why);
        std::memcpy(bytes->data() + at + time_at, &time, 8);

        // An event's own GUID ("eventGuid") is how the game finds it again from what it started: a hit's collider, the values
        // of its impact, an open follow-up. No event names another one by it. When an event of its type here has the copy's
        // GUID already, the copy gets one of its own, the same on every machine; a second copy of one event another one again.
        uint32_t guid_at = 0;
        if (event_member(pick->type, "eventGuid", pick->size, 16, &guid_at)) {
            uint8_t* const mine = bytes->data() + at + guid_at;
            const bool zero = std::all_of(mine, mine + 16, [](uint8_t c) { return c == 0; });
            const bool taken = !zero && std::any_of(to.events.begin(), to.events.end(), [&](const EventAt& e) {
                return e.type == pick->type && e.size >= guid_at + 16 && std::memcmp(bytes->data() + e.payload + guid_at, mine, 16) == 0;
            });
            if (taken) derive_guid(d.guid, ("event:" + std::to_string(i)).c_str(), mine);
        }

        // into the list at its time: behind the events of the same time, before the first later one
        const EventAt placed{pick->type, pick->size, static_cast<int64_t>(at)};
        auto where = to.events.begin();
        while (where != to.events.end() && event_time(bytes->data(), *where) <= time) ++where;
        to.events.insert(where, placed);
        added.push_back({i, spec.into, pick->type, at});
    }

    // each changed list behind everything else, and its header pointed at it
    for (auto& [into, list] : lists) {
        const size_t at = copy_align16(bytes->size());
        const size_t need = copy_align16(at + list.events.size() * 12);
        if (need - bytes->size() > budget) return *err = "\"addEvents\": the sequence would be over 16 MB, the most Kiln reads of one", false;
        budget -= need - bytes->size();
        bytes->resize(need, 0);
        for (size_t i = 0; i < list.events.size(); ++i) {
            const EventAt& e = list.events[i];
            const size_t el = at + i * 12;
            const int32_t rel = static_cast<int32_t>(e.payload - static_cast<int64_t>(el + 4));
            std::memcpy(bytes->data() + el, &e.type, 4);
            std::memcpy(bytes->data() + el + 4, &rel, 4);
            std::memcpy(bytes->data() + el + 8, &e.size, 4);
        }
        const size_t header = list.sub_at + L.events;
        const int32_t rel = static_cast<int32_t>(static_cast<int64_t>(at) - static_cast<int64_t>(header));
        const uint32_t count = static_cast<uint32_t>(list.events.size());
        std::memcpy(bytes->data() + header, &rel, 4);
        std::memcpy(bytes->data() + header + 4, &count, 4);
    }
    bytes->resize(bytes->size() + kCloneRoom, 0);

    d.added.clear();
    for (const Added& a : added) d.added.push_back({a.into, a.type, a.spec, a.at, specs[a.spec].fields});
    d.added_notes = std::move(notes);
    return true;
}

void register_sequence(Def& d, uintptr_t world) {
    GRegistry& S = greg(KILN_GD_SEQUENCES);
    const TType* st = type_named("keen::actor::ActorSequenceResource");
    const KilnAssetsApi* A = assets_api();
    if (!st || !S.type || !assets_ok(A)) {
        refuse(d, "sequence clones need kiln.assets and the sequence types");
        return;
    }
    if (refuse_clash(d, S)) return;
    KilnAssetKey key{};
    std::memcpy(key.guid, d.guid, 16);
    key.type = st->hash;
    if (GEntry* g = const_cast<GEntry*>(S.get(fnv1a(d.guid, 16))); g && !g->clone) {
        if (!d.data) {  // see register_template: a clone kiln.assets still serves from an earlier world is ours
            refuse(d, "the GUID is a game sequence's");
            return;
        }
        for (GEntry& e : S.entries)
            if (std::memcmp(e.guid, d.guid, 16) == 0) e.clone = true;
        // A new world may list a different override or uncover the clone put in an earlier world.
        uint64_t n = 0;
        if (const auto now = res_data(d.guid, st->hash, &n); now && now != d.data) {
            follow_served(d, now);
            if (!d.own && n == d.own_size && n >= kCloneRoom && serves_clone(A, &key, d)) {
                d.own = now;
                near_alloc_add(now + n - kCloneRoom, kCloneRoom);
            }
        }
    }
    const bool by_item = d.base.rfind("item:", 0) == 0;
    bool item_ready = false;
    std::string base_err = "unknown base sequence " + d.base;
    const GEntry* base = by_item ? sequence_of_item(d.base.substr(5), &item_ready, &base_err) : S.lookup(d.base);
    if (!base) {
        // as a template's "item:" base: the game's items come with the registries, clones_tick tries again until they are there
        const bool wait = by_item && !item_ready && reg(KILN_CONTENT_ITEMS).entries.empty();
        if (!wait) return refuse(d, base_err);
        d.state = "waiting", d.problem = base_err;
        return;
    }
    if (!d.data) {
        const void* p = nullptr;
        size_t n = 0;
        if (A->resource_data(&key, &p, &n) != KILN_OK || !p) {
            uint64_t size = 0;
            uintptr_t src = 0;
            {
                PhaseTimer rt(PH_SEQ_RES);
                src = res_data(base->guid, st->hash, &size);
            }
            if (!src || size < st->size || size > kSequenceMax) {
                refuse(d, "the base sequence's resource is not readable");
                return;
            }
            std::vector<uint8_t> bytes(static_cast<size_t>(size) + kCloneRoom);
            if (!rd(src, bytes.data(), static_cast<size_t>(size))) {
                refuse(d, "the base sequence's resource is not readable");
                return;
            }
            store_originals(src, static_cast<size_t>(size), bytes.data());  // what rules changed on the base is not the clone's (see apply_fields)
            if (const TField* rf = st->field("resourceId")) {
                if (rf->offset + 16ull > size) {
                    refuse(d, "the base sequence's resource id is not readable");
                    return;
                }
                std::memcpy(bytes.data() + rf->offset, d.guid, 16);
            }
            bool events_wait = false;
            std::string why;
            if (!add_events(d, world, *base, st, &bytes, &events_wait, &why)) {
                if (!events_wait) return refuse(d, why);
                d.state = "waiting", d.problem = why;
                return;
            }
            d.added_shape = added_shape_of(d.body);
            if (!put_clone(A, &key, bytes, d)) {
                refuse(d, "kiln.assets refused the new resource");
                return;
            }
        } else {
            d.data = reinterpret_cast<uintptr_t>(p);
            d.added_shape = added_shape_of(d.body);
            if (!d.added_shape.empty()) d.added_notes = {"\"addEvents\" is left out: something else already serves a sequence of this GUID"};
        }
    }
    if (!ensure_seq(d, world)) return;
    const TField* subs = st->field("subSequences");
    uintptr_t sd = 0;
    uint32_t sn = 0;
    if (!subs || !blob_array(d.data + subs->offset, &sd, &sn) || !sn) {
        refuse(d, "the clone has no sub-sequences");
        return;
    }
    const bool fresh_seq = !S.get(sub_id_of(d.guid, 0));
    sequence_clone_entries(S, d.guid, d.name, sd, sn, S.type->size);
    if (fresh_seq && S.get(sub_id_of(d.guid, 0))) ++g_clone_reg_gen;
    apply_fields(d, *S.get(sub_id_of(d.guid, 0)));
    changed();
    d.state = "registered";
    d.problem.clear();
}

// "base": "item:<name>": the template that item places. *ready: the item is there, so a failure won't change with time.
const GEntry* template_of_item(const std::string& item, bool* ready, std::string* err) {
    Registry& I = reg(KILN_CONTENT_ITEMS);
    const Entry* e = I.lookup(item);
    const Field* f = I.schema.find("equipment.placedEntity");
    if (!e || !f) {
        *err = !e ? no_named("item", item) : "this game build's items have no equipment.placedEntity";  // b-332 (game_build.h)
        return nullptr;
    }
    *ready = true;
    uint8_t g[16] = {};
    if (!rd(e->addr + f->offset, g, 16)) {
        *err = "the item " + item + " is not readable";
        return nullptr;
    }
    bool zero = true;
    for (int i = 0; i < 16; ++i) zero = zero && !g[i];
    if (zero) {
        *err = "the item " + item + " places no template";
        return nullptr;
    }
    const GEntry* t = greg(KILN_GD_TEMPLATES).get(fnv1a(g, 16));
    if (!t) *err = "the item " + item + " places no template";
    return t;
}

// Walks a template clone's "base" (item:<name>, template name/GUID/0x id, or another clone) to the root game template's
// lower-case GUID, for registry adoption (store_mutex and g_mu held). Empty when the base is not in the live tables yet.
std::string resolve_template_base_guid(const std::string& base, const Def* self) {
    std::string cur = base;
    for (int depth = 0; depth < 8 && !cur.empty(); ++depth) {
        const GEntry* e = nullptr;
        if (cur.rfind("item:", 0) == 0) {
            bool ready = false;
            std::string err;
            e = template_of_item(cur.substr(5), &ready, &err);
        } else {
            e = greg(KILN_GD_TEMPLATES).lookup(cur);
        }
        if (e && !e->clone) {
            std::string g = guid_text(e->guid);
            for (char& c : g) c = static_cast<char>(c >= 'A' && c <= 'Z' ? c - 'A' + 'a' : c);
            return g;
        }
        const Def* parent = nullptr;
        if (e) {
            const auto it = find_def(e->guid);
            if (it != g_defs.end() && it->section == KILN_GD_TEMPLATES) parent = &*it;
        } else if (cur.rfind("item:", 0) != 0) {
            for (const Def& cand : g_defs)
                if (cand.section == KILN_GD_TEMPLATES && cand.name == cur) {
                    parent = &cand;
                    break;
                }
        }
        if (!parent || parent == self || parent->base == cur) break;
        if (!parent->resolved_base.empty()) return parent->resolved_base;
        cur = parent->base;
    }
    return {};
}

// "removeComponents": ["SubEntities"]: components of the base a clone does without (a creature's gear on another body). The list keeps its
// place and order with those entries left out; their data stays unused in the copy. An actor's own (what a puppet needs to live: section 5.1 of
// docs/re/npc-internals.md) and CurrentTransform are refused; a valid ECS component absent from the base is a no-op (unknown names are refused).
bool remove_components(const Def& d, const TType* type, std::vector<uint8_t>* bytes, std::string* err) {
    if (!d.body.contains("removeComponents")) return true;
    const gjson& names = d.body["removeComponents"];
    const TField* cf = type->field("components");
    if (!names.is_array() || !cf) {
        *err = "\"removeComponents\" must be a list of component types";
        return false;
    }
    static const std::set<std::string> kept = {"CurrentTransform", "LastTransform", "Actor", "ActorInput", "NetworkActor", "Velocity", "Faction",
                                               "AnimationGraphResourceComponent2", "ServerAnimationGraphInput", "NetworkAnimationGraphInput",
                                               "ServerAnimationGraphComponent2", "ServerAnimationGraphSlotComponent"};
    int32_t rel = 0;
    uint32_t count = 0;
    std::memcpy(&rel, bytes->data() + cf->offset, 4);
    std::memcpy(&count, bytes->data() + cf->offset + 4, 4);
    const size_t list_at = static_cast<size_t>(static_cast<int64_t>(cf->offset) + rel);
    if (list_at + count * 12ull > bytes->size()) {
        *err = "the base's component list is not readable";
        return false;
    }
    struct Var {
        std::string brief;
        uint32_t hash, size;
        int64_t data;
    };
    std::vector<Var> vars;
    bool actor = false;
    for (uint32_t i = 0; i < count; ++i) {
        const size_t at = list_at + i * 12ull;
        uint32_t h = 0, sz = 0;
        int32_t r = 0;
        std::memcpy(&h, bytes->data() + at, 4);
        std::memcpy(&r, bytes->data() + at + 4, 4);
        std::memcpy(&sz, bytes->data() + at + 8, 4);
        const TType* t = type_hash(h);
        vars.push_back({t ? t->brief : std::string(), h, sz, static_cast<int64_t>(at) + 4 + r});
        actor |= vars.back().brief == "Actor";
    }
    std::set<std::string> drop;
    for (const gjson& n : names) {
        if (!n.is_string()) {
            *err = "\"removeComponents\" must be a list of component types";
            return false;
        }
        const std::string brief = n.get<std::string>();
        if (brief == "CurrentTransform" || (actor && kept.count(brief))) {
            *err = "\"removeComponents\": " + brief + " is what " + (actor ? "an actor" : "any entity") + " needs to live";
            return false;
        }
        if (std::none_of(vars.begin(), vars.end(), [&](const Var& v) { return v.brief == brief; })) {
            if (!component_type(brief, err)) return false;
            continue;
        }
        drop.insert(brief);
    }
    size_t k = 0;
    for (const Var& v : vars) {
        if (drop.count(v.brief)) continue;
        const size_t at = list_at + k++ * 12ull;
        const int32_t r = static_cast<int32_t>(v.data - static_cast<int64_t>(at + 4));
        std::memcpy(bytes->data() + at, &v.hash, 4);
        std::memcpy(bytes->data() + at + 4, &r, 4);
        std::memcpy(bytes->data() + at + 8, &v.size, 4);
    }
    const uint32_t left = static_cast<uint32_t>(k);
    std::memcpy(bytes->data() + cf->offset + 4, &left, 4);
    return true;
}

// A stand-in for a placed thing of a mod that is missing ("placeholder": {"components": [...]}, made by Kiln.Content from
// its record of the save): exactly those components, so each part of a saved entity has its place. Written into the
// definition as "removeComponents" / "addComponents", so clients get the same from the content sync.
bool shape_stand_in(Def& d, const TType* type, const std::vector<uint8_t>& bytes, std::string* err) {
    if (!d.placeholder) return true;
    const auto ph = d.body.find("placeholder");
    if (ph == d.body.end() || !ph->contains("components")) return true;
    const gjson want = (*ph)["components"];
    const TField* cf = type->field("components");
    if (!want.is_array() || want.empty() || !cf) {
        *err = "\"placeholder\": the recorded component list is empty";
        return false;
    }
    int32_t rel = 0;
    uint32_t count = 0;
    std::memcpy(&rel, bytes.data() + cf->offset, 4);
    std::memcpy(&count, bytes.data() + cf->offset + 4, 4);
    const size_t list_at = static_cast<size_t>(static_cast<int64_t>(cf->offset) + rel);
    if (list_at + count * 12ull > bytes.size()) {
        *err = "the base's component list is not readable";
        return false;
    }
    gjson drop = gjson::array();
    std::set<std::string> has;
    for (uint32_t i = 0; i < count; ++i) {
        uint32_t h = 0;
        std::memcpy(&h, bytes.data() + list_at + i * 12ull, 4);
        const TType* t = type_hash(h);
        if (!t) {
            *err = "the base has a component this build does not name";
            return false;
        }
        has.insert(t->brief);
        if (std::none_of(want.begin(), want.end(), [&](const gjson& w) { return w == t->brief; })) drop.push_back(t->brief);
    }
    // A component the base has not got starts as zeros, and in these a zero shows nothing: a scale of 0, a rotation of zeros
    // (Kiln.Blocks sets the same where it adds them).
    static constexpr std::pair<const char*, const char*> kOnes[] = {{"ScaleComponent", "ScaleComponent.uniformScale"},
                                                                    {"VfxComponent", "VfxComponent.attachmentOffset.orientationOffset.w"}};
    for (const auto& [component, path] : kOnes)
        if (!has.count(component) && !d.fields.contains(path) &&
            std::any_of(want.begin(), want.end(), [c = std::string(component)](const gjson& w) { return w == c; }))
            d.fields[path] = 1, d.body["fields"][path] = 1;
    d.body["removeComponents"] = std::move(drop);
    d.body["addComponents"] = want;
    d.export_body = 0;
    ++g_export_changes;
    return true;
}

// "addComponents": ["ComfortProvider"]: components of the game's types a clone has and its base hasn't, zeroed; its "fields" fill them
// in. The clone's component list moves behind the clone's name, in the same place the rest of its own data goes: the room for near
// allocations stays last. RegisterTemplateInfo reads the list as it does the game's, which is sorted by type name, so this one is too.
bool add_components(const Def& d, const TType* type, std::vector<uint8_t>* bytes, std::string* err) {
    if (!d.body.contains("addComponents")) return true;
    const gjson& names = d.body["addComponents"];
    const TField* cf = type->field("components");
    if (!names.is_array() || !cf) {
        *err = "\"addComponents\" must be a list of component types";
        return false;
    }
    struct Var {
        std::string brief;
        uint32_t hash, size;
        int64_t data;  // from the start of the clone; -1: new, after the list
    };
    int32_t rel = 0;
    uint32_t count = 0;
    std::memcpy(&rel, bytes->data() + cf->offset, 4);
    std::memcpy(&count, bytes->data() + cf->offset + 4, 4);
    const size_t head = bytes->size() - kCloneRoom;
    if (static_cast<uint64_t>(cf->offset) + rel + count * 12ull > head) {
        *err = "the base's component list is not readable";
        return false;
    }
    std::vector<Var> vars;
    for (uint32_t i = 0; i < count; ++i) {
        const size_t at = cf->offset + rel + i * 12ull;
        uint32_t h = 0, sz = 0;
        int32_t r = 0;
        std::memcpy(&h, bytes->data() + at, 4);
        std::memcpy(&r, bytes->data() + at + 4, 4);
        std::memcpy(&sz, bytes->data() + at + 8, 4);
        const TType* t = type_hash(h);
        vars.push_back({t ? t->brief : std::string(), h, sz, static_cast<int64_t>(at) + 4 + r});
    }
    size_t added = 0;
    for (const gjson& n : names) {
        if (!n.is_string()) {
            *err = "\"addComponents\" must be a list of component types";
            return false;
        }
        const std::string brief = n.get<std::string>();
        if (std::any_of(vars.begin(), vars.end(), [&](const Var& v) { return v.brief == brief; })) continue;
        // a struct below keen::ecs::Component, not that base, and on the game's list of ECS components when kiln.types has it
        const TType* t = component_type(brief, err);
        if (!t) return false;
        vars.push_back({brief, t->hash, t->size, -1});
        added += (static_cast<size_t>(t->size) + 15) & ~size_t(15);
    }
    std::stable_sort(vars.begin(), vars.end(), [](const Var& a, const Var& b) { return a.brief < b.brief; });
    const size_t list_at = (head + 15) & ~size_t(15);
    size_t data_at = (list_at + vars.size() * 12 + 15) & ~size_t(15);
    std::vector<uint8_t> out(data_at + added + kCloneRoom, 0);
    std::memcpy(out.data(), bytes->data(), head);
    for (size_t i = 0; i < vars.size(); ++i) {
        Var& v = vars[i];
        if (v.data < 0) {
            v.data = static_cast<int64_t>(data_at);
            data_at += (static_cast<size_t>(v.size) + 15) & ~size_t(15);
        }
        const size_t at = list_at + i * 12;
        const int32_t r = static_cast<int32_t>(v.data - static_cast<int64_t>(at + 4));
        std::memcpy(out.data() + at, &v.hash, 4);
        std::memcpy(out.data() + at + 4, &r, 4);
        std::memcpy(out.data() + at + 8, &v.size, 4);
    }
    const int32_t list_rel = static_cast<int32_t>(static_cast<int64_t>(list_at) - cf->offset);
    const uint32_t list_count = static_cast<uint32_t>(vars.size());
    std::memcpy(out.data() + cf->offset, &list_rel, 4);
    std::memcpy(out.data() + cf->offset + 4, &list_count, 4);
    *bytes = std::move(out);
    return true;
}

// "copyComponents": {"Destructible": "Prop_Door_Large_Iron_02"}: deep-copies whole components (with all lists,
// strings, optionals, variants and refs) from donor templates into the clone, after addComponents and before
// growArrays and fields. Reuses gamedata_bootstruct.cpp's boot_copy_components; trims and restores kCloneRoom around
// it so the near-allocation spare room stays last. Donor selectors match "base": name, GUID, 0x id, or "item:<name>".
bool copy_components(const Def& d, const TType* type, std::vector<uint8_t>* bytes, bool* wait, std::string* err) {
    *wait = false;
    if (!d.body.contains("copyComponents")) return true;
    const gjson& cc = d.body["copyComponents"];
    if (!cc.is_object()) {
        *err = "\"copyComponents\" must be {\"<ComponentType>\": \"<template>\"}";
        return false;
    }
    if (cc.empty()) return true;
    if (bytes->size() < kCloneRoom) {
        *err = "the clone's bytes are not readable";
        return false;
    }
    struct Spec {
        std::string brief, from;
        std::vector<uint8_t> buf;
    };
    const GRegistry& T = greg(KILN_GD_TEMPLATES);
    std::vector<Spec> specs;
    specs.reserve(cc.size());
    for (auto it = cc.begin(); it != cc.end(); ++it) {
        const std::string brief = it.key();
        if (brief.empty() || !it.value().is_string() || it.value().get<std::string>().empty()) {
            *err = "\"copyComponents\": each entry must be \"<ComponentType>\": \"<template>\"";
            return false;
        }
        const std::string from = it.value().get<std::string>();
        const bool by_item = from.rfind("item:", 0) == 0;
        bool item_ready = false;
        std::string donor_err;
        const GEntry* donor = by_item ? template_of_item(from.substr(5), &item_ready, &donor_err) : T.lookup(from);
        if (!donor) {
            if (!by_item) donor_err = no_named("template", from);  // b-332 (game_build.h)
            if (by_item && !item_ready && reg(KILN_CONTENT_ITEMS).entries.empty()) *wait = true;
            *err = "\"copyComponents\": " + brief + ": " + donor_err;
            return false;
        }
        if (std::memcmp(donor->guid, d.guid, 16) == 0) {
            *err = "\"copyComponents\": " + brief + ": cannot copy a component from the clone itself";
            return false;
        }
        uint64_t size = 0;
        const uintptr_t src = res_data(donor->guid, type->hash, &size);
        if (!src || size < type->size || size > (64u << 20)) {
            *err = "\"copyComponents\": " + brief + ": the template " + from + " is not readable";
            return false;
        }
        std::vector<uint8_t> buf(static_cast<size_t>(size));
        if (!rd(src, buf.data(), buf.size())) {
            *err = "\"copyComponents\": " + brief + ": the template " + from + " is not readable";
            return false;
        }
        store_originals(src, buf.size(), buf.data());  // what other mods changed on the donor does not leak into the clone
        specs.push_back({brief, from, std::move(buf)});
    }
    std::vector<CopySource> copies;
    copies.reserve(specs.size());
    for (const Spec& s : specs) {
        CopySource c;
        c.brief = s.brief, c.from = s.from, c.data = s.buf.data(), c.len = s.buf.size();
        copies.push_back(std::move(c));
    }
    const size_t head = bytes->size() - kCloneRoom;
    bytes->resize(head);
    size_t copied = 0;
    const bool ok = boot_copy_components(type, copies, bytes, &copied, err, (64u << 20) - kCloneRoom);
    if (ok && bytes->size() + kCloneRoom > (64u << 20)) {
        bytes->resize(head + kCloneRoom, 0);
        *err = "\"copyComponents\": the clone would exceed its size cap";
        return false;
    }
    bytes->resize(bytes->size() + kCloneRoom, 0);
    return ok;
}

// "growArrays": {"ColliderResourceComponent.colliders[0].dataArray": 3} or {"...": {"count": 2, "type": "BoxColliderData"}}:
// lists of the clone's data that need to be longer, or seeded when empty (e.g. a collider added with addComponents).
// For a non-empty list with an integer count, each new element is a copy of the last (variants get independent payload
// copies) and every moved/copied self-relative offset is shifted. For an empty non-variant list, elements are zero-
// initialized (checked safe via reflection). For a BlobVariant list with {"count": N, "type": "<TypeName>"}, new
// elements are zero-initialized instances of that derived struct type, preserving any existing elements.
void shift_blobs(const TType* decl, uint8_t* at, int64_t delta, int depth = 0) {
    const TType* t = decl ? decl->resolved() : nullptr;
    if (!t || depth > 10) return;
    const auto shift = [&](uint8_t* field) {
        int32_t rel = 0;
        std::memcpy(&rel, field, 4);
        if (!rel) return;
        rel = static_cast<int32_t>(rel - delta);
        std::memcpy(field, &rel, 4);
    };
    switch (t->kind) {
        case K_BLOBARRAY: case K_BLOBSTRING: case K_BLOBOPT: shift(at); break;
        case K_BLOBVAR: shift(at + 4); break;
        case K_STRUCT:
            for (const TField& f : t->fields) shift_blobs(f.type(), at + f.offset, delta, depth + 1);
            break;
        case K_ARRAY:
            if (const TType* el = t->inner() ? t->inner()->resolved() : nullptr) {
                const size_t step = el->size ? el->size : (t->count ? t->size / t->count : 0);
                if (step)
                    for (uint32_t i = 0; i < t->count && i < 1024; ++i) shift_blobs(el, at + size_t{i} * step, delta, depth + 1);
            }
            break;
        default: break;
    }
}

bool zero_init_safe(const TType* decl, int depth = 0) {
    const TType* t = decl ? decl->resolved() : nullptr;
    if (!t || depth > 16) return false;
    if ((t->kind >= K_BOOL && t->kind <= K_F64) || t->kind == K_ENUM ||
        (t->kind >= K_BM8 && t->kind <= K_BM64) || t->kind == K_REF || t->kind == K_GUID ||
        t->kind == K_BLOBARRAY || t->kind == K_BLOBSTRING || t->kind == K_BLOBOPT || t->kind == K_BLOBVAR)
        return true;
    if (t->kind == K_ARRAY) return zero_init_safe(t->inner(), depth + 1);
    if (t->kind == K_STRUCT) {
        for (const TField& f : t->fields)
            if (!zero_init_safe(f.type(), depth + 1)) return false;
        return true;
    }
    return false;
}

const TType* resolve_variant_type(const std::string& name, const TType* base, const std::string& label, std::string* err) {
    const TType* vt = type_named(name);
    if (!vt && name.find("::") == std::string::npos) {
        if (base) {
            const size_t sep = base->name.rfind("::");
            if (sep != std::string::npos) vt = type_named(base->name.substr(0, sep + 2) + name);
        }
        if (!vt) vt = type_named("keen::" + name);
    }
    vt = vt ? vt->resolved() : nullptr;
    if (!vt || vt->kind != K_STRUCT || !vt->size || vt->size > 4096 || !vt->hash) {
        *err = label + ": unknown or unsupported variant element type \"" + name + "\"";
        return nullptr;
    }
    if (!base || base->kind != K_STRUCT) {
        *err = label + ": the variant list has no base struct type";
        return nullptr;
    }
    {
        bool derives = false;
        int depth = 0;
        for (const TType* cur = vt; cur && depth < 32; cur = cur->inner(), ++depth) {
            if (cur == base || (cur->hash && cur->hash == base->hash) || cur->name == base->name) {
                derives = true;
                break;
            }
        }
        if (!derives) {
            *err = label + ": \"" + vt->name + "\" does not derive from " + base->name;
            return nullptr;
        }
    }
    if (!zero_init_safe(vt)) {
        *err = label + ": \"" + vt->name + "\" contains a non-blob member that Kiln cannot zero-initialize";
        return nullptr;
    }
    return vt;
}

bool parse_grow_spec(const std::string& path, const gjson& v, uint32_t* want, std::string* vtype, std::string* err) {
    vtype->clear();
    if (path.empty()) {
        *err = "\"growArrays\": path cannot be empty";
        return false;
    }
    if (v.is_number_integer()) {
        const int64_t n = v.get<int64_t>();
        if (n < 1 || n > 64) {
            *err = "\"growArrays\": " + path + ": a count of 1 to 64";
            return false;
        }
        *want = static_cast<uint32_t>(n);
        return true;
    }
    if (v.is_object()) {
        for (auto it = v.begin(); it != v.end(); ++it) {
            if (it.key() != "count" && it.key() != "type") {
                *err = "\"growArrays\": " + path + ": unknown key \"" + it.key() + "\" (expected \"count\" and optional \"type\")";
                return false;
            }
        }
        if (!v.contains("count") || !v["count"].is_number_integer()) {
            *err = "\"growArrays\": " + path + ": \"count\" must be an integer from 1 to 64";
            return false;
        }
        const int64_t n = v["count"].get<int64_t>();
        if (n < 1 || n > 64) {
            *err = "\"growArrays\": " + path + ": a count of 1 to 64";
            return false;
        }
        if (v.contains("type")) {
            if (!v["type"].is_string() || v["type"].get<std::string>().empty()) {
                *err = "\"growArrays\": " + path + ": \"type\" must be a non-empty type name";
                return false;
            }
            *vtype = v["type"].get<std::string>();
        }
        *want = static_cast<uint32_t>(n);
        return true;
    }
    *err = "\"growArrays\": " + path + ": a count of 1 to 64, or {\"count\": 1..64, \"type\": \"<TypeName>\"}";
    return false;
}

bool grow_one(const std::string& path, uint32_t want, const std::string& vtype_name, const TType* type, std::vector<uint8_t>* bytes, std::string* err) {
    const std::string label = "\"growArrays\": " + path;
    if (bytes->size() <= kCloneRoom) {
        *err = label + ": the clone bytes are incomplete";
        return false;
    }
    const size_t head = bytes->size() - kCloneRoom;
    std::vector<Resolved> rs;
    std::string why;
    {
        ResourceReadScope scope(bytes->data(), head);
        if (!resolve(Root::Template, Node{type, reinterpret_cast<uintptr_t>(bytes->data())}, path, &rs, &why) || rs.size() != 1 || !rs[0].node.t) {
            *err = label + ": " + (why.empty() ? "it is not one list of the base" : why);
            return false;
        }
    }
    const TType* list = rs[0].node.t;
    const TType* el = list->kind == K_BLOBARRAY && list->inner() ? list->inner()->resolved() : nullptr;
    if (!el || !el->size || el->size > 4096) {
        *err = label + ": it is not a list of the base's data";
        return false;
    }
    const TType* explicit_vt = nullptr;
    if (!vtype_name.empty()) {
        if (el->kind != K_BLOBVAR) {
            *err = label + ": \"type\" is only for variant lists (this list holds " + el->brief + ")";
            return false;
        }
        const TType* base = el->inner() ? el->inner()->resolved() : nullptr;
        explicit_vt = resolve_variant_type(vtype_name, base, label, err);
        if (!explicit_vt) return false;
    }
    const uintptr_t where = rs[0].node.addr - reinterpret_cast<uintptr_t>(bytes->data());
    if (rs[0].node.addr < reinterpret_cast<uintptr_t>(bytes->data()) || where + 8 > head) {
        *err = label + ": the list is not in the base's data";
        return false;
    }
    int32_t rel = 0;
    uint32_t count = 0;
    std::memcpy(&rel, bytes->data() + where, 4);
    std::memcpy(&count, bytes->data() + where + 4, 4);
    if (!rel) count = 0;
    if (count >= want) return true;
    const size_t list_at = (head + 15) & ~size_t(15);
    size_t next = list_at + size_t{want} * el->size;

    // Empty list: seed zero-initialized elements (plain structs/scalars/blobs directly; variants with explicit_vt).
    if (!count) {
        if (el->kind == K_BLOBVAR) {
            if (!explicit_vt) {
                *err = label + ": the list is empty; for a variant list, give {\"count\": N, \"type\": \"<TypeName>\"}";
                return false;
            }
            std::vector<size_t> payload_at;
            payload_at.reserve(want);
            for (uint32_t i = 0; i < want; ++i) {
                next = (next + 15) & ~size_t(15);
                payload_at.push_back(next);
                next += explicit_vt->size;
            }
            if (next + kCloneRoom > (64u << 20)) {
                *err = label + ": the clone would exceed its size cap";
                return false;
            }
            std::vector<uint8_t> out(next + kCloneRoom, 0);
            std::memcpy(out.data(), bytes->data(), head);
            for (uint32_t i = 0; i < want; ++i) {
                uint8_t* e = out.data() + list_at + size_t{i} * el->size;
                const int32_t vrel = static_cast<int32_t>(static_cast<int64_t>(payload_at[i]) - static_cast<int64_t>(list_at + size_t{i} * el->size + 4));
                std::memcpy(e, &explicit_vt->hash, 4);
                std::memcpy(e + 4, &vrel, 4);
                std::memcpy(e + 8, &explicit_vt->size, 4);
            }
            const int32_t new_rel = static_cast<int32_t>(static_cast<int64_t>(list_at) - static_cast<int64_t>(where));
            std::memcpy(out.data() + where, &new_rel, 4);
            std::memcpy(out.data() + where + 4, &want, 4);
            *bytes = std::move(out);
            return true;
        }
        if (!zero_init_safe(el)) {
            *err = label + ": \"" + el->name + "\" contains a non-blob member that Kiln cannot zero-initialize";
            return false;
        }
        if (next + kCloneRoom > (64u << 20)) {
            *err = label + ": the clone would exceed its size cap";
            return false;
        }
        std::vector<uint8_t> out(next + kCloneRoom, 0);
        std::memcpy(out.data(), bytes->data(), head);
        const int32_t new_rel = static_cast<int32_t>(static_cast<int64_t>(list_at) - static_cast<int64_t>(where));
        std::memcpy(out.data() + where, &new_rel, 4);
        std::memcpy(out.data() + where + 4, &want, 4);
        *bytes = std::move(out);
        return true;
    }

    const int64_t old_at = static_cast<int64_t>(where) + rel;
    if (!rel || old_at < 0 || static_cast<uint64_t>(old_at) + size_t{count} * el->size > head) {
        *err = label + ": the base's list is not readable";
        return false;
    }
    // Non-empty variant list with an explicit type: preserve [0..count-1], append zeroed instances of explicit_vt.
    if (el->kind == K_BLOBVAR && explicit_vt) {
        std::vector<size_t> payload_at;
        payload_at.reserve(want - count);
        for (uint32_t i = count; i < want; ++i) {
            next = (next + 15) & ~size_t(15);
            payload_at.push_back(next);
            next += explicit_vt->size;
        }
        if (next + kCloneRoom > (64u << 20)) {
            *err = label + ": the clone would exceed its size cap";
            return false;
        }
        std::vector<uint8_t> out(next + kCloneRoom, 0);
        std::memcpy(out.data(), bytes->data(), head);
        for (uint32_t i = 0; i < count; ++i) {
            uint8_t* e = out.data() + list_at + size_t{i} * el->size;
            const uint8_t* src = bytes->data() + old_at + size_t{i} * el->size;
            std::memcpy(e, src, el->size);
            const int64_t delta = static_cast<int64_t>(list_at + size_t{i} * el->size) - (old_at + int64_t{i} * int64_t(el->size));
            shift_blobs(el, e, delta);
        }
        for (uint32_t i = count; i < want; ++i) {
            uint8_t* e = out.data() + list_at + size_t{i} * el->size;
            const int32_t vrel = static_cast<int32_t>(static_cast<int64_t>(payload_at[i - count]) - static_cast<int64_t>(list_at + size_t{i} * el->size + 4));
            std::memcpy(e, &explicit_vt->hash, 4);
            std::memcpy(e + 4, &vrel, 4);
            std::memcpy(e + 8, &explicit_vt->size, 4);
        }
        const int32_t new_rel = static_cast<int32_t>(static_cast<int64_t>(list_at) - static_cast<int64_t>(where));
        std::memcpy(out.data() + where, &new_rel, 4);
        std::memcpy(out.data() + where + 4, &want, 4);
        *bytes = std::move(out);
        return true;
    }

    // the objects the new variants own, after the list (duplicating the last element)
    struct Own { size_t at, size; const TType* type; int64_t from; };
    std::vector<Own> owned;
    const uint8_t* last = bytes->data() + old_at + size_t{count - 1} * el->size;
    if (el->kind == K_BLOBVAR) {
        uint32_t hash = 0, size = 0;
        int32_t vrel = 0;
        std::memcpy(&hash, last, 4);
        std::memcpy(&vrel, last + 4, 4);
        std::memcpy(&size, last + 8, 4);
        const TType* vt = type_hash(hash);
        const int64_t from = static_cast<int64_t>(old_at) + int64_t{count - 1} * el->size + 4 + vrel;
        if (!hash || !vt || !size || size > 4096 || from < 0 || static_cast<uint64_t>(from) + size > head) {
            *err = label + ": the last element of the base's list is empty or of a type the game doesn't know";
            return false;
        }
        for (uint32_t i = count; i < want; ++i) {
            next = (next + 15) & ~size_t(15);
            owned.push_back({next, size, vt, from});
            next += size;
        }
    }
    if (next + kCloneRoom > (64u << 20)) {
        *err = label + ": the clone would exceed its size cap";
        return false;
    }
    std::vector<uint8_t> out(next + kCloneRoom, 0);
    std::memcpy(out.data(), bytes->data(), head);
    for (uint32_t i = 0; i < want; ++i) {
        uint8_t* e = out.data() + list_at + size_t{i} * el->size;
        const uint8_t* src = bytes->data() + old_at + size_t(i < count ? i : count - 1) * el->size;
        std::memcpy(e, src, el->size);
        const int64_t delta = static_cast<int64_t>(list_at + size_t{i} * el->size) - (old_at + int64_t(i < count ? i : count - 1) * int64_t(el->size));
        shift_blobs(el, e, delta);
        if (i >= count && el->kind == K_BLOBVAR) {
            // its own object: a copy of the last element's, with its offsets turned, and the variant pointing at it
            const Own& o = owned[i - count];
            std::memcpy(out.data() + o.at, bytes->data() + o.from, o.size);
            shift_blobs(o.type, out.data() + o.at, static_cast<int64_t>(o.at) - o.from);
            const int32_t vrel = static_cast<int32_t>(static_cast<int64_t>(o.at) - static_cast<int64_t>(list_at + size_t{i} * el->size + 4));
            std::memcpy(e + 4, &vrel, 4);
        }
    }
    const int32_t new_rel = static_cast<int32_t>(static_cast<int64_t>(list_at) - static_cast<int64_t>(where));
    std::memcpy(out.data() + where, &new_rel, 4);
    std::memcpy(out.data() + where + 4, &want, 4);
    *bytes = std::move(out);
    return true;
}

bool grow_arrays(const Def& d, const TType* type, std::vector<uint8_t>* bytes, std::string* err) {
    if (!d.body.contains("growArrays")) return true;
    const gjson& want = d.body["growArrays"];
    if (!want.is_object()) {
        *err = "\"growArrays\" must be {\"<path>\": count | {\"count\": count, \"type\": \"<TypeName>\"}}";
        return false;
    }
    for (auto it = want.begin(); it != want.end(); ++it) {
        uint32_t n = 0;
        std::string vtype;
        if (!parse_grow_spec(it.key(), it.value(), &n, &vtype, err)) return false;
        if (!grow_one(it.key(), n, vtype, type, bytes, err)) return false;
    }
    return true;
}

constexpr const char* kHitShapeBaseColliderTemplate = "Enemy_Collider_Fogger_Soldier_Chest_and_Weakspot";

bool hit_shapes_ready_for_strip(std::string* why) {
    if (g_api && g_api->feature && !g_api->feature(KilnStr{"creatures.hit_shapes", 20})) {
        if (why) *why = "creatures.hit_shapes feature is unavailable on this build";
        return false;
    }
    if (g_api && g_api->constant) {
        static constexpr const char* kConsts[] = {
            "anim/instance.slots", "anim/instance.pose", "anim/pose.joint_count",
            "anim/sys.generations", "anim/sys.instances", "anim/instance.stride",
        };
        for (const char* name : kConsts) {
            int64_t val = -1;
            if (g_api->constant(KilnStr{name, std::strlen(name)}, &val) != KILN_OK || val < 0) {
                if (why) *why = std::string("required hit-shapes constant ") + name + " is unresolved on this build";
                return false;
            }
        }
    }
    if (!greg(KILN_GD_TEMPLATES).lookup(kHitShapeBaseColliderTemplate)) {
        if (why) *why = std::string("base collider template ") + kHitShapeBaseColliderTemplate + " is absent on this build";
        return false;
    }
    const bool server = g_api && g_api->size >= offsetof(KilnApi, side) + sizeof(g_api->side) &&
                        g_api->side && g_api->side() == KILN_SIDE_SERVER;
    if (g_api && g_api->service) {
        const auto* w = static_cast<const KilnWorldApi*>(g_api->service(KilnStr{"kiln.world", 10}, 1));
        if (w) {
            if (w->header.size < offsetof(KilnWorldApi, capabilities) + sizeof(w->capabilities) ||
                !w->capabilities || !(w->capabilities() & KILN_WORLD_CAP_WRITE_OTHER)) {
                if (why) *why = "kiln.world write_other capability is unavailable";
                return false;
            }
        } else if (server) {
            if (why) *why = "kiln.world service is not loaded";
            return false;
        }
        const auto* c = static_cast<const KilnCreaturesApi*>(g_api->service(KilnStr{"kiln.creatures", 14}, 1));
        if (c) {
            if (c->header.size < offsetof(KilnCreaturesApi, hit_shapes_status) + sizeof(c->hit_shapes_status) ||
                !c->hit_shapes_bind || !c->hit_shapes_status) {
                if (why) *why = "kiln.creatures does not expose the 1.0 hit shapes table";
                return false;
            }
        } else if (server) {
            if (why) *why = "kiln.creatures service is not loaded";
            return false;
        }
        const auto* sp = static_cast<const KilnSpawnApi*>(g_api->service(KilnStr{"kiln.spawn", 10}, 1));
        if (sp) {
            if (sp->header.size < offsetof(KilnSpawnApi, capabilities) + sizeof(sp->capabilities) ||
                !sp->capabilities || !(sp->capabilities() & KILN_SPAWN_CAP_COMPONENTS)) {
                if (why) *why = "kiln.spawn component spawning capability is unavailable";
                return false;
            }
        } else if (server) {
            if (why) *why = "kiln.spawn service is not loaded";
            return false;
        }
        // Everything is there, but the shapes only follow a body through kiln.creatures' program, which kiln.world can refuse.
        const auto* shapes = static_cast<const KilnHitShapesInternalApi*>(
            g_api->service(KilnStr{KILN_HIT_SHAPES_INTERNAL_SERVICE, sizeof(KILN_HIT_SHAPES_INTERNAL_SERVICE) - 1},
                           KILN_HIT_SHAPES_INTERNAL_VERSION));
        if (shapes ? shapes->header.size < sizeof(KilnHitShapesInternalApi) || !shapes->can_run || !shapes->can_run() : server) {
            if (why) *why = "the program that moves hit shapes (kiln_hit_shapes) can't run, see kiln.world's lines above";
            return false;
        }
    }
    return true;
}

// "stripCombatColliders": true (templates): clears the "Combat" bit from every entry's combinedFlags.isA, every
// shape's flags.isA, and every JoltObjectSetup's flags.isA inside ColliderResourceComponent. Shapes whose isA becomes 0
// are disabled; Jolt objects whose Combat bit was stripped get a unique rehashed shape-cache key and, when their isA
// becomes 0, an empty shapeIndexList. Preserves Interaction (corpse looting), Steering, Solid, etc. Used by bodies with
// custom joint-attached HitShapes.
bool strip_combat_colliders(const Def& d, const TType* type, std::vector<uint8_t>* bytes, std::string* err) {
    if (!d.strip_combat_colliders || d.placeholder) return true;
    // When joint-attached hit shapes (or their base collider template / runtime services) are unavailable on this
    // game build, keep the parent's root Combat colliders so creatures remain hittable instead of losing all colliders.
    std::string skip_why;
    if (!hit_shapes_ready_for_strip(&skip_why)) {
        static std::atomic<bool> warned_off{false};
        if (!warned_off.exchange(true, std::memory_order_relaxed)) {
            LOGW("gamedata: %s; keeping root combat colliders on %s so creatures remain hittable",
                 skip_why.c_str(), d.name.c_str());
        }
        return true;
    }
    if (bytes->size() <= kCloneRoom) return true;
    const size_t head = bytes->size() - kCloneRoom;
    ResourceReadScope scope(bytes->data(), head);

    auto clear_combat_mask = [&](const Resolved& r, uint64_t* out_after, bool* out_changed = nullptr) -> bool {
        if (out_changed) *out_changed = false;
        Field f;
        if (!r.node.t || !leaf_of(r.node.t, &f) || f.enum_kind != KILN_CONTENT_FLAGS || !f.en || !f.bytes || f.bytes > 8) return false;
        int64_t combat_bit = -1;
        for (const auto& [name, val] : f.en->values) if (name == "Combat") { combat_bit = val; break; }
        if (combat_bit < 0 || combat_bit >= 64) return false;
        const size_t off = static_cast<size_t>(r.node.addr - reinterpret_cast<uintptr_t>(bytes->data()));
        if (off + f.bytes > head) return false;
        uint64_t cur = 0;
        std::memcpy(&cur, bytes->data() + off, f.bytes);
        const uint64_t bit = uint64_t{1} << static_cast<unsigned>(combat_bit);
        const bool had = (cur & bit) != 0;
        if (had) {
            cur &= ~bit;
            std::memcpy(bytes->data() + off, &cur, f.bytes);
        }
        if (out_after) *out_after = cur;
        if (out_changed) *out_changed = had;
        return true;
    };
    auto rehash_jolt = [&](const std::string& jolt_prefix) {
        uint32_t h = 2166136261u;
        for (uint8_t b : d.guid) h = (h ^ b) * 16777619u;
        for (unsigned char ch : jolt_prefix) h = (h ^ ch) * 16777619u;
        if (h == 0) h = 1u;
        std::vector<Resolved> hr;
        std::string h_why;
        const Node root{type, reinterpret_cast<uintptr_t>(bytes->data())};
        if (!resolve(Root::Template, root, jolt_prefix + ".hash.value", &hr, &h_why) || hr.size() != 1) {
            hr.clear();
            h_why.clear();
            if (!resolve(Root::Template, root, jolt_prefix + ".hash", &hr, &h_why) || hr.size() != 1) return;
        }
        Field hf;
        if (!hr[0].node.t || !leaf_of(hr[0].node.t, &hf) || hf.bytes != 4) return;
        const size_t hoff = static_cast<size_t>(hr[0].node.addr - reinterpret_cast<uintptr_t>(bytes->data()));
        if (hoff + 4 <= head) std::memcpy(bytes->data() + hoff, &h, 4);
    };

    uint32_t n_combined = 0, n_shapes = 0, n_disabled = 0, n_jolt = 0, n_jolt_zeroed = 0;
    std::vector<Resolved> combined;
    std::string why;
    if (resolve(Root::Template, Node{type, reinterpret_cast<uintptr_t>(bytes->data())},
                "ColliderResourceComponent.colliders[*].combinedFlags.isA", &combined, &why)) {
        for (const auto& r : combined) {
            bool changed = false;
            if (clear_combat_mask(r, nullptr, &changed) && changed) ++n_combined;
        }
    }
    std::vector<Resolved> shape_flags;
    why.clear();
    if (resolve(Root::Template, Node{type, reinterpret_cast<uintptr_t>(bytes->data())},
                "ColliderResourceComponent.colliders[*].dataArray[*].flags.isA", &shape_flags, &why)) {
        for (const auto& r : shape_flags) {
            uint64_t after = 1;
            bool changed = false;
            if (clear_combat_mask(r, &after, &changed)) {
                if (changed) ++n_shapes;
                if (changed && after == 0) {
                    const size_t suffix = r.path.rfind(".flags.isA");
                    if (suffix != std::string::npos) {
                        std::vector<Resolved> en;
                        std::string en_why;
                        if (resolve(Root::Template, Node{type, reinterpret_cast<uintptr_t>(bytes->data())},
                                    r.path.substr(0, suffix) + ".enabled", &en, &en_why) &&
                            en.size() == 1 && en[0].node.t) {
                            const size_t eoff = static_cast<size_t>(en[0].node.addr - reinterpret_cast<uintptr_t>(bytes->data()));
                            if (eoff < head) {
                                bytes->data()[eoff] = 0;
                                ++n_disabled;
                            }
                        }
                    }
                }
            }
        }
    }
    std::vector<Resolved> jolt_flags;
    why.clear();
    if (resolve(Root::Template, Node{type, reinterpret_cast<uintptr_t>(bytes->data())},
                "ColliderResourceComponent.colliders[*].joltObjects[*].flags.isA", &jolt_flags, &why)) {
        for (const auto& r : jolt_flags) {
            uint64_t after = 1;
            bool changed = false;
            if (clear_combat_mask(r, &after, &changed) && changed) {
                ++n_jolt;
                const size_t suffix = r.path.rfind(".flags.isA");
                if (suffix != std::string::npos) {
                    const std::string jolt_prefix = r.path.substr(0, suffix);
                    rehash_jolt(jolt_prefix);
                    if (after == 0) {
                        std::vector<Resolved> sl;
                        std::string sl_why;
                        if (resolve(Root::Template, Node{type, reinterpret_cast<uintptr_t>(bytes->data())},
                                    jolt_prefix + ".shapeIndexList", &sl, &sl_why) &&
                            sl.size() == 1 && sl[0].node.t) {
                            const TType* st = sl[0].node.t->resolved();
                            const size_t soff = static_cast<size_t>(sl[0].node.addr - reinterpret_cast<uintptr_t>(bytes->data()));
                            if (st && st->kind == K_BLOBARRAY && soff + 8 <= head) {
                                std::memset(bytes->data() + soff, 0, 8);
                                ++n_jolt_zeroed;
                            }
                        }
                    }
                }
            }
        }
    }
    LOGI("gamedata: stripped Combat colliders on %s (combined=%u shapes=%u disabled=%u jolt=%u jolt_zeroed=%u)",
         d.name.c_str(), n_combined, n_shapes, n_disabled, n_jolt, n_jolt_zeroed);
    (void)err;
    return true;
}

// Registers one template definition in the active world (store_mutex held, on its thread).
void register_template(Def& d, uintptr_t world) {
    GRegistry& T = greg(KILN_GD_TEMPLATES);
    if (!g_templates || !T.type) {
        refuse(d, "template clones are not available on this build (gamedata.template_clones)");
        return;
    }
    const KilnAssetsApi* A = assets_api();
    if (!assets_ok(A)) {
        refuse(d, "template clones need kiln.assets (new resources)");
        return;
    }
    const uint32_t id = fnv1a(d.guid, 16);
    if (GEntry* g = const_cast<GEntry*>(T.get(id)); g && !g->clone) {
        // kiln.assets still serves the clone Kiln built earlier in this process (an earlier world, e.g. a hosted game
        // before a join): the registry listed it with the game's resources. Ours, not the game's.
        if (!d.data) {
            refuse(d, "the GUID is a game template's");
            return;
        }
        g->clone = true;
        T.rename(id, d.name);  // an override's bytes can hold another name
        follow_served(d, g->addr);
    }
    if (const GEntry* n = T.lookup(d.name); n && std::memcmp(n->guid, d.guid, 16) != 0) {
        refuse(d, "the name " + d.name + " is taken (" + guid_text(n->guid) + ")");
        return;
    }
    const bool by_item = d.base.rfind("item:", 0) == 0;
    bool item_ready = false;
    std::string base_err = "unknown base template " + d.base;
    const GEntry* base = by_item ? template_of_item(d.base.substr(5), &item_ready, &base_err) : T.lookup(d.base);
    if (!base) {
        // the game's items come with the registries, a mod's after them: clones_tick tries again until the registry is complete
        const bool wait = by_item && !item_ready && reg(KILN_CONTENT_ITEMS).entries.empty();
        if (!wait) return refuse(d, base_err);
        d.state = "waiting", d.problem = base_err;
        return;
    }
    if (const std::string bg = resolve_template_base_guid(d.base, &d); !bg.empty() && d.resolved_base != bg) {
        d.resolved_base = bg;
        ++g_export_changes;
    }
    KilnAssetKey key{};
    std::memcpy(key.guid, d.guid, 16);
    key.type = T.type->hash;
    if (d.placeholder && !d.data) {
        // a stand-in without a place leaves no resource behind: its own mod may still define it (define_parsed keeps a
        // stand-in that has one)
        uintptr_t storage = 0;
        uint64_t cap = 0;
        if (!has_template_room(d, world, &storage, &cap)) return;
    }
    if (!d.data) {
        // already served (an earlier world of this process)?
        const void* p = nullptr;
        size_t n = 0;
        if (A->resource_data(&key, &p, &n) == KILN_OK && p) {
            d.data = reinterpret_cast<uintptr_t>(p);
        } else {
            // A resource once served is registered by the game's own loop into every later world: with no place for it in
            // this one it is not served at all, so that loop never gets more than a table holds (gamedata_template_room.h).
            if (std::string full = table_full(world, d.guid); !full.empty()) {
                refuse(d, std::move(full));
                if (const auto held = template_room::bridge().held_back.load(std::memory_order_acquire)) held(d.mod);
                return;
            }
            std::vector<uint8_t> bytes;
            std::string err;
            bool built = false, copy_wait = false;
            {
                PhaseTimer bt(PH_BUILD_BYTES);
                built = build_bytes(d, *base, T.type, "name", &bytes, &err) &&
                        shape_stand_in(d, T.type, bytes, &err) &&
                        remove_components(d, T.type, &bytes, &err) &&
                        add_components(d, T.type, &bytes, &err) &&
                        copy_components(d, T.type, &bytes, &copy_wait, &err) &&
                        grow_arrays(d, T.type, &bytes, &err) &&
                        strip_combat_colliders(d, T.type, &bytes, &err);
            }
            if (!built) {
                if (!copy_wait) return refuse(d, err);
                d.state = "waiting", d.problem = err;
                return;
            }
            if (!put_clone(A, &key, bytes, d)) {
                refuse(d, "kiln.assets refused the new resource");
                return;
            }
        }
    }
    note_ground_start(d);
    if (!ensure_info(d, world, base->name)) return;
    if (!T.get(id)) {
        GEntry e;
        e.id = id, e.name = d.name, e.addr = d.data, e.clone = true;
        std::memcpy(e.guid, d.guid, 16);
        T.add(std::move(e));
        ++g_clone_reg_gen;
    }
    apply_fields(d, *T.get(id));
    changed();
    d.state = "registered";
    d.problem.clear();
}

// ---- perks: a resource + the world's PerkRegistry id map --------------------------------------------------------
uintptr_t perk_map_of(uintptr_t world, std::string* err) {
    for (const IdMap& x : g_perk_maps)
        if (x.world == world) return x.map;
    const GRegistry& P = greg(KILN_GD_PERKS);
    std::unordered_map<uint32_t, uintptr_t> want;
    for (const GEntry& e : P.entries)
        if (!e.clone) want.emplace(fnv1a(e.guid, 16), e.addr);
    return id_map_of(g_perk_maps, world, "PerkRegistry", "perk registry", want, err);
}

// ---- id map room: a world's perk and action sequence id maps grow -------------------------------------------------
// Perk room (docs/re/gamedata.md "Perk room", 0.2.0-dev.33); sequence room (the same, for the ActionSequenceRegistry's
// map, 0.2.0-dev.33.29: docs/re/gamedata.md "Sequence room"). Both are the engine's HashMap<u32, T> with one create,
// insert and destroy, so Kiln does the same with each; what differs is in MapKind. The words below are the perk map's.
// The PerkRegistry loader makes its id map once per world with the engine's HashMap create: 2 x next_pow2(n) slots for
// the n perks of the game's list, half of them usable (the game's load factor: linear probing must always meet a free
// slot). 372 perks on Patch #2 give 1,024 slots and room for 512: 140 for every mod together. The game never grows it.
// When a clone needs a slot past that, Kiln calls the same create (gamedata/PerkMapCreate) on a zeroed header of its own
// with the registry's own allocator and more room, copies every entry in by the game's probe, checks that each one is
// found with its value, and swaps the header into the registry. The game's allocator owns the new arrays, so the game
// frees them with the world as it would its own. Only at a quiet point: Kiln's Pre of that world on its own thread
// (QuietPoint), when no program of the world runs (StepPrograms waits for its tasks before it returns, docs/re/world.md
// "World stop and the world's jobs"); a definition registered elsewhere waits ("waiting") for clones_tick, in Pre.
// The arrays the map had before stay allocated through the Pre of the growth and the whole step after it (a reader that kept
// their pointers reads a complete table), then at the world's next Pre the game's own destroy frees them (perk_old_free:
// a copy of the old header, the map's destroy gamedata/PerkMapDestroy); where the build does not verify that destroy they
// are kept, a few KB per growth.
thread_local uintptr_t g_quiet_world = 0;
thread_local uint64_t g_quiet_id = 0;       // this thread's current Pre (a number from g_quiet_seq, more with every Pre; 0: none)
thread_local uint32_t g_quiet_depth = 0;    // how many Pres this thread is inside (1: the outermost)
std::atomic<uint64_t> g_quiet_seq{0};
struct MapRoom {
    uintptr_t world = 0, map = 0;
    uint64_t game_cap = 0;     // the slots the game made (the game's own room is half of them)
    uint32_t grows = 0;
    uint64_t kept_bytes = 0;   // the arrays the map had before that are still allocated (not yet freed, or not freeable)
    uint64_t freed_bytes = 0;  // the arrays of replaced tables the game's destroy freed
    std::string failed;        // sequences: why this map could not grow; it is not asked for another table in this world
};
using PerkRoom = MapRoom;
std::vector<PerkRoom> g_perk_rooms;
// A table a growth replaced: a copy of the old header (Kiln's memory, taken before the swap) that the game's own destroy
// frees the arrays through at a later Pre of the same world. g_mu.
struct MapOld {
    uintptr_t world = 0, map = 0;
    uint64_t pre = 0;                // the Pre (g_quiet_id) the growth ran in: freed in a later one
    uint64_t bytes = 0;
    std::vector<uint64_t> header;    // the old header's bytes; the destroy zeroes it
};
using PerkOld = MapOld;
std::vector<PerkOld> g_perk_old;
std::atomic<uint32_t> g_perk_old_n{0};  // g_perk_old.size(), readable without the lock: the cheap check of every Pre
std::atomic<uint32_t> g_perk_wait{0};   // 1: a perk went "waiting" for a quiet point since the last retry (the cheap check of every Pre)
int g_perk_grow = -1;           // -1 not checked yet, 0 off (g_perk_grow_off says why), 1 on
std::string g_perk_grow_off;    // why not, in plain words: a player reads it in a join refusal (no sigdb or row names)
std::string g_perk_grow_detail; // why not, for kiln.log: the sigdb names that did not check out
int g_perk_free = -1;           // the same for freeing the replaced tables (gamedata.perk_map_free)
std::string g_perk_free_off;    // why the replaced tables stay allocated (kiln.log, the status)
int64_t g_perkreg_map = 0;      // gamedata/perkreg.map: the id map's offset in the PerkRegistry
// the sequence map's: the same state, its own
std::vector<MapRoom> g_seq_rooms;
std::vector<MapOld> g_seq_old;
std::atomic<uint32_t> g_seq_old_n{0};
int g_seq_grow = -1;
std::string g_seq_grow_off, g_seq_grow_detail;
int g_seq_free = -1;
std::string g_seq_free_off;
int64_t g_seqreg_map = 0;       // gamedata/seqreg.map: the id map's offset in the ActionSequenceRegistry
std::atomic<bool> g_seq_room_on{true};  // the player's creature room switch (clones_sequence_room_switch)
constexpr uint64_t kPerkMapMaxSlots = 1ull << 24;  // map_view's own bound on a map's capacity
// The header's three array allocators (the create sets each to its allocator argument; the destroy frees the bits through
// the one at +0x18 and the keys and values through +0x20 and +0x38: literal bytes of sigdb's @gamedata/PerkMapDestroy.body).
constexpr uintptr_t kMapAllocBits = 0x18, kMapAllocKeys = 0x20, kMapAllocValues = 0x38;  // kiln-game-value: sigdb @gamedata/PerkMapDestroy.body

// The game's create on a header of Kiln's: true when it made the arrays. Tests replace it (no game there).
bool call_perk_map_create(uintptr_t header, uintptr_t allocator, uint64_t count) {
    const auto r = gf::gamedata::perkMapCreate::call(g_owner, reinterpret_cast<void*>(header), reinterpret_cast<void*>(allocator), count, 1);
    return r.ok() && r.value != 0;
}
bool (*g_perk_map_create)(uintptr_t header, uintptr_t allocator, uint64_t count) = &call_perk_map_create;

// The game's destroy on a header of Kiln's: frees the arrays the header names and zeroes the header. Tests replace it.
bool call_perk_map_destroy(uintptr_t header) {
    return gf::gamedata::perkMapDestroy::call(g_owner, reinterpret_cast<void*>(header)).ok();
}
bool (*g_perk_map_destroy)(uintptr_t header) = &call_perk_map_destroy;

// Whether this build lets Kiln grow the perk map: the create and the header it writes are verified by sigdb
// (gamedata.perk_map_layout), and that header is the one Kiln reads (content/hmap.*): bits, keys and values where Kiln
// reads them, the limit (u32) right before the count, the count last.
bool perk_grow_ready() {
    if (g_perk_grow >= 0) return g_perk_grow == 1;
    auto cst = [](const char* n, int64_t* v) { return g_api->constant(KilnStr{n, std::strlen(n)}, v) == KILN_OK; };
    int64_t bits = -1, keys = -1, values = -1, limit = -1;
    if (!g_api || !g_api->feature || !g_api->constant || !g_api->feature(KilnStr{"gamedata.perk_map_layout", 24}) || !gf::gamedata::perkMapCreate::is_resolved() ||
        !cst("gamedata/perkreg.map", &g_perkreg_map) || !cst("gamedata/perkmap.bits", &bits) || !cst("gamedata/perkmap.keys", &keys) ||
        !cst("gamedata/perkmap.values", &values) || !cst("gamedata/perkmap.limit", &limit)) {
        g_perk_grow_off = "Kiln cannot make the game's perk list bigger on this game build yet (Kiln has not checked how this build keeps it)";
        g_perk_grow_detail = "sigdb feature gamedata.perk_map_layout, gate function gamedata.perkMapCreate or a gamedata/perk* constant not resolved";
    } else if (bits != E.hm_bits || keys != E.hm_keys || values != E.hm_values || limit + 4 != E.hm_count || limit % 8 != 0 ||
               E.hm_cap < 0 || E.hm_cap % 8 != 0 || E.hm_cap + 8 > limit || g_perkreg_map <= 0 ||
               map_header_extent() != static_cast<uintptr_t>(E.hm_count + 4)) {
        g_perk_grow_off = "Kiln cannot make the game's perk list bigger on this game build (the game keeps it differently from what Kiln knows)";
        g_perk_grow_detail = "gamedata/perkmap.* and content/hmap.* disagree on the map's header";
    }
    g_perk_grow = g_perk_grow_off.empty() ? 1 : 0;
    // the capability row gamedata.perk_room: on when the list can grow; off says why (a layout sigdb did not verify)
    if (const auto* caps = g_api && g_api->service ? static_cast<const KilnCapsApi*>(g_api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, 1))
                                                   : nullptr;
        caps && caps->report) {
        static constexpr char kRow[] = "gamedata.perk_room";
        const std::string text = g_perk_grow == 1 ? "the game's perk list grows when mods need more room (up to " +
                                                        std::to_string(kPerkMapMaxSlots / 2) + " perks in a world)"
                                                  : g_perk_grow_off + " [" + g_perk_grow_detail + "]";
        caps->report(g_owner, KilnStr{kRow, sizeof kRow - 1}, g_perk_grow == 1 ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                     g_perk_grow == 1 ? KILN_CAP_REASON_NONE : KILN_CAP_REASON_SYMBOL_MISSING, KilnStr{text.data(), text.size()});
    }
    return g_perk_grow == 1;
}

// Whether the game's own destroy may free the tables a growth replaced: the map's destroy is verified by sigdb
// (gamedata.perk_map_free: the create's first call, and its body clears the very header the grow writes) and the grow itself
// is on. Without it the replaced tables stay allocated, as before.
bool perk_free_ready() {
    if (g_perk_free >= 0) return g_perk_free == 1;
    if (!perk_grow_ready()) g_perk_free_off = "the perk list does not grow here";
    else if (!g_api->feature(KilnStr{"gamedata.perk_map_free", 22}) || !gf::gamedata::perkMapDestroy::is_resolved())
        g_perk_free_off = "sigdb feature gamedata.perk_map_free or gate function gamedata.perkMapDestroy not resolved";
    g_perk_free = g_perk_free_off.empty() ? 1 : 0;
    return g_perk_free == 1;
}

// The capability row gamedata.sequence_room, as gamedata.perk_room; the player's switch takes it off too.
void report_seq_room() {
    const auto* caps = g_api && g_api->service ? static_cast<const KilnCapsApi*>(g_api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, 1))
                                               : nullptr;
    if (!caps || !caps->report) return;
    static constexpr char kRow[] = "gamedata.sequence_room";
    const bool on = g_seq_room_on.load(std::memory_order_relaxed), grows = on && g_seq_grow == 1;
    const std::string text = !on ? std::string("\"expandedRoom\" is false in kiln/config/content.json: the game's own action sequence list stays")
                             : grows ? "the game's action sequence list grows when mods need more room (up to " +
                                           std::to_string(kPerkMapMaxSlots / 2) + " sequences in a world)"
                                     : g_seq_grow_off + " [" + g_seq_grow_detail + "]";
    caps->report(g_owner, KilnStr{kRow, sizeof kRow - 1}, grows ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                 grows ? KILN_CAP_REASON_NONE : on ? KILN_CAP_REASON_SYMBOL_MISSING : KILN_CAP_REASON_POLICY, KilnStr{text.data(), text.size()});
}

// Whether this build lets Kiln grow the action sequence map. Its create, its header and its destroy are verified by sigdb on
// the sequence registry's own copy of them (gamedata.sequence_map_layout: the same bytes as the perk map's, and the same
// gamedata/perkmap.* offsets), so the game functions Kiln calls are the perk map's (gamedata.perk_map_layout).
bool seq_grow_ready() {
    if (g_seq_grow >= 0) return g_seq_grow == 1;
    constexpr char kFeature[] = "gamedata.sequence_map_layout", kOffset[] = "gamedata/seqreg.map";
    if (!perk_grow_ready()) {
        g_seq_grow_off = "Kiln cannot make the game's action sequence list bigger on this game build yet (Kiln has not checked how this build keeps it)";
        g_seq_grow_detail = "the perk list does not grow here: " + g_perk_grow_detail;
    } else if (!g_api->feature(KilnStr{kFeature, sizeof kFeature - 1}) ||
               g_api->constant(KilnStr{kOffset, sizeof kOffset - 1}, &g_seqreg_map) != KILN_OK || g_seqreg_map <= 0 || g_seqreg_map % 8 != 0) {
        g_seq_grow_off = "Kiln cannot make the game's action sequence list bigger on this game build yet (Kiln has not checked how this build keeps it)";
        g_seq_grow_detail = "sigdb feature gamedata.sequence_map_layout or constant gamedata/seqreg.map not resolved";
    } else if (const auto* caps = g_api->service ? static_cast<const KilnCapsApi*>(g_api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, 1))
                                                 : nullptr;
               caps && kiln_caps_held(caps, KilnStr{"gamedata.sequence_room", 22})) {
        g_seq_grow_off = "Kiln does not make the game's action sequence list bigger on this game build yet (held until it is seen working there)";
        g_seq_grow_detail = "gamedata.sequence_room is held by the client gate";
    }
    g_seq_grow = g_seq_grow_off.empty() ? 1 : 0;
    report_seq_room();
    return g_seq_grow == 1;
}

bool seq_free_ready() {
    if (g_seq_free >= 0) return g_seq_free == 1;
    if (!seq_grow_ready()) g_seq_free_off = "the action sequence list does not grow here";
    else if (!perk_free_ready()) g_seq_free_off = g_perk_free_off;
    g_seq_free = g_seq_free_off.empty() ? 1 : 0;
    return g_seq_free == 1;
}

// What differs between the two maps: the words, where the registry keeps the map, and the state.
struct MapKind {
    uint32_t section;            // KILN_GD_PERKS, KILN_GD_SEQUENCES
    const char* one;             // "perk", "action sequence"
    const char* since;           // the Kiln whose joined games make their list bigger too
    const char* without;         // what a player whose Kiln cannot meets
    std::vector<MapRoom>& rooms;
    std::vector<MapOld>& old;
    std::atomic<uint32_t>& old_n;
    const int64_t& reg_map;      // the id map's offset in its registry
    const std::string& grow_off;
    const std::string& grow_detail;
    const std::string& free_off;
    bool (*grow_ready)();
    bool (*free_ready)();
    // sequences: the map must be the one the signature names and as the game's create leaves it (Kiln found it by its
    // contents; a header another loader rewrote is left alone), and a failed growth is not tried again in the world
    bool strict;
};
const MapKind& perk_kind() {
    static const MapKind k{KILN_GD_PERKS, "perk", "0.2.0-dev.33.3", "is refused at the join with the reason",
                           g_perk_rooms, g_perk_old, g_perk_old_n, g_perkreg_map, g_perk_grow_off, g_perk_grow_detail, g_perk_free_off,
                           &perk_grow_ready, &perk_free_ready, false};
    return k;
}
const MapKind& seq_kind() {
    static const MapKind k{KILN_GD_SEQUENCES, "action sequence", "0.2.0-dev.33.29", "does not get all of them, and their game says why",
                           g_seq_rooms, g_seq_old, g_seq_old_n, g_seqreg_map, g_seq_grow_off, g_seq_grow_detail, g_seq_free_off,
                           &seq_grow_ready, &seq_free_ready, true};
    return k;
}

MapRoom& map_room_of(std::vector<MapRoom>& rooms, uintptr_t world, uintptr_t map, uint64_t cap) {
    for (MapRoom& r : rooms)
        if (r.world == world && r.map == map) return r;
    rooms.push_back(MapRoom{world, map, cap, 0, 0});
    return rooms.back();
}

// Every entry of `old` into `n` (an empty table the game's create made) by the game's probe: key & (cap - 1), then the
// next slot while it is taken. false: a read or write faulted, or `n` ran out of free slots.
KC_NOINLINE bool perk_map_copy(const MapView& old, const MapView& n, uint32_t* copied) {
    __try {
        uint32_t c = 0;
        for (uint64_t i = 0; i < old.cap; ++i) {
            if (!((old.bits[i >> 6] >> (i & 63)) & 1)) continue;
            const uint32_t key = old.keys[i];
            uint64_t j = key & (n.cap - 1);
            for (uint64_t probes = 0; (n.bits[j >> 6] >> (j & 63)) & 1; j = j + 1 < n.cap ? j + 1 : 0)
                if (++probes >= n.cap) return false;
            n.values[j] = old.values[i];
            n.keys[j] = key;
            n.bits[j >> 6] |= 1ull << (j & 63);
            ++c;
        }
        *copied = c;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// Every entry of `old` is found in `n` with its value by the game's own find (PerkRegistryFind: stops at the first free slot).
KC_NOINLINE bool perk_map_same(const MapView& old, const MapView& n) {
    __try {
        for (uint64_t i = 0; i < old.cap; ++i) {
            if (!((old.bits[i >> 6] >> (i & 63)) & 1)) continue;
            const uint32_t key = old.keys[i];
            bool found = false;
            uint64_t j = key & (n.cap - 1);
            for (uint64_t probes = 0; probes < n.cap && ((n.bits[j >> 6] >> (j & 63)) & 1); ++probes, j = j + 1 < n.cap ? j + 1 : 0)
                if (n.keys[j] == key) {
                    found = n.values[j] == old.values[i];
                    break;
                }
            if (!found) return false;
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// The new header into the registry: the count to 0 first (a reader that starts now finds nothing, PerkRegistryFind's
// first test), then every field before the limit as qwords but the capacity, the capacity, the limit, and the count last.
// The capacity after the arrays: a reader that mixes the two headers indexes the bigger arrays with the smaller mask, never
// the smaller arrays with the bigger one (the quiet point is what keeps readers out; this only bounds a stray one).
KC_NOINLINE bool perk_map_swap(uintptr_t map, const uint8_t* header, uint32_t count) {
    __try {
        auto* live_count = reinterpret_cast<volatile uint32_t*>(map + E.hm_count);
        *live_count = 0;
        std::atomic_thread_fence(std::memory_order_seq_cst);
        const uintptr_t limit_at = static_cast<uintptr_t>(E.hm_count - 4), cap_at = static_cast<uintptr_t>(E.hm_cap);
        auto put = [&](uintptr_t o) {
            uint64_t v = 0;
            std::memcpy(&v, header + o, 8);
            *reinterpret_cast<volatile uint64_t*>(map + o) = v;
        };
        for (uintptr_t o = 0; o < limit_at; o += 8)
            if (o != cap_at) put(o);
        std::atomic_thread_fence(std::memory_order_seq_cst);
        put(cap_at);
        uint32_t limit = 0;
        std::memcpy(&limit, header + limit_at, 4);
        *reinterpret_cast<volatile uint32_t*>(map + limit_at) = limit;
        std::atomic_thread_fence(std::memory_order_seq_cst);
        *live_count = count;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// What is wrong with a map Kiln would grow (nullptr: nothing); *allocator: its registry's. The sequence map is found by its
// contents (strict), so it must also be where the signature says and as the game's create leaves it: another loader's header
// is left alone.
const char* map_strange(const MapKind& k, uintptr_t world, uintptr_t map, uint64_t cap, uintptr_t* allocator) {
    uintptr_t own = 0;
    if (!rdv(map - static_cast<uintptr_t>(k.reg_map), *allocator) || !rdv(map, own) || !*allocator || own != *allocator)
        return "the map's allocator is not its registry's";
    if (!k.strict) return nullptr;
    constexpr char kRegistry[] = "ActionSequenceRegistry";
    const uintptr_t reg = g_api->singleton(world, KilnStr{kRegistry, sizeof kRegistry - 1});
    uint32_t limit = 0;
    uintptr_t a_bits = 0, a_keys = 0, a_values = 0;
    if (!reg || reg + static_cast<uintptr_t>(k.reg_map) != map) return "the list is not where this game build keeps it";
    if (!rdv(map + E.hm_count - 4, limit) || limit != cap / 2 || !rdv(map + kMapAllocBits, a_bits) || !rdv(map + kMapAllocKeys, a_keys) ||
        !rdv(map + kMapAllocValues, a_values) || a_bits != *allocator || a_keys != *allocator || a_values != *allocator)
        return "the list is not as the game makes it (another mod loader?)";
    return nullptr;
}

// Room in `world`'s id map of kind `k` for `need` more entries. true: there is room (grown when it had to). false: *err says
// why in plain words, and *wait is true when only the moment is wrong (not Kiln's Pre of that world: clones_tick tries again).
bool map_room(const MapKind& k, uintptr_t world, uintptr_t map, uint64_t need, std::string* err, bool* wait) {
    *wait = false;
    const std::string one = k.one, many = one + "s";
    MapView m;
    if (!map_view(map, &m)) {
        *err = "the " + one + " registry's map is not readable";
        return false;
    }
    MapRoom& room = map_room_of(k.rooms, world, map, m.cap);
    if (uint64_t{m.count} + need <= m.cap / 2) return true;
    if (!room.failed.empty()) {
        *err = room.failed;
        return false;
    }
    const bool seqs = k.section == KILN_GD_SEQUENCES;
    const uint32_t game = static_cast<uint32_t>(std::count_if(greg(k.section).entries.begin(), greg(k.section).entries.end(),
                                                              [seqs](const GEntry& e) { return !e.clone && (!seqs || e.sub == 0); }));
    const std::string full = "the game's " + one + " list is full (" + std::to_string(m.count) + " of " + std::to_string(m.cap / 2) + ": " +
                             std::to_string(game) + " of the game's own, the rest added by mods" + (seqs ? ")" : " and kept for mods that are gone)");
    // a refusal that the next definition would only meet again (and, after a create, leave one more table behind)
    const auto refuse = [&](const std::string& why) {
        *err = full + why;
        if (k.strict) room.failed = *err;
        return false;
    };
    if (!k.grow_ready()) return refuse("; " + k.grow_off);
    if (seqs && !g_seq_room_on.load(std::memory_order_relaxed)) return refuse("; \"expandedRoom\" is false in kiln/config/content.json");
    if (g_quiet_world != world) {
        *wait = true;
        *err = full + ": it grows at the world's next step";
        return false;
    }
    // At least twice the slots (the limit at least doubles), and enough for everything asked at once.
    uint64_t want = std::max<uint64_t>(uint64_t{m.count} + need, m.cap), limit = 16;
    while (limit < want) limit <<= 1;
    if (limit * 2 > kPerkMapMaxSlots) return refuse(" and it cannot grow past " + std::to_string(kPerkMapMaxSlots / 2) + " " + many);
    const uintptr_t extent = map_header_extent();
    uintptr_t allocator = 0;
    if (const char* why = map_strange(k, world, map, m.cap, &allocator)) return refuse(std::string(" and Kiln cannot make it bigger: ") + why);
    std::vector<uint64_t> fresh((extent + 7) / 8, 0);  // the new header, Kiln's memory; the arrays it gets are the game's
    const uintptr_t header = reinterpret_cast<uintptr_t>(fresh.data());
    if (!g_perk_map_create(header, allocator, limit))
        return refuse(" and the game could not allocate a bigger one (" + std::to_string(limit * 2) + " slots)");
    MapView n;
    uint32_t copied = 0;
    if (!map_view(header, &n) || n.cap != limit * 2 || n.count != 0 || !perk_map_copy(m, n, &copied) || copied != m.count ||
        !perk_map_same(m, n)) {
        // the new arrays are the game's: left to its allocator unfreed (never swapped in, never read)
        return refuse(" and the bigger copy did not check out (" + std::to_string(copied) + " of " + std::to_string(m.count) + " entries)");
    }
    std::memcpy(reinterpret_cast<uint8_t*>(header) + E.hm_count, &copied, 4);
    // The table this growth replaces: a copy of its header, taken before the swap, so the game's own destroy can free its
    // arrays at a later Pre (perk_old_free). Only when the copy is that table's, whole, and its allocators are the registry's.
    PerkOld old;
    if (k.free_ready()) {
        old.header.assign((extent + 7) / 8, 0);
        const uintptr_t at = reinterpret_cast<uintptr_t>(old.header.data());
        MapView c;
        uintptr_t a_bits = 0, a_keys = 0, a_values = 0;
        if (!rd(map, old.header.data(), extent) || !map_view(at, &c) || c.cap != m.cap || c.bits != m.bits || c.keys != m.keys ||
            c.values != m.values || !rdv(at + kMapAllocBits, a_bits) || !rdv(at + kMapAllocKeys, a_keys) ||
            !rdv(at + kMapAllocValues, a_values) || a_bits != allocator || a_keys != allocator || a_values != allocator)
            old.header.clear();
    }
    if (!perk_map_swap(map, reinterpret_cast<const uint8_t*>(header), copied)) return refuse(" and writing the bigger one faulted");
    room.map = map;
    const bool frees = !old.header.empty();
    if (frees) {
        old.world = world, old.map = map, old.pre = g_quiet_id, old.bytes = m.cap * 12 + m.cap / 8;
        k.old.push_back(std::move(old));
        k.old_n.store(static_cast<uint32_t>(k.old.size()), std::memory_order_relaxed);
    }
    if (!room.grows++ && world != g_api->world(KILN_WORLD_CLIENT))
        LOGW("gamedata: the %s world now holds more %s than the game's own room (%llu): Kiln clients from %s make their "
             "list bigger too; a player whose Kiln cannot (an older Kiln, a game build Kiln cannot verify) %s",
             wname(world), many.c_str(), static_cast<unsigned long long>(room.game_cap / 2), k.since, k.without);
    room.kept_bytes += m.cap * 12 + m.cap / 8;
    LOGI("gamedata: the %s world's %s list grew from %llu to %llu slots: room for %llu %s, %u now (%u of the game's own); "
         "made by the game's own map function with its registry's allocator, so the game frees it with the world (the old table, "
         "%llu bytes, %s)",
         wname(world), k.one, static_cast<unsigned long long>(m.cap), static_cast<unsigned long long>(n.cap), static_cast<unsigned long long>(n.cap / 2),
         many.c_str(),
         copied, game, static_cast<unsigned long long>(m.cap * 12 + m.cap / 8),
         frees ? "is freed by the game's own destroy at the world's next step" : "stays allocated");
    return true;
}

bool perk_map_room(uintptr_t world, uintptr_t map, uint64_t need, std::string* err, bool* wait) {
    return map_room(perk_kind(), world, map, need, err, wait);
}
bool seq_map_room(uintptr_t world, uintptr_t map, uint64_t need, std::string* err, bool* wait) {
    return map_room(seq_kind(), world, map, need, err, wait);
}

// The tables earlier growths of the world this Pre belongs to replaced, freed by the game's own destroy on the copy of their
// old header. Only inside an outermost Pre of that world and a later one than the growth's: a whole step after the swap, when
// no program of the world runs (StepPrograms waits for its tasks) and nothing reads the old arrays: nobody keeps a pointer
// into them across a call (docs/re/gamedata.md "Perk room"). Refused (the table stays allocated, as before) when the
// registry's map still points into it, the old header's allocators are not the registry's, or the destroy fails. g_mu.
void map_old_release(const MapKind& k, MapOld& p, std::string* why) {
    const uintptr_t at = reinterpret_cast<uintptr_t>(p.header.data());
    MapView live, old;
    uintptr_t allocator = 0, a_bits = 0, a_keys = 0, a_values = 0;
    if (!k.free_ready()) {
        *why = k.free_off;
    } else if (!map_view(p.map, &live) || !map_view(at, &old) || !rdv(p.map - static_cast<uintptr_t>(k.reg_map), allocator) ||
               !rdv(at + kMapAllocBits, a_bits) || !rdv(at + kMapAllocKeys, a_keys) || !rdv(at + kMapAllocValues, a_values)) {
        *why = "a map is not readable";
    } else if (live.bits == old.bits || live.keys == old.keys || live.values == old.values || live.cap <= old.cap) {
        *why = "the registry's map still reads the table";
    } else if (!allocator || a_bits != allocator || a_keys != allocator || a_values != allocator) {
        *why = "the table's allocators are not the registry's";
    } else if (!g_perk_map_destroy(at)) {
        *why = "the game's destroy failed";
    } else {
        // the destroy zeroes the header it was given: nothing left to free through it
        uintptr_t bits = 0, keys = 0, values = 0;
        if (rdv(at + E.hm_bits, bits) && rdv(at + E.hm_keys, keys) && rdv(at + E.hm_values, values) && (bits || keys || values))
            LOGW("gamedata: the game's destroy left the replaced %s table's header set (it frees the arrays and clears it)", k.one);
    }
}

void map_old_free(const MapKind& k) {
    if (k.old.empty()) return;
    for (size_t i = 0; i < k.old.size();) {
        MapOld& p = k.old[i];
        // only in an outermost Pre of its own world, and a later Pre than the growth's
        if (g_quiet_world != p.world || g_quiet_depth != 1 || g_quiet_id <= p.pre) {
            ++i;
            continue;
        }
        std::string why;
        map_old_release(k, p, &why);
        MapRoom* room = nullptr;
        for (MapRoom& r : k.rooms)
            if (r.world == p.world && r.map == p.map) room = &r;
        if (why.empty()) {
            if (room) room->kept_bytes -= std::min(room->kept_bytes, p.bytes), room->freed_bytes += p.bytes;
            LOGI("gamedata: the %s world's replaced %s table (%llu bytes) is freed by the game's own destroy", wname(p.world), k.one,
                 static_cast<unsigned long long>(p.bytes));
        } else {
            LOGW("gamedata: the %s world's replaced %s table (%llu bytes) stays allocated: %s", wname(p.world), k.one,
                 static_cast<unsigned long long>(p.bytes), why.c_str());
        }
        k.old.erase(k.old.begin() + static_cast<std::ptrdiff_t>(i));
    }
    k.old_n.store(static_cast<uint32_t>(k.old.size()), std::memory_order_relaxed);
}
void perk_old_free() { map_old_free(perk_kind()); }
void seq_old_free() { map_old_free(seq_kind()); }

// How many perk entries this world may still be asked for: every perk definition not in it yet (one growth for a whole batch).
uint64_t perk_need(uintptr_t world) {
    uint64_t n = 0;
    for (const Def& x : g_defs)
        if (x.section == KILN_GD_PERKS && !x.orphan && !x.worlds.count(world)) ++n;
    return std::max<uint64_t>(n, 1);
}

bool ensure_perk(Def& d, uintptr_t world) {
    if (d.worlds.count(world)) return true;
    std::string err;
    const uintptr_t map = perk_map_of(world, &err);
    bool wait = false;
    if (map && !map_put(map, fnv1a(d.guid, 16), d.data, "perk registry", &err) && err == "the perk registry is full") {
        // no room left: make room for every perk this world is still to register, then once more
        err.clear();
        if (!perk_map_room(world, map, perk_need(world), &err, &wait)) {
            // once per reason; the hosted client world's refusals are on_client_pre's to log (it tries again every 25 steps)
            const bool hosted_client = g_api->world(KILN_WORLD_SERVER) && world == g_api->world(KILN_WORLD_CLIENT);
            if (!wait && !hosted_client && d.problem != err)
                LOGW("gamedata: perk %s in the %s world: %s", d.name.c_str(), wname(world), err.c_str());
            d.state = wait ? "waiting" : "error", d.problem = err;
            if (wait) g_perk_wait.store(1, std::memory_order_relaxed);  // the world's next Pre tries it again (clones_tick)
            return false;
        }
        map_put(map, fnv1a(d.guid, 16), d.data, "perk registry", &err);
    }
    if (!map || !err.empty()) {
        d.state = "error", d.problem = err;
        return false;
    }
    d.worlds.insert(world);
    d.problem.clear();  // in this world now: the reason of an earlier refusal or wait is stale
    MapView m;
    map_view(map, &m);
    // Past the game's own room in the server world: a client that cannot grow its list (a Kiln before 0.2.0-dev.33.3, a game
    // build Kiln cannot verify) cannot hold every perk this server sends and is refused at the join. The definition says so.
    if (world != g_api->world(KILN_WORLD_CLIENT))
        for (const PerkRoom& r : g_perk_rooms)
            if (r.world == world && r.map == map && r.grows && m.count > r.game_cap / 2)
                d.room_note = "past the game's own perk room (" + std::to_string(r.game_cap / 2) +
                              " perks): a player whose Kiln cannot make the perk list bigger (before 0.2.0-dev.33.3, or on a game build "
                              "Kiln cannot verify) is refused at the join";
    LOGI("gamedata: perk %s (%s, id 0x%08x, clone of %s%s) registered in the %s world's perk registry (%u perks)", d.name.c_str(),
         guid_text(d.guid).c_str(), fnv1a(d.guid, 16), d.base.c_str(), d.placeholder ? ", placeholder" : "", wname(world), m.count);
    return true;
}

void register_perk(Def& d, uintptr_t world) {
    GRegistry& P = greg(KILN_GD_PERKS);
    const KilnAssetsApi* A = assets_api();
    if (!P.type || !P.available || !assets_ok(A)) {
        d.state = "error", d.problem = "perk clones need kiln.assets and the perk registry";
        return;
    }
    if (refuse_clash(d, P)) return;
    const uint32_t id = fnv1a(d.guid, 16);
    if (GEntry* g = const_cast<GEntry*>(P.get(id)); g && !g->clone) {
        if (!d.data) {  // kiln.assets serves an earlier world's clone: the registry listed it with the game's
            d.state = "error", d.problem = "the GUID is a game perk's";
            return;
        }
        g->clone = true;
        P.rename(id, d.name);
        follow_served(d, g->addr);
    }
    if (const GEntry* n = P.lookup(d.name); n && std::memcmp(n->guid, d.guid, 16) != 0) {
        d.state = "error", d.problem = "the name " + d.name + " is taken (" + guid_text(n->guid) + ")";
        return;
    }
    const GEntry* base = P.lookup(d.base);
    if (!base || std::memcmp(base->guid, d.guid, 16) == 0) {
        d.state = "error", d.problem = "unknown base perk " + d.base;
        return;
    }
    KilnAssetKey key{};
    std::memcpy(key.guid, d.guid, 16);
    key.type = P.type->hash;
    if (!d.data || d.rebuild) {
        const void* p = nullptr;
        size_t n = 0;
        std::vector<uint8_t> bytes;
        std::string err;
        if (!build_bytes(d, *base, P.type, "debugName", &bytes, &err)) {
            d.state = "error", d.problem = err;
            return;
        }
        dress(d, P.type, bytes.data(), bytes.size());
        if (d.data) {  // a placeholder taken over: the registry keeps the pointer, so the bytes change in place. Only in Kiln's own block
            if (!d.own || d.own_size != bytes.size()) {
                d.state = "error", d.problem = "the placeholder's resource cannot be rebuilt in place (restart the server)";
                return;
            }
            // without the spare room: lists are in it, this clone's and those of others near it
            std::memcpy(reinterpret_cast<void*>(d.own), bytes.data(), bytes.size() - kCloneRoom);
        } else if (A->resource_data(&key, &p, &n) == KILN_OK && p) {
            d.data = reinterpret_cast<uintptr_t>(p);  // an earlier world of this process
        } else {
            if (!put_clone(A, &key, bytes, d)) {
                d.state = "error", d.problem = "kiln.assets refused the new resource";
                return;
            }
        }
        d.rebuild = false;
    }
    if (!ensure_perk(d, world)) return;
    if (!P.get(id)) {
        GEntry e;
        e.id = id, e.name = d.name, e.addr = d.data, e.clone = true;
        std::memcpy(e.guid, d.guid, 16);
        P.add(std::move(e));
        ++g_clone_reg_gen;
    }
    apply_fields(d, *P.get(id));
    changed();
    publish_texts(d);
    d.state = "registered";
    d.problem.clear();
}

// ---- buffs: Kiln's copy of the buff collection ------------------------------------------------------------------
struct BuffWorld {
    uintptr_t world = 0, registry = 0, slot = 0;
    uint32_t probes = 0, misses = 0;  // clones the game's own lookup was asked for in this world, and how many it did not find
};
struct BuffMirror {
    bool tried = false, ok = false;
    bool no_room = false;      // neither fixed-size reservation fit. Waiting for a world cannot change this.
    bool expanded = false;      // the room is kBuffRoomExpanded (the larger reservation succeeded)
    std::string why;
    const TType* ct = nullptr;  // keen::BuffTypeCollectionResource
    uint32_t f_entries = 0, f_keys = 0, f_values = 0, f_buffs = 0;  // header field offsets
    uintptr_t coll = 0;         // the game's collection (resource data)
    uintptr_t orig = 0;         // its buffs array
    uint32_t n = 0, stride = 0, cap = 0, used = 0, buckets0 = 0;
    uint32_t room = 0;          // clone records reserved (cap - n): kBuffRoomExpanded or kBuffRoomFallback
    uintptr_t array = 0;        // Kiln's records: n game records, then clones
    uintptr_t header = 0;       // the collection the registries read (Kiln's; 0 = none built yet)
    uint32_t header_count = 0;  // records it lists
    std::set<uintptr_t> headers;     // every header Kiln built (a registry may still point at an older one)
    std::vector<uint32_t> relocs;    // positions of the i32 self-relative offsets inside a record
    std::vector<uint32_t> ids;       // record index -> buffTypeId
    std::unordered_map<uint32_t, uint32_t> by_id;  // buffTypeId -> record index, the game's and the clones' (ids are u32)
    std::vector<BuffWorld> worlds;
    uint64_t syncs = 0, words = 0;
    uint64_t array_bytes = 0;        // the records' block
    uint64_t header_bytes = 0;       // every header built, together (none is freed: a reader may still hold one)
    uint64_t attaches = 0;           // registry pointers swapped to a new header
    bool reach_warned = false;
    // Filtered capture table for saves/CapturesDone -> characters/Capture (gamedata_buff_capture.{h,cpp}).
    struct CaptureInputs {
        uint64_t clones = 0, definitions = 0;
        uintptr_t collection = 0, records = 0;
        uint32_t count = 0;
        bool operator==(const CaptureInputs&) const = default;
    } capture_inputs;
    uintptr_t capture_header = 0;
    uint32_t capture_clones = 0;
    uint32_t capture_total = 0;
    uint64_t capture_header_bytes = 0;
    uint64_t capture_generation = 0;
    size_t retired_owners = 0;
    uint32_t placeholders = 0;
    std::vector<uint32_t> capture_slots;
    std::vector<uint8_t> capture_game_saved;
    bool capture_fail_warned = false;
} BM;

// The records of Kiln's copy: n game records, then `room` clones, `stride` bytes each. False (and why) when the count
// does not fit 32 bits (every index of the game's map is a u32) or the bytes are more than one block may take. The
// product is taken only once the count is known to fit, so it cannot wrap 64 bits.
bool buff_mirror_size(uint32_t n, uint32_t room, uint32_t stride, uint32_t* cap, size_t* bytes, std::string* why) {
    if (!n || !stride || stride % 8) {
        *why = "the buff collection's layout is not usable (" + std::to_string(n) + " records of " + std::to_string(stride) + " bytes)";
        return false;
    }
    const uint64_t c = uint64_t{n} + room;
    if (c > UINT32_MAX) {
        *why = "the buff record count " + std::to_string(c) + " does not fit 32 bits";
        return false;
    }
    const uint64_t b = c * stride;
    if (b > kBuffBlockMax) {
        *why = "the buff records would take " + std::to_string(b) + " bytes, over " + std::to_string(kBuffBlockMax) + " in one block";
        return false;
    }
    *cap = static_cast<uint32_t>(c);
    *bytes = static_cast<size_t>(b);
    return true;
}

// A header listing `records` records: the collection struct (`head_size` bytes, its BlobArrays ending by `fields_end`),
// the map's buckets ({u32 start, u32 count}: `buckets0`, doubled while the load is over 3/4, at most 2^20), its keys and its
// values. False (and why) for a layout that does not hold together or a total over one block.
struct BuffHeaderSize {
    uint32_t buckets = 0;
    uint64_t head = 0, entries = 0, keys = 0, total = 0;
};
bool buff_header_size(uint32_t head_size, uint32_t fields_end, uint32_t records, uint32_t buckets0, BuffHeaderSize* out,
                      std::string* why) {
    if (!buckets0 || (buckets0 & (buckets0 - 1)) || buckets0 > (1u << 20) || !records || fields_end > head_size) {
        *why = "the buff collection's map layout is not usable (" + std::to_string(buckets0) + " buckets, " + std::to_string(records) +
               " records, fields to +" + std::to_string(fields_end) + " of " + std::to_string(head_size) + ")";
        return false;
    }
    uint64_t b = buckets0;
    while (records > b / 4 * 3 && b < (1u << 20)) b <<= 1;
    out->buckets = static_cast<uint32_t>(b);
    out->head = (uint64_t{head_size} + 15) & ~uint64_t{15};
    out->entries = b * 8;
    out->keys = uint64_t{records} * 4;
    out->total = out->head + out->entries + 2 * out->keys;  // each part is under 2^35: no wrap
    if (out->total > kBuffBlockMax) {
        *why = "a buff collection header for " + std::to_string(records) + " records would take " + std::to_string(out->total) + " bytes";
        return false;
    }
    return true;
}

std::mutex g_bg_mu;
std::unordered_map<uint32_t, std::array<uint8_t, 16>> g_buff_guids;  // buffTypeId -> GUID (references, clones)

void relocs_of(const TType* t, uint32_t base, int depth, std::vector<uint32_t>* out) {
    if (!t || depth > 8) return;
    for (const TField& f : t->fields) {
        const TType* ft = f.type() ? f.type()->resolved() : nullptr;
        if (!ft) continue;
        const uint32_t o = base + f.offset;
        if (ft->kind == K_BLOBARRAY || ft->kind == K_BLOBSTRING || ft->kind == K_BLOBOPT) out->push_back(o);
        else if (ft->kind == K_BLOBVAR) out->push_back(o + 4);  // {u32 type, i32 rel from +4, u32 size}
        else if (ft->kind == K_STRUCT) relocs_of(ft, o, depth + 1, out);
        else if (ft->kind == K_ARRAY && ft->count) {
            const TType* el = ft->inner() ? ft->inner()->resolved() : nullptr;
            const uint32_t es = ft->size / ft->count;
            for (uint32_t j = 0; el && j < ft->count && j < 256; ++j) {
                if (el->kind == K_STRUCT) relocs_of(el, o + j * es, depth + 1, out);
                else if (el->kind == K_BLOBARRAY || el->kind == K_BLOBSTRING || el->kind == K_BLOBOPT) out->push_back(o + j * es);
            }
        }
    }
}

// A record copied from `from` (its bytes in rec) to `to`: every self-relative offset keeps pointing where it did.
bool rebase(uint8_t* rec, uintptr_t from, uintptr_t to) {
    for (uint32_t p : BM.relocs) {
        int32_t rel = 0;
        std::memcpy(&rel, rec + p, 4);
        if (!rel) continue;
        const int64_t target = static_cast<int64_t>(from + p) + rel;
        const int64_t nrel = target - static_cast<int64_t>(to + p);
        if (nrel < INT32_MIN || nrel > INT32_MAX) return false;
        const int32_t n32 = static_cast<int32_t>(nrel);
        std::memcpy(rec + p, &n32, 4);
    }
    return true;
}

// Writes rec over Kiln's record at dst, 8 bytes at a time, only the words that differ (the game may read it).
uint32_t put_words(uintptr_t dst, const uint8_t* rec, size_t n) {
    auto* d = reinterpret_cast<volatile uint64_t*>(dst);
    uint32_t w = 0;
    for (size_t i = 0; i < n / 8; ++i) {
        uint64_t v;
        std::memcpy(&v, rec + i * 8, 8);
        if (d[i] != v) d[i] = v, ++w;
    }
    return w;
}

// The row of the buff room (kiln.caps): pending until the first world reserves it, then available only when the
// 4,096-clone reservation succeeded (a requested room is not an installed one). `off`: the world has no buff registry Kiln
// can read (its reflection), so neither the room nor a registration is there. When no room at all could be reserved,
// gamedata.buff_registration goes unavailable too (every definition would be refused); gamedata.buff_budget stays: it
// answers NotReady.
void report_buff_room(const char* off = nullptr) {
    if (!g_api || !g_api->service) return;
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, 1));
    if (!caps || !caps->report) return;
    static constexpr char kRow[] = "gamedata.expanded_buff_room", kReg[] = "gamedata.buff_registration";
    uint32_t state = KILN_CAP_UNAVAILABLE, reason = KILN_CAP_REASON_FAULTED;
    std::string text;
    if (off) {
        text = off;
        caps->report(g_owner, KilnStr{kReg, sizeof kReg - 1}, state, reason, KilnStr{text.data(), text.size()});
    } else if (!BM.tried) {
        state = KILN_CAP_PENDING, reason = KILN_CAP_REASON_SESSION;
        text = "Kiln reserves room for " + std::to_string(kBuffRoomExpanded) + " buff clones when the first world loads";
    } else if (BM.ok && BM.expanded) {
        state = KILN_CAP_AVAILABLE, reason = KILN_CAP_REASON_NONE;
        text = "room for " + std::to_string(BM.room) + " buff clones";
    } else if (BM.ok) {
        text = "near memory had no room for " + std::to_string(kBuffRoomExpanded) + " buff clones: the room is " + std::to_string(BM.room);
    } else {
        text = BM.why;
        caps->report(g_owner, KilnStr{kReg, sizeof kReg - 1}, state, reason, KilnStr{text.data(), text.size()});
    }
    if (BM.ok)
        caps->report(g_owner, KilnStr{kReg, sizeof kReg - 1}, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, KilnStr{text.data(), 0});
    caps->report(g_owner, KilnStr{kRow, sizeof kRow - 1}, state, reason, KilnStr{text.data(), text.size()});
}

// Report one actionable failure for the whole process. Keep the addresses in diagnostics,
// separate from the public definition errors. Dedicated servers may have an interactive
// console, redirected stderr/stdout (service/panel/log), or no console at all.
void log_no_buff_room() {
    nearmem::Limits limits;
#ifdef _WIN32
    limits = nearmem::WinSpace{}.limits();
#endif
    const auto [lo, hi] = nearmem::window_around(BM.coll, nearmem::kReach, limits);
    char line[512];
    std::snprintf(line, sizeof line, "gamedata: %s (no near memory, collection %016llX, window %016llX to %016llX)",
                  BM.why.c_str(), static_cast<unsigned long long>(BM.coll), static_cast<unsigned long long>(lo),
                  static_cast<unsigned long long>(hi));
    LOGE("%s", line);
#ifdef _WIN32
    if (g_api && g_api->side() == KILN_SIDE_SERVER) {
        const std::string text = std::string("[Kiln] ERROR ") + line + "\r\n";
        bool wrote = false;
        for (DWORD stream : {STD_ERROR_HANDLE, STD_OUTPUT_HANDLE}) {
            HANDLE h = GetStdHandle(stream);
            DWORD mode = 0, written = 0;
            if (GetConsoleMode(h, &mode) && WriteConsoleA(h, text.data(), static_cast<DWORD>(text.size()), &written, nullptr)) {
                wrote = true;
                break;
            }
        }
        if (!wrote) {
            for (DWORD stream : {STD_ERROR_HANDLE, STD_OUTPUT_HANDLE}) {
                HANDLE h = GetStdHandle(stream);
                if (!h || h == INVALID_HANDLE_VALUE) continue;
                const DWORD type = GetFileType(h);
                DWORD written = 0;
                if ((type == FILE_TYPE_PIPE || type == FILE_TYPE_DISK) &&
                    WriteFile(h, text.data(), static_cast<DWORD>(text.size()), &written, nullptr))
                    break;
            }
        }
    }
#endif
}

uintptr_t buff_copy_of(uintptr_t field) {
    return BM.ok && field - BM.orig < uint64_t{BM.n} * BM.stride ? BM.array + (field - BM.orig) : field;
}

bool mirror_init(std::string* err) {
    if (BM.ok) return true;
    if (BM.tried) {
        *err = BM.why;
        return false;
    }
    BM.tried = true;
    auto fail = [&](const std::string& why) {
        BM.why = "buff clones are not available: " + why;
        *err = BM.why;
        if (BM.no_room) log_no_buff_room();
        else LOGW("gamedata: %s", BM.why.c_str());
        report_buff_room();
        publish_budget();
        return false;
    };
    const GRegistry& B = greg(KILN_GD_BUFFS);
    BM.ct = type_named("keen::BuffTypeCollectionResource");
    const TField* fm = BM.ct ? BM.ct->field("buffMap") : nullptr;
    const TField* fb = BM.ct ? BM.ct->field("buffs") : nullptr;
    const TType* mt = fm && fm->type() ? fm->type()->resolved() : nullptr;
    const TField* me = mt ? mt->field("entries") : nullptr;
    const TField* mk = mt ? mt->field("keys") : nullptr;
    const TField* mv = mt ? mt->field("values") : nullptr;
    const TField* fid = B.type ? B.type->field("buffTypeId") : nullptr;
    if (!B.type || !fb || !me || !mk || !mv || !fid) return fail("the collection's layout is not in the reflection");
    BM.f_entries = fm->offset + me->offset, BM.f_keys = fm->offset + mk->offset, BM.f_values = fm->offset + mv->offset;
    BM.f_buffs = fb->offset;
    std::vector<std::array<uint8_t, 16>> guids;
    if (!res_list(BM.ct->hash, &guids) || guids.size() != 1) return fail("not exactly one BuffTypeCollectionResource");
    BM.coll = res_data(guids[0].data(), BM.ct->hash);
    uintptr_t ed = 0;
    if (!BM.coll || !blob_array(BM.coll + BM.f_buffs, &BM.orig, &BM.n) || !BM.n ||
        !blob_array(BM.coll + BM.f_entries, &ed, &BM.buckets0) || !BM.buckets0 || (BM.buckets0 & (BM.buckets0 - 1)))
        return fail("the buff collection is not readable");
    BM.stride = B.type->size;
    if (BM.stride % 8) return fail("a buff record is not 8-byte sized");
    if (fid->offset + 4 > BM.stride) return fail("buffTypeId is outside the buff record");
    {
        std::string why;
        BuffHeaderSize hs;
        const uint32_t fields_end = std::max({BM.f_entries, BM.f_keys, BM.f_values, BM.f_buffs}) + 8;
        if (!buff_header_size(BM.ct->size, fields_end, BM.n, BM.buckets0, &hs, &why)) return fail(why);
    }
    relocs_of(B.type, 0, 0, &BM.relocs);
    std::vector<uint8_t> rec(BM.stride);
    // The copy has to reach everything its records point at: the game's data near the collection, and the lists Kiln has
    // put into a record since, which can lie far from it.
    uintptr_t lo = BM.coll, hi = BM.coll;
    for (uint32_t i = 0; i < BM.n; ++i) {
        const uintptr_t src = BM.orig + static_cast<uintptr_t>(i) * BM.stride;
        if (!rd(src, rec.data(), BM.stride)) continue;
        for (uint32_t p : BM.relocs) {
            int32_t rel = 0;
            std::memcpy(&rel, rec.data() + p, 4);
            if (!rel) continue;
            const uintptr_t target = src + p + static_cast<intptr_t>(rel);
            lo = std::min(lo, target), hi = std::max(hi, target);
        }
    }
    // The larger room first; its records are reserved now, in one block that never moves (the game may hold a pointer
    // to any record). When near memory cannot give that block, the fallback's.
    size_t bytes = 0;
    for (const uint32_t room : {kBuffRoomExpanded, kBuffRoomFallback}) {
        std::string why;
        uint32_t cap = 0;
        if (!buff_mirror_size(BM.n, room, BM.stride, &cap, &bytes, &why)) return fail(why);
        BM.array = reinterpret_cast<uintptr_t>(near_alloc_between(BM.coll, lo, hi, bytes));
        if (BM.array) {
            BM.cap = cap, BM.room = room, BM.expanded = room == kBuffRoomExpanded;
            break;
        }
        if (room == kBuffRoomExpanded)
            LOGW("gamedata: buff clones: no memory near the buff collection for %u clones (%zu bytes); trying the %u-clone room",
                 room, bytes, kBuffRoomFallback);
    }
    if (!BM.array) {
        BM.no_room = true;
        return fail("no memory near the buff collection");
    }
    BM.array_bytes = bytes;
    BM.ids.resize(BM.n);
    BM.by_id.clear();
    for (uint32_t i = 0; i < BM.n; ++i) {
        const uintptr_t src = BM.orig + static_cast<uintptr_t>(i) * BM.stride, dst = BM.array + static_cast<uintptr_t>(i) * BM.stride;
        if (!rd(src, rec.data(), BM.stride) || !rebase(rec.data(), src, dst)) return fail("a buff record is out of reach");
        uint32_t bid = 0;
        std::memcpy(&bid, rec.data() + fid->offset, 4);
        if (kc::game_text_strip_originals) kc::game_text_strip_originals(kGameTextBuffs, bid, src, rec.data(), BM.stride);
        std::memcpy(reinterpret_cast<void*>(dst), rec.data(), BM.stride);
        BM.ids[i] = bid;
        BM.by_id.emplace(BM.ids[i], i);
    }
    BM.ok = true;
    g_buff_copy_of = &buff_copy_of;
    LOGI("gamedata: buff clones: Kiln's copy of the buff collection at %p (%u game buffs, room for %u clones%s, %zu bytes; %zu "
         "self-relative offsets per %u-byte record; the game's collection %p, %u map buckets)",
         reinterpret_cast<void*>(BM.array), BM.n, BM.room, BM.expanded ? "" : " (the fallback room)", bytes, BM.relocs.size(), BM.stride,
         reinterpret_cast<void*>(BM.coll), BM.buckets0);
    report_buff_room();
    publish_budget();
    return true;
}

// Kiln's copy of the game's records follows them (the layers kiln.content writes there). store_mutex held.
uint32_t sync_game_records() {  // the words that changed
    std::vector<uint8_t> rec(BM.stride);
    uint32_t words = 0;
    for (uint32_t i = 0; i < BM.n; ++i) {
        const uintptr_t src = BM.orig + static_cast<uintptr_t>(i) * BM.stride, dst = BM.array + static_cast<uintptr_t>(i) * BM.stride;
        if (!rd(src, rec.data(), BM.stride)) continue;
        if (!rebase(rec.data(), src, dst)) {
            if (!BM.reach_warned) LOGW("gamedata: buff record %u: a changed list is out of reach of Kiln's copy; it keeps the old one", i);
            BM.reach_warned = true;
            continue;
        }
        if (kc::game_text_overlay_buff && !kc::game_text_overlay_buff(BM.ids[i], src, dst, rec.data(), BM.stride)) continue;
        words += put_words(dst, rec.data(), BM.stride);
    }
    ++BM.syncs;
    BM.words += words;
    if (words) LOGD("gamedata: buff copy: %u word(s) followed the game's records", words);
    return words;
}

// A new collection header listing n + used records, with its own map (id & (buckets - 1) -> {start, count}, keys,
// values = record indices). Kiln's memory near Kiln's records, the one thing outside itself it points at with 32 bits (the
// registry's slot holds its full address, so the game's collection need not be near); never freed (a reader may hold an old one).
bool build_header(std::string* err) {
    if (BM.used > BM.room || BM.n + BM.used > BM.cap || BM.ids.size() != size_t{BM.n} + BM.used) {
        *err = "Kiln's buff collection is inconsistent (" + std::to_string(BM.used) + " clones, room " + std::to_string(BM.room) + ")";
        return false;
    }
    const uint32_t T = BM.n + BM.used;
    BuffHeaderSize hs;
    const uint32_t fields_end = std::max({BM.f_entries, BM.f_keys, BM.f_values, BM.f_buffs}) + 8;
    if (!buff_header_size(BM.ct->size, fields_end, T, BM.buckets0, &hs, err)) return false;
    const uint32_t B = hs.buckets;
    const size_t hsz = static_cast<size_t>(hs.head), esz = static_cast<size_t>(hs.entries), ksz = static_cast<size_t>(hs.keys);
    auto* blk = static_cast<uint8_t*>(near_alloc(BM.array, static_cast<size_t>(hs.total)));
    if (!blk) {
        *err = "no memory near the buff collection for its header (" + std::to_string(hs.total) + " bytes)";
        return false;
    }
    BM.header_bytes += hs.total;  // never freed, also when the checks below refuse it
    if (!BM.header) sync_game_records();  // the first header: the copy follows the game's records from now on (buffs_sync)
    std::memset(blk, 0, hsz + esz + 2 * ksz);
    uint8_t* entries = blk + hsz;
    auto* keys = reinterpret_cast<uint32_t*>(blk + hsz + esz);
    auto* values = reinterpret_cast<uint32_t*>(blk + hsz + esz + ksz);
    std::vector<uint32_t> idx(T);
    for (uint32_t i = 0; i < T; ++i) idx[i] = i;
    std::stable_sort(idx.begin(), idx.end(), [&](uint32_t a, uint32_t b) { return (BM.ids[a] & (B - 1)) < (BM.ids[b] & (B - 1)); });
    std::vector<uint32_t> start(B, 0), count(B, 0);
    for (uint32_t k = 0; k < T; ++k) {
        const uint32_t b = BM.ids[idx[k]] & (B - 1);
        if (!count[b]) start[b] = k;
        ++count[b];
        keys[k] = BM.ids[idx[k]];
        values[k] = idx[k];
    }
    for (uint32_t b = 0; b < B; ++b) {
        const uint32_t s = count[b] ? start[b] : (b ? start[b - 1] + count[b - 1] : 0);
        start[b] = s;
        std::memcpy(entries + b * 8, &s, 4);
        std::memcpy(entries + b * 8 + 4, &count[b], 4);
    }
    auto arr = [&](uint32_t field, uintptr_t data, uint32_t n) {
        const int64_t rel = static_cast<int64_t>(data) - static_cast<int64_t>(reinterpret_cast<uintptr_t>(blk) + field);
        const int32_t r32 = static_cast<int32_t>(rel);
        std::memcpy(blk + field, &r32, 4);
        std::memcpy(blk + field + 4, &n, 4);
        return rel >= INT32_MIN && rel <= INT32_MAX;
    };
    if (!arr(BM.f_entries, reinterpret_cast<uintptr_t>(entries), B) || !arr(BM.f_keys, reinterpret_cast<uintptr_t>(keys), T) ||
        !arr(BM.f_values, reinterpret_cast<uintptr_t>(values), T) || !arr(BM.f_buffs, BM.array, T)) {
        *err = "Kiln's buff collection is out of reach";
        return false;
    }
    // What the game's lookup relies on, checked before any registry reads it: every bucket's range inside the keys, and
    // every value a record index below the count (getBuffType's `ja` lets index == count through: never emit one).
    for (uint32_t b = 0; b < B; ++b)
        if (uint64_t{start[b]} + count[b] > T) {
            *err = "Kiln's buff collection map is inconsistent (bucket " + std::to_string(b) + ")";
            return false;
        }
    for (uint32_t k = 0; k < T; ++k)
        if (values[k] >= T) {
            *err = "Kiln's buff collection map is inconsistent (value " + std::to_string(values[k]) + " of " + std::to_string(T) + ")";
            return false;
        }
    BM.header = reinterpret_cast<uintptr_t>(blk);
    BM.header_count = T;
    BM.headers.insert(BM.header);
    return true;
}

bool live_record(const Def& d);

// Effective saveability for one buff clone definition (store_mutex and g_mu held).
bool buff_clone_will_save_locked(const Def& d) {
    if (!live_record(d)) return false;
    const GRegistry& B = greg(KILN_GD_BUFFS);
    const TField* fs = B.type ? B.type->field("isSaved") : nullptr;
    if (!fs) return false;
    const uintptr_t saved_addr = d.data + fs->offset;
    uint8_t cur = 0;
    if (!rdv(saved_addr, cur)) return false;
    const bool own_fields = buff_capture::def_fields_sets_is_saved_true(d.fields);
    bool has_layer = false;
    if (const auto copy_fn = buff_capture::slot_copy_fn().load(std::memory_order_acquire)) {
        Slot slot;
        if (copy_fn(saved_addr, &slot)) has_layer = buff_capture::slot_has_explicit_saved_layer(slot, g_defs_owner);
    }
    return buff_capture::clone_will_save(d.placeholder && !d.keeps, d.orphan, own_fields || d.keeps, has_layer, cur != 0);
}

void clear_buff_capture() {
    buff_capture::global_swap().clear();
    BM.capture_header = 0;
    BM.capture_header_bytes = 0;
    BM.capture_clones = 0;
    BM.capture_total = 0;
    BM.capture_slots.clear();
    BM.capture_game_saved.clear();
}

// Store mutex and g_mu held. Only publish once registration has attached a collection in this world.
void sync_buff_capture_locked() {
    if (!BM.ok || !BM.coll || !BM.array || !BM.header || BM.worlds.empty() ||
        !buff_capture::hook_armed_flag().load(std::memory_order_acquire)) {
        BM.capture_inputs = {};
        if (BM.capture_header) {
            clear_buff_capture();
            ++BM.capture_generation;
        }
        return;
    }
    // Also remember an empty result. Most worlds with clones have no explicit isSaved at all.
    const auto revision = buff_capture::buff_revision_fn().load(std::memory_order_acquire);
    const BuffMirror::CaptureInputs inputs{g_export_changes.load(std::memory_order_relaxed), revision ? revision(false) : 0,
                                           BM.coll, BM.array, BM.n + BM.used};
    if (revision && BM.capture_inputs == inputs) return;
    BM.capture_inputs = inputs;
    ++BM.capture_generation;  // also invalidates managed metadata on a placeholder takeover or a failed build
    std::vector<uint32_t> saveable;
    for (const Def& d : g_defs) {
        if (!d.worlds.empty() && buff_clone_will_save_locked(d)) saveable.push_back(d.slot);
    }
    if (saveable.empty()) {
        if (BM.capture_header) clear_buff_capture();
        return;
    }
    std::sort(saveable.begin(), saveable.end());
    auto fail = [](const std::string& err) {
        clear_buff_capture();
        if (!BM.capture_fail_warned) {
            BM.capture_fail_warned = true;
            LOGW("gamedata: buff clone save table could not be built (%s); keeping the game's original table for saves",
                 err.c_str());
        }
    };

    // CaptureOne consults the original resource for stock IDs. Read those flags there, even if the registry
    // mirror could not follow a changed list, and never publish a partial snapshot.
    const TType* type = greg(KILN_GD_BUFFS).type;
    const TField* fid = type ? type->field("buffTypeId") : nullptr;
    const TField* fs = type ? type->field("isSaved") : nullptr;
    if (!fid || !fs || fid->offset + 4ull > BM.stride || fs->offset >= BM.stride || BM.ids.size() != inputs.count)
        return fail("buff layout unavailable");
    std::vector<uint8_t> game_saved(BM.n);
    for (uint32_t i = 0; i < BM.n; ++i) {
        const uintptr_t rec = BM.orig + uintptr_t{i} * BM.stride;
        uint32_t id = 0;
        if (!rdv(rec + fid->offset, id) || id != BM.ids[i] || !rdv(rec + fs->offset, game_saved[i]))
            return fail("game buff changed identity or is unreadable");
    }
    if (BM.capture_header && buff_capture::global_swap().orig() == BM.coll &&
        BM.capture_total == inputs.count && BM.capture_slots == saveable &&
        BM.capture_game_saved == game_saved) return;

    const buff_capture::CaptureHeaderLayout lay{BM.ct ? BM.ct->size : 0u, BM.f_entries, BM.f_keys, BM.f_values, BM.f_buffs,
                                                BM.buckets0, BM.stride, fid->offset, fs->offset};
    uintptr_t hdr = 0;
    uint64_t bytes = 0;
    std::string err;
    std::unique_ptr<uint8_t[]> block;
    if (!buff_capture::build_filtered_header(
            lay, game_saved, inputs.count, BM.ids, saveable, [&](size_t n) {
                block.reset(new (std::nothrow) uint8_t[n]);
                return block.get();
            }, &hdr, &bytes, &err)) return fail(err);
    buff_capture::global_swap().publish(BM.coll, hdr, std::move(block));
    BM.capture_fail_warned = false;
    BM.capture_header_bytes = bytes;
    BM.capture_header = hdr;
    BM.capture_clones = static_cast<uint32_t>(saveable.size());
    BM.capture_total = inputs.count;
    BM.capture_slots = std::move(saveable);
    BM.capture_game_saved = std::move(game_saved);
    LOGD("gamedata: buff capture table ready (%u game buffs, %u explicitly-saved clone(s), %llu bytes)",
         BM.n, BM.capture_clones, static_cast<unsigned long long>(BM.capture_header_bytes));
}

KC_NOINLINE bool swap_buff_collection(uintptr_t slot, uintptr_t header) {
    __try {
        _InterlockedExchange64(reinterpret_cast<volatile long long*>(slot), static_cast<long long>(header));
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// Points a world's BuffRegistry at Kiln's collection (its own thread). The slot is found, not assumed: the qword in the
// registry that holds the game's collection (or a header of Kiln's); the sigdb's +0x20 (getBuffType) must agree.
bool buff_world(uintptr_t world, std::string* err) {
    BuffWorld* w = nullptr;
    for (BuffWorld& x : BM.worlds)
        if (x.world == world) w = &x;
    if (!w) {
        const uintptr_t reg = g_api->singleton(world, KilnStr{"BuffRegistry", 12});
        if (!reg) {
            *err = "no BuffRegistry in this world yet";
            return false;
        }
        uintptr_t slot = 0;
        for (uintptr_t off = 0; off < 0x200 && !slot; off += 8) {
            uintptr_t v = 0;
            if (rdv(reg + off, v) && v && (v == BM.coll || BM.headers.count(v))) slot = reg + off;
        }
        if (!slot) {
            *err = "the BuffRegistry does not point at the buff collection (not loaded yet?)";
            return false;
        }
        if (g_buff_slot_sig >= 0 && slot - reg != static_cast<uintptr_t>(g_buff_slot_sig)) {
            *err = "the BuffRegistry holds the collection at +0x" + std::to_string(slot - reg) + ", getBuffType reads +" +
                   std::to_string(g_buff_slot_sig) + ": refused";
            return false;
        }
        BM.worlds.push_back(BuffWorld{world, reg, slot});
        w = &BM.worlds.back();
    }
    uintptr_t cur = 0;
    rdv(w->slot, cur);
    if (cur != BM.header) {
        if (!swap_buff_collection(w->slot, BM.header)) {
            *err = "writing the BuffRegistry faulted";
            return false;
        }
        ++BM.attaches;
        LOGI("gamedata: the %s world's BuffRegistry (%p +0x%llx) reads Kiln's buff collection: %u buffs (%u clones)", wname(world),
             reinterpret_cast<void*>(w->registry), static_cast<unsigned long long>(w->slot - w->registry), BM.header_count, BM.used);
    }
    return true;
}

// The game's own lookup of a clone in a world (once per clone and world): proof that getBuffType finds Kiln's record.
// The line is written for the first clone of a world, when `say` (the last of a batch), and for every clone it does
// not find; at thousands of clones a line each would bury the log, so the others count in the world's probes.
void probe_buff(Def& d, uintptr_t world, bool say = false) {
    if (!g_can_get_buff || d.probed.count(world)) return;
    for (BuffWorld& w : BM.worlds)
        if (w.world == world) {
            d.probed.insert(world);
            const uintptr_t got = call_get_buff(fnv1a(d.guid, 16), w.registry);
            const bool found = got == d.data;
            if (found) d.lookup_found.insert(world); else d.lookup_found.erase(world);
            ++w.probes;
            if (!found) ++w.misses;
            if (found && !say && w.probes > 1) return;
            const uintptr_t first = call_get_buff(BM.ids.empty() ? 0 : BM.ids[0], w.registry);
            if (found)
                LOGI("gamedata: the game's getBuffType(0x%08x) in the %s world = %p (the clone's record, %u of %u); a game buff 0x%08x = %p (%s)",
                     fnv1a(d.guid, 16), wname(world), reinterpret_cast<void*>(got), d.slot - BM.n + 1, BM.used, BM.ids.empty() ? 0 : BM.ids[0],
                     reinterpret_cast<void*>(first), first == BM.array ? "Kiln's copy" : "the game's own");
            else
                LOGW("gamedata: the game's getBuffType(0x%08x) in the %s world = %p: NOT the clone's record (%s, record %u at %p); a game buff "
                     "0x%08x = %p (%s)",
                     fnv1a(d.guid, 16), wname(world), reinterpret_cast<void*>(got), d.name.c_str(), d.slot, reinterpret_cast<void*>(d.data),
                     BM.ids.empty() ? 0 : BM.ids[0], reinterpret_cast<void*>(first), first == BM.array ? "Kiln's copy" : "the game's own");
        }
}

void buff_registered(Def& d, uintptr_t world, bool say = false);

void buff_refuse(Def& d, uint32_t code, std::string why) {
    d.state = "error", d.problem = std::move(why), d.refusal = code;
}

// A record of Kiln's copy for d: its own from an earlier registration, or the next free one. False, with d refused and
// why, when it cannot have one: the id is 0 (the game's lookup answers nothing for it), a game buff's or another clone's
// (the map would hold one id twice and the game would find only the first), or the room is full.
bool take_buff_slot(Def& d, uint32_t id) {
    char hex[16];
    std::snprintf(hex, sizeof hex, "0x%08x", id);
    if (!id) {
        buff_refuse(d, KILN_DEFINE_ID_COLLISION, "the GUID's buff id is 0, which the game never finds: use another GUID");
        return false;
    }
    if (auto it = BM.by_id.find(id); it != BM.by_id.end() && it->second != d.slot) {
        if (it->second < BM.n) {
            buff_refuse(d, KILN_DEFINE_ID_COLLISION, std::string("the GUID is a game buff's (id ") + hex + ")");
            return false;
        }
        std::string other = "another clone";
        for (const Def& x : g_defs)
            if (&x != &d && x.section == KILN_GD_BUFFS && x.slot == it->second) other = x.name + " (" + guid_text(x.guid) + ")";
        buff_refuse(d, KILN_DEFINE_ID_COLLISION, std::string("the buff id ") + hex + " of this GUID is " + other + "'s: use another GUID");
        return false;
    }
    if (d.slot != UINT32_MAX) return true;
    if (BM.used >= BM.room) {
        buff_refuse(d, KILN_DEFINE_CAPACITY_EXCEEDED, "Kiln's buff collection is full (" + std::to_string(BM.room) + " clones)");
        return false;
    }
    d.slot = BM.n + BM.used++;
    BM.ids.push_back(id);
    BM.by_id.emplace(id, d.slot);
    return true;
}

void register_buff(Def& d, uintptr_t world) {
    GRegistry& B = greg(KILN_GD_BUFFS);
    std::string err;
    if (!B.type || !B.available) {
        buff_refuse(d, KILN_DEFINE_NOT_READY, "the buff registry is not available");
        return;
    }
    if (!mirror_init(&err)) {
        buff_refuse(d, BM.no_room ? KILN_DEFINE_CAPACITY_EXCEEDED : KILN_DEFINE_NOT_READY, err);
        return;
    }
    const uint32_t id = fnv1a(d.guid, 16);
    if (const GEntry* n = B.lookup(d.name); n && n->id != id) {
        buff_refuse(d, KILN_DEFINE_NAME_TAKEN, "the name " + d.name + " is taken");
        return;
    }
    const GEntry* base = B.lookup(d.base);
    if (!base || base->id == id) {
        buff_refuse(d, KILN_DEFINE_UNKNOWN_BASE, "unknown base buff " + d.base);
        return;
    }
    if (!take_buff_slot(d, id)) return;
    const uintptr_t dst = BM.array + static_cast<uintptr_t>(d.slot) * BM.stride;
    if (!d.data || d.rebuild) {
        std::vector<uint8_t> rec(BM.stride);
        const TField* fid = B.type->field("buffTypeId");
        // a refusal from here on keeps the record it took: retained, and counted as reserved, never as free room
        if (!rd(base->addr, rec.data(), BM.stride)) {
            buff_refuse(d, KILN_DEFINE_REGISTRATION_FAILED_RETAINED, "the base buff's record is not readable");
            return;
        }
        store_originals(base->addr, BM.stride, rec.data());  // what rules changed on the base is not the clone's (see apply_fields)
        if (!base->clone && kc::game_text_strip_originals)
            kc::game_text_strip_originals(kGameTextBuffs, base->id, base->addr, rec.data(), BM.stride);
        if (!rebase(rec.data(), base->addr, dst) || !fid) {
            buff_refuse(d, KILN_DEFINE_REGISTRATION_FAILED_RETAINED, "the base buff's record is out of reach of Kiln's copy");
            return;
        }
        std::memcpy(rec.data() + fid->offset, &id, 4);
        // Rollback from a live repair: dropping its field layers restores the base bytes. Do that
        // before writing the inert record or the flush can undo its save, death and visibility flags.
        if (d.placeholder && d.data)
            if (const GEntry* previous = B.get(id)) apply_fields(d, *previous);
        dress(d, B.type, rec.data(), rec.size());
        put_words(dst, rec.data(), rec.size());
        // its lists become its own: the copy points at its base's, and a value set on the clone would change the base and every
        // other clone of it (kiln#387). One with no memory near it for a copy stays the base's, as all of them did before
        // 0.2.0-dev.33.33, and the clone says so: a buff that worked is not refused for want of room.
        d.room_note.clear();
        if (std::string shared; gd_own_buff_lists && !gd_own_buff_lists(dst, &shared)) {
            d.room_note = "these lists are still its base's, so a value set in one changes the base buff and its other clones too (" + shared + ")";
            static uint32_t said = 0;
            if (++said <= 8)
                LOGW("gamedata: buff %s: %s%s", d.name.c_str(), d.room_note.c_str(),
                     said == 8 ? "; any more like it say so in their definition's warnings only" : "");
        }
        d.data = dst;
        d.rebuild = false;
    }
    // in a batch, the collection's header is built and the world pointed at it once, at the end of the turn (buffs_attach)
    if (!g_batch) {
        if (BM.header_count != BM.n + BM.used) {
            if (!build_header(&err)) {
                buff_refuse(d, KILN_DEFINE_REGISTRATION_FAILED_RETAINED, err);
                return;
            }
            // one clone defined from code while a world runs: a header each (a data pack's list makes one for all of it)
            if (BM.headers.size() <= 8 || BM.headers.size() % 256 == 0)
                LOGI("gamedata: buff header %zu for %s (%u records): Kiln keeps %llu bytes of headers; many clones at once belong in a "
                     "data pack or before the world loads (one header for all)",
                     BM.headers.size(), d.name.c_str(), BM.header_count, static_cast<unsigned long long>(BM.header_bytes));
        }
        if (!buff_world(world, &err)) {
            d.state = "waiting", d.problem = err;  // clones_tick tries again
            return;
        }
        d.worlds.insert(world);
    }
    {
        std::lock_guard lock(g_bg_mu);
        std::array<uint8_t, 16> g;
        std::memcpy(g.data(), d.guid, 16);
        g_buff_guids[id] = g;
    }
    if (!B.get(id)) {
        GEntry e;
        e.id = id, e.name = d.name, e.addr = dst, e.clone = true;
        std::memcpy(e.guid, d.guid, 16);
        B.add(std::move(e));
        ++g_clone_reg_gen;
    }
    apply_fields(d, *B.get(id));
    changed();
    publish_texts(d);
    if (g_batch) {
        d.await_header = true;
        return;
    }
    buff_registered(d, world);
}

void buff_registered(Def& d, uintptr_t world, bool say) {
    if (d.state != "registered") {
        // a line for each of the first clones and for the last of a batch; the rest at debug level (thousands would bury the log)
        static uint32_t lines = 0;
        if (say || lines < 32) {
            ++lines;
            LOGI("gamedata: buff %s (%s, id 0x%08x, clone of %s%s): record %u of Kiln's buff collection (%p)", d.name.c_str(),
                 guid_text(d.guid).c_str(), fnv1a(d.guid, 16), d.base.c_str(), d.placeholder ? ", placeholder" : "", d.slot,
                 reinterpret_cast<void*>(d.data));
        } else {
            LOGD("gamedata: buff %s (id 0x%08x): record %u", d.name.c_str(), fnv1a(d.guid, 16), d.slot);
        }
    }
    d.state = "registered";
    d.problem.clear();
    d.refusal = 0;
    probe_buff(d, world, say);
}

// The end of a batch's turn: the writes and event order; with `buffs` (the batch's last turn), the buff collection's header
// with every buff clone the batch registered, built once, and the world's registry pointed at it once.
void batch_finish_turn(uintptr_t world, bool buffs);
void batch_finish(uintptr_t world, bool buffs = true) {
    batch_finish_turn(world, buffs);
    publish_budget();
}
bool retry_fields(uintptr_t world) {
    if (!world || !res_ready()) return false;
    bool any = false;
    for (int pass = 0; pass < 4; ++pass) {
        const uint64_t gen = g_clone_reg_gen;
        bool pass_retried = false;
        for (Def& d : g_defs) {
            if (d.orphan || d.placeholder || d.state == "error" || !d.applied_addr || !d.applied_fields.is_null() ||
                d.applied_reg_gen == gen)
                continue;
            const GEntry* e = d.section == KILN_GD_SEQUENCES
                                  ? greg(d.section).get(sub_id_of(d.guid, 0))
                                  : greg(d.section).get(fnv1a(d.guid, 16));
            if (!e) continue;
            apply_fields(d, *e);
            pass_retried = true;
            any = true;
            if (g_batch) g_batch_changes = true;
        }
        if (!pass_retried) break;
    }
    return any;
}
void batch_finish_turn(uintptr_t world, bool buffs) {
    retry_fields(world);
    if (g_batch_changes) {
        g_batch_changes = false;
        after_changes();
    }
    if (!buffs) return;
    Def* last = nullptr;
    uint32_t waiting = 0;
    for (Def& d : g_defs)
        if (d.await_header) last = &d, ++waiting;
    if (!waiting) return;
    std::string err;
    const uint64_t headers = BM.headers.size();
    const bool built = BM.header_count == BM.n + BM.used || build_header(&err);
    const bool attached = built && buff_world(world, &err);
    for (Def& d : g_defs) {
        if (!d.await_header) continue;
        d.await_header = false;
        if (!built) buff_refuse(d, KILN_DEFINE_REGISTRATION_FAILED_RETAINED, err);
        else if (!attached) d.state = "waiting", d.problem = err;  // clones_tick tries again
        else {
            d.worlds.insert(world);
            buff_registered(d, world, &d == last);  // the last one's line and self-check are written
        }
    }
    sync_buff_capture_locked();
    if (built && !attached)
        LOGD("gamedata: buff batch: %u clone(s) wait for the %s world's BuffRegistry: %s", waiting, wname(world), err.c_str());
    else if (built)
        LOGI("gamedata: buff batch: %u clone(s) in the %s world, %s header (%u records); Kiln keeps %zu header(s), %llu bytes, and "
             "%llu bytes of records (%u of %u clone records used)",
             waiting, wname(world), BM.headers.size() > headers ? "one new" : "the current", BM.header_count, BM.headers.size(),
             static_cast<unsigned long long>(BM.header_bytes), static_cast<unsigned long long>(BM.array_bytes), BM.used, BM.room);
    else
        LOGW("gamedata: buff batch: %u clone(s) in the %s world are not registered: %s", waiting, wname(world), err.c_str());
}

// ---- the buff budget and the receipts of result-bearing definitions (chapter 17 I1, I5; since 0.2.0-dev.29) ----
// A receipt is what one define_buff_result call was about (a mod's definition of a GUID with one content); what it says now
// is worked out from the definition each time something changes (publish_budget), so readers on any thread only copy it.
struct Receipt {
    std::array<uint8_t, 16> guid{};
    std::string mod;
    KilnOwner owner = 0;
    uint32_t timing = KILN_DEFINE_REQUIRE_REGISTERED;
    bool accepted = false;      // its call stored the definition for the next start
    bool pending_file = false;  // replayed from a pending file at this start (removed only once registered)
    std::filesystem::path file; // that file
    uint32_t code = 0;          // the refusal of its call when it took nothing (kept when no definition carries it)
    std::string reason;
    // now:
    uint32_t disposition = KILN_DEFINITION_REFUSED, slots = 0, now_code = 0;
    std::string now_reason;
    uint64_t revision = 0;
};
constexpr size_t kReceiptsMax = 16384;  // refused receipts beyond this are forgotten first (a mod that retries forever)
std::mutex g_rc_mu;                   // the published budget and the receipts: read on any thread, written under g_mu
KilnCapacityInfo g_budget{};          // what buff_budget answers
kiln::capacity::Revision g_rev;
std::map<std::array<uint8_t, 16>, Receipt> g_receipts;
std::set<KilnOwner> g_gone;           // owners kiln.content found revoked: their clones' records are reserved
// Owners kiln.hooks says are retiring (a mod unloading or reloading), queued by its callback, which must not wait for
// g_mu; taken into g_gone by the next publish_budget or clones_tick. A mod's clones have no layer of the mod's own owner
// (their layers are the definitions owner's), so kiln.content's own probe of owners would never see it go.
std::mutex g_retired_mu;
std::vector<KilnOwner> g_retired;
void KILN_CALL on_owner_retiring(KilnOwner retiring, void*) {
    std::lock_guard lock(g_retired_mu);
    if (g_retired.size() < 65536) g_retired.push_back(retiring);
}
bool take_retired() {  // g_mu held
    std::vector<KilnOwner> r;
    {
        std::lock_guard lock(g_retired_mu);
        r.swap(g_retired);
    }
    for (KilnOwner o : r) g_gone.insert(o);
    return !r.empty();
}

// The process keeps the record. Permission to save this inert effect ends with its world or the
// definition that needed it. Clear the game's flag too, even when no new registration follows.
void stop_keeping(Def& d) {
    if (!d.keeps) return;
    d.keeps = false;
    d.body["placeholder"].erase("kept");
    ++d.version;
    ++g_export_changes;
    if (const TType* t = greg(KILN_GD_BUFFS).type; t && d.data) {
        auto set = [&](const char* name, uint8_t value) {
            if (const TField* f = t->field(name); f && f->offset < BM.stride)
                *reinterpret_cast<volatile uint8_t*>(d.data + f->offset) = value;
        };
        set("isSaved", 0);
        set("despawnOnDeath", 1);
    }
}

// A clone record in active use: a loaded mod's (or Kiln's) definition with its record. Everything else that holds a
// record (a placeholder, an orphan, a definition whose registration failed after it took one, a mod that is gone) is
// reserved: records are never freed in a process.
bool live_record(const Def& d) {  // in use, a placeholder's too
    return d.section == KILN_GD_BUFFS && d.slot != UINT32_MAX && d.data && !d.orphan && d.state != "error" && !g_gone.count(d.owner);
}
bool active_record(const Def& d) { return live_record(d) && !d.placeholder; }

// What a receipt says now, from the definition of its GUID (or none).
void settle_receipt(const std::array<uint8_t, 16>& id, Receipt& r, const Def* d) {
    uint32_t disp = KILN_DEFINITION_REFUSED, slots = 0, code = r.code ? r.code : KILN_DEFINE_NOT_FOUND;
    std::string why = r.reason;
    if (d && d->reg_id == id) {
        const bool record = d->slot != UINT32_MAX;
        if (record && g_gone.count(d->owner)) {
            disp = KILN_DEFINITION_RETAINED, slots = 1, code = KILN_DEFINE_OWNER_INACTIVE;
            why = "the mod that defined it is not loaded; its record stays until the process ends";
        } else if (d->state == "error") {
            disp = record ? KILN_DEFINITION_RETAINED : KILN_DEFINITION_REFUSED, slots = record ? 1u : 0u;
            code = d->refusal ? d->refusal : KILN_DEFINE_GAME_REFUSED;
            why = d->problem;
        } else if (record && d->data && (d->state == "registered" || d->state == "pending")) {
            // pending with its record: a world stopped; the record stays in Kiln's collection and the next world reads it
            disp = KILN_DEFINITION_REGISTERED, slots = 1, code = KILN_DEFINE_NONE, why.clear();
        } else if (record) {
            // its record is taken and the world's registry is not there yet ("waiting"): never reported as free room
            disp = KILN_DEFINITION_RETAINED, slots = 1, code = KILN_DEFINE_NOT_READY;
            why = d->problem.empty() ? "its record is in Kiln's collection; the world's buff registry is not there yet" : d->problem;
        } else if (r.accepted) {
            disp = KILN_DEFINITION_ACCEPTED_NEXT_START, code = KILN_DEFINE_NONE, why.clear();
        } else {
            code = KILN_DEFINE_NOT_READY;
            why = d->problem.empty() ? "it waits for a world" : d->problem;
        }
    } else if (r.accepted) {
        disp = KILN_DEFINITION_ACCEPTED_NEXT_START, code = KILN_DEFINE_NONE, why.clear();  // its file is there for the next start
    } else if (d && r.code == 0) {
        code = KILN_DEFINE_SUPERSEDED, why = "a later definition of this GUID replaced it";
    } else if (!d && r.code == 0) {
        code = KILN_DEFINE_REMOVED, why = "the definition was removed";
    }
    if (code != KILN_DEFINE_NONE && why.empty()) why = "refused";
    if (disp != r.disposition || slots != r.slots || code != r.now_code || why != r.now_reason) {
        r.disposition = disp, r.slots = slots, r.now_code = code, r.now_reason = std::move(why);
        r.revision = 0;  // set by publish_budget
    }
}

// Publishes the budget and settles every receipt from what the copy holds now (g_mu held). The revision rises when a
// count, the capacity, the readiness or a receipt changed.
void publish_budget() {
    take_retired();
    KilnCapacityInfo n{};
    n.size = sizeof n;
    uint64_t kiln = 0;
    // Definition layers belong to Kiln, so retiring a code owner need not change any store byte.
    const bool check_retired = BM.capture_header && BM.retired_owners != g_gone.size();
    BM.retired_owners = g_gone.size();
    bool lost_saved_clone = false;
    BM.placeholders = 0;
    std::unordered_map<std::string, const Def*> by_guid;
    for (Def& d : g_defs) {
        if (d.refused_buff && g_gone.count(d.refused_buff->owner)) {
            lost_saved_clone |= d.keeps;
            stop_keeping(d);
            d.refused_buff.reset();
        }
        kiln += active_record(d);
        if (d.section == KILN_GD_BUFFS && d.placeholder && d.state == "registered") ++BM.placeholders;
        if (check_retired && d.section == KILN_GD_BUFFS && g_gone.count(d.owner) &&
            std::binary_search(BM.capture_slots.begin(), BM.capture_slots.end(), d.slot)) lost_saved_clone = true;
        if (d.section == KILN_GD_BUFFS && !g_receipts.empty()) by_guid.emplace(std::string(reinterpret_cast<const char*>(d.guid), 16), &d);
    }
    if (lost_saved_clone) {
        BM.capture_inputs = {};
        sync_buff_capture_locked();
        buff_slots_notify_content_changed();
    }
    if (BM.ok)
        kiln::capacity::publish(&n, BM.room, 0, kiln, BM.used >= kiln ? BM.used - kiln : UINT64_MAX, kiln::capacity::Scope::process(), 0,
                                BM.expanded);
    else
        kiln::capacity::not_ready(&n, KILN_CAPACITY_NOT_READY, kiln::capacity::Scope::process(), 0, false);
    std::lock_guard lock(g_rc_mu);
    bool receipts_changed = false;
    for (auto& [id, r] : g_receipts) {
        const auto it = by_guid.find(std::string(reinterpret_cast<const char*>(r.guid.data()), 16));
        settle_receipt(id, r, it == by_guid.end() ? nullptr : it->second);
        receipts_changed |= r.revision == 0;
    }
    KilnCapacityInfo old = g_budget;
    old.revision = 0;
    const bool same = old.size && std::memcmp(&old, &n, sizeof n) == 0;
    n.revision = same && !receipts_changed ? g_budget.revision : g_rev.next();
    g_budget = n;
    for (auto& [id, r] : g_receipts)
        if (r.revision == 0) r.revision = n.revision;
}

// Called under the clone lock. The server and hosted client consume the same item resource.
gjson sequence_registrations(const Def& d) {
    gjson worlds = gjson::object();
    for (uint32_t kind : {KILN_WORLD_SERVER, KILN_WORLD_CLIENT}) {
        const uintptr_t w = g_api->world(kind);
        if (!w) continue;
        const char* name = kind == KILN_WORLD_SERVER ? "server" : "client";
        if (d.worlds.count(w)) worlds[name] = {{"state", "registered"}};
        else if (auto f = d.sequence_failures.find(w); f != d.sequence_failures.end())
            worlds[name] = {{"state", "failed"}, {"reason", f->second.reason}, {"retryable", !f->second.permanent}};
        else if (!d.data && d.state == "error") worlds[name] = {{"state", "failed"}, {"reason", d.problem}, {"retryable", false}};
        else worlds[name] = {{"state", "pending"}};
    }
    return worlds;
}

// Report only the published selection. A held hook, failed table or unattached world saves no clones.
bool in_buff_capture(const Def& d) {
    return BM.capture_header && std::binary_search(BM.capture_slots.begin(), BM.capture_slots.end(), d.slot);
}

// Capture stores the ID, not its slot group. Remember which group and death rule the last good record used.
std::optional<uint8_t> saved_field(const Def& d, const char* name) {
    const TType* type = greg(KILN_GD_BUFFS).type;
    const TField* f = type ? type->field(name) : nullptr;
    uint8_t value;
    if (f && d.data && f->offset < BM.stride && rdv(d.data + f->offset, value)) return value;
    return {};
}

// One definition as definitions() lists it (store_mutex and g_mu held).
gjson listing(const Def& d) {
    char id[16];
    std::snprintf(id, sizeof id, "0x%08x", fnv1a(d.guid, 16));
    gjson x = {{"section", section_name(d.section)}, {"guid", guid_text(d.guid)}, {"id", id}, {"name", d.name}, {"base", d.base},
               {"owner", owner_label(d.owner)}, {"mod", d.mod}, {"source", d.source}, {"state", d.orphan ? "orphaned" : d.state},
               {"placeholder", d.placeholder}, {"worlds", d.worlds.size()}, {"version", d.version}, {"definition", d.body}};
    if (d.section == KILN_GD_SEQUENCES) {
        auto worlds = sequence_registrations(d);
        bool failed = false;
        std::string why;
        for (auto it = worlds.begin(); it != worlds.end(); ++it) {
            if (it.value()["state"] == "failed") { failed = true; why = it.key() + " world: " + it.value().value("reason", "registration failed"); }
        }
        x["registrations"] = std::move(worlds);
        if (!d.orphan) {
            if (failed) { x["state"] = "error"; x["error"] = why; }
        }
    }
    if (d.section == KILN_GD_BUFFS) {
        x["willSave"] = in_buff_capture(d);
        if (in_buff_capture(d)) {
            if (const auto slot = saved_field(d, "slot")) x["savedSlot"] = *slot;
            if (const auto death = saved_field(d, "despawnOnDeath")) x["savedDespawnOnDeath"] = *death != 0;
        }
    }
    if (d.data) x["address"] = d.data;
    if (!d.texts.empty()) x["texts"] = d.texts;
    if (!d.problem.empty() && !x.contains("error")) x["error"] = d.problem;
    if (!d.warnings.empty()) x["warnings"] = d.warnings;
    return x;
}

void register_def(Def& d, uintptr_t world) {
    PhaseTimer pt(PH_GD_REGISTER);
    const bool was_exported = d.state == "registered" || (d.section == KILN_GD_SEQUENCES && d.data);
    switch (d.section) {
        case KILN_GD_TEMPLATES:
            register_template(d, world);
            if (!d.texts.empty()) publish_texts(d);
            break;
        case KILN_GD_SEQUENCES: register_sequence(d, world); break;
        case KILN_GD_PERKS: register_perk(d, world); break;
        case KILN_GD_BUFFS: register_buff(d, world); break;
        default: break;
    }
    const bool exported = d.state == "registered" || (d.section == KILN_GD_SEQUENCES && d.data);
    if (was_exported != exported) ++g_export_changes;
}

}  // namespace

// ---- buffs: the mirror follows the game's records; buff GUIDs ----
void buffs_sync() {
    std::lock_guard lock(g_mu);
    // No registry reads Kiln's copy yet: the first header syncs it (build_header). Every 25 steps for as long as the world runs
    // (clones_tick): the Buff room hears of it only when a record changed.
    if (BM.ok && BM.header && sync_game_records()) {
        BM.capture_inputs = {};  // also follow game changes outside the store
        buff_slots_notify_content_changed();
    }
    if (!g_batch) sync_buff_capture_locked();
}

std::unordered_set<uint32_t> saved_buff_clones_locked(std::unordered_set<uint32_t>& placeholders) {
    std::lock_guard lock(g_mu);
    // The slot policy can hear of a store flush before the next periodic sync. Share capture's one pass.
    sync_buff_capture_locked();
    std::unordered_set<uint32_t> ids;
    ids.reserve(BM.capture_slots.size());
    for (uint32_t slot : BM.capture_slots) ids.insert(BM.ids[slot]);
    if (BM.placeholders && !ids.empty())
        for (const Def& d : g_defs)
            if (d.keeps && in_buff_capture(d)) placeholders.insert(BM.ids[d.slot]);
    return ids;
}

void buff_guid_note(const uint8_t g[16]) {
    std::array<uint8_t, 16> a;
    std::memcpy(a.data(), g, 16);
    std::lock_guard lock(g_bg_mu);
    g_buff_guids.emplace(fnv1a(g, 16), a);
}

bool buff_guid(uint32_t id, uint8_t out[16]) {
    {
        std::lock_guard lock(g_bg_mu);
        if (auto it = g_buff_guids.find(id); it != g_buff_guids.end()) {
            std::memcpy(out, it->second.data(), 16);
            return true;
        }
    }
    configs_scan();  // once per world: the references in the game data
    std::lock_guard lock(g_bg_mu);
    auto it = g_buff_guids.find(id);
    if (it == g_buff_guids.end()) return false;
    std::memcpy(out, it->second.data(), 16);
    return true;
}

namespace {
bool attach_sequence(Def& d, uintptr_t world) {
    if (!ensure_seq(d, world)) return false;
    for (uint32_t kind : {KILN_WORLD_SERVER, KILN_WORLD_CLIENT}) {
        auto w = g_api->world(kind);
        if (w && !d.worlds.count(w)) return false;
    }
    d.state = "registered";
    d.problem.clear();
    return true;
}
// A host's content reset follows the server. The client registry can go away independently,
// and the next client world may reuse the same address.
void KILN_CALL on_client_world(const KilnWorldEvent* ev, void*) {
    if (!ev || ev->event != KILN_WORLD_STOPPING || ev->kind != KILN_WORLD_CLIENT || !ev->world) return;
    std::lock_guard lock(g_mu);
    const auto forget = [&](Def& d) {
        d.worlds.erase(ev->world);
        d.sequence_failures.erase(ev->world);
    };
    for (auto& [id, d] : g_animation_sequences) forget(d);
    for (Def& d : g_defs)
        if (d.section == KILN_GD_SEQUENCES || d.section == KILN_GD_PERKS) forget(d);
    std::erase_if(g_seq_maps, [&](const IdMap& m) { return m.world == ev->world; });
    std::erase_if(g_perk_maps, [&](const IdMap& m) { return m.world == ev->world; });
    std::erase_if(g_perk_rooms, [&](const PerkRoom& r) { return r.world == ev->world; });
    std::erase_if(g_perk_old, [&](const PerkOld& p) { return p.world == ev->world; });  // the world's allocator goes with it
    g_perk_old_n.store(static_cast<uint32_t>(g_perk_old.size()), std::memory_order_relaxed);
    std::erase_if(g_seq_rooms, [&](const MapRoom& r) { return r.world == ev->world; });
    std::erase_if(g_seq_old, [&](const MapOld& p) { return p.world == ev->world; });
    g_seq_old_n.store(static_cast<uint32_t>(g_seq_old.size()), std::memory_order_relaxed);
    template_flags::forget_world(ev->world);
}

// A client that hosts: the server world is kiln.content's, but the client world of the same process creates the
// replicated entities and needs the clones too (templates: its own init registers clones served before it starts;
// this covers clones defined later; perks: its own PerkRegistry; buffs: its own BuffRegistry pointer). On the client
// world's thread.
void KILN_CALL on_client_pre(const KilnTickInfo* tick, void*) {
    // a replaced perk or sequence table to free (every Pre looks, a load each)
    const bool old = g_perk_old_n.load(std::memory_order_relaxed) != 0 || g_seq_old_n.load(std::memory_order_relaxed) != 0;
    const bool flags_due = template_flags::has_pending_client();
    if (tick->step % 25 != 11 && !old && !flags_due) return;
    const uintptr_t cw = g_api->world(KILN_WORLD_CLIENT);
    if (!cw || !g_api->world(KILN_WORLD_SERVER)) return;  // joined clients already run clones_tick
    const QuietPoint quiet(cw);  // the client world's Pre: its perk and sequence maps may grow here
    std::lock_guard l1(store_mutex());
    std::lock_guard lock(g_mu);
    if (old) perk_old_free(), seq_old_free();
    if (tick->step % 25 != 11) {
        if (flags_due) template_flags::flush_client(cw);
        return;
    }
    register_animation_sequences(cw);
    for (Def& d : g_defs) {
        if (d.section == KILN_GD_SEQUENCES && d.data) {
            attach_sequence(d, cw);
            continue;
        }
        if (d.state == "registered" && d.data && !d.worlds.count(cw)) {
            std::string err;
            const std::string before = d.problem;  // tried again every 25 steps: a refusal is logged when its reason is new
            if (d.section == KILN_GD_TEMPLATES) ensure_info(d, cw, d.base);
            else if (d.section == KILN_GD_SEQUENCES) ensure_seq(d, cw);
            else if (d.section == KILN_GD_PERKS) ensure_perk(d, cw);
            else if (d.section == KILN_GD_BUFFS) {
                if (buff_world(cw, &err)) d.worlds.insert(cw), probe_buff(d, cw);
                else LOGD("gamedata: buff %s in the client world: %s", d.name.c_str(), err.c_str());
                continue;
            }
            if (d.worlds.count(cw)) d.problem.clear();  // in the client world now: an earlier refusal's reason is stale
            else if (d.section == KILN_GD_PERKS && d.state == "error" && d.problem != before)
                LOGW("gamedata: %s %s in the client world: %s", section_name(d.section), d.name.c_str(), d.problem.c_str());
            d.state = "registered";
        }
    }
    if (template_flags::has_pending_client()) template_flags::flush_client(cw);
}

// ---- stock perk & buff entry texts: world-scoped lookup over live PerkRegistry / BuffRegistry ----------
// The stage asks for layout proof before build_sections initializes the world resource reader.
// Only the client world step uses res_data and res_list. Do not enumerate game assets at startup.
bool gd_text_loca_field(const TType* t, const char* name, uint32_t* out_off) {
    const TField* f = t ? t->field(name) : nullptr;
    if (!f || f->offset > t->size || t->size - f->offset < sizeof(KilnAssetKey::guid)) return false;
    const TType* ft = f->type();
    const TType* r = ft ? ft->resolved() : nullptr;
    if (!r || r->size != sizeof(KilnAssetKey::guid) || r->kind != K_REF || r->name != "keen::ObjectReference<keen::LocaTag>") return false;
    *out_off = f->offset;
    return true;
}

struct BuffCollSpec {
    const TType* ct = nullptr;
    const TType* bt = nullptr;
    uint32_t f_entries = 0, f_keys = 0, f_values = 0, f_buffs = 0;
    uint32_t stride = 0, id_off = UINT32_MAX, name_off = UINT32_MAX, desc_off = UINT32_MAX;
};

bool gd_buff_coll_spec(BuffCollSpec* out, std::string* why) {
    *out = {};
    if (!g_can_get_buff || g_buff_slot_sig < 0)
        return *why = "the game buff collection lookup is not verified", false;
    const TType* bt = type_named("keen::BuffType");
    const TType* ct = type_named("keen::BuffTypeCollectionResource");
    if (!bt || bt->kind != K_STRUCT || bt->size < 32 || bt->size % 8 != 0)
        return *why = "keen::BuffType layout is not verified on this build", false;
    const TField* fid = bt->field("buffTypeId");
    const TType* ft_id = fid && fid->type() ? fid->type()->resolved() : nullptr;
    if (!fid || !ft_id || ft_id->size != sizeof(uint32_t) || ft_id->kind != K_STRUCT || ft_id->name != "keen::HashKey32" ||
        fid->offset > bt->size - sizeof(uint32_t))
        return *why = "unverified buffTypeId identity field", false;
    uint32_t name_off = UINT32_MAX, desc_off = UINT32_MAX;
    const bool has_name = gd_text_loca_field(bt, "name", &name_off);
    const bool has_desc = gd_text_loca_field(bt, "description", &desc_off);
    auto overlaps = [](uint32_t a, uint32_t aw, uint32_t b, uint32_t bw) { return a < b + bw && b < a + aw; };
    if (has_name && overlaps(name_off, 16, fid->offset, 4)) name_off = UINT32_MAX;
    if (has_desc && overlaps(desc_off, 16, fid->offset, 4)) desc_off = UINT32_MAX;
    if (name_off != UINT32_MAX && desc_off != UINT32_MAX && overlaps(name_off, 16, desc_off, 16))
        return *why = "buff text tag fields overlap", false;
    if (name_off == UINT32_MAX && desc_off == UINT32_MAX)
        return *why = "neither buff text field is verified", false;
    if (!ct || ct->kind != K_STRUCT)
        return *why = "keen::BuffTypeCollectionResource is not in the reflection", false;
    const TField* fm = ct->field("buffMap");
    const TField* fb = ct->field("buffs");
    const TType* mt = fm && fm->type() ? fm->type()->resolved() : nullptr;
    const TField* me = mt ? mt->field("entries") : nullptr;
    const TField* mk = mt ? mt->field("keys") : nullptr;
    const TField* mv = mt ? mt->field("values") : nullptr;
    if (!fm || !fb || !mt || mt->kind != K_STRUCT || mt->name != "keen::BuffTypeMap" || !me || !mk || !mv)
        return *why = "the buff collection map layout is not in the reflection", false;
    auto is_array = [](const TField* f, const char* type) {
        const TType* r = f->type() ? f->type()->resolved() : nullptr;
        return r && r->kind == K_BLOBARRAY && r->size == 8 && r->name == type;
    };
    if (!is_array(fb, "keen::BlobArray<keen::BuffType>") || !is_array(me, "keen::BlobArray<keen::StaticHashMapEntry>") ||
        !is_array(mk, "keen::BlobArray<keen::BuffTypeId>") || !is_array(mv, "keen::BlobArray<keen::uint32>"))
        return *why = "the buff collection arrays are unverified", false;
    if (fm->offset > ct->size || mt->size > ct->size - fm->offset || fb->offset > ct->size || ct->size - fb->offset < 8 ||
        overlaps(fm->offset, mt->size, fb->offset, 8) || mt->size < 24 ||
        me->offset > mt->size - 8 || mk->offset > mt->size - 8 || mv->offset > mt->size - 8 ||
        overlaps(me->offset, 8, mk->offset, 8) || overlaps(me->offset, 8, mv->offset, 8) || overlaps(mk->offset, 8, mv->offset, 8))
        return *why = "the buff collection fields overlap or exceed the reflected layout", false;
    const uint32_t f_entries = fm->offset + me->offset;
    const uint32_t f_keys = fm->offset + mk->offset;
    const uint32_t f_values = fm->offset + mv->offset;
    const uint32_t f_buffs = fb->offset;
    out->ct = ct;
    out->bt = bt;
    out->f_entries = f_entries;
    out->f_keys = f_keys;
    out->f_values = f_values;
    out->f_buffs = f_buffs;
    out->stride = bt->size;
    out->id_off = fid->offset;
    out->name_off = name_off;
    out->desc_off = desc_off;
    return true;
}

bool gd_text_layout(uint8_t reg_kind, GameTextSlotLayout* out) {
    *out = {};
    const KilnAssetsApi* A = assets_api();
    if (!res_ready() && (!assets_ok(A) || !A->resource_list)) {
        out->why = "kiln.assets resource lookup is unavailable";
        return false;
    }
    if (reg_kind == kGameTextPerks) {
        if (g_perk_grow != 1 || g_perkreg_map <= 0) {
            out->why = "the perk map layout is not verified";
            return false;
        }
        const TType* pt = type_named("keen::Perk");
        if (!pt || pt->kind != K_STRUCT || pt->size < 32) {
            out->why = "keen::Perk layout is not verified on this build";
            return false;
        }
        uint32_t name_off = UINT32_MAX, desc_off = UINT32_MAX;
        const bool has_name = gd_text_loca_field(pt, "name", &name_off);
        const bool has_desc = gd_text_loca_field(pt, "description", &desc_off);
        auto overlaps = [](uint32_t a, uint32_t aw, uint32_t b, uint32_t bw) { return a < b + bw && b < a + aw; };
        if (const TField* dbg = pt->field("debugName")) {
            if (has_name && overlaps(name_off, 16, dbg->offset, 8)) name_off = UINT32_MAX;
            if (has_desc && overlaps(desc_off, 16, dbg->offset, 8)) desc_off = UINT32_MAX;
        }
        if (name_off != UINT32_MAX && desc_off != UINT32_MAX && overlaps(name_off, 16, desc_off, 16)) {
            out->why = "perk text tag fields overlap";
            return false;
        }
        if (name_off == UINT32_MAX && desc_off == UINT32_MAX) {
            out->why = "neither perk text field is verified";
            return false;
        }
        out->ok = true;
        out->size = pt->size;
        out->id_off = UINT32_MAX;
        out->name_off = name_off;
        out->desc_off = desc_off;
        return true;
    }
    if (reg_kind == kGameTextBuffs) {
        BuffCollSpec spec;
        if (!gd_buff_coll_spec(&spec, &out->why)) return false;
        out->ok = true;
        out->size = spec.stride;
        out->id_off = spec.id_off;
        out->name_off = spec.name_off;
        out->desc_off = spec.desc_off;
        return true;
    }
    out->why = "unsupported gamedata text registry";
    return false;
}

bool gd_map_lookup(uintptr_t map, uint32_t key, uint64_t* value, uint32_t* count_out = nullptr) {
    MapView m;
    if (!map_view(map, &m)) return false;
    if (count_out) *count_out = m.count;
    if (!m.count) {
        *value = 0;
        return true;
    }
    uint64_t i = key & (m.cap - 1);
    for (uint64_t n = 0; n < m.cap; ++n) {
        uint64_t word = 0;
        if (!rd(reinterpret_cast<uintptr_t>(m.bits) + (i >> 6) * 8, &word, 8)) return false;
        if (!((word >> (i & 63)) & 1)) {
            *value = 0;
            return true;
        }
        uint32_t k = 0;
        if (!rd(reinterpret_cast<uintptr_t>(m.keys) + i * 4, &k, 4)) return false;
        if (k == key) {
            uint64_t v = 0;
            if (!rd(reinterpret_cast<uintptr_t>(m.values) + i * 8, &v, 8)) return false;
            *value = v;
            return true;
        }
        i = i + 1 < m.cap ? i + 1 : 0;
    }
    *value = 0;
    return true;
}

// The verified perk-map header stays in the singleton when its arrays grow. Resolve it afresh
// on each access. Never infer an offset from a partial match or retain a map across worlds.
uintptr_t gd_text_perk_map(uintptr_t world) {
    if (!g_api || !g_api->singleton || g_perk_grow != 1 || g_perkreg_map <= 0) return 0;
    const uintptr_t reg = g_api->singleton(world, KilnStr{"PerkRegistry", 12});
    return reg && uintptr_t(g_perkreg_map) <= UINTPTR_MAX - reg ? reg + uintptr_t(g_perkreg_map) : 0;
}

bool gd_buff_static_find(uintptr_t coll, const BuffCollSpec& spec, uint32_t id, uint32_t* idx_out,
                         uintptr_t* buffs_ptr_out, uint32_t* buffs_count_out) {
    uintptr_t ed = 0, kd = 0, vd = 0, bd = 0;
    uint32_t buckets = 0, kn = 0, vn = 0, bn = 0;
    if (!blob_array(coll + spec.f_entries, &ed, &buckets) || !buckets || (buckets & (buckets - 1)) ||
        !blob_array(coll + spec.f_keys, &kd, &kn) || !blob_array(coll + spec.f_values, &vd, &vn) ||
        !blob_array(coll + spec.f_buffs, &bd, &bn) || !ed || !kd || !vd || !bd || !bn || kn != vn || kn > bn)
        return false;
    if (buffs_ptr_out) *buffs_ptr_out = bd;
    if (buffs_count_out) *buffs_count_out = bn;
    const uint32_t b = id & (buckets - 1);
    uint32_t start = 0, count = 0;
    if (!rdv(ed + static_cast<uintptr_t>(b) * 8, start) || !rdv(ed + static_cast<uintptr_t>(b) * 8 + 4, count) ||
        uint64_t{start} + count > kn)
        return false;
    bool found = false;
    for (uint32_t k = start; k < start + count; ++k) {
        uint32_t key = 0;
        if (!rdv(kd + static_cast<uintptr_t>(k) * 4, key)) return false;
        if (key != id) continue;
        uint32_t idx = 0;
        if (found || !rdv(vd + static_cast<uintptr_t>(k) * 4, idx) || idx >= bn) return false;
        *idx_out = idx;
        found = true;
    }
    return found;
}

bool gd_buff_live_colls_locked(uintptr_t client_world, const BuffCollSpec& spec, const uint8_t guid[16], uintptr_t* stock_coll_out,
                               uintptr_t* orig_ptr_out, uint32_t* stock_n_out, uintptr_t* live_coll_out,
                               bool* mirrored_out, bool* transient, std::string* why) {
    *transient = false;
    if (!res_ready()) {
        *transient = true;
        *why = "the world's game data is not ready yet";
        return false;
    }
    uint64_t bytes = 0;
    const uintptr_t stock_coll = guid ? res_data(guid, spec.ct->hash, &bytes) : 0;
    uintptr_t orig_ptr = 0;
    uint32_t stock_n = 0;
    if (!stock_coll || bytes < spec.ct->size || !blob_array(stock_coll + spec.f_buffs, &orig_ptr, &stock_n) ||
        !stock_n || orig_ptr < stock_coll || orig_ptr - stock_coll > bytes ||
        uint64_t{stock_n} * spec.stride > bytes - (orig_ptr - stock_coll)) {
        *why = "the game's buff collection is not readable";
        return false;
    }
    const uintptr_t reg = g_api && g_api->singleton ? g_api->singleton(client_world, KilnStr{"BuffRegistry", 12}) : 0;
    if (!reg) {
        *transient = true;
        *why = "no BuffRegistry in this world yet";
        return false;
    }
    uintptr_t coll = 0;
    if (g_buff_slot_sig < 0 || uintptr_t(g_buff_slot_sig) > UINTPTR_MAX - reg ||
        !rdv(reg + uintptr_t(g_buff_slot_sig), coll) || !coll) {
        *transient = true;
        *why = "the BuffRegistry has not loaded its buff collection yet";
        return false;
    }
    if (coll != stock_coll && !(BM.ok && BM.headers.count(coll))) {
        *why = "the BuffRegistry does not point at a verified buff collection";
        return false;
    }
    const bool mirrored = coll != stock_coll;
    if (mirrored) {
        uintptr_t live_ptr = 0;
        uint32_t live_n = 0;
        if (!BM.ok || BM.coll != stock_coll || BM.orig != orig_ptr || BM.n != stock_n || BM.stride != spec.stride ||
            !blob_array(coll + spec.f_buffs, &live_ptr, &live_n) || live_ptr != BM.array || live_n < BM.n || live_n > BM.cap) {
            *why = "Kiln's buff collection mirror does not match the game's collection";
            return false;
        }
    }
    *stock_coll_out = stock_coll;
    *orig_ptr_out = orig_ptr;
    *stock_n_out = stock_n;
    *live_coll_out = coll;
    *mirrored_out = mirrored;
    return true;
}

bool gd_text_resolve(uint8_t reg_kind, uintptr_t client_world, uint32_t num, const uint8_t guid[16],
                     GameTextEntryLoc* out, bool* transient, std::string* why) {
    *out = {};
    *transient = false;
    why->clear();
    if (!client_world || !num) {
        *why = "missing client world or numeric identity";
        return false;
    }
    std::lock_guard lock(g_mu);
    if (reg_kind == kGameTextPerks) {
        if (g_perk_grow != 1 || g_perkreg_map <= 0) {
            *why = "the perk map layout is not verified";
            return false;
        }
        const TType* pt = type_named("keen::Perk");
        if (!pt || pt->kind != K_STRUCT || pt->size < 32) {
            *why = "keen::Perk layout is not verified";
            return false;
        }
        if (!guid || fnv1a(guid, 16) != num) {
            *why = "the perk's GUID does not match its numeric id";
            return false;
        }
        if (find_def(guid) != g_defs.end()) {
            *why = "the perk id belongs to a mod clone, not a game perk";
            return false;
        }
        if (!res_ready()) {
            *transient = true;
            *why = "the world's game data is not ready yet";
            return false;
        }
        uint64_t res_sz = 0;
        const uintptr_t res_addr = res_data(guid, pt->hash, &res_sz);
        if (!res_addr || res_sz < pt->size) {
            *why = "the game perk's resource is not readable";
            return false;
        }
        const uintptr_t map = gd_text_perk_map(client_world);
        uint64_t live_ptr = 0;
        uint32_t count = 0;
        if (!map || !gd_map_lookup(map, num, &live_ptr, &count)) {
            *transient = true;
            *why = "the perk registry's map is not readable";
            return false;
        }
        if (!count) {
            *transient = true;
            *why = "the perk registry has not loaded yet";
            return false;
        }
        if (!live_ptr) {
            *why = "the game perk is not in this world's perk registry";
            return false;
        }
        if (static_cast<uintptr_t>(live_ptr) != res_addr) {
            *why = "the perk id now belongs to a different record";
            return false;
        }
        out->table = map;
        out->record = res_addr;
        out->orig = 0;
        out->mirrored = false;
        return true;
    }
    if (reg_kind == kGameTextBuffs) {
        BuffCollSpec spec;
        if (!gd_buff_coll_spec(&spec, why)) return false;
        uintptr_t stock_coll = 0, orig_ptr = 0, live_coll = 0;
        uint32_t stock_n = 0;
        bool mirrored = false;
        if (!gd_buff_live_colls_locked(client_world, spec, guid, &stock_coll, &orig_ptr, &stock_n, &live_coll, &mirrored, transient, why))
            return false;
        uint32_t live_idx = 0, live_bn = 0;
        uintptr_t live_ptr = 0;
        if (!gd_buff_static_find(live_coll, spec, num, &live_idx, &live_ptr, &live_bn)) {
            *why = "the game buff is not in this world's buff registry";
            return false;
        }
        if (live_idx >= stock_n) {
            *why = "the buff id belongs to a mod clone, not a game buff";
            return false;
        }
        uint32_t stock_idx = 0;
        if (!gd_buff_static_find(stock_coll, spec, num, &stock_idx, nullptr, nullptr) || stock_idx != live_idx) {
            *why = "the buff id's index no longer matches the game's buff collection";
            return false;
        }
        const uintptr_t live_rec = live_ptr + static_cast<uintptr_t>(live_idx) * spec.stride;
        const uintptr_t orig_rec = orig_ptr + static_cast<uintptr_t>(stock_idx) * spec.stride;
        uint32_t live_id = 0, orig_id = 0;
        if (!rdv(live_rec + spec.id_off, live_id) || live_id != num || !rdv(orig_rec + spec.id_off, orig_id) || orig_id != num) {
            *why = "the buff record is unreadable or its buffTypeId changed";
            return false;
        }
        out->table = live_ptr;
        out->record = live_rec;
        out->orig = orig_rec;
        out->mirrored = mirrored;
        return true;
    }
    *why = "unsupported gamedata text registry";
    return false;
}

bool gd_text_buff_coll_guid(uint8_t out[16]) {
    const TType* ct = type_named("keen::BuffTypeCollectionResource");
    std::vector<std::array<uint8_t, 16>> guids;
    if (!ct || !res_list(ct->hash, &guids) || guids.size() != 1 || guids.front() == std::array<uint8_t, 16>{}) return false;
    std::memcpy(out, guids.front().data(), 16);
    return true;
}

bool gd_text_collect_tags(uint8_t reg_kind, uintptr_t client_world, std::unordered_set<uint32_t>* tags) {
    if (!client_world || !tags) return false;
    std::lock_guard lock(g_mu);
    if (reg_kind == kGameTextPerks) {
        GameTextSlotLayout lay;
        if (!gd_text_layout(kGameTextPerks, &lay)) return false;
        const uintptr_t map = gd_text_perk_map(client_world);
        std::vector<uint32_t> keys;
        std::vector<uint64_t> vals;
        if (!map || !map_read(map, &keys, &vals) || vals.empty()) return false;
        for (const uint64_t addr : vals) {
            if (!addr) return false;
            for (const uint32_t off : {lay.name_off, lay.desc_off}) {
                if (off == UINT32_MAX) continue;
                uint8_t g[16];
                if (!rd(static_cast<uintptr_t>(addr) + off, g, sizeof g)) return false;
                tags->insert(fnv1a(g, sizeof g));
            }
        }
        return true;
    }
    if (reg_kind == kGameTextBuffs) {
        BuffCollSpec spec;
        std::string why;
        uint8_t guid[16];
        if (!gd_buff_coll_spec(&spec, &why) || !gd_text_buff_coll_guid(guid)) return false;
        uintptr_t stock_coll = 0, orig_ptr = 0, live_coll = 0;
        uint32_t stock_n = 0;
        bool mirrored = false;
        bool transient = false;
        if (!gd_buff_live_colls_locked(client_world, spec, guid, &stock_coll, &orig_ptr, &stock_n, &live_coll, &mirrored, &transient, &why))
            return false;
        uintptr_t live_ptr = 0;
        uint32_t live_n = 0;
        if (!blob_array(live_coll + spec.f_buffs, &live_ptr, &live_n) || !live_ptr || !live_n) return false;
        auto scan_array = [&](uintptr_t base, uint32_t count) -> bool {
            for (uint32_t i = 0; i < count; ++i) {
                const uintptr_t rec = base + static_cast<uintptr_t>(i) * spec.stride;
                for (const uint32_t off : {spec.name_off, spec.desc_off}) {
                    if (off == UINT32_MAX) continue;
                    uint8_t g[16];
                    if (!rd(rec + off, g, sizeof g)) return false;
                    tags->insert(fnv1a(g, sizeof g));
                }
            }
            return true;
        };
        if (!scan_array(live_ptr, live_n)) return false;
        if (live_ptr != orig_ptr && !scan_array(orig_ptr, stock_n)) return false;
        return true;
    }
    return false;
}

}  // namespace

// Kiln's Pre of `world` on this thread: the perk map of that world may grow inside it ("perk room" above).
QuietPoint::QuietPoint(uintptr_t world) : prev_(g_quiet_world), prev_id_(g_quiet_id) {
    g_quiet_world = world;
    g_quiet_id = ++g_quiet_seq;  // every Pre has a number of its own: a table a growth replaced is freed in a later one
    ++g_quiet_depth;
}
QuietPoint::~QuietPoint() {
    g_quiet_world = prev_;
    g_quiet_id = prev_id_;
    --g_quiet_depth;
}

std::map<std::array<uint8_t, 16>, CreatureDef> creature_defs(uint32_t section) {
    std::lock_guard l1(store_mutex());  // before g_mu, as everywhere: owner_label below takes it
    std::lock_guard lock(g_mu);
    std::map<std::array<uint8_t, 16>, CreatureDef> out;
    for (const Def& d : g_defs)
        if (d.section == section && d.data) out.emplace(guid_key(d.guid), CreatureDef{d.mod, owner_label(d.owner) == "server sync"});
    if (section == KILN_GD_SEQUENCES)
        for (const auto& [id, d] : g_animation_sequences) out.emplace(guid_key(d.guid), CreatureDef{{}, false, true});
    return out;
}

size_t clones_template_defs(size_t* built) {
    std::lock_guard l1(store_mutex());
    std::lock_guard lock(g_mu);
    size_t n = 0, have = 0;
    for (const Def& d : g_defs)
        if (d.section == KILN_GD_TEMPLATES) ++n, have += d.data != 0 ? 1 : 0;
    if (built) *built = have;
    return n;
}

SequenceRoom clones_sequence_room(uintptr_t world) {
    std::lock_guard l1(store_mutex());
    std::lock_guard lock(g_mu);
    SequenceRoom out;
    std::string err;
    const uintptr_t map = g_seq_room_on.load(std::memory_order_relaxed) && seq_grow_ready() ? seq_map_of(world, &err) : 0;
    MapView m;
    if (!map || !map_view(map, &m)) return out;
    bool failed = false;  // a growth of this world's was refused: the list stays as it is
    for (const MapRoom& r : g_seq_rooms)
        if (r.world == world && r.map == map) out.grown = r.grows != 0, failed = !r.failed.empty();
    uintptr_t allocator = 0;
    if (!failed && !map_strange(seq_kind(), world, map, m.cap, &allocator)) out.grows_to = kPerkMapMaxSlots / 2;
    return out;
}

void clones_sequence_room_switch(bool on) {
    std::lock_guard lock(g_mu);
    g_seq_room_on.store(on, std::memory_order_relaxed);
    if (g_seq_grow >= 0) report_seq_room();  // not decided yet: seq_grow_ready reports it
}

uintptr_t creature_sequence_map(uintptr_t world) {
    std::lock_guard l1(store_mutex());
    std::lock_guard lock(g_mu);
    std::string err;
    return seq_map_of(world, &err);
}

void clones_boot() {
    if (!gf::bound() && g_api) gf::bind_from(g_api);
    g_defs_owner = g_api->owner_create(KilnStr{"gamedata:definitions", 20});
    set_owner_label(g_defs_owner, "gamedata definitions");
    g_templates = g_api->feature(KilnStr{"gamedata.template_clones", 24}) &&
                  gf::gamedata::registerTemplateInfo::is_resolved() &&
                  g_api->constant(KilnStr{"world.storage", 13}, &g_storage) == KILN_OK &&
                  g_api->constant(KilnStr{"gamedata/tmpl.array", 19}, &g_tarr) == KILN_OK &&
                  g_api->constant(KilnStr{"gamedata/tarr.cap", 17}, &g_tcap) == KILN_OK &&
                  g_api->constant(KilnStr{"gamedata/tarr.count", 19}, &g_tcount) == KILN_OK;
    g_can_get_buff = gf::gamedata::getBuffType::is_resolved();
    int64_t slot = -1;
    if (g_api->constant(KilnStr{"gamedata/buffreg.collection", 27}, &slot) == KILN_OK) g_buff_slot_sig = slot;
    if (g_api->side() == KILN_SIDE_CLIENT) {
        KilnHandle h = 0;
        if (g_api->subscribe_world(g_owner, &on_client_world, nullptr, &h) != KILN_OK)
            LOGW("gamedata: no client world notifications for sequence registry cleanup");
        g_api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_pre, nullptr, &h);
    }
    report_buff_room();
    perk_grow_ready();  // decides once (sigdb is resolved by now) and reports gamedata.perk_room
    perk_free_ready();
    seq_grow_ready();   // the same for gamedata.sequence_room
    seq_free_ready();
    // Link only when the clone service boots. Standalone map users do not need the resource reader.
    static GameTextGdOps text_ops;
    text_ops = {&gd_text_layout, &gd_text_resolve, &gd_text_collect_tags, &gd_text_buff_coll_guid};
    kc::g_game_text_gd_ops = &text_ops;
    // the owners whose clones' records become reserved when they go (see g_retired)
    if (const auto* hooks = static_cast<const KilnHooksApi*>(g_api->service(KilnStr{KILN_HOOKS_SERVICE, sizeof(KILN_HOOKS_SERVICE) - 1}, 1));
        hooks && hooks->header.size >= offsetof(KilnHooksApi, subscribe_owner_retiring) + sizeof(void*) && hooks->subscribe_owner_retiring) {
        KilnHandle h = 0;
        if (hooks->subscribe_owner_retiring(g_owner, &on_owner_retiring, nullptr, &h) != KILN_OK)
            LOGW("gamedata: kiln.hooks refused the owner-retiring subscription: a gone mod's buff clones count as in use until kiln.content sees it go");
    }
    if (g_api->register_service)
        g_api->register_service(g_owner, KilnStr{kiln::animation::service, sizeof(kiln::animation::service) - 1}, &kAnimationBridge);
    pending_replay();  // freeze prior-process requests now; admit once the host supplies loaded mods
    LOGI("gamedata: template clones %s; sequence, perk and buff clones on (the game's buff lookup %s); the perk list %s%s",
         g_templates ? "on" : "OFF (gamedata.template_clones not resolved)", g_can_get_buff ? "resolved for the self-check" : "not resolved",
         g_perk_grow == 1 ? (g_perk_free == 1 ? "grows when mods need more room (the tables it replaces are freed a step later)"
                                               : ("grows when mods need more room (the tables it replaces stay allocated: " + g_perk_free_off + ")").c_str())
                          : (g_perk_grow_off + " [" + g_perk_grow_detail + "]").c_str(),
         g_seq_grow == 1 ? "" : ("; " + g_seq_grow_off + " [" + g_seq_grow_detail + "]").c_str());
}

// Every definition, in turns of about 10 ms of the store lock: a game thread that needs it (a drop table the game loads) waits one turn
// at most, and each turn writes once.
void clones_world_ready(uintptr_t world, uint32_t) {
    {
        // The buff room is reserved as soon as the game's collection is known, before any mod spends a slot (chapter 17.2
        // section 5): the budget is ready before the first clone. Until a clone exists the registries read the game's own
        // collection; the copy costs its block of near memory and nothing per step.
        std::lock_guard l1(store_mutex());
        std::lock_guard lock(g_mu);
        if (const GRegistry& B = greg(KILN_GD_BUFFS); !BM.tried && B.type && B.available) {
            std::string err;
            mirror_init(&err);
        } else if (!BM.tried) {
            report_buff_room("the game's buff collection is not readable in this world (its reflection): no buff clones");
        }
    }
    size_t i = 0;
    for (bool more = true; more;) {
        std::lock_guard l1(store_mutex());
        std::lock_guard lock(g_mu);
        const auto t0 = std::chrono::steady_clock::now();
        g_batch = true;
        while (i < g_defs.size()) {
            register_def(g_defs[i++], world);
            if (std::chrono::steady_clock::now() - t0 > std::chrono::milliseconds(10)) break;
        }
        more = i < g_defs.size();
        batch_finish(world, !more);  // the buff header once, after the last turn
        g_batch = false;
    }
    std::lock_guard l1(store_mutex());
    std::lock_guard lock(g_mu);
    register_animation_sequences(world);
    pending_settle();
    if (const auto done = template_room::bridge().world_registered.load(std::memory_order_acquire)) done();
}

void clones_world_reset() {
    std::lock_guard store_lock(store_mutex());  // export fingerprints and mutation progress are sampled under this lock
    std::lock_guard lock(g_mu);
    if (std::any_of(g_defs.begin(), g_defs.end(), [](const Def& d) { return d.state == "registered"; })) ++g_export_changes;
    g_defs_layered.clear();  // the store forgets every layer with the world
    for (Def& d : g_defs) {
        stop_keeping(d);
        if (auto original = d.refused_buff) {
            const auto slot = d.slot;
            const auto version = d.version;
            d = *original;
            d.slot = slot;
            d.version = version + 1;
            ++g_export_changes;
        }
        if (d.state == "registered" || d.state == "waiting") d.state = "pending";  // the next world registers them again
        if (d.section == KILN_GD_SEQUENCES && d.data) { d.state = "pending"; d.problem.clear(); }
        d.sequence_failures.clear();
        if (d.section != KILN_GD_BUFFS) d.room_note.clear();  // a buff's is about its record, which stays
        d.worlds.clear();  // a new world may get the same address
        d.probed.clear();
        d.lookup_found.clear();
    }
    for (auto& [id, definition] : g_animation_sequences) {
        definition.worlds.clear();
        definition.sequence_failures.clear();
    }
    g_seq_maps.clear();
    g_perk_maps.clear();
    g_perk_rooms.clear();
    g_perk_old.clear();  // the world's allocator goes with the world: a table not freed yet is left to it
    g_perk_old_n.store(0, std::memory_order_relaxed);
    g_perk_wait.store(0, std::memory_order_relaxed);
    g_seq_rooms.clear();
    g_seq_old.clear();
    g_seq_old_n.store(0, std::memory_order_relaxed);
    g_seq_wait.store(0, std::memory_order_relaxed);
    BM.worlds.clear();
    BM.capture_inputs = {};
    clear_buff_capture();
    ++BM.capture_generation;
    template_flags::reset_worlds();
    publish_budget();  // the records stay (the next world reads them): the budget changes only where a state did
}

// What this Pre of the world does besides the full pass every 25th step. A few flags, one relaxed load each, are all a Pre
// that has nothing to do pays: a perk or a sequence that went "waiting" for a quiet point is registered at this Pre, the
// quiet point it waited for (a joining client's, defined by the content sync between Pres, do not wait 25 steps for the full
// pass), and a table a growth replaced is freed at the first Pre after the growth's.
struct TickPlan {
    bool full = false, retry = false, free_old = false;
};
TickPlan tick_plan(uint64_t step) {
    return TickPlan{step % 25 == 3,
                    g_perk_wait.load(std::memory_order_relaxed) != 0 || g_seq_wait.load(std::memory_order_relaxed) != 0,
                    g_perk_old_n.load(std::memory_order_relaxed) != 0 || g_seq_old_n.load(std::memory_order_relaxed) != 0};
}

// Every perk that is "waiting" is registered through `reg` (register_def): it is tried once here. One that still waits
// after it waits for the full pass: the flag is cleared after the loop (a perk that waits again sets it inside), so a perk
// that cannot register does not make every Pre retry.
void retry_waiting_perks(uintptr_t world, void (*reg)(Def&, uintptr_t)) {
    for (Def& d : g_defs)
        if (d.section == KILN_GD_PERKS && d.state == "waiting") reg(d, world);
    g_perk_wait.store(0, std::memory_order_relaxed);
}

// The same for sequences: the clones through `reg` and the player animations, which are in no definition list.
void retry_waiting_sequences(uintptr_t world, void (*reg)(Def&, uintptr_t)) {
    if (!g_seq_wait.load(std::memory_order_relaxed)) return;
    register_animation_sequences(world);
    for (Def& d : g_defs)
        if (d.section == KILN_GD_SEQUENCES && d.state == "waiting") reg(d, world);
    g_seq_wait.store(0, std::memory_order_relaxed);
}

void clones_tick(uint64_t step) {
    const TickPlan plan = tick_plan(step);
    if (!plan.full && !plan.retry && !plan.free_old) return;
    const uintptr_t w = active_world();
    if (!w || !g_api->on_world_thread(active_kind())) return;
    std::lock_guard l1(store_mutex());
    std::lock_guard lock(g_mu);
    if (plan.free_old) perk_old_free(), seq_old_free();
    if (plan.retry) {
        g_batch = true;
        retry_waiting_perks(w, &register_def);
        retry_waiting_sequences(w, &register_def);
        batch_finish(w, false);
        g_batch = false;
    }
    if (!plan.full) return;
    register_animation_sequences(w);
    g_batch = true;  // the clones that waited for the world's registries: one header, one attach
    for (Def& d : g_defs)
        if (d.state == "waiting") register_def(d, w);
        else if (d.section == KILN_GD_SEQUENCES && d.data && !d.worlds.count(w)) {
            // Complete entries/field installation too when the initial active-world attachment failed.
            register_sequence(d, w);
        }
    batch_finish(w);
    g_batch = false;
    // held-back clones said once, and the need of the mods that define late kept for the next start (gamedata_template_room.h)
    if (const auto done = template_room::bridge().world_registered.load(std::memory_order_acquire)) done();
    if (BM.ok && BM.header) {
        std::string err;
        for (BuffWorld& x : BM.worlds)
            if (x.world == w) buff_world(w, &err);  // the registry reloaded its collection? point it back
        buffs_sync();
    }
    bool retired = false;
    {
        std::lock_guard rl(g_retired_mu);
        retired = !g_retired.empty();
    }
    if (retired) publish_budget();  // a mod went: its clones' records are reserved now
}

// A boot generation not published (chapter 08): owner's clones that no world registered are taken out; returns how many.
uint32_t clones_forget_unbound(KilnOwner owner) {
    std::lock_guard l1(store_mutex());
    std::lock_guard lock(g_mu);
    const size_t before = g_defs.size();
    std::erase_if(g_defs, [&](const Def& d) { return d.owner == owner && !d.data; });
    if (g_defs.size() != before) ++g_export_changes;
    index_defs();
    publish_budget();
    return static_cast<uint32_t>(before - g_defs.size());
}

namespace {
bool parse_definition(KilnOwner owner, uint32_t section, const gjson& j, const std::string& source, Def* out,
                      std::vector<std::string>* out_notes, std::string* why);
KilnResult define_parsed(KilnOwner owner, uint32_t section, const gjson& j, Def d, const std::vector<std::string>& notes, bool pack,
                         gjson& r, std::string* report);
}  // namespace

KilnResult clones_define(KilnOwner owner, uint32_t section, const std::string& json, bool pack, const std::string& source,
                         std::string* report) {
    PhaseTimer pt(PH_GD_DEFINE);
    const gjson j = gjson::parse(json, nullptr, false);
    gjson r = {{"ok", false}};
    auto fail = [&](const std::string& why, KilnResult rc = KILN_ERR_INVALID_ARGUMENT) {
        r["error"] = why;
        *report = r.dump();
        return rc;
    };
    if (j.is_discarded() || !j.is_object()) return fail("a definition is a JSON object");
    r["guid"] = j.value("guid", "");
    r["name"] = j.value("name", "");
    if (section != KILN_GD_TEMPLATES && section != KILN_GD_SEQUENCES && section != KILN_GD_PERKS && section != KILN_GD_BUFFS)
        return fail(std::string(section_name(section)) + ": clones of this section are not available (templates, sequences, perks, buffs)",
                    KILN_ERR_UNAVAILABLE);
    Def d;
    std::vector<std::string> notes;
    std::string why;
    if (!parse_definition(owner, section, j, source, &d, &notes, &why)) return fail(why);
    return define_parsed(owner, section, j, std::move(d), notes, pack, r, report);
}

namespace {
// A definition object as a Def (its GUID, name, base, fields, texts, placeholder); false and why for a malformed one.
// Nothing is changed: clones_define and define_buff_result check before they register.
bool parse_definition(KilnOwner owner, uint32_t section, const gjson& j, const std::string& source, Def* out,
                      std::vector<std::string>* out_notes, std::string* why) {
    auto fail = [&](const std::string& w) {
        *why = w;
        return false;
    };
    Def& d = *out;
    d.section = section, d.owner = owner, d.source = source, d.body = j;
    if (!j.contains("guid") || !j["guid"].is_string() || !guid_parse(j["guid"].get<std::string>(), d.guid))
        return fail("\"guid\": a fixed GUID is required");
    bool zero = true;
    for (uint8_t b : d.guid) zero = zero && !b;
    if (zero) return fail("\"guid\": the zero GUID");
    if (!j.contains("name") || !j["name"].is_string()) return fail("\"name\": letters, digits, _ - . (at most 128)");
    d.name = j.value("name", "");
    if (!valid_name(d.name)) return fail("\"name\": letters, digits, _ - . (at most 128)");
    if (!j.contains("base") || !j["base"].is_string()) return fail("\"base\": the entry to clone is required");
    d.base = j.value("base", "");
    if (d.base.empty()) return fail("\"base\": the entry to clone is required");
    if (j.contains("fields")) {
        if (!j["fields"].is_object()) return fail("\"fields\": an object of paths");
        d.fields = j["fields"];
    }
    // texts (perks, buffs): every language from displayName / description, per language from "texts"
    auto lang_ok = [](const std::string& k) {
        if (k == "*") return true;
        if (k.size() < 2 || k.size() > 12) return false;
        for (char c : k)
            if (!(std::isalnum(static_cast<unsigned char>(c)) || c == '-' || c == '_')) return false;
        return true;
    };
    for (const char* k : {"displayName", "description"})
        if (j.contains(k)) {
            if (!j[k].is_string()) return fail(std::string("\"") + k + "\" must be a string");
            if (!j[k].get<std::string>().empty()) d.texts["*"][std::strcmp(k, "displayName") == 0 ? "name" : "description"] = j[k];
        }
    if (j.contains("texts")) {
        if (!j["texts"].is_object()) return fail("\"texts\" must be { \"<language>\": { \"name\", \"description\" } }");
        for (auto& [lang, t] : j["texts"].items()) {
            if (!lang_ok(lang)) return fail("texts: \"" + lang + "\" is not a language key (\"en\", \"de\", \"pt-BR\", \"*\")");
            if (t.is_string()) {
                d.texts[lang]["name"] = t;
                continue;
            }
            if (!t.is_object()) return fail("texts." + lang + " must be an object { \"name\", \"description\" }");
            for (auto& [slot, text] : t.items()) {
                // a template's slots are its own (what its loca fields name by tag); a perk or a buff has a name and a description
                const bool own = section == KILN_GD_TEMPLATES && !slot.empty() && slot.size() <= 32 &&
                                 std::all_of(slot.begin(), slot.end(), [](char c) { return std::isalnum(static_cast<unsigned char>(c)) != 0; });
                if (!own && slot != "name" && slot != "description") return fail("texts." + lang + "." + slot + ": a perk or buff has a name and a description; a template's slots are letters and digits");
                if (!text.is_string()) return fail("texts." + lang + "." + slot + " must be a string");
                if (!text.get<std::string>().empty()) d.texts[lang][slot] = text;
            }
        }
    }
    std::vector<std::string>& notes = *out_notes;
    if (!d.texts.empty() && section == KILN_GD_SEQUENCES) {
        notes.push_back("texts are for perks, buffs and templates (ignored)");
        d.texts = gjson::object();
    }
    if (j.contains("copyComponents")) {
        if (!j["copyComponents"].is_object()) return fail("\"copyComponents\" must be {\"<ComponentType>\": \"<template>\"}");
        for (auto it = j["copyComponents"].begin(); it != j["copyComponents"].end(); ++it) {
            if (it.key().empty() || !it.value().is_string() || it.value().get<std::string>().empty())
                return fail("\"copyComponents\": each entry must be \"<ComponentType>\": \"<template>\"");
        }
        if (section != KILN_GD_TEMPLATES) notes.push_back("copyComponents is for templates (ignored)");
    }
    if (j.contains("addEvents")) {
        if (section != KILN_GD_SEQUENCES) {
            notes.push_back("addEvents is for sequences (ignored)");
        } else {
            std::vector<EventSpec> specs;
            std::string aerr;
            if (!parse_add_events(j["addEvents"], &specs, &aerr)) return fail(aerr);
        }
    }
    if (j.contains("growArrays")) {
        if (section == KILN_GD_SEQUENCES) {
            notes.push_back("growArrays is for templates (ignored): a sequence takes its events from \"addEvents\"");
        } else if (section != KILN_GD_TEMPLATES) {
            notes.push_back("growArrays is for templates (ignored)");
        } else {
            if (!j["growArrays"].is_object())
                return fail("\"growArrays\" must be {\"<path>\": count | {\"count\": count, \"type\": \"<TypeName>\"}}");
            for (auto it = j["growArrays"].begin(); it != j["growArrays"].end(); ++it) {
                uint32_t n = 0;
                std::string vt, gerr;
                if (!parse_grow_spec(it.key(), it.value(), &n, &vt, &gerr)) return fail(gerr);
            }
        }
    }
    if (j.contains("startsOnGround")) {
        if (!j["startsOnGround"].is_boolean()) return fail("\"startsOnGround\" must be true or false");
        if (section != KILN_GD_TEMPLATES) {
            notes.push_back("startsOnGround is for templates (ignored)");
        } else {
            d.starts_on_ground = j["startsOnGround"].get<bool>();
        }
    }
    if (j.contains("stripCombatColliders")) {
        if (!j["stripCombatColliders"].is_boolean()) return fail("\"stripCombatColliders\" must be true or false");
        if (section != KILN_GD_TEMPLATES) {
            notes.push_back("stripCombatColliders is for templates (ignored)");
        } else {
            d.strip_combat_colliders = j["stripCombatColliders"].get<bool>();
        }
    }
    if (j.contains("placeholder")) {
        if (!j["placeholder"].is_object()) return fail("\"placeholder\" is Kiln's (missing content)");
        d.placeholder = true;
        d.mod = j["placeholder"].value("mod", "");
        const auto kept = j["placeholder"].find("kept");
        d.keeps = section == KILN_GD_BUFFS && kept != j["placeholder"].end() && buff_capture::def_fields_sets_is_saved_true(*kept);
    } else {
        d.mod = mod_of_label(owner_label(owner));
    }
    return true;
}

KilnResult define_parsed(KilnOwner owner, uint32_t section, const gjson& j, Def d, const std::vector<std::string>& notes, bool pack,
                         gjson& r, std::string* report) {
    const std::string source = d.source;
    auto fail = [&](const std::string& why, KilnResult rc = KILN_ERR_INVALID_ARGUMENT) {
        r["error"] = why;
        *report = r.dump();
        return rc;
    };
    std::lock_guard l1(store_mutex());
    std::lock_guard lock(g_mu);
    auto it = find_def(d.guid);
    if (pack) {
        const std::string gt = guid_text(d.guid);
        // a marked owner's pack: a copy only when this definition changes what a rollback puts back (the same pack applying
        // again, the common case, changes nothing of it)
        const bool changes = it == g_defs.end() || it->owner != owner || it->source != source || it->orphan ||
                             it->placeholder != d.placeholder || it->mod != d.mod || it->fields != d.fields || it->texts != d.texts ||
                             !same_definition_json(it->body, j);
        journal_touch(owner, d.guid, it != g_defs.end() ? &*it : nullptr, g_seen_pack.count(gt) != 0, changes);
        g_seen_pack.insert(gt);
    }
    std::string state = d.placeholder ? "placeholder" : "defined";
    std::optional<Def> refused_def;  // the mod's own perk or buff that a placeholder takes the place of
    if (it != g_defs.end()) {
        if (it->section != section) return fail("the GUID is a " + std::string(section_name(it->section)) + " clone's");
        const bool stand_in = d.placeholder && (section == KILN_GD_PERKS || section == KILN_GD_BUFFS);
        if (stand_in && !it->placeholder && !it->orphan && it->state == "error" && !it->data) {
            // A queued replacement would erase the refusal without ever trying to register the stand-in.
            if (!active_world() || !g_api->on_world_thread(active_kind()) || !res_ready()) return fail("the world is not ready");
            refused_def = *it;
        }
        // A sync may supply the stand-in a refused local definition needs. A working local clone still wins,
        // even when the server had to send its stand-in under the GUID instead of the shared name.
        const bool local = !refused_def && owner != it->owner && !it->orphan && owner_label(owner) == "server sync" &&
                           owner_label(it->owner) != "server sync";
        const bool local_wins = local && stand_in && !it->placeholder && it->state == "registered";
        if (stand_in && it->placeholder && it->name == guid_text(it->guid) &&
            (!it->body["placeholder"].contains("name") || it->body["placeholder"]["name"] == d.name))
            d.name = it->name, d.body["name"] = d.name;
        if (it->placeholder && !d.placeholder && it->data && (it->base != d.base || it->name != d.name))
            return fail("its placeholder is in the game, made with the base " + it->base + " and the name " + it->name +
                        ": a definition with others takes its GUID back at the next start, if the game takes it");
        if (!local_wins && it->base != d.base && it->data) return fail("a registered clone cannot change its base (" + it->base + "); use a new GUID");
        if (!local_wins && it->name != d.name && it->data) return fail("a registered clone cannot change its name (" + it->name + "); use a new GUID");
        if (local) {
            // the content sync (a server's definitions, or the round-trip self-check) of a clone this game defines
            // itself: the local definition stays (as ContentSync does for items)
            r["ok"] = true;
            r["state"] = "local";
            r["id"] = fnv1a(it->guid, 16);
            *report = r.dump();
            return KILN_OK;
        }
        // a template its mod refused is not in the game: a stand-in takes its place
        const bool refused = section == KILN_GD_TEMPLATES && it->state == "error" && !it->data;
        if (d.placeholder && !it->placeholder && !it->orphan && !refused && !refused_def) {
            // the clone is defined (its mod is here): no placeholder needed
            r["ok"] = true;
            r["state"] = "defined";
            r["id"] = fnv1a(it->guid, 16);
            r["warning"] = "defined by " + owner_label(it->owner) + ": no placeholder needed";
            *report = r.dump();
            return KILN_OK;
        }
        if (refused && d.placeholder && !it->placeholder && !it->orphan) {
            // No place for the stand-in either (it needs more of them than the mod's own): the mod's definition stays, and the
            // next world, whose table is larger, takes that one and not the stand-in.
            const uintptr_t w = active_world();
            if (w && g_api->on_world_thread(active_kind()) && res_ready())
                if (const std::string full = table_full(w, d.guid, places_kept(true, owner)); !full.empty()) return fail(full);
        }
        if (section == KILN_GD_TEMPLATES && it->placeholder && !d.placeholder && it->data) {
            // What stands in the world was built from the stand-in, and a template is not swapped under it: the stand-in stays
            // for this run of the game, and the next start has the mod's own before the world is read.
            if (!std::exchange(it->stand_in_told, true))
                LOGW("gamedata: templates %s is defined again (%s), but a stand-in for it is in the game: the stand-in stays until "
                     "the next start", it->name.c_str(), owner_label(owner).c_str());
            r["ok"] = true;
            r["state"] = "placeholder";
            r["id"] = fnv1a(it->guid, 16);
            r["warning"] = "a stand-in for it is in the game: the definition applies from the next start";
            *report = r.dump();
            return KILN_OK;
        }
        const bool same_body = same_definition_json(it->body, d.body);
        if (it->placeholder != d.placeholder || (it->placeholder && (it->keeps || d.keeps) && !same_body)) {
            it->rebuild = it->data != 0;  // inert <-> the mod's record
            it->applied_fields = nullptr;
        }
        if (it->placeholder && !d.placeholder) {
            state = "restored";
            LOGI("gamedata: %s %s is back (%s): it takes its GUID %s back from the placeholder", section_name(section), d.name.c_str(),
                 owner_label(owner).c_str(), guid_text(d.guid).c_str());
        } else if (!d.placeholder || it->placeholder) {
            const auto part = [](const gjson& body, const char* k) -> const gjson& {
                static const gjson kNull;
                auto f = body.find(k);
                return f == body.end() ? kNull : *f;
            };
            const bool same_struct =
                it->base == d.base && it->name == d.name &&
                same_definition_json(part(it->body, "removeComponents"), part(j, "removeComponents")) &&
                same_definition_json(part(it->body, "addComponents"), part(j, "addComponents")) &&
                same_definition_json(part(it->body, "copyComponents"), part(j, "copyComponents")) &&
                same_definition_json(part(it->body, "growArrays"), part(j, "growArrays")) &&
                same_definition_json(part(it->body, "addEvents"), part(j, "addEvents")) &&
                it->starts_on_ground == d.starts_on_ground &&
                it->strip_combat_colliders == d.strip_combat_colliders;
            state = same_definition_json(it->fields, d.fields) && it->texts == d.texts && same_struct
                        ? (it->owner == owner ? "unchanged" : "adopted")
                        : "redefined";
        }
        if (!same_body || it->owner != owner || it->orphan || it->placeholder != d.placeholder) ++g_export_changes;
        if (!it->data) {
            it->base = d.base;
            it->name = d.name;
        }
        it->owner = owner, it->source = source, it->fields = d.fields, it->body = std::move(d.body), it->orphan = false;
        it->texts = d.texts, it->placeholder = d.placeholder, it->starts_on_ground = d.starts_on_ground,
            it->strip_combat_colliders = d.strip_combat_colliders, it->mod = d.mod, it->keeps = d.keeps;
        if (state == "redefined" || state == "restored" || refused_def) it->reg_id = {};  // a receipt for the old content no longer names it
        if (refused_def) {
            it->state = "pending", it->problem.clear(), it->refusal = 0;
            // refused because another has its name: the saves know it by its id, so the placeholder goes under its GUID
            if (const GEntry* other = greg(section).lookup(it->name); other && std::memcmp(other->guid, it->guid, 16) != 0)
                it->name = guid_text(it->guid), it->body["name"] = it->name;
        }
        ++it->version;
        // A mod may define the same clone every step. Keep a warm body hash warm, even though the listing version moved.
        if (same_body && it->export_version == it->version - 1) it->export_version = it->version;
    } else {
        g_defs.push_back(std::move(d));
        ++g_export_changes;
        g_def_at.insert_or_assign(guid_key(g_defs.back().guid), g_defs.size() - 1);
        it = g_defs.end() - 1;
    }
    it->parse_notes = notes;
    it->warnings = notes;
    note_ground_start(*it);
    if (section == KILN_GD_BUFFS && BM.no_room) {
        buff_refuse(*it, KILN_DEFINE_CAPACITY_EXCEEDED, BM.why);
    } else {
        const uintptr_t w = active_world();
        if (w && g_api->on_world_thread(active_kind()) && res_ready()) {
            register_def(*it, w);
            if (!g_batch && retry_fields(w)) after_changes();
        }
    }
    if (refused_def && it->state == "error" && !it->data) {
        // the placeholder was refused too: the mod's definition stays listed, with its own reason
        const std::string why = it->problem;
        refused_def->slot = it->slot;  // a record it took stays its own
        refused_def->version = it->version + 1;
        *it = std::move(*refused_def);
        if (!g_batch && section == KILN_GD_BUFFS) publish_budget();
        return fail(why);
    }
    if (refused_def && refused_def->reg_id != std::array<uint8_t, 16>{}) {
        // whoever asked for the buff still reads that it was refused, and why: the placeholder is not its buff
        std::lock_guard rl(g_rc_mu);
        if (auto rc = g_receipts.find(refused_def->reg_id); rc != g_receipts.end()) {
            rc->second.accepted = false;
            rc->second.code = refused_def->refusal ? refused_def->refusal : uint32_t{KILN_DEFINE_GAME_REFUSED};
            rc->second.reason = refused_def->problem;
        }
    }
    if (!it->placeholder) it->refused_buff.reset();
    else if (refused_def && section == KILN_GD_BUFFS) it->refused_buff = std::make_shared<Def>(std::move(*refused_def));
    const bool err = it->state == "error";
    r["ok"] = !err;
    r["state"] = err ? "error" : it->state == "waiting" ? "waiting" : state;
    r["id"] = fnv1a(it->guid, 16);
    if (err || it->state == "waiting") r["error"] = it->problem;
    if (!it->warnings.empty()) r["warnings"] = it->warnings;
    r["entry"] = listing(*it);  // what definitions() lists for it: the caller needs not list them all
    *report = r.dump(-1, ' ', false, gjson::error_handler_t::replace);
    if (!g_batch && section == KILN_GD_BUFFS) publish_budget();
    return err ? KILN_ERR_INVALID_ARGUMENT : KILN_OK;
}
}  // namespace

// ==================================================== buff clones that answer (chapter 17 I1, I5; since 0.2.0-dev.29) ===
namespace {
constexpr size_t kReportMax = 4096;  // a define or receipt report never needs more: the caller's room is checked first
#ifdef _WIN32
constexpr char kSep = '\\';
#else
constexpr char kSep = '/';
#endif
uint64_t g_receipt_seq = 0;
std::map<std::array<uint8_t, 16>, uint64_t> g_receipt_age;  // insertion order, for forgetting old refusals
struct PendingBootFile { kiln::capacity::PendingFile file; std::array<uint8_t,32> fingerprint; };
bool g_pending_boot_captured = false;
std::vector<PendingBootFile> g_pending_boot_files;
bool g_pending_filter_known = false;
std::set<std::string> g_pending_mods;
std::set<std::filesystem::path> g_pending_replayed;
std::set<KilnOwner> g_pending_standins;
std::map<std::string, KilnOwner> g_pending_real_owners;
std::map<std::string, KilnOwner> g_pending_owners;          // mod -> the owner of its definitions stored for this start

std::filesystem::path u8path(const std::string& s) { return std::filesystem::path(std::u8string(s.begin(), s.end())); }

kiln::capacity::pending_io::TrustedBase pending_base() {
    // Called by every entry point, including early next-start writes before clones_boot in an embedding host.
    static const bool hooked = [] {
      kiln::capacity::pending_io::diagnostic = [](const auto& path,const auto& why) {
        const auto bytes=path.u8string();
        LOGW("gamedata: stored definition %s refused: %s (left in place)",
            std::string(bytes.begin(),bytes.end()).c_str(),why.c_str());
      };
      return true;
    }();
    (void)hooked;
    return {u8path(data_dir() + kSep + "gamedata")};
}
std::string pending_dir() { return data_dir() + kSep + "gamedata" + kSep + "pending"; }

std::string pending_file(const std::string& mod, const uint8_t guid[16]) { return pending_dir() + kSep + mod + kSep + guid_text(guid) + ".json"; }

bool mod_folder_ok(const std::string& m) {
    if (m.empty() || m.size() > 64 || m == "." || m == "..") return false;
    for (char c : m)
        if (!(std::isalnum(static_cast<unsigned char>(c)) || c == '.' || c == '_' || c == '-')) return false;
    return true;
}

std::string uuid_text(const uint8_t id[16]) {
    char b[40];
    std::snprintf(b, sizeof b, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", id[0], id[1], id[2], id[3], id[4], id[5],
                  id[6], id[7], id[8], id[9], id[10], id[11], id[12], id[13], id[14], id[15]);
    return b;
}

bool uuid_parse(const std::string& t, std::array<uint8_t, 16>* out) {
    std::string h;
    for (char c : t)
        if (c != '-') h += c;
    if (h.size() != 32) return false;
    for (size_t i = 0; i < 16; ++i) {
        unsigned v = 0;
        if (std::sscanf(h.c_str() + 2 * i, "%2x", &v) != 1) return false;
        (*out)[i] = static_cast<uint8_t>(v);
    }
    return true;
}

// {"reason": null | "...", "warnings": [...]} in at most kReportMax bytes: warnings go first, then the reason is cut.
std::string report_json(std::string reason, std::vector<std::string> warnings) {
    for (;;) {
        gjson r = {{"reason", reason.empty() ? gjson(nullptr) : gjson(reason)}, {"warnings", gjson::array()}};
        for (const std::string& w : warnings) r["warnings"].push_back(w.size() > 256 ? w.substr(0, 256) : w);
        std::string out = r.dump(-1, ' ', false, gjson::error_handler_t::replace);
        if (out.size() < kReportMax) return out;
        if (!warnings.empty()) warnings.pop_back();
        else reason = reason.substr(0, reason.size() / 2);
    }
}

Def* buff_def(const uint8_t guid[16]) {
    for (Def& d : g_defs)
        if (std::memcmp(d.guid, guid, 16) == 0) return &d;
    return nullptr;
}

void fill_reply(const std::array<uint8_t, 16>& id, const Receipt& r, KilnDefinitionReply* out) {
    kiln::capacity::reply_init(out, KILN_DEFINITION_BUFF, id.data(), r.guid.data());
    if (r.now_code == KILN_DEFINE_NONE) kiln::capacity::reply_ok(out, r.disposition, r.slots, r.revision);
    else kiln::capacity::reply_refused(out, r.now_code, r.revision, r.disposition, r.slots);
}

// The world's BuffRegistry is there and holds the game's collection (or a header of Kiln's): what buff_world needs to
// point it at Kiln's copy. Changes nothing.
bool buff_registry_there(uintptr_t world) {
    for (const BuffWorld& x : BM.worlds)
        if (x.world == world) return true;
    const uintptr_t reg = g_api->singleton(world, KilnStr{"BuffRegistry", 12});
    if (!reg) return false;
    for (uintptr_t off = 0; off < 0x200; off += 8) {
        uintptr_t v = 0;
        if (rdv(reg + off, v) && v && (v == BM.coll || BM.headers.count(v))) return true;
    }
    return false;
}

void forget_old_refusals() {  // g_rc_mu held
    while (g_receipts.size() > kReceiptsMax) {
        auto oldest = g_receipt_age.end();
        for (auto it = g_receipt_age.begin(); it != g_receipt_age.end(); ++it) {
            const Receipt& r = g_receipts.at(it->first);
            if (r.disposition == KILN_DEFINITION_REFUSED && (oldest == g_receipt_age.end() || it->second < oldest->second)) oldest = it;
        }
        if (oldest == g_receipt_age.end()) return;
        g_receipts.erase(oldest->first);
        g_receipt_age.erase(oldest);
    }
}
}  // namespace

KilnResult define_buff_result(KilnOwner owner, const std::string& json, uint32_t timing, KilnDefinitionReply* out, std::string* report) {
    auto bad = [&](const std::string& why) {
        *report = report_json(why, {});
        return KILN_ERR_INVALID_ARGUMENT;
    };
    if (!out || out->size < sizeof(KilnDefinitionReply)) return bad("the answer struct is missing or smaller than KilnDefinitionReply");
    if (timing != KILN_DEFINE_REQUIRE_REGISTERED && timing != KILN_DEFINE_ALLOW_NEXT_START)
        return bad("timing " + std::to_string(timing) + " is not REQUIRE_REGISTERED (0) or ALLOW_NEXT_START (1)");
    const gjson j = gjson::parse(json, nullptr, false);
    if (j.is_discarded() || !j.is_object()) return bad("a definition is a JSON object");
    if (j.contains("placeholder")) return bad("\"placeholder\" is Kiln's own (missing content), not part of a definition");
    Def probe;
    std::vector<std::string> notes;
    std::string why;
    if (!parse_definition(owner, KILN_GD_BUFFS, j, "", &probe, &notes, &why)) return bad(why);
    const std::string mod = probe.mod.empty() ? owner_label(owner) : probe.mod;
    // the receipt: mod, kind, GUID and SHA-256 of the definition's canonical text (keys sorted, no spaces; it holds no path)
    const nlohmann::json canonical = nlohmann::json::parse(json, nullptr, false);
    std::array<uint8_t, 16> id{};
    kiln::capacity::registration_id(mod, KILN_DEFINITION_BUFF, probe.guid, kiln::capacity::sha256(canonical.dump()).data(), id.data());
    const uint32_t bid = fnv1a(probe.guid, 16);
    std::lock_guard l1(store_mutex());
    std::lock_guard lock(g_mu);
    take_retired();  // refuse an already retiring owner before it can consume a process-lifetime record
    const uintptr_t w = active_world();
    if (w && !g_api->on_world_thread(active_kind())) {
        *report = report_json("not on the thread of kiln.content's world", {});
        return KILN_ERR_WRONG_THREAD;
    }
    std::array<uint8_t, 16> guid{};
    std::memcpy(guid.data(), probe.guid, 16);
    {
        std::lock_guard rl(g_rc_mu);
        Receipt& r = g_receipts[id];
        if (!g_receipt_age.count(id)) g_receipt_age[id] = ++g_receipt_seq;
        r.guid = guid, r.mod = mod, r.owner = owner, r.timing = timing;
        r.code = 0, r.reason.clear();
    }
    uint32_t code = 0;
    auto refuse = [&](uint32_t c, std::string text) {
        code = c;
        why = std::move(text);
    };
    Def* d = buff_def(probe.guid);
    const bool have = d && d->reg_id == id && d->slot != UINT32_MAX && d->data && d->state != "error" && !g_gone.count(d->owner);
    char hex[16];
    std::snprintf(hex, sizeof hex, "0x%08x", bid);
    if (have) {
        // the same definition again: its answer, nothing new (no second record, no event)
    } else if (g_gone.count(owner)) {
        refuse(KILN_DEFINE_OWNER_INACTIVE, "the mod's owner is no longer active");
    } else if (d && d->section != KILN_GD_BUFFS) {
        refuse(KILN_DEFINE_ID_COLLISION, "the GUID is a " + std::string(section_name(d->section)) + " clone's");
    } else if (d && d->data && d->base != probe.base) {
        refuse(KILN_DEFINE_ID_COLLISION, "a registered clone cannot change its base (" + d->base + "); use a new GUID");
    } else if (d && d->data && d->name != probe.name) {
        refuse(KILN_DEFINE_NAME_TAKEN, "a registered clone cannot change its name (" + d->name + "); use a new GUID");
    } else if (BM.ok && !bid) {
        refuse(KILN_DEFINE_ID_COLLISION, "the GUID's buff id is 0, which the game never finds: use another GUID");
    } else if (auto it = BM.ok ? BM.by_id.find(bid) : BM.by_id.end(); it != BM.by_id.end() && (!d || it->second != d->slot)) {
        std::string other = it->second < BM.n ? std::string("a game buff") : "another clone";
        for (const Def& x : g_defs)
            if (x.section == KILN_GD_BUFFS && x.slot == it->second) other = x.name + " (" + guid_text(x.guid) + ")";
        refuse(KILN_DEFINE_ID_COLLISION, std::string("the buff id ") + hex + " of this GUID is " + other + "'s: use another GUID");
    } else if (BM.no_room) {
        refuse(KILN_DEFINE_CAPACITY_EXCEEDED, BM.why);
    } else if (BM.ok && (!d || d->slot == UINT32_MAX) && BM.used >= BM.room) {
        refuse(KILN_DEFINE_CAPACITY_EXCEEDED, "Kiln's buff collection is full (" + std::to_string(BM.room) + " clones)");
    } else if (const GRegistry& B = greg(KILN_GD_BUFFS); B.available && B.lookup(probe.name) && B.lookup(probe.name)->id != bid) {
        refuse(KILN_DEFINE_NAME_TAKEN, "the name " + probe.name + " is taken");
    } else if (B.available && (!B.lookup(probe.base) || B.lookup(probe.base)->id == bid)) {
        refuse(KILN_DEFINE_UNKNOWN_BASE, "unknown base buff " + probe.base);
    } else {
        // only the moment can be wrong now
        uint32_t wait = 0;
        std::string wait_why;
        if (!w) wait = KILN_DEFINE_NO_WORLD, wait_why = "there is no world: buff clones register in a world (its load, or later on its thread)";
        else if (!res_ready() || !B.available || !gd_ready()) wait = KILN_DEFINE_NOT_READY, wait_why = "the world's game data is not ready yet";
        else if (!BM.ok) wait = KILN_DEFINE_NOT_READY, wait_why = BM.why.empty() ? "Kiln's buff collection is not reserved yet" : BM.why;
        else if (!buff_registry_there(w)) wait = KILN_DEFINE_NOT_READY, wait_why = "the world's BuffRegistry is not loaded yet";
        if (wait && timing == KILN_DEFINE_REQUIRE_REGISTERED) {
            refuse(wait, wait_why);
        } else if (wait) {
            std::string err;
            if (!mod_folder_ok(mod)) {
                refuse(KILN_DEFINE_STORAGE_FAILURE, "the owner has no mod id to store the definition under (" + mod + ")");
            } else {
                const std::string file = pending_file(mod, probe.guid);
                const gjson doc = {{"format", 1}, {"mod", mod}, {"registrationId", uuid_text(id.data())}, {"definition", j}};
                const std::string bytes = doc.dump(2);
                if (bytes.size() > 65536) {
                    refuse(KILN_DEFINE_STORAGE_FAILURE, "the stored definition exceeds the 65536-byte replay limit");
                } else if (!kiln::capacity::pending_store_write(pending_base(), u8path(pending_dir()), u8path(file), bytes, &err)) {
                    refuse(KILN_DEFINE_STORAGE_FAILURE, err + ": " + file);
                } else {
                    std::lock_guard rl(g_rc_mu);
                    g_receipts[id].accepted = true;
                    LOGI("gamedata: buff %s of %s (receipt %s) is stored for the next start (%s): %s", probe.name.c_str(), mod.c_str(),
                         uuid_text(id.data()).c_str(), file.c_str(), wait_why.c_str());
                }
            }
        } else {
            std::string rep;
            clones_define(owner, KILN_GD_BUFFS, json, false, "", &rep);
            d = buff_def(probe.guid);
            if (d) {
                d->reg_id = id;
                if (d->state == "registered") {
                    // the game's own lookup must find the record in this world
                    bool asked = false, found = false;
                    if (g_can_get_buff)
                        for (const BuffWorld& x : BM.worlds)
                            if (x.world == w) asked = true, found = call_get_buff(bid, x.registry) == d->data;
                    if (asked && !found)
                        buff_refuse(*d, KILN_DEFINE_GAME_REFUSED, "the game's own buff lookup does not find the clone's record in this world");
                    else if (!asked)
                        notes.push_back("the game's buff lookup is not resolved on this build (gamedata.buff_lookup): not checked with it");
                    std::error_code ec;
                    if (kiln::capacity::pending_io::remove(pending_base(), u8path(pending_file(mod, probe.guid))))
                        LOGI("gamedata: buff %s of %s is registered now: its stored definition for the next start is removed", probe.name.c_str(),
                             mod.c_str());
                    std::lock_guard rl(g_rc_mu);
                    g_receipts[id].accepted = false;
                }
                for (const std::string& n : d->warnings) notes.push_back(n);
            } else {
                const gjson rj = gjson::parse(rep, nullptr, false);
                refuse(KILN_DEFINE_GAME_REFUSED, rj.is_object() ? rj.value("error", "refused") : "refused");
            }
        }
    }
    {
        std::lock_guard rl(g_rc_mu);
        Receipt& r = g_receipts[id];
        r.code = code, r.reason = code ? why : std::string();
        // A repeat can share a receipt with a pre-world request. Keep its file for an
        // actual restart, but never let that earlier acceptance mask a capacity refusal now.
        if (code == KILN_DEFINE_CAPACITY_EXCEEDED) r.accepted = false;
    }
    publish_budget();
    std::lock_guard rl(g_rc_mu);
    const Receipt& r = g_receipts.at(id);
    fill_reply(id, r, out);
    *report = report_json(r.now_reason, notes);
    forget_old_refusals();
    return KILN_OK;
}

KilnResult buff_receipt(const uint8_t registration_id[16], KilnDefinitionReply* out, std::string* report) {
    if (!out || out->size < sizeof(KilnDefinitionReply)) {
        *report = report_json("the answer struct is missing or smaller than KilnDefinitionReply", {});
        return KILN_ERR_INVALID_ARGUMENT;
    }
    std::array<uint8_t, 16> id{};
    if (registration_id) std::memcpy(id.data(), registration_id, 16);
    if (id == std::array<uint8_t, 16>{}) {
        *report = report_json("the empty registration id", {});
        return KILN_ERR_INVALID_ARGUMENT;
    }
    std::lock_guard rl(g_rc_mu);
    const auto it = g_receipts.find(id);
    if (it == g_receipts.end()) {
        kiln::capacity::reply_init(out, KILN_DEFINITION_BUFF, id.data(), std::array<uint8_t, 16>{}.data());
        kiln::capacity::reply_refused(out, KILN_DEFINE_NOT_FOUND, g_budget.revision);
        *report = report_json("no buff definition of this process has this registration id", {});
        return KILN_OK;
    }
    fill_reply(id, it->second, out);
    *report = report_json(it->second.now_reason, {});
    return KILN_OK;
}

void buff_budget(KilnCapacityInfo* out) {
    const uint32_t size = out->size;
    std::lock_guard rl(g_rc_mu);
    if (!g_budget.size) {
        kiln::capacity::not_ready(out, KILN_CAPACITY_NOT_READY, kiln::capacity::Scope::process(), g_rev.current(), false);
        return;
    }
    *out = g_budget;
    out->size = size;
}

// An owner kiln.content found revoked (a mod unloaded or reloaded): its clones' records stay (they cannot be freed) and
// count as reserved until a loaded mod defines them again.
void clones_owner_revoked(KilnOwner owner) {
    std::lock_guard l1(store_mutex());
    std::lock_guard lock(g_mu);
    g_gone.insert(owner);
    publish_budget();
}

// The definitions mods stored for this start (define_buff_result, ALLOW_NEXT_START): defined now, in mod and GUID order,
// under an owner "pending <mod>"; they register at the first world's load like any definition and are checked as any.
void pending_owner_loaded(KilnOwner owner, const std::string& mod) {
    std::lock_guard l1(store_mutex());
    std::lock_guard lock(g_mu);
    if (take_retired()) publish_budget();
    if (g_gone.count(owner)) return;
    g_pending_real_owners[mod] = owner;
    auto it = g_pending_owners.find(mod);
    if (it == g_pending_owners.end() || it->second == owner || !g_pending_standins.count(it->second)) return;
    const auto standin = it->second;
    for (auto& d : g_defs) if (d.owner == standin && d.mod == mod) d.owner = owner;
    { std::lock_guard receipts(g_rc_mu);
      for (auto& [id,r] : g_receipts) if (r.owner == standin && r.mod == mod) r.owner = owner; }
    g_pending_standins.erase(standin);
    it->second = owner;
    publish_budget();
}

void pending_mods_changed(const std::vector<std::string>& mods) {
    {
        std::lock_guard l1(store_mutex());
        std::lock_guard lock(g_mu);
        g_pending_filter_known = true;
        g_pending_mods = {mods.begin(), mods.end()};
        for (auto& [mod,owner] : g_pending_owners) if (!g_pending_mods.count(mod)) g_gone.insert(owner);
        publish_budget();
    }
    pending_replay();
}

void pending_replay() {
    if (!g_pending_boot_captured) {
        g_pending_boot_captured = true;
        kiln::capacity::PendingScan scan;
        const auto files = kiln::capacity::pending_files_bounded(pending_base(), u8path(pending_dir()), &scan);
        if (scan.unread) kiln::capacity::pending_io::refused(u8path(pending_dir()),
            "pending store bound reached; at least " + std::to_string(scan.unread) + " entries left unread; enumeration stopped (4096 files / 268435456 bytes)");
        for (const auto& file : files) {
            std::string text;
            if (kiln::capacity::pending_io::read(pending_base(), file.path, &text, 65536))
                g_pending_boot_files.push_back({file, kiln::capacity::sha256(text)});
            else kiln::capacity::pending_io::refused(file.path,"unreadable, oversized or unsafe boot pending file");
        }
    }
    if (!g_pending_filter_known) return;  // no admission before the host's reliable loaded-mod list
    for (const auto& boot : g_pending_boot_files) {
        const auto& f = boot.file;
        if (!g_pending_mods.count(f.mod)) {
            kiln::capacity::pending_io::refused(f.path,"owning mod is not loaded in this profile; enable it to replay (left in place)");
            continue;
        }
        if (g_pending_replayed.count(f.path)) continue;
        auto drop = [&](const std::string& why) {
            kiln::capacity::pending_io::refused(f.path, why);
        };
        std::string text;
        if (!mod_folder_ok(f.mod) || !kiln::capacity::pending_io::read(pending_base(), f.path, &text, 65536)) {
            kiln::capacity::pending_io::refused(f.path,"unreadable, oversized or unsafe pending file");
            continue;
        }
        if (kiln::capacity::sha256(text) != boot.fingerprint) {
            drop("changed after boot; retained for the next process start");
            continue;
        }
        const gjson doc = gjson::parse(text, nullptr, false);
        std::array<uint8_t, 16> id{};
        if (text.size() > 65536 || doc.is_discarded() || !doc.is_object() || !doc.contains("format") || !doc["format"].is_number_integer() ||
            doc["format"] != 1 || !doc.contains("mod") || !doc["mod"].is_string() || doc["mod"].get<std::string>() != f.mod || !doc.contains("registrationId") ||
            !doc["registrationId"].is_string() || !uuid_parse(doc["registrationId"].get<std::string>(), &id) || !doc.contains("definition") ||
            !doc["definition"].is_object()) {
            drop("not a stored definition of format 1 for this folder");
            continue;
        }
        uint8_t file_guid[16]{};
        if (doc["definition"].contains("placeholder") || !doc["definition"].contains("guid") ||
            !doc["definition"]["guid"].is_string() || !guid_parse(doc["definition"]["guid"].get<std::string>(), file_guid) ||
            f.name != guid_text(file_guid) + ".json") {
            drop("filename must be the definition GUID.json");
            continue;
        }
        {
            std::lock_guard l1(store_mutex());
            std::lock_guard lock(g_mu);
            const Def* current = buff_def(file_guid);
            if (current && (current->mod != f.mod ||
                nlohmann::json::parse(current->body.dump()) != nlohmann::json::parse(doc["definition"].dump()))) {
                // Replaying after the reliable loaded list must preserve the precedence a boot replay had:
                // this start's mod code is newer than the prior process's deferred request.
                Receipt receipt;
                std::memcpy(receipt.guid.data(), file_guid, 16);
                receipt.mod = f.mod;
                receipt.code = current->mod == f.mod ? KILN_DEFINE_SUPERSEDED : KILN_DEFINE_ID_COLLISION;
                receipt.reason = "a current definition already owns this GUID; the stored request was not applied";
                { std::lock_guard rl(g_rc_mu); g_receipts[id] = std::move(receipt); g_receipt_age[id] = ++g_receipt_seq; }
                g_pending_replayed.insert(f.path);
                drop("superseded by this start's definition; left in place");
                continue;
            }
        }
        KilnOwner& o = g_pending_owners[f.mod];
        if (auto real = g_pending_real_owners.find(f.mod); real != g_pending_real_owners.end()) o = real->second;
        if (!o) {
            const std::string name = "gamedata:pending:" + f.mod;
            o = g_api->owner_create(KilnStr{name.data(), name.size()});
            if (o) g_pending_standins.insert(o);
            set_owner_label(o, "pending " + f.mod);
        }
        std::string rep;
        const KilnResult rc = clones_define(o, KILN_GD_BUFFS, doc["definition"].dump(), false, "stored " + f.name, &rep);
        std::lock_guard l1(store_mutex());
        std::lock_guard lock(g_mu);
        Def* d = nullptr;
        uint8_t guid[16] = {};
        if (rc == KILN_OK && guid_parse(doc["definition"].value("guid", ""), guid)) d = buff_def(guid);
        if (!d) {
            const gjson rj = gjson::parse(rep, nullptr, false);
            drop(rj.is_object() ? rj.value("error", "refused") : "refused");
            continue;
        }
        d->reg_id = id;
        g_pending_replayed.insert(f.path);
        {
            std::lock_guard rl(g_rc_mu);
            Receipt& r = g_receipts[id];
            g_receipt_age[id] = ++g_receipt_seq;
            std::memcpy(r.guid.data(), d->guid, 16);
            r.mod = f.mod, r.owner = o, r.timing = KILN_DEFINE_ALLOW_NEXT_START, r.accepted = true, r.pending_file = true;
            r.file = f.path;
        }
        LOGI("gamedata: buff %s of %s (receipt %s), stored for this start: defined; it registers with the world's load", d->name.c_str(),
             f.mod.c_str(), uuid_text(id.data()).c_str());
    }
    std::lock_guard l1(store_mutex());
    std::lock_guard lock(g_mu);
    publish_budget();
}

// After a world's load: a stored definition that registered or was refused there has settled; its file goes (g_mu held).
void pending_settle() {
    std::vector<std::filesystem::path> gone;
    {
        std::lock_guard rl(g_rc_mu);
        for (auto& [id, r] : g_receipts) {
            if (!r.pending_file) continue;
            const bool registered = r.disposition == KILN_DEFINITION_REGISTERED;
            const bool refused = r.now_code != KILN_DEFINE_NONE && r.now_code != KILN_DEFINE_NOT_READY;
            if (!registered && !refused) continue;
            LOGI("gamedata: the stored buff definition of %s (receipt %s) at this start: %s%s%s", r.mod.c_str(), uuid_text(id.data()).c_str(),
                 registered ? "Registered" : "Refused", registered ? "" : ": ", registered ? "" : r.now_reason.c_str());
            r.pending_file = false, r.accepted = false;
            if (registered) gone.push_back(r.file);
        }
    }
    std::error_code ec;
    for (const auto& f : gone) kiln::capacity::pending_io::remove(pending_base(), f);
    if (!gone.empty()) publish_budget();
}

// Each entry's text is kept with a fingerprint of what it shows (FNV-1a) and made again only when that changed: mods and tools ask for the
// listing often, and making all of it costs a fraction of a millisecond per definition, under the store lock.
std::string clones_json() {
    std::lock_guard l1(store_mutex());  // before g_mu, as everywhere: owner_label below takes it
    std::lock_guard lock(g_mu);
    std::string out = "[";
    for (Def& d : g_defs) {
        uint64_t h = 1469598103934665603ull;
        const auto add = [&](const void* p, size_t n) {
            for (size_t i = 0; i < n; ++i) h = (h ^ static_cast<const uint8_t*>(p)[i]) * 1099511628211ull;
        };
        const auto add_s = [&](const std::string& t) {
            const size_t n = t.size();
            add(&n, sizeof n);
            add(t.data(), n);
        };
        const size_t worlds = d.worlds.size(), nw = d.warnings.size();
        add(&d.version, sizeof d.version), add(&d.orphan, 1), add(&d.placeholder, 1), add(&worlds, sizeof worlds), add(&d.data, sizeof d.data);
        if (d.section == KILN_GD_SEQUENCES) add_s(sequence_registrations(d).dump());
        if (d.section == KILN_GD_BUFFS) {
            const uint8_t ws = in_buff_capture(d) ? 1 : 0;
            add(&ws, 1);
            if (ws) {
                const uint8_t slot = saved_field(d, "slot").value_or(UINT8_MAX);
                const uint8_t death = saved_field(d, "despawnOnDeath").value_or(UINT8_MAX);
                add(&slot, 1), add(&death, 1);
            }
        }
        add_s(d.state), add_s(d.problem), add_s(owner_label(d.owner)), add_s(d.mod), add_s(d.source);
        add(&nw, sizeof nw);
        for (const std::string& w : d.warnings) add_s(w);
        if (h != d.listed_as || d.listed.empty()) {
            d.listed = listing(d).dump(-1, ' ', false, gjson::error_handler_t::replace);
            d.listed_as = h;
        }
        if (out.size() > 1) out += ',';
        out += d.listed;
    }
    out += ']';
    return out;
}

gjson clones_status() {
    std::lock_guard lock(g_mu);
    gjson b = {{"active", BM.ok && BM.header != 0}, {"gameBuffs", BM.n}, {"clones", BM.used}, {"room", BM.room}, {"expanded", BM.expanded},
               {"headers", BM.headers.size()}, {"headerBytes", BM.header_bytes}, {"recordBytes", BM.array_bytes}, {"attaches", BM.attaches},
               {"worlds", BM.worlds.size()}, {"syncs", BM.syncs}, {"wordsFollowed", BM.words}};
    b["placeholders"] = BM.placeholders;
    gjson lookups = gjson::object();
    for (const auto& d : g_defs) if (d.section == KILN_GD_BUFFS && !d.lookup_found.empty()) {
        auto& entry = lookups[guid_text(d.guid)];
        for (auto kind : {KILN_WORLD_SERVER, KILN_WORLD_CLIENT}) {
            const auto world = g_api->world(kind);
            entry[kind == KILN_WORLD_SERVER ? "server" : "client"] = world && d.lookup_found.count(world) != 0;
        }
    }
    if (!BM.why.empty()) b["why"] = BM.why;
    // the perk and sequence rooms per world: the map's slots now, its room (half of them), what holds a slot, and how often
    // Kiln grew it
    // (`on`: the player's switch, which only the sequence room has)
    const auto room_status = [](const MapKind& k, const std::vector<IdMap>& maps, bool on = true) {
        gjson worlds = gjson::array();
        for (const IdMap& x : maps) {
            MapView m;
            if (!map_view(x.map, &m)) continue;
            uint64_t game_slots = m.cap, grows = 0, kept = 0, freed = 0;
            for (const MapRoom& r : k.rooms)
                if (r.world == x.world && r.map == x.map) game_slots = r.game_cap, grows = r.grows, kept = r.kept_bytes, freed = r.freed_bytes;
            worlds.push_back({{"world", wname(x.world)}, {"slots", m.cap}, {"room", m.cap / 2}, {"used", m.count},
                              {"gameSlots", game_slots}, {"grows", grows}, {"keptBytes", kept}, {"freedBytes", freed}});
        }
        const bool can = k.grow_ready();
        gjson room = {{"canGrow", can && on}, {"canFree", k.free_ready()}, {"worlds", worlds}};
        if (!on) room["why"] = "\"expandedRoom\" is false in kiln/config/content.json", room["detail"] = "the player's switch";
        else if (!k.grow_off.empty()) room["why"] = k.grow_off, room["detail"] = k.grow_detail;
        if (!k.free_off.empty()) room["freeWhy"] = k.free_off;
        return room;
    };
    const gjson perk_room = room_status(perk_kind(), g_perk_maps);
    const auto& sw = buff_capture::global_swap();
    const gjson capture_st = {
        {"armed", buff_capture::hook_armed_flag().load(std::memory_order_acquire)},
        {"active", BM.ok && BM.capture_header != 0},
        {"saveableClones", BM.capture_clones},
        {"headers", BM.capture_header ? 1u : 0u},
        {"headerBytes", BM.capture_header_bytes},
        {"generation", BM.capture_generation},
        {"swaps", sw.swaps()},
        {"passthrough", sw.passthrough()},
        {"unexpectedR8", sw.unexpected_r8()},
    };
    return gjson{{"buffCopy", b}, {"buffCapture", capture_st}, {"buffLookups", lookups}, {"perkMaps", g_perk_maps.size()}, {"perkRoom", perk_room},
                 {"sequenceRoom", room_status(seq_kind(), g_seq_maps, g_seq_room_on.load(std::memory_order_relaxed))}, {"texts", !g_texts_absent.load()},
                 {"gameBuffLookup", g_can_get_buff}};
}

// Every definition, for the content sync (the section's "add" list on the client).
gjson clones_export(uint32_t section) {
    std::lock_guard l1(store_mutex());  // before g_mu: filtering reads this world's reflection and template entries
    std::lock_guard lock(g_mu);
    gjson a = gjson::array();
    for (const Def& d : g_defs)
        if (d.section == section && (d.state == "registered" || (section == KILN_GD_SEQUENCES && d.data))) {
            a.push_back(d.body);
            if (section == KILN_GD_TEMPLATES && a.back().contains("fields"))
                if (const GEntry* e = greg(section).get(fnv1a(d.guid, 16))) sync_template_fields(*e, a.back()["fields"]);
        }
    return a;
}

// host10s (0.2.0-dev.32.17): what clones_export gives, as a number for content_export_revision. A definition's body changes only
// with its version. Cache its body hash by that version: identical redefinitions and pack undo must not dirty an unchanged export.
uint64_t clones_export_fingerprint() {
    std::lock_guard l1(store_mutex());  // before g_mu, as everywhere
    std::lock_guard lock(g_mu);
    uint64_t h = 1469598103934665603ull;
    const auto add = [&](const void* p, size_t n) {
        for (size_t i = 0; i < n; ++i) h = (h ^ static_cast<const uint8_t*>(p)[i]) * 1099511628211ull;
    };
    const size_t n = g_defs.size();
    add(&n, sizeof n);
    for (const Def& d : g_defs) {
        if (d.export_body == 0 || d.export_version != d.version) {
            const std::string body = d.body.dump(-1, ' ', false, gjson::error_handler_t::replace);
            uint64_t body_hash = 1469598103934665603ull;
            for (const unsigned char c : body) body_hash = (body_hash ^ c) * 1099511628211ull;
            d.export_body = body_hash;
            d.export_version = d.version;
        }
        const bool registered = d.state == "registered", has_data = d.data != 0;
        add(&d.section, sizeof d.section), add(d.guid, sizeof d.guid), add(&d.export_body, sizeof d.export_body);
        add(&registered, 1), add(&has_data, 1), add(&d.orphan, 1), add(&d.placeholder, 1);
    }
    return h;
}

uint64_t clones_export_changes() { std::lock_guard lock(g_mu); return g_export_changes; }

void clones_packs_begin() {
    std::lock_guard lock(g_mu);
    g_seen_pack.clear();
}

void clones_pack_mark(KilnOwner owner) {
    std::lock_guard lock(g_mu);
    g_pack_journal = PackJournal{};
    g_pack_journal.owner = owner;
}

size_t clones_pack_journal_copies() {
    std::lock_guard lock(g_mu);
    return g_pack_journal.copies;
}

void clones_pack_unmark() {
    std::lock_guard lock(g_mu);
    g_pack_journal = PackJournal{};
}

uint32_t clones_pack_rollback(KilnOwner owner) {
    std::lock_guard l1(store_mutex());  // before g_mu, as everywhere
    std::lock_guard lock(g_mu);
    if (!owner || owner != g_pack_journal.owner) return 0;
    uint32_t n = 0;
    const uintptr_t w = active_world();
    const bool live = w && g_api->on_world_thread(active_kind()) && res_ready();
    for (auto t = g_pack_journal.touched.rbegin(); t != g_pack_journal.touched.rend(); ++t) {
        const std::string gt = guid_text(t->guid.data());
        if (t->seen) g_seen_pack.insert(gt);
        else g_seen_pack.erase(gt);  // clones_packs_end orphans it unless a pack defines it again
        auto it = find_def(t->guid.data());
        if (it == g_defs.end()) continue;
        ++n;
        if (t->added) {
            // added by the packs: off as a removed pack's clone is (a registered one keeps its record, reserved)
            it->orphan = true;
            LOGI("gamedata: %s clone %s (%s) comes off: the pack that added it threw while it applied", section_name(it->section),
                 it->name.c_str(), gt.c_str());
            continue;
        }
        if (!t->was) continue;  // no definition of the pack that threw changed it
        const Def& was = *t->was;
        if (it->owner == was.owner && it->source == was.source && it->fields == was.fields && same_definition_json(it->body, was.body) &&
            it->texts == was.texts && it->placeholder == was.placeholder && it->starts_on_ground == was.starts_on_ground &&
            it->strip_combat_colliders == was.strip_combat_colliders &&
            it->orphan == was.orphan && it->mod == was.mod)
            continue;  // the pack that threw left it as it was
        // as define_parsed redefines it, with the definition from before the pack: its record is written again from it
        if (it->placeholder != was.placeholder || (it->placeholder && (it->keeps || was.keeps))) {
            it->rebuild = it->data != 0;
            it->applied_fields = nullptr;
        }
        it->owner = was.owner, it->source = was.source, it->fields = was.fields, it->body = was.body, it->orphan = was.orphan;
        it->texts = was.texts, it->placeholder = was.placeholder, it->starts_on_ground = was.starts_on_ground,
            it->strip_combat_colliders = was.strip_combat_colliders, it->mod = was.mod, it->reg_id = was.reg_id, it->keeps = was.keeps;
        it->refused_buff = was.refused_buff;
        it->warnings = was.warnings, it->parse_notes = was.parse_notes;
        note_ground_start(*it);
        ++it->version;
        LOGI("gamedata: %s clone %s (%s) is back as it was before the pack that threw (%s)", section_name(it->section), it->name.c_str(),
             gt.c_str(), owner_label(it->owner).c_str());
        if (live) register_def(*it, w);
    }
    g_pack_journal.touched.clear();  // the mark stays: what applies next in its place is journaled from here
    g_pack_journal.at.clear();
    if (n) {
        ++g_export_changes;
        publish_budget();
        changed();
    }
    return n;
}

void clones_packs_end() {
    std::lock_guard l1(store_mutex());  // before g_mu, as everywhere: owner_label below takes it
    std::lock_guard lock(g_mu);
    for (Def& d : g_defs) {
        if (d.refused_buff && owner_label(d.refused_buff->owner).rfind("pack ", 0) == 0 && !g_seen_pack.count(guid_text(d.guid))) {
            stop_keeping(d);
            d.refused_buff.reset();
        }
        if (owner_label(d.owner).rfind("pack ", 0) == 0) {
            const bool orphan = !g_seen_pack.count(guid_text(d.guid));
            if (orphan != d.orphan) ++g_export_changes;
            d.orphan = orphan;
        }
    }
    publish_budget();  // an orphan's record is reserved, not in use
    sync_buff_capture_locked();
    buff_slots_notify_content_changed();
}

void gd_pack_add(KilnOwner owner, uint32_t section, const gjson& list, const std::string& source, ApplyResult* out) {
    if (!list.is_array()) {
        out->errors.push_back(std::string(section_name(section)) + ".add: a list of definitions");
        return;
    }
    // One batch for the list: a data pack applied while a world runs (a reload, a pack that comes later) and the content
    // sync's definitions on a client register one by one, the buff header is built once at the end.
    std::lock_guard l1(store_mutex());
    std::lock_guard lock(g_mu);
    struct Batch {
        bool outer = !g_batch;
        Batch() { g_batch = true; }
        ~Batch() {
            if (!outer) return;
            batch_finish(active_world());
            g_batch = false;
        }
    } batch;
    std::vector<std::array<uint8_t, 16>> added_guids;
    for (const gjson& d : list) {
        std::string rep;
        if (clones_define(owner, section, d.dump(), true, source, &rep) != KILN_OK) {
            const gjson r = gjson::parse(rep, nullptr, false);
            out->errors.push_back(std::string(section_name(section)) + ".add " + d.value("name", "?") + ": " +
                                  (r.is_object() ? r.value("error", "refused") : "refused"));
        } else {
            ++out->applied;
            const gjson r = gjson::parse(rep, nullptr, false);
            const std::string gtxt = d.contains("guid") && d["guid"].is_string() ? d["guid"].get<std::string>()
                                   : r.is_object() && r.contains("entry") && r["entry"].is_object()
                                       ? r["entry"].value("guid", "")
                                       : std::string();
            uint8_t g[16]{};
            if (!gtxt.empty() && guid_parse(gtxt, g)) {
                std::array<uint8_t, 16> k{};
                std::memcpy(k.data(), g, 16);
                added_guids.push_back(k);
            } else if (r.is_object() && r.contains("warnings")) {
                for (const gjson& w : r["warnings"]) out->warnings.push_back(w.is_string() ? w.get<std::string>() : w.dump());
            }
        }
    }
    if (const uintptr_t w = active_world(); w && g_api->on_world_thread(active_kind()) && res_ready()) retry_fields(w);
    for (const auto& k : added_guids)
        if (const auto it = find_def(k.data()); it != g_defs.end())
            for (const std::string& w : it->warnings) out->warnings.push_back(w);
}

}  // namespace kc::gd

namespace kc {

// A template clone kiln.gamedata defines (code, a data pack's "add" list, or a server's content state) and has not
// refused: an item may name it before the world registers it, since a world registers every clone before anything can
// place one. (Kitbash otherwise accepts only templates already loaded.)
bool gd_template_defined(const uint8_t guid[16]) {
    std::lock_guard lock(gd::g_mu);
    for (const gd::Def& d : gd::g_defs)
        if (d.section == KILN_GD_TEMPLATES && !d.orphan && d.state != "error" && std::memcmp(d.guid, guid, 16) == 0) return true;
    return false;
}

uint64_t gd_template_generation() { return gd::g_template_gen.load(std::memory_order_relaxed); }
uint64_t gd_definition_changes() { return gd::g_export_changes.load(std::memory_order_relaxed); }  // no lock: the client's Pre asks

// A perk clone kiln.gamedata defines and has not refused (a mod's PerkBlock lowers to one, a data pack's "add" list too): an
// item's kitbash "perks" may name it before a world registers it in its perk registry (0.2.0-dev.32.37).
bool gd_perk_defined(const uint8_t guid[16]) {
    std::lock_guard lock(gd::g_mu);
    for (const gd::Def& d : gd::g_defs)
        if (d.section == KILN_GD_PERKS && !d.orphan && d.state != "error" && std::memcmp(d.guid, guid, 16) == 0) return true;
    return false;
}

bool gd_perk_named(const std::string& name, const std::string& mod, uint8_t out[16]) {
    if (name.empty()) return false;
    // "<mod>:<name>" is the blocks' way to name another mod's block; its clone is "<mod>.<name>"
    std::string key = name;
    if (const size_t colon = key.find(':'); colon != std::string::npos && colon > 0 && key.rfind("game:", 0) != 0) key[colon] = '.';
    if (key.rfind("game:", 0) == 0) key = key.substr(5);
    const std::string own = mod.empty() ? std::string() : mod + "." + key;
    std::lock_guard lock(gd::g_mu);
    // the item's own mod's block first: a bare name is its own block's before any other clone of that exact name
    for (const std::string& k : {own, key}) {
        if (k.empty()) continue;
        for (const gd::Def& d : gd::g_defs)
            if (d.section == KILN_GD_PERKS && !d.orphan && d.state != "error" && d.name == k) {
                std::memcpy(out, d.guid, 16);
                return true;
            }
    }
    if (!gd::res_ready()) return false;
    if (const gd::GEntry* e = gd::greg(KILN_GD_PERKS).lookup(key); e && !e->clone) {
        std::memcpy(out, e->guid, 16);
        return true;
    }
    return false;
}

// ---- mod-made entries through the registry (registry_entries.h, dev.32 round 3 lane G6) ----------------------------------
// The registries name the game's entries; a clone is an entry of one only when the registry added it (AddLike) or adopted
// it (an older front-end's definition at the stage's hand-over): those GUIDs are kept here, and the live back-end finds such
// a clone in kiln.gamedata's sections as it finds a game entry.
namespace {
std::mutex g_registry_mu;
std::set<std::array<uint8_t, 16>> g_registry_guids;
std::array<uint8_t, 16> guid_key(const uint8_t guid[16]) {
    std::array<uint8_t, 16> k{};
    std::memcpy(k.data(), guid, 16);
    return k;
}
}  // namespace
void clones_registry_mark(const uint8_t guid[16]) {
    std::lock_guard lock(g_registry_mu);
    g_registry_guids.insert(guid_key(guid));
}
bool clones_registry_known(const uint8_t guid[16]) {
    std::lock_guard lock(g_registry_mu);
    return g_registry_guids.count(guid_key(guid)) != 0;
}
bool clones_section_available(uint32_t section, std::string* why) {
    if (section == KILN_GD_TEMPLATES && !gd::g_templates)
        return *why = "template clones are not available on this build (gamedata.template_clones is not resolved)", false;
    if (section != KILN_GD_TEMPLATES && section != KILN_GD_SEQUENCES && section != KILN_GD_PERKS && section != KILN_GD_BUFFS)
        return *why = std::string(gd::section_name(section)) + " has no clones", false;
    return true;
}
std::string clones_state(const uint8_t guid[16], std::string* problem) {
    std::lock_guard lock(gd::g_mu);
    const auto it = gd::find_def(guid);
    if (it == gd::g_defs.end()) return {};
    if (problem) *problem = it->problem;
    return it->state;
}
std::vector<FrontEndEntry> clones_front_end_entries() {
    std::vector<FrontEndEntry> out;
    std::lock_guard l1(store_mutex());  // before g_mu, as everywhere: owner_label takes it
    std::lock_guard lock(gd::g_mu);
    for (const gd::Def& d : gd::g_defs) {
        if (d.orphan || d.placeholder || d.state == "error" || d.mod.empty() || d.source.rfind("registry:", 0) == 0) continue;
        if (d.section != KILN_GD_TEMPLATES && d.section != KILN_GD_SEQUENCES && d.section != KILN_GD_PERKS && d.section != KILN_GD_BUFFS) continue;
        const std::string label = owner_label(d.owner);
        if (label == "server sync") continue;  // a joined client's copy of the server's definitions: the server's entries
        std::string guid = guid_text(d.guid);
        for (char& c : guid) c = static_cast<char>(c >= 'A' && c <= 'Z' ? c - 'A' + 'a' : c);
        const char* what = label.rfind("pack ", 0) == 0 ? "a data pack's add list"
                         : label.rfind("boot:", 0) == 0 ? "a block (boot generation)"
                         : label.rfind("blocks:", 0) == 0 ? "a block"
                         : "kiln.gamedata define";
        std::string base = d.base;
        if (d.section == KILN_GD_TEMPLATES) {
            if (std::string resolved = gd::resolve_template_base_guid(d.base, &d); !resolved.empty()) base = std::move(resolved);
            else if (!d.resolved_base.empty()) base = d.resolved_base;
        }
        out.push_back({true, d.section, std::move(guid), d.name, std::move(base), d.mod, what});
    }
    return out;
}

void gd::clones_boot_failed(std::vector<BootFailed>* out) {
    std::lock_guard lock(gd::g_mu);
    for (const gd::Def& d : gd::g_defs)
        if (d.state == "error" && !d.orphan && owner_label(d.owner).rfind("boot:", 0) == 0)
            out->push_back({d.mod, d.name, std::string(gd::section_name(d.section)) + " clone " + d.name + " (" + guid_text(d.guid) +
                                               ") was not registered when a world loaded: " + d.problem});
}

}  // namespace kc
