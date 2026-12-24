// SPDX-License-Identifier: MIT
// kiln.content: a game entry's own texts (registry "gameTexts", 0.2.0-dev.33.3 F; newcontent.cpp "game entries' own texts"), on the
// host: nc_registry_game_texts and the client world's sync over newcontent.cpp's own loca hook (text_test.cpp's fake game
// lookup and LocaPool), a fake item registry (the engine's HashMap), fake reflection (lateref_test.cpp's layouts) and a fake
// content store (hosted server flush/reset must never write client tags) and a thread-checking batch writer.
//  - two game items share one name tag: a text for one gives its record a Kiln tag of its own; the other keeps the game's text
//  - the Kiln tag answers per language as every Kiln text does (its key, its primary language, en, *); a text with neither en nor *
//    shows the game's own text of the record's original tag in the languages it lacks
//  - the description slot the same; an unchanged set does nothing; a new set restores the old tags, and an empty one gives
//    every record its own tag back and drops the Kiln tags' texts
//  - a derived tag Kiln already uses for another text is not taken (the next derivation is); the game's own table is asked
//  - a new world session applies again; a handoff off the client world's thread writes nothing until that world's sync; an
//    item the world's registry lacks keeps the game's texts, logged
//  - perks and buffs with the same numeric ID are distinct and require a verified backend. A dedicated server exports only;
//    a client without the text lookup hook refuses with why
// Each case runs in a child process: the hook, the pool and the texts live as long as the process, as in the game.
#include <windows.h>
#include <sys/wait.h>
#include <unistd.h>

#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <functional>
#include <map>
#include <tuple>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

// What newcontent.cpp takes from <windows.h> and <intrin.h> beyond host/windows.h (as itemfind_test.cpp).
inline unsigned long long GetTickCount64() { return 1000; }
inline unsigned long GetExceptionCode() { return 0; }
#define EXCEPTION_EXECUTE_HANDLER 1
#define __except(x) catch (...)
#define __declspec(x)
inline long long _InterlockedOr64(volatile long long* p, long long v) {
    const long long old = *p;
    *p = old | v;
    return old;
}

#include "../newcontent.cpp"

