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
size_t g_writes = 0;  // bytes written by write_batch (rules and in-place compositions)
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
    if (!there(address, n) || g_unreadable.count(block_of(address))) return false;
    std::memcpy(out, reinterpret_cast<const void*>(address), n);
    return true;
}
size_t write_batch(std::vector<Write>& writes, uintptr_t* failed) {
    size_t done = 0;
    for (const Write& w : writes) {
        if (!there(w.addr, w.n)) {
            if (failed && !*failed) *failed = w.addr;
            continue;
        }
        std::memcpy(reinterpret_cast<void*>(w.addr), w.bytes, w.n);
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
};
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
                x.p = p, x.n = len;
                ++g_asset_puts;
                return KILN_OK;
            }
    v.erase(std::remove_if(v.begin(), v.end(), [&](const Put& x) { return x.owner == owner && owner != kGame; }), v.end());
    v.push_back(Put{owner, p, len});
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
constexpr KilnOwner kRuleX = 501, kRuleList = 502, kRuleList2 = 503, kRuleSpeed = 504;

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
    g_res[keyb(k)].insert(g_res[keyb(k)].begin(), Put{kGame, p, bytes.size()});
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
    g_world = false;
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
        if (!e.claims.empty()) serve(e);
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
    g_res.clear();
    g_log.clear();
    g_unreadable.clear();
    g_assets_on = true;
    g_keep_place = false;
    g_world = false;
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

struct Case {
    const char* name;
    void (*fn)();
    bool table_only;
};
const Case kCases[] = {
    {"1 counted once over two worlds", counted_once_over_two_worlds, false},
    {"2 a second edit keeps the rules", second_edit_keeps_the_rules, false},
    {"3 a rule's change reaches the copy", rule_change_reaches_the_copy, false},
    {"4 a longer list stays readable (part A)", longer_list_stays_readable, false},
    {"a list rule and an edit in either order", list_rule_and_edit_any_order, false},
    {"two mods, one unloads", two_mods_one_unloads, false},
    {"a clone over two worlds", clone_over_two_worlds, false},
    {"no record, no cost", no_record_no_cost, true},
    {"a reader holds the old block", reader_holds_the_old_block, false},
    {"an edit in a replaced list", edit_in_a_replaced_list, true},
    {"an earlier edit in a list a rule replaces", earlier_edit_in_a_list_a_rule_replaces, true},
    {"the last edit given back", last_edit_given_back, false},
    {"read without rules", read_without_rules, true},
    {"another override keeps precedence", another_override_keeps_precedence, false},
    {"edit before or during the world on one field", edit_order_on_one_field, false},
    {"the server's values reach the copy", servers_values_reach_the_copy, true},
    {"a list outside the block", list_outside_the_block, false},
    {"the Gate's copy is what is served", gate_copy_is_what_is_served, true},
    {"a world end adds no block", world_end_adds_no_block, true},
    {"a world end under another override", world_end_under_another_override, true},
    {"hold is the store lock", hold_is_the_store_lock, true},
    {"try_hold and held", try_hold_and_held, true},
    {"a hold lands nothing that waits", hold_lands_nothing_that_waits, true},
    {"a put holds the store lock briefly", a_put_holds_the_store_lock_briefly, true},
};
}  // namespace

int main() {
    types();
    int failed = 0;
#ifdef RR_TODAY
    std::printf("resource rules, as Kiln.Api's Overrides was before this lane (RR_TODAY)\n");
#endif
    for (const Case& c : kCases) {
#ifdef RR_TODAY
        if (c.table_only) continue;
#endif
        fresh();
        try {
            c.fn();
            std::printf("ok   %s\n", c.name);
        } catch (const std::exception& e) {
            ++failed;
            std::printf("FAIL %s: %s\n", c.name, e.what());
        }
        if (g_world) world_stop();
    }
    std::printf("resource_rules_test: %d checks, %d case(s) failed\n", checks, failed);
    return failed ? 1 : 0;
}
