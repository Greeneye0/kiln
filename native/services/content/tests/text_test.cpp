// SPDX-License-Identifier: MIT
// kiln.content: the game's own texts (text() / text_info(), the row content.text; since 0.2.0-dev.29.18), on the host:
// newcontent.cpp's loca hook, nc_text and nc_text_info over a fake game lookup (two language tables), a fake LocaPool
// whose language sits at +0xd8, a fake kiln.hooks / kiln.caps / kiln.ui and a settable thread id.
//  - a dedicated server: the row is unavailable (wrong-side) and text() says unavailable
//  - a build without the hook: unavailable, with why
//  - a client before the game looked a text up: pending; text() unavailable, never a crash
//  - the first lookup the game makes: the pool is kept, the row turns available (once)
//  - the main thread (kiln.ui's UI thread in the menu, or the client world's thread): the game's text in the pool's
//    language; a language change applies at the next call (nothing cached); Kiln's own tags answer per language as the
//    UI sees them; an unknown id and id 0 are not found; the English table still loading is unavailable
//  - another thread: wrong thread, and the game's lookup is not called
//  - the text is copied out (a buffer too small says how long it is); text_info names the language
// Since 0.2.0-dev.32.17, text_language() and item_name() (the rows content.text_language and content.item_names) over the
// same fake pool, now with its two slots (the selected language's table and the fallback one's, either missing), a fake
// per-slot search and a fake client-world item registry:
//  - off on a dedicated server, and on a client build where content.loca_tables did not resolve (with why)
//  - the effective language: the selected one while its table is loaded, else the fallback one (EMF's "English" case);
//    any thread; a changed table changes the generation; a pool that does not read as sigdb says is refused
//  - item names from any thread, from the copy the client world's Pre makes (a few hundred items a step): the language
//    shown and the fallback one, Kiln's own names per language, an item without a name, an unknown item, a language
//    change (unavailable until the next copy), the English table still loading, a buffer too small, unknown flags; Kiln's
//    own fallback name while the selected table is missing, a changed text, a stopped world's copy (emf-w2 review)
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
bool client_world_thread = false;  // on_world_thread(KILN_WORLD_CLIENT) for the calling thread
unsigned long ui_thread = 7;       // kiln.ui's screen().ui_thread (0: kiln.ui does not know it)
bool ui_loaded = true;
bool loading = false;              // the game's English table is not loaded yet (error 3)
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

// the client world's item registry: id -> ItemInfo (its name tag's 16 bytes at +0x48, the test's layout)
std::vector<uint32_t> item_ids;
std::vector<std::vector<uint8_t>> item_infos;
void add_item(uint32_t id, const uint8_t* name_guid) {
    std::vector<uint8_t> info(0x100, 0);
    if (name_guid) std::memcpy(info.data() + 0x48, name_guid, 16);
    item_ids.push_back(id);
    item_infos.push_back(std::move(info));
}
alignas(16) uint8_t item_registry[0x40] = {};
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
    if (desc && desc->func_id == kiln::gate::functions::content::locaRecord::kStableId && desc->phase == KILN_GF_PHASE_AFTER) {
        if (refuse_record_after) return KILN_ERR_UNAVAILABLE;
        record_after_fn = fn;
        record_after_user = user;
        record_after_destroy = desc->destroy_user;
        *out = 4;
        return KILN_OK;
    }
    if (desc && desc->destroy_user) desc->destroy_user(user);
    *out = 3;
    return KILN_OK;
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
    } else if (h == 4) {
        if (record_after_destroy) record_after_destroy(record_after_user);
        record_after_fn = nullptr;
        record_after_user = nullptr;
        record_after_destroy = nullptr;
    }
    return KILN_OK;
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
uintptr_t KILN_CALL world(uint32_t) { return 0; }

KilnApi api = [] {
    KilnApi a{};
    a.size = sizeof a;
    a.service = &service;
    a.side = &side;
    a.world = &world;
    a.session = [](KilnSessionInfo*) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    a.on_world_thread = &on_world_thread;
    return a;
}();

