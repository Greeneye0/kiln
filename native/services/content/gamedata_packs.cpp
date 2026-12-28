// SPDX-License-Identifier: MIT
// gate: binder definitions (the gamedata sections' layers: a mod built for the Gate's itemdata, perks and arsenals rules reach here only as its registry edits, packs.cpp)
// kiln.content gamedata: changes as layers in kiln.content's store, and the data-pack sections.
//
//  - A value change is one store slot per leaf (kind GD_KIND_BASE + section, id = entry id, field = an index into the
//    path table). The store keeps the game's original bytes and one layer per owner, as for items.
//  - Tooltips: a config with a loca tag that sits next to a `uiValues` list (ItemInfo, Perk, BuffType, SkillTreeNode)
//    has a uiValue whose locaId = FNV-1a(locaTag); it follows the config, scaled by the config's valueFormat
//    (Normal x1, Percentage x100, Duration x1000 (ms), DurationMilliseconds x1 (the config holds ms), Float x100), as the same owner's layer. A row is found by its
//    locaId, never by its place, and the content sync does not send it: the receiver's config brings it, to the row with that locaId.
//  - Config adds: a config a Configurations array lacks is added by pointing the array's 8-byte header at a copy in
//    Kiln's memory (each element's self-relative offset rebased) plus a new element built from an existing entry of
//    that config id elsewhere in the game data, one per (array, config id) whoever adds it; its value is a slot as any
//    other. Each owner's layer on the header is evaluated: the list below with that owner's configs after it, so every
//    owner's adds reach the game (packs in load order, then code); revert = the original 8 bytes.
//  - Event order: the sequence walker (server 0x34620) stops at the first event at or after the window's end, so a
//    sub-sequence's events must stay sorted by time. After time changes, the events header points at a sorted copy
//    (an internal layer), recomputed from the effective times whenever layers change.
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <map>
#include <mutex>
#include <optional>
#include <set>
#include <unordered_set>

#include "../../core/src/owners_internal.h"
#include "gamedata.h"
#include "gamedata_beside.h"
#include "refs.h"
#include "registry_entries.h"
#include "template_flags.h"
#include "../players/progression_internal.h"
#include "../items/items_internal.h"
#include "resource_read.h"