// ============================================================================================= the fake game =====
namespace fake {
bool client = true;
bool lifecycle = true;
bool client_world_thread = false;  // on_world_thread(KILN_WORLD_CLIENT) for the calling thread
uint32_t client_session = 1;
bool client_world_live = false;    // world(KILN_WORLD_CLIENT) answers the client world
unsigned long ui_thread = 7;       // kiln.ui's screen().ui_thread (0: kiln.ui does not know it)
bool ui_loaded = true;
bool loading = false;              // the game's English table is not loaded yet (error 3)
void (*during_lookup)() = nullptr;
int lookups = 0;                   // calls that reached the game's own lookup
std::vector<std::string> lines;
std::map<KilnOwner, std::string> owner_labels;
struct Row { std::string name; uint32_t state, reason; std::string text; };
std::vector<Row> rows;             // kiln.caps reports, in order

alignas(16) uint8_t pool[0x200];
// the pool as this test lays it out (content.loca_tables gives the game's per build): selected language +0xd8, fallback
// language +0x88, fallback slot +0x90 and selected slot +0xe0, each slot's table pointer at +0x20
constexpr size_t kLang = 0xd8, kFallbackLang = 0x88, kFallbackSlot = 0x90, kSelectedSlot = 0xe0, kSlotTable = 0x20;
uint8_t table_storage[2];
void set_table(size_t slot, bool loaded) {
    const uint64_t t = loaded ? reinterpret_cast<uint64_t>(&table_storage[slot == kSelectedSlot]) : 0;
    std::memcpy(pool + slot + kSlotTable, &t, 8);
}
bool table_loaded(size_t slot) {
    uint64_t t = 0;
    std::memcpy(&t, pool + slot + kSlotTable, 8);
    return t != 0;
}
// the settings' language with its table loaded; the fallback language (En_Us) as the game writes it
void set_language(uint32_t l) {
    std::memcpy(pool + kLang, &l, 4);
    const uint32_t en = 1;
    std::memcpy(pool + kFallbackLang, &en, 4);
    set_table(kSelectedSlot, true);
    set_table(kFallbackSlot, true);
}

constexpr uint32_t kManaCost = 0xbe5b2600, kRadius = 0xc9d82dea;
std::map<uint32_t, std::map<uint32_t, std::string>> tables = {
    {1, {{kManaCost, "Mana Cost"}, {kRadius, "Radius"}}},
    {3, {{kManaCost, "Manakosten"}}},  // German has no Radius: the game falls back to English
};

kc::LocaResult* game_lookup(kc::LocaResult* out, void* p, uint32_t id) {
    ++lookups;
    if (during_lookup) std::exchange(during_lookup, nullptr)();
    std::memset(out, 0, sizeof *out);
    if (!id) { out->error = 0x12; return out; }
    if (loading) { out->error = 3; return out; }
    uint32_t lang = 0;
    std::memcpy(&lang, static_cast<uint8_t*>(p) + 0xd8, 4);
    for (uint32_t l : {lang, 1u})
        if (auto t = tables.find(l); t != tables.end() && table_loaded(l == lang ? kSelectedSlot : kFallbackSlot))
            if (auto it = t->second.find(id); it != t->second.end()) {
                out->text = it->second.c_str();
                out->len = it->second.size();
                return out;
            }
    out->error = 0x1f;
    return out;
}
// the game's search of one slot (content/LocaSlotFind): the fallback slot's table is the fallback language's
int slot_finds = 0;
bool slot_find(kc::LocaView* out, void* slot, uint32_t tag) {
    ++slot_finds;
    if (slot != pool + kFallbackSlot || !table_loaded(kFallbackSlot)) return false;
    uint32_t lang = 0;
    std::memcpy(&lang, pool + kFallbackLang, 4);
    const auto t = tables.find(lang);
    if (t == tables.end()) return false;
    const auto it = t->second.find(tag);
    if (it == t->second.end()) return false;
    out->text = it->second.c_str();
    out->len = it->second.size();
    return true;
}

constexpr uintptr_t kClientWorld = 0x7000;

KilnGameFuncFn loca_before_fn = nullptr;
void* loca_before_user = nullptr;
KilnGameFuncFn loca_after_fn = nullptr;  // dev.33: custom offer texts answer the game's "not found" after its lookup
void* loca_after_user = nullptr;
// The hooked entry, as the gate runs it: Before (may cancel or change the arguments), the game's lookup unless cancelled,
// then After (it sees the cancel flag and the result).
kc::LocaResult* entry(kc::LocaResult* out, void* p, uint32_t id) {
    KilnCallFrame frame{};
    frame.gpr[0] = reinterpret_cast<uint64_t>(out);
    frame.gpr[1] = reinterpret_cast<uint64_t>(p);
    frame.gpr[2] = static_cast<uint64_t>(id);
    KilnGameFuncCall call{};
    call.size = sizeof call;
    call.func_id = kiln::gate::functions::content::locaLookup::kStableId;
    call.frame = &frame;
    if (loca_before_fn) loca_before_fn(&call, loca_before_user);
    if ((call.flags & KILN_GF_CALL_CANCELLED) == 0)
        frame.rax = reinterpret_cast<uint64_t>(game_lookup(reinterpret_cast<kc::LocaResult*>(static_cast<uintptr_t>(frame.gpr[0])),
                                                           reinterpret_cast<void*>(static_cast<uintptr_t>(frame.gpr[1])),
                                                           static_cast<uint32_t>(frame.gpr[2])));
    if (loca_after_fn) loca_after_fn(&call, loca_after_user);
    return reinterpret_cast<kc::LocaResult*>(static_cast<uintptr_t>(frame.rax));
}
// The UI draws a frame: it looks a text up through the (hooked) entry.
std::string ui_draws(uint32_t id) {
    kc::LocaResult r{};
    entry(&r, pool, id);
    return r.error ? std::string() : std::string(r.text, r.len);
}

KilnGameFuncDestroyFn loca_before_destroy = nullptr;
KilnGameFuncDestroyFn loca_after_destroy = nullptr;
bool refuse_lookup_after = false, refuse_record_after = false;
KilnGameFuncFn record_before_fn = nullptr;
void* record_before_user = nullptr;
KilnGameFuncDestroyFn record_before_destroy = nullptr;
KilnGameFuncFn record_after_fn = nullptr;
void* record_after_user = nullptr;
KilnGameFuncDestroyFn record_after_destroy = nullptr;
KilnResult KILN_CALL gf_info(uint32_t sid, KilnGameFuncInfo* out) {
    if (sid == kiln::gate::functions::content::locaLookup::kStableId ||
        sid == kiln::gate::functions::content::locaSlotFind::kStableId) {
        out->state = KILN_GF_STATE_RESOLVED;
        out->address = 0x1000;
        return KILN_OK;
    }
    return KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL gf_subscribe(KilnOwner, const KilnGameFuncSubDesc* desc, KilnGameFuncFn fn, void* user, KilnHandle* out) {
    if (desc && desc->func_id == kiln::gate::functions::content::locaLookup::kStableId && desc->phase == KILN_GF_PHASE_BEFORE) {
        loca_before_fn = fn;
        loca_before_user = user;
        loca_before_destroy = desc->destroy_user;
        *out = 1;
        return KILN_OK;
    }
    if (desc && desc->func_id == kiln::gate::functions::content::locaLookup::kStableId && desc->phase == KILN_GF_PHASE_AFTER) {
        if (refuse_lookup_after) return KILN_ERR_UNAVAILABLE;
        loca_after_fn = fn;
        loca_after_user = user;
        loca_after_destroy = desc->destroy_user;
        *out = 2;
        return KILN_OK;
    }
    if (desc && desc->func_id == kiln::gate::functions::content::locaRecord::kStableId && desc->phase == KILN_GF_PHASE_BEFORE) {
        record_before_fn = fn;
        record_before_user = user;
        record_before_destroy = desc->destroy_user;
        *out = 3;
        return KILN_OK;
    }
    if (desc && desc->func_id == kiln::gate::functions::content::locaRecord::kStableId && desc->phase == KILN_GF_PHASE_AFTER) {
        if (refuse_record_after) return KILN_ERR_UNAVAILABLE;
        record_after_fn = fn;
        record_after_user = user;
        record_after_destroy = desc->destroy_user;
        *out = 4;
        return KILN_OK;
    }
    return KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL gf_unsubscribe(KilnHandle h) {
    if (h == 1) {
        if (loca_before_destroy) loca_before_destroy(loca_before_user);
        loca_before_fn = nullptr;
        loca_before_user = nullptr;
        loca_before_destroy = nullptr;
    } else if (h == 2) {
        if (loca_after_destroy) loca_after_destroy(loca_after_user);
        loca_after_fn = nullptr;
        loca_after_user = nullptr;
        loca_after_destroy = nullptr;
    } else if (h == 3) {
        if (record_before_destroy) record_before_destroy(record_before_user);
        record_before_fn = nullptr;
        record_before_user = nullptr;
        record_before_destroy = nullptr;
    } else if (h == 4) {
        if (record_after_destroy) record_after_destroy(record_after_user);
        record_after_fn = nullptr;
        record_after_user = nullptr;
        record_after_destroy = nullptr;
    }
    return KILN_OK;
}
// Record requests precede text lookup. Capture the tag passed to the game when Before falls through.
const uint8_t* ui_record(uint32_t id, uint32_t* downstream) {
    kc::LocaRecResult result{};
    result.error = 0x1f;
    KilnCallFrame frame{};
    frame.gpr[0] = reinterpret_cast<uint64_t>(&result);
    frame.gpr[1] = reinterpret_cast<uint64_t>(pool);
    frame.gpr[2] = id;
    KilnGameFuncCall call{};
    call.size = sizeof call;
    call.func_id = kiln::gate::functions::content::locaRecord::kStableId;
    call.frame = &frame;
    if (record_before_fn) record_before_fn(&call, record_before_user);
    *downstream = 0;
    if (!(call.flags & KILN_GF_CALL_CANCELLED)) {
        *downstream = static_cast<uint32_t>(frame.gpr[2]);
        frame.rax = frame.gpr[0];
    }
    if (record_after_fn) record_after_fn(&call, record_after_user);
    return frame.rax == frame.gpr[0] && !result.error ? result.rec : nullptr;
}

int full_calls = 0, downstream_calls = 0;  // the lookup through its whole chain / below a priority (call_ex)
KilnResult KILN_CALL gf_call(KilnOwner, uint32_t sid, KilnCallFrame* f) {
    if (sid == kiln::gate::functions::content::locaLookup::kStableId) {
        ++full_calls;
        auto* r = entry(reinterpret_cast<kc::LocaResult*>(static_cast<uintptr_t>(f->gpr[0])),
                        reinterpret_cast<void*>(static_cast<uintptr_t>(f->gpr[1])),
                        static_cast<uint32_t>(f->gpr[2]));
        f->rax = reinterpret_cast<uint64_t>(r);
        return KILN_OK;
    }
    if (sid == kiln::gate::functions::content::locaSlotFind::kStableId) {
        const bool ok = slot_find(reinterpret_cast<kc::LocaView*>(static_cast<uintptr_t>(f->gpr[0])),
                                  reinterpret_cast<void*>(static_cast<uintptr_t>(f->gpr[1])),
                                  static_cast<uint32_t>(f->gpr[2]));
        f->rax = ok ? 1u : 0u;
        return KILN_OK;
    }
    return KILN_ERR_NOT_FOUND;
}
// Downstream of priority 0 (Kiln's own Before): the game's lookup without Kiln's link, as the old hook's original.
KilnResult KILN_CALL gf_call_ex(KilnOwner owner, uint32_t sid, KilnCallFrame* f, int32_t below, uint32_t flags) {
    if (flags == 0) return gf_call(owner, sid, f);
    if (sid != kiln::gate::functions::content::locaLookup::kStableId) return KILN_ERR_NOT_FOUND;
    if (flags != KILN_GF_CALL_EX_DOWNSTREAM || below != 0) return KILN_ERR_INVALID_ARGUMENT;
    ++downstream_calls;
    auto* r = game_lookup(reinterpret_cast<kc::LocaResult*>(static_cast<uintptr_t>(f->gpr[0])),
                          reinterpret_cast<void*>(static_cast<uintptr_t>(f->gpr[1])), static_cast<uint32_t>(f->gpr[2]));
    f->rax = reinterpret_cast<uint64_t>(r);
    return KILN_OK;
}
KilnGateFunctionsApi gf_api = [] {
    KilnGateFunctionsApi a{};
    a.header.size = sizeof a;
    a.header.version = KILN_GATE_FUNCTIONS_VERSION;
    a.info = &gf_info;
    a.subscribe = &gf_subscribe;
    a.unsubscribe = &gf_unsubscribe;
    a.call = &gf_call;
    a.call_ex = &gf_call_ex;
    return a;
}();

KilnResult KILN_CALL report(KilnOwner, KilnStr name, uint32_t state, uint32_t reason, KilnStr text) {
    rows.push_back({std::string(name.ptr, name.len), state, reason, std::string(text.ptr, text.len)});
    return KILN_OK;
}
KilnCapsApi caps = [] {
    KilnCapsApi c{};
    c.header.size = sizeof c;
    c.header.version = 1;
    c.report = &report;
    return c;
}();

KilnResult KILN_CALL screen(KilnUiScreen* s) {
    const uint32_t size = s->size;
    std::memset(s, 0, size);
    s->size = size;
    s->ui_thread = static_cast<uint32_t>(ui_thread);
    return KILN_OK;
}
KilnUiApi ui = [] {
    KilnUiApi u{};
    u.header.size = sizeof u;
    u.header.version = KILN_UI_VERSION;
    u.screen = &screen;
    return u;
}();

const void* KILN_CALL service(KilnStr name, uint32_t) {
    const std::string n(name.ptr, name.len);
    if (n == KILN_GATE_FUNCTIONS_SERVICE) return &gf_api;
    if (n == KILN_CAPS_SERVICE) return &caps;
    if (n == KILN_UI_SERVICE && ui_loaded) return &ui;
    return nullptr;
}
uint32_t KILN_CALL side() { return client ? KILN_SIDE_CLIENT : KILN_SIDE_SERVER; }
bool KILN_CALL on_world_thread(uint32_t kind) { return kind == KILN_WORLD_CLIENT && client_world_thread; }
uintptr_t KILN_CALL world(uint32_t kind) { return kind == KILN_WORLD_CLIENT && client_world_live ? kClientWorld : 0; }
int owners_made = 0;

// ---- the content store (store.cpp), as far as the registry texts use it: per-slot layers over the game's bytes, the newest
// shown at the flush, a dropped owner's slots back to their originals
struct Layer { KilnOwner owner; uint64_t seq; std::vector<uint8_t> bytes; std::string source; };
struct Slot { std::vector<uint8_t> original; std::vector<Layer> layers; bool dirty = false; };
std::map<uintptr_t, Slot> slots;
int puts = 0, flushes = 0;
uintptr_t refuse_addr = 0;
bool refuse_puts = false;

// ---- the client world's item registry: the engine's HashMap<u32, ItemInfo*> (E.hm_* offsets; E.items_map is 0)
constexpr uint64_t kCap = 64;
alignas(16) uint8_t registry[0x80] = {};
uint64_t bits[kCap / 64] = {};
uint32_t keys[kCap] = {};
uint64_t values[kCap] = {};
constexpr size_t kItemSize = 0x200;
std::map<uint32_t, std::vector<uint8_t>> infos;  // id -> its ItemInfo
uintptr_t current_registry = reinterpret_cast<uintptr_t>(registry);
void map_init() {
    const uint64_t cap = kCap, b = reinterpret_cast<uint64_t>(bits), k = reinterpret_cast<uint64_t>(keys), v = reinterpret_cast<uint64_t>(values);
    std::memcpy(registry + 0x10, &cap, 8);
    std::memcpy(registry + 0x08, &b, 8);
    std::memcpy(registry + 0x28, &k, 8);
    std::memcpy(registry + 0x40, &v, 8);
}
// an item: its object GUID (bytes seed, seed+1, ...), its name tag's and its description tag's GUIDs (a tag is FNV-1a of them)
uint8_t* add_item(uint32_t id, uint8_t seed, const uint8_t* name, const uint8_t* desc) {
    std::vector<uint8_t>& info = infos[id];
    info.assign(kItemSize, 0);
    std::memcpy(info.data(), &id, 4);
    for (int i = 0; i < 16; ++i) info[4 + i] = static_cast<uint8_t>(seed + i);
    if (name) std::memcpy(info.data() + 0x48, name, 16);
    if (desc) std::memcpy(info.data() + 0x68, desc, 16);
    uint64_t i = id & (kCap - 1);
    while ((bits[i >> 6] >> (i & 63)) & 1) i = (i + 1) & (kCap - 1);
    keys[i] = id;
    values[i] = reinterpret_cast<uint64_t>(info.data());
    bits[i >> 6] |= 1ull << (i & 63);
    uint32_t count = 0;
    std::memcpy(&count, registry + 0x54, 4);
    ++count;
    std::memcpy(registry + 0x54, &count, 4);
    return info.data();
}

KilnApi api = [] {
    KilnApi a{};
    a.size = sizeof a;
    a.service = &service;
    a.side = &side;
    a.world = &world;
    a.singleton = [](uintptr_t w, KilnStr name) -> uintptr_t {
        return w == kClientWorld && std::string_view(name.ptr, name.len) == "g38_items::ItemRegistry" ? current_registry : 0;
    };
    a.session = [](KilnSessionInfo* s) -> KilnResult {
        s->lifecycle = lifecycle;
        s->sessions[KILN_WORLD_CLIENT] = client_session;
        s->worlds[KILN_WORLD_CLIENT] = world(KILN_WORLD_CLIENT);
        return KILN_OK;
    };
    a.on_world_thread = &on_world_thread;
    a.owner_create = [](KilnStr) -> KilnOwner { return ++owners_made + 40; };
    return a;
}();

const Row* last_row(const std::string& name) {
    for (auto it = rows.rbegin(); it != rows.rend(); ++it)
        if (it->name == name) return &*it;
    return nullptr;
}
}  // namespace fake

// ============================================================================================= the service's other files
namespace kc {
const KilnApi* g_api = &fake::api;
KilnOwner g_owner = 1;
Engine E;
void logf(int, const char* fmt, ...) {
    char b[2048];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    fake::lines.emplace_back(b);
    if (std::getenv("TEXT_TEST_LOG")) std::printf("  log: %s\n", b);
}
uint32_t fnv1a(const void* p, size_t n) {
    uint32_t h = 2166136261u;
    for (size_t i = 0; i < n; i++) h = (h ^ static_cast<const uint8_t*>(p)[i]) * 16777619u;
    return h;
}
std::string lower(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}
bool guid_parse(const std::string& s, uint8_t out[16]) {
    std::string hex;
    for (char c : s)
        if (c != '-') hex += c;
    if (hex.size() != 32) return false;
    for (int i = 0; i < 16; ++i) out[i] = static_cast<uint8_t>(std::strtoul(hex.substr(i * 2, 2).c_str(), nullptr, 16));
    std::reverse(out, out + 4);
    std::reverse(out + 4, out + 6);
    std::reverse(out + 6, out + 8);
    return true;
}
std::string guid_text(const uint8_t*) { return "00000000-0000-0000-0000-000000000000"; }
bool rd(uintptr_t p, void* out, size_t n) {
    if (!p) return false;
    std::memcpy(out, reinterpret_cast<const void*>(p), n);
    return true;
}
void* near_alloc(uintptr_t, size_t n) { return std::calloc(1, n ? n : 1); }
void StoreMutex::lock() { m_.lock(); }
void StoreMutex::unlock() { m_.unlock(); }
bool StoreMutex::try_lock() { return m_.try_lock(); }
StoreMutex g_store;
StoreMutex& store_mutex() { return g_store; }
PhaseTimer::PhaseTimer(Phase) {}
PhaseTimer::~PhaseTimer() {}
std::string owner_label(KilnOwner o) {
    if (const auto found = fake::owner_labels.find(o); found != fake::owner_labels.end()) return found->second;
    return o == 1 ? "kiln" : "mod test-items";
}
void set_owner_label(KilnOwner o, const std::string& label) { fake::owner_labels[o] = label; }
std::string data_dir() { return "D:\\kiln\\data"; }
bool path_exists(const std::string&) { return false; }
const std::string& current_pack_dir() {
    static const std::string none;
    return none;
}
uintptr_t active_world() { return 0; }
uint32_t active_kind() { return KILN_WORLD_CLIENT; }
DropLayout DL;
void boot_late_check() {}
void barber_sync(const std::vector<BarberItem>&) {}
// reflection: the ItemInfo / RecipeInfo layouts newcontent.cpp's layouts() asks for (lateref_test.cpp's), name +0x48, description +0x68
bool build_schema(const char* q, const std::vector<std::string>&, Schema* out, std::string* err) {
    const std::string t = q;
    out->type = t;
    if (t == "keen::ItemInfo") {
        out->size = fake::kItemSize;
        out->special = {{"itemId", 0}, {"objectId", 4}, {"name", 0x48}, {"description", 0x68}, {"lore", 0x78}, {"debugName", 0x90}};
        return true;
    }
    if (t == "keen::RecipeInfo") {
        out->size = 0xa8;
        out->special = {{"recipeGuid", 0},     {"recipeId", 0x10},          {"workshopGuid", 0x14},
                        {"workshopId", 0x24},  {"input", 0x28},             {"output", 0x30},
                        {"craftingDuration", 0x38}, {"requiredProps", 0x40}, {"requiredPropsMask", 0x48},
                        {"knowledgeRequirement", 0x50}, {"completionRequirementQuery", 0x5c}, {"recipeName", 0x68},
                        {"debugName", 0x78}};
        return true;
    }
    *err = "not in this fake reflection";
    return false;
}
int64_t field_offset(const char*, const char*) { return 0; }
uint32_t type_size(const char* q) {
    const std::string t = q;
    return t == "keen::RecipeInputResource" ? 48 : t == "keen::RecipeItemStackResource" ? 24 : t == "keen::KnowledgeQueryData" ? 12 : 4;
}
bool enum_values(const char* type, std::vector<std::pair<std::string, int64_t>>* out) {
    if (std::string(type) != "keen::LanguageId") return false;
    *out = {{"None", 0}, {"En_Us", 1}, {"En_Gb", 2}, {"De_De", 3}, {"Count", 4}};
    return true;
}
bool self_relative_fields(const char*, std::vector<uint32_t>* out, std::string*) {
    out->clear();
    return true;
}
bool g_no_description_field = false;  // a build whose items have no description tag field
const Field kNameField = [] {
    Field f;
    f.path = "name";
    f.type_name = "keen::NameLocaTag";
    f.offset = 0x48;
    f.bytes = 16;
    f.vt = KILN_CV_GUID;
    f.ref = true;
    return f;
}();
const Field kDescField = [] {
    Field f;
    f.path = "description";
    f.type_name = "keen::LocaTagReference";
    f.offset = 0x68;
    f.bytes = 16;
    f.vt = KILN_CV_GUID;
    f.ref = true;
    return f;
}();
const Field* Schema::find(const std::string& p) const {
    if (type != "keen::ItemInfo") return nullptr;
    if (p == "name") return &kNameField;
    static const Field id = [] { Field f; f.vt = KILN_CV_INT; f.bytes = 4; return f; }();
    static const Field guid = [] { Field f; f.vt = KILN_CV_GUID; f.bytes = 16; f.offset = 4; return f; }();
    if (p == "itemId") return &id;
    if (p == "objectId") return &guid;
    if (p == "description") return g_no_description_field ? nullptr : &kDescField;
    return nullptr;
}
bool encode(const Field&, const KilnContentValue&, uint8_t*, std::string*) { return false; }
const Entry* Registry::lookup(const std::string&) const { return nullptr; }
Registry& reg(uint32_t) {
    static Registry r;
    return r;
}
void drops_apply_rules(const Entry&) {}
void kitbash(const Schema&, const std::string&, const nlohmann::ordered_json&, const ItemFind&, const std::vector<uintptr_t>&,
             KitbashOut*, uintptr_t) {}
void set_kitbash_mod(const std::string*) {}
void set_kitbash_item(const uint8_t*) {}
size_t placeholder_clear_programs(KitbashOut*) { return 0; }
bool guard_on() { return true; }
bool guard_set(bool, std::string*) { return true; }
bool registry_live_prepare_entry_identities(const registry::json&, std::string*) { return false; }
bool registry_live_initialize_entry(uint32_t, const Entry&, const std::string&, const registry::json&, std::string*, const Schema*) {
    return false;
}
void Registry::add(Entry) {}
const Entry* Registry::get(uint32_t) const { return nullptr; }
uint32_t map_count(uintptr_t) { return static_cast<uint32_t>(fake::infos.size()); }
bool map_read(uintptr_t, std::vector<uint32_t>* keys, std::vector<uint64_t>* vals) {
    keys->clear();
    vals->clear();
    for (auto& [id, info] : fake::infos) {
        keys->push_back(id);
        vals->push_back(reinterpret_cast<uint64_t>(info.data()));
    }
    return !keys->empty();
}
std::string near_alloc_report() { return "-"; }
std::string read_blob_string(uintptr_t) { return ""; }
uint64_t next_code_seq() { return 1; }
size_t write_batch(std::vector<Write>& writes, uintptr_t*) {
    if (!fake::client_world_thread || !fake::client_world_live) std::abort();
    if (fake::refuse_puts || writes.at(0).addr == fake::refuse_addr) return 0;
    for (const Write& w : writes) {
        ++fake::puts;
        std::memcpy(reinterpret_cast<void*>(w.addr), w.bytes, w.n);
    }
    return writes.size();
}
bool store_put(KilnOwner owner, uint64_t seq, uint32_t, uint32_t, int32_t, int32_t, uintptr_t addr, uint8_t n, const uint8_t* bytes,
               const std::string& source) {
    if (fake::refuse_puts) return false;
    ++fake::puts;
    fake::Slot& s = fake::slots[addr];
    if (s.original.empty()) s.original.assign(reinterpret_cast<const uint8_t*>(addr), reinterpret_cast<const uint8_t*>(addr) + n);
    std::erase_if(s.layers, [&](const fake::Layer& l) { return l.owner == owner && l.seq == seq; });
    s.layers.push_back({owner, seq, std::vector<uint8_t>(bytes, bytes + n), source});
    s.dirty = true;
    return true;
}
uint32_t store_drop_owner(KilnOwner owner) {
    uint32_t n = 0;
    for (auto& [addr, s] : fake::slots) {
        const size_t before = s.layers.size();
        std::erase_if(s.layers, [&](const fake::Layer& l) { return l.owner == owner; });
        if (s.layers.size() != before) s.dirty = true, ++n;
    }
    return n;
}
bool store_drop(KilnOwner, uintptr_t) { return false; }
bool store_original(uintptr_t, uint8_t, uint8_t*) { return false; }
void store_originals(uintptr_t, size_t, uint8_t*) {}
size_t store_flush(std::string*) {
    ++fake::flushes;
    size_t n = 0;
    for (auto& [addr, s] : fake::slots) {
        if (!s.dirty) continue;
        const std::vector<uint8_t>& v = s.layers.empty() ? s.original : s.layers.back().bytes;
        std::memcpy(reinterpret_cast<void*>(addr), v.data(), v.size());
        s.dirty = false;
        ++n;
    }
    return n;
}
size_t store_follow_stand_ins(uintptr_t, uintptr_t, uint8_t, const uint32_t*) { return 0; }
bool store_game_original(uintptr_t addr, uint8_t n, uint8_t* out) {
    const auto it = fake::slots.find(addr);
    if (it == fake::slots.end() || it->second.original.size() != n) return false;
    std::memcpy(out, it->second.original.data(), n);
    return true;
}
// The world's end (store_reset): every layer off, the originals back, every slot forgotten.
void fake_store_reset() {
    for (auto& [addr, s] : fake::slots) std::memcpy(reinterpret_cast<void*>(addr), s.original.data(), s.original.size());
    fake::slots.clear();
}
}  // namespace kc

// ============================================================================================= the cases =========
namespace {

int failures = 0;
void check(bool ok, const std::string& what) {
    std::printf("  %s %s\n", ok ? "ok  " : "FAIL", what.c_str());
    if (!ok) ++failures;
}

using Rows = std::vector<kc::GameTextRow>;
constexpr auto kLvl5Guid = "53525150-5554-5756-5859-5a5b5c5d5e5f";

// the game's shared name tag (two ice bolt ammo items name themselves with it) and its texts, a description tag
const uint8_t kSharedName[16] = {0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xf0, 0x01};
const uint8_t kSharedDesc[16] = {0x21, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xf0, 0x02};
const uint32_t kNameTag = kc::fnv1a(kSharedName, 16), kDescTag = kc::fnv1a(kSharedDesc, 16);
constexpr uint32_t kLvl5 = 0x5005, kLvl6 = 0x6006, kMissing = 0x7007;
uint8_t* g_lvl5 = nullptr;
uint8_t* g_lvl6 = nullptr;

uint32_t tag_at(const uint8_t* info, size_t off) { return kc::fnv1a(info + off, 16); }

// a client with the loca hooks, the client world's item registry loaded, two items sharing the game's name and description tags
void client_world() {
    kiln::gate::functions::bind_from(&fake::api);
    kc::g_loca_lang_off = 0xd8;
    kc::N.loca = true;
    kc::N.on = true;
    kc::g_game_text_linked = true;
    kc::install_loca_hooks(kc::nc_subs());
    kc::g_text_on = kc::N.loca;
    kc::nc_text_boot();
    fake::tables[1][kNameTag] = "Ice Bolt";
    fake::tables[3][kNameTag] = "Eisbolzen";
    fake::tables[1][kDescTag] = "Shards of ice.";
    fake::set_language(1);
    fake::ui_draws(kNameTag);  // the game's first lookup: the pool is kept
    host_thread_id = 7;        // kiln.ui's UI thread: Kiln may ask the game's own table
    fake::client_world_thread = true;
    fake::client_world_live = true;
    fake::map_init();
    g_lvl5 = fake::add_item(kLvl5, 0x50, kSharedName, kSharedDesc);
    g_lvl6 = fake::add_item(kLvl6, 0x60, kSharedName, kSharedDesc);
    kc::WorldState& ws = kc::g_ws[KILN_WORLD_CLIENT];
    ws.world = fake::kClientWorld;
    ws.session = 1;
    ws.ireg = reinterpret_cast<uintptr_t>(fake::registry);
}

Rows frost_lance(const std::map<std::string, std::string>& name = {{"en", "Frost Lance"}}) {
    return {{"items", "ammo_t1_spell_ice_bolt_lvl5", kLvl5, "name", name, "frost-mod", kLvl5Guid}};
}

// Drive the two production phases separately. Only declaration failures belong in failed.
void submit_and_step(const Rows& rows, std::map<std::string, std::string>* failed) {
    kc::nc_registry_game_texts(rows, failed);
    if (fake::client_world_live && fake::client_world_thread)
        kc::game_texts_sync(KILN_WORLD_CLIENT, kc::g_ws[KILN_WORLD_CLIENT]);
}

bool logged_reason(std::string_view text) {
    return std::any_of(fake::lines.begin(), fake::lines.end(), [&](const auto& line) { return line.find(text) != std::string::npos; });
}

void case_lost_stop() {
    client_world();
    std::map<std::string, std::string> failed;
    submit_and_step(frost_lance(), &failed);
    const auto own = tag_at(g_lvl5, 0x48);
    fake::refuse_puts = true;
    KilnWorldEvent stop{sizeof stop, KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, 1, fake::kClientWorld};
    kc::on_world(&stop, nullptr);
    check(own != kNameTag && fake::ui_draws(own) == "Ice Bolt", "a failed stop retires mod text and keeps only the original fallback");
    fake::refuse_puts = false;
    auto& ws = kc::g_ws[KILN_WORLD_CLIENT];
    ws.world = fake::kClientWorld;
    ws.ireg = fake::current_registry;
    ws.session = fake::client_session = 2;
    submit_and_step({}, &failed);
    check(fake::puts == 1 && tag_at(g_lvl5, 0x48) == own, "the next world cannot execute the old undo even at identical addresses");
    submit_and_step(frost_lance(), &failed);
    check(fake::puts == 1 && logged_reason("restart before editing"), "refuse to layer a new edit on an unresolved private tag");
    check(tag_at(g_lvl6, 0x48) == kNameTag && fake::ui_draws(kNameTag) == "Ice Bolt", "the shared twin is unchanged");
}

void case_registry_swap() {
    client_world();
    std::map<std::string, std::string> failed;
    fake::during_lookup = [] { fake::current_registry = 0; };
    submit_and_step(frost_lance(), &failed);
    check(!fake::puts && tag_at(g_lvl5, 0x48) == kNameTag, "a cached world state is insufficient after the registry changes");
}

void case_stale_registry_undo() {
    client_world();
    std::map<std::string, std::string> failed;
    submit_and_step(frost_lance(), &failed);
    const auto own = tag_at(g_lvl5, 0x48);
    fake::current_registry = 0;
    KilnWorldEvent stop{sizeof stop, KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, 1, fake::kClientWorld};
    kc::on_world(&stop, nullptr);
    check(fake::puts == 1 && tag_at(g_lvl5, 0x48) == own && fake::ui_draws(own) == "Ice Bolt",
          "stop cannot write through a stale registry, and releases the old translation");
}

void case_identity_reuse() {
    client_world();
    std::map<std::string, std::string> failed;
    submit_and_step(frost_lance(), &failed);
    const auto own = tag_at(g_lvl5, 0x48);
    g_lvl5[4] ^= 1;
    kc::game_texts_sync(KILN_WORLD_CLIENT, kc::g_ws[KILN_WORLD_CLIENT]);
    check(fake::puts == 1 && fake::ui_draws(own) == "Ice Bolt", "a reused item cannot display the prior identity's text");
    submit_and_step({}, &failed);
    check(fake::puts == 1 && !kc::text_for(own, fake::pool), "withdrawal leaves the other identity alone");
}

void case_moved_reference() {
    client_world();
    std::map<std::string, std::string> failed;
    fake::during_lookup = [] { kc::game_text_guid(g_lvl5 + 4, 0, 0, g_lvl6 + 0x48); };
    submit_and_step(frost_lance(), &failed);
    const auto twin = tag_at(g_lvl6, 0x48);
    check(tag_at(g_lvl5, 0x48) != twin && !kc::text_for(twin, fake::pool),
          "a formerly free tag now on a different item cannot be published");
    kc::game_texts_sync(KILN_WORLD_CLIENT, kc::g_ws[KILN_WORLD_CLIENT]);
    check(fake::ui_draws(tag_at(g_lvl5, 0x48)) == "Frost Lance" && !kc::text_for(twin, fake::pool),
          "a fresh search uses a different tag");
}

void case_stale_failure() {
    client_world();
    std::map<std::string, std::string> failed;
    g_lvl5[4] ^= 1;
    const auto lookups = fake::lookups;
    kc::nc_registry_game_texts(frost_lance(), &failed);
    check(failed.empty() && !fake::puts && fake::lookups == lookups, "even a main thread handoff only declares the plan");
    kc::game_texts_sync(KILN_WORLD_CLIENT, kc::g_ws[KILN_WORLD_CLIENT]);
    check(logged_reason("different object"), "first world refused a different identity");
    KilnWorldEvent stop{sizeof stop, KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, 1, fake::kClientWorld};
    kc::on_world(&stop, nullptr);
    fake::client_world_live = false;
    kc::nc_registry_game_texts(frost_lance(), &failed);
    check(failed.empty(), "an unchanged menu handoff cannot report a past session's refusal");
    auto& ws = kc::g_ws[KILN_WORLD_CLIENT];
    g_lvl5[4] ^= 1;
    ws.world = fake::kClientWorld;
    ws.ireg = fake::current_registry;
    ws.session = fake::client_session = 2;
    fake::client_world_live = true;
    kc::nc_registry_game_texts(frost_lance(), &failed);
    check(!fake::puts && tag_at(g_lvl5, 0x48) == kNameTag, "handoff cannot write outside Pre");
    kc::game_texts_sync(KILN_WORLD_CLIENT, ws);
    check(fake::puts == 1 && fake::ui_draws(tag_at(g_lvl5, 0x48)) == "Frost Lance", "the next session retries the installed plan");
}

void case_identity_undo() {
    client_world();
    std::map<std::string, std::string> failed;
    submit_and_step(frost_lance(), &failed);
    const auto own = tag_at(g_lvl5, 0x48);
    std::memcpy(g_lvl5, &kLvl6, 4);  // stale map still resolves kLvl5, address and GUID unchanged
    submit_and_step({}, &failed);
    check(own != kNameTag && fake::puts == 1 && tag_at(g_lvl5, 0x48) == own, "undo cannot write to a different item number");
}

void case_identity_lookup() {
    client_world();
    std::map<std::string, std::string> failed;
    fake::during_lookup = [] { g_lvl5[4] ^= 1; };
    submit_and_step(frost_lance(), &failed);
    check(!fake::puts && tag_at(g_lvl5, 0x48) == kNameTag, "recheck the item after invoking downstream subscribers");
}

void case_new_plan_lookup() {
    client_world();
    std::map<std::string, std::string> failed;
    fake::during_lookup = [] {
        std::map<std::string, std::string> nested;
        kc::nc_registry_game_texts({}, &nested);
    };
    submit_and_step(frost_lance(), &failed);
    kc::game_texts_sync(KILN_WORLD_CLIENT, kc::g_ws[KILN_WORLD_CLIENT]);
    check(!fake::puts && tag_at(g_lvl5, 0x48) == kNameTag, "a withdrawn plan cannot resume after a nested lookup");
}

void case_host_takeover() {
    client_world();
    std::map<std::string, std::string> failed;
    submit_and_step(frost_lance(), &failed);
    const auto own = tag_at(g_lvl5, 0x48);
    fake::client_world_thread = false;
    kc::nc_world_stopping(fake::kClientWorld);  // content.cpp hands the active store from client to hosted server
    check(fake::puts == 1 && own != kNameTag && tag_at(g_lvl5, 0x48) == own, "the server never writes a client tag");
    fake::client_world_thread = true;
    KilnWorldEvent stop{sizeof(KilnWorldEvent), KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, 1, fake::kClientWorld};
    kc::on_world(&stop, nullptr);  // no intervening client Pre
    check(tag_at(g_lvl5, 0x48) == kNameTag && !kc::text_for(own, fake::pool), "client stop still owns the undo after store takeover");
}

void case_slot_failure() {
    client_world();
    std::map<std::string, std::string> failed;
    Rows rows = frost_lance();
    rows.push_back({"items", rows[0].id, kLvl5, "description", {{"*", "Details"}}, "frost-mod", kLvl5Guid});
    fake::refuse_addr = reinterpret_cast<uintptr_t>(g_lvl5 + 0x68);
    submit_and_step(rows, &failed);
    check(logged_reason("could not be written") && tag_at(g_lvl5, 0x48) == kNameTag && tag_at(g_lvl5, 0x68) == kDescTag &&
          kc::g_ws[KILN_WORLD_CLIENT].game_text_applied.empty(), "a refused pair leaves neither a changed name nor an orphan lookup");
}

void case_wait_pair() {
    client_world();
    std::map<std::string, std::string> failed;
    Rows rows = frost_lance();
    rows.push_back({"items", rows[0].id, kLvl5, "description", {{"*", "Details"}}, "frost-mod", kLvl5Guid});
    uint8_t guid[16];
    for (int i = 0; i < 70; ++i) {
        kc::game_text_guid(g_lvl5 + 4, 2, i, guid);
        fake::tables[1][kc::fnv1a(guid, 16)] = "Taken";
    }
    submit_and_step(rows, &failed);
    check(!fake::puts && kc::g_ws[KILN_WORLD_CLIENT].game_text_applied.empty(), "a pending slot keeps the whole plan private");
    kc::game_texts_sync(KILN_WORLD_CLIENT, kc::g_ws[KILN_WORLD_CLIENT]);
    check(fake::puts == 2 && fake::ui_draws(tag_at(g_lvl5, 0x48)) == "Frost Lance" &&
          fake::ui_draws(tag_at(g_lvl5, 0x68)) == "Details", "the retry commits both slots once");
}

void case_reuse_lookup() {
    client_world();
    auto& ws = kc::g_ws[KILN_WORLD_CLIENT];
    auto leave = [] {
        KilnWorldEvent stop{sizeof stop, KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, fake::client_session, fake::kClientWorld};
        kc::on_world(&stop, nullptr);
        fake::client_world_live = false;
    };
    auto enter = [&](uint32_t session) {
        fake::client_world_live = true;
        ws.world = fake::kClientWorld;  // same world, registry and record addresses across sessions
        ws.ireg = fake::current_registry;
        ws.session = fake::client_session = session;
        kc::game_texts_sync(KILN_WORLD_CLIENT, ws);
    };

    fake::client_world_live = false;
    std::map<std::string, std::string> failed;
    kc::nc_registry_game_texts(frost_lance(), &failed);
    check(failed.empty() && !fake::puts, "a menu declaration does not touch either item");
    enter(1);  // host A
    const auto own = tag_at(g_lvl5, 0x48);
    const auto before = kc::g_text_arena.size();
    const auto* view = kc::text_for(own, fake::pool);
    check(view && fake::ui_draws(own) == "Frost Lance", "host A presents its local translation");
    leave();
    check(!kc::text_for(own, fake::pool) && tag_at(g_lvl5, 0x48) == kNameTag, "returning to menu releases the first lookup");

    fake::during_lookup = leave;  // the join stops before preflight can finish
    enter(2);
    check(!ws.world && fake::puts == 2 && !kc::text_for(own, fake::pool) && tag_at(g_lvl5, 0x48) == kNameTag,
          "an interrupted join cannot resume its lookup after teardown");
    for (uint32_t session : {3u, 4u}) {  // host B, then A again without restarting or redeclaring
        enter(session);
        fake::client_world_thread = false;
        kc::nc_world_stopping(fake::kClientWorld);  // the hosted server takes over the store
        kc::fake_store_reset();
        fake::client_world_thread = true;
        check(tag_at(g_lvl5, 0x48) == own && kc::text_for(own, fake::pool) == view && kc::g_text_arena.size() == before,
              "each host keeps the client lookup and reuses its backing");
        leave();
        check(!kc::text_for(own, fake::pool) && tag_at(g_lvl5, 0x48) == kNameTag && tag_at(g_lvl6, 0x48) == kNameTag,
              "each client releases its own lookup and leaves the shared twin alone");
    }
}

void case_offer_collision() {
    client_world();
    uint8_t guid[16];
    kc::game_text_guid(g_lvl5 + 4, 0, 0, guid);
    const auto tag = kc::fnv1a(guid, 16);
    kc::RetainedOfferText prompt(tag, "Open");
    kc::g_offer_texts.store(std::make_shared<kc::OfferTextMap>(kc::OfferTextMap{{tag, &prompt.view}}));
    std::map<std::string, std::string> failed;
    submit_and_step(frost_lance(), &failed);
    check(tag_at(g_lvl5, 0x48) != tag && fake::ui_draws(tag) == "Open", "item tags cannot shadow a custom offer");
}

void case_prompt_after_item() {
    client_world();
    const std::string offer = "Open";
    const auto tag = kc::offer_text_id(offer);
    const auto rows = nlohmann::json::array({{{"id", tag}, {"text", offer}}}).dump();
    kc::publish_game_text_locked(tag, {{"*", "Private item text"}}, kNameTag);
    check(kc::replace_offer_texts({rows.data(), rows.size()}) != KILN_OK && !kc::offer_text_for(tag),
          "a later prompt cannot claim a visible item tag");
}

void case_lang_gate() {
    client_world();
    kc::g_loca_lang_off = 0;
    std::map<std::string, std::string> failed;
    submit_and_step(frost_lance({{"de", "Frostlanze"}}), &failed);
    check(!failed.empty() && !fake::puts, "a localized edit needs the game's language selector");
    failed.clear();
    submit_and_step(frost_lance({{"*", "Frost Lance"}}), &failed);
    check(failed.empty() && fake::puts == 1, "a wildcard remains usable without a language selector");
}

void case_record() {
    client_world();
    std::map<std::string, std::string> failed;
    submit_and_step(frost_lance({{"de", "Frostlanze"}}), &failed);
    const auto own = tag_at(g_lvl5, 0x48);
    uint32_t downstream = 0;
    check(own != kNameTag && !fake::ui_record(own, &downstream) && downstream == kNameTag,
          "an untranslated record asks the game for the original tag");
    fake::set_language(3);
    const auto* rec = fake::ui_record(own, &downstream);
    uint32_t id = 0, offset = 0, length = 0;
    if (rec) {
        std::memcpy(&id, rec, 4);
        std::memcpy(&offset, rec + 4, 4);
        std::memcpy(&length, rec + 8, 4);
    }
    check(rec && !downstream && id == own && offset == 20 && length == 10 &&
              !std::memcmp(rec + 4 + offset, "Frostlanze", length), "record has the private id and the translated BlobString");
    check(!fake::ui_record(tag_at(g_lvl6, 0x48), &downstream) && downstream == kNameTag,
          "the twin still resolves its own game record");
    submit_and_step({}, &failed);
    check(!fake::ui_record(own, &downstream) && downstream == own && rec && !std::memcmp(rec + 24, "Frostlanze", 10),
          "withdrawal removes the record lookup and preserves a view the UI already holds");
}

void case_shared_tag() {
    client_world();
    std::map<std::string, std::string> failed;
    submit_and_step(frost_lance({{"en", "Frost Lance"}}), &failed);
    check(failed.empty(), "an item's name: nothing refused");
    const uint32_t own = tag_at(g_lvl5, 0x48);
    check(own != kNameTag && own != 0, "its record names a Kiln tag of its own");
    check(tag_at(g_lvl6, 0x48) == kNameTag, "the other item sharing the game's tag keeps it");
    check(tag_at(g_lvl5, 0x68) == kDescTag, "its description slot is untouched");
    check(fake::ui_draws(own) == "Frost Lance", "the UI draws the mod's name for it: " + fake::ui_draws(own));
    check(fake::ui_draws(kNameTag) == "Ice Bolt", "and the game's for the other: " + fake::ui_draws(kNameTag));
    fake::set_language(3);
    check(fake::ui_draws(own) == "Frost Lance", "German, which the mod gave none: its English (Kiln's rule for every text): " + fake::ui_draws(own));
    check(fake::slots.empty() && kc::g_game_text_want.front().mods == "frost-mod", "client plan names the mod and leaves the shared store alone");
    auto clone = fake::infos.at(kLvl5);
    kc::game_text_originals(kLvl5, reinterpret_cast<uintptr_t>(g_lvl5), clone.data());
    check(tag_at(clone.data(), 0x48) == kNameTag, "a clone inherits the game's tag");
    // the description too, in every language
    fake::set_language(1);
    Rows rows = frost_lance();
    rows.push_back({"items", "ammo_t1_spell_ice_bolt_lvl5", kLvl5, "description", {{"*", "A lance of frost."}}, "frost-mod", kLvl5Guid});
    submit_and_step(rows, &failed);
    const uint32_t desc = tag_at(g_lvl5, 0x68);
    check(failed.empty() && desc != kDescTag && desc != own, "the description gets a Kiln tag of its own, not the name's");
    check(tag_at(g_lvl5, 0x48) == own, "the name keeps the same Kiln tag when the set changes");
    check(fake::ui_draws(desc) == "A lance of frost.", "the UI draws it");
    check(tag_at(g_lvl6, 0x68) == kDescTag && fake::ui_draws(kDescTag) == "Shards of ice.", "the other item's description stays the game's");
    // a name in German alone (no "en", no "*"): every other language shows the game's own text of the record's tag
    submit_and_step(frost_lance({{"de", "Frostlanze"}}), &failed);
    const uint32_t de = tag_at(g_lvl5, 0x48);
    check(failed.empty() && de != kNameTag, "a German-only name: a Kiln tag");
    check(fake::ui_draws(de) == "Ice Bolt", "English: the game's own text (the tag it stands in for): " + fake::ui_draws(de));
    fake::set_language(3);
    check(fake::ui_draws(de) == "Frostlanze", "German: the mod's: " + fake::ui_draws(de));
}

void case_unchanged_and_cleared() {
    client_world();
    std::map<std::string, std::string> failed;
    submit_and_step(frost_lance(), &failed);
    const uint32_t own = tag_at(g_lvl5, 0x48);
    const int puts = fake::puts, flushes = fake::flushes;
    submit_and_step(frost_lance(), &failed);
    check(fake::puts == puts && fake::flushes == flushes && tag_at(g_lvl5, 0x48) == own, "the same set again (a world load's handoff): nothing done");
    kc::game_texts_sync(KILN_WORLD_CLIENT, kc::g_ws[KILN_WORLD_CLIENT]);
    check(fake::puts == puts, "and the world's next sync does nothing either");
    submit_and_step({}, &failed);
    check(failed.empty() && tag_at(g_lvl5, 0x48) == kNameTag, "an empty set: the record names the game's tag again");
    check(kc::text_for(own, fake::pool) == nullptr && kc::text_fallback(own) == 0, "and the Kiln tag's texts and stand-in are gone");
    check(fake::ui_draws(kNameTag) == "Ice Bolt", "the game's text shows");
}

void case_collision() {
    client_world();
    // the first derivation for this item's name: Kiln already answers it for something else
    uint8_t guid[16], first[16];
    std::memcpy(guid, g_lvl5 + 4, 16);
    kc::game_text_guid(guid, 0, 0, first);
    const uint32_t taken = kc::fnv1a(first, 16);
    kc::set_texts(taken, kc::TextSet{{"*", "Someone else's"}});
    std::map<std::string, std::string> failed;
    submit_and_step(frost_lance(), &failed);
    const uint32_t own = tag_at(g_lvl5, 0x48);
    check(failed.empty() && own != taken && own != kNameTag, "a derived tag Kiln already uses is not taken: the next derivation is");
    check(fake::ui_draws(taken) == "Someone else's" && fake::ui_draws(own) == "Frost Lance", "both texts answer");
    // a derived tag the game's own table has
    submit_and_step({}, &failed);
    uint8_t second[16];
    kc::game_text_guid(guid, 0, 1, second);
    fake::tables[1][kc::fnv1a(second, 16)] = "A game text";
    submit_and_step(frost_lance(), &failed);
    const uint32_t third = tag_at(g_lvl5, 0x48);
    check(failed.empty() && third != taken && third != kc::fnv1a(second, 16), "a derived tag the game's own table names is not taken either");
    check(fake::ui_draws(third) == "Frost Lance", "the item's text answers");
    uint8_t a[16], b[16];
    kc::game_text_guid(guid, 2, 0, a);
    kc::game_text_guid(guid, 2, 0, b);
    check(std::memcmp(a, b, 16) == 0 && (a[7] & 0xF0) == 0x40, "a derivation is the same every time (another client, another start) and v4-shaped");
}

void case_other_language_collision() {
    client_world();
    std::map<std::string, std::string> failed;
    uint8_t guid[16];
    kc::game_text_guid(g_lvl5 + 4, 0, 0, guid);
    std::memcpy(g_lvl6 + 0x48, guid, 16);
    const auto taken = tag_at(g_lvl6, 0x48);
    fake::tables[3][taken] = "Eisbolzen";
    submit_and_step(frost_lance(), &failed);
    fake::set_language(3);
    check(tag_at(g_lvl5, 0x48) != taken && fake::ui_draws(taken) == "Eisbolzen", "a tag only used in German still belongs to its item");
    const auto own = tag_at(g_lvl5, 0x48);
    kc::set_texts(own, kc::TextSet{{"de", "Later writer"}});
    kc::set_text_fallback(own, kNameTag);  // same value as the private tag's old fallback
    submit_and_step({}, &failed);
    check(fake::ui_draws(own) == "Later writer" && kc::text_fallback(own) == kNameTag,
          "release leaves a later writer's lookup and identical fallback intact");
}

void case_wait_for_table() {
    client_world();
    auto& ws = kc::g_ws[KILN_WORLD_CLIENT];
    std::map<std::string, std::string> failed;
    kc::g_loca_pool.store(nullptr);
    submit_and_step(frost_lance(), &failed);
    check(!fake::puts, "no pool is not proof that a tag is free");
    fake::ui_draws(kNameTag);
    fake::loading = true;
    kc::game_texts_sync(KILN_WORLD_CLIENT, ws);
    check(!fake::puts, "a loading table is not proof that a tag is free");
    fake::loading = false;
    uint8_t guid[16];
    for (int i = 0; i < 70; ++i) {
        kc::game_text_guid(g_lvl5 + 4, 0, i, guid);
        fake::tables[1][kc::fnv1a(guid, 16)] = "Existing";
    }
    kc::game_texts_sync(KILN_WORLD_CLIENT, ws);
    check(!fake::puts, "a long collision chain yields to the next step");
    kc::game_texts_sync(KILN_WORLD_CLIENT, ws);
    check(fake::puts == 1 && !fake::tables[1].count(tag_at(g_lvl5, 0x48)), "retry on readiness checks every collision before publishing");
}

void case_new_session() {
    client_world();
    std::map<std::string, std::string> failed;
    submit_and_step(frost_lance(), &failed);
    const uint32_t own = tag_at(g_lvl5, 0x48);
    fake::client_world_thread = false;
    kc::fake_store_reset();  // hosted server stops first, resetting the store on its own thread
    check(tag_at(g_lvl5, 0x48) == own, "server teardown never writes a client tag");
    fake::client_world_thread = true;
    KilnWorldEvent stop{sizeof(KilnWorldEvent), KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, 1, fake::kClientWorld};
    kc::on_world(&stop, nullptr);
    check(kc::text_for(own, fake::pool) == nullptr, "client stop releases the tag after restoring the record");
    check(tag_at(g_lvl5, 0x48) == kNameTag, "the world's end gave the record its game tag back");
    kc::WorldState& ws = kc::g_ws[KILN_WORLD_CLIENT];
    ws.world = fake::kClientWorld;
    ws.ireg = reinterpret_cast<uintptr_t>(fake::registry);
    ws.session = fake::client_session = 2;
    kc::game_texts_sync(KILN_WORLD_CLIENT, ws);
    check(tag_at(g_lvl5, 0x48) == own && fake::ui_draws(own) == "Frost Lance", "the next session's sync applies again, the same tag");
}

void case_other_thread() {
    client_world();
    fake::client_world_thread = false;  // the handoff on another thread: no game memory written there
    std::map<std::string, std::string> failed;
    submit_and_step(frost_lance(), &failed);
    kc::game_texts_sync(KILN_WORLD_CLIENT, kc::g_ws[KILN_WORLD_CLIENT]);  // the early registry callback
    check(failed.empty() && fake::puts == 0 && tag_at(g_lvl5, 0x48) == kNameTag, "another thread: nothing written yet");
    fake::client_world_thread = true;
    kc::game_texts_sync(KILN_WORLD_CLIENT, kc::g_ws[KILN_WORLD_CLIENT]);
    const uint32_t own = tag_at(g_lvl5, 0x48);
    check(own != kNameTag && fake::ui_draws(own) == "Frost Lance", "the client world's next sync applies it");
    // an empty set from another thread: the Kiln tag keeps its text until the record names the game's tag again
    fake::client_world_thread = false;
    submit_and_step({}, &failed);
    std::string err;
    kc::store_flush(&err);  // a server pack or any other store user
    check(tag_at(g_lvl5, 0x48) == own && fake::ui_draws(own) == "Frost Lance", "still the Kiln tag, with its text, until the sync");
    fake::client_world_thread = true;
    kc::game_texts_sync(KILN_WORLD_CLIENT, kc::g_ws[KILN_WORLD_CLIENT]);
    check(tag_at(g_lvl5, 0x48) == kNameTag && kc::text_for(own, fake::pool) == nullptr, "the sync gives the game's tag back, then the Kiln tag goes");
    // A menu handoff has no authority to dereference the last world's records.
    fake::client_world_thread = true;
    submit_and_step(frost_lance(), &failed);
    check(tag_at(g_lvl5, 0x48) == own, "applied again on the world's thread");
    fake::client_world_thread = false;
    fake::client_world_live = false;
    submit_and_step({}, &failed);
    check(tag_at(g_lvl5, 0x48) == own && fake::ui_draws(own) == "Frost Lance", "no world never authorizes an off-thread write");
    fake::client_world_live = fake::client_world_thread = true;
    kc::game_texts_sync(KILN_WORLD_CLIENT, kc::g_ws[KILN_WORLD_CLIENT]);
    check(std::memcmp(g_lvl5 + 0x48, kSharedName, 16) == 0, "the client restores the exact original");
}

void case_join_stop() {
    client_world();
    auto& ws = kc::g_ws[KILN_WORLD_CLIENT];
    std::map<std::string, std::string> failed;
    fake::client_world_live = false;
    submit_and_step(frost_lance(), &failed);
    check(tag_at(g_lvl5, 0x48) == kNameTag, "a join abandoned before the first step writes nothing");
    fake::client_world_live = true;
    kc::game_texts_sync(KILN_WORLD_CLIENT, ws);
    const uint32_t own = tag_at(g_lvl5, 0x48);
    check(own != kNameTag && fake::ui_draws(own) == "Frost Lance", "a joined client presents its local plan");
    KilnWorldEvent stop{sizeof(KilnWorldEvent), KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, 1, fake::kClientWorld};
    kc::on_world(&stop, nullptr);  // failed join before content.cpp's ready/store_reset
    check(std::memcmp(g_lvl5 + 0x48, kSharedName, 16) == 0 && std::memcmp(g_lvl6 + 0x48, kSharedName, 16) == 0 &&
          kc::text_for(own, fake::pool) == nullptr && !kc::text_fallback(own), "failed join restores both twins and releases the private tag");
    ws.world = fake::kClientWorld;
    ws.ireg = reinterpret_cast<uintptr_t>(fake::registry);
    ws.session = fake::client_session = 2;
    kc::game_texts_sync(KILN_WORLD_CLIENT, ws);
    kc::on_world(&stop, nullptr);
    check(ws.session == 2 && tag_at(g_lvl5, 0x48) == own, "a stale stop cannot retire a host at a reused address");
    submit_and_step({}, &failed);
    check(std::memcmp(g_lvl5 + 0x48, kSharedName, 16) == 0, "last release restores the game bytes");
}

void case_guarded_undo() {
    client_world();
    auto& ws = kc::g_ws[KILN_WORLD_CLIENT];
    std::map<std::string, std::string> failed;
    fake::lifecycle = false;
    submit_and_step(frost_lance(), &failed);
    check(!failed.empty() && !fake::puts, "no client stop callback means no edit");
    failed.clear();
    fake::lifecycle = true;
    submit_and_step(frost_lance(), &failed);
    const auto tag = tag_at(g_lvl5, 0x48);
    fake::refuse_puts = true;
    submit_and_step({}, &failed);
    check(tag != kNameTag && tag_at(g_lvl5, 0x48) == tag && fake::ui_draws(tag) == "Ice Bolt", "failed undo keeps only the original fallback");
    fake::refuse_puts = false;
    const auto bits = fake::bits[0];
    fake::bits[0] = 0;
    kc::game_texts_sync(KILN_WORLD_CLIENT, ws);
    check(kc::text_fallback(tag) == kNameTag && !ws.game_text_applied.empty(), "missing map data cannot discard an outstanding undo");
    fake::bits[0] = bits;
    kc::game_texts_sync(KILN_WORLD_CLIENT, ws);
    check(tag_at(g_lvl5, 0x48) == kNameTag && !kc::text_for(tag, fake::pool), "a later client step retries undo");
    submit_and_step(frost_lance(), &failed);
    std::memcpy(g_lvl5 + 0x48, kSharedDesc, 16);
    submit_and_step({}, &failed);
    check(tag_at(g_lvl5, 0x48) == kDescTag, "undo leaves a later writer's bytes alone");
}

void case_reused_number() {
    client_world();
    std::map<std::string, std::string> failed;
    auto rows = frost_lance();
    rows[0].guid.clear();
    submit_and_step(rows, &failed);
    check(!fake::puts && !failed.empty(), "missing object identity cannot authorize a write");
    failed.clear();
    g_lvl5[4] ^= 1;
    submit_and_step(frost_lance(), &failed);
    check(!fake::puts && logged_reason("different object") && tag_at(g_lvl5, 0x48) == kNameTag, "a different object with the same item number is never edited");
}

void case_missing_item() {
    client_world();
    std::map<std::string, std::string> failed;
    Rows rows = {{"items", "not_in_this_world", kMissing, "name", {{"en", "Nothing"}}, "frost-mod", kLvl5Guid}};
    submit_and_step(rows, &failed);
    check(failed.empty() && !fake::puts && logged_reason("not_in_this_world keeps the game's texts: the game item is not in this world's item registry"),
          "a missing item is refused by name in the client log without changing the GameStart result");
}

void case_refused() {
    client_world();
    std::map<std::string, std::string> failed;
    Rows rows = {{"perks", "perk_x", 0x1234, "name", {{"en", "X"}}, "a", {}},
                 {"buffs", "buff_y", 0x2345, "description", {{"en", "Y"}}, "b", {}},
                 {"items", "no_number", 0, "name", {{"en", "Z"}}, "c", {}}};
    submit_and_step(rows, &failed);
    check(failed.count("perks|perk_x") && failed["perks|perk_x"].find("no record text backend for perks") != std::string::npos, "a perk: refused, no backend");
    check(failed.count("buffs|buff_y") && failed["buffs|buff_y"].find("no record text backend for buffs") != std::string::npos, "a buff: refused, no backend");
    check(failed.count("items|no_number") && failed["items|no_number"].find("no stable numeric identity") != std::string::npos, "an item without a number: refused");
    check(fake::puts == 0, "nothing layered");
    std::string why;
    check(kc::nc_registry_game_text_support("items", &why), "items are supported on this client");
    bool perks_ok = kc::nc_registry_game_text_support("perks", &why);
    check(!perks_ok && why.find("perks") != std::string::npos, "perks are not: " + why);
}

std::string item_label(uint32_t item, uint32_t description = 0, const char* lang = "en") {
    char buf[100]{};
    size_t len = 0;
    const auto rc = kc::nc_game_item_text_api(item, description, {lang, std::strlen(lang)}, buf, sizeof buf, &len);
    return rc == KILN_OK ? std::string(buf, len) : "";
}

// Same numeric identity in two different registries. Neither a tag nor an item number identifies an entry.
namespace stock {
uint8_t perk[204]{}, buff[184]{}, mirror[184]{}, sibling[184]{};
bool mirrored = false, perk_live = true;
uint8_t guid[16]{};
uint32_t num = 0;
bool layout(uint8_t kind, kc::GameTextSlotLayout* out) {
    if (kind == kc::kGameTextPerks) *out = {true, sizeof perk, UINT32_MAX, 0, 16, {}};
    else *out = {true, sizeof buff, 0, 16, 32, {}};
    return true;
}
bool resolve(uint8_t kind, uintptr_t world, uint32_t id, const uint8_t* identity, kc::GameTextEntryLoc* out,
             bool* transient, std::string*) {
    *transient = false;
    if (world != fake::kClientWorld || id != num) return false;
    if (kind == kc::kGameTextPerks) {
        if (!perk_live || !identity || std::memcmp(identity, guid, 16)) return false;
        *out = {123, uintptr_t(perk), 0, false};
    } else {
        auto* live = mirrored ? mirror : buff;
        if (std::memcmp(live, &id, 4) || std::memcmp(buff, &id, 4)) return false;
        *out = {uintptr_t(live), uintptr_t(live), uintptr_t(buff), mirrored};
    }
    return true;
}
bool tags(uint8_t kind, uintptr_t, std::unordered_set<uint32_t>* set) {
    if (kind == kc::kGameTextPerks) {
        for (auto off : {0, 16}) set->insert(tag_at(perk, off));
    } else for (auto* rec : {buff, mirrored ? mirror : buff, sibling})
        for (auto off : {16, 32}) set->insert(tag_at(rec, off));
    return true;
}
bool collection(uint8_t* out) { std::memset(out, 42, 16); return true; }
const kc::GameTextGdOps ops{layout, resolve, tags, collection};
void start() {
    client_world();
    kc::ensure_game_text_hooks_wired();  // nc_boot installs these before a mirror can be built
    kc::g_game_text_gd_ops = &ops;
    kc::guid_parse(kLvl5Guid, guid);
    num = kc::fnv1a(guid, 16);
    std::memcpy(perk, kSharedName, 16);
    std::memcpy(perk + 16, kSharedDesc, 16);
    std::memcpy(buff, &num, 4);
    std::memcpy(buff + 16, perk, 32);
    std::memcpy(sibling + 16, perk, 32);
}
void step() { kc::game_texts_sync(KILN_WORLD_CLIENT, kc::g_ws[KILN_WORLD_CLIENT]); }
void move() {
    std::memcpy(mirror, buff, sizeof buff);
    kc::game_text_strip_originals(kc::kGameTextBuffs, num, uintptr_t(buff), mirror, sizeof mirror);
    mirrored = true;
}
Rows rows() {
    return {{"perks", "game:frost", num, "name", {{"en", "Perk"}}, "words", kLvl5Guid, 14, true},
            {"perks", "game:frost", num, "description", {{"en", "Perk details"}}, "words", kLvl5Guid, 14, true},
            {"buffs", "game:chill", num, "name", {{"en", "Buff"}}, "words", {}, 15, true},
            {"buffs", "game:chill", num, "description", {{"en", "Buff details"}}, "words", {}, 15, true}};
}
void shared() {
    start();
    std::map<std::string, std::string> failed;
    submit_and_step(rows(), &failed);
    check(failed.empty() && fake::ui_draws(tag_at(perk, 0)) == "Perk" && fake::ui_draws(tag_at(buff, 16)) == "Buff" &&
          fake::ui_draws(tag_at(perk, 16)) == "Perk details" && fake::ui_draws(tag_at(buff, 32)) == "Buff details",
          "both complete entries use private tags");
    check(item_label(num).empty() && item_label(num, 2) == "Perk" && item_label(num, 4) == "Buff" &&
          tag_at(sibling, 16) == kNameTag && fake::ui_draws(tag_at(g_lvl6, 0x48)) == "Ice Bolt", "no shared-tag or numeric leakage");
    check(item_label(tag_at(perk, 0), 6) == std::to_string(kNameTag) &&
          item_label(tag_at(buff, 32), 6) == std::to_string(kDescTag) && item_label(kNameTag, 6).empty(),
          "resource readers can cache the original reference even when the private tag is already live");
    uint8_t copy[sizeof perk];
    std::memcpy(copy, perk, sizeof perk);
    kc::game_text_strip_originals(kc::kGameTextPerks, num, uintptr_t(perk), copy, sizeof copy);
    check(tag_at(copy, 0) == kNameTag && tag_at(copy, 16) == kDescTag, "perk clone keeps both originals");
    move();
    check(tag_at(mirror, 16) == kNameTag && tag_at(mirror, 32) == kDescTag, "mirror starts clean");
    step();
    check(tag_at(buff, 16) == kNameTag && tag_at(buff, 32) == kDescTag && fake::ui_draws(tag_at(mirror, 16)) == "Buff",
          "mirror switch restores the source and rebinds the live copy");
    std::memcpy(copy, buff, sizeof buff);
    kc::game_text_overlay_buff(num, uintptr_t(buff), uintptr_t(mirror), copy, sizeof buff);
    check(!std::memcmp(copy, mirror, sizeof buff), "mirror refresh preserves owned tags");
    kc::nc_game_text_owner_gone(14);
    step();
    check(tag_at(perk, 0) == kNameTag && tag_at(perk, 16) == kDescTag && item_label(num, 2).empty() &&
          item_label(num, 5) == "Buff details", "retire by owner independently of numeric aliases");
    kc::game_texts_stop(kc::g_ws[KILN_WORLD_CLIENT]);
    check(!std::memcmp(mirror, buff, sizeof buff) && item_label(num, 4).empty(), "stop restores both live buff fields");
}
void foreign_mirror() {
    start();
    std::map<std::string, std::string> failed;
    submit_and_step(rows(), &failed);
    move();
    std::memcpy(mirror + 16, kSharedDesc, 16);
    step();
    check(tag_at(buff, 16) == kNameTag && tag_at(mirror, 16) == kDescTag && tag_at(mirror, 32) == kDescTag &&
          item_label(num, 4).empty() && item_label(num, 5).empty(), "a different mirror tag retires both slots, preserving the other writer");
}
void foreign_mirror_second_slot() {
    start();
    std::map<std::string, std::string> failed;
    submit_and_step(rows(), &failed);
    move();
    // Slot 0 (name) matches the original, but slot 2 (description) was replaced by another writer.
    // Relocation must check every slot of the entry before writing any private tag to the mirror.
    std::memcpy(mirror + 32, kSharedName, 16);
    const auto puts_before = fake::puts;
    step();
    check(fake::puts == puts_before + 2 && tag_at(buff, 16) == kNameTag && tag_at(buff, 32) == kDescTag &&
          tag_at(mirror, 16) == kNameTag && tag_at(mirror, 32) == kNameTag &&
          item_label(num, 4).empty() && item_label(num, 5).empty(),
          "a conflict on the second mirror slot retires the entry without writing to the first mirror slot");
}
void uppercase_en_without_lang_selector() {
    start();
    kc::g_loca_lang_off = 0;
    std::map<std::string, std::string> failed;
    Rows r = {{"perks", "game:frost", num, "name", {{"EN", "Frost"}}, "words", kLvl5Guid, 14, false},
              {"buffs", "game:chill", num, "name", {{"EN", "Chill"}}, "words", {}, 15, false}};
    submit_and_step(r, &failed);
    check(failed.empty() && fake::ui_draws(tag_at(perk, 0)) == "Frost" && fake::ui_draws(tag_at(buff, 16)) == "Chill",
          "single uppercase EN text is normalized before language-selector gating");
}
void changed_mirror() {
    start();
    move();
    std::map<std::string, std::string> failed;
    submit_and_step(rows(), &failed);
    check(item_label(num, 4) == "Buff", "an already mirrored buff accepts edits");
    std::memcpy(mirror + 16, kSharedDesc, 16);
    uint8_t copy[sizeof buff];
    std::memcpy(copy, buff, sizeof buff);
    kc::game_text_overlay_buff(num, uintptr_t(buff), uintptr_t(mirror), copy, sizeof buff);
    check(tag_at(copy, 16) == kDescTag, "a mirror refresh leaves a replaced tag alone");
    step();
    check(item_label(num, 4).empty() && tag_at(mirror, 32) == kDescTag, "foreign name retires both slots");
    auto r = rows();
    r[2].texts["en"] = "New";
    submit_and_step(r, &failed);
    check(item_label(num, 4).empty() && tag_at(mirror, 16) == kDescTag, "a reapply cannot claim a divergent mirror");
}
void changed_source() {
    start();
    move();
    std::map<std::string, std::string> failed;
    submit_and_step(rows(), &failed);
    std::memcpy(buff + 16, kSharedDesc, 16);
    step();
    check(!std::memcmp(mirror, buff, sizeof buff) && item_label(num, 4).empty() && item_label(num, 5).empty(),
          "a replaced source retires the mirror pair and restores the new source");
}
void detached() {
    start();
    std::map<std::string, std::string> failed;
    auto r = rows();
    r[0].num++;
    submit_and_step(r, &failed);
    check(failed.count("perks|game:frost") && tag_at(perk, 16) == kDescTag, "reject mismatched GUID hash and its sibling slot");
    failed.clear();
    submit_and_step(rows(), &failed);
    const auto p = tag_at(perk, 0), b = tag_at(buff, 16);
    perk_live = false;
    ++buff[0];
    const auto before = fake::puts;
    step();
    check(fake::puts == before && item_label(num, 2).empty() && item_label(num, 4).empty() &&
          fake::ui_draws(p) == "Ice Bolt" && fake::ui_draws(b) == "Ice Bolt", "no write through detached identities, surviving tags keep fallback");
}
void joined() {
    start();
    kc::nc_game_text_catalog({{"items|game:ice", {kLvl5, kLvl5Guid}}}, [] {
        return kc::GameTextCatalog{{"items|game:ice", {kLvl5, kLvl5Guid}}, {"perks|game:frost", {num, kLvl5Guid}},
                                   {"buffs|game:chill", {num, ""}}};
    });
    auto replace = [](const char* s) { return kc::nc_replace_game_texts_api(1, {s, std::strlen(s)}); };
    check(replace(R"([["game:ice","name",{"en":"Snow","de":"Schnee"}],["perks","game:frost","name",{"en":"Ice","de":"Eis"}],["buffs","game:chill","description",{"en":"Freeze","de":"Frieren"}]])") == KILN_OK, "mixed snapshot resolves locally on demand");
    std::map<std::string, std::string> failed;
    submit_and_step({rows().front()}, &failed);
    check(item_label(kLvl5) == "Snow" && item_label(num, 2) == "Perk" && item_label(num, 2, "de") == "Eis" &&
          item_label(num, 5) == "Freeze", "local edit overlays a single joined language");
    // 1.0: a local plain string ("*") replaces every remote language for items, perks and buffs too
    submit_and_step({{"items", "game:ice", kLvl5, "name", {{"*", "All Ice"}}, "local-all", kLvl5Guid, 16, false},
                     {"perks", "game:frost", num, "name", {{"*", "All Perk"}}, "local-all", kLvl5Guid, 16, false},
                     {"buffs", "game:chill", num, "description", {{"*", "All Buff"}}, "local-all", {}, 16, false}},
                    &failed);
    check(failed.empty() && item_label(kLvl5) == "All Ice" && item_label(kLvl5, 0, "de") == "All Ice" &&
          item_label(num, 2) == "All Perk" && item_label(num, 2, "de") == "All Perk" &&
          item_label(num, 5) == "All Buff" && item_label(num, 5, "de") == "All Buff",
          "local plain string replaces remote languages for items, perks and buffs");
    kc::nc_game_text_owner_gone(16);
    step();
    check(item_label(kLvl5) == "Snow" && item_label(kLvl5, 0, "de") == "Schnee" &&
          item_label(num, 2) == "Ice" && item_label(num, 2, "de") == "Eis" &&
          item_label(num, 5) == "Freeze" && item_label(num, 5, "de") == "Frieren",
          "withdrawing the plain string restores every remote language");
    submit_and_step({rows().front()}, &failed);
    for (auto bad : {R"([["items","game:ice","name",{"en":"Bad"}]])",
                     R"([["other","game:chill","name",{"en":"Bad"}]])", R"([["buffs","game:frost","name",{"en":"Bad"}]])",
                     R"([["buffs","game:chill","name",{"en":"A"}],["buffs","game:chill","name",{"en":"B"}]])"})
        check(replace(bad) != KILN_OK, "bad registry, wrong key or duplicate refused");
    kc::nc_game_text_owner_gone(14);
    step();
    check(item_label(num, 2) == "Ice" && item_label(num, 5) == "Freeze", "withdrawal reveals unchanged remote snapshot");
    check(replace("[]") == KILN_OK, "remote withdrawal accepted");
    step();
    check(tag_at(perk, 0) == kNameTag && tag_at(buff, 32) == kDescTag && tag_at(g_lvl5, 0x48) == kNameTag, "withdrawal restores all registries");
}
void server() {
    fake::client = false;
    start();
    std::map<std::string, std::string> failed;
    submit_and_step(rows(), &failed);
    char buf[1024];
    size_t len = 0;
    check(kc::nc_export_game_texts_api(buf, sizeof buf, &len) == KILN_OK &&
          std::string(buf).find(R"(["words","perks","game:frost","name",{"en":"Perk"}])") != std::string::npos &&
          std::string(buf).find(R"(["words","buffs","game:chill","description",{"en":"Buff details"}])") != std::string::npos &&
          item_label(num, 2) == "Perk" && item_label(num, 5) == "Buff details" && !fake::puts, "server exports stable registry keys and never patches records");
    kc::nc_game_text_owner_gone(14);
    check(kc::nc_export_game_texts_api(buf, sizeof buf, &len) == KILN_OK &&
          std::string(buf).find("game:frost") == std::string::npos &&
          std::string(buf).find("game:chill") != std::string::npos && item_label(num, 2).empty() &&
          item_label(num, 5) == "Buff details",
          "revoked server owner drops immediately from export and labels before the next tick");
}
}  // namespace stock

void case_join_texts() {
    client_world();
    auto& ws = kc::g_ws[KILN_WORLD_CLIENT];
    auto step = [&] { kc::game_texts_sync(KILN_WORLD_CLIENT, ws); };
    const auto wire = R"([["game:ice","name",{"en":"Host","de":"Eis"}],["game:ice","description",{"en":"Snow"}]])";
    auto replace = [&](const char* doc, uint32_t session = 1) {
        return kc::nc_replace_game_texts_api(session, {doc, std::strlen(doc)});
    };
    check(replace(wire) != KILN_OK, "unqualified identity map cannot receive texts");
    unsigned prepared = 0;
    kc::nc_game_text_catalog({}, [&] {
        ++prepared;
        return kc::GameTextCatalog{{"items|game:ice", {kLvl5, kLvl5Guid}}};
    });
    check(replace(wire, 9) != KILN_OK && !prepared, "a previous world's receipt cannot bind here");
    check(replace(wire) == KILN_OK && prepared == 1 && !fake::puts && item_label(kLvl5).empty(),
          "resolve deferred game identities locally on demand, remote tags and managed labels wait for Pre");
    step();
    check(fake::ui_draws(tag_at(g_lvl5, 0x48)) == "Host" && item_label(kLvl5) == "Host" &&
          item_label(kLvl5, 0, "de-DE") == "Eis" && item_label(kLvl5, 1) == "Snow", "joined client and display names agree");
    check(item_label(kLvl6).empty() && tag_at(g_lvl6, 0x48) == kNameTag, "shared original tag remains private");
    for (const auto* bad : {R"([["game:ice","other",{"en":"X"}]])", R"([["game:missing","name",{"en":"X"}]])",
                            R"([["game:ice","name",{"en":"A"}],["game:ice","name",{"en":"B"}]])",
                            R"([["game:ice","name",{"en":""}]])", R"([["game:ice","name",{"en":"X\u0000Y"}]])",
                            R"([["game:ice","name",{"fr":3}]])", "{}"})
        check(replace(bad) != KILN_OK, "invalid remote document rejected atomically");
    step();
    check(item_label(kLvl5) == "Host", "invalid replacement cannot change the prior snapshot");
    auto local = frost_lance();
    local[0].id = "game:ice";
    local[0].owner = 51;
    std::map<std::string, std::string> failed;
    submit_and_step(local, &failed);
    check(item_label(kLvl5) == "Frost Lance" && item_label(kLvl5, 0, "de") == "Eis", "local edit wins per language");
    kc::nc_game_text_owner_gone(51);
    step();
    check(item_label(kLvl5) == "Host", "revoking an owner restores the lower layer");
    check(replace("[]") == KILN_OK, "empty replacement withdraws the server layer");
    step();
    check(item_label(kLvl5).empty() && tag_at(g_lvl5, 0x48) == kNameTag && tag_at(g_lvl5, 0x68) == kDescTag, "leave gives back both game slots");
    check(replace(wire) == KILN_OK, "joining again");
    step();
    kc::game_texts_stop(ws);
    check(item_label(kLvl5).empty() && tag_at(g_lvl5, 0x48) == kNameTag, "client stop releases display and game tags");
    step();
    check(item_label(kLvl5).empty(), "a new session cannot inherit a remote layer");
}

void case_export_texts() {
    fake::client = false;
    client_world();
    auto rows = frost_lance();
    rows[0].owner = 7;
    rows[0].broadcast = true;
    rows[0].id = "game:ice";
    std::map<std::string, std::string> failed;
    submit_and_step(rows, &failed);
    char buf[1000]{};
    size_t len = 0;
    check(kc::nc_export_game_texts_api(buf, sizeof buf, &len) == KILN_OK &&
          std::string(buf) == R"([["frost-mod","game:ice","name",{"en":"Frost Lance"}]])", "only stable keys and text leave the server");
    check(item_label(kLvl5) == "Frost Lance" && !fake::puts, "dedicated labels need no game writes");
    kc::nc_game_text_owner_gone(7);
    submit_and_step(rows, &failed);
    check(kc::nc_export_game_texts_api(buf, sizeof buf, &len) == KILN_OK && std::string(buf) == "[]" && item_label(kLvl5).empty(),
          "revoked owner cannot return on the next handoff");
}

void case_server() {
    fake::client = false;
    client_world();
    std::map<std::string, std::string> failed;
    submit_and_step(frost_lance(), &failed);
    check(failed.empty() && fake::puts == 0 && tag_at(g_lvl5, 0x48) == kNameTag, "a dedicated server: nothing refused, nothing layered");
    std::string why;
    bool server_ok = kc::nc_registry_game_text_support("items", &why);
    check(!server_ok && why.find("game clients") != std::string::npos, "the row says why: " + why);
}

void case_no_hook() {
    client_world();
    kc::g_text_on = false;
    kc::g_text_off = "needs content.loca: the game's text lookup did not resolve on this build";
    std::map<std::string, std::string> failed;
    submit_and_step(frost_lance(), &failed);
    check(failed.count("items|ammo_t1_spell_ice_bolt_lvl5") && failed.begin()->second.find("content.loca") != std::string::npos,
          "a client without the text lookup hook: refused with why: " + (failed.empty() ? std::string("(none)") : failed.begin()->second));
    check(fake::puts == 0 && tag_at(g_lvl5, 0x48) == kNameTag, "nothing layered: the record keeps its game tag (never a blank name)");
}

void case_bad_layout() {
    client_world();
    std::map<std::string, std::string> failed;
    check(kc::layouts(), "the normal layouts load");
    kc::L.i_guid = kc::L.item.size - 4;
    submit_and_step(frost_lance(), &failed);
    check(!failed.empty() && !fake::puts, "an out-of-range identity field is refused before reading the item");
}

void case_no_field() {
    kc::g_no_description_field = true;
    client_world();
    std::map<std::string, std::string> failed;
    submit_and_step(frost_lance(), &failed);
    check(failed.empty() && fake::puts == 1, "a valid name does not need the description field");
    Rows pair = frost_lance();
    pair.push_back({"items", pair[0].id, kLvl5, "description", {{"*", "Details"}}, "frost-mod", kLvl5Guid});
    submit_and_step(pair, &failed);
    check(failed.count("items|ammo_t1_spell_ice_bolt_lvl5") && failed.begin()->second.find("description") != std::string::npos &&
          tag_at(g_lvl5, 0x48) == kNameTag, "a requested missing description refuses the pair");
}

// Lore notes (registry "lore"): the game's own tags, answered by the text lookup, so no record is written. Two pages give one
// title tag, as the game's plaques do.
constexpr uint32_t kTitleTag = 0x55aa1122u, kBodyTag = 0x55aa1133u, kBody2Tag = 0x55aa1144u;
constexpr uint32_t kNoteNum = 0x1a2b3c4du, kNote2Num = 0x1a2b3c4eu;
const char* const kNote = "game:lore_1a2b3c4d";
const char* const kNote2 = "game:lore_1a2b3c4e";

std::vector<kc::LoreNote> lore_notes() {
    kc::LoreNote a;
    a.id = kNote;
    a.num = kNoteNum;
    a.title_tag = kTitleTag;
    a.text_tag = kBodyTag;
    a.journal = true;
    a.collection_id = 7;
    a.category_id = 3;
    a.collection_tag = 0x1234;
    kc::LoreNote b = a;
    b.id = kNote2;
    b.num = kNote2Num;
    b.text_tag = kBody2Tag;
    b.page_index = 1;
    return {a, b};
}

void lore_world(bool listed = true) {
    client_world();
    fake::tables[1][kTitleTag] = "Old Title";
    fake::tables[1][kBodyTag] = "Old Body";
    fake::tables[1][kBody2Tag] = "Second Body";
    fake::tables[3][kTitleTag] = "Alter Titel";
    fake::tables[3][kBodyTag] = "Alter Text";
    fake::tables[3][kBody2Tag] = "Zweiter Text";
    if (listed) kc::nc_lore_catalog(lore_notes());
}

std::string draws(uint32_t tag, uint32_t language) {
    fake::set_language(language);
    return fake::ui_draws(tag);
}

kc::json lore_read(const char* id = "") {
    size_t len = 0;
    kc::nc_lore_texts_api({id, std::strlen(id)}, nullptr, 0, &len);
    std::vector<char> buf(len + 1);
    if (kc::nc_lore_texts_api({id, std::strlen(id)}, buf.data(), buf.size(), &len) != KILN_OK) return {};
    return kc::json::parse(buf.data(), buf.data() + len);
}

std::string exported_texts() {
    size_t len = 0;
    kc::nc_export_game_texts_api(nullptr, 0, &len);
    std::vector<char> buf(len + 1);
    return kc::nc_export_game_texts_api(buf.data(), buf.size(), &len) == KILN_OK ? std::string(buf.data(), len) : std::string();
}

void live_lore(const Rows& rows) {
    std::lock_guard lock(kc::store_mutex());
    if (kc::nc_live_lore_texts_hook) kc::nc_live_lore_texts_hook(rows);
}

void case_lore_texts() {
    lore_world();
    std::string why;
    check(kc::nc_registry_game_text_reason("lore", &why) == KILN_CAP_REASON_NONE, "lore texts are there on a client with the lookup: " + why);
    const std::string long_body(20000, 'L');
    const Rows rows = {
        {"lore", kNote, kNoteNum, "name", {{"en", "New Title"}, {"de", "Neuer Titel"}}, "lore-mod", "", 14, false},
        {"lore", kNote, kNoteNum, "description", {{"en", long_body}}, "lore-mod", "", 14, false},
        {"lore", kNote2, kNote2Num, "description", {{"de", "Nur Deutsch"}}, "lore-mod", "", 14, false},
        {"lore", "game:lore_ffffffff", 0xffffffffu, "name", {{"en", "Nowhere"}}, "lore-mod", "", 14, false},
    };
    std::map<std::string, std::string> failed;
    submit_and_step(rows, &failed);
    check(failed.size() == 1 && failed.count("lore|game:lore_ffffffff") &&
              failed.begin()->second.find("no such lore note") != std::string::npos,
          "only the note the game does not have is refused: " + (failed.empty() ? std::string("(none)") : failed.begin()->second));
    check(!fake::puts, "no game memory is written for a lore note");
    check(draws(kTitleTag, 1) == "New Title" && draws(kBodyTag, 1) == long_body, "English: the mod's title and 20,000-character body");
    check(draws(kBody2Tag, 1) == "Second Body", "a note the mod gives in German alone keeps the game's text in English");
    check(draws(kTitleTag, 3) == "Neuer Titel" && draws(kBody2Tag, 3) == "Nur Deutsch", "German: the mod's German texts");
    check(draws(kBodyTag, 3) == long_body, "a language the mod does not give shows its English, as with items");

    const auto read = lore_read(kNote);
    check(read.is_object() && read["available"] == true && read["notes"].size() == 1 && read["notes"][0]["title"]["de"] == "Neuer Titel" &&
              read["notes"][0]["titleBy"]["en"] == "lore-mod" && read["notes"][0]["text"]["en"] == long_body &&
              read["notes"][0]["journal"] == true && read["notes"][0]["titleTag"] == kTitleTag,
          "kiln.content reads the note back: texts, who gave them, its place in the journal");
    const auto all = lore_read();
    check(all.is_object() && all["notes"].size() == 2 && all["notes"][1]["title"]["en"] == "New Title",
          "the list has both notes; the one sharing the title tag shows the same title");
    char small[4];
    size_t len = 0;
    check(kc::nc_lore_texts_api({"game:lore_00000000", 18}, small, sizeof small, &len) == KILN_ERR_NOT_FOUND, "an unknown id: not found");

    // a live change goes over GameStart's, per language; taken back, GameStart's shows again
    live_lore({{"lore", kNote, 0, "name", {{"en", "Live Title"}}, "live-mod", "", 0, false}});
    check(draws(kTitleTag, 1) == "Live Title" && draws(kTitleTag, 3) == "Neuer Titel", "a live change shows over the GameStart edit");
    check(lore_read(kNote)["notes"][0]["titleBy"]["en"] == "live-mod", "the read names the live change's mod");
    live_lore({});
    check(draws(kTitleTag, 1) == "New Title", "reverted: the GameStart edit again");
    live_lore({{"lore", kNote2, 0, "description", {{"en", "Live Body"}}, "live-mod", "", 0, false}});
    check(draws(kBody2Tag, 1) == "Live Body" && draws(kBody2Tag, 3) == "Nur Deutsch", "a live change to a second note");
    live_lore({});
    check(draws(kBody2Tag, 1) == "Second Body" && draws(kBody2Tag, 3) == "Nur Deutsch", "reverted: the game's English again");

    // a live text without a language is every player's, also of the languages the start's edit names
    live_lore({{"lore", kNote, 0, "name", {{"*", "For All"}}, "live-mod", "", 0, false}});
    check(draws(kTitleTag, 1) == "For All" && draws(kTitleTag, 3) == "For All", "a live text for every language shows in every language: " +
          draws(kTitleTag, 1) + ", " + draws(kTitleTag, 3));
    live_lore({{"lore", kNote, 0, "name", {{"*", "For All"}}, "live-mod", "", 0, false}, {"lore", kNote, 0, "name", {{"de", "Danach"}}, "third", "", 0, false}});
    check(draws(kTitleTag, 1) == "For All" && draws(kTitleTag, 3) == "Danach", "a later change's language goes over it");
    live_lore({});
    check(draws(kTitleTag, 1) == "New Title" && draws(kTitleTag, 3) == "Neuer Titel", "reverted: the start's languages again");

    // the mod's host goes (switched off, removed, reloaded): the game's own texts
    kc::nc_game_text_owner_gone(14);
    kc::game_texts_sync(KILN_WORLD_CLIENT, kc::g_ws[KILN_WORLD_CLIENT]);
    check(draws(kTitleTag, 1) == "Old Title" && draws(kBodyTag, 1) == "Old Body" && draws(kTitleTag, 3) == "Alter Titel" &&
              draws(kBody2Tag, 3) == "Zweiter Text",
          "owner gone: every language shows the game's own again");
    check(!lore_read(kNote)["notes"][0].contains("title"), "and the read says no mod changes it");
}

void case_lore_joined() {
    lore_world();
    const std::string long_body(20000, 'S');
    const std::string snap = kc::json::array({{"lore", kNote2, "name", {{"en", "Server Title"}, {"de", "Servertitel"}}},
                                              {"lore", kNote, "description", {{"en", long_body}}}})
                                 .dump();
    check(kc::nc_replace_game_texts_api(1, {snap.data(), snap.size()}) == KILN_OK, "a joining client takes the server's lore texts");
    check(draws(kTitleTag, 1) == "Server Title" && draws(kBodyTag, 1) == long_body && !fake::puts,
          "the server's texts show, with no record loaded for them and no memory written");
    check(logged_reason("gives 2 lore notes"), "a title two notes share is said in the log");

    std::map<std::string, std::string> failed;
    submit_and_step({{"lore", kNote, kNoteNum, "name", {{"en", "Mine"}}, "my-mod", "", 0, false}}, &failed);
    check(failed.empty() && draws(kTitleTag, 1) == "Mine" && draws(kTitleTag, 3) == "Servertitel",
          "a player's own mod goes over the server's, language by language");

    // a server on another game build may know a note this game lacks: it costs that text alone, no item name and no other note
    kc::nc_game_text_catalog({{"items|game:ice", {kLvl5, kLvl5Guid}}});
    const std::string more = kc::json::array({{"game:ice", "name", {{"en", "Host Ice"}}},
                                              {"lore", "game:lore_00000000", "name", {{"en", "x"}}},
                                              {"lore", kNote, "description", {{"en", long_body}}}})
                                 .dump();
    check(kc::nc_replace_game_texts_api(1, {more.data(), more.size()}) == KILN_OK && draws(kBodyTag, 1) == long_body,
          "a note this game does not have leaves the server's other notes");
    kc::game_texts_sync(KILN_WORLD_CLIENT, kc::g_ws[KILN_WORLD_CLIENT]);
    check(fake::ui_draws(tag_at(g_lvl5, 0x48)) == "Host Ice", "and its item texts");
    check(logged_reason("no lore note game:lore_00000000"), "the log names the note");
    const std::string twice = R"([["lore","game:lore_1a2b3c4d","name",{"en":"A"}],["lore","game:lore_1a2b3c4d","name",{"en":"B"}]])";
    check(kc::nc_replace_game_texts_api(1, {twice.data(), twice.size()}) != KILN_OK && draws(kBodyTag, 1) == long_body,
          "one title given twice is an invalid snapshot: the last one stays");
    check(kc::nc_replace_game_texts_api(1, {snap.data(), snap.size()}) == KILN_OK, "the server's first texts again");

    KilnWorldEvent stop{sizeof stop, KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, 1, fake::kClientWorld};
    kc::on_world(&stop, nullptr);
    check(draws(kBodyTag, 1) == "Old Body" && draws(kBodyTag, 3) == "Alter Text", "leaving the server drops its texts");
    check(draws(kTitleTag, 1) == "Mine" && draws(kTitleTag, 3) == "Mine",
          "and keeps the player's own: its English now shows in German too, where the server's German did");
}

void case_lore_server() {
    fake::client = false;
    lore_world();
    const std::string long_body(20000, 'B');
    std::map<std::string, std::string> failed;
    submit_and_step({{"lore", kNote, kNoteNum, "description", {{"en", long_body}}, "server-mod", "", 14, true},
                     {"lore", kNote2, kNote2Num, "description", {{"en", "Only here"}}, "local-mod", "", 0, false}},
                    &failed);
    check(failed.empty() && draws(kBodyTag, 1) == "Old Body" && !fake::puts, "a dedicated server keeps the game's lookup and memory");
    const auto wire = exported_texts();
    check(wire.find("\"server-mod\",\"lore\",\"game:lore_1a2b3c4d\",\"description\",{\"en\":\"" + long_body + "\"}") != std::string::npos &&
              wire.find("Only here") == std::string::npos,
          "it sends joining players the server mod's lore text in full, and no other");
    check(lore_read(kNote)["notes"][0]["text"]["en"] == long_body, "the server reads the text back too");

    live_lore({{"lore", kNote2, 0, "name", {{"en", "Live on the server"}}, "server-mod", "", 14, true}});
    check(exported_texts().find("Live on the server") != std::string::npos, "a live change joins what is sent");
    live_lore({});
    check(exported_texts().find("Live on the server") == std::string::npos, "and leaves it on revert");

    kc::nc_game_text_owner_gone(14);
    check(exported_texts() == "[]" && !lore_read(kNote)["notes"][0].contains("text"), "the server mod's host gone: nothing sent, nothing read");
}

void case_lore_unlisted() {
    lore_world(false);
    std::map<std::string, std::string> failed;
    submit_and_step({{"lore", kNote, kNoteNum, "name", {{"en", "x"}}, "lore-mod", "", 0, false}}, &failed);
    check(failed.count("lore|game:lore_1a2b3c4d") && failed.begin()->second.find("registry stage") != std::string::npos,
          "without the notes a lore edit is refused with why: " + (failed.empty() ? std::string("(none)") : failed.begin()->second));
    const auto read = lore_read();
    check(read["available"] == false && read["notes"].empty(), "the read says they are not available");
    kc::nc_game_text_catalog({{"items|game:ice", {kLvl5, kLvl5Guid}}});
    const std::string snap = R"([["game:ice","name",{"en":"Host Ice"}],["lore","game:lore_1a2b3c4d","name",{"en":"x"}]])";
    check(kc::nc_replace_game_texts_api(1, {snap.data(), snap.size()}) == KILN_OK, "a server's texts are taken");
    kc::game_texts_sync(KILN_WORLD_CLIENT, kc::g_ws[KILN_WORLD_CLIENT]);
    check(fake::ui_draws(tag_at(g_lvl5, 0x48)) == "Host Ice" && draws(kTitleTag, 1) == "Old Title" && logged_reason("lore notes cannot be listed"),
          "its item texts show; the log says why its lore texts do not");
}

// A mod asked for the notes before the game's data was up (LoreNotes in OnLoad). The start's edits, handed over a moment later,
// read the data themselves.
void case_lore_asked_too_early() {
    lore_world(false);
    bool up = false;
    int reads = 0;
    kc::nc_lore_source([&](std::vector<kc::LoreNote>* out, std::string* why) {
        ++reads;
        if (!up) return *why = "the game's data is not up", false;
        return *out = lore_notes(), true;
    });
    check(lore_read()["available"] == false && lore_read()["reason"] == "the game's data is not up" && reads == 1,
          "too early: the read says why, and asking each frame does not read the data each frame");
    up = true;
    std::map<std::string, std::string> failed;
    submit_and_step({{"lore", kNote, kNoteNum, "name", {{"en", "New Title"}}, "lore-mod", "", 0, false}}, &failed);
    check(failed.empty() && draws(kTitleTag, 1) == "New Title",
          "the start's edit is taken: " + (failed.empty() ? std::string("ok") : failed.begin()->second));
}

// The game gives one note one tag for its title and its body: both show one text, and the log says so.
void case_lore_one_text() {
    lore_world(false);
    auto notes = lore_notes();
    notes[1].title_tag = notes[1].text_tag = kBody2Tag;
    kc::nc_lore_catalog(notes);
    std::map<std::string, std::string> failed;
    submit_and_step({{"lore", kNote2, kNote2Num, "name", {{"en", "Title"}}, "lore-mod", "", 0, false},
                     {"lore", kNote2, kNote2Num, "description", {{"en", "Body"}}, "lore-mod", "", 0, false}},
                    &failed);
    check(failed.empty() && draws(kBody2Tag, 1) == "Body" && logged_reason("one text for its title and its body"),
          "one tag: the last text shows for both, said in the log");
}

void case_lore_no_hook() {
    lore_world();
    kc::g_text_on = false;
    kc::g_text_off = "needs content.loca: the game's text lookup did not resolve on this build";
    std::string why;
    check(kc::nc_registry_game_text_reason("lore", &why) == KILN_CAP_REASON_SYMBOL_MISSING && why.find("content.loca") != std::string::npos,
          "without the lookup hook the row says why: " + why);
    std::map<std::string, std::string> failed;
    submit_and_step({{"lore", kNote, kNoteNum, "name", {{"en", "x"}}, "lore-mod", "", 0, false}}, &failed);
    check(failed.count("lore|game:lore_1a2b3c4d") != 0, "and the edit is refused");
}

}  // namespace

int main() {
    const std::pair<const char*, void (*)()> cases[] = {
        {"stock perk and buff private slots and mirror", &stock::shared},
        {"conflicting buff mirror", &stock::foreign_mirror},
        {"conflicting buff mirror second slot", &stock::foreign_mirror_second_slot},
        {"uppercase EN without language selector", &stock::uppercase_en_without_lang_selector},
        {"buff mirror changed by another writer", &stock::changed_mirror},
        {"underlying stock buff changed", &stock::changed_source},
        {"detached perk and buff", &stock::detached},
        {"mixed client snapshot", &stock::joined},
        {"server perk and buff exports", &stock::server},
        {"joined item text overlay and withdrawal", &case_join_texts},
        {"server exports only eligible edits", &case_export_texts},
        {"a session refusal cannot poison a new handoff", &case_stale_failure},
        {"a lookup changes a different item", &case_moved_reference},
        {"a published tag loses its item", &case_identity_reuse},
        {"live singleton replaced before stop", &case_stale_registry_undo},
        {"live singleton replaced during lookup", &case_registry_swap},
        {"a failed stop cannot authorize another session", &case_lost_stop},
        {"identity during undo", &case_identity_undo},
        {"identity after the downstream lookup", &case_identity_lookup},
        {"withdrawn during the downstream lookup", &case_new_plan_lookup},
        {"hosted store changes world before client stop", &case_host_takeover},
        {"one refused slot in a pair", &case_slot_failure},
        {"second slot pending", &case_wait_pair},
        {"repeated worlds reuse immutable text", &case_reuse_lookup},
        {"a reserved prompt tag", &case_offer_collision},
        {"a prompt added after publication", &case_prompt_after_item},
        {"language proof", &case_lang_gate},
        {"record lookup, fallback and release", &case_record},
        {"two items share a name tag", &case_shared_tag},
        {"an unchanged set; an empty one", &case_unchanged_and_cleared},
        {"a derived tag already used", &case_collision},
        {"a tag in another language", &case_other_language_collision},
        {"a loading lookup table", &case_wait_for_table},
        {"a new world session", &case_new_session},
        {"the handoff on another thread", &case_other_thread},
        {"a failed join and a new host", &case_join_stop},
        {"guarded tag undo", &case_guarded_undo},
        {"a number reused for a different item", &case_reused_number},
        {"an item the world lacks", &case_missing_item},
        {"perks, buffs and an item without a number", &case_refused},
        {"a dedicated server", &case_server},
        {"a client without the text lookup", &case_no_hook},
        {"a build without the description field", &case_no_field},
        {"unverified identity layout", &case_bad_layout},
        {"lore notes: languages, live changes, read back, owner gone", &case_lore_texts},
        {"lore notes: a joining client", &case_lore_joined},
        {"lore notes: a dedicated server", &case_lore_server},
        {"lore notes: not listed", &case_lore_unlisted},
        {"lore notes: asked for before the data is up", &case_lore_asked_too_early},
        {"lore notes: one tag for title and body", &case_lore_one_text},
        {"lore notes: no text lookup", &case_lore_no_hook},
    };
    std::string failed;
    for (const auto& [name, fn] : cases) {
        std::printf("== %s\n", name);
        std::fflush(stdout);
        const pid_t pid = fork();
        if (pid == 0) {
            fn();
            std::fflush(stdout);
            _exit(failures ? 1 : 0);
        }
        int status = 0;
        waitpid(pid, &status, 0);
        if (WIFSIGNALED(status) || WEXITSTATUS(status) != 0) {
            if (WIFSIGNALED(status)) std::printf("  FAIL the case crashed (signal %d)\n", WTERMSIG(status));
            failed += std::string(failed.empty() ? "" : ", ") + name;
        }
    }
    if (failed.empty()) std::printf("registry-game-text-test: all %zu cases passed\n", std::size(cases));
    else std::printf("registry-game-text-test: FAILED: %s\n", failed.c_str());
    return failed.empty() ? 0 : 1;
}