const Row* last_row() {
    for (auto it = rows.rbegin(); it != rows.rend(); ++it)
        if (it->name == "content.text") return &*it;
    return nullptr;
}
int row_count(uint32_t state) {
    int n = 0;
    for (const Row& r : rows) n += r.name == "content.text" && r.state == state;
    return n;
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
bool path_exists(const std::string&) {
    return false;
}
const std::string& current_pack_dir() {
    static const std::string none;
    return none;
}
uintptr_t active_world() { return 0; }
uint32_t active_kind() { return KILN_WORLD_CLIENT; }
// Reached from newcontent.cpp's other paths (the clone builder, recipes, loot, the store); never called by these cases.
DropLayout DL;
void boot_late_check() {}
void barber_sync(const std::vector<BarberItem>&) {}
bool build_schema(const char*, const std::vector<std::string>&, Schema*, std::string*) { return false; }
int64_t field_offset(const char*, const char*) { return -1; }
uint32_t type_size(const char*) { return 0; }
bool enum_values(const char* type, std::vector<std::pair<std::string, int64_t>>* out) {
    if (std::string(type) != "keen::LanguageId") return false;
    *out = {{"None", 0}, {"En_Us", 1}, {"En_Gb", 2}, {"De_De", 3}, {"Count", 4}};
    return true;
}
bool self_relative_fields(const char*, std::vector<uint32_t>*, std::string*) { return false; }
bool encode(const Field&, const KilnContentValue&, uint8_t*, std::string*) { return false; }
const Field* Schema::find(const std::string&) const { return nullptr; }
const Entry* Registry::lookup(const std::string&) const { return nullptr; }
Registry& reg(uint32_t) {
    static Registry r;
    return r;
}
void drops_apply_rules(const Entry&) {}
void kitbash(const Schema&, const std::string&, const nlohmann::ordered_json&, const ItemFind&, const std::vector<uintptr_t>&,
             KitbashOut*, uintptr_t) {}
void set_kitbash_mod(const std::string*) {}
// The world callback also links registry startup. These cases never populate the registries. bootpack_test.cpp includes
// this file and uses these stubs too (it must not define them again); neither test runs them (no client world syncs).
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
uint32_t map_count(uintptr_t) { return static_cast<uint32_t>(fake::item_ids.size()); }
bool map_read(uintptr_t, std::vector<uint32_t>* keys, std::vector<uint64_t>* vals) {
    keys->clear();
    vals->clear();
    for (size_t i = 0; i < fake::item_ids.size(); ++i) {
        keys->push_back(fake::item_ids[i]);
        vals->push_back(reinterpret_cast<uint64_t>(fake::item_infos[i].data()));
    }
    return !keys->empty();
}
std::string near_alloc_report() { return "-"; }
std::string read_blob_string(uintptr_t) { return ""; }
uint64_t next_code_seq() { return 1; }
bool store_put(KilnOwner, uint64_t, uint32_t, uint32_t, int32_t, int32_t, uintptr_t, uint8_t, const uint8_t*, const std::string&) {
    return false;
}
bool store_drop(KilnOwner, uintptr_t) { return false; }
bool store_original(uintptr_t, uint8_t, uint8_t*) { return false; }
void store_originals(uintptr_t, size_t, uint8_t*) {}
size_t store_flush(std::string*) { return 0; }
// G6: newcontent's drop copies and item clones follow a replayed package's stand-ins (store.cpp); none here
size_t store_follow_stand_ins(uintptr_t, uintptr_t, uint8_t, const uint32_t*) { return 0; }
bool store_game_original(uintptr_t, uint8_t, uint8_t*) { return false; }
}  // namespace kc

