// SPDX-License-Identifier: MIT
// kiln.content, host test: field edits of a resource composed with the data rules (resource_rules.cpp, the table
// kiln.internal.resource_rules). Compiles the real store.cpp and resource_rules.cpp over real memory: one arena whose blocks have
// exact sizes, with poisoned gaps between them under AddressSanitizer. Made up here: kiln.assets (a new block per put, never freed,
// the newest put served), the type graph (bootstruct_test.cpp's way), a world's start and end (content.cpp's order: the registries
// listed, rr::world_begin, the packs; world_reset: rr::world_end before store_reset) and data rules (layers in the store, as packs
// put them: "x2" evaluated over the value below, a list made longer in near memory with its header as a layer).
// Kiln.Api's Overrides is modelled by Edits below: with the table (the default), or with -DRR_TODAY as it was before this lane
// (part A: the served bytes copied once with their lists, the edits put over them as an override). resource_rules_test.sh builds
// both; the RR_TODAY build is the red run of the cases a player can notice (PART-B-DESIGN.md).
#include <windows.h>
#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <functional>
#include <map>
#include <set>
#include <stdexcept>
#include <string>
#include <thread>
#include <vector>
#include "../code_frontend.h"
#include "../content.h"
#include "../store.cpp"
#include "../resource_rules.cpp"

#if defined(__SANITIZE_ADDRESS__)
#include <sanitizer/asan_interface.h>
#define RR_POISON(p, n) ASAN_POISON_MEMORY_REGION(p, n)
#define RR_UNPOISON(p, n) ASAN_UNPOISON_MEMORY_REGION(p, n)
#else
#define RR_POISON(p, n) ((void)(p), (void)(n))
#define RR_UNPOISON(p, n) ((void)(p), (void)(n))
#endif

// ============================================================================================= memory ============
namespace {
alignas(64) uint8_t g_arena[8u << 20];
size_t g_used = 0;
std::map<uintptr_t, size_t> g_blocks;  // every block handed out: start -> size (none is freed)
std::set<uintptr_t> g_unreadable;      // blocks rd() refuses (memory that is not there for a read)

uint8_t* alloc(size_t n) {
    static const bool poisoned = (RR_POISON(g_arena, sizeof g_arena), true);
    (void)poisoned;
    g_used = (g_used + 48 + 15) & ~size_t(15);  // a poisoned gap before every block
    if (g_used + n > sizeof g_arena) throw std::runtime_error("the test arena is full");
    uint8_t* p = g_arena + g_used;
    g_used += n;
    RR_UNPOISON(p, n);
    std::memset(p, 0, n);
    g_blocks[reinterpret_cast<uintptr_t>(p)] = n;
    return p;
}

// [a, a + n) lies in one block
bool there(uintptr_t a, size_t n) {
    auto it = g_blocks.upper_bound(a);
    if (it == g_blocks.begin()) return false;
    --it;
    return a >= it->first && a + n <= it->first + it->second;
}
uintptr_t block_of(uintptr_t a) {
    auto it = g_blocks.upper_bound(a);
    return it == g_blocks.begin() ? 0 : std::prev(it)->first;
}
}  // namespace

// ============================================================================================= fakes =============
namespace kc {
const KilnApi* g_api = nullptr;
Engine E;
namespace {
Registry g_items;
std::vector<std::string> g_log;
size_t g_writes = 0;  // bytes written by write_batch (rules, in-place compositions, edits in place)
std::set<uintptr_t> g_refused;  // addresses write_batch does not write (the game's memory does not take it)
std::function<void(uintptr_t)> g_before_read;  // test seam: hook before rd() copies memory
}  // namespace
void logf(int, const char* fmt, ...) {
    char b[2048];
    va_list a;
    va_start(a, fmt);
    std::vsnprintf(b, sizeof b, fmt, a);
    va_end(a);
    g_log.emplace_back(b);
    if (std::getenv("RR_VERBOSE")) std::fprintf(stderr, "  log: %s\n", b);
}
bool rd(uintptr_t address, void* out, size_t n) {
    if (g_before_read) g_before_read(address);
    if (!there(address, n) || g_unreadable.count(block_of(address))) return false;
    std::memcpy(out, reinterpret_cast<const void*>(address), n);
    return true;
}
size_t write_batch(std::vector<Write>& writes, uintptr_t* failed) {
    size_t done = 0;
    for (const Write& w : writes) {
        if (!there(w.addr, w.n) || g_refused.count(w.addr)) {
            if (failed && !*failed) *failed = w.addr;
            continue;
        }
        copy_in_moves(w.addr, w.bytes, w.n);  // as game.cpp's
        g_writes += w.n;
        ++done;
    }
    return done;
}
Registry& reg(uint32_t) { return g_items; }
const Field* Schema::find(const std::string&) const { return nullptr; }
KilnContentValue decode(const Field&, const uint8_t*) { return {}; }
bool patch_code_byte(uintptr_t, uint8_t, uint8_t) { return false; }

// kiln.assets: every put is a new block of its exact size, never freed (as keep_alloc); the newest put of a key is served
namespace {
constexpr KilnOwner kGame = 0;
struct Put {
    KilnOwner owner;
    uint8_t* p;
    size_t n;
    uint32_t run = 0;  // the world it was put in (g_run)
};
uint32_t g_run = 0, g_runs = 0;  // which world runs (0: none), as kiln.assets' store_world counts
using KeyB = std::array<uint8_t, sizeof(KilnAssetKey)>;
KeyB keyb(const KilnAssetKey& k) {
    KeyB b{};
    std::memcpy(b.data(), &k, sizeof k);
    return b;
}
std::map<KeyB, std::vector<Put>> g_res;
size_t g_asset_puts = 0;
bool g_assets_on = true;
bool g_keep_place = false;  // as the real kiln.assets: an owner's re-put keeps its place (under a newer owner's override)

KilnResult KILN_CALL a_put(KilnOwner owner, const KilnAssetKey* key, const void* data, size_t len, uint32_t flags) {
    auto& v = g_res[keyb(*key)];
    if ((flags & KILN_ASSET_PUT_OVERRIDE) && v.empty()) return KILN_ERR_NOT_FOUND;
    uint8_t* p = alloc(len);
    std::memcpy(p, data, len);
    if (g_keep_place)
        for (Put& x : v)
            if (x.owner == owner && owner != kGame) {
                x.p = p, x.n = len, x.run = g_run;
                ++g_asset_puts;
                return KILN_OK;
            }
    v.erase(std::remove_if(v.begin(), v.end(), [&](const Put& x) { return x.owner == owner && owner != kGame; }), v.end());
    v.push_back(Put{owner, p, len, g_run});
    ++g_asset_puts;
    return KILN_OK;
}
KilnResult KILN_CALL a_remove(KilnOwner owner, const KilnAssetKey* key) {
    auto it = g_res.find(keyb(*key));
    if (it == g_res.end()) return KILN_ERR_NOT_FOUND;
    auto& v = it->second;
    v.erase(std::remove_if(v.begin(), v.end(), [&](const Put& x) { return x.owner == owner && owner != kGame; }), v.end());
    return KILN_OK;
}
KilnResult KILN_CALL a_data(const KilnAssetKey* key, const void** ptr, size_t* len) {
    auto it = g_res.find(keyb(*key));
    if (it == g_res.end() || it->second.empty()) return KILN_ERR_NOT_FOUND;
    *ptr = it->second.back().p, *len = it->second.back().n;
    return KILN_OK;
}
KilnAssetsApi make_assets() {
    KilnAssetsApi a{};
    a.header.size = sizeof a, a.header.version = KILN_ASSETS_VERSION;
    a.resource_put = &a_put, a.resource_remove = &a_remove, a.resource_data = &a_data;
    return a;
}
const KilnAssetsApi g_assets = make_assets();
}  // namespace
const KilnAssetsApi* assets_api() { return g_assets_on ? &g_assets : nullptr; }

// the type graph: Test::Creature {damage f32 @0, speed f32 @4, configs BlobArray<Config> @8, name BlobString @16, hp s32 @24}, 32
// bytes; Config {id u32 @0, value f32 @4}, 8 bytes
namespace gd {
TType f32t, u32t, s32t, config, config_list, text, creature;
std::map<uint32_t, const TType*> by_hash;
const TType* TType::resolved() const { return this; }
const TType* TType::inner() const { return reinterpret_cast<const TType*>(inner_rec); }
const TField* TType::field(const std::string& n) const {
    for (const TField& f : fields)
        if (f.name == n) return &f;
    return nullptr;
}
const TType* TField::type() const { return reinterpret_cast<const TType*>(type_rec); }
const TType* type_hash(uint32_t h) {
    auto it = by_hash.find(h);
    return it == by_hash.end() ? nullptr : it->second;
}
}  // namespace gd
}  // namespace kc