namespace kc {
namespace gd {

namespace {

constexpr int32_t kSubAdd = kGdSubAdd;  // Slot.sub: a Configurations array header (config adds; content.h, the registry adds too)
constexpr int32_t kSubOrder = 201;  // Slot.sub: a sub-sequence's events header (sorted copy)
constexpr int32_t kSubUi = kGdSubUi;  // Slot.sub: the header of a list of rows (tooltip rows, a buff's VFX entries), a whole new list

std::vector<std::string> g_paths;
std::unordered_map<std::string, int32_t> g_path_index;

struct SlotInfo {
    uint32_t section = 0, id = 0;
    std::string name, path;
    Field f;
    int32_t sub = -1;
    uintptr_t configs = 0;   // kSubAdd: the Configurations struct
    const char* array = "";  // kSubAdd: "simple" / "scaled"
    bool follow = false;     // a tooltip row that follows a config (pair_tooltip): the config is what the content sync sends
};
std::unordered_map<uintptr_t, SlotInfo> g_info;
// The ids a rule named itself (by owner and slot): that rule's reference beside one does not write over it. The layer's seq says
// whether it is still there; a layer dropped or put again since is not this one.
struct NamedId {
    uint64_t seq;
    std::string source;
};
std::map<std::pair<KilnOwner, uintptr_t>, NamedId> g_named_ids;
std::set<std::string> g_said_refs;  // what a reference's target was warned about, once per rule (code: per mod), type and GUID
std::set<std::pair<std::string, std::string>> g_unconfirmed;  // (type, GUID): targets a rule's value named that Kiln could not confirm

// config adds: (owner, header) -> the configs this owner adds to that array, in order
struct Added {
    uint32_t id;
    uintptr_t data;
    uint32_t hash, size;
    std::vector<uintptr_t> leaves{};  // the config's slots this owner put (its value, a field of it)
};
std::map<std::pair<KilnOwner, uintptr_t>, std::vector<Added>> g_added;
std::unordered_map<uintptr_t, uintptr_t> g_added_data;  // an added element's data -> its Configurations array header
// The configs packs and code add: one element per (configs header, config id) in Kiln's near memory, made once per world and never
// freed, whoever adds it, so the same config added by two owners is one config whose value is a slot as any other (two values: the
// later owner's wins, a conflict). Each owner's layer on the header is evaluated (store_put_eval_below): the list below with this
// owner's configs after it, one already there not added twice (the registry's rule for its adds, registry_live.cpp cfg_list_eval).
// So every owner's adds reach the game, in the layers' order (packs in load order, then code), and an owner that goes takes its own
// adds alone. Before, each owner's layer was the game's list with its own adds: the top one's alone reached the game.
struct SharedConfig {
    uintptr_t data;
    uint32_t hash, size;
};
std::map<std::pair<uintptr_t, uint32_t>, SharedConfig> g_shared;            // (header, config id) -> the element
std::unordered_map<uintptr_t, std::pair<uintptr_t, uint32_t>> g_shared_of;  // an element's data -> (header, config id)
// An owner whose layer is the game's list with its own adds and nothing below ({"mul": 1} on an added config: the content sync's
// "match the server"): a plain layer, as before.
std::set<std::pair<KilnOwner, uintptr_t>> g_added_exact;
// The lists made, by (header, the list below's 8 bytes, the configs put after it): the same layers make the same list again, at
// every flush, without new memory (a copy is never freed: the game may still read it).
std::map<std::vector<uintptr_t>, uintptr_t> g_list_copies;
std::set<uintptr_t> g_list_failed;  // headers whose list a layer could not make: logged once
// The blocks config adds made in Kiln's near memory (never freed), each with the configs header it was made for: each added
// config and each array add_config writes (the game's elements, then the added ones). A config add points an entry's configs
// out of its resource, so the bounded reads of a resource (gd_variant_slots, the registry views) read the blocks made for a
// header inside that resource as well (config_add_bytes): else the event would read as having no config at all, its own ones
// too. Its own lock, a leaf: the views ask from any thread
struct AddedBlock {
    size_t size;
    uintptr_t header;
};
std::mutex g_added_bytes_mu;
std::map<uintptr_t, AddedBlock> g_added_bytes;
std::atomic<bool> g_any_added_bytes{false};  // set with the first block: until then (an unmodded world) no read takes the lock
void note_added_bytes(uintptr_t at, size_t n, uintptr_t header) {
    if (!at || !n) return;
    std::lock_guard l(g_added_bytes_mu);
    g_added_bytes[at] = AddedBlock{n, header};
    g_any_added_bytes.store(true, std::memory_order_release);  // before the header that points at the block is written
}
[[maybe_unused]] const bool g_moved_lists_noted = (moved_list_note = &note_added_bytes, true);  // every other list Kiln moves

// sub-sequences whose event times were changed: events header -> (entry id)
std::map<uintptr_t, uint32_t> g_touched;
// events header -> the order (its events, first to last) no list of Kiln's could hold: not made again at every changes_tick, said once
std::map<uintptr_t, std::vector<uintptr_t>> g_order_failed;
KilnOwner g_internal = 0;
uint64_t g_seq = 0;
bool g_modified_stale = true;  // entry_modified's cache

int32_t path_index(const std::string& p) {
    auto it = g_path_index.find(p);
    if (it != g_path_index.end()) return it->second;
    const int32_t i = static_cast<int32_t>(g_paths.size());
    g_paths.push_back(p);
    g_path_index.emplace(p, i);
    return i;
}

std::string last_name(const std::string& path) {
    size_t i = path.find_last_of(".]");
    if (i == std::string::npos) return path;
    return path.substr(i + 1);
}

bool put(KilnOwner owner, uint64_t seq, uint32_t section, const GEntry& e, const std::string& path, const Field& f,
         uintptr_t addr, const uint8_t* bytes, const std::string& source, int32_t sub = -1) {
    if (!store_put(owner, seq, GD_KIND_BASE + section, e.id, path_index(path), sub, addr, f.bytes, bytes, source)) return false;
    SlotInfo& si = g_info[addr];
    si.section = section, si.id = e.id, si.name = e.name, si.path = path, si.f = f, si.sub = sub, si.follow = false;
    return true;
}

bool original_bytes(uintptr_t addr, uint8_t n, uint8_t* out) {
    std::memset(out, 0, 16);
    return store_original(addr, n, out) || rd(addr, out, n);
}

// a path to a list of rows ("uiValues", a buff's "whileApplied" / "onCreate"), not to a value in one
bool rows_path(const std::string& path) {
    const std::string n = last_name(path);
    return n == "uiValues" || n == "whileApplied" || n == "onCreate";
}

// ---- tooltips ----
int64_t ui_scale(uint8_t format, double v, bool* ok) {
    *ok = true;
    switch (format) {
        case 0: return std::llround(v);              // Normal
        case 1: return std::llround(v * 100.0);      // Percentage
        case 2: return std::llround(v * 1000.0);     // Duration: seconds in the config, ms in the row
        case 3: return std::llround(v);              // DurationMilliseconds: ms in both (attr-gear: the game's data, e.g. a
                                                     // fishing sword's -350 ms Stamina Regeneration Delay row holds -350)
        case 4: return std::llround(v * 100.0);      // Float
        default: *ok = false; return 0;
    }
}

// A list's data and length as the layers below the registry band give its header (packs' and the game's), memory where no layer is
// on it (attr-gear R1): what kiln.gamedata's rules and the registry's bindings find rows and configs in, never a list a registry
// layer put in place (the configs and tooltip rows the registry adds to an item are its own layer's, above every pack).
bool blob_array_below(uintptr_t header, uintptr_t* data, uint32_t* n) {
    uint8_t hb[8] = {};
    if (!store_below_registry(header, 8, hb)) return blob_array(header, data, n);
    int32_t rel = 0;
    uint32_t cnt = 0;
    std::memcpy(&rel, hb, 4), std::memcpy(&cnt, hb + 4, 4);
    if (cnt > 1000000) return false;
    *n = rel ? cnt : 0;
    *data = rel && cnt ? header + static_cast<intptr_t>(rel) : 0;
    return true;
}

void pair_tooltip(KilnOwner owner, uint64_t seq, uint32_t section, const GEntry& e, const Resolved& r, const Field& f,
                  const uint8_t* bytes, bool reset, const std::string& source) {
    if (!r.config || !r.uivalues_owner || !r.uivalues_type || !r.config_type) return;
    // only the config's value has a tooltip (not its scaleFactor, ...)
    const TField* own_value = r.config_type->field("value");
    if (!own_value || r.config + own_value->offset != r.node.addr) return;
    const TType* ui_t = type_named("keen::ImpactUiValue");
    // ImpactConfig base: locaTag (16 B), valueFormat, at the same offsets in every derived config
    const TType* ct = r.config_type;
    if (!ui_t) return;
    const TField* lt = ct->field("locaTag");
    const TField* vf = ct->field("valueFormat");
    const TField* uiv = r.uivalues_type->field("uiValues");
    const TField* lid = ui_t->field("locaId");
    const TField* uval = ui_t->field("value");
    if (!lt || !vf || !uiv || !lid || !uval) return;
    uint8_t tag[16];
    if (!rd(r.config + lt->offset, tag, 16)) return;
    bool any = false;
    for (uint8_t b : tag) any = any || b;
    if (!any) return;
    uint8_t format = 0;
    rdv(r.config + vf->offset, format);
    const uint32_t loca = fnv1a(tag, 16);
    uintptr_t data = 0;
    uint32_t n = 0;
    if (!blob_array_below(r.uivalues_owner + uiv->offset, &data, &n)) return;  // the rows below the registry's (attr-gear R1)
    for (uint32_t i = 0; i < n; ++i) {
        const uintptr_t u = data + static_cast<uintptr_t>(i) * ui_t->size;
        uint32_t id = 0;
        if (!rdv(u + lid->offset, id) || id != loca) continue;
        const uintptr_t at = u + uval->offset;
        if (reset) {
            store_drop(owner, at);
            return;
        }
        Field uf;
        uf.bytes = 4, uf.vt = KILN_CV_INT, uf.is_signed = true, uf.type_name = "keen::sint32", uf.writable = true;
        uint8_t b[16] = {}, corig[16];
        if (original_bytes(r.node.addr + f.offset, f.bytes, corig) && std::memcmp(corig, bytes, f.bytes) == 0) {
            original_bytes(at, 4, b);  // the config at the game's value (a "match the server"): the row at the game's value, as it was
        } else {
            bool ok = false;
            const int64_t v = ui_scale(format, as_double(decode(f, bytes)), &ok);
            if (!ok) return;
            const int32_t v32 = static_cast<int32_t>(std::clamp<int64_t>(v, INT32_MIN, INT32_MAX));
            std::memcpy(b, &v32, 4);
        }
        // the tooltip path sits next to the configs: "<owner path>.uiValues[i].value"
        std::string base = r.path;
        const size_t cut = base.find(".impactValues");
        const size_t cut2 = base.find(".configValues");
        std::string prefix = cut != std::string::npos ? base.substr(0, cut) : cut2 != std::string::npos ? base.substr(0, cut2) : "";
        if (base.rfind("impactValues", 0) == 0 || base.rfind("configValues", 0) == 0) prefix.clear();
        if (put(owner, seq, section, e, (prefix.empty() ? "" : prefix + ".") + "uiValues[" + std::to_string(i) + "].value", uf, at, b, source))
            g_info[at].follow = true;
        return;
    }
}

// ---- config adds ----
// The header of the list `below` (8 bytes, the list at `header`) with each of `adds` the list lacks after it. The copy is Kiln's near
// memory, made once per (header, below, adds put after it). false + why: the list stays as it is.
bool list_with(uintptr_t header, const std::vector<SharedConfig>& adds, const uint8_t* below, uint8_t* out, std::string* why) {
    std::memcpy(out, below, 8);
    int32_t rel = 0;
    uint32_t n = 0;
    std::memcpy(&rel, below, 4), std::memcpy(&n, below + 4, 4);
    if (!rel) n = 0;
    if (n > 100000) return *why = "the configs are not readable", false;
    const uintptr_t data = n ? header + static_cast<intptr_t>(rel) : 0;
    std::vector<SharedConfig> els;
    std::unordered_set<uintptr_t> have;
    for (uint32_t i = 0; i < n; ++i) {
        uint8_t b[12] = {};
        if (!rd(data + static_cast<uintptr_t>(i) * 12, b, 12)) return *why = "the configs are not readable", false;
        SharedConfig x{};
        int32_t r = 0;
        std::memcpy(&x.hash, b, 4), std::memcpy(&r, b + 4, 4), std::memcpy(&x.size, b + 8, 4);
        x.data = x.hash ? data + static_cast<uintptr_t>(i) * 12 + 4 + static_cast<intptr_t>(r) : 0;
        els.push_back(x), have.insert(x.data);
    }
    uint64_t below8 = 0;
    std::memcpy(&below8, below, 8);
    std::vector<uintptr_t> key{header, static_cast<uintptr_t>(below8)};
    for (const SharedConfig& a : adds)
        if (have.insert(a.data).second) els.push_back(a), key.push_back(a.data);
    if (els.size() == n) return true;  // the list below holds them all already
    uintptr_t arr = 0;
    if (const auto it = g_list_copies.find(key); it != g_list_copies.end()) {
        if (!it->second) return *why = "the configs are out of reach", false;  // refused once: not made again at every evaluation
        arr = it->second;
    } else {
        // Its header points at the list (for a buff record the header in Kiln's copy of the buffs too) and the list at every
        // element, and the elements can lie in two places too far apart for one address to stand for them.
        uintptr_t lo = header, hi = header;
        const auto reach = [&](uintptr_t at) { lo = std::min(lo, at), hi = std::max(hi, at); };
        if (g_buff_copy_of) reach(g_buff_copy_of(header));
        for (const SharedConfig& x : els)
            if (x.data) reach(x.data);
        auto* p = static_cast<uint8_t*>(near_alloc_between(header, lo, hi, els.size() * 12));
        if (!p) return *why = "no memory near the configs", false;
        arr = reinterpret_cast<uintptr_t>(p);
        for (size_t i = 0; i < els.size(); ++i) {
            const uintptr_t el = arr + i * 12;
            const int64_t r = els[i].data ? static_cast<int64_t>(els[i].data) - static_cast<int64_t>(el + 4) : 0;
            if (r < INT32_MIN || r > INT32_MAX) {
                g_list_copies.emplace(std::move(key), 0);
                return *why = "the configs are out of reach", false;
            }
            const int32_t r32 = static_cast<int32_t>(r);
            std::memcpy(p + i * 12, &els[i].hash, 4), std::memcpy(p + i * 12 + 4, &r32, 4), std::memcpy(p + i * 12 + 8, &els[i].size, 4);
        }
        note_added_bytes(arr, els.size() * 12, header);
        g_list_copies.emplace(std::move(key), arr);
    }
    const int64_t hrel = static_cast<int64_t>(arr) - static_cast<int64_t>(header);
    if (hrel < INT32_MIN || hrel > INT32_MAX) return *why = "the configs are out of reach", false;
    const int32_t h32 = static_cast<int32_t>(hrel);
    const uint32_t total = static_cast<uint32_t>(els.size());
    std::memcpy(out, &h32, 4), std::memcpy(out + 4, &total, 4);
    return true;
}

// The element of config `id` for the list at `header`, made from the exemplar the first time (its loca tag cleared: no tooltip).
const SharedConfig* shared_config(uintptr_t header, uint32_t id, const Exemplar& ex, const TType* vt, std::string* err) {
    if (const auto it = g_shared.find({header, id}); it != g_shared.end()) return &it->second;
    const uintptr_t copy = g_buff_copy_of ? g_buff_copy_of(header) : header;  // a buff's header is in Kiln's copy too
    auto* p = static_cast<uint8_t*>(near_alloc_between(header, copy, copy, ex.size));
    if (!p) return *err = "no memory near the configs", nullptr;
    const uintptr_t data = reinterpret_cast<uintptr_t>(p);
    note_added_bytes(data, ex.size, header);
    std::memcpy(p, ex.bytes.data(), ex.size);
    if (const TField* lt = vt->field("locaTag"); lt && lt->offset + 16 <= ex.size) std::memset(p + lt->offset, 0, 16);  // no tooltip
    g_shared_of[data] = {header, id};
    g_added_data[data] = header;
    return &(g_shared[{header, id}] = SharedConfig{data, ex.hash, ex.size});
}

// The owner's layer on a configs list: its adds after the list below (evaluated), or after a "match the server" the game's list
// with its adds (plain). No adds and no "match the server": its layer comes off.
bool put_list(KilnOwner owner, uint64_t seq, uint32_t section, const GEntry& e, uintptr_t header, const std::string& hpath,
              uintptr_t configs, const char* array, const std::string& source, std::string* err) {
    const auto key = std::make_pair(owner, header);
    const auto it = g_added.find(key);
    const bool matched = g_added_exact.count(key) != 0;
    // the content sync's put-back is its code layer; what the server sent lies above it on its own, over the client's list there
    const bool exact = matched && !is_sync_seq(seq);
    std::vector<SharedConfig> adds;
    if (it != g_added.end())
        for (const Added& a : it->second) adds.push_back(SharedConfig{a.data, a.hash, a.size});
    if (adds.empty() && !matched) {
        if (it != g_added.end()) g_added.erase(it);
        store_drop(owner, header);
        return true;
    }
    // over the game's list first: an add that cannot be made is this entry's error now, not a layer that adds nothing
    uint8_t ob[16], hb[16] = {};
    original_bytes(header, 8, ob);
    if (!list_with(header, adds, ob, hb, err)) return false;
    Field hf;
    hf.bytes = 8, hf.vt = KILN_CV_NONE, hf.type_name = "keen::impact::ConfigurationArray";
    bool ok = false;
    if (exact) {
        ok = put(owner, seq, section, e, hpath, hf, header, hb, source, kSubAdd);
    } else {
        const std::string what = std::string(section_name(section)) + " " + e.name + "." + hpath;
        LayerEval ev = [header, adds, what](const uint8_t* below, uint8_t, uint8_t* out, std::string* why) {
            if (list_with(header, adds, below, out, why)) return true;
            if (g_list_failed.insert(header).second) LOGW("gamedata: %s: configs added: %s (the list stays as below)", what.c_str(), why->c_str());
            return false;
        };
        ok = store_put_eval_below(owner, seq, GD_KIND_BASE + section, e.id, path_index(hpath), kSubAdd, header, 8, std::move(ev), source);
        if (ok) {
            SlotInfo& si = g_info[header];
            si.section = section, si.id = e.id, si.name = e.name, si.path = hpath, si.f = hf, si.sub = kSubAdd, si.follow = false;
        }
    }
    if (!ok) return *err = "the configs are not readable", false;
    SlotInfo& si = g_info[header];
    if (configs) si.configs = configs;
    if (array && *array) si.array = array;
    store_set_gate(header);  // written after the values of its entry (its configs' values among them), as the registry's list
    return true;
}
// The list's path and Configurations as the owner's first add named them (an add after that goes by an existing config's path).
std::string list_path(uintptr_t header, uintptr_t* configs, const char** array) {
    const auto inf = g_info.find(header);
    if (inf == g_info.end()) return "";
    *configs = inf->second.configs, *array = inf->second.array;
    return inf->second.path;
}

// This owner's add of config `id` to the list at `header` comes off, with its values of the config; false: it had none.
bool remove_config(KilnOwner owner, uintptr_t header, uint32_t id) {
    const auto it = g_added.find({owner, header});
    if (it == g_added.end()) return false;
    auto a = std::find_if(it->second.begin(), it->second.end(), [&](const Added& x) { return x.id == id; });
    if (a == it->second.end()) return false;
    for (uintptr_t at : a->leaves) store_drop(owner, at);
    it->second.erase(a);
    return true;
}
// This owner's value of one field `at` of config `id` in the list at `header` came off: when the owner sets nothing else of the config,
// its add of it comes off too, so the config does not stay in the list for an owner that sets none of it. true: the add came off.
bool forget_field(KilnOwner owner, uintptr_t header, uint32_t id, uintptr_t at) {
    const auto it = g_added.find({owner, header});
    if (it == g_added.end()) return false;
    const auto a = std::find_if(it->second.begin(), it->second.end(), [&](const Added& x) { return x.id == id; });
    if (a == it->second.end()) return false;
    std::erase(a->leaves, at);
    return a->leaves.empty() && remove_config(owner, header, id);
}
// Every add of this owner to the list at `header` comes off, its values and its layer on the list ("match the server" too).
bool drop_adds(KilnOwner owner, uintptr_t header) {
    bool any = false;
    if (const auto it = g_added.find({owner, header}); it != g_added.end()) {
        for (const Added& a : it->second)
            for (uintptr_t at : a.leaves) any = store_drop(owner, at) || any;
        g_added.erase(it);
    }
    g_added_exact.erase({owner, header});
    return store_drop(owner, header) || any;
}

// Conflicts on a configs list (content.h gd_list_add_lost): the elements of the list `hb` (its 8-byte header, at `header`), each as
// (its data, its config id; 0 where the reflection gives none). false: not readable.
bool list_elements(uintptr_t header, const uint8_t* hb, std::vector<std::pair<uintptr_t, uint32_t>>* out) {
    int32_t rel = 0;
    uint32_t n = 0;
    std::memcpy(&rel, hb, 4), std::memcpy(&n, hb + 4, 4);
    if (!rel) n = 0;
    if (n > 100000) return false;
    const uintptr_t data = n ? header + static_cast<intptr_t>(rel) : 0;
    for (uint32_t i = 0; i < n; ++i) {
        uint32_t h = 0, size = 0;
        uintptr_t d = 0;
        if (!blob_variant(data + static_cast<uintptr_t>(i) * 12, &h, &d, &size)) return false;
        const TType* vt = d ? type_hash(h) : nullptr;
        vt = vt ? vt->resolved() : nullptr;
        const TField* idf = vt ? vt->field("configId") : nullptr;
        uint32_t id = 0;
        if (!idf || !rdv(d + idf->offset, id)) id = 0;
        out->emplace_back(d, id);
    }
    return true;
}
// A config `owner`'s layer `mine` adds over `below` that the game does not bind in `top`: gone from it (a list put back above, the content
// sync's "match the server"), or another element of its config id after it (the registry's copy of an item's staminaCost: the game binds
// the last copy of an id). Its adds: the elements `below` lacks, and the configs this owner adds (g_added) that its list holds, also one
// `below` has already (another owner's add of the same config: one element, in the earlier owner's place). Two owners' adds of different
// configs both apply: none. Unreadable: listed.
bool list_add_lost(uintptr_t header, KilnOwner owner, const uint8_t* below, const uint8_t* mine, const uint8_t* top) {
    std::vector<std::pair<uintptr_t, uint32_t>> b, m, t;
    if (!list_elements(header, below, &b) || !list_elements(header, mine, &m) || !list_elements(header, top, &t)) return true;
    std::unordered_set<uintptr_t> under, read, own;
    for (const auto& x : b) under.insert(x.first);
    if (const auto it = g_added.find({owner, header}); it != g_added.end())
        for (const Added& a : it->second) own.insert(a.data);
    std::unordered_map<uint32_t, uintptr_t> bound;  // config id -> the element the game binds for it (the last one)
    for (const auto& [d, id] : t) {
        read.insert(d);
        if (id) bound[id] = d;
    }
    for (const auto& [d, id] : m) {
        if (!d || (under.count(d) && !own.count(d))) continue;  // the list below's own (the game's, another layer's add)
        if (!read.count(d) || (id && bound[id] != d)) return true;
    }
    return false;
}
[[maybe_unused]] const bool g_list_conflicts_hooked = (gd_list_add_lost = &list_add_lost, true);

// parse_leaf as a rule's or a code write's value takes it: a reference whose target Kiln cannot confirm is taken, and kiln.log
// says so once a rule, or once a mod for code (`where`: the first entry and path it is on). *keep: not this one, a joined server's
// value whose target this game lacks (the mod is not here): the game's own stays, as before a target was taken unconfirmed. A
// graph that is not there is refused still (RefSay::needed), with parse_leaf's own words in *err.
bool parse_rule_leaf(KilnOwner owner, uint64_t seq, const Field& f, const gjson& value, const uint8_t* orig, uint8_t* out, bool* reset,
                     bool* keep, std::string* err, const std::string& source, const std::string& where) {
    *keep = false;
    if (parse_leaf(f, value, orig, out, reset, err)) {
        if (f.ref && value.is_string() && !g_unconfirmed.empty()) g_unconfirmed.erase({f.type_name, guid_text(out)});
        return true;
    }
    if (!f.ref) return false;
    auto parse = [&](RefSay* say) {
        const LenientRefs lenient(say);
        return parse_leaf(f, value, orig, out, reset, err);
    };
    RefSay say;
    say.brief = true;
    if (!parse(&say)) return false;
    const bool sync = is_sync_seq(seq), code = seq & kCodeSeq;
    if (say.needed && !sync) return false;
    const std::string guid = guid_text(out);
    g_unconfirmed.insert({f.type_name, guid});
    if (say.warning.empty() && say.note.empty()) return true;
    *keep = sync && !say.warning.empty();
    if (!g_said_refs.insert((code ? std::to_string(owner) : source) + "|" + f.type_name + "|" + guid).second) return true;
    say = {};
    parse(&say);
    const std::string text = say.warning.empty() ? say.note : say.warning + (sync ? ": this game keeps its own there" : say.then);
    const std::string& mod = DefiningMod::name();
    logf(say.warning.empty() ? KILN_LOG_INFO : KILN_LOG_WARN, "gamedata: %s%s: %s: %s", source.c_str(),
         mod.empty() ? "" : (" (mod " + mod + ")").c_str(), where.c_str(), text.c_str());
    return true;
}

bool add_config(KilnOwner owner, uint64_t seq, uint32_t section, const GEntry& e, const Resolved& r, const gjson& value,
                const std::string& source, std::string* err) {
    Exemplar ex;
    if (!config_exemplar(r.add_id, &ex, err)) return false;
    const TType* vt = type_hash(ex.hash);
    vt = vt ? vt->resolved() : nullptr;
    const TType* cfgs = type_named("keen::impact::Configurations");
    const char* array = ex.scaled ? "scaled" : "simple";
    const TField* af = cfgs ? cfgs->field(array) : nullptr;
    if (!vt || !af) {
        *err = "the config's type is not in the reflection";
        return false;
    }
    const uintptr_t header = r.add_configs + af->offset;
    // {"reset": true} (as parse_leaf reads it) on a config no owner added to this list: nothing comes off, and no element is made for it
    if (value.is_object() && value.value("reset", false) == true && !g_shared.count({header, r.add_id})) return true;
    const SharedConfig* sc = shared_config(header, r.add_id, ex, vt, err);
    if (!sc) return false;
    // the field this entry sets, in the config (its value unless the path names another)
    std::vector<Resolved> rs;
    std::string rerr;
    const std::string sub = r.add_rest.empty() ? "value" : r.add_rest;
    if (!resolve(Root::Plain, Node{vt, sc->data}, sub, &rs, &rerr) || rs.size() != 1) {
        *err = "the config has no " + sub + " (" + rerr + ")";
        return false;
    }
    Field f;
    if (!leaf_of(rs[0].node.t, &f)) {
        *err = sub + " is not a single value";
        return false;
    }
    const uintptr_t at = rs[0].node.addr + f.offset;
    uint8_t orig[16], b[16];
    original_bytes(at, f.bytes, orig);  // the config's own value (the exemplar's): an op is computed on it, as on a game value
    bool reset = false, keep = false;
    if (!parse_rule_leaf(owner, seq, f, value, orig, b, &reset, &keep, err, source, e.name + "." + r.path)) return false;
    if (keep) return true;
    const std::string prefix = r.path.substr(0, r.path.size() - (config_name(r.add_id).size() + (r.add_rest.empty() ? 0 : r.add_rest.size() + 1)));
    std::string ppath = prefix;
    if (!ppath.empty() && ppath.back() == '.') ppath.pop_back();
    const std::string hpath = ppath + (ppath.empty() ? "" : ".") + array;
    // {"reset": true} on a config the list does not hold yet (before a flush), as after a flush (apply_value): on the config, this owner's
    // add of it comes off with its values, its other adds to the list stay; on a field of it, that value, and the add when the owner sets
    // nothing else of the config. Never added: nothing
    if (reset) {
        if (sub != "value") {
            store_drop(owner, at);
            if (!forget_field(owner, header, r.add_id, at)) return true;
        } else if (!remove_config(owner, header, r.add_id)) {
            return true;
        }
        return put_list(owner, seq, section, e, header, hpath, r.add_configs, array, source, err);
    }
    auto& mine = g_added[{owner, header}];
    auto a = std::find_if(mine.begin(), mine.end(), [&](const Added& x) { return x.id == r.add_id; });
    const bool fresh = a == mine.end();
    if (fresh) {
        mine.push_back(Added{r.add_id, sc->data, sc->hash, sc->size});
        a = mine.end() - 1;
    }
    if (!put(owner, seq, section, e, r.path, f, at, b, source)) {
        if (fresh) mine.erase(a);
        *err = "the config is not readable";
        return false;
    }
    if (std::find(a->leaves.begin(), a->leaves.end(), at) == a->leaves.end()) a->leaves.push_back(at);
    if (!put_list(owner, seq, section, e, header, hpath, r.add_configs, array, source, err)) {
        if (fresh) {
            remove_config(owner, header, r.add_id);
            std::string ignored;
            put_list(owner, seq, section, e, header, hpath, r.add_configs, array, source, &ignored);  // its layer as it was
        }
        return false;
    }
    return true;
}

// ---- a whole list of rows ----
// "uiValues": [ {"locaId": "0xc9d82dea", "valueFormat": "Float", "value": 300}, ... ]: the rows of an item, a buff or a perk, in any number, in
// place of the game's. A buff's "whileApplied" and "onCreate" work the same way: [ {"slot": "Chest", "vfx": "<guid>", "offset.localOffset.y": 1} ].
// The list is Kiln's memory near the entry: the rows are written directly (they are this owner's), and only the list's header is a layered slot,
// so taking the owner off puts the game's list back and the content sync exports the list as one value. A field a row does not name is zero.
bool is_ui_values(const TType* t) {
    const TType* r = t ? t->resolved() : nullptr;
    if (!r || r->kind != K_BLOBARRAY) return false;
    const TType* in = r->inner();
    in = in ? in->resolved() : nullptr;
    return in && (in->name == "keen::ImpactUiValue" || in->name == "keen::WhileAppliedHelper" || in->name == "keen::OnCreateHelper");
}

// One row for the content sync: every field that isn't zero, by its path, which is what a row takes.
void row_leaves(const TType* decl, uintptr_t addr, const std::string& prefix, gjson* row, int depth) {
    Field f;
    if (leaf_of(decl, &f)) {
        uint8_t b[16] = {}, zero[16] = {};
        if (rd(addr + f.offset, b, f.bytes) && std::memcmp(b, zero, sizeof b) != 0) (*row)[prefix] = leaf_json(f, b, true);
        return;
    }
    const TType* t = decl ? decl->resolved() : nullptr;
    if (!t || depth > 8) return;
    if (t->kind == K_STRUCT) {
        for (const TField& x : t->fields) row_leaves(x.type(), addr + x.offset, prefix.empty() ? x.name : prefix + "." + x.name, row, depth + 1);
    } else if (t->kind == K_ARRAY) {
        const TType* el = t->inner();
        el = el ? el->resolved() : nullptr;
        if (!el || !el->size) return;
        const uint32_t n = t->count ? t->count : t->size / el->size;
        for (uint32_t i = 0; i < n && i < 256; ++i) row_leaves(el, addr + static_cast<uintptr_t>(i) * el->size, prefix + "[" + std::to_string(i) + "]", row, depth + 1);
    }
}

struct UiList {
    uintptr_t data = 0;
    uint32_t capacity = 0;
};
std::map<std::pair<KilnOwner, uintptr_t>, UiList> g_ui_lists;

bool rewrite_ui_values(KilnOwner owner, uint64_t seq, uint32_t section, const GEntry& e, const Resolved& r, const gjson& rows,
                       const std::string& source, std::string* err) {
    const TType* ui_t = r.node.t->resolved()->inner();
    ui_t = ui_t ? ui_t->resolved() : nullptr;
    if (!ui_t || ui_t->size == 0) {
        *err = "the tooltip row's type is not in the reflection";
        return false;
    }
    if (rows.size() > 64) {
        *err = "more than 64 tooltip rows";
        return false;
    }
    const uintptr_t header = r.node.addr;
    const uint32_t n = static_cast<uint32_t>(rows.size());
    UiList& list = g_ui_lists[{owner, header}];
    if (n > list.capacity) {
        const uintptr_t copy = g_buff_copy_of ? g_buff_copy_of(header) : header;  // a buff's header is in Kiln's copy too
        auto* mem = static_cast<uint8_t*>(near_alloc_between(header, copy, copy, static_cast<size_t>(n) * ui_t->size));
        if (!mem) {
            *err = "no memory near the entry";
            return false;
        }
        note_added_bytes(reinterpret_cast<uintptr_t>(mem), static_cast<size_t>(n) * ui_t->size, header);
        list.data = reinterpret_cast<uintptr_t>(mem);
        list.capacity = n;
    }
    if (list.data) std::memset(reinterpret_cast<void*>(list.data), 0, static_cast<size_t>(list.capacity) * ui_t->size);
    for (uint32_t i = 0; i < n; ++i) {
        const gjson& row = rows[i];
        const std::string at = "row " + std::to_string(i);
        if (!row.is_object()) {
            *err = at + " is not an object of the row's fields";
            return false;
        }
        const Node el{ui_t, list.data + static_cast<uintptr_t>(i) * ui_t->size};
        for (auto& [k, v] : row.items()) {
            std::vector<Resolved> rs;
            std::string rerr;
            Field f;
            if (!resolve(Root::Plain, el, k, &rs, &rerr) || rs.size() != 1 || !rs[0].node.t || !leaf_of(rs[0].node.t, &f)) {
                *err = at + ": a row has no field " + k;
                return false;
            }
            uint8_t zero[16] = {}, b[16] = {};
            bool reset = false;
            std::string perr;
            if (!parse_leaf(f, v, zero, b, &reset, &perr)) {
                *err = at + "." + k + ": " + perr;
                return false;
            }
            if (!reset) std::memcpy(reinterpret_cast<void*>(rs[0].node.addr + f.offset), b, f.bytes);
        }
    }
    const int64_t rel = n ? static_cast<int64_t>(list.data) - static_cast<int64_t>(header) : 0;
    if (rel < INT32_MIN || rel > INT32_MAX) {
        *err = "the rows are out of reach";
        return false;
    }
    uint8_t hb[16] = {};
    const int32_t r32 = static_cast<int32_t>(rel);
    std::memcpy(hb, &r32, 4);
    std::memcpy(hb + 4, &n, 4);
    Field hf;
    hf.bytes = 8, hf.vt = KILN_CV_NONE, hf.type_name = r.node.t->resolved()->name;
    if (!put(owner, seq, section, e, r.path, hf, header, hb, source, kSubUi)) {
        *err = "the list is not readable";
        return false;
    }
    return true;
}

// {"mul": 1} on the list (the content sync's "match the server"): this owner's layer puts the game's own list back.
bool game_ui_values(KilnOwner owner, uint64_t seq, uint32_t section, const GEntry& e, const Resolved& r, const std::string& source, std::string* err) {
    uint8_t ob[16];
    original_bytes(r.node.addr, 8, ob);
    Field hf;
    hf.bytes = 8, hf.vt = KILN_CV_NONE, hf.type_name = r.node.t->resolved()->name;
    if (put(owner, seq, section, e, r.path, hf, r.node.addr, ob, source, kSubUi)) return true;
    *err = "the list is not readable";
    return false;
}

// ---- event order ----
uint32_t event_time_offset(uint32_t hash) {
    static std::unordered_map<uint32_t, uint32_t> cache;
    auto it = cache.find(hash);
    if (it != cache.end()) return it->second;
    uint32_t off = 0xFFFFFFFF;
    const TType* t = type_hash(hash);
    t = t ? t->resolved() : nullptr;
    if (t && t->kind == K_STRUCT)
        if (const TField* f = t->field("time")) off = f->offset;
    cache.emplace(hash, off);
    return off;
}

void reorder(uintptr_t header, uint32_t id) {
    uint8_t ob[16];
    original_bytes(header, 8, ob);
    int32_t orel = 0;
    uint32_t n = 0;
    std::memcpy(&orel, ob, 4);
    std::memcpy(&n, ob + 4, 4);
    if (!orel || n < 2 || n > 4096) return;
    const uintptr_t odata = header + static_cast<intptr_t>(orel);
    struct Ev {
        uint32_t hash, size;
        uintptr_t data;
        int64_t time;
        uint32_t index;
    };
    std::vector<Ev> evs;
    for (uint32_t i = 0; i < n; ++i) {
        Ev v{};
        if (!blob_variant(odata + i * 12, &v.hash, &v.data, &v.size)) return;
        const uint32_t to = event_time_offset(v.hash);
        if (to == 0xFFFFFFFF || !rdv(v.data + to, v.time)) return;
        v.index = i;
        evs.push_back(v);
    }
    std::vector<Ev> sorted = evs;
    std::stable_sort(sorted.begin(), sorted.end(), [](const Ev& a, const Ev& b) { return a.time < b.time; });
    bool same = true;
    for (uint32_t i = 0; i < n; ++i) same = same && sorted[i].index == i;
    if (same) {
        store_drop(g_internal, header);
        return;
    }
    // the current internal order already this one?
    uint8_t cb[8];
    if (rd(header, cb, 8)) {
        int32_t crel = 0;
        uint32_t cn = 0;
        std::memcpy(&crel, cb, 4);
        std::memcpy(&cn, cb + 4, 4);
        if (crel != orel && cn == n) {
            bool match = true;
            for (uint32_t i = 0; i < n && match; ++i) {
                uint32_t h = 0, sz = 0;
                uintptr_t d = 0;
                match = blob_variant(header + crel + i * 12, &h, &d, &sz) && d == sorted[i].data;
            }
            if (match) return;
        }
    }
    const GEntry* e = greg(KILN_GD_SEQUENCES).get(id);
    if (!e) return;
    std::vector<uintptr_t> order;
    uintptr_t lo = header, hi = header;  // the header points at the list, the list at every event, wherever each one is
    for (const Ev& x : sorted) order.push_back(x.data), lo = std::min(lo, x.data), hi = std::max(hi, x.data);
    const auto failed = g_order_failed.find(header);
    if (failed != g_order_failed.end() && failed->second == order) return;
    const auto fail = [&](const char* why) {
        if (failed == g_order_failed.end())
            LOGW("gamedata: sequence %s: its events are not put in the order of their new times: %s (an event may come late or not at all)", e->name.c_str(), why);
        g_order_failed[header] = order;
    };
    auto* arr = static_cast<uint8_t*>(near_alloc_between(header, lo, hi, n * 12));
    if (!arr) return fail("no memory near the sequence for the list");
    const uintptr_t abase = reinterpret_cast<uintptr_t>(arr);
    note_added_bytes(abase, static_cast<size_t>(n) * 12, header);
    for (uint32_t i = 0; i < n; ++i) {
        const int64_t rel = static_cast<int64_t>(sorted[i].data) - static_cast<int64_t>(abase + i * 12 + 4);
        if (rel < INT32_MIN || rel > INT32_MAX) return fail("the list is out of reach of its events");
        const int32_t r32 = static_cast<int32_t>(rel);
        std::memcpy(arr + i * 12, &sorted[i].hash, 4);
        std::memcpy(arr + i * 12 + 4, &r32, 4);
        std::memcpy(arr + i * 12 + 8, &sorted[i].size, 4);
    }
    const int64_t hrel = static_cast<int64_t>(abase) - static_cast<int64_t>(header);
    if (hrel < INT32_MIN || hrel > INT32_MAX) return fail("the list is out of reach of the sequence");
    uint8_t hb[16] = {};
    const int32_t h32 = static_cast<int32_t>(hrel);
    std::memcpy(hb, &h32, 4);
    std::memcpy(hb + 4, &n, 4);
    Field hf;
    hf.bytes = 8, hf.vt = KILN_CV_NONE, hf.type_name = "keen::SequenceEvents";
    put(g_internal, next_code_seq(), KILN_GD_SEQUENCES, *e, "events", hf, header, hb, "gamedata: event order", kSubOrder);
}

void reorder_all() {
    for (auto& [h, id] : g_touched) reorder(h, id);
}

bool is_logic_entity_type_field(const Field& f, const Resolved& r) {
    if (!f.ref || last_name(r.path) != "type") return false;
    if (r.path.size() != 4 && (r.path.size() < 6 || r.path[r.path.size() - 5] != '.')) return false;
    const TType* rt = r.node.t ? r.node.t->resolved() : nullptr;
    return rt && rt->name == "keen::ObjectReference<keen::LogicEntityTypeDefinition>";
}

bool resolve_logic_type_id(const GRegistry& R, uint32_t section, const GEntry& e, const std::string& type_path,
                           std::string* out_path, Field* out_field, uintptr_t* out_addr) {
    std::string id_path = type_path.substr(0, type_path.size() - 4) + "typeId";
    std::vector<Resolved> ir;
    std::string ierr;
    if (!resolve(R.root, root_of(section, e), id_path, &ir, &ierr) || ir.size() != 1 || !ir[0].node.t) return false;
    const TType* cur = ir[0].node.t->resolved();
    for (int depth = 0; depth < 8 && cur && cur->kind == K_STRUCT && cur->fields.size() == 1; ++depth) {
        id_path = ir[0].path + "." + cur->fields[0].name;
        ir.clear();
        ierr.clear();
        if (!resolve(R.root, root_of(section, e), id_path, &ir, &ierr) || ir.size() != 1 || !ir[0].node.t) return false;
        cur = ir[0].node.t->resolved();
    }
    Field idf;
    if (!cur || cur->kind == K_STRUCT || !leaf_of(cur, &idf) ||
        idf.vt != KILN_CV_INT || idf.enum_kind != KILN_CONTENT_PLAIN || idf.bytes != 4)
        return false;
    *out_path = std::move(id_path);
    *out_field = idf;
    *out_addr = ir[0].node.addr + idf.offset;
    return true;
}

// The id beside the reference at r (gamedata_beside.h). None for a config's own value: what stands beside it is another config.
bool resolve_beside_id(const GRegistry& R, uint32_t section, const GEntry& e, const Resolved& r, const Field& f, std::string* out_path,
                       Field* out_field, uintptr_t* out_addr) {
    if (const TField* v = r.config && r.config_type ? r.config_type->field("value") : nullptr; v && r.config + v->offset == r.node.addr)
        return false;
    if (is_logic_entity_type_field(f, r)) return resolve_logic_type_id(R, section, e, r.path, out_path, out_field, out_addr);
    for (const std::string& path : beside::of(r.path)) {
        std::vector<Resolved> ir;
        std::string err;
        Field idf;
        if (!resolve(R.root, root_of(section, e), path, &ir, &err) || ir.size() != 1 || !ir[0].node.t || !leaf_of(ir[0].node.t, &idf) ||
            !beside::is_id(idf))
            continue;
        *out_path = ir[0].path;
        *out_field = idf;
        *out_addr = ir[0].node.addr + idf.offset;
        return true;
    }
    return false;
}

// Whether owner's layer on the id at addr is one a rule named itself. source: the rule writing the reference (nullptr, a reset:
// any of the owner's); a pack's, a definition's or the content sync's rule is its source, a code write also its call (seq): a
// later call with the same words is a later write.
bool named_id(KilnOwner owner, uintptr_t addr, uint64_t seq, const std::string* source) {
    const auto it = g_named_ids.find({owner, addr});
    if (it == g_named_ids.end() || (source && it->second.source != *source)) return false;
    if (source && (seq & kCodeSeq) && !is_sync_seq(seq) && it->second.seq != seq) return false;
    Slot slot;
    return store_slot_copy(addr, &slot) &&
           std::any_of(slot.layers.begin(), slot.layers.end(), [&](const Layer& l) { return l.owner == owner && l.seq == it->second.seq; });
}

}  // namespace

bool config_add_bytes(uintptr_t begin, size_t size, uintptr_t address, size_t count) {
    if (!g_any_added_bytes.load(std::memory_order_acquire)) return false;  // no config add yet: refused as before, no lock
    std::lock_guard l(g_added_bytes_mu);
    auto it = g_added_bytes.upper_bound(address);
    if (it == g_added_bytes.begin()) return false;
    --it;
    const size_t offset = address - it->first;
    if (offset > it->second.size || count > it->second.size - offset) return false;
    // made for a configs header (8 bytes) inside this resource: another resource's blocks stay out of its reach
    const uintptr_t h = it->second.header;
    return h >= begin && h - begin <= size && 8 <= size - (h - begin);
}

void forget_added(KilnOwner owner, uintptr_t header) {
    g_added.erase({owner, header});
    g_added_exact.erase({owner, header});
}

void forget_named_ids(KilnOwner owner) {
    std::erase_if(g_named_ids, [&](const auto& k) { return k.first.first == owner; });
}

KilnOwner internal_owner() { return g_internal; }
std::string slot_path(int32_t field) {
    return field >= 0 && static_cast<size_t>(field) < g_paths.size() ? g_paths[static_cast<size_t>(field)] : "?";
}

void after_changes() {
    PhaseTimer pt(PH_GD_AFTER);
    std::lock_guard lock(store_mutex());
    g_modified_stale = true;
    std::string err;
    store_flush(&err);
    if (!g_touched.empty()) {
        reorder_all();
        store_flush(&err);
    }
    if (!err.empty()) LOGW("gamedata: writing: %s", err.c_str());
    buffs_sync();  // the game reads buffs from Kiln's copy once there are buff clones: it follows the layers
}

uint32_t apply_value(KilnOwner owner, uint64_t seq, uint32_t section, const GEntry& e, const std::string& path,
                     const gjson& value, const std::string& source, std::vector<std::string>* errs) {
    const GRegistry& R = greg(section);
    std::vector<Resolved> rs;
    std::string err;
    if (!resolve(R.root, root_of(section, e), path, &rs, &err)) {
        errs->push_back(std::string(section_name(section)) + " " + e.name + ": " + err);
        return 0;
    }
    uint32_t n = 0;
    for (const Resolved& r : rs) {
        if (!r.node.t) {  // a config this struct does not have: add it
            // {"mul": 1} is "back to the game's", and the game's has none: not a reason to add one with an exemplar's value (the content sync's "match the server" sends these)
            if (value.is_object() && value.contains("mul") && value["mul"] == 1 && !value.contains("add")) {
                ++n;
                continue;
            }
            std::string aerr;
            if (add_config(owner, seq, section, e, r, value, source, &aerr)) ++n;
            else errs->push_back(std::string(section_name(section)) + " " + e.name + "." + r.path + ": " + aerr);
            continue;
        }
        if (is_ui_values(r.node.t) && (value.is_array() || (value.is_object() && value.value("mul", 0) == 1))) {
            std::string uerr;
            if (value.is_array() ? rewrite_ui_values(owner, seq, section, e, r, value, source, &uerr) : game_ui_values(owner, seq, section, e, r, source, &uerr)) ++n;
            else errs->push_back(std::string(section_name(section)) + " " + e.name + "." + r.path + ": " + uerr);
            continue;
        }
        Field f;
        if (!leaf_of(r.node.t, &f)) {
            if (value.is_object() && !value.contains("mul") && !value.contains("set") && !value.contains("reset")) {
                for (auto& [k, v] : value.items()) {
                    if (k.empty() || k[0] == '@') continue;
                    n += apply_value(owner, seq, section, e, r.path + (k[0] == '[' ? "" : ".") + k, v, source, errs);
                }
            } else {
                errs->push_back(std::string(section_name(section)) + " " + e.name + "." + r.path + ": a " + r.node.t->brief +
                                (r.node.t->kind == K_STRUCT ? " (give an object of its fields)" : " is not a value Kiln can set"));
            }
            continue;
        }
        // {"mul": 1} on a config that only exists because some owner added it (the content sync's "match the server"):
        // this owner's layer puts the game's own list back, with the configs this owner adds itself (its own add of this one off)
        if (r.config && value.is_object() && value.contains("mul") && value["mul"] == 1 && !value.contains("add")) {
            if (auto ad = g_added_data.find(r.config); ad != g_added_data.end()) {
                const uintptr_t h = ad->second;
                uintptr_t configs = 0;
                const char* array = "";
                std::string ap = list_path(h, &configs, &array);
                if (ap.empty()) ap = r.path;
                if (const auto sh = g_shared_of.find(r.config); sh != g_shared_of.end()) remove_config(owner, h, sh->second.second);
                g_added_exact.insert({owner, h});
                std::string aerr;
                if (put_list(owner, seq, section, e, h, ap, configs, array, source, &aerr)) ++n;
                else errs->push_back(std::string(section_name(section)) + " " + e.name + "." + r.path + ": " + aerr);
                continue;
            }
        }
        if (identity_field(last_name(r.path))) {
            errs->push_back(std::string(section_name(section)) + " " + e.name + "." + r.path + " is read-only (an identity field)");
            continue;
        }
        // kiln#198: a drop-table reference is a template clone's own (a crop stage a mod clones); a game template keeps its table, which
        // the drops registry edits in place. Going back to the game's value stays allowed.
        if (const std::string why = drop_table_refusal(f, section, e.clone, value); !why.empty()) {
            errs->push_back(std::string(section_name(section)) + " " + e.name + "." + r.path + ": " + why);
            continue;
        }
        const uintptr_t at = r.node.addr + f.offset;
        uint8_t orig[16], b[16];
        original_bytes(at, f.bytes, orig);
        bool reset = false, keep = false;
        std::string perr;
        if (!parse_rule_leaf(owner, seq, f, value, orig, b, &reset, &keep, &perr, source, e.name + "." + r.path)) {
            errs->push_back(std::string(section_name(section)) + " " + e.name + "." + r.path + ": " + perr);
            continue;
        }
        if (keep) {
            ++n;
            continue;
        }
        // a leaf value, and the ids that follow it below: no path is resolved through them (store_layout_pending). What
        // pair_tooltip reads from memory (a config's locaTag and valueFormat, a row's locaId) is flushed before the next path, as before.
        const std::string leaf_name = last_name(r.path);
        std::optional<StoreLeafPuts> leaf;
        if (leaf_name != "locaTag" && leaf_name != "valueFormat" && leaf_name != "locaId") leaf.emplace();
        if (reset) store_drop(owner, at);
        else if (!put(owner, seq, section, e, r.path, f, at, b, source)) {
            errs->push_back(std::string(section_name(section)) + " " + e.name + "." + r.path + ": not readable");
            continue;
        }
        if (!reset && beside::names_an_id(r.path)) g_named_ids[{owner, at}] = {seq, source};
        // a config packs or code added (another owner, or this one in an earlier document): a value of it adds it for this owner too,
        // so it stays while any owner that sets it does; a reset of its value takes this owner's add off, as does a reset of another
        // field of it when the owner sets nothing else of the config
        if (const auto sh = r.config ? g_shared_of.find(r.config) : g_shared_of.end(); sh != g_shared_of.end()) {
            const uintptr_t h = sh->second.first;
            const uint32_t id = sh->second.second;
            const TField* own = r.config_type ? r.config_type->field("value") : nullptr;
            const bool whole = own && r.config + own->offset == r.node.addr;  // the path names the config (its value)
            Added* a = nullptr;
            if (const auto it = g_added.find({owner, h}); it != g_added.end())
                for (Added& x : it->second)
                    if (x.id == id) a = &x;
            bool relist = false;
            if (reset) {
                relist = whole ? remove_config(owner, h, id) : forget_field(owner, h, id, at);
            } else if (!a) {
                const auto el = g_shared.find({h, id});
                if (el != g_shared.end()) {
                    g_added[{owner, h}].push_back(Added{id, el->second.data, el->second.hash, el->second.size, {at}});
                    relist = true;
                }
            } else if (std::find(a->leaves.begin(), a->leaves.end(), at) == a->leaves.end()) {
                a->leaves.push_back(at);
            }
            if (relist) {
                // the config in the list already, now this owner's add too: a leaf value when the list the game reads stays as it
                // is (the store tells, store_put_eval_below). Taken off, or a "match the server" (a plain list): the list moves
                if (reset || g_added_exact.count({owner, h})) leaf.reset();
                uintptr_t configs = 0;
                const char* array = "";
                std::string ap = list_path(h, &configs, &array);
                std::string lerr;
                if (ap.empty() || !put_list(owner, seq, section, e, h, ap, configs, array, source, &lerr))
                    errs->push_back(std::string(section_name(section)) + " " + e.name + "." + r.path + ": " + (lerr.empty() ? "the configs are not readable" : lerr));
            }
        }
        pair_tooltip(owner, seq, section, e, r, f, b, reset, source);
        // a reference's id follows it (gamedata_beside.h): the game mostly reads the id and never the reference. A reset takes both
        // back. A rule that names the id itself keeps its own value, in either order of the two.
        std::string id_path;
        Field idf;
        uintptr_t ia = 0;
        const bool type_id = is_logic_entity_type_field(f, r);
        if (f.ref && resolve_beside_id(R, section, e, r, f, &id_path, &idf, &ia)) {
            // On a joined client the server's document says what an id is, as a number wherever it is not the game's (gd_export): one it
            // names stays, whatever the section, and one it does not name is the game's there (an older Kiln's server, where few ids
            // followed). Only one that is never sent, or that followed before 0.2.0-dev.33.33 on every Kiln, is made here; the
            // game's own comes back with the game's reference ({"mul": 1}).
            bool stays = false;
            if (!is_sync_seq(seq)) stays = named_id(owner, ia, seq, reset ? nullptr : &source);
            else if (std::memcmp(b, orig, 16) != 0)
                stays = named_id(owner, ia, seq, nullptr) || !(type_id || identity_field(last_name(id_path)) || beside::followed_before(id_path));
            if (!stays && reset) {
                store_drop(owner, ia);
            } else if (!stays) {
                uint8_t id_was[16], ib[16] = {};
                original_bytes(ia, idf.bytes, id_was);
                uint32_t old = 0;
                std::memcpy(&old, id_was, 4);
                const uint32_t id = beside::value(b, orig, old);
                std::memcpy(ib, &id, 4);
                g_named_ids.erase({owner, ia});  // written over: no longer a value some rule named
                // a logic entity type's id is not sent by the content sync (the type brings it)
                if (put(owner, seq, section, e, id_path, idf, ia, ib, source) && type_id) g_info[ia].follow = true;
            }
        }
        if (section == KILN_GD_SEQUENCES && last_name(r.path) == "time" && r.path.find("events[") != std::string::npos) {
            const TType* st = greg(KILN_GD_SEQUENCES).type;
            if (const TField* ev = st ? st->field("events") : nullptr) g_touched[e.addr + ev->offset] = e.id;
        }
        ++n;
    }
    return n;
}

bool reset_path(KilnOwner owner, uint32_t section, const GEntry& e, const std::string& path) {
    const GRegistry& R = greg(section);
    std::vector<Resolved> rs;
    std::string err;
    bool any = false;
    if (resolve(R.root, root_of(section, e), path, &rs, &err)) {
        for (const Resolved& r : rs) {
            if (!r.node.t) continue;
            Field f;
            if (leaf_of(r.node.t, &f)) {
                any = store_drop(owner, r.node.addr + f.offset) || any;
                pair_tooltip(owner, 0, section, e, r, f, nullptr, true, "");
                std::string id_path;
                Field idf;
                uintptr_t ia = 0;
                if (f.ref && resolve_beside_id(R, section, e, r, f, &id_path, &idf, &ia) && !named_id(owner, ia, 0, nullptr))
                    any = store_drop(owner, ia) || any;
                continue;
            }
            enumerate(R.root, root_of(section, e), r.path, 100000, [&](const std::string& at, const Node& n, const Field& lf) {
                any = store_drop(owner, n.addr + lf.offset) || any;
                // its id too: a list of references keeps them in a list of their own beside it (perkReferences, perkIds)
                std::vector<Resolved> one;
                std::string none, id_path;
                Field idf;
                uintptr_t ia = 0;
                if (lf.ref && resolve(R.root, root_of(section, e), at, &one, &none) && one.size() == 1 && one[0].node.t &&
                    resolve_beside_id(R, section, e, one[0], lf, &id_path, &idf, &ia) && !named_id(owner, ia, 0, nullptr))
                    any = store_drop(owner, ia) || any;
            });
        }
    }
    // config adds below this path (their values with them), and a "match the server" there
    std::set<uintptr_t> lists;
    for (const auto& [k, adds] : g_added)
        if (k.first == owner) lists.insert(k.second);
    for (const auto& k : g_added_exact)
        if (k.first == owner) lists.insert(k.second);
    for (uintptr_t h : lists) {
        auto inf = g_info.find(h);
        if (inf != g_info.end() && inf->second.id == e.id && inf->second.section == section &&
            inf->second.path.rfind(path.substr(0, path.find('.')), 0) == 0)
            any = drop_adds(owner, h) || any;
    }
    return any;
}

namespace {
// (section, id) of entries with a changed value, rebuilt when it is older than 250 ms or after changes made here
std::unordered_set<uint64_t> g_modified;
std::chrono::steady_clock::time_point g_modified_at{};
}  // namespace

bool entry_modified(uint32_t section, uint32_t id) {
    const auto now = std::chrono::steady_clock::now();
    if (g_modified_stale || now - g_modified_at > std::chrono::milliseconds(250)) {
        g_modified.clear();
        store_for_each([&](uintptr_t, const Slot& s) {
            if (s.kind >= GD_KIND_BASE && s.sub != kSubOrder && std::memcmp(s.current, s.original, s.n) != 0)
                g_modified.insert((uint64_t(s.kind - GD_KIND_BASE) << 32) | s.id);
        });
        g_modified_at = now;
        g_modified_stale = false;
    }
    return g_modified.count((uint64_t(section) << 32) | id) != 0;
}

uint32_t changed_entries(uint32_t section, std::vector<uint32_t>* ids) {
    std::set<uint32_t> s;
    store_for_each([&](uintptr_t, const Slot& sl) {
        if (sl.kind == GD_KIND_BASE + section && sl.sub != kSubOrder && std::memcmp(sl.current, sl.original, sl.n) != 0) s.insert(sl.id);
    });
    if (ids) ids->assign(s.begin(), s.end());
    return static_cast<uint32_t>(s.size());
}

// ============================================================================================= external sections =

namespace {
std::mutex g_ext_mu;
std::vector<External> g_ext;
struct Applied {
    std::string section, owner, source;
    KilnOwner o;
    std::string json;
    bool operator<(const Applied& b) const { return std::tie(section, owner, source) < std::tie(b.section, b.owner, b.source); }
};
std::set<Applied> g_ext_prev, g_ext_cur, g_ext_code;
std::vector<Applied> g_stash;  // sections of services that did not register yet (replayed at registration)
bool g_in_packs = false;
const char* kKnownExternal[] = {"creatures", "abilities"};

std::string owner_text(KilnOwner o) {
    const std::string l = owner_label(o);
    if (l.rfind("pack ", 0) == 0) return "pack:" + l.substr(5);
    if (l.rfind("mod ", 0) == 0) return "mod:" + l.substr(4);
    if (l.find("sync") != std::string::npos) return "sync";
    return l;
}

KilnStr ks(const std::string& s) { return KilnStr{s.data(), s.size()}; }

bool call_apply(const External& x, const Applied& a, uint64_t gen, bool reload, ApplyResult* out) {
    std::string rep(8192, '\0');
    size_t len = 0;
    KilnResult rc = KILN_ERR_INTERNAL;
    rc = x.apply(x.user, ks(x.name), ks(a.json), ks(a.owner), ks(a.source), gen, reload ? 1 : 0, rep.data(), rep.size(), &len);
    rep.resize(std::min(len, rep.size() > 0 ? rep.size() - 1 : 0));
    const gjson r = gjson::parse(rep, nullptr, false);
    if (!r.is_discarded() && r.is_object()) {
        if (out) {
            out->applied += r.value("applied", 0u);
            if (r.contains("errors") && r["errors"].is_array())
                for (const gjson& e : r["errors"]) out->errors.push_back(x.name + ": " + (e.is_string() ? e.get<std::string>() : e.dump()));
            if (r.contains("warnings") && r["warnings"].is_array())
                for (const gjson& e : r["warnings"]) out->warnings.push_back(x.name + ": " + (e.is_string() ? e.get<std::string>() : e.dump()));
        }
    } else if (rc != KILN_OK && out) {
        out->errors.push_back(x.name + ": the section was refused (" + std::to_string(rc) + ")");
    }
    return rc == KILN_OK;
}

void call_revert(const External& x, const std::string& owner, const std::string& source) {
    if (x.revert) x.revert(x.user, ks(x.name), ks(owner), ks(source));
}

const External* find_ext(const std::string& name) {
    for (const External& x : g_ext)
        if (x.name == name) return &x;
    return nullptr;
}
}  // namespace

KilnResult register_external(const External& x) {
    if (x.name.empty() || !x.apply || section_of(x.name) || x.name == "items" || x.name == "recipes" || x.name == "loot" ||
        x.name == "drops" || x.name == "options" || x.name == "format" || x.name == "gear" || x.name == "gearRules")
        return KILN_ERR_INVALID_ARGUMENT;
    std::vector<Applied> replay;
    {
        std::lock_guard lock(g_ext_mu);
        std::erase_if(g_ext, [&](const External& e) { return e.name == x.name; });
        g_ext.push_back(x);
        for (const Applied& a : g_stash)
            if (a.section == x.name) replay.push_back(a);
        std::erase_if(g_stash, [&](const Applied& a) { return a.section == x.name; });
    }
    LOGI("gamedata: pack section \"%s\" registered%s", x.name.c_str(),
         replay.empty() ? "" : (" (" + std::to_string(replay.size()) + " waiting section(s) applied now)").c_str());
    for (const Applied& a : replay) {
        ApplyResult r;
        call_apply(x, a, generation(), false, &r);
        for (const std::string& e : r.errors) LOGW("pack %s: %s", a.source.c_str(), e.c_str());
        std::lock_guard lock(g_ext_mu);
        (a.owner.rfind("pack:", 0) == 0 ? g_ext_prev : g_ext_code).insert(a);
    }
    return KILN_OK;
}

KilnResult unregister_external(const std::string& name) {
    std::lock_guard lock(g_ext_mu);
    const size_t before = g_ext.size();
    std::erase_if(g_ext, [&](const External& e) { return e.name == name; });
    return g_ext.size() != before ? KILN_OK : KILN_ERR_NOT_FOUND;
}

std::string waiting_json() {
    std::lock_guard lock(g_ext_mu);
    std::set<std::string> names;
    for (const Applied& a : g_stash) names.insert(a.section);
    return gjson(std::vector<std::string>(names.begin(), names.end())).dump();
}

std::string externals_json() {
    std::lock_guard lock(g_ext_mu);
    gjson a = gjson::array();
    for (const External& x : g_ext) a.push_back(x.name);
    return a.dump();
}

}  // namespace gd

// ============================================================================================= hooks ============

using namespace gd;

void gd_packs_begin() {
    clones_packs_begin();
    // apply_all_packs drops every pack owner's layers: their config adds go with them. Under the store's lock, as every other change of
    // these notes: Conflicts read them (gd_list_add_lost, store_conflicts) from any thread
    {
        std::lock_guard store_lock(store_mutex());
        for (auto it = g_added.begin(); it != g_added.end();)
            it = owner_label(it->first.first).rfind("pack ", 0) == 0 ? g_added.erase(it) : std::next(it);
        std::erase_if(g_added_exact, [](const auto& k) { return owner_label(k.first).rfind("pack ", 0) == 0; });
    }
    std::lock_guard lock(g_ext_mu);
    g_in_packs = true;
    g_ext_cur.clear();
    std::erase_if(g_stash, [](const Applied& a) { return a.owner.rfind("pack:", 0) == 0; });  // re-stashed if still there
}

void gd_packs_end() {
    std::vector<std::pair<const External*, Applied>> gone;
    {
        std::lock_guard lock(g_ext_mu);
        g_in_packs = false;
        for (const Applied& a : g_ext_prev)
            if (!g_ext_cur.count(a))
                if (const External* x = find_ext(a.section)) gone.emplace_back(x, a);
        g_ext_prev = g_ext_cur;
    }
    for (auto& [x, a] : gone) call_revert(*x, a.owner, a.source);
    clones_packs_end();
    after_changes();
}

namespace {
KilnOwner g_pack_mark = 0;  // gd_pack_mark .. gd_pack_unmark: the owner whose pack application may be rolled back
}

void gd_pack_mark(KilnOwner owner) {
    clones_pack_mark(owner);
    g_pack_mark = owner;
}

void gd_pack_unmark() {
    clones_pack_unmark();
    g_pack_mark = 0;
}

uint32_t gd_pack_rollback(KilnOwner owner) {
    if (!owner || owner != g_pack_mark) return 0;
    uint32_t n = clones_pack_rollback(owner);
    // config adds: their arrays are layers of the owner, which store_drop_owner took off; the elements it added go with
    // them, so a pack that applies again in its place builds its array from the game's elements, not with these
    {
        std::lock_guard lock(store_mutex());
        for (auto it = g_added.begin(); it != g_added.end();)
            if (it->first.first == owner) {
                n += static_cast<uint32_t>(it->second.size());
                it = g_added.erase(it);
            } else {
                ++it;
            }
        std::erase_if(g_added_exact, [&](const auto& k) { return k.first == owner; });
    }
    // other services' sections: what the owner's packs applied comes off (every source of the owner: the service takes
    // its whole part off), and this application forgets them; its packs that apply again in its place apply theirs again
    const std::string ot = owner_text(owner);
    std::vector<const External*> xs;
    {
        std::lock_guard lock(g_ext_mu);
        std::set<std::string> sections;
        for (const Applied& a : g_ext_cur)
            if (a.o == owner) sections.insert(a.section);
        for (const Applied& a : g_ext_prev)
            if (a.o == owner) sections.insert(a.section);  // replaced by what threw: off too, applied again by what comes back
        n += static_cast<uint32_t>(std::erase_if(g_ext_cur, [&](const Applied& a) { return a.o == owner; }));
        n += static_cast<uint32_t>(std::erase_if(g_stash, [&](const Applied& a) { return a.o == owner; }));
        for (const std::string& s : sections)
            if (const External* x = find_ext(s)) xs.push_back(x);
    }
    for (const External* x : xs) call_revert(*x, ot, "");
    if (!xs.empty()) LOGI("gamedata: %zu section(s) of other services taken off for %s", xs.size(), ot.c_str());
    after_changes();
    return n;
}

void gd_owner_gone(KilnOwner owner) {
    for (auto it = g_added.begin(); it != g_added.end();) it = it->first.first == owner ? g_added.erase(it) : std::next(it);
    std::erase_if(g_added_exact, [&](const auto& k) { return k.first == owner; });
    forget_named_ids(owner);
    const std::string ot = owner_text(owner);
    std::vector<const External*> xs;
    {
        std::lock_guard lock(g_ext_mu);
        for (const External& x : g_ext) xs.push_back(&x);
        std::erase_if(g_ext_code, [&](const Applied& a) { return a.o == owner; });
        std::erase_if(g_ext_prev, [&](const Applied& a) { return a.o == owner; });
        std::erase_if(g_stash, [&](const Applied& a) { return a.o == owner; });
    }
    for (const External* x : xs) call_revert(*x, ot, "");
    after_changes();
}

bool gd_is_section(const std::string& k) {
    if (section_of(k)) return true;
    for (const char* n : kKnownExternal)
        if (k == n) return true;
    std::lock_guard lock(g_ext_mu);
    return find_ext(k) != nullptr;
}

namespace {
const gjson* g_adds_done = nullptr;  // the document whose "add" lists gd_pack_adds already registered

// label_owner takes any report label. Check who made the owner and its original id as well (ContentSync.Start).
bool sync_document_owner(KilnOwner owner) {
    if (!g_api || !g_api->service || owner_label(owner) != "server sync") return false;
    const auto* t = static_cast<const KilnOwnersInternalApi*>(g_api->service(
        KilnStr{KILN_OWNERS_INTERNAL_SERVICE, sizeof(KILN_OWNERS_INTERNAL_SERVICE) - 1}, 3));
    if (!t || t->header.size < sizeof(KilnOwnersInternalApi) || !t->managed_host || !t->owner_id || !t->managed_host(owner)) return false;
    constexpr char id[] = "content-sync";
    char buf[sizeof id];
    size_t n = 0;
    return t->owner_id(owner, buf, sizeof buf, &n) == KILN_OK && n == sizeof id - 1 && !std::memcmp(buf, id, n);
}

// A flush consumes even a failed write. The final flush in packs.cpp cannot report a failure from an earlier
// batch (definitions, items before paths resolve, or after_changes). Both passes hold store_mutex throughout.
void check_sync_writes(bool synced, uint64_t before, ApplyResult* out) {
    if (synced && out->errors.empty() && store_failed_flush_revision() != before)
        out->errors.emplace_back("This game could not write all the server's changes. Restart the game and try joining again.");
}
}

void gd_pack_adds(KilnOwner owner, uint64_t seq_base, const gjson& doc, const std::string& source, ApplyResult* out) {
    std::lock_guard lock(store_mutex());
    const bool synced = (seq_base == kSyncSeq || source == kSyncPutBack) && sync_document_owner(owner);
    const uint64_t before = synced ? store_failed_flush_revision() : 0;
    g_adds_done = &doc;
    for (auto& [k, body] : doc.items()) {
        const uint32_t sec = section_of(k);
        if (!sec || !body.is_object() || !body.contains("add") || !greg(sec).available) continue;
        gd_pack_add(owner, sec, body["add"], source, out);
    }
    check_sync_writes(synced, before, out);
}

void gd_pack_sections(KilnOwner owner, uint64_t seq_base, const gjson& doc, const std::string& source, ApplyResult* out) {
    std::lock_guard lock(store_mutex());
    auto seq = [&] { return seq_base ? seq_base + (++g_seq & 0xFFFFFFFFull) : next_code_seq(); };
    const bool synced = (seq_base == kSyncSeq || source == kSyncPutBack) && sync_document_owner(owner);
    const uint64_t before = synced ? store_failed_flush_revision() : 0;
    bool any = false;
    // paths are resolved in memory (list headers: added configs, event order): it must hold the effective layers, also
    // right after a re-application dropped the pack owners' layers
    for (auto& [k, body] : doc.items())
        if (section_of(k)) {
            std::string ferr;
            store_flush(&ferr);
            break;
        }
    for (auto& [k, body] : doc.items()) {
        const uint32_t sec = section_of(k);
        if (!sec) continue;
        any = true;
        GRegistry& R = greg(sec);
        if (!body.is_object()) {
            out->errors.push_back(k + ": must be an object { \"<selector>\": { \"<path>\": value } }");
            continue;
        }
        if (!R.available) {
            out->errors.push_back(k + ": not available on this build (" + std::string(R.qtype) + ")");
            continue;
        }
        for (auto& [sel, rule] : body.items()) {
            if (sel == "add") {
                if (g_adds_done != &doc) gd_pack_add(owner, sec, rule, source, out);
                continue;
            }
            if (!sel.empty() && sel[0] == '@') continue;
            if (!rule.is_object()) {
                out->errors.push_back(k + " " + sel + ": must be an object of paths");
                continue;
            }
            std::vector<const GEntry*> hits = R.select(sel);
            // An older server's state and matchServer's put-back use entry_key: a plain sequence GUID names part zero.
            uint8_t guid[16];
            if (synced && sec == KILN_GD_SEQUENCES && hits.size() > 1 && sel.size() == 36 && guid_parse(sel, guid)) hits.resize(1);
            if (hits.empty()) {
                out->warnings.push_back(k + " " + sel + ": matches nothing");
                continue;
            }
            const gjson* where = rule.contains("@where") ? &rule["@where"] : nullptr;
            // itemdata: a reference of a game item needs the opt-in, as in kiln.content's items section (vanilla
            // clients keep the game's reference); the content sync's own document carries it
            const bool refs_ok = rule.value("@refs", false) == true || owner_label(owner) == "server sync";
            uint32_t matched = 0;
            std::vector<std::string> errs;
            const std::string src = source + ": " + k + " " + sel;
            for (const GEntry* e : hits) {
                if (where) {
                    std::string werr;
                    if (!where_ok(sec, *e, *where, &werr)) {
                        if (!werr.empty()) {
                            out->errors.push_back(k + " " + sel + ": " + werr);
                            break;
                        }
                        continue;
                    }
                }
                ++matched;
                // the content sync's perks, whole, as in kiln.content's items section (packs.cpp): the slots the server's state leaves out
                // are the game's there. Its items section comes first and may name others of the five: those stay.
                if (sec == KILN_GD_ITEMS && is_sync_seq(seq_base) && names_perk_slot(rule))
                    for (int i = 0; i < 5; ++i) {
                        const std::string slot = "perkReferences[" + std::to_string(i) + "]";
                        std::vector<Resolved> rr;
                        std::string rerr;
                        Field lf;
                        if (rule.contains(slot) || !resolve(R.root, root_of(sec, *e), slot, &rr, &rerr) || rr.size() != 1 || !rr[0].node.t ||
                            !leaf_of(rr[0].node.t, &lf))
                            continue;
                        Slot held;
                        const bool sent = store_slot_copy(rr[0].node.addr + lf.offset, &held) &&
                                          std::any_of(held.layers.begin(), held.layers.end(), [&](const Layer& l) { return l.owner == owner && is_sync_seq(l.seq); });
                        if (!sent) apply_value(owner, seq(), sec, *e, slot, gjson{{"mul", 1}}, src, &errs);
                    }
                // a list of rows before the rule's other values: a tooltip row that follows a config then goes to the list the entry keeps
                for (int pass = 0; pass < 2; ++pass)
                for (auto& [path, val] : rule.items()) {
                    if (path.empty() || path[0] == '@' || rows_path(path) != (pass == 0)) continue;
                    if (sec == KILN_GD_ITEMS && !refs_ok && !nc_is_new(KILN_CONTENT_ITEMS, e->id)) {
                        std::vector<Resolved> rr;
                        std::string rerr;
                        Field lf;
                        if (resolve(R.root, root_of(sec, *e), path, &rr, &rerr) && !rr.empty() && rr[0].node.t && leaf_of(rr[0].node.t, &lf) && lf.ref) {
                            errs.push_back("itemdata " + e->name + "." + path + ": a reference of a game item; changing it needs \"@refs\": true in the rule");
                            continue;
                        }
                    }
                    out->applied += apply_value(owner, seq(), sec, *e, path, val, src, &errs);
                }
            }
            std::sort(errs.begin(), errs.end());
            errs.erase(std::unique(errs.begin(), errs.end()), errs.end());
            if (errs.size() > 20) {
                const size_t more = errs.size() - 20;
                errs.resize(20);
                errs.push_back("... and " + std::to_string(more) + " more");
            }
            for (auto& e : errs) out->errors.push_back(e);
            if (where && matched == 0) out->warnings.push_back(k + " " + sel + ": @where matches nothing");
        }
    }
    // other services' sections ("creatures", ...)
    for (auto& [k, body] : doc.items()) {
        if (section_of(k) || k == "items" || k == "recipes" || k == "loot" || k == "drops" || k == "options" || k == "format" ||
            k == "gear" || k == "gearRules" || k.empty() || k[0] == '@' || k == "comment")
            continue;
        Applied a{k, owner_text(owner), source, owner, body.dump()};
        const External* x = nullptr;
        {
            std::lock_guard l2(g_ext_mu);
            x = find_ext(k);
            if (!x) {  // kept: applied when a service registers the section later (managed services load after packs)
                bool known = false;
                for (const char* n : kKnownExternal) known = known || k == n;
                std::erase_if(g_stash, [&](const Applied& s) { return s.section == k && s.owner == a.owner && s.source == a.source; });
                if (g_stash.size() < 4096) g_stash.push_back(a);
                if (known) out->warnings.push_back("section \"" + k + "\" waits for its service (it applies when the service registers)");
                continue;
            }
        }
        call_apply(*x, a, generation(), g_in_packs, out);
        std::lock_guard l2(g_ext_mu);
        (g_in_packs ? g_ext_cur : g_ext_code).insert(a);
    }
    g_adds_done = nullptr;
    if (any) after_changes();
    check_sync_writes(synced, before, out);
}

// ---- an item clone's own lists ----
// An item clone starts out sharing its lists with the base (the struct is copied, its offsets rebased: docs/re/content.md section 7). A change to an
// element of such a list (impactValues.ManaCost, uiValues[0].value, sequences[0].sequence) would change the game's item and every clone of it.
// So a clone gets its own copy of every list, recursively; strings stay shared, nothing writes to them.
namespace {
// Shared strings stay in the base item's blob (nothing writes to them): collect every direct K_BLOBSTRING target
// inside the block about to be copied so near_alloc_between places it within reach of both its header and its strings.
// Not a list, optional or variant in it: own_node gives each a copy of its own, near this one.
void string_span(const TType* decl, uintptr_t src, int depth, uintptr_t* lo, uintptr_t* hi) {
    const TType* t = decl ? decl->resolved() : nullptr;
    if (!t || depth > 12) return;
    switch (t->kind) {
        case K_STRUCT:
            for (const TField& f : t->fields) string_span(f.type(), src + f.offset, depth + 1, lo, hi);
            return;
        case K_ARRAY: {
            const TType* el = t->inner();
            el = el ? el->resolved() : nullptr;
            if (!el || !el->size) return;
            const uint32_t n = t->count ? t->count : t->size / el->size;
            for (uint32_t i = 0; i < n && i < 4096; ++i)
                string_span(el, src + static_cast<uintptr_t>(i) * el->size, depth + 1, lo, hi);
            return;
        }
        case K_BLOBSTRING: {
            int32_t rel = 0;
            if (rdv(src, rel) && rel) {
                const uintptr_t target = src + static_cast<intptr_t>(rel);
                *lo = std::min(*lo, target), *hi = std::max(*hi, target);
            }
            return;
        }
        default:
            return;
    }
}

// Each header is read at dst: there it holds what src held, offset included, and for a game item what rules changed is already back to the game's.
// A list that cannot be copied whole is not pointed at: its header still leads to the base's (a half copy's own offsets lead nowhere).
void own_node(const TType* decl, uintptr_t src, uintptr_t dst, int depth, bool game, std::string* err) {
    const TType* t = decl ? decl->resolved() : nullptr;
    if (!t || depth > 12 || !err->empty()) return;
    const auto copy_near = [&](uintptr_t from, size_t bytes, uintptr_t near, uintptr_t lo, uintptr_t hi) -> uintptr_t {
        auto* mem = static_cast<uint8_t*>(near_alloc_between(near, lo, hi, bytes));
        if (!mem) *err = "no memory near it for a list";
        else if (!rd(from, mem, bytes)) *err = "a list of its base is not readable";
        else if (game) store_originals(from, bytes, mem);
        return *err == "" ? reinterpret_cast<uintptr_t>(mem) : 0;
    };
    const auto point = [&](uintptr_t field, uintptr_t relative_to, uintptr_t target) {
        const int64_t rel = static_cast<int64_t>(target) - static_cast<int64_t>(relative_to);
        if (rel < INT32_MIN || rel > INT32_MAX) {
            *err = "a list is out of reach";
            return;
        }
        const int32_t r32 = static_cast<int32_t>(rel);
        std::memcpy(reinterpret_cast<void*>(field), &r32, 4);
    };
    switch (t->kind) {
        case K_STRUCT:
            for (const TField& f : t->fields) own_node(f.type(), src + f.offset, dst + f.offset, depth + 1, game, err);
            return;
        case K_ARRAY: {
            const TType* el = t->inner();
            el = el ? el->resolved() : nullptr;
            if (!el || !el->size) return;
            const uint32_t n = t->count ? t->count : t->size / el->size;
            for (uint32_t i = 0; i < n && i < 4096; ++i)
                own_node(el, src + static_cast<uintptr_t>(i) * el->size, dst + static_cast<uintptr_t>(i) * el->size, depth + 1, game, err);
            return;
        }
        case K_BLOBSTRING: {
            int32_t rel = 0;
            if (src != dst && rdv(dst, rel) && rel) point(dst, dst, src + static_cast<intptr_t>(rel));
            return;
        }
        case K_BLOBARRAY: {
            int32_t rel = 0;
            uint32_t n = 0;
            if (!rdv(dst, rel) || !rdv(dst + 4, n) || !rel || !n) return;
            if (n > 100000) {
                *err = "a list of " + std::to_string(n) + " elements";
                return;
            }
            const TType* el = t->inner();
            el = el ? el->resolved() : nullptr;
            const uint32_t es = el && el->size ? el->size : 12;  // a variant's record has no size of its own
            const uintptr_t data = src + static_cast<intptr_t>(rel);
            uintptr_t lo = dst, hi = dst;
            if (el)
                for (uint32_t i = 0; i < n; ++i) string_span(el, data + static_cast<uintptr_t>(i) * es, depth + 1, &lo, &hi);
            const uintptr_t mem = copy_near(data, static_cast<size_t>(n) * es, dst, lo, hi);
            if (!mem) return;
            for (uint32_t i = 0; i < n; ++i)
                own_node(el, data + static_cast<uintptr_t>(i) * es, mem + static_cast<uintptr_t>(i) * es, depth + 1, game, err);
            if (err->empty()) point(dst, dst, mem);
            return;
        }
        case K_BLOBOPT: {
            int32_t rel = 0;
            if (!rdv(dst, rel) || !rel) return;
            const TType* el = t->inner();
            el = el ? el->resolved() : nullptr;
            if (!el || !el->size) return;
            const uintptr_t data = src + static_cast<intptr_t>(rel);
            uintptr_t lo = dst, hi = dst;
            string_span(el, data, depth + 1, &lo, &hi);
            const uintptr_t mem = copy_near(data, el->size, dst, lo, hi);
            if (!mem) return;
            own_node(el, data, mem, depth + 1, game, err);
            if (err->empty()) point(dst, dst, mem);
            return;
        }
        case K_BLOBVAR: {
            uint32_t h = 0, sz = 0;
            int32_t rel = 0;
            if (!rdv(dst, h) || !rdv(dst + 4, rel) || !rdv(dst + 8, sz) || !h || !sz || !rel) return;
            const uintptr_t data = src + 4 + static_cast<intptr_t>(rel);
            const TType* vt = type_hash(h);
            uintptr_t lo = dst + 4, hi = dst + 4;
            if (vt) string_span(vt, data, depth + 1, &lo, &hi);
            const uintptr_t mem = copy_near(data, sz, dst + 4, lo, hi);
            if (!mem) return;
            if (vt) own_node(vt, data, mem, depth + 1, game, err);
            if (err->empty()) point(dst + 4, dst + 4, mem);
            return;
        }
        default:
            return;
    }
}
}  // namespace

void gd_item_registered(uint32_t id, const std::string& name, const uint8_t guid[16], uintptr_t addr) {
    GRegistry& I = greg(KILN_GD_ITEMS);
    if (I.entries.empty()) return;  // no list yet: refresh_items reads kiln.content's
    if (const auto it = I.by_id.find(id); it != I.by_id.end()) {
        I.entries[it->second].addr = addr;
        return;
    }
    GEntry g;
    g.id = id, g.name = name, g.addr = addr;
    std::memcpy(g.guid, guid, 16);
    I.add(std::move(g));
}

bool gd_own_lists(uintptr_t item, bool game_base, std::string* err) {
    std::lock_guard lock(store_mutex());
    const TType* t = type_named("keen::ItemInfo");
    if (!t) {
        *err = "keen::ItemInfo is not in the reflection yet";
        return false;
    }
    err->clear();
    own_node(t, item, item, 0, game_base, err);
    return err->empty();
}

namespace {
// A buff clone's record, copied from its base and rebased, points at the base's lists: a value set on a config the base has would
// be written into the base buff and every clone of it (kiln#387). So it gets its own copy of every list, as an item clone does.
// What rules changed on the base is not the clone's, as for the record itself (gamedata_clones.cpp register_buff).
// Member by member: one whose list cannot be copied stays the base's, and *err names it; the others are the clone's own.
bool own_buff_lists(uintptr_t record, std::string* err) {
    std::lock_guard lock(store_mutex());
    const TType* t = type_named("keen::BuffType");
    if (!t) {
        *err = "keen::BuffType is not in the reflection yet";
        return false;
    }
    err->clear();
    for (const TField& f : t->fields) {
        std::string why;
        own_node(f.type(), record + f.offset, record + f.offset, 1, true, &why);
        if (!why.empty()) *err += (err->empty() ? "" : "; ") + f.name + ": " + why;
    }
    return err->empty();
}
[[maybe_unused]] const bool g_own_buff_lists_hooked = (gd_own_buff_lists = &own_buff_lists, true);
}  // namespace

namespace {
// One value below an entry's root (a path of the section's kind: a template's starts at a component) as a store slot of the
// section, named for the content sync and the conflict report (SlotInfo), with the tooltip row that shows it when the path
// names a config's value, found as pair_tooltip finds it. `what`: the entry in messages ("the item").
// attr-gear R1: whether a config node of an entry is in its configurations as the layers below the registry band give them (the
// game's and packs' configs), the configurations being the struct `path` names but for its last part. true where the path names no
// such struct (nothing to tell). A config the registry added to an item is its own layer's: below the registry the item has none.
bool config_below(Root root, Node at, const std::string& path, uintptr_t config) {
    const size_t dot = path.rfind('.');
    if (dot == std::string::npos) return true;
    std::vector<Resolved> cs;
    std::string err;
    if (!resolve(root, at, path.substr(0, dot), &cs, &err) || cs.size() != 1 || !cs[0].node.t || cs[0].node.t->name != "keen::impact::Configurations")
        return true;
    for (const char* arr : {"simple", "scaled"}) {
        const TField* af = cs[0].node.t->field(arr);
        uintptr_t data = 0;
        uint32_t n = 0;
        if (!af || !blob_array_below(cs[0].node.addr + af->offset, &data, &n)) continue;
        for (uint32_t i = 0; i < n; ++i) {
            uint32_t h = 0, sz = 0;
            uintptr_t d = 0;
            if (blob_variant(data + static_cast<uintptr_t>(i) * 12, &h, &d, &sz) && d == config) return true;
        }
    }
    return false;
}

// below (attr-gear R1, the items registry's configs): the config and its tooltip row as the layers below the registry band give the
// entry's lists, so a config or a row the registry's own layer added reads as none (its add path binds it again each time)
bool value_slot(uint32_t section, uint32_t id, const std::string& name, Root root, Node at, const std::string& path, const char* what,
                GdValueSlot* out, std::string* why, bool below = false) {
    std::vector<Resolved> rs;
    std::string err;
    bool first_missing = false;
    if (!resolve(root, at, path, &rs, &err, &first_missing) || rs.empty()) {
        // a template lacking the component the path starts at: this entry has none (only some templates have it). A plain
        // root's entries share one type, so a first member it lacks is a mapping this build broke, not an absent value.
        out->absent = first_missing && root == Root::Template;
        // dev.32 J1c (impacts.radius): a template whose list holds no element of the variant a path selects
        // ("colliders[0].dataArray[keen::ecs::SphereColliderData#0]": an impact shaped as a box) has none of the value either,
        // while the list itself is there; a list that is not there stays a broken mapping
        if (!out->absent && root == Root::Template)
            if (const size_t sel = path.rfind('#'); sel != std::string::npos)
                if (const size_t open = path.rfind('[', sel); open != std::string::npos && open > 0) {
                    std::vector<Resolved> ls;
                    std::string lerr;
                    out->absent = resolve(root, at, path.substr(0, open), &ls, &lerr) && !ls.empty() && ls[0].node.t;
                }
        return *why = err.empty() ? std::string(what) + " has no " + path : err, false;
    }
    Resolved r = rs[0];
    if (!r.node.t) return out->absent = true, *why = std::string(what) + " has no such configuration", false;
    if (below && r.config && !config_below(root, at, path, r.config)) return out->absent = true, *why = std::string(what) + " has no such configuration", false;
    Field f;
    if (!leaf_of(r.node.t, &f)) {  // the config itself: its value
        std::vector<Resolved> vs;
        if (!resolve(root, at, path + ".value", &vs, &err) || vs.empty() || !vs[0].node.t || !leaf_of(vs[0].node.t, &f))
            return *why = path + " is not a value", false;
        r = vs[0];
    }
    if (identity_field(last_name(r.path))) f.writable = false;
    out->addr = r.node.addr + f.offset, out->f = f, out->kind = GD_KIND_BASE + section, out->id = id, out->field = path_index(r.path);
    SlotInfo& si = g_info[out->addr];
    si.section = section, si.id = id, si.name = name, si.path = r.path, si.f = f, si.sub = -1, si.follow = false;
    out->tip = 0;
    const TType* ui_t = type_named("keen::ImpactUiValue");
    if (!r.config || !r.uivalues_owner || !r.uivalues_type || !r.config_type || !ui_t) return true;
    const TField* own_value = r.config_type->field("value");
    const TField* lt = r.config_type->field("locaTag");
    const TField* vf = r.config_type->field("valueFormat");
    const TField* uiv = r.uivalues_type->field("uiValues");
    const TField* lid = ui_t->field("locaId");
    const TField* uval = ui_t->field("value");
    if (!own_value || r.config + own_value->offset != out->addr || !lt || !vf || !uiv || !lid || !uval) return true;
    uint8_t tag[16];
    if (!rd(r.config + lt->offset, tag, 16)) return true;
    bool any = false;
    for (uint8_t b : tag) any = any || b;
    if (!any) return true;
    uint8_t format = 0;
    rdv(r.config + vf->offset, format);
    const uint32_t loca = fnv1a(tag, 16);
    uintptr_t data = 0;
    uint32_t n = 0;
    if (!(below ? blob_array_below(r.uivalues_owner + uiv->offset, &data, &n) : blob_array(r.uivalues_owner + uiv->offset, &data, &n))) return true;
    for (uint32_t i = 0; i < n; ++i) {
        const uintptr_t u = data + static_cast<uintptr_t>(i) * ui_t->size;
        uint32_t lid_v = 0;
        if (!rdv(u + lid->offset, lid_v) || lid_v != loca) continue;
        out->tip = u + uval->offset, out->tip_format = format;
        SlotInfo& ti = g_info[out->tip];
        Field uf;
        uf.bytes = 4, uf.vt = KILN_CV_INT, uf.is_signed = true, uf.type_name = "keen::sint32", uf.writable = true;
        ti.section = section, ti.id = id, ti.name = name, ti.path = "uiValues[" + std::to_string(i) + "].value", ti.f = uf, ti.sub = -1, ti.follow = true;
        break;
    }
    return true;
}
const char* entry_noun(uint32_t section) {
    switch (section) {
        case KILN_GD_TEMPLATES: return "the template";
        case KILN_GD_ARSENALS: return "the arsenal";
        case KILN_GD_PERKS: return "the perk";
        case KILN_GD_ITEMS: return "the item";
        case KILN_GD_SKILLS: return "the skill node";
        case KILN_GD_BUFFS: return "the buff";
        case KILN_GD_SEQUENCES: return "the ability";
        default: return "the entry";
    }
}
}  // namespace

namespace {
// An item's layout from the game's reflection, which is there from the process's start. Not greg(KILN_GD_ITEMS).type: a mod's new item
// gets its first values when it is put into a world, before kiln.gamedata reads that world's lists (33.41: in a process's first world,
// a dedicated server's only one, every new item like one with configs was refused).
const TType* item_type() { return type_named("keen::ItemInfo"); }
}  // namespace

bool gd_item_config_slot(const Entry& e, const std::string& path, GdValueSlot* out, std::string* why) {
    std::lock_guard lock(store_mutex());
    const TType* t = item_type();
    if (!t) return *why = "item configurations are not available on this build", false;
    return value_slot(KILN_GD_ITEMS, e.id, e.name, Root::Plain, Node{t, e.addr}, path, "the item", out, why, true);
}

namespace {
// attr-gear R1: the configs the registry adds to items, one element per (configs list header, config id), made once in Kiln's near
// memory and never freed (a list the game holds may point at it after the registry's layer is gone, until the list is put back)
std::map<std::pair<uintptr_t, uint32_t>, uintptr_t> g_registry_added;
}  // namespace

bool gd_item_rows(const Entry& e, GdItemRows* out, std::string* why) {
    std::lock_guard lock(store_mutex());
    const TType* t = item_type();
    const TField* uiv = t ? t->field("uiValues") : nullptr;
    const TType* ui_t = type_named("keen::ImpactUiValue");
    ui_t = ui_t ? ui_t->resolved() : nullptr;
    const TType* list_t = uiv && uiv->type() ? uiv->type()->resolved() : nullptr;
    if (!uiv || !ui_t || !ui_t->size || !list_t) return *why = "the items' tooltip rows are not available on this build", false;
    auto member = [&](const char* name, int32_t* off, uint8_t* bytes) {
        const TField* f = ui_t->field(name);
        Field lf;
        if (!f || !leaf_of(f->type(), &lf)) return false;
        *off = static_cast<int32_t>(f->offset + lf.offset);
        if (bytes) *bytes = static_cast<uint8_t>(lf.bytes);
        return true;
    };
    uint8_t lb = 0, vb = 0;
    if (!member("locaId", &out->loca, &lb) || lb != 4 || !member("value", &out->value, &vb) || vb != 4 || !member("valueFormat", &out->format, &out->format_bytes) ||
        out->format_bytes == 0 || out->format_bytes > 4)
        return *why = "the items' tooltip rows are not as Kiln knows them on this build", false;
    if (!member("isSigned", &out->is_signed, nullptr)) out->is_signed = -1;
    out->kind = GD_KIND_BASE + KILN_GD_ITEMS, out->id = e.id;
    out->header = e.addr + uiv->offset, out->size = ui_t->size, out->field = path_index("uiValues");
    // named as kiln.gamedata names a list of rows a pack puts in place (the content sync sends the whole list, Conflicts names it)
    SlotInfo& si = g_info[out->header];
    Field hf;
    hf.bytes = 8, hf.vt = KILN_CV_NONE, hf.type_name = list_t->name;
    si.section = KILN_GD_ITEMS, si.id = e.id, si.name = e.name, si.path = "uiValues", si.f = hf, si.sub = kSubUi, si.follow = false;
    return true;
}

bool gd_item_row_slot(const Entry& e, uint32_t loca, GdValueSlot* out, std::string* why) {
    std::lock_guard lock(store_mutex());
    GdItemRows L;
    if (!gd_item_rows(e, &L, why)) return false;
    uintptr_t data = 0;
    uint32_t n = 0;
    if (!blob_array_below(L.header, &data, &n)) return *why = "the item's tooltip rows are not readable", false;
    for (uint32_t i = 0; i < n; ++i) {
        const uintptr_t row = data + static_cast<uintptr_t>(i) * L.size;
        uint32_t id = 0;
        if (!rdv(row + static_cast<uintptr_t>(L.loca), id) || id != loca) continue;
        Field uf;
        uf.bytes = 4, uf.vt = KILN_CV_INT, uf.is_signed = true, uf.type_name = "keen::sint32", uf.writable = true;
        const std::string path = "uiValues[" + std::to_string(i) + "].value";
        out->addr = row + static_cast<uintptr_t>(L.value), out->f = uf, out->kind = L.kind, out->id = e.id, out->field = path_index(path), out->tip = 0;
        SlotInfo& si = g_info[out->addr];
        si.section = KILN_GD_ITEMS, si.id = e.id, si.name = e.name, si.path = path, si.f = uf, si.sub = -1, si.follow = false;
        return true;
    }
    out->absent = true;
    return *why = "the item has no such tooltip row", false;
}


bool gd_item_config_add(const Entry& e, const std::string& path, uint32_t row, GdConfigAdd* out, std::string* why) {
    std::lock_guard lock(store_mutex());
    const GRegistry& I = greg(KILN_GD_ITEMS);
    if (!I.type && I.read) return *why = "item configurations are not available on this build", false;
    // built from a config the game's own entries have: a look before they are read would find none, and is not repeated
    if (!I.read) return *why = "the game's items are not read yet in this world", false;
    const size_t dot = path.rfind('.');
    if (dot == std::string::npos) return *why = path + " names no config", false;
    const std::string prefix = path.substr(0, dot), token = path.substr(dot + 1);
    std::vector<Resolved> cs;
    std::string err;
    if (!resolve(Root::Plain, Node{I.type, e.addr}, prefix, &cs, &err) || cs.size() != 1 || !cs[0].node.t || cs[0].node.t->name != "keen::impact::Configurations")
        return *why = "the item has no configurations at " + prefix, false;
    const std::vector<uint32_t> ids = config_ids(token);
    if (ids.size() != 1) return *why = "\"" + token + "\" names no one config", false;
    const uint32_t id = ids[0];
    Exemplar ex;
    if (!config_exemplar(id, &ex, why)) return false;
    const TType* vt = type_hash(ex.hash);
    vt = vt ? vt->resolved() : nullptr;
    const char* array = ex.scaled ? "scaled" : "simple";
    const TField* af = cs[0].node.t->field(array);
    const TField* vf = vt ? vt->field("value") : nullptr;
    const TField* ff = vt ? vt->field("valueFormat") : nullptr;
    Field f, fmt;
    if (!vt || !af || !vf || !leaf_of(vf->type(), &f) || ex.bytes.size() < ex.size || vf->offset + f.offset + f.bytes > ex.size)
        return *why = "the config's type is not in the reflection", false;
    const uint32_t value_at = static_cast<uint32_t>(vf->offset + f.offset);
    const uintptr_t header = cs[0].node.addr + af->offset;
    uintptr_t& el = g_registry_added[{header, id}];
    if (!el) {
        auto* p = static_cast<uint8_t*>(near_alloc(header, ex.size));
        if (!p) return *why = "no memory near the item's configs", false;
        note_added_bytes(reinterpret_cast<uintptr_t>(p), ex.size, header);  // the registry's list (registry_live.cpp) points at it
        std::memcpy(p, ex.bytes.data(), ex.size);
        std::memset(p + value_at, 0, f.bytes);  // the item's own value: it has none (the registry's layer gives the value)
        if (const TField* cf = vt->field("configId"); cf && cf->offset + 4 <= ex.size) std::memcpy(p + cf->offset, &id, 4);
        el = reinterpret_cast<uintptr_t>(p);
    }
    g_added_data[el] = header;  // a "match the server" over it puts the list back, as for a pack's add (named again after a reset)
    // the exemplar's loca tag stays where it names the row the registry adds (the game's pairing of a config and its row), else none
    if (const TField* lt = vt->field("locaTag"); lt && lt->offset + 16 <= ex.size) {
        uint8_t tag[16], now[16];
        std::memcpy(tag, ex.bytes.data() + lt->offset, 16);
        if (!row || fnv1a(tag, 16) != row) std::memset(tag, 0, 16);
        if (rd(el + lt->offset, now, 16) && std::memcmp(now, tag, 16) != 0) std::memcpy(reinterpret_cast<void*>(el + lt->offset), tag, 16);
    }
    out->format = 0;
    if (ff && leaf_of(ff->type(), &fmt) && fmt.bytes <= 4 && ff->offset + fmt.offset + fmt.bytes <= ex.size) {
        uint32_t v = 0;
        std::memcpy(&v, ex.bytes.data() + ff->offset + fmt.offset, fmt.bytes);
        out->format = static_cast<uint8_t>(v);
    }
    out->kind = GD_KIND_BASE + KILN_GD_ITEMS, out->id = e.id;
    out->header = header, out->header_field = path_index(prefix + "." + array);
    out->element = el, out->hash = ex.hash, out->size = ex.size;
    out->value = f, out->value_addr = el + value_at;
    const std::string vpath = prefix + "." + config_name(id);
    out->value_field = path_index(vpath);
    // named as kiln.gamedata's own config adds are (the content sync sends each added config by its path, Conflicts names it)
    SlotInfo& hi = g_info[header];
    Field hf;
    hf.bytes = 8, hf.vt = KILN_CV_NONE, hf.type_name = "keen::impact::ConfigurationArray";
    hi.section = KILN_GD_ITEMS, hi.id = e.id, hi.name = e.name, hi.path = prefix + "." + array, hi.f = hf, hi.sub = kSubAdd, hi.follow = false;
    hi.configs = cs[0].node.addr, hi.array = array;
    SlotInfo& vi = g_info[out->value_addr];
    vi.section = KILN_GD_ITEMS, vi.id = e.id, vi.name = e.name, vi.path = vpath, vi.f = f, vi.sub = -1, vi.follow = false;
    return true;
}

namespace {
// The node a registry's regmap paths start from for one of a section's entries: the entry as kiln.gamedata lists it, except an
// ability's (sequences): the whole sequence resource, whose parts are the section's entries (gd_section_entry gives the
// resource's address), so its paths start "subSequences[0].".
bool registry_root(uint32_t section, const Entry& e, Root* root, Node* at, std::string* why) {
    const GRegistry& R = greg(section);
    if (!R.type || !R.available)
        return *why = std::string(section_name(section)) + (R.read ? " are not available on this build" : " are not read yet in this world"), false;
    if (section == KILN_GD_SEQUENCES) {
        const TType* st = type_named("keen::actor::ActorSequenceResource");
        if (!st || !st->resolved()) return *why = "the sequence resource type is not on this build", false;
        return *root = Root::Plain, *at = Node{st->resolved(), e.addr}, true;
    }
    return *root = R.root, *at = Node{R.type, e.addr}, true;
}
// A slot named as kiln.gamedata names its own (SlotInfo: the content sync and the conflict report), `path` from the entry it lists.
void name_slot(uint32_t section, const Entry& e, const std::string& path, const Field& f, uintptr_t addr, GdValueSlot* out) {
    out->addr = addr, out->f = f, out->kind = GD_KIND_BASE + section, out->id = e.id, out->field = path_index(path), out->tip = 0;
    SlotInfo& si = g_info[addr];
    si.section = section, si.id = e.id, si.name = e.name, si.path = path, si.f = f, si.sub = -1, si.follow = false;
}
}  // namespace

bool gd_section_entry(uint32_t section, const std::string& guid, uint32_t num, Entry* out) {
    std::lock_guard lock(store_mutex());
    if (!valid_section(section) || (guid.size() != 36 && !num)) return false;
    if (section == KILN_GD_SEQUENCES) {  // an ability: the sequence resource by its GUID, through its first part (sub_id of part 0)
        const TType* st = type_named("keen::actor::ActorSequenceResource");
        uint8_t g[16];
        if (!st || guid.size() != 36 || !guid_parse(guid, g)) return false;
        const GEntry* e = greg(section).get(fnv1a(g, 16));
        // a clone only when the registry added or adopted it (registry_entries.h, G6): else the registry names the game's entries
        if (!e || (e->clone && !clones_registry_known(g)) || e->sub != 0 || std::memcmp(e->guid, g, 16) != 0) return false;
        const uintptr_t base = res_data(g, st->hash);
        if (!base) return false;
        out->id = e->id, out->name = e->name, out->addr = base;
        std::memcpy(out->guid, g, 16);
        return true;
    }
    const GEntry* e = guid.size() == 36 ? greg(section).lookup(guid) : greg(section).get(num);
    // a clone only when the registry added or adopted it (G6: a mod-made entry); otherwise the registry names the game's entries
    if (!e || e->sub > 0 || (e->clone && !clones_registry_known(e->guid))) return false;
    out->id = e->id, out->name = e->name, out->addr = e->addr;
    std::memcpy(out->guid, e->guid, 16);
    return true;
}

bool gd_value_slot(uint32_t section, const Entry& e, const std::string& path, GdValueSlot* out, std::string* why) {
    std::lock_guard lock(store_mutex());
    if (!valid_section(section)) return *why = "no such gamedata section", false;
    Root root;
    Node at;
    if (!registry_root(section, e, &root, &at, why)) return false;
    return value_slot(section, e.id, e.name, root, at, path, entry_noun(section), out, why);
}

bool gd_shown_config(uint32_t section, const Entry& e, const std::string& configs, std::string* path, std::string* why) {
    std::lock_guard lock(store_mutex());
    if (!valid_section(section)) return *why = "no such gamedata section", false;
    Root root;
    Node at;
    if (!registry_root(section, e, &root, &at, why)) return false;
    std::vector<Resolved> rs;
    std::string err;
    if (!resolve(root, at, configs, &rs, &err) || rs.empty() || !rs[0].node.t)
        return *why = err.empty() ? std::string(entry_noun(section)) + " has no " + configs : err, false;
    const std::vector<uint32_t> ids = configs_of_types(rs[0].node, {"Sint32ImpactConfig", "FloatImpactConfig"});
    if (ids.size() != 1) return *why = ids.empty() ? "none" : "several", false;
    char b[16];
    std::snprintf(b, sizeof b, "0x%08x", static_cast<unsigned>(ids[0]));
    *path = configs + "." + b;
    return true;
}

bool gd_list_size(uint32_t section, const Entry& e, const std::string& path, uint32_t* n, std::string* why) {
    std::lock_guard lock(store_mutex());
    if (!valid_section(section)) return *why = "no such gamedata section", false;
    Root root;
    Node at;
    if (!registry_root(section, e, &root, &at, why)) return false;
    std::vector<Resolved> rs;
    std::string err;
    if (!resolve(root, at, path + "[*]", &rs, &err) && !err.empty()) return *why = err, false;
    *n = static_cast<uint32_t>(rs.size());
    return true;
}

namespace {
// G6b (content.h gd_skill_lists): the skills section's nodes with their link lists, by the game's reflection of the node
bool skill_lists(std::vector<SkillNodeLists>* out, std::string* why) {
    std::lock_guard lock(store_mutex());
    out->clear();
    const GRegistry& r = greg(KILN_GD_SKILLS);
    const TField* in = r.type ? r.type->field("incomingLinks") : nullptr;
    const TField* ou = r.type ? r.type->field("outgoingLinks") : nullptr;
    const TField* ty = r.type ? r.type->field("type") : nullptr;
    if (!r.available || !in || !ou || !ty) return *why = "this game build's skill nodes have no link lists Kiln can read", false;
    for (const GEntry& e : r.entries) {
        if (e.clone && !clones_registry_known(e.guid)) continue;
        uint8_t type = 0xFF;
        rdv(e.addr + ty->offset, type);
        SkillNodeLists n;
        n.id = e.id, n.root = type == 0, n.in = e.addr + in->offset, n.out = e.addr + ou->offset;  // keen::SkillNodeType Root = 0
        out->push_back(n);
    }
    return !out->empty() || (*why = "the world's skill tree has no nodes", false);
}
[[maybe_unused]] const bool g_skill_lists_hooked = (gd_skill_lists = &skill_lists, true);
}  // namespace

bool gd_event_slots(uint32_t section, const Entry& e, const std::string& path, std::vector<GdValueSlot>* out, std::string* why) {
    std::lock_guard lock(store_mutex());
    out->clear();
    if (!valid_section(section)) return *why = "no such gamedata section", false;
    Root root_kind;
    Node root;
    if (!registry_root(section, e, &root_kind, &root, why)) return false;
    // "<list>[<Type>#0].time": the list, the type; the events in the game's own order (the header's original bytes)
    const size_t open = path.rfind('['), close = path.rfind(']');
    if (open == std::string::npos || close == std::string::npos || close < open || path.compare(close, std::string::npos, "].time") != 0 ||
        path.compare(close - 2, 2, "#0") != 0)
        return *why = path + " names no first event of a kind (<list>[<Type>#0].time)", false;
    const std::string list = path.substr(0, open), type = path.substr(open + 1, close - 2 - open - 1);
    std::vector<Resolved> rs;
    std::string err;
    if (!resolve(root_kind, root, list, &rs, &err) || rs.size() != 1 || !rs[0].node.t)
        return *why = list + ": " + (err.empty() ? std::string("no such list") : err), false;
    const uintptr_t header = rs[0].node.addr;
    uint8_t ob[16];
    if (!original_bytes(header, 8, ob)) return *why = "the ability's events are not readable", false;
    int32_t orel = 0;
    uint32_t n = 0;
    std::memcpy(&orel, ob, 4), std::memcpy(&n, ob + 4, 4);
    if (!orel || n == 0 || n > 4096) n = 0;
    const TType* tt = type_named("keen::Time");
    Field tf;
    if (!tt || !leaf_of(tt, &tf)) return *why = "keen::Time is not a value on this build", false;
    const uintptr_t data = header + static_cast<intptr_t>(orel);
    int64_t anchor_time = 0;
    uint32_t seen = 0;
    std::string brief;
    for (uint32_t i = 0; i < n; ++i) {
        uint32_t h = 0, sz = 0;
        uintptr_t d = 0;
        if (!blob_variant(data + static_cast<uintptr_t>(i) * 12, &h, &d, &sz)) continue;
        const TType* vt = type_hash(h);
        if (!vt || lower(vt->name) != lower(type)) continue;
        const uint32_t to = event_time_offset(h);
        uint8_t tb[16];
        int64_t t = 0;
        if (to == 0xFFFFFFFF || !original_bytes(d + to, 8, tb)) continue;
        std::memcpy(&t, tb, 8);
        const uint32_t k = seen++;
        if (k == 0) anchor_time = t, brief = vt->brief;
        else if (t != anchor_time) continue;
        GdValueSlot s;
        // kiln.gamedata's path from the sub-sequence it lists: the k-th event of the type in the game's order (what the content
        // sync's receiver resolves before its own sort)
        const std::string sub_path = "events[" + brief + "#" + std::to_string(k) + "].time";
        name_slot(section, e, sub_path, tf, d + to, &s);
        out->push_back(s);
    }
    if (out->empty()) return *why = "none", false;  // this entry has no event of the kind (only some have one)
    // the list stays sorted by time after the registry's writes (the game's walker stops at the first event past the window)
    if (const TField* ev = greg(KILN_GD_SEQUENCES).type ? greg(KILN_GD_SEQUENCES).type->field("events") : nullptr; ev && section == KILN_GD_SEQUENCES) {
        const GEntry* sub0 = greg(KILN_GD_SEQUENCES).get(e.id);
        if (sub0 && sub0->addr + ev->offset == header) g_touched[header] = e.id;
    }
    return true;
}

bool gd_balance_progression_field(int32_t field) {
    return kiln::progression::balance_cache_field(slot_path(field));
}

void gd_section_written(uint32_t section) {
    if (section != KILN_GD_BALANCE) return;
    // Called once after the effective batch, including owner removal; a metadata-only/identical write does not reach here.
    if (!kiln::progression::notify_balance_changed(g_api)) {
        static bool warned = false;
        if (!warned) LOGW("gamedata: balance cache refresh unavailable: no matching kiln.internal.progression");
        warned = true;
    }
}

// live-balance 4c: the seven leaves the game's maximum-durability getter reads; kiln.items refreshes the loaded items' maximum.
bool gd_balance_items_field(int32_t field) {
    return kitems::internal::balance_durability_field(slot_path(field));
}

void gd_balance_items_written() {
    // Once after the effective batch (owner removal and sync included); identical and failed writes never reach here.
    if (!kitems::internal::notify_balance_changed(g_api)) {
        static bool warned = false;
        if (!warned) LOGW("gamedata: durability refresh unavailable: no matching kiln.internal.items");
        warned = true;
    }
}

bool gd_variant_slots(uint32_t section, const Entry& e, const std::string& list, const std::string& type,
                      const std::vector<std::string>& paths, std::vector<std::vector<GdValueSlot>>* out, std::string* why) {
    std::lock_guard lock(store_mutex());
    out->clear();
    if (!valid_section(section)) return *why = "no such gamedata section", false;
    Root root_kind;
    Node root;
    if (!registry_root(section, e, &root_kind, &root, why)) return false;
    uint64_t size = 0;
    const uintptr_t base = res_data(e.guid, root.t->hash, &size);
    if (!base || base != root.addr || !size || size > SIZE_MAX)
        return *why = "the ability's resource bounds are not readable", false;
    ResourceReadScope bounds(reinterpret_cast<const void*>(base), static_cast<size_t>(size), &config_add_bytes);  // and configs a pack added
    std::vector<Resolved> rs;
    if (!resolve(root_kind, root, list, &rs, why) || rs.size() != 1 || !rs[0].node.t)
        return *why = "the ability's events list is not readable", false;
    const TType* arr = rs[0].node.t->resolved();
    const TType* el = arr && arr->inner() ? arr->inner()->resolved() : nullptr;
    const TType* vt = type_named(type);
    if (!arr || arr->kind != K_BLOBARRAY || !el || el->kind != K_BLOBVAR || !vt)
        return *why = "the ability's event kind is not mapped on this build", false;
    const uintptr_t header = rs[0].node.addr;
    uint8_t ob[16];
    if (!ResourceReadScope::contains(header, 8) || !original_bytes(header, 8, ob)) return *why = "the ability's events are not readable", false;
    int32_t rel = 0;
    uint32_t n = 0;
    std::memcpy(&rel, ob, 4), std::memcpy(&n, ob + 4, 4);
    if (n > 4096 || (n && !rel)) return *why = "the ability's events header is invalid", false;
    const uintptr_t data = header + static_cast<intptr_t>(rel);
    if (n && !ResourceReadScope::contains(data, static_cast<size_t>(n) * 12))
        return *why = "the ability's event headers extend past its resource", false;
    for (uint32_t i = 0; i < n; ++i) {
        uint32_t h = 0, sz = 0;
        uintptr_t d = 0;
        if (!blob_variant(data + static_cast<uintptr_t>(i) * 12, &h, &d, &sz)) return *why = "an ability event is not readable", false;
        if (h != vt->hash) continue;
        if (sz < vt->size || !ResourceReadScope::contains(d, sz))
            return *why = "an ability event's payload is truncated", false;
        std::vector<GdValueSlot> leaves;
        for (const std::string& path : paths) {
            GdValueSlot slot;
            if (!value_slot(section, e.id, e.name, Root::Plain, Node{vt, d}, path, "the event", &slot, why)) {
                if (!slot.absent) return false;
            } else {
                if (!ResourceReadScope::contains(slot.addr, slot.f.bytes))
                    return *why = "an ability event's value extends past its resource", false;
                const std::string named = "events[" + vt->brief + "#" + std::to_string(out->size()) + "]." + path;
                name_slot(section, e, named, slot.f, slot.addr, &slot);
            }
            leaves.push_back(std::move(slot));
        }
        out->push_back(std::move(leaves));
    }
    if (section == KILN_GD_SEQUENCES && std::find(paths.begin(), paths.end(), "time") != paths.end()) {
        const TField* ev = greg(section).type ? greg(section).type->field("events") : nullptr;
        const GEntry* sub0 = greg(section).get(e.id);
        if (ev && sub0 && sub0->addr + ev->offset == header) g_touched[header] = e.id;
    }
    return true;
}

void gd_section_written() {
    std::lock_guard lock(store_mutex());
    g_modified_stale = true;
    if (!g_touched.empty()) {  // the events lists a registry edit moved: sorted again, as kiln.gamedata keeps its own
        reorder_all();
        std::string err;
        store_flush(&err);
        if (!err.empty()) LOGW("gamedata: event order after a registry write: %s", err.c_str());
    }
    buffs_sync();  // the game reads buffs from Kiln's copy once there are buff clones: it follows the game's records
    buff_slots_notify_content_changed();
}

bool gd_ui_scale(uint8_t format, double v, int64_t* out) {
    bool ok = false;
    *out = ui_scale(format, v, &ok);
    return ok;
}

int gd_item_path(KilnOwner owner, uint64_t seq, const Entry& e, const std::string& path, const gjson& val,
                 const std::string& source, std::string* err) {
    std::lock_guard lock(store_mutex());
    const GRegistry& I = greg(KILN_GD_ITEMS);
    if (!I.type) return 0;
    // Resolve against the effective layers (see gd_pack_sections): pending list headers, drops and reverts are written first.
    // Values put as leaves (a config's value, an item field) move no path, so a sync document's thousands of item config values
    // no longer cost a write batch each (EMBER #3); they are written with the rest at the document's end.
    if (store_layout_pending()) {
        std::string ferr;
        store_flush(&ferr);
    }
    GEntry g;
    g.id = e.id, g.name = e.name, g.addr = e.addr;
    std::memcpy(g.guid, e.guid, 16);
    std::vector<Resolved> rs;
    std::string rerr;
    bool missing = false;
    if (!resolve(Root::Plain, Node{I.type, e.addr}, path, &rs, &rerr, &missing) && missing) return 0;
    std::vector<std::string> errs;
    const uint32_t n = apply_value(owner, seq, KILN_GD_ITEMS, g, path, val, source, &errs);
    if (!errs.empty()) {
        *err = errs[0];
        for (size_t i = 1; i < errs.size() && i < 4; ++i) *err += "; " + errs[i];
        if (n == 0) return -1;
    }
    return n ? static_cast<int>(n) : -1;
}

void gd::sync_template_fields(const GEntry& e, gjson& fields, const std::string& prefix) {
    for (auto it = fields.begin(); it != fields.end();) {
        const std::string path = prefix.empty() ? it.key() : prefix + (it.key().starts_with('[') ? "" : ".") + it.key();
        std::vector<Resolved> rs;
        std::string why;
        const auto& R = greg(KILN_GD_TEMPLATES);
        resolve(R.root, root_of(KILN_GD_TEMPLATES, e), path, &rs, &why);
        if (std::any_of(rs.begin(), rs.end(), [](const Resolved& r) {
                Field f;
                return r.node.t && leaf_of(r.node.t, &f) && drop_table_ref(f);
            })) {
            it = fields.erase(it);
        } else {
            if (it->is_object() && !it->contains("reset") && !it->contains("mul") && !it->contains("set"))
                sync_template_fields(e, *it, path);
            ++it;
        }
    }
}

uint32_t gd_export(gjson& doc, uint32_t kinds) {
    if (!(kinds & KILN_CONTENT_EXPORT_GAMEDATA)) return 0;
    std::lock_guard lock(store_mutex());
    uint32_t n = 0;
    // clone definitions first: the receiver registers them before it applies values to them
    for (uint32_t sec = KILN_GD_TEMPLATES; sec <= KILN_GD_SKILLS; ++sec) {
        gjson adds = clones_export(sec);
        if (!adds.empty()) doc[section_name(sec)]["add"] = std::move(adds);
    }
    // The values of the configs packs and code added (one element per list and config): the export of their list below sends each
    // config in it with its value, one field counted once; one in no list the game reads is not sent
    std::unordered_set<uintptr_t> listed_values;
    for (const auto& [k, sc] : g_shared) {
        const TType* vt = type_hash(sc.hash);
        vt = vt ? vt->resolved() : nullptr;
        const TField* vf = vt ? vt->field("value") : nullptr;
        Field lf;
        if (vf && leaf_of(vf->type(), &lf)) listed_values.insert(sc.data + vf->offset + lf.offset);
    }
    store_for_each([&](uintptr_t addr, const Slot& s) {
        if (s.kind < GD_KIND_BASE || s.sub == kSubOrder) return;
        auto it = g_info.find(addr);
        if (it == g_info.end()) return;
        const SlotInfo& si = it->second;
        const uint32_t sec = s.kind - GD_KIND_BASE;
        if (sec == KILN_GD_TEMPLATES && drop_table_ref(si.f)) return;  // server-only, including a clone's effective overrides
        const GEntry* e = greg(sec).get(s.id);
        if (std::memcmp(s.current, s.original, s.n) == 0) return;
        if (s.sub < 0 && listed_values.count(addr)) return;
        // what follows another field (Impact.programId after Impact.program): applying the field brings it, and a pack cannot set it itself
        if (s.sub < 0 && identity_field(last_name(si.path))) return;
        // a tooltip row that follows a config: the config brings it on the receiver, to the row with its locaId wherever that row is
        if (si.follow) return;
        // a value set by its place in a copy of a list the entry no longer has (a list of rows put in place after it, a hot reload's new copy): its
        // path now leads to another value, or to none; sent, it would land there (or twice on one path). What the entry has goes with its list.
        // A config's name in the path as the config vocabulary has it now (resolve's canonical path), not as it was when the slot was
        // named: a slot named before the vocabulary saw the game's programs (early in boot: "configValues.0xf6a785cd") is
        // "configValues.SpawnImpact" once it has, and a slot named again (the sync applying it) takes the new name. Keyed by the old
        // name, one state exported two ways: the sync's round trip saw a change, and a receiver comparing its keys with the server's
        // (ContentSync.AddResets) saw two fields where there is one and added a reset for the one under the other name.
        std::string key = si.path;
        if (s.sub < 0 && e) {
            std::vector<Resolved> rr;
            std::string rerr;
            bool here = false;
            if (resolve(greg(sec).root, root_of(sec, *e), si.path, &rr, &rerr))
                for (const Resolved& x : rr) {
                    Field lf;
                    if (x.node.t && leaf_of(x.node.t, &lf) && x.node.addr + lf.offset == addr) {
                        here = true;
                        if (x.config && !x.path.empty()) key = x.path;
                    }
                }
            if (!here) return;
        }
        GEntry fallback;
        if (!e) {
            fallback.id = s.id, fallback.name = si.name;
            e = &fallback;
        }
        // item references go under "itemdata" (kiln.gamedata's paths on the receiver: a perk slot keeps its id with it);
        // kiln.content's "items" section would refuse a game item's reference without its own opt-in
        const bool item_ref = sec == KILN_GD_ITEMS && si.f.ref && s.sub != kSubAdd;
        gjson& body = doc[item_ref ? "itemdata" : section_name(sec)][entry_key(sec, *e)];
        if (!body.contains("@name")) {
            body["@name"] = e->name;
            // Only the first part needs a second selector on the wire, even for a field all parts have (length).
            // Keep the export and the keys matchServer compares in their original form. See SequenceParts.cs.
            if (sec == KILN_GD_SEQUENCES && e->sub == 0) {
                const size_t parts = greg(sec).select(entry_key(sec, *e)).size();
                if (parts > 1) body["@parts"] = parts;
            }
        }
        if (item_ref) body["@refs"] = true;
        // a target Kiln could not confirm: Kiln before 0.2.0-dev.33.33 refuses it, and with it the whole state. The server sends what
        // is listed here apart, where such a client does not look (Kiln.Content UncheckedReferences.cs)
        const auto unchecked = [&](const std::string& path, const Field& f, const uint8_t* b) {
            if (f.ref && !g_unconfirmed.empty() && g_unconfirmed.count({f.type_name, guid_text(b)}))
                doc["@unchecked"][item_ref ? "itemdata" : section_name(sec)][entry_key(sec, *e)].push_back(path);
        };
        if (s.sub == kSubUi) {  // a whole list of rows: the receiver makes the same list
            int32_t crel = 0;
            uint32_t cn = 0;
            std::memcpy(&crel, s.current, 4), std::memcpy(&cn, s.current + 4, 4);
            const TType* list_t = type_named(si.f.type_name);
            list_t = list_t ? list_t->resolved() : nullptr;
            const TType* ui_t = list_t ? list_t->inner() : nullptr;
            ui_t = ui_t ? ui_t->resolved() : nullptr;
            gjson rows = gjson::array();
            for (uint32_t i = 0; ui_t && i < cn; ++i) {
                const uintptr_t el = addr + static_cast<intptr_t>(crel) + static_cast<uintptr_t>(i) * ui_t->size;
                gjson row = gjson::object();
                if (ui_t->name != "keen::ImpactUiValue") {
                    row_leaves(ui_t, el, "", &row, 0);
                    rows.push_back(std::move(row));
                    continue;
                }
                for (const char* name : {"locaId", "valueFormat", "value", "isSigned"}) {
                    const TField* tf = ui_t->field(name);
                    Field lf;
                    uint8_t b[16] = {};
                    if (!tf || !leaf_of(tf->type(), &lf) || !rd(el + tf->offset + lf.offset, b, lf.bytes)) continue;
                    row[name] = leaf_json(lf, b, true);
                }
                rows.push_back(std::move(row));
            }
            body[si.path] = std::move(rows);
            ++n;
            return;
        }
        if (s.sub == kSubAdd) {  // added configs: path.<config> = value, for each element that is not the game's
            uint8_t ob[16];
            std::memcpy(ob, s.original, 8);
            int32_t orel = 0, crel = 0;
            uint32_t on = 0, cn = 0;
            std::memcpy(&orel, ob, 4), std::memcpy(&on, ob + 4, 4), std::memcpy(&crel, s.current, 4), std::memcpy(&cn, s.current + 4, 4);
            std::set<uintptr_t> game;
            for (uint32_t i = 0; i < on; ++i) {
                uint32_t h = 0, sz = 0;
                uintptr_t d = 0;
                if (blob_variant(addr + orel + i * 12, &h, &d, &sz)) game.insert(d);
            }
            const std::string prefix = si.path.substr(0, si.path.size() - std::strlen(si.array) - (si.path.size() > std::strlen(si.array) ? 1 : 0));
            for (uint32_t i = 0; i < cn; ++i) {
                uint32_t h = 0, sz = 0;
                uintptr_t d = 0;
                if (!blob_variant(addr + crel + i * 12, &h, &d, &sz) || game.count(d)) continue;
                const TType* vt = type_hash(h);
                vt = vt ? vt->resolved() : nullptr;
                const TField* idf = vt ? vt->field("configId") : nullptr;
                const TField* vf = vt ? vt->field("value") : nullptr;
                Field lf;
                uint32_t id = 0;
                uint8_t b[16] = {};
                if (!idf || !vf || !rdv(d + idf->offset, id) || !leaf_of(vf->type(), &lf) || !rd(d + vf->offset + lf.offset, b, lf.bytes)) continue;
                const std::string path = (prefix.empty() ? "" : prefix + ".") + config_name(id);
                body[path] = leaf_json(lf, b, true);
                unchecked(path, lf, b);
                ++n;
            }
            return;
        }
        body[key] = leaf_json(si.f, s.current, true);
        unchecked(key, si.f, s.current);
        ++n;
    });
    return n;
}

std::string gd_slot_what(const Slot& s, std::string* field_out) {
    std::lock_guard lock(store_mutex());
    const uint32_t sec = s.kind - GD_KIND_BASE;
    std::string name = std::to_string(s.id), path = slot_path(s.field);
    for (auto& [a, si] : g_info)
        if (si.section == sec && si.id == s.id) {
            name = si.name;
            break;
        }
    if (s.sub == kSubAdd) path += " (added configs)";
    *field_out = path;
    return std::string(section_name(sec)) + " " + name + "." + path;
}

std::string gd_layer_value(const Slot& s, const uint8_t* bytes) {
    std::lock_guard lock(store_mutex());
    if (s.sub == kSubAdd || s.sub == kSubOrder) {
        uint32_t n = 0;
        std::memcpy(&n, bytes + 4, 4);
        return "list of " + std::to_string(n);
    }
    for (auto& [a, si] : g_info)
        if (si.section == s.kind - GD_KIND_BASE && si.id == s.id && si.path == slot_path(s.field)) {
            const gjson j = leaf_json(si.f, bytes);
            return j.is_string() ? j.get<std::string>() : j.dump();
        }
    return "?";
}

namespace gd {

// ============================================================================================= @where ============

bool where_ok(uint32_t section, const GEntry& e, const gjson& w, std::string* err) {
    if (!w.is_object()) {
        *err = "@where must be an object";
        return false;
    }
    const GRegistry& R = greg(section);
    for (auto& [k, c] : w.items()) {
        if (k == "name") {
            if (!c.is_string() || lower(e.name).find(lower(c.get<std::string>())) == std::string::npos) {
                // glob semantics when wildcards are used
                const std::string p = c.is_string() ? c.get<std::string>() : "";
                if (p.find_first_of("*?") == std::string::npos) return false;
                std::vector<const GEntry*> v;
                bool hit = false;
                for (const GEntry* x : R.select(p)) hit = hit || x == &e;
                if (!hit) return false;
            }
            continue;
        }
        std::vector<Resolved> rs;
        std::string rerr;
        if (!resolve(R.root, root_of(section, e), k, &rs, &rerr) || rs.empty() || !rs[0].node.t) return false;  // absent: no match
        Field f;
        if (!leaf_of(rs[0].node.t, &f)) {
            *err = "@where " + k + ": not a single value";
            return false;
        }
        uint8_t ob[16];
        original_bytes(rs[0].node.addr + f.offset, f.bytes, ob);
        const KilnContentValue v = decode(f, ob);
        auto one = [&](const gjson& x) -> bool {
            const double a = as_double(v);
            if (x.is_boolean()) return (v.i != 0) == x.get<bool>();
            if (x.is_number()) return std::fabs(a - x.get<double>()) < 1e-6;
            if (!x.is_string()) return false;
            std::string s = x.get<std::string>();
            for (const char* op : {">=", "<=", "!=", ">", "<"}) {
                const size_t n = std::strlen(op);
                if (s.compare(0, n, op) == 0) {
                    char* end = nullptr;
                    const double b = std::strtod(s.c_str() + n, &end);
                    if (end == s.c_str() + n) break;
                    if (!std::strcmp(op, ">=")) return a >= b;
                    if (!std::strcmp(op, "<=")) return a <= b;
                    if (!std::strcmp(op, "!=")) return a != b;
                    if (!std::strcmp(op, ">")) return a > b;
                    return a < b;
                }
            }
            const bool neg = !s.empty() && s[0] == '!';
            if (neg) s = s.substr(1);
            if (f.vt == KILN_CV_GUID) {
                uint8_t g[16];
                return (guid_parse(s, g) && std::memcmp(g, v.guid, 16) == 0) != neg;
            }
            if (f.en)
                for (auto& [n, x2] : f.en->values)
                    if (lower(n) == lower(s))
                        return (f.enum_kind == KILN_CONTENT_FLAGS ? (((v.i >> x2) & 1) != 0) : v.i == x2) != neg;
            *err = "@where " + k + ": cannot use \"" + x.get<std::string>() + "\"";
            return false;
        };
        bool ok = false;
        if (c.is_array()) {
            for (const gjson& x : c) ok = ok || one(x);
        } else {
            ok = one(c);
        }
        if (!err->empty()) return false;
        if (!ok) return false;
    }
    return true;
}

void ext_world_reset() {
    std::vector<const External*> xs;
    {
        std::lock_guard lock(g_ext_mu);
        for (const External& x : g_ext) xs.push_back(&x);
        g_ext_prev.clear(), g_ext_cur.clear(), g_ext_code.clear(), g_stash.clear();
    }
    for (const External* x : xs) call_revert(*x, "", "");
}

void changes_world_reset() {
    g_added.clear();
    g_added_data.clear();
    g_shared.clear();
    g_shared_of.clear();
    g_added_exact.clear();
    g_named_ids.clear();
    g_unconfirmed.clear();
    g_list_copies.clear();
    g_list_failed.clear();
    g_ui_lists.clear();
    g_touched.clear();
    g_order_failed.clear();
    g_info.clear();
}

void changes_tick() {
    if (g_touched.empty()) return;
    std::lock_guard lock(store_mutex());
    reorder_all();
    std::string err;
    store_flush(&err);
}

namespace {
void on_template_flag_writes(const StoreTemplateFlagWrite* writes, size_t count) {
    if (!writes || !count || !template_flags::active()) return;
    std::vector<template_flags::Change> changes;
    changes.reserve(count);
    const GRegistry& T = greg(KILN_GD_TEMPLATES);
    for (size_t i = 0; i < count; ++i) {
        const std::string path = lower(slot_path(writes[i].field));
        uint8_t mask = 0;
        if (path == "farculling") mask = template_flags::kFlagFarCulling;
        else if (path == "omittransformreplication") mask = template_flags::kFlagOmitTransform;
        else continue;
        const GEntry* e = T.get(writes[i].template_id);
        if (!e) continue;
        template_flags::Change ch{};
        std::memcpy(ch.guid.data(), e->guid, 16);
        ch.mask = mask;
        if (mask == template_flags::kFlagFarCulling) ch.far_culling = writes[i].value ? 1u : 0u;
        else ch.omit_transform = writes[i].value ? 1u : 0u;
        changes.push_back(ch);
    }
    if (changes.empty()) return;
    if (const uintptr_t w = active_world()) {
        template_flags::sync_world(w, changes.data(), changes.size());
        if (active_kind() == KILN_WORLD_SERVER) template_flags::queue_client(changes.data(), changes.size());
    }
}
}  // namespace

void changes_boot() {
    if (!g_internal) {
        g_internal = g_api->owner_create(KilnStr{"gamedata:internal", 17});
        set_owner_label(g_internal, "gamedata (event order)");
    }
    store_set_template_flag_hook(&on_template_flag_writes);
}

}  // namespace gd
}  // namespace kc