// ============================================================================================= the cases =========
namespace {

int failures = 0;
void check(bool ok, const std::string& what) {
    std::printf("  %s %s\n", ok ? "ok  " : "FAIL", what.c_str());
    if (!ok) ++failures;
}

// What nc_boot does on a client build with the loca hooks (content.loca, content.loca_language).
void client_boot() {
    kiln::gate::functions::bind_from(&fake::api);
    kc::g_loca_lang_off = 0xd8;
    kc::N.loca = true;
    kc::install_loca_hooks(kc::nc_subs());
    kc::g_text_on = kc::N.loca;
    kc::nc_text_boot();
}

KilnResult text(uint32_t id, std::string* out) { return kc::nc_text(id, out); }

std::string api_text(uint32_t id, size_t cap, KilnResult* rc, size_t* len) {
    std::vector<char> buf(cap ? cap : 1);
    *rc = kc::nc_text_api(id, cap ? buf.data() : nullptr, cap, len);
    return cap ? std::string(buf.data()) : std::string();
}

KilnContentTextInfo info() {
    KilnContentTextInfo i{};
    i.size = sizeof i;
    kc::nc_text_info(&i);
    return i;
}

void case_server() {
    fake::client = false;
    kc::nc_text_boot();  // nc_boot left the defaults (no content.loca on a server)
    const fake::Row* r = fake::last_row();
    check(r && r->state == KILN_CAP_UNAVAILABLE && r->reason == KILN_CAP_REASON_WRONG_SIDE,
          "a dedicated server: content.text is unavailable, wrong-side: " + (r ? r->text : std::string("(no row)")));
    std::string s = "x";
    check(text(fake::kManaCost, &s) == KILN_ERR_UNAVAILABLE && s.empty(), "text() answers unavailable, with no text");
    check(info().state == KILN_CAP_UNAVAILABLE && info().reason == KILN_CAP_REASON_WRONG_SIDE, "text_info says the same");
}

void case_no_hook() {
    kc::g_text_reason = KILN_CAP_REASON_SYMBOL_MISSING;  // as nc_boot sets it when content.loca did not resolve
    kc::g_text_off = "needs content.loca: the game's text lookup did not resolve on this build";
    kc::nc_text_boot();
    const fake::Row* r = fake::last_row();
    check(r && r->state == KILN_CAP_UNAVAILABLE && r->reason == KILN_CAP_REASON_SYMBOL_MISSING && r->text.find("content.loca") != std::string::npos,
          "a client build without the lookup: unavailable, symbol-missing, naming content.loca");
    std::string s;
    check(text(fake::kManaCost, &s) == KILN_ERR_UNAVAILABLE, "text() answers unavailable");
}

void case_pending_then_available() {
    client_boot();
    const fake::Row* r = fake::last_row();
    check(r && r->state == KILN_CAP_PENDING && r->reason == KILN_CAP_REASON_SESSION, "a client at boot: pending until the game looks a text up");
    fake::client_world_thread = true;
    std::string s;
    check(text(fake::kManaCost, &s) == KILN_ERR_UNAVAILABLE && fake::lookups == 0, "before that, text() is unavailable and calls nothing");
    check(info().state == KILN_CAP_PENDING, "text_info: pending");
    fake::set_language(1);
    check(fake::ui_draws(fake::kManaCost) == "Mana Cost", "the game's UI draws its own text through the hook");
    check(fake::row_count(KILN_CAP_AVAILABLE) == 1, "the first lookup turns the row available");
    fake::ui_draws(fake::kRadius);
    check(fake::row_count(KILN_CAP_AVAILABLE) == 1, "once: later lookups report nothing");
    check(info().state == KILN_CAP_AVAILABLE, "text_info: available");
}

void case_texts() {
    KilnResult rc;
    client_boot();
    fake::set_language(1);
    fake::ui_draws(fake::kManaCost);
    // the menu: no client world steps; kiln.ui knows the UI thread
    host_thread_id = 7;
    std::string s;
    rc = text(fake::kManaCost, &s);
    check(rc == KILN_OK && s == "Mana Cost", "the main thread (kiln.ui's UI thread): \"" + s + "\"");
    fake::set_language(3);
    rc = text(fake::kManaCost, &s);
    check(rc == KILN_OK && s == "Manakosten", "the language changed: the next call is German, nothing cached: \"" + s + "\"");
    rc = text(fake::kRadius, &s);
    check(rc == KILN_OK && s == "Radius", "a tag German lacks: the game's own English fallback");
    const KilnContentTextInfo i = info();
    check(i.language == 3 && std::string(i.language_key) == "de-de", "text_info names the language: " + std::string(i.language_key));
    check(text(0x12345678, &s) == KILN_ERR_NOT_FOUND && s.empty(), "an id no table has: not found");
    check(text(0, &s) == KILN_ERR_NOT_FOUND, "id 0: not found");
    // Kiln's own tag (a new item's name), per language, as the UI sees it
    const uint32_t tag = 0x0badcafe;
    kc::set_texts(tag, kc::TextSet{{"en", "Frost Edge"}, {"de", "Frostklinge"}});
    rc = text(tag, &s);
    check(rc == KILN_OK && s == "Frostklinge", "Kiln's own tag in German: \"" + s + "\"");
    check(fake::ui_draws(tag) == s, "the same text the game's UI gets for it");
    fake::set_language(1);
    rc = text(tag, &s);
    check(rc == KILN_OK && s == "Frost Edge", "and in English after a switch: \"" + s + "\"");
    // another thread: refused before the game is asked
    const int before = fake::lookups;
    host_thread_id = 9;
    check(text(fake::kManaCost, &s) == KILN_ERR_WRONG_THREAD && fake::lookups == before, "another thread: wrong thread, the game's lookup is not called");
    host_thread_id = 7;
    fake::loading = true;
    check(text(fake::kManaCost, &s) == KILN_ERR_UNAVAILABLE, "the English table still loading: unavailable");
    fake::loading = false;
}

void check_offer_hook_failure() {
    client_boot();
    fake::set_language(1);
    host_thread_id = fake::ui_thread;
    kc::set_text(0x1234, "A definition");
    check(fake::ui_draws(0x1234) == "A definition" && kc::g_text_on, "a refused offer hook leaves normal texts available");
    std::string out;
    check(text(fake::kManaCost, &out) == KILN_OK && out == "Mana Cost", "normal game lookup still works");
    check(!fake::loca_after_fn && !fake::record_after_fn && kc::nc_offer_texts_api({"[]", 2}) == KILN_ERR_UNAVAILABLE,
          "a partial offer hook pair cannot accept snapshots");
    check(kc::nc_offer_texts_api({nullptr, 0}) == KILN_ERR_UNAVAILABLE,
          "a partial offer hook pair cannot advertise offer text support");
}

void case_offer_world_stop() {
    client_boot();
    fake::set_language(1);
    const std::string label = "Trade";
    const auto tag = kc::offer_text_id(label);
    const auto rows = nlohmann::json::array({{{"id", tag}, {"text", label}}}).dump();
    kc::set_text(0x1234, "A definition");
    kc::reset_ws(KILN_WORLD_CLIENT, fake::kClientWorld, 1);
    check(kc::nc_offer_texts_api({rows.data(), rows.size()}) == KILN_OK, "installed prompt in a joined world");
    const auto* held = kc::offer_text_for(tag);
    check(kc::nc_offer_texts_api({nullptr, 0}) == KILN_OK && held && kc::offer_text_for(tag) == held,
          "probing offer readiness preserves the installed prompt");
    check(kc::nc_offer_texts_api({nullptr, 1}) == KILN_ERR_INVALID_ARGUMENT &&
          kc::nc_offer_texts_api({"", 0}) == KILN_ERR_INVALID_ARGUMENT, "only a null, empty slice is a probe");
    KilnWorldEvent stop{sizeof stop, KILN_WORLD_STOPPING, KILN_WORLD_PREDICTION, 1, 0x8000};
    kc::on_world(&stop, nullptr);
    check(fake::ui_draws(tag) == label, "prediction teardown preserves the client prompt");
    // nc_boot registers on_world before content.cpp registers the callback that runs world_reset.
    stop.kind = KILN_WORLD_CLIENT;
    stop.world = fake::kClientWorld;
    kc::on_world(&stop, nullptr);
    kc::nc_world_stopping(stop.world);
    check(!kc::offer_text_for(tag) && fake::ui_draws(tag).empty(), "world stop removes the old prompt");
    check(held && std::string(held->p, held->n) == label && fake::ui_draws(0x1234) == "A definition",
          "world stop keeps returned views and ordinary definitions");
    check(kc::nc_offer_texts_api({rows.data(), rows.size()}) == KILN_OK, "host can reuse the same prompt");
    stop.kind = KILN_WORLD_SERVER;
    stop.world = 0x9000;
    kc::on_world(&stop, nullptr);
    check(!kc::offer_text_for(tag), "a hosted server stopping before its registries are ready also expires the prompt");
    check(kc::nc_offer_texts_api({rows.data(), rows.size()}) == KILN_OK, "a new host can publish");
    const KilnWorldEvent replacement{sizeof replacement, KILN_WORLD_STARTED, KILN_WORLD_SERVER, 3, 0xa000};
    kc::on_world(&replacement, nullptr);
    check(!kc::offer_text_for(tag), "a replacement world cannot inherit a prompt when the destroy event was missed");
}

void case_offer_texts() {
    client_boot();
    fake::set_language(1);
    fake::ui_draws(fake::kManaCost);
    host_thread_id = 7;
    const std::string label = "Inspect the saddle";
    const auto tag = kc::offer_text_id(label);
    auto apply = [](const std::string& json) { return kc::nc_offer_texts_api({json.data(), json.size()}); };
    auto rows = nlohmann::json::array({{{"id", tag}, {"text", label}}});
    check(apply(rows.dump()) == KILN_OK, "custom prompt snapshot installed");
    const auto* held = kc::offer_text_for(tag);
    check(held && fake::ui_draws(tag) == label, "the native lookup hook answers the custom tag");
    fake::tables[1][tag] = "Game text";
    check(fake::ui_draws(tag) == "Game text", "a game text takes precedence over an offer");
    fake::tables[1].erase(tag);
    fake::loading = true;
    check(fake::ui_draws(tag).empty(), "a loading table is not a missing tag");
    fake::loading = false;
    auto record = [&](uint8_t error, uint32_t flags) {
        kc::LocaRecResult result{};
        result.error = error;
        KilnCallFrame frame{};
        frame.rax = frame.gpr[0] = reinterpret_cast<uint64_t>(&result);
        frame.gpr[1] = reinterpret_cast<uint64_t>(fake::pool);
        frame.gpr[2] = tag;
        KilnGameFuncCall call{};
        call.size = sizeof call;
        call.flags = flags;
        call.func_id = kiln::gate::functions::content::locaRecord::kStableId;
        call.frame = &frame;
        if (fake::record_after_fn) fake::record_after_fn(&call, fake::record_after_user);
        return result;
    };
    const auto missing = record(0x1f, 0);
    check(held && missing.error == 0 && missing.rec == held->rec, "a missing game record gets the offer record");
    check(!record(0, 0).rec && !record(3, 0).rec && !record(0x1f, KILN_GF_CALL_CANCELLED).rec &&
          !record(0x1f, KILN_GF_CALL_UNWINDING).rec, "successful, loading, cancelled and unwinding calls keep their result");
    std::string text_out;
    check(text(tag, &text_out) == KILN_OK && text_out == label, "content text lookup sees the same prompt");
    auto invalid = rows;
    invalid[0]["text"] = "another meaning";
    check(apply(invalid.dump()) == KILN_ERR_INVALID_ARGUMENT && kc::offer_text_for(tag) == held,
          "a mismatched hash leaves the active snapshot intact");
    kc::set_text(tag, "definition owns this tag");
    check(fake::ui_draws(tag) == "definition owns this tag", "the existing definition has precedence");
    check(apply("[]") == KILN_OK && !kc::offer_text_for(tag) && held && std::string(held->p, held->n) == label,
          "removal hides the tag and a view returned to the game remains valid");
    host_thread_id = 9; // A hosted world's simulation can publish from a different thread.
    check(apply(rows.dump()) == KILN_OK && kc::offer_text_for(tag) == held, "replay from the server thread reuses the same view");
}

void case_client_world_thread() {
    KilnResult rc;
    fake::ui_loaded = false;  // no kiln.ui: the client world's thread is the main thread
    client_boot();
    fake::ui_draws(fake::kManaCost);
    host_thread_id = 11;
    std::string s;
    check(text(fake::kManaCost, &s) == KILN_ERR_WRONG_THREAD, "no kiln.ui and no client world: no thread is known to be the main one");
    fake::client_world_thread = true;
    fake::set_language(1);
    rc = text(fake::kManaCost, &s);
    check(rc == KILN_OK && s == "Mana Cost", "the client world's thread is the main thread");
    fake::client_world_thread = false;
    host_thread_id = 12;
    check(text(fake::kManaCost, &s) == KILN_ERR_WRONG_THREAD, "once known, only that thread");
}

void case_copy_out() {
    client_boot();
    fake::set_language(1);
    fake::ui_draws(fake::kManaCost);
    host_thread_id = 7;
    KilnResult rc;
    size_t len = 0;
    std::string s = api_text(fake::kManaCost, 64, &rc, &len);
    check(rc == KILN_OK && s == "Mana Cost" && len == 9, "the table's text(): copied out, NUL-terminated");
    s = api_text(fake::kManaCost, 5, &rc, &len);
    check(rc == KILN_ERR_BUFFER_TOO_SMALL && len == 9 && s == "Mana", "a buffer too small: cut, and the whole length");
    api_text(fake::kManaCost, 0, &rc, &len);
    check(rc == KILN_ERR_BUFFER_TOO_SMALL && len == 9, "no buffer: the length only");
    KilnContentTextInfo i{};
    i.size = 8;
    check(kc::nc_text_info_api(&i) == KILN_ERR_INVALID_ARGUMENT, "text_info with a short struct: invalid argument");
}

// ---- text_language() and item_name() (since 0.2.0-dev.32.17) ----

// nc_boot on a client build where content.loca_tables resolved too.
void client_boot_tables() {
    kc::LT.language = fake::kLang;
    kc::LT.fallback_language = fake::kFallbackLang;
    kc::LT.selected_slot = fake::kSelectedSlot;
    kc::LT.fallback_slot = fake::kFallbackSlot;
    kc::LT.slot_table = fake::kSlotTable;
    kc::LT.has_slot_find = true;
    kc::LT.on = true;
    client_boot();
}

KilnContentTextLanguage language() {
    KilnContentTextLanguage l{};
    l.size = sizeof l;
    check(kc::nc_text_language_api(&l) == KILN_OK, "text_language() answers");
    return l;
}

const fake::Row* row(const char* name) {
    for (auto it = fake::rows.rbegin(); it != fake::rows.rend(); ++it)
        if (it->name == name) return &*it;
    return nullptr;
}

std::string name_of(uint32_t item, uint32_t flags, KilnResult* rc, size_t cap = 64, size_t* len_out = nullptr) {
    std::vector<char> buf(cap ? cap : 1, 'x');
    size_t len = 99;
    *rc = kc::nc_item_name_api(item, flags, cap ? buf.data() : nullptr, cap, &len);
    if (len_out) *len_out = len;
    return cap ? std::string(buf.data()) : std::string();
}

// The client world with its item registry, as sync_world leaves it.
void client_world() {
    kc::E.items_loading = 0x10;
    kc::E.items_started = 0x11;
    fake::item_registry[0x10] = 0;  // loaded
    fake::item_registry[0x11] = 1;  // started
    kc::g_ws[KILN_WORLD_CLIENT].world = fake::kClientWorld;
    kc::g_ws[KILN_WORLD_CLIENT].ireg = reinterpret_cast<uintptr_t>(fake::item_registry);
}

// GUIDs whose FNV-1a-32 the fake tables do not know: their tags are made into fake texts below
const uint8_t kSwordGuid[16] = {1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16};
const uint8_t kNewGuid[16] = {9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9};

void case_language_server() {
    fake::client = false;
    kc::nc_text_boot();
    const KilnContentTextLanguage l = language();
    check(l.state == KILN_CAP_UNAVAILABLE && l.reason == KILN_CAP_REASON_WRONG_SIDE && l.effective == 0,
          std::string("a dedicated server: text_language is unavailable, wrong-side: ") + l.detail);
    const fake::Row* r = row("content.text_language");
    const fake::Row* n = row("content.item_names");
    check(r && r->state == KILN_CAP_UNAVAILABLE && n && n->state == KILN_CAP_UNAVAILABLE && n->reason == KILN_CAP_REASON_WRONG_SIDE,
          "both rows say so at boot");
    KilnResult rc;
    name_of(10, 0, &rc);
    check(rc == KILN_ERR_UNAVAILABLE, "item_name() answers unavailable");
}

void case_language_no_tables() {
    client_boot();  // content.loca resolved, content.loca_tables did not
    fake::set_language(3);
    fake::ui_draws(fake::kManaCost);
    const KilnContentTextLanguage l = language();
    check(l.state == KILN_CAP_UNAVAILABLE && l.reason == KILN_CAP_REASON_SYMBOL_MISSING &&
              std::string(l.detail).find("content.loca_tables") != std::string::npos,
          std::string("without content.loca_tables: unavailable, naming it: ") + l.detail);
    const fake::Row* r = row("content.item_names");
    check(r && r->state == KILN_CAP_UNAVAILABLE && r->reason == KILN_CAP_REASON_SYMBOL_MISSING, "content.item_names: unavailable too");
}

void case_language() {
    client_boot_tables();
    host_thread_id = 9;  // not the main thread: text_language() is any thread
    KilnContentTextLanguage l = language();
    check(l.state == KILN_CAP_PENDING && l.effective == 0, "before the game's first text lookup: pending, no language");
    fake::set_language(3);
    fake::ui_draws(fake::kManaCost);
    const fake::Row* r = row("content.text_language");
    check(r && r->state == KILN_CAP_AVAILABLE, "the first lookup turns content.text_language available");
    l = language();
    check(l.state == KILN_CAP_AVAILABLE && l.selected == 3 && l.effective == 3 && l.fallback == 1 &&
              std::string(l.selected_key) == "de-de" && std::string(l.effective_key) == "de-de" && std::string(l.fallback_key) == "en-us",
          "German with its table: selected and effective de-de, fallback en-us");
    check(l.flags == (KILN_CONTENT_TEXT_SELECTED_LOADED | KILN_CONTENT_TEXT_FALLBACK_LOADED), "both tables loaded");
    const uint64_t g = l.generation;
    check(g != 0 && language().generation == g, "a generation, the same while nothing changes");
    fake::set_table(fake::kSelectedSlot, false);  // a language the game has no texts for
    l = language();
    check(l.selected == 3 && l.effective == 1 && std::string(l.effective_key) == "en-us" && l.flags == KILN_CONTENT_TEXT_FALLBACK_LOADED,
          "the selected language without a table: its texts come in the fallback language (effective en-us)");
    check(l.generation != g, "and the generation changed");
    std::string s;
    host_thread_id = 7;
    check(text(fake::kManaCost, &s) == KILN_OK && s == "Mana Cost", "the game's own lookup agrees: English");
    host_thread_id = 9;
    uint32_t bad = 77;  // not a keen::LanguageId (the fake reflection has 0..3)
    std::memcpy(fake::pool + fake::kLang, &bad, 4);
    l = language();
    check(l.state == KILN_CAP_UNAVAILABLE && l.reason == KILN_CAP_REASON_FAULTED && l.effective == 0,
          std::string("a pool that does not read as sigdb says: refused, nothing guessed: ") + l.detail);
    KilnContentTextLanguage small{};
    small.size = 16;
    check(kc::nc_text_language_api(&small) == KILN_ERR_INVALID_ARGUMENT && kc::nc_text_language_api(nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "a short struct or none: invalid argument");
}

void case_item_names() {
    client_boot_tables();
    fake::set_language(3);
    fake::ui_draws(fake::kManaCost);
    // the sword's name tag is the fake tables' "Mana Cost" entry in both languages; another item has no name tag; Kiln's own
    // item has Kiln's texts; then enough nameless items that the copy takes more than one step
    const uint32_t sword_tag = kc::fnv1a(kSwordGuid, 16), new_tag = kc::fnv1a(kNewGuid, 16);
    fake::tables[1][sword_tag] = "Iron Sword";
    fake::tables[3][sword_tag] = "Eisenschwert";
    kc::set_texts(new_tag, kc::TextSet{{"en", "Frost Edge"}, {"de", "Frostklinge"}});
    fake::add_item(10, kSwordGuid);
    fake::add_item(11, nullptr);
    fake::add_item(12, kNewGuid);
    for (uint32_t i = 0; i < 1100; ++i) fake::add_item(1000 + i, nullptr);
    KilnResult rc;
    host_thread_id = 9;  // a server world's thread, say: any thread
    name_of(10, 0, &rc);
    check(rc == KILN_ERR_UNAVAILABLE, "before the client world: unavailable");
    const fake::Row* r = row("content.item_names");
    check(r && r->state == KILN_CAP_PENDING, "content.item_names: pending at boot");
    client_world();
    int steps = 0;
    for (; steps < 10; ++steps) {
        kc::item_names_step(fake::kClientWorld);
        if (language().flags & KILN_CONTENT_TEXT_ITEM_NAMES) break;
    }
    check(steps >= 2 && steps < 10, "the copy takes a few client-world steps (" + std::to_string(steps + 1) + ")");
    r = row("content.item_names");
    check(r && r->state == KILN_CAP_AVAILABLE, "then content.item_names is available");
    check(language().items == 2, "two items have a name");
    std::string s = name_of(10, 0, &rc);
    check(rc == KILN_OK && s == "Eisenschwert", "any thread: the name in the language shown: \"" + s + "\"");
    s = name_of(10, KILN_CONTENT_ITEM_NAME_FALLBACK, &rc);
    check(rc == KILN_OK && s == "Iron Sword", "and in the fallback language (the game's per-slot search): \"" + s + "\"");
    s = name_of(12, 0, &rc);
    check(rc == KILN_OK && s == "Frostklinge", "Kiln's own item, in German: \"" + s + "\"");
    s = name_of(12, KILN_CONTENT_ITEM_NAME_FALLBACK, &rc);
    check(rc == KILN_OK && s == "Frost Edge", "and in English: \"" + s + "\"");
    name_of(11, 0, &rc);
    check(rc == KILN_ERR_NOT_FOUND, "an item without a name tag: not found");
    name_of(4242, 0, &rc);
    check(rc == KILN_ERR_NOT_FOUND, "an item the registry does not have: not found");
    size_t len = 0;
    s = name_of(10, 0, &rc, 5, &len);
    check(rc == KILN_ERR_BUFFER_TOO_SMALL && len == 12 && s == "Eise", "a buffer too small: cut, and the whole length");
    name_of(10, 0, &rc, 0, &len);
    check(rc == KILN_ERR_BUFFER_TOO_SMALL && len == 12, "no buffer: the length only");
    name_of(10, 8, &rc);
    check(rc == KILN_ERR_INVALID_ARGUMENT, "unknown flags: invalid argument");
    // the player switches to English: the German copy is not answered, the next step makes the English one
    fake::set_language(1);
    name_of(10, 0, &rc);
    check(rc == KILN_ERR_UNAVAILABLE && !(language().flags & KILN_CONTENT_TEXT_ITEM_NAMES), "a language change: unavailable until the copy is made again");
    const int finds = fake::slot_finds;
    for (int i = 0; i < 10 && !(language().flags & KILN_CONTENT_TEXT_ITEM_NAMES); ++i) kc::item_names_step(fake::kClientWorld);
    s = name_of(10, 0, &rc);
    check(rc == KILN_OK && s == "Iron Sword", "then English: \"" + s + "\"");
    s = name_of(10, KILN_CONTENT_ITEM_NAME_FALLBACK, &rc);
    check(rc == KILN_OK && s == "Iron Sword" && fake::slot_finds == finds, "English shown: the fallback name is the same text, no second search");
    // German without its table: the game shows English, and so does item_name
    fake::set_language(3);
    fake::set_table(fake::kSelectedSlot, false);
    for (int i = 0; i < 10 && !(language().flags & KILN_CONTENT_TEXT_ITEM_NAMES); ++i) kc::item_names_step(fake::kClientWorld);
    s = name_of(10, 0, &rc);
    check(rc == KILN_OK && s == "Iron Sword", "the selected language without a table: the fallback language's name: \"" + s + "\"");
    // Kiln's own texts still follow the selected language there (the loca hook answers in the pool's language), so the
    // fallback name is the fallback language's own, not the shown one (since the emf-w2 review)
    s = name_of(12, 0, &rc);
    check(rc == KILN_OK && s == "Frostklinge", "Kiln's own item without the German table: shown as the hook answers: \"" + s + "\"");
    s = name_of(12, KILN_CONTENT_ITEM_NAME_FALLBACK, &rc);
    check(rc == KILN_OK && s == "Frost Edge", "and its fallback name is English: \"" + s + "\"");
    // the English table still loading: no copy is made from a half-loaded pool
    fake::set_table(fake::kSelectedSlot, true);
    fake::loading = true;
    for (int i = 0; i < 5; ++i) kc::item_names_step(fake::kClientWorld);
    name_of(10, 0, &rc);
    check(rc == KILN_ERR_UNAVAILABLE, "the game's table still loading: unavailable, no copy made");
    fake::loading = false;
    for (int i = 0; i < 10 && !(language().flags & KILN_CONTENT_TEXT_ITEM_NAMES); ++i) kc::item_names_step(fake::kClientWorld);
    s = name_of(10, 0, &rc);
    check(rc == KILN_OK && s == "Eisenschwert", "loaded: German again: \"" + s + "\"");
    // another client world (a new session): the old copy is not answered
    kc::g_ws[KILN_WORLD_CLIENT].world = fake::kClientWorld + 0x100;
    kc::item_names_step(fake::kClientWorld + 0x100);
    name_of(10, 0, &rc);
    check(rc == KILN_ERR_UNAVAILABLE, "a new client world: the last world's copy is not answered while its own is made");
    for (int i = 0; i < 10 && !(language().flags & KILN_CONTENT_TEXT_ITEM_NAMES); ++i) kc::item_names_step(fake::kClientWorld + 0x100);
    s = name_of(10, 0, &rc);
    check(rc == KILN_OK && s == "Eisenschwert", "then from its own");
    // a tag's text changes with no definition change (a data pack, a boot text): the copy is made again, and the old one
    // answers meanwhile
    kc::set_texts(new_tag, kc::TextSet{{"en", "Frost Edge"}, {"de", "Frostklinge II"}});
    s = name_of(12, 0, &rc);
    check(rc == KILN_OK && s == "Frostklinge", "a changed text: the last copy answers while the next is made: \"" + s + "\"");
    for (int i = 0; i < 10; ++i) kc::item_names_step(fake::kClientWorld + 0x100);
    s = name_of(12, 0, &rc);
    check(rc == KILN_OK && s == "Frostklinge II", "then the changed text: \"" + s + "\"");
    // the client world stops and the next one gets the same address (another session): the stopped world's copy is never
    // answered for it
    kc::item_names_world_stops(fake::kClientWorld + 0x100);
    name_of(10, 0, &rc);
    check(rc == KILN_ERR_UNAVAILABLE, "the client world stopped: unavailable");
    kc::g_ws[KILN_WORLD_CLIENT].session += 1;
    kc::item_names_step(fake::kClientWorld + 0x100);
    name_of(10, 0, &rc);
    check(rc == KILN_ERR_UNAVAILABLE, "a new client world at the same address: not answered from the stopped world's copy");
    for (int i = 0; i < 10 && !(language().flags & KILN_CONTENT_TEXT_ITEM_NAMES); ++i) kc::item_names_step(fake::kClientWorld + 0x100);
    s = name_of(10, 0, &rc);
    check(rc == KILN_OK && s == "Eisenschwert", "then from its own copy: \"" + s + "\"");
}

}  // namespace

// Kiln's own text lookups (text, text_info, item names) go downstream of its Before, as the old hook's original did: a
// subscriber above Kiln's never sees them.
void case_own_lookups_downstream() {
    client_boot();
    fake::set_language(1);
    fake::ui_draws(fake::kManaCost);
    host_thread_id = 7;
    const int full = fake::full_calls, down = fake::downstream_calls;
    std::string s;
    const KilnResult rc = text(fake::kManaCost, &s);
    check(rc == KILN_OK && s == "Mana Cost", "Kiln's lookup answers the game's text: \"" + s + "\"");
    check(fake::full_calls == full && fake::downstream_calls > down,
          "Kiln's lookups run downstream of its own link (call_downstream below 0), not through the whole chain");
}

// ---- a Kiln tag named in some languages only, and own_text (0.2.0-dev.32.37, lane G review) ----
// A registry add named in German alone has a name tag of its own that stands in for its like item's tag (set_text_fallback, made at
// the clone's build): the other languages show the like item's text, not none. own_text answers Kiln's own texts alone, and names
// the stand-in when it has none in that language.
std::string own(uint32_t tag, const char* language, KilnResult* rc, uint32_t* instead) {
    char buf[64] = {};
    size_t len = 0;
    *rc = kc::nc_own_text_api(tag, KilnStr{language, std::strlen(language)}, buf, sizeof buf, &len, instead);
    return *rc == KILN_OK ? std::string(buf, len) : std::string();
}

void case_stand_in() {
    client_boot();
    fake::set_language(1);
    fake::ui_draws(fake::kManaCost);
    host_thread_id = 7;
    const uint32_t tag = 0x0badf00d;
    kc::set_texts(tag, kc::TextSet{{"de", "Frostlanze"}});
    check(fake::ui_draws(tag).empty(), "before a stand-in: English shows none (the game has no text for Kiln's tag)");
    kc::set_text_fallback(tag, fake::kManaCost);
    check(fake::ui_draws(tag) == "Mana Cost", "English: the text of the tag it stands in for (its like item's): " + fake::ui_draws(tag));
    std::string s;
    check(text(tag, &s) == KILN_OK && s == "Mana Cost", "and text() the same: \"" + s + "\"");
    fake::set_language(3);
    check(fake::ui_draws(tag) == "Frostlanze", "German: its own text");
    check(text(tag, &s) == KILN_OK && s == "Frostlanze", "and text() the same");
    // own_text: Kiln's own alone, by key; none in a language names the stand-in
    KilnResult rc;
    uint32_t instead = 7;
    check(own(tag, "de-DE", &rc, &instead) == "Frostlanze" && rc == KILN_OK && instead == 0, "own_text de-DE: its own, no stand-in");
    check(own(tag, "de", &rc, &instead) == "Frostlanze" && rc == KILN_OK, "own_text de: the same");
    own(tag, "en", &rc, &instead);
    check(rc == KILN_ERR_NOT_FOUND && instead == fake::kManaCost, "own_text en: not found, and the tag it stands in for");
    own(tag, "", &rc, &instead);
    check(rc == KILN_ERR_NOT_FOUND && instead == fake::kManaCost, "own_text with no language (en, then every language's): the same");
    own(fake::kManaCost, "en", &rc, &instead);
    check(rc == KILN_ERR_NOT_FOUND && instead == 0, "own_text of the game's tag: not found, no stand-in");
    own(tag, "e n", &rc, &instead);
    check(rc == KILN_ERR_INVALID_ARGUMENT, "own_text: a language that is no key is refused");
    check(kc::nc_own_text_api(tag, KilnStr{"de", 2}, nullptr, 0, nullptr, nullptr) == KILN_ERR_BUFFER_TOO_SMALL, "own_text: no buffer and no stand-in out: the length only");
    const uint32_t every = 0x0badf00e;
    kc::set_texts(every, kc::TextSet{{"*", "Lance"}, {"fr", "Lance de givre"}});
    kc::set_text_fallback(every, fake::kManaCost);
    check(own(every, "pt-br", &rc, &instead) == "Lance" && instead == 0, "a tag with an every-language text never falls back: " + own(every, "pt-br", &rc, &instead));
    check(own(every, "*", &rc, &instead) == "Lance", "own_text *: the every-language text");
    fake::set_language(1);
    check(fake::ui_draws(every) == "Lance", "and the UI shows it in English");
    // a chain (a copy of a copy) is followed; a loop is not followed for ever; a tag standing in for itself is none
    const uint32_t copy = 0x0badf00f;
    kc::set_texts(copy, kc::TextSet{{"fr", "Copie"}});
    kc::set_text_fallback(copy, tag);
    check(fake::ui_draws(copy) == "Mana Cost", "a copy's tag in English: its like's stand-in, followed");
    fake::set_language(3);
    check(fake::ui_draws(copy) == "Frostlanze", "in German: its like's own text");
    kc::set_texts(0x1001, kc::TextSet{{"fr", "Un"}});
    kc::set_texts(0x1002, kc::TextSet{{"fr", "Deux"}});
    kc::set_text_fallback(0x1001, 0x1002);
    kc::set_text_fallback(0x1002, 0x1001);
    check(fake::ui_draws(0x1001).empty(), "a loop ends (the game is asked, and has none)");
    kc::set_text_fallback(0x1003, 0x1003);
    check(kc::text_fallback(0x1003) == 0, "a tag standing in for itself is none");
    kc::set_text_fallback(tag, 0);
    check(kc::text_fallback(tag) == 0, "and 0 takes a stand-in away");
}

int main() {
    const std::pair<const char*, void (*)()> cases[] = {
        {"dedicated server", &case_server},
        {"client build without the lookup", &case_no_hook},
        {"pending, then available", &case_pending_then_available},
        {"texts on the main thread", &case_texts},
        {"the client world's thread", &case_client_world_thread},
        {"partial offer lookup failure", [] { fake::refuse_lookup_after = true; check_offer_hook_failure(); }},
        {"partial offer record failure", [] { fake::refuse_record_after = true; check_offer_hook_failure(); }},
        {"offer world stop", &case_offer_world_stop},
        {"custom offer text snapshots", &case_offer_texts},
        {"copied out", &case_copy_out},
        {"text_language on a dedicated server", &case_language_server},
        {"text_language without content.loca_tables", &case_language_no_tables},
        {"text_language", &case_language},
        {"item names", &case_item_names},
        {"Kiln's own lookups go downstream", &case_own_lookups_downstream},
        {"a tag in some languages only stands in for its base's; own_text", &case_stand_in},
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
    if (failed.empty()) std::printf("text-test: all %zu cases passed\n", std::size(cases));
    else std::printf("text-test: FAILED: %s\n", failed.c_str());
    return failed.empty() ? 0 : 1;
}