namespace {
using namespace kc;
using kc::gd::TType;

constexpr uint32_t kCreature = 0xc4ea7001u;
constexpr KilnOwner kOverrides = 900;  // Kiln.Api's shared owner ("kiln.overrides")
constexpr KilnOwner kContent = 800;    // kiln.content's clones
constexpr KilnOwner kOther = 77;       // another mod's override
constexpr KilnOwner kRuleX = 501, kRuleList = 502, kRuleList2 = 503, kRuleSpeed = 504, kRuleLater = 506;

void types() {
    using namespace kc::gd;
    auto rec = [](const TType& t) { return reinterpret_cast<uintptr_t>(&t); };
    f32t.name = "float", f32t.kind = K_F32, f32t.size = 4;
    u32t.name = "uint32", u32t.kind = K_U32, u32t.size = 4;
    s32t.name = "sint32", s32t.kind = K_S32, s32t.size = 4;
    config.name = "Test::Config", config.kind = K_STRUCT, config.size = 8, config.fields = {{"id", rec(u32t), 0}, {"value", rec(f32t), 4}};
    config_list.name = "BlobArray<Test::Config>", config_list.kind = K_BLOBARRAY, config_list.size = 8, config_list.inner_rec = rec(config);
    text.name = "BlobString", text.kind = K_BLOBSTRING, text.size = 8;
    creature.name = "Test::Creature", creature.kind = K_STRUCT, creature.size = 32, creature.hash = kCreature;
    creature.fields = {{"damage", rec(f32t), 0}, {"speed", rec(f32t), 4}, {"configs", rec(config_list), 8}, {"name", rec(text), 16},
                       {"hp", rec(s32t), 24}};
    by_hash[kCreature] = &creature;
}

int checks = 0;
void check(bool yes, const std::string& what) {
    if (!yes) throw std::runtime_error(what);
    ++checks;
}
void eq(double got, double want, const std::string& what) {
    if (std::fabs(got - want) > 1e-6) throw std::runtime_error(what + ": got " + std::to_string(got) + ", want " + std::to_string(want));
    ++checks;
}

template <class T>
T get(const uint8_t* p, size_t at) {
    T v{};
    std::memcpy(&v, p + at, sizeof v);
    return v;
}
template <class T>
void set(uint8_t* p, size_t at, T v) {
    std::memcpy(p + at, &v, sizeof v);
}

KilnAssetKey key_of(uint8_t n, uint32_t type = kCreature) {
    KilnAssetKey k{};
    std::memset(k.guid, n, 16);
    k.type = type;
    return k;
}

// a creature as the game serves it: damage 10, speed 1.5, configs {1: 0.5, 2: 0.25} behind the struct, name "wolf", hp 100
std::vector<uint8_t> creature_bytes() {
    std::vector<uint8_t> b(64, 0);
    set<float>(b.data(), 0, 10.f);
    set<float>(b.data(), 4, 1.5f);
    set<int32_t>(b.data(), 8, 32 - 8);
    set<uint32_t>(b.data(), 12, 2);
    set<int32_t>(b.data(), 16, 48 - 16);
    set<uint32_t>(b.data(), 20, 4);
    set<int32_t>(b.data(), 24, 100);
    set<uint32_t>(b.data(), 32, 1), set<float>(b.data(), 36, 0.5f);
    set<uint32_t>(b.data(), 40, 2), set<float>(b.data(), 44, 0.25f);
    std::memcpy(b.data() + 48, "wolf", 4);
    return b;
}
uint8_t* game(const KilnAssetKey& k, const std::vector<uint8_t>& bytes = creature_bytes()) {
    uint8_t* p = alloc(bytes.size());
    std::memcpy(p, bytes.data(), bytes.size());
    g_res[keyb(k)].insert(g_res[keyb(k)].begin(), Put{kGame, p, bytes.size(), 0});
    return p;
}
uint8_t* served(const KilnAssetKey& k) {
    const void* p = nullptr;
    size_t n = 0;
    return a_data(&k, &p, &n) == KILN_OK ? const_cast<uint8_t*>(static_cast<const uint8_t*>(p)) : nullptr;
}

// What the game reads at p: each list through its offset, in memory that is there (else `bad` names it).
struct View {
    float damage = 0, speed = 0;
    int32_t hp = 0;
    std::vector<std::pair<uint32_t, float>> configs;
    std::string name, bad;
};
View view(const uint8_t* p) {
    View v;
    check(p != nullptr, "the resource is served");
    v.damage = get<float>(p, 0), v.speed = get<float>(p, 4), v.hp = get<int32_t>(p, 24);
    const uintptr_t list = reinterpret_cast<uintptr_t>(p) + 8 + get<int32_t>(p, 8);
    const uint32_t count = get<uint32_t>(p, 12);
    if (count && !there(list, count * 8u)) v.bad += "configs ";
    else
        for (uint32_t i = 0; i < count; ++i) {
            const auto* e = reinterpret_cast<const uint8_t*>(list + i * 8u);  // a read the game makes: AddressSanitizer checks it
            v.configs.emplace_back(get<uint32_t>(e, 0), get<float>(e, 4));
        }
    const uintptr_t name = reinterpret_cast<uintptr_t>(p) + 16 + get<int32_t>(p, 16);
    const uint32_t len = get<uint32_t>(p, 20);
    if (len && !there(name, len)) v.bad += "name ";
    else v.name.assign(reinterpret_cast<const char*>(name), len);
    return v;
}
void sees(const View& v, float damage, size_t configs, int32_t hp, const std::string& when) {
    check(v.bad.empty(), when + ": the game reads memory that is not there through " + v.bad);
    eq(v.damage, damage, when + ": damage");
    eq(static_cast<double>(v.configs.size()), static_cast<double>(configs), when + ": configs entries");
    eq(v.hp, hp, when + ": hp");
    check(v.name == "wolf", when + ": name");
}

// ---- data rules, as packs put them ----
uint64_t g_rule_seq = 1;
void flush() {
    std::string e;
    store_flush(&e);
}
// "x k" on a float field: evaluated over the value below (the game's, or the copy's the world was given)
void rule_scale(KilnOwner o, const uint8_t* home, size_t at, float k) {
    store_put_eval(o, g_rule_seq++, 1, 1, 0, -1, reinterpret_cast<uintptr_t>(home) + at, 4,
                   [k](const uint8_t* below, uint8_t, uint8_t* out, std::string*) {
                       float v = 0;
                       std::memcpy(&v, below, 4);
                       v *= k;
                       std::memcpy(out, &v, 4);
                       return true;
                   },
                   "x" + std::to_string(k));
}
void rule_set(KilnOwner o, const uint8_t* home, size_t at, float value) {
    uint8_t b[4];
    std::memcpy(b, &value, 4);
    store_put(o, g_rule_seq++, 1, 1, 1, -1, reinterpret_cast<uintptr_t>(home) + at, 4, b, "set");
}
// "add an entry" to configs (gamedata_packs.cpp's add_config): the list the resource has now and one entry more, in near memory;
// the header is a layer
uint8_t* rule_add_config(KilnOwner o, const uint8_t* home, uint32_t id, float value) {
    const uintptr_t list = reinterpret_cast<uintptr_t>(home) + 8 + get<int32_t>(home, 8);
    const uint32_t count = get<uint32_t>(home, 12);
    uint8_t* near_list = alloc((count + 1) * 8u);
    std::memcpy(near_list, reinterpret_cast<const void*>(list), count * 8u);
    set<uint32_t>(near_list, count * 8u, id), set<float>(near_list, count * 8u + 4, value);
    uint8_t head[8];
    const int32_t rel = static_cast<int32_t>(reinterpret_cast<intptr_t>(near_list) - (reinterpret_cast<intptr_t>(home) + 8));
    const uint32_t n = count + 1;
    std::memcpy(head, &rel, 4), std::memcpy(head + 4, &n, 4);
    store_put(o, g_rule_seq++, 1, 1, -1, kSubBlob, reinterpret_cast<uintptr_t>(home) + 8, 8, head, "add config");
    return near_list;
}
void unload(KilnOwner rule) {
    store_drop_owner(rule);
    flush();
}

// ---- a world (content.cpp's order) ----
bool g_world = false;
void world_start(const std::function<void()>& packs = {}) {
    g_run = ++g_runs;
    rr::world_begin();  // after gd_world_ready listed the registries: the blocks served now are where the rules go
    g_world = true;
    if (packs) packs();
    flush();
}
void world_stop(bool revert = true) {  // revert false: world_reset's "was replaced" (the slots' bytes are not put back)
    std::lock_guard lock(store_mutex());
    rr::world_end(revert);
    std::string e;
    store_reset(revert, &e);
    rr::world_over();
    g_world = false;
    g_run = 0;
}

// ---- Kiln.Api's Overrides for one resource: every mod's fields composed by one owner ----
struct Edits {
    explicit Edits(const KilnAssetKey& k) : key(k) {}
    KilnAssetKey key{};
    bool have = false;
    std::vector<uint8_t> original;
    std::map<uint64_t, std::pair<uint32_t, std::vector<uint8_t>>> claims;  // seq -> offset, bytes
    std::string why;
};
uint64_t g_claim_seq = 0;

KilnResult serve(Edits& e) {
#ifdef RR_TODAY
    if (e.claims.empty()) return a_remove(kOverrides, &e.key);
    std::vector<uint8_t> b = e.original;
    for (const auto& [seq, c] : e.claims) std::memcpy(b.data() + c.first, c.second.data(), c.second.size());
    return a_put(kOverrides, &e.key, b.data(), b.size(), KILN_ASSET_PUT_OVERRIDE);
#else
    const KilnResourceRulesApi* T = rr::table();
    if (e.claims.empty()) return T->remove(kOverrides, &e.key, 0);
    std::vector<KilnResourceEdit> v;
    for (const auto& [seq, c] : e.claims) v.push_back(KilnResourceEdit{seq, c.first, static_cast<uint32_t>(c.second.size()), c.second.data()});
    char w[512] = {};
    const KilnResult rc = T->put(kOverrides, &e.key, e.original.data(), e.original.size(), v.data(), v.size(), w, sizeof w);
    e.why = w;
    return rc;
#endif
}

KilnResult first_read(Edits& e) {
#ifdef RR_TODAY
    // part A: the served bytes, with every list they refer to brought in (ResourceCopy.Read)
    const uint8_t* p = served(e.key);
    if (!p) return KILN_ERR_NOT_FOUND;
    const void* q = nullptr;
    size_t n = 0;
    a_data(&e.key, &q, &n);
    e.original.assign(p, p + n);
    rr::Walk w;  // ResourceCopy: the lists as they are, rules' values in
    w.out = &e.original, w.own = n, w.mapped = n, w.home = reinterpret_cast<uintptr_t>(p);
    if (!w.visit(&gd::creature, 0, w.home, 0)) return e.why = w.why, KILN_ERR_INVALID_ARGUMENT;
    return KILN_OK;
#else
    const KilnResourceRulesApi* T = rr::table();
    char w[512] = {};
    size_t n = 0;
    KilnResult rc = T->read(&e.key, nullptr, 0, &n, w, sizeof w);
    if (rc == KILN_ERR_BUFFER_TOO_SMALL) {
        e.original.resize(n);
        rc = T->read(&e.key, e.original.data(), n, &n, w, sizeof w);
    }
    e.why = w;
    return rc;
#endif
}

// A mod sets a field: returns the claim's number (0: refused, e.why says).
template <class V>
uint64_t edit(Edits& e, uint32_t offset, V value) {
    if (!e.have) {
        if (first_read(e) != KILN_OK) return 0;
        e.have = true;
    }
    std::vector<uint8_t> b(sizeof value);
    std::memcpy(b.data(), &value, sizeof value);
    const uint64_t id = ++g_claim_seq;
    e.claims[id] = {offset, b};
    if (serve(e) != KILN_OK) {
        e.claims.erase(id);  // Overrides puts back what was served before the call
        const std::string why = e.why;
        if (!e.claims.empty()) serve(e);
        e.why = why;
        if (e.claims.empty()) e.have = false;
        return 0;
    }
    return id;
}
void give_back(Edits& e, uint64_t id) {
    e.claims.erase(id);
    serve(e);
    if (e.claims.empty()) e.have = false, e.original.clear();
}

void fresh() {
    rr::reset_for_tests();
    std::string err;
    store_reset(false, &err);
    g_edit_game.clear();
    g_res.clear();
    g_log.clear();
    g_unreadable.clear();
    g_assets_on = true;
    g_keep_place = false;
    g_world = false;
    g_run = 0;
    g_refused.clear();
    g_api = nullptr;                    // no service: kiln.assets does not say which override came late, so edits are served as copies
    rr::g_late = &rr::late_by_assets;   // (the cases up to "edits in place"; in_place() switches)
    rr::g_block = &rr::block_by_assets;
    store_settle_due(false);
}
size_t logged(const std::string& part) {
    return static_cast<size_t>(std::count_if(g_log.begin(), g_log.end(), [&](const std::string& l) { return l.find(part) != std::string::npos; }));
}

// ============================================================================================= player cases ======

// 1. A change counts twice in the second world: x2 and "add an entry" over two worlds of one process, a field edited while the
// first ran. Each rule goes on once per world.
void counted_once_over_two_worlds() {
    const KilnAssetKey k = key_of(1);
    game(k);
    auto packs = [&] {
        rule_scale(kRuleX, served(k), 0, 2.f);
        rule_add_config(kRuleList, served(k), 3, 0.75f);
    };
    world_start(packs);
    sees(view(served(k)), 20.f, 3, 100, "world 1, rules on");
    Edits e(k);
    check(edit(e, 24, int32_t{150}) != 0, "the edit is taken: " + e.why);
    sees(view(served(k)), 20.f, 3, 150, "world 1, edited");
    world_stop();
    world_start(packs);
    sees(view(served(k)), 20.f, 3, 150, "world 2: x2 once, one added entry, the edit");
}

// 2. A change disappears while you play: one field edited when the mod loads, another during play. The rules stay.
void second_edit_keeps_the_rules() {
    const KilnAssetKey k = key_of(2);
    game(k);
    Edits e(k);
    check(edit(e, 24, int32_t{150}) != 0, "edit before the world: " + e.why);
    world_start([&] {
        rule_scale(kRuleX, served(k), 0, 2.f);
        rule_add_config(kRuleList, served(k), 3, 0.75f);
    });
    sees(view(served(k)), 20.f, 3, 150, "the rules on the edited copy");
    check(edit(e, 4, 2.f) != 0, "edit during the world: " + e.why);
    View v = view(served(k));
    sees(v, 20.f, 3, 150, "after the second edit");
    eq(v.speed, 2.f, "the second edit");
}

// 3. A rule turned off or changed while the world runs reaches a resource edited after it came.
void rule_change_reaches_the_copy() {
    const KilnAssetKey k = key_of(3);
    uint8_t* g = game(k);
    world_start([&] {
        rule_scale(kRuleX, g, 0, 2.f);
        rule_add_config(kRuleList, g, 3, 0.75f);
    });
    Edits e(k);
    check(edit(e, 24, int32_t{150}) != 0, "edit: " + e.why);
    uint8_t* copy = served(k);
    sees(view(copy), 20.f, 3, 150, "edited over the rules");
    store_drop_owner(kRuleX);
    rule_scale(kRuleX, g, 0, 3.f);  // the rule's mod reloaded with x3
    flush();
    sees(view(served(k)), 30.f, 3, 150, "x3 reaches the copy");
#ifndef RR_TODAY
    check(served(k) == copy, "the same layout: changed in place, where the game may hold it");
    check(rr::stats().in_place >= 1, "counted in place");
#endif
    unload(kRuleList);
    sees(view(served(k)), 30.f, 2, 150, "the list rule unloaded");
#ifndef RR_TODAY
    check(served(k) != copy, "another layout: a new block");
#endif
    unload(kRuleX);
    sees(view(served(k)), 10.f, 2, 150, "every rule unloaded");
}

// 4. (part A) A list a rule made longer, a field edited: the game reads the rule's list from the copy, inside memory that is there.
void longer_list_stays_readable() {
    const KilnAssetKey k = key_of(4);
    uint8_t* g = game(k);
    world_start([&] { rule_add_config(kRuleList, g, 3, 0.75f); });
    Edits e(k);
    check(edit(e, 0, 12.f) != 0, "edit: " + e.why);
    const View v = view(served(k));
    sees(v, 12.f, 3, 100, "the copy");
    check(v.configs[2].first == 3 && std::fabs(v.configs[2].second - 0.75f) < 1e-6, "the rule's entry");
}

// ============================================================================================= design cases ======

// A list rule and another field's edit, in either order, and the rule's mod unloading.
void list_rule_and_edit_any_order() {
    const KilnAssetKey k = key_of(5);
    uint8_t* g = game(k);
    world_start();
    Edits e(k);
    check(edit(e, 24, int32_t{150}) != 0, "edit first: " + e.why);
    sees(view(served(k)), 10.f, 2, 150, "edit, no rule yet");
    rule_add_config(kRuleList, g, 3, 0.75f);
    flush();
    sees(view(served(k)), 10.f, 3, 150, "the rule came after the edit");
    unload(kRuleList);
    sees(view(served(k)), 10.f, 2, 150, "the rule's mod unloaded");
}

// Two mods edit different fields; one unloads: its field takes the rule's value again, the other's stays.
void two_mods_one_unloads() {
    const KilnAssetKey k = key_of(6);
    uint8_t* g = game(k);
    world_start([&] { rule_scale(kRuleX, g, 0, 2.f); });
    Edits e(k);
    const uint64_t a = edit(e, 0, 5.f);
    const uint64_t b = edit(e, 4, 9.f);
    check(a && b, "both edits: " + e.why);
    View v = view(served(k));
    eq(v.damage, 5.f, "mod A's damage over the rule (made while the world runs)");
    eq(v.speed, 9.f, "mod B's speed");
    give_back(e, a);
    v = view(served(k));
    eq(v.damage, 20.f, "mod A unloaded: the rule's x2");
    eq(v.speed, 9.f, "mod B's speed stays");
    give_back(e, b);
    v = view(served(k));
    eq(v.damage, 20.f, "both unloaded: the game's, with the rule");
    eq(v.speed, 1.5f, "both unloaded: the game's speed");
}

// A clone (kiln.content's own resource, its own fields layers on its block) with a rule, an edit and a second world.
void clone_over_two_worlds() {
    const KilnAssetKey k = key_of(7);
    auto clone_ready = [&] {  // clones_world_ready: the block served for the key, else a new one (put_clone)
        if (!served(k)) {
            const std::vector<uint8_t> b = creature_bytes();
            check(a_put(kContent, &k, b.data(), b.size(), KILN_ASSET_PUT_NEW) == KILN_OK, "the clone is put");
        }
    };
    auto packs = [&] {
        rule_set(kContent, served(k), 4, 4.f);  // the clone's own field
        rule_scale(kRuleX, served(k), 0, 2.f);
    };
    clone_ready();
    world_start(packs);
    Edits e(k);
    check(edit(e, 24, int32_t{150}) != 0, "edit: " + e.why);
    View v = view(served(k));
    sees(v, 20.f, 2, 150, "world 1");
    eq(v.speed, 4.f, "world 1: the clone's own field");
    world_stop();
    clone_ready();
    world_start(packs);
    v = view(served(k));
    sees(v, 20.f, 2, 150, "world 2: x2 once");
    eq(v.speed, 4.f, "world 2: the clone's own field");
}

// No edited resource with a home: a flush costs one relaxed read of the follower, and nothing follows.
void no_record_no_cost() {
    const KilnAssetKey k = key_of(8);
    uint8_t* g = game(k);
    world_start([&] { rule_scale(kRuleX, g, 0, 2.f); });
    for (int i = 0; i < 200; ++i) {
        store_drop_owner(kRuleX);
        rule_scale(kRuleX, g, 0, 2.f + static_cast<float>(i % 3));
        flush();
    }
    check(g_follower.load(std::memory_order_relaxed) == nullptr, "no follower without a record");
    check(rr::stats().follows == 0, "no flush was followed");
    world_stop();
    Edits e(k);
    check(edit(e, 24, int32_t{150}) != 0, "an edit before the world: " + e.why);
    for (int i = 0; i < 20; ++i) flush();
    check(g_follower.load() == nullptr && !rr::stats().following, "a record without a world follows nothing");
    world_start([&] { rule_scale(kRuleX, served(k), 0, 2.f); });
    check(rr::stats().following && g_follower.load() != nullptr, "while the world runs it follows");
    world_stop();
    check(g_follower.load() == nullptr && !rr::stats().following, "the world ended: nothing follows");
}

// A reader that holds the old block while a new one is put: the old bytes stay where they are, whole and unchanged.
void reader_holds_the_old_block() {
    const KilnAssetKey k = key_of(9);
    uint8_t* g = game(k);
    world_start([&] { rule_add_config(kRuleList, g, 3, 0.75f); });
    Edits e(k);
    check(edit(e, 24, int32_t{150}) != 0, "edit: " + e.why);
    const uint8_t* old = served(k);  // the game holds this one
    const View before = view(old);
    sees(before, 10.f, 3, 150, "the held block");
    rule_add_config(kRuleList2, g, 4, 1.f);  // another mod's entry: the list grows, a new block
    flush();
    const uint8_t* now = served(k);
    check(now != old, "a new block");
    sees(view(now), 10.f, 4, 150, "the new block");
    const View after = view(old);
    sees(after, 10.f, 3, 150, "the held block after the new put");
    check(after.configs == before.configs, "the held block's list is unchanged");
}

// Condition 5: an edit aimed into a list a rule replaced is refused, naming the list; a rule that replaces it later warns once.
void edit_in_a_replaced_list() {
    const KilnAssetKey k = key_of(10);
    uint8_t* g = game(k);
    world_start([&] { rule_add_config(kRuleList, g, 3, 0.75f); });
    Edits e(k);
    check(edit(e, 36, 0.9f) == 0, "refused");
    check(e.why.find("'configs'") != std::string::npos && e.why.find("a data rule replaced") != std::string::npos, "names the list: " + e.why);
    check(served(k) == g, "nothing changed");
    world_stop();

    const KilnAssetKey k2 = key_of(11);
    uint8_t* g2 = game(k2);
    world_start();
    Edits e2(k2);
    check(edit(e2, 36, 0.9f) != 0, "taken while no rule replaced the list: " + e2.why);
    rule_add_config(kRuleList, g2, 3, 0.75f);
    flush();
    rule_scale(kRuleX, g2, 0, 2.f);
    flush();
    check(logged("which a data rule replaced") == 1 && logged("'configs'") >= 1, "warned once, naming the list");
    sees(view(served(k2)), 20.f, 3, 100, "the rule's list is served");
}

// An edit made before the world, in a list a rule then replaces: it lies under the rule (condition 3), and the rule's list was
// made from the copy that holds it, so nothing is said about it. Another field's edit during the world keeps it; the next world
// the same.
void earlier_edit_in_a_list_a_rule_replaces() {
    const KilnAssetKey k = key_of(22);
    game(k);
    Edits e(k);
    check(edit(e, 36, 0.9f) != 0, "configs[0].value before the world: " + e.why);
    auto packs = [&] { rule_add_config(kRuleList, served(k), 3, 0.75f); };
    world_start(packs);
    View v = view(served(k));
    sees(v, 10.f, 3, 100, "the rule's list, made over the edit");
    eq(v.configs[0].second, 0.9f, "the edit, in the rule's list");
    check(edit(e, 24, int32_t{150}) != 0, "another field during the world: " + e.why);
    v = view(served(k));
    sees(v, 10.f, 3, 150, "after the second edit");
    eq(v.configs[0].second, 0.9f, "the earlier edit stays in the rule's list");
    check(logged("which a data rule replaced") == 0, "nothing said: the rule worked on the edit");
    world_stop();
    world_start(packs);
    v = view(served(k));
    sees(v, 10.f, 3, 150, "world 2");
    eq(v.configs[0].second, 0.9f, "world 2: the edit, in the rule's list");
    check(logged("which a data rule replaced") == 0, "world 2: nothing said");
}

// The last edit given back: rules on a block of ours stay until the world ends; else the override goes now.
void last_edit_given_back() {
    const KilnAssetKey k = key_of(12);
    game(k);
    Edits e(k);
    const uint64_t id = edit(e, 24, int32_t{150});
    check(id != 0, "edit before the world: " + e.why);
    world_start([&] {
        rule_scale(kRuleX, served(k), 0, 2.f);
        rule_add_config(kRuleList, served(k), 3, 0.75f);
    });
    give_back(e, id);
    sees(view(served(k)), 20.f, 3, 100, "given back while the world runs: the rules stay");
    world_stop();
    sees(view(served(k)), 10.f, 2, 100, "the world ended: the game's");
    check(rr::stats().records == 0, "no record left");

    const KilnAssetKey k2 = key_of(13);
    uint8_t* g2 = game(k2);
    world_start([&] { rule_scale(kRuleX, g2, 0, 2.f); });
    Edits e2(k2);
    const uint64_t id2 = edit(e2, 24, int32_t{150});
    check(id2 != 0, "edit during the world: " + e2.why);
    give_back(e2, id2);
    check(served(k2) == g2, "the game's block again, now");
    sees(view(g2), 20.f, 2, 100, "with its rule");
}

// read: the bytes without rules (a record's with its edits); a list that cannot be read is named.
void read_without_rules() {
    const KilnAssetKey k = key_of(14);
    uint8_t* g = game(k);
    const KilnAssetKey plain = key_of(15);
    uint8_t* gp = game(plain);
    world_start([&] {
        rule_scale(kRuleX, g, 0, 2.f);
        rule_add_config(kRuleList, g, 3, 0.75f);
        rule_scale(kRuleX, gp, 0, 2.f);
        rule_add_config(kRuleList, gp, 3, 0.75f);
    });
    Edits e(k);
    check(edit(e, 24, int32_t{150}) != 0, "edit: " + e.why);
    const KilnResourceRulesApi* T = rr::table();
    std::vector<uint8_t> b(256);
    size_t n = 0;
    char why[256] = {};
    auto as_served = [&] {  // where the game would find them: a block of their own
        uint8_t* p = alloc(n);
        std::memcpy(p, b.data(), n);
        return p;
    };
    check(T->read(&k, b.data(), b.size(), &n, why, sizeof why) == KILN_OK && n == 64, "a record's bytes");
    sees(view(as_served()), 10.f, 2, 150, "a record: without rules, with its edit");
    check(T->read(&plain, b.data(), b.size(), &n, why, sizeof why) == KILN_OK && n == 64, "another resource's bytes");
    sees(view(as_served()), 10.f, 2, 100, "no record: without rules, its own list");
    check(T->read(&plain, nullptr, 0, &n, why, sizeof why) == KILN_ERR_BUFFER_TOO_SMALL && n == 64, "the size is given");
    const KilnAssetKey none = key_of(16);
    check(T->read(&none, b.data(), b.size(), &n, why, sizeof why) == KILN_ERR_NOT_FOUND, "not served");
    const KilnAssetKey unknown = key_of(17, 0x1234u);
    game(unknown);
    check(T->read(&unknown, b.data(), b.size(), &n, why, sizeof why) == KILN_ERR_UNAVAILABLE, "a type the reflection lacks");

    // a resource whose list lies outside its block, in memory that cannot be read
    const KilnAssetKey far = key_of(18);
    std::vector<uint8_t> fb = creature_bytes();
    uint8_t* gf = game(far, fb);
    uint8_t* outside = alloc(16);
    set<int32_t>(gf, 8, static_cast<int32_t>(reinterpret_cast<intptr_t>(outside) - (reinterpret_cast<intptr_t>(gf) + 8)));
    g_unreadable.insert(reinterpret_cast<uintptr_t>(outside));
    check(T->read(&far, b.data(), b.size(), &n, why, sizeof why) == KILN_ERR_INVALID_ARGUMENT, "refused");
    check(std::strstr(why, "'configs'") && std::strstr(why, "could not be read"), std::string("names the list: ") + why);
}

// Another mod's override, put after ours: a rule's change does not put ours over it.
void another_override_keeps_precedence() {
    const KilnAssetKey k = key_of(19);
    uint8_t* g = game(k);
    world_start([&] { rule_scale(kRuleX, g, 0, 2.f); });
    Edits e(k);
    check(edit(e, 24, int32_t{150}) != 0, "edit: " + e.why);
    std::vector<uint8_t> theirs = creature_bytes();
    set<float>(theirs.data(), 0, 99.f);
    check(a_put(kOther, &k, theirs.data(), theirs.size(), KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "their override");
    const uint8_t* p = served(k);
    store_drop_owner(kRuleX);
    rule_scale(kRuleX, g, 0, 3.f);
    flush();
    check(served(k) == p, "theirs is still served");
    eq(view(p).damage, 99.f, "their bytes, unchanged");
}

// The rule's own speed field and a speed edit: before the world it lies under the rule, during the world over it.
void edit_order_on_one_field() {
    const KilnAssetKey k = key_of(20);
    game(k);
    Edits e(k);
    check(edit(e, 0, 7.f) != 0, "damage 7 before the world: " + e.why);
    world_start([&] {
        rule_scale(kRuleX, served(k), 0, 2.f);
        rule_set(kRuleSpeed, served(k), 4, 3.f);
    });
    View v = view(served(k));
    eq(v.damage, 14.f, "an edit before the world is what x2 works on");
    eq(v.speed, 3.f, "the rule's speed");
    check(edit(e, 4, 5.f) != 0, "speed 5 during the world: " + e.why);
    v = view(served(k));
    eq(v.speed, 5.f, "an edit during the world replaces the rule's result");
    eq(v.damage, 14.f, "the earlier edit stays under x2");
    world_stop();
    world_start([&] {
        rule_scale(kRuleX, served(k), 0, 2.f);
        rule_set(kRuleSpeed, served(k), 4, 3.f);
    });
    v = view(served(k));
    eq(v.speed, 3.f, "the next world: every edit lies under the rules");
    eq(v.damage, 14.f, "the next world: x2 once over the edit");
}

// A joined client: what the server sent lies in the sync band (content.h kSyncSeq), over this game's own registry edit of the field
// (the stack band), and an edited copy shows it like any rule. The order of field edits is the same as for rules: one made before
// the world gives way to the server's value, one made while it runs stays on top. Leaving brings this game's own back.
void servers_values_reach_the_copy() {
    constexpr KilnOwner kSync = 505;
    const KilnAssetKey k = key_of(21);
    game(k);
    Edits e(k);
    check(edit(e, 0, 7.f) != 0, "damage 7 before the world: " + e.why);
    const uint8_t* home = nullptr;
    auto layer = [&](KilnOwner o, uint64_t seq, size_t at, float value) {
        uint8_t b[4];
        std::memcpy(b, &value, 4);
        store_put(o, seq, 1, 1, 1, -1, reinterpret_cast<uintptr_t>(home) + at, 4, b, "layer");
    };
    world_start([&] {
        home = served(k);
        layer(kRuleX, stack_seq(1), 0, 14.f);     // this game's own registry edits
        layer(kRuleX, stack_seq(1), 4, 3.f);
    });
    eq(view(served(k)).damage, 14.f, "this game's own edit");
    layer(kSync, kSyncSeq | 1, 0, 20.f);          // the server's state
    layer(kSync, kSyncSeq | 2, 4, 4.f);
    flush();
    View v = view(served(k));
    eq(v.damage, 20.f, "the server's value over this game's registry edit and its earlier field edit");
    eq(v.speed, 4.f, "the server's speed");
    layer(kRuleX, stack_seq(1), 0, 28.f);
    flush();
    eq(view(served(k)).damage, 20.f, "this game's mod writes again: the server's value stays");
    check(edit(e, 4, 5.f) != 0, "speed 5 while joined: " + e.why);
    v = view(served(k));
    eq(v.speed, 5.f, "a field edit made while joined stays on top");
    eq(v.damage, 20.f, "and the server's other value stays");
    unload(kSync);
    v = view(served(k));
    eq(v.damage, 28.f, "left: this game's own again");
    eq(v.speed, 5.f, "left: the field edit");
}

// A resource whose list lies outside its block (no rule moved it), a rule on a value in that list and one on the block: the
// edited copy brings the list along and keeps following both rules, and the next world applies them once.
void list_outside_the_block() {
    const KilnAssetKey k = key_of(21);
    std::vector<uint8_t> b = creature_bytes();
    uint8_t* g = game(k, b);
    uint8_t* outside = alloc(16);
    std::memcpy(outside, g + 32, 16);
    set<int32_t>(g, 8, static_cast<int32_t>(reinterpret_cast<intptr_t>(outside) - (reinterpret_cast<intptr_t>(g) + 8)));
    auto list_of = [](const uint8_t* p) { return reinterpret_cast<const uint8_t*>(reinterpret_cast<uintptr_t>(p) + 8 + get<int32_t>(p, 8)); };
    auto packs = [&] {
        rule_scale(kRuleX, served(k), 0, 2.f);
        rule_scale(kRuleList, list_of(served(k)), 4, 2.f);  // configs[0].value x2, where the list lies
    };
    world_start(packs);
    Edits e(k);
    check(edit(e, 24, int32_t{150}) != 0, "edit: " + e.why);
    View v = view(served(k));
    sees(v, 20.f, 2, 150, "the copy");
    eq(v.configs[0].second, 1.f, "the rule's value in the list outside");
    store_drop_owner(kRuleList);
    rule_scale(kRuleList, outside, 4, 3.f);
    flush();
    eq(view(served(k)).configs[0].second, 1.5f, "x3 in the list outside reaches the copy");
    world_stop();
    world_start(packs);
    v = view(served(k));
    sees(v, 20.f, 2, 150, "world 2");
    eq(v.configs[0].second, 1.f, "world 2: x2 once in the list");
}

// The Gate's override that names another asset copies what that asset serves at the write, as 33.22 did: a clone's own field, a
// rule's x2 and a code mod's edit in, and a list a rule made longer brought into the copy, so it reads right at its own address.
// Before the world (no rule on), the bytes as served, unchanged.
KilnResult gate_reads(const KilnAssetKey& k, std::vector<uint8_t>* out, char* why, size_t why_cap) {  // the call gate_binder.cpp makes
    const KilnResourceRulesApi* T = rr::table();
    size_t n = 0;
    KilnResult rc = T->copy(&k, nullptr, 0, &n, why, why_cap);
    if (rc != KILN_ERR_BUFFER_TOO_SMALL) return rc;
    out->resize(n);
    return T->copy(&k, out->data(), out->size(), &n, why, why_cap);
}
void gate_copy_is_what_is_served() {
    const KilnAssetKey k = key_of(23);
    const std::vector<uint8_t> b = creature_bytes();
    check(a_put(kContent, &k, b.data(), b.size(), KILN_ASSET_PUT_NEW) == KILN_OK, "the clone is put");
    std::vector<uint8_t> got;
    char why[256] = {};
    check(gate_reads(k, &got, why, sizeof why) == KILN_OK && got == b, std::string("before the world: the bytes as served, unchanged: ") + why);
    world_start([&] {
        rule_set(kContent, served(k), 4, 4.f);  // the clone's own field
        rule_scale(kRuleX, served(k), 0, 2.f);
        rule_add_config(kRuleList, served(k), 3, 0.75f);
    });
    Edits e(k);
    check(edit(e, 24, int32_t{150}) != 0, "a code mod's edit: " + e.why);
    check(gate_reads(k, &got, why, sizeof why) == KILN_OK, std::string("the copy while the world runs: ") + why);
    uint8_t* copy = alloc(got.size());  // the Gate's override: served at an address of its own
    std::memcpy(copy, got.data(), got.size());
    View v = view(copy);
    sees(v, 20.f, 3, 150, "the Gate's copy: x2, the rule's list and the edit");
    eq(v.speed, 4.f, "the Gate's copy: the clone's own field");
    check(v.configs[2].first == 3 && std::fabs(v.configs[2].second - 0.75f) < 1e-6, "the rule's entry, in the copy");

    // Concurrent pack reload mutating an unedited resource's external list header mid-walk: t_copy retries and returns the consistent new state.
    const KilnAssetKey k2 = key_of(24);
    const std::vector<uint8_t> b2 = creature_bytes();
    check(a_put(kGame, &k2, b2.data(), b2.size(), KILN_ASSET_PUT_NEW) == KILN_OK, "the unedited game resource is put");
    const uint8_t* cur = served(k2);
    rule_add_config(kRuleList, cur, 3, 0.75f);
    flush();
    const uintptr_t cur_lo = reinterpret_cast<uintptr_t>(cur), cur_hi = cur_lo + b2.size();
    bool fired = false;
    g_before_read = [&](uintptr_t addr) {
        if (fired || (addr >= cur_lo && addr < cur_hi)) return;
        fired = true;
        store_drop_owner(kRuleList);
        flush();
        rule_add_config(kRuleList, cur, 9, 4.5f);
        flush();
    };
    struct ClearHook { ~ClearHook() { g_before_read = nullptr; } } clear_hook;
    std::vector<uint8_t> buf(4096);
    size_t got_len = 0;
    why[0] = 0;
    check(rr::table()->copy(&k2, buf.data(), buf.size(), &got_len, why, sizeof why) == KILN_OK,
          std::string("t_copy retries after mid-walk change: ") + why);
    check(fired, "mid-walk reload fired during external list read");
    uint8_t* copy2 = alloc(got_len);
    std::memcpy(copy2, buf.data(), got_len);
    View v2 = view(copy2);
    check(v2.configs.size() == 3 && v2.configs[2].first == 9 && std::fabs(v2.configs[2].second - 4.5f) < 1e-6,
          "t_copy returns the consistent reloaded entry (id 9, 4.5), not the stale pre-reload entry");
}

// A resource edited before the world only: the block the rules wrote into all world is put back by store_reset and served on, so
// a world end adds no block (one per edited resource per world before). An edit made during a world, or a world whose bytes are
// not put back ("was replaced"), puts the bytes without rules as before.
void world_end_adds_no_block() {
    const KilnAssetKey k = key_of(24);
    game(k);
    Edits e(k);
    check(edit(e, 24, int32_t{150}) != 0, "an edit before the world: " + e.why);
    auto packs = [&] {
        rule_scale(kRuleX, served(k), 0, 2.f);
        rule_add_config(kRuleList, served(k), 3, 0.75f);
    };
    const uint8_t* first = served(k);
    const size_t puts = g_asset_puts;
    for (int w = 1; w <= 5; ++w) {
        world_start(packs);
        sees(view(served(k)), 20.f, 3, 150, "world " + std::to_string(w) + ": x2 once, one added entry, the edit");
        world_stop();
        sees(view(served(k)), 10.f, 2, 150, "after world " + std::to_string(w) + ": without rules, with the edit");
    }
    check(served(k) == first, "the same block over five worlds");
    check(g_asset_puts == puts, "no block per world end: " + std::to_string(g_asset_puts - puts) + " put");

    world_start(packs);
    check(edit(e, 4, 2.f) != 0, "an edit during the world: " + e.why);
    world_stop();
    View v = view(served(k));
    sees(v, 10.f, 2, 150, "after a world with an edit in it: without rules");
    eq(v.speed, 2.f, "the edit made during it");
    world_start(packs);
    v = view(served(k));
    sees(v, 20.f, 3, 150, "the next world: x2 once");
    eq(v.speed, 2.f, "the next world: the edit, now under the rules");
    const uint8_t* ruled = served(k);
    world_stop(false);
    check(served(k) != ruled, "not put back (was replaced): the bytes without rules are put anew");
    sees(view(served(k)), 10.f, 2, 150, "after a world that was replaced");
}

// Another owner's override put over an edited resource while the world runs (kiln.assets keeps our re-puts under it): an edit then
// is refused, and the world's end puts the bytes without rules under that override, without a warning; they are served once it
// goes, and the next world applies the rules once.
void world_end_under_another_override() {
    g_keep_place = true;
    const KilnAssetKey k = key_of(26);
    game(k);
    Edits e(k);
    check(edit(e, 24, int32_t{150}) != 0, "an edit before the world: " + e.why);
    auto packs = [&] { rule_scale(kRuleX, served(k), 0, 2.f); };
    world_start(packs);
    std::vector<uint8_t> theirs = creature_bytes();
    set<float>(theirs.data(), 0, 99.f);
    check(a_put(kOther, &k, theirs.data(), theirs.size(), KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "their override, while the world runs");
    eq(view(served(k)).damage, 99.f, "theirs is served");
    check(edit(e, 4, 2.f) == 0, "an edit while theirs takes precedence is refused");
    world_stop();
    check(logged("the next world may read") == 0, "no warning: ours lies under theirs");
    a_remove(kOther, &k);
    View v = view(served(k));
    sees(v, 10.f, 2, 150, "theirs gone: ours, without this world's rules");
    eq(v.speed, 1.5f, "the refused edit is not in it");
    world_start(packs);
    sees(view(served(k)), 20.f, 2, 150, "the next world: x2 once");
}

// hold and release: kiln.content's store lock, which Overrides takes before its own (a pack section's code runs under it). It is
// recursive: put and remove under a hold take it again on the same thread; another thread waits.
void hold_is_the_store_lock() {
    const KilnAssetKey k = key_of(25);
    game(k);
    const KilnResourceRulesApi* T = rr::table();
    T->hold();
    bool other = true;
    std::thread([&] {
        other = store_mutex().try_lock();
        if (other) store_mutex().unlock();
    }).join();
    check(!other, "another thread does not get the store lock while it is held");
    Edits e(k);
    check(edit(e, 24, int32_t{150}) != 0, "a put under the hold: " + e.why);
    T->release();
    std::thread([&] {
        other = store_mutex().try_lock();
        if (other) store_mutex().unlock();
    }).join();
    check(other, "released: another thread gets it");
    sees(view(served(k)), 10.f, 2, 150, "the edit");
}

// try_hold and held: Overrides takes the store lock without waiting while it holds its own lock, and asks whether this thread holds
// it already (a pack section's code runs under it) before it waits for its own.
void try_hold_and_held() {
    const KilnResourceRulesApi* T = rr::table();
    check(T->held() == 0, "held: no hold yet");
    int other = -1;
    std::thread([&] {
        other = T->try_hold();
        if (other) T->release();
    }).join();
    check(other == 1, "try_hold: a free lock is taken");
    T->hold();
    check(T->held() == 1, "held: under a hold");
    check(T->try_hold() == 1, "try_hold: this thread holds it already (recursive)");
    T->release();
    std::thread([&] {
        other = T->try_hold();
        if (other) T->release();
        if (T->held()) other = 2;
    }).join();
    check(other == 0, "try_hold: another thread's lock is not waited for");
    T->release();
    check(T->held() == 0, "held: released");
    {
        std::lock_guard lock(store_mutex());  // kiln.content's own code (a pack section runs under this)
        check(T->held() == 1, "held: under kiln.content's own lock");
    }
}

// A Gate mod's Content writes wait on the tick thread and land together at the store lock's next taking (code_frontend.h settle),
// or at the step's end. A field edit took no store lock before 1.0 and landed none of them; now it takes the lock, as a read does
// (codefront::Look, content.cpp read_lock): a registry turn and a flush per edit would bring back a write-per-turn loop's cost and,
// mid-step, write items the world's job threads read. probe_settle is codefront::settle's own test of the Look.
int g_landed = 0;
void probe_settle() {
    if (!codefront::tl_look) ++g_landed;
}
void hold_lands_nothing_that_waits() {
    const KilnAssetKey k = key_of(27);
    game(k);
    const KilnResourceRulesApi* T = rr::table();
    g_landed = 0;
    store_settle_due(true, &probe_settle);
    T->hold();
    T->release();
    check(g_landed == 0, "a hold lands no Gate write that waits (" + std::to_string(g_landed) + " landings)");
    Edits e(k);
    check(edit(e, 24, int32_t{150}) != 0, "a put without a hold: " + e.why);
    check(g_landed == 0, "a put lands none either (" + std::to_string(g_landed) + " landings)");
    give_back(e, e.claims.begin()->first);
    check(g_landed == 0, "a remove lands none either (" + std::to_string(g_landed) + " landings)");
    std::lock_guard lock(store_mutex());  // anything else that takes the lock lands them, as before
    check(g_landed == 1, "the next lock lands them");
    store_settle_due(false);
}

// How long a field edit holds the store lock (Overrides' hold around kiln.content's put): what the tick thread, or a world job thread
// acquiring a drop table (content.cpp note_table), can wait for a Set on another thread. Over this resource in a world, with a rule
// on it and a list a rule made longer, a new value each time (a new block each time). Puts under the hold and puts alone take turns,
// so a loaded runner or a sanitizer slows both alike: the hold may add no more than taking the lock (a landing or a wait in hold or
// release shows in the medians, under ASan too), and, in the plain build, a put under the hold stays under 1 ms on average.
double median_of(std::vector<double> v) {
    std::nth_element(v.begin(), v.begin() + static_cast<std::ptrdiff_t>(v.size() / 2), v.end());
    return v[v.size() / 2];
}
void a_put_holds_the_store_lock_briefly() {
    const KilnAssetKey k = key_of(28);
    game(k);
    Edits e(k);
    check(edit(e, 24, int32_t{150}) != 0, "an edit before the world: " + e.why);
    world_start([&] {
        rule_scale(kRuleX, served(k), 0, 2.f);
        rule_add_config(kRuleList, served(k), 3, 0.75f);
    });
    const KilnResourceRulesApi* T = rr::table();
    constexpr int kPuts = 2000;
    std::vector<double> held, alone;
    held.reserve(kPuts / 2), alone.reserve(kPuts / 2);
    double total = 0, longest = 0;
    uint64_t last = 0;
    for (int i = 0; i < kPuts; ++i) {
        if (last) e.claims.erase(last);  // Overrides replaces the mod's claim on the field
        const bool hold = i % 2 == 0;
        const auto t0 = std::chrono::steady_clock::now();
        if (hold) T->hold();
        last = edit(e, 4, 1.f + static_cast<float>(i));
        if (hold) T->release();
        const double us = std::chrono::duration<double, std::micro>(std::chrono::steady_clock::now() - t0).count();
        check(last != 0, "edit " + std::to_string(i) + ": " + e.why);
        if (hold) held.push_back(us), total += us, longest = std::max(longest, us);
        else alone.push_back(us);
    }
    View v = view(served(k));
    sees(v, 20.f, 3, 150, "after the puts: x2 once, the rule's entry, the edit before the world");
    eq(v.speed, static_cast<float>(kPuts), "the last edit");
    const double average = total / static_cast<double>(held.size()), with = median_of(held), without = median_of(alone);
    std::printf("     a put under the hold: %.1f us on average, %.1f us at most, median %.1f us; alone: median %.1f us (%d puts of a "
                "%zu-byte resource)\n", average, longest, with, without, kPuts, size_t{64});
#if defined(__SANITIZE_ADDRESS__)
    constexpr double kBound = 10000.0, kAdded = 500.0;  // ASan makes a put about ten times slower (198 us on win1 against 19 us plain)
#else
    constexpr double kBound = 1000.0, kAdded = 100.0;
#endif
    check(average < kBound, "a put holds the store lock for " + std::to_string(average) + " us on average (bound " +
                                std::to_string(kBound) + " us)");
    check(with - without < kAdded, "the hold adds " + std::to_string(with - without) + " us to a put's median (" + std::to_string(with) +
                                       " against " + std::to_string(without) + " us alone; bound " + std::to_string(kAdded) + " us)");
}

// ============================================================================================= edits in place ====
// The game asks for a resource once per world and keeps the pointer, so these cases read through the pointer it got (g, the game's
// block) and not through what is served later. On RR_TODAY's or the served copy's path (RR_COPY=1 in the environment) they fail:
// that is the red run. Which overrides were put while the world runs, and whose a block is, is known here from the fake kiln.assets
// (store.cpp store_resource_late, store_resource_block).
bool late_here(const KilnAssetKey& k, bool next) {
    const auto it = g_res.find(keyb(k));
    if (next || !g_run || it == g_res.end() || it->second.empty()) return false;
    return it->second.front().owner == kGame && it->second.back().run == g_run;  // a resource a mod made is never late
}
uint32_t block_here(const KilnAssetKey& k, uintptr_t p, size_t n) {
    const auto it = g_res.find(keyb(k));
    if (it == g_res.end() || it->second.empty()) return KILN_ASSETS_BLOCK_NONE;
    const auto is = [&](const Put& x) { return reinterpret_cast<uintptr_t>(x.p) == p && x.n == n; };
    if (it->second.back().owner != kGame && is(it->second.back())) return KILN_ASSETS_BLOCK_KILN;
    for (const Put& x : it->second)
        if (x.owner == kGame && is(x)) return KILN_ASSETS_BLOCK_GAME;
    return KILN_ASSETS_BLOCK_NONE;
}
void in_place() {
    if (!std::getenv("RR_COPY")) rr::g_late = &late_here, rr::g_block = &block_here;
}
std::vector<uint8_t> bytes_at(const uint8_t* p, size_t n = 64) { return std::vector<uint8_t>(p, p + n); }
uintptr_t at(const uint8_t* p, size_t offset) { return reinterpret_cast<uintptr_t>(p) + offset; }
// A mod sets a field it has set before: Overrides gives the claim a new number.
template <class V>
uint64_t edit_again(Edits& e, uint64_t before, uint32_t offset, V value) {
    e.claims.erase(before);
    return edit(e, offset, value);
}

// Before the world and during it, a value, a list's element and a GUID's 16 bytes: the held pointer reads each at once, and each
// give-back brings the rule's value back, then the game's.
void holder_sees_every_edit() {
    in_place();
    const KilnAssetKey k = key_of(40);
    const uint8_t* g = game(k);
    const std::vector<uint8_t> games = bytes_at(g);
    Edits e(k);
    const uint64_t hp = edit(e, 24, int32_t{150});
    check(hp != 0, "hp before the world: " + e.why);
    eq(view(g).hp, 150, "before the world: the held block");
    world_start([&] { rule_scale(kRuleX, served(k), 0, 2.f); });
    sees(view(g), 20.f, 2, 150, "the world runs: the rule and the edit");
    const uint64_t damage = edit(e, 0, 5.f);
    const uint64_t value = edit(e, 36, 0.9f);
    std::array<uint8_t, 16> guid{};
    std::memcpy(guid.data(), "wolf0123456789ab", 16);
    const uint64_t id = edit(e, 48, guid);
    check(damage && value && id, "three more while it runs: " + e.why);
    sees(view(g), 5.f, 2, 150, "damage, over the rule");
    eq(view(g).configs[0].second, 0.9f, "a list's element");
    check(std::memcmp(g + 48, guid.data(), 16) == 0, "16 bytes");
    give_back(e, damage);
    eq(view(g).damage, 20.f, "damage given back: the rule's");
    unload(kRuleX);
    eq(view(g).damage, 10.f, "the rule gone: the game's");
    give_back(e, value), give_back(e, id), give_back(e, hp);
    check(bytes_at(g) == games, "all given back: the game's block, every byte");
    check(served(k) == g, "nothing was ever served in its place");
}

// docs/kiln/services/gamedata.md "Field edits and data rules on one resource", line by line, on the held block.
void the_promised_order() {
    in_place();
    const KilnAssetKey k = key_of(41);
    const uint8_t* g = game(k);
    Edits e(k);
    uint64_t damage = edit(e, 0, 7.f);
    check(damage != 0, "damage 7 before the world: " + e.why);
    eq(view(g).damage, 7.f, "1, 2: the bytes without rules, the edits made before the world");
    world_start([&] {
        rule_scale(kRuleX, served(k), 0, 2.f);
        rule_set(kRuleSpeed, served(k), 4, 3.f);
        rule_add_config(kRuleList, served(k), 3, 0.75f);
    });
    sees(view(g), 14.f, 3, 100, "3: the rules' values, the longer list included; an edit made before the world is what x2 works on");
    const uint64_t speed = edit(e, 4, 5.f);
    check(speed != 0, "speed 5 while it runs: " + e.why);
    eq(view(g).speed, 5.f, "4: an edit made while the world runs replaces the rule's result");
    rule_scale(kRuleLater, g, 4, 10.f);
    flush();
    eq(view(g).speed, 5.f, "a rule added after it does not win");
    store_drop_owner(kRuleX);
    rule_scale(kRuleX, g, 0, 3.f);
    flush();
    eq(view(g).damage, 21.f, "a rule changed while the world runs works on the edit made before it");
    damage = edit_again(e, damage, 0, 4.f);
    check(damage != 0, "the first field set again, now while it runs: " + e.why);
    eq(view(g).damage, 4.f, "set again: over the rule");
    give_back(e, speed);
    eq(view(g).speed, 30.f, "given back: what the rules make of the game's value");
    world_stop();
    sees(view(g), 4.f, 2, 100, "until that world ends: the edit, no rule");
    eq(view(g).speed, 1.5f, "the game's speed");
    world_start([&] { rule_scale(kRuleX, served(k), 0, 2.f); });
    eq(view(g).damage, 8.f, "each edit counts as made before the next world");
}

// Two mods, each its own field, one of them on a field a rule changes: one unloads (its fields given back), the other's stays.
void two_mods_in_one_block() {
    in_place();
    const KilnAssetKey k = key_of(42);
    const uint8_t* g = game(k);
    const std::vector<uint8_t> games = bytes_at(g);
    Edits e(k);
    const uint64_t a = edit(e, 0, 7.f);  // mod A, before the world
    world_start([&] { rule_scale(kRuleX, g, 0, 2.f); });
    const uint64_t b = edit(e, 4, 9.f);  // mod B, during it
    check(a && b, "both: " + e.why);
    eq(view(g).damage, 14.f, "A's, under the rule");
    give_back(e, a);
    eq(view(g).damage, 20.f, "A unloaded: x2 of the game's");
    eq(view(g).speed, 9.f, "B's stays");
    unload(kRuleX);
    give_back(e, b);
    check(bytes_at(g) == games, "both unloaded, no rule: the game's block");
}

// Five worlds: every rule counts once in each, the block holds the edits between them, and nothing is put.
void worlds_in_a_row_in_place() {
    in_place();
    const KilnAssetKey k = key_of(43);
    const uint8_t* g = game(k);
    Edits e(k);
    check(edit(e, 24, int32_t{150}) != 0, "before the first world: " + e.why);
    const size_t puts = g_asset_puts;
    for (int w = 1; w <= 5; ++w) {
        const std::string n = "world " + std::to_string(w);
        const bool revert = w != 3;  // the third is "replaced": store_reset puts nothing back
        world_start([&] {
            rule_scale(kRuleX, served(k), 0, 2.f);
            rule_add_config(kRuleList, served(k), 3, 0.75f);
        });
        sees(view(g), 20.f, 3, 150, n + ": x2 once, one added entry");
        if (w == 2) check(edit(e, 4, 2.f) != 0, "speed in world 2: " + e.why);
        world_stop(revert);
        sees(view(g), 10.f, 2, 150, "after " + n + ": the edits, no rule");
        eq(view(g).speed, w < 2 ? 1.5f : 2.f, "after " + n + ": speed");
    }
    check(served(k) == g && g_asset_puts == puts && rr::stats().puts == 0, "no block was put");
}

// A registry's own writes check that memory holds what they last wrote. An edit is Kiln's: it is not taken for another writer's, on
// the same field or on another; one that is another writer's still is found.
void registry_layers_and_edits() {
    in_place();
    const KilnAssetKey k = key_of(44);
    uint8_t* g = game(k);
    Edits e(k);
    auto registry = [&](uint64_t seq, size_t offset, float value) {
        uint8_t b[4];
        std::memcpy(b, &value, 4);
        store_put(kRuleX, seq, 1, 1, 0, -1, at(g, offset), 4, b, "registry");
    };
    world_start([&] {
        registry(registry_seq(1), 0, 30.f);
        registry(registry_seq(2), 4, 2.f);
    });
    const size_t skipped = store_skipped_count();
    const uint64_t damage = edit(e, 0, 5.f);
    check(damage && edit(e, 24, int32_t{150}), "an edit of the registry's field and of another: " + e.why);
    registry(registry_seq(2), 4, 3.f);
    registry(registry_seq(1), 0, 31.f);
    flush();
    sees(view(g), 5.f, 2, 150, "both edits stay over the registry's next values");
    eq(view(g).speed, 3.f, "the registry's other field");
    check(store_skipped_count() == skipped, "no write was skipped as another writer's");
    give_back(e, damage);
    eq(view(g).damage, 31.f, "given back: the registry's value");
    set<float>(g, 4, 77.f);  // another writer
    registry(registry_seq(2), 4, 4.f);
    flush();
    check(store_skipped_count() == skipped + 1, "another writer's value is still found");
    eq(view(g).speed, 77.f, "and left alone");
}

// An edit is no layer: a rule that comes second makes the slot with its own kind, entry and field, so reports and the content sync
// name it.
void edit_first_rule_second_keeps_its_name() {
    in_place();
    const KilnAssetKey k = key_of(45);
    const uint8_t* g = game(k);
    world_start();
    Edits e(k);
    check(edit(e, 4, 9.f) != 0, "edit: " + e.why);
    check(g_slots.find(at(g, 4)) == g_slots.end(), "an edit alone makes no slot");
    store_put(kRuleSpeed, g_rule_seq++, 7, 8, 9, -1, at(g, 4), 4, reinterpret_cast<const uint8_t*>("\0\0\x40\x40"), "a pack");
    flush();
    const auto slot = g_slots.find(at(g, 4));
    check(slot != g_slots.end() && slot->second.kind == 7 && slot->second.id == 8 && slot->second.field == 9, "the rule's own name");
    check(slot->second.layers.size() == 1 && slot->second.layers[0].source == "a pack", "one layer, the rule's");
    eq(view(g).speed, 9.f, "the edit stays over it");
}

// "What did the game have" and "what is it now" are two questions: a registry's base (store_pristine) and read() without the edit's
// number give the game's value, memory and the store's value give the edited one, and a rule's op is computed on the edit below it.
void base_and_value_now() {
    in_place();
    const KilnAssetKey k = key_of(46);
    const uint8_t* g = game(k);
    auto base = [&](size_t offset) {
        std::vector<uint8_t> b = bytes_at(g);
        store_pristine(at(g, 0), b.size(), b.data());
        return get<float>(b.data(), offset);
    };
    auto now = [&](size_t offset) {
        float v = 0;
        check(store_effective(at(g, offset), 4, reinterpret_cast<uint8_t*>(&v)), "the store reads it");
        return v;
    };
    Edits e(k);
    check(edit(e, 0, 7.f) != 0, "damage before the world: " + e.why);
    const std::vector<uint8_t> original = e.original;
    eq(base(0), 10.f, "no world: the base is the game's");
    eq(now(0), 7.f, "no world: it is 7 now");
    world_start([&] { rule_scale(kRuleX, g, 0, 2.f); });
    check(edit(e, 4, 9.f) != 0, "speed while it runs: " + e.why);
    eq(base(0), 10.f, "a rule over the edit: the base is the game's");
    eq(now(0), 14.f, "and it is 14 now");
    eq(base(4), 1.5f, "an edit while it runs: the base is the game's");
    eq(now(4), 9.f, "and it is 9 now");
    float under = 0;
    check(store_original(at(g, 0), 4, reinterpret_cast<uint8_t*>(&under)), "the rule's slot");
    eq(under, 7.f, "what the rule's op is computed on");
    check(store_original(at(g, 4), 4, reinterpret_cast<uint8_t*>(&under)), "a field no rule changes yet");
    eq(under, 1.5f, "what an op on it would be computed on: not the edit over it");
    std::vector<uint8_t> b(64);
    size_t n = 0;
    check(rr::table()->read(&k, b.data(), b.size(), &n, nullptr, 0) == KILN_OK && n == 64, "read");
    eq(get<float>(b.data(), 0), 7.f, "read: without rules, with the edits");
    check(e.original == original && get<float>(original.data(), 0) == 10.f, "Original: what the first edit found");
}

// A formula of a rule reads the entry's other fields. It never sees an edit made while the world runs (that lies over the rules'
// results), and is computed again when an edit under them changes.
void formulas_and_edits() {
    in_place();
    const KilnAssetKey k = key_of(47);
    const uint8_t* g = game(k);
    Edits e(k);
    const uint64_t before = edit(e, 0, 7.f);
    check(before != 0, "damage before the world: " + e.why);
    const uintptr_t damage = at(g, 0);
    world_start([&] {
        store_put_eval(kRuleSpeed, g_rule_seq++, 1, 1, 1, -1, at(g, 4), 4,
                       [damage](const uint8_t*, uint8_t, uint8_t* out, std::string*) {  // speed = damage x 2
                           float v = 0;
                           if (!store_effective(damage, 4, reinterpret_cast<uint8_t*>(&v))) return false;
                           v *= 2.f;
                           std::memcpy(out, &v, 4);
                           return true;
                       },
                       "formula");
        rule_scale(kRuleX, g, 0, 1.f);
    });
    eq(view(g).speed, 14.f, "the formula reads the edit made before the world");
    const uint64_t during = edit(e, 24, int32_t{5});
    check(during != 0, "another field: " + e.why);
    const uint64_t again = edit_again(e, before, 0, 5.f);
    check(again != 0, "damage set again while it runs: " + e.why);
    eq(view(g).damage, 5.f, "the edit");
    eq(view(g).speed, 20.f, "the formula reads what the rules say of damage (10), not the edit over them");
    store_drop_owner(kRuleX);
    rule_scale(kRuleX, g, 0, 3.f);
    flush();
    eq(view(g).damage, 5.f, "the rule under the edit changed: the edit stays");
    eq(view(g).speed, 60.f, "and the formula reads the rule's 30");
}

// Another mod's override. Put before the world: the game reads it, so the edit lies in it. Put while the world runs: the game holds
// what was served before; the edit is served as a copy, their block stays as they made it, and from the next world on it lies in place.
void overrides_early_and_late() {
    in_place();
    std::vector<uint8_t> theirs = creature_bytes();
    set<float>(theirs.data(), 0, 99.f);
    const KilnAssetKey k = key_of(48);
    const uint8_t* g = game(k);
    const std::vector<uint8_t> games = bytes_at(g);
    check(a_put(kOther, &k, theirs.data(), theirs.size(), KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "an override before the world");
    const uint8_t* o = served(k);
    world_start();
    Edits e(k);
    check(edit(e, 24, int32_t{150}) != 0, "edit: " + e.why);
    sees(view(o), 99.f, 2, 150, "put before the world: the edit lies in the override");
    check(served(k) == o && bytes_at(g) == games, "nothing is served over it, and the game's own block is untouched");
    world_stop();

    const KilnAssetKey k2 = key_of(49);
    const uint8_t* g2 = game(k2);
    world_start([&] { rule_scale(kRuleX, g2, 0, 2.f); });
    check(a_put(kOther, &k2, theirs.data(), theirs.size(), KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "an override while the world runs");
    const uint8_t* o2 = served(k2);
    Edits e2(k2);
    check(edit(e2, 24, int32_t{150}) != 0, "edit: " + e2.why);
    const uint8_t* copy = served(k2);
    check(copy != o2 && copy != g2, "served as a copy");
    eq(view(copy).hp, 150, "with the edit");
    check(bytes_at(o2) == theirs, "their block is as they made it");
    sees(view(g2), 20.f, 2, 100, "and so is the block the game holds");
    world_stop();
    check(served(k2) == o2, "the world ended: theirs is served again");
    sees(view(o2), 99.f, 2, 150, "and holds the edit");
    world_start([&] { rule_scale(kRuleX, served(k2), 0, 2.f); });
    sees(view(o2), 198.f, 2, 150, "the next world reads theirs: x2 once, the edit");
    world_stop();

    // An override with the resource's own bytes over an edit made before it: the edit goes along, and out of the block it lay in.
    const KilnAssetKey k3 = key_of(56);
    const uint8_t* g3 = game(k3);
    Edits e3(k3);
    const uint64_t hp = edit(e3, 24, int32_t{150});
    check(hp != 0, "edit: " + e3.why);
    const std::vector<uint8_t> own = creature_bytes();
    check(a_put(kOther, &k3, own.data(), own.size(), KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "an override with the same bytes");
    const uint8_t* o3 = served(k3);
    world_start();
    sees(view(o3), 10.f, 2, 150, "the world reads theirs: the edit is in");
    check(bytes_at(g3) == games, "the game's own block has its bytes back");
    give_back(e3, hp);
    check(bytes_at(o3) == own, "given back: theirs, every byte");
}

// The block moved: the game has the resource elsewhere, and the memory it lay in may be anything by now. At a world's start the edits
// lie in the one served now. In the middle of a world a new edit is refused, with one warning, and what is given back is written nowhere.
uint8_t* move_block(const KilnAssetKey& k) {
    uint8_t* p = alloc(64);
    const std::vector<uint8_t> b = creature_bytes();
    std::memcpy(p, b.data(), b.size());
    g_res[keyb(k)].front().p = p;
    return p;
}
void the_block_moved() {
    in_place();
    const KilnAssetKey k = key_of(50);
    uint8_t* g = game(k);
    const std::vector<uint8_t> games = bytes_at(g);
    Edits e(k);
    const uint64_t hp = edit(e, 24, int32_t{150});
    check(hp != 0, "edit: " + e.why);
    world_start();
    world_stop();
    const uint8_t* second = move_block(k);
    const std::vector<uint8_t> first_left = bytes_at(g);
    world_start([&] { rule_scale(kRuleX, served(k), 0, 2.f); });
    sees(view(second), 20.f, 2, 150, "at a world's start: laid in the block served now");
    check(bytes_at(g) == first_left, "nothing is written where it was");

    const uint8_t* third = move_block(k);
    const std::vector<uint8_t> second_left = bytes_at(second);
    const size_t writes = g_writes;
    check(edit(e, 4, 9.f) == 0, "while the world runs: a new edit is refused");
    check(e.why.find("another place") != std::string::npos, "and says why: " + e.why);
    give_back(e, hp);
    check(g_writes == writes && bytes_at(third) == games, "nothing is written to either block");
    check(logged("so none is put into either") == 1, "one warning");
    std::vector<uint8_t> b = second_left;
    store_pristine(at(second, 0), b.size(), b.data());
    check(get<int32_t>(b.data(), 24) == 150, "and nothing is kept for memory that is not the resource's");
    check(edit(e, 4, 9.f) != 0, "no edit is left in the old block: a new one goes where the game has it: " + e.why);
    eq(view(third).speed, 9.f, "there");
    check(bytes_at(second) == second_left, "not where it was");
}

// Another mod's override comes over the edits while the world runs, and goes. The game's registries hold the block under it all the
// time: a new edit is refused meanwhile, one given back goes out of that block at once, and the others go on afterwards.
void covered_for_a_while() {
    in_place();
    const KilnAssetKey k = key_of(51);
    const uint8_t* g = game(k);
    world_start([&] { rule_scale(kRuleX, g, 0, 2.f); });
    const std::vector<uint8_t> games = creature_bytes();
    Edits e(k);
    const uint64_t damage = edit(e, 0, 7.f);
    check(damage && edit(e, 24, int32_t{150}), "two edits: " + e.why);
    const std::vector<uint8_t> theirs = creature_bytes();
    check(a_put(kOther, &k, theirs.data(), theirs.size(), KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "their override");
    const uint8_t* o = served(k);
    check(edit(e, 4, 9.f) == 0, "an edit while theirs takes precedence is refused");
    give_back(e, damage);
    sees(view(g), 20.f, 2, 150, "one given back goes out of the block the game holds: the rule's value");
    unload(kRuleX);
    sees(view(g), 10.f, 2, 150, "a rule still goes from it");
    a_remove(kOther, &k);
    check(bytes_at(o) == theirs, "their block was never touched");
    check(edit(e, 4, 9.f) != 0, "theirs gone: " + e.why);
    eq(view(g).speed, 9.f, "the edit is in the block the game holds");
    eq(view(g).hp, 150, "and so is the one from before");

    check(a_put(kOther, &k, theirs.data(), theirs.size(), KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "their override again");
    while (!e.claims.empty()) give_back(e, e.claims.begin()->first);  // the mod unloads under it
    check(bytes_at(g) == games, "the mod unloaded: the block the game holds is the game's, every byte");
    check(rr::stats().records == 0 && g_pins.empty() && g_edit_game.empty() && g_slots.empty(), "and no bookkeeping");
}

// A data pack's "mul" is counted once, over what lies under the packs when they go on (gamedata_packs.cpp parse_leaf): when an edit made
// before the world goes from there, the packs have to go on again (store_packs_stale; content.cpp's Pre does it).
void a_pack_counts_again() {
    in_place();
    const KilnAssetKey k = key_of(57);
    const uint8_t* g = game(k);
    const auto packs = [&] {
        store_packs_stale(true);
        store_drop_owner(kRuleX);
        for (const size_t offset : {size_t{0}, size_t{4}}) {
            float below = get<float>(g, offset);
            store_original(at(g, offset), 4, reinterpret_cast<uint8_t*>(&below));
            rule_set(kRuleX, g, offset, below * 2.f);
        }
        flush();
    };
    Edits e(k);
    const uint64_t damage = edit(e, 0, 7.f), value = edit(e, 36, 0.75f);
    check(damage && value, "two edits before the world: " + e.why);
    world_start([&] {
        packs();
        rule_scale(kRuleSpeed, g, 36, 2.f);  // as a registry's layer: evaluated, so it counts itself again
    });
    eq(view(g).damage, 14.f, "x2 of the edit");
    eq(view(g).configs[0].second, 1.5f, "the evaluated x2 too");
    const uint64_t speed = edit(e, 4, 9.f);
    check(speed != 0 && !store_packs_stale(), "an edit over the packs asks for nothing: " + e.why);
    give_back(e, speed);
    check(!store_packs_stale(), "nor does it when it goes");
    eq(view(g).speed, 3.f, "the pack's value is right as it stands");
    give_back(e, value);
    eq(view(g).configs[0].second, 1.f, "an evaluated layer is counted on the game's value at once");
    check(!store_packs_stale(), "and asks for nothing");
    give_back(e, damage);
    check(store_packs_stale(), "one under them goes: they have to go on again");
    packs();  // the next Pre
    eq(view(g).damage, 20.f, "x2 of the game's value");
    check(!store_packs_stale(), "once");
}

// The mod that made a resource registers it again (a hot reload: Overrides.Rebase drops the record and puts the same edits, with the
// same numbers): each edit keeps its place under or over the rules, and the block a running world holds keeps them.
void registered_again() {
    in_place();
    const KilnAssetKey k = key_of(58);
    const std::vector<uint8_t> first = creature_bytes();
    check(a_put(kOther, &k, first.data(), first.size(), KILN_ASSET_PUT_NEW) == KILN_OK, "a resource a mod made");
    const uint8_t* was = served(k);
    Edits e(k);
    check(edit(e, 0, 7.f) != 0, "damage before the world: " + e.why);
    world_start([&] {
        rule_scale(kRuleX, was, 0, 2.f);
        rule_scale(kRuleSpeed, was, 4, 2.f);
    });
    check(edit(e, 4, 9.f) != 0, "speed while it runs: " + e.why);
    const auto again = [&] {
        rr::table()->remove(kOverrides, &k, KILN_RESOURCE_RULES_FORGET);
        check(first_read(e) == KILN_OK && serve(e) == KILN_OK, "put again: " + e.why);
    };
    again();  // another mod was loaded again: this one's bytes are the same
    eq(view(was).damage, 14.f, "the edit made before the world is still what x2 works on");
    eq(view(was).speed, 9.f, "and the other still lies over its rule");

    std::vector<uint8_t> second = creature_bytes();
    set<int32_t>(second.data(), 24, 300);
    check(a_put(kOther, &k, second.data(), second.size(), KILN_ASSET_PUT_NEW) == KILN_OK, "registered with other bytes");
    const uint8_t* now = served(k);
    again();
    sees(view(now), 7.f, 2, 300, "the edits lie in what it registers now");
    eq(view(now).speed, 9.f, "both");
    eq(view(was).damage, 14.f, "the world that runs holds the earlier block, with the edit under its rule");
    eq(view(was).speed, 9.f, "and the one over it");
    world_stop();

    a_remove(kOther, &k);  // that mod unloads: Overrides tells "not served" from a refusal (its indexer does not throw then)
    const uint64_t third = ++g_claim_seq;
    e.claims[third] = {24, std::vector<uint8_t>(4)};
    check(serve(e) == KILN_ERR_NOT_FOUND, "a new edit of a resource no mod registers now: not served");
    e.claims.erase(third);
    check(serve(e) == KILN_OK, "the earlier ones are held on: " + e.why);
    while (!e.claims.empty()) give_back(e, e.claims.begin()->first);
    check(bytes_at(now) == second, "given back: what it registered");
}

// A list of the resource that a rule replaced: an edit of an element is refused by the list's name, and one made before the rule is
// said once. Its give-back leaves nothing.
void lists_in_place() {
    in_place();
    const KilnAssetKey k = key_of(52);
    const uint8_t* g = game(k);
    const std::vector<uint8_t> games = bytes_at(g);
    world_start();
    Edits e(k);
    const uint64_t value = edit(e, 36, 0.9f);
    check(value != 0, "taken while no rule replaced the list: " + e.why);
    check(rr::stats().following, "an edit in a list follows the rules");
    rule_add_config(kRuleList, g, 3, 0.75f);
    flush();
    rule_scale(kRuleX, g, 0, 2.f);
    flush();
    check(logged("which a data rule replaced") == 1 && logged("'configs'") >= 1, "warned once, naming the list");
    check(edit(e, 44, 0.8f) == 0 && e.why.find("'configs'") != std::string::npos, "another element is refused: " + e.why);
    give_back(e, value);
    check(!rr::stats().following, "nothing follows any more");
    unload(kRuleList), unload(kRuleX);
    check(bytes_at(g) == games, "the game's block, every byte");
}

// Nothing is left behind: after an unload, after a dedicated server's world, and when a mod threw after two of its edits. At the exit
// nothing is written at all: the game has freed its resources by then.
KilnResult KILN_CALL a_server(KilnBuildInfo* out) {
    out->side = KILN_SIDE_SERVER;
    return KILN_OK;
}
void nothing_left_behind() {
    in_place();
    const KilnAssetKey k = key_of(53);
    const uint8_t* g = game(k);
    const std::vector<uint8_t> games = bytes_at(g);
    auto packs = [&] {
        rule_scale(kRuleX, served(k), 0, 2.f);
        rule_scale(kRuleList, served(k), 36, 2.f);
        rule_add_config(kRuleList2, served(k), 3, 0.75f);
    };
    Edits e(k);
    check(edit(e, 0, 7.f) && edit(e, 24, int32_t{150}) && edit(e, 44, 0.8f), "three edits before the world: " + e.why);
    world_start(packs);
    check(edit(e, 4, 9.f) && edit(e, 56, uint64_t{0x1122334455667788ull}), "two while it runs: " + e.why);
    while (!e.claims.empty()) give_back(e, e.claims.begin()->first);  // the mod unloads
    unload(kRuleX), unload(kRuleList), unload(kRuleList2);
    check(bytes_at(g) == games, "unloaded: the game's block");
    check(rr::stats().records == 0 && g_pins.empty() && g_edit_game.empty() && g_slots.empty(), "and no bookkeeping");
    world_stop();

    static KilnApi api{};
    api.build_info = &a_server;
    g_api = &api;
    check(edit(e, 0, 7.f) && edit(e, 24, int32_t{150}), "two edits: " + e.why);
    world_start(packs);
    check(edit(e, 4, 9.f) != 0, "one while it runs: " + e.why);
    world_stop();
    check(bytes_at(g) == games, "a dedicated server's world ended, the mod still loaded: the game's block");
    world_start(packs);
    sees(view(g), 14.f, 3, 150, "should a world begin again: rules and edits are in");
    eq(view(g).speed, 9.f, "the one made while the first ran too");
    world_stop();
    check(bytes_at(g) == games, "and out");
    while (!e.claims.empty()) give_back(e, e.claims.begin()->first);
    check(bytes_at(g) == games, "the mod unloads after it: still");

    g_api = nullptr;  // a client: the exit
    check(edit(e, 0, 7.f) != 0, "an edit: " + e.why);
    world_start(packs);
    rr::exit_begins();
    const size_t writes = g_writes;
    const std::vector<uint8_t> then = bytes_at(g);
    give_back(e, e.claims.begin()->first);
    check(edit(e, 4, 9.f) == 0, "an edit at the exit is refused");
    check(g_writes == writes && bytes_at(g) == then, "the exit writes nothing into the game's blocks");
}

// A write the game's memory does not take. In a put of several fields the others go back: the block is as it was. A resource that
// takes no write at all is served as a copy.
void a_write_that_does_not_land() {
    in_place();
    const KilnAssetKey k = key_of(54);
    const uint8_t* g = game(k);
    world_start([&] { rule_scale(kRuleX, g, 0, 2.f); });
    Edits e(k);
    check(edit(e, 24, int32_t{150}) != 0, "the first edit: " + e.why);
    const std::vector<uint8_t> then = bytes_at(g);
    const float damage = 5.f, speed = 9.f;
    const int32_t hp = 150;
    const uint64_t first = e.claims.begin()->first;
    const KilnResourceEdit three[] = {{first, 24, 4, reinterpret_cast<const uint8_t*>(&hp)},
                                      {first + 1, 0, 4, reinterpret_cast<const uint8_t*>(&damage)},
                                      {first + 2, 4, 4, reinterpret_cast<const uint8_t*>(&speed)}};
    char why[256] = {};
    g_refused.insert(at(g, 4));
    check(rr::table()->put(kOverrides, &k, e.original.data(), e.original.size(), three, 3, why, sizeof why) == KILN_ERR_INTERNAL,
          std::string("the put fails: ") + why);
    check(bytes_at(g) == then, "the block is as it was before the call");
    g_refused.clear();
    unload(kRuleX);
    sees(view(g), 10.f, 2, 150, "the rule goes as if nothing had been tried");

    const KilnAssetKey k2 = key_of(55);
    const uint8_t* g2 = game(k2);
    g_refused.insert(at(g2, 24));
    Edits e2(k2);
    check(edit(e2, 24, int32_t{150}) != 0, "a block that takes no write: " + e2.why);
    check(served(k2) != g2 && view(served(k2)).hp == 150 && view(g2).hp == 100, "served as a copy");
    g_refused.clear();
}

// The cost of 10,000 edits over 1,000 resources, each with a rule on it, counted in operations: one write an edit, no flush, no
// block, one look at a slot for each edit that lies on one. The served copy put a block of the whole resource for each.
void ten_thousand_edits() {
    in_place();
    constexpr int kResources = 1000, kEach = 10;
    const uint32_t places[kEach] = {0, 4, 24, 32, 36, 40, 44, 52, 56, 60};
    std::vector<KilnAssetKey> keys;
    std::vector<const uint8_t*> blocks;
    for (int i = 0; i < kResources; ++i) {
        KilnAssetKey k = key_of(60);
        std::memcpy(k.guid, &i, sizeof i);
        keys.push_back(k), blocks.push_back(game(k));
    }
    world_start([&] {
        for (const uint8_t* g : blocks) rule_scale(kRuleX, g, 0, 2.f);
    });
    const std::vector<uint8_t> games = bytes_at(blocks[0]);
    const uint64_t flushes = store_flush_count();
    const size_t puts = g_asset_puts, bytes = g_writes;
    const EditWork from = store_edit_work();
    std::vector<Edits> edits;
    for (const KilnAssetKey& k : keys) edits.emplace_back(k);
    for (int n = 0; n < kEach; ++n)
        for (int i = 0; i < kResources; ++i)
            check(edit(edits[static_cast<size_t>(i)], places[n], 1000.f + static_cast<float>(n)) != 0, "an edit is taken");
    const EditWork to = store_edit_work();
    const rr::Stats s = rr::stats();
    std::printf("     10,000 edits of 1,000 resources: %llu places, %llu slots looked at, %llu writes (%zu bytes), %llu flushes, %zu blocks "
                "put, %llu compositions, %llu looks for lists\n",
                static_cast<unsigned long long>(to.ranges - from.ranges), static_cast<unsigned long long>(to.slots - from.slots),
                static_cast<unsigned long long>(to.writes - from.writes), g_writes - bytes,
                static_cast<unsigned long long>(store_flush_count() - flushes), g_asset_puts - puts,
                static_cast<unsigned long long>(s.composed), static_cast<unsigned long long>(s.walks));
    check(to.ranges - from.ranges == 10000 && to.writes - from.writes == 10000 && g_writes - bytes == 40000, "one 4-byte write an edit");
    check(to.slots - from.slots == 1000, "one slot looked at for each edit a rule lies under");
    check(store_flush_count() == flushes, "no flush");
    check(g_asset_puts == puts && s.puts == 0 && s.composed == 0, "no block, no composition");
    check(s.walks <= kResources, "the lists of a resource are looked up once");
    for (Edits& e : edits)
        while (!e.claims.empty()) give_back(e, e.claims.begin()->first);
    check(store_flush_count() == flushes && store_edit_work().writes - to.writes == 10000, "given back: one write each, no flush");
    check(bytes_at(blocks[0]) == games, "and the block is as before");
}

// One value is one move where its address allows it (a game thread reads the old one or the new one), and no byte beside it changes.
// The player Buff room reads the buffs, or the templates and items that name one, again after an edit of one, and only then.
void the_buff_room_hears_of_an_edit() {
    in_place();
    const KilnAssetKey k = key_of(60);
    game(k);
    Edits e(k);
    const std::string was = gd::creature.name;
    const auto moved = [&](const char* type, const std::function<void()>& change) {
        gd::creature.name = type;
        const uint64_t defs = store_buff_revision(false), keys = store_buff_revision(true);
        change();
        gd::creature.name = was;
        return std::string(store_buff_revision(false) != defs ? "defs " : "") + (store_buff_revision(true) != keys ? "keys" : "");
    };
    uint64_t id = 0;
    check(moved("keen::BuffType", [&] { id = edit(e, 24, int32_t{150}); }) == "" && id, "before the world: its start reads everything");
    world_start();
    check(moved("keen::BuffType", [&] { id = edit_again(e, id, 24, int32_t{160}); }) == "defs ", "a buff's field");
    check(moved("keen::BuffType", [&] { serve(e); }) == "", "the same edit put again changes nothing");
    check(moved("keen::BuffType", [&] { give_back(e, id); }) == "defs ", "given back");
    check(moved("keen::ItemInfo", [&] { id = edit(e, 24, int32_t{170}); }) == "keys", "an item's field");
    check(moved("keen::ecs::TemplateResource", [&] { give_back(e, id); }) == "keys", "a template's field");
    check(moved("Test::Creature", [&] { id = edit(e, 24, int32_t{180}); }) == "" && id, "another type's field");
}

void moves() {
    alignas(16) uint8_t block[48];
    uint8_t from[16];
    for (uint8_t i = 0; i < 16; ++i) from[i] = static_cast<uint8_t>(0xa0 + i);
    for (size_t start = 8; start < 24; ++start)
        for (size_t n = 0; n <= 16; ++n) {
            std::memset(block, 0x11, sizeof block);
            copy_in_moves(reinterpret_cast<uintptr_t>(block) + start, from, n);
            bool right = std::memcmp(block + start, from, n) == 0;
            for (size_t i = 0; i < sizeof block; ++i)
                if (i < start || i >= start + n) right = right && block[i] == 0x11;
            check(right, std::to_string(n) + " bytes at " + std::to_string(start));
        }
}

struct Case {
    const char* name;
    void (*fn)();
    bool table_only;
    bool both = false;  // what a player sees is the same in place: run again there
};
const Case kCases[] = {
    {"1 counted once over two worlds", counted_once_over_two_worlds, false, true},
    {"2 a second edit keeps the rules", second_edit_keeps_the_rules, false, true},
    {"3 a rule's change reaches the copy", rule_change_reaches_the_copy, false},
    {"4 a longer list stays readable (part A)", longer_list_stays_readable, false, true},
    {"a list rule and an edit in either order", list_rule_and_edit_any_order, false, true},
    {"two mods, one unloads", two_mods_one_unloads, false, true},
    {"a clone over two worlds", clone_over_two_worlds, false, true},
    {"no record, no cost", no_record_no_cost, true},
    {"a reader holds the old block", reader_holds_the_old_block, false},
    {"an edit in a replaced list", edit_in_a_replaced_list, true, true},
    {"an earlier edit in a list a rule replaces", earlier_edit_in_a_list_a_rule_replaces, true, true},
    {"the last edit given back", last_edit_given_back, false, true},
    {"read without rules", read_without_rules, true, true},
    {"another override keeps precedence", another_override_keeps_precedence, false},
    {"edit before or during the world on one field", edit_order_on_one_field, false, true},
    {"the server's values reach the copy", servers_values_reach_the_copy, true, true},
    {"a list outside the block", list_outside_the_block, false, true},
    {"the Gate's copy is what is served", gate_copy_is_what_is_served, true, true},
    {"a world end adds no block", world_end_adds_no_block, true},
    {"a world end under another override", world_end_under_another_override, true},
    {"hold is the store lock", hold_is_the_store_lock, true, true},
    {"try_hold and held", try_hold_and_held, true},
    {"a hold lands nothing that waits", hold_lands_nothing_that_waits, true, true},
    {"a put holds the store lock briefly", a_put_holds_the_store_lock_briefly, true, true},
    {"in place: who holds the block sees every edit", holder_sees_every_edit, false},
    {"in place: the promised order", the_promised_order, false},
    {"in place: two mods in one block", two_mods_in_one_block, false},
    {"in place: worlds in a row", worlds_in_a_row_in_place, true},
    {"in place: registry layers and edits", registry_layers_and_edits, true},
    {"in place: edit first, rule second", edit_first_rule_second_keeps_its_name, true},
    {"in place: the base and the value now", base_and_value_now, true},
    {"in place: formulas", formulas_and_edits, true},
    {"in place: overrides early and late", overrides_early_and_late, true},
    {"in place: the block moved", the_block_moved, true},
    {"in place: covered for a while", covered_for_a_while, true},
    {"in place: a pack counts again", a_pack_counts_again, true},
    {"in place: registered again", registered_again, true},
    {"in place: lists", lists_in_place, true},
    {"in place: nothing left behind", nothing_left_behind, true},
    {"in place: a write that does not land", a_write_that_does_not_land, true},
    {"in place: 10,000 edits", ten_thousand_edits, true},
    {"in place: the Buff room hears of an edit", the_buff_room_hears_of_an_edit, true},
    {"one value, one move", moves, true},
};
}  // namespace

int main() {
    types();
    int failed = 0;
#ifdef RR_TODAY
    std::printf("resource rules, as Kiln.Api's Overrides was before this lane (RR_TODAY)\n");
#endif
    for (const Case& c : kCases)
        for (const bool again : {false, true}) {
#ifdef RR_TODAY
            if (c.table_only) continue;
#endif
            if (again && !c.both) continue;
            fresh();
            if (again) in_place();
            const char* where = again ? " (in place)" : "";
            try {
                c.fn();
                std::printf("ok   %s%s\n", c.name, where);
            } catch (const std::exception& e) {
                ++failed;
                std::printf("FAIL %s%s: %s\n", c.name, where, e.what());
            }
            if (g_world) world_stop();
        }
    std::printf("resource_rules_test: %d checks, %d case(s) failed\n", checks, failed);
    return failed ? 1 : 0;
}
