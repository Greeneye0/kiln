// SPDX-License-Identifier: MIT
// kiln.assets' store on the host: the real store.cpp and util.cpp, with the game faked at the calls hooks.cpp makes for them
// (game_handle, game_data, ...). Checks KILN_ASSET_PUT_PIN and the player graph's reservation (kiln_assets.h). No game, no Wine.
//   test_store            every case, in order (the store is one process-wide state: each case starts where the last one ended)
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstddef>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <functional>
#include <map>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <tuple>
#include <vector>

#include "assets.h"
#include "container_disk.h"
#include "blob_hash.h"
#include "kiln_assets_internal.h"
#include "services/kiln_bodies.h"
#include "services/kiln_hooks.h"
#include "../../vfx/cook/contenthash.h"
#include "texture_types_fixture.h"

#ifdef KILN_ASSETS_OMISSION_REPORT_TEST
// Core-side seam for the extracted production assets collector reporter.
namespace kiln::boot {
struct OmissionFault { std::string mod, kind, key, why; };
std::vector<OmissionFault> g_faults;
std::function<void()> g_fault_reported;
bool activation_fault(const KilnApi*, KilnOwner, const std::string& mod, const std::string& kind,
                      const std::string& key, const std::string& why) {
    g_faults.push_back({mod, kind, key, why});
    if (g_fault_reported) g_fault_reported();
    return true;
}
}  // namespace kiln::boot
#endif

// ---- the game side, faked at the narrowest seam: the calls of the game's own functions and the feature switches --------------------
namespace ka {
std::atomic<uintptr_t> g_S{0};
#ifdef KILN_ASSETS_OMISSION_REPORT_TEST
std::mutex g_pending_mu;
std::map<KilnOwner, std::string> g_boot_required_owner;
#include "resource_omission.inc"
#else
// assets.cpp is not part of the host store target. Preserve its diagnostic at this reporter seam.
void report_resource_omission(const ResourceOmission& r) {
    LOGW("assets: mod %s owner %llu resource %s refused: %s", r.mod.empty() ? "<unknown>" : r.mod.c_str(),
         static_cast<unsigned long long>(r.owner), key_str(r.key).c_str(), r.why.c_str());
}
#endif
namespace {
struct GameRes {
    uint32_t handle;
    std::string bytes;
};
std::unordered_map<Key, GameRes, KeyHash> g_game;
bool g_fake_ui = false;
}  // namespace
bool g_fake_content = true;
// the game's content index as game_index_keys (hooks.cpp) answers for it
GameIndex g_fake_index = GameIndex::not_ready;
bool g_fake_index_bad_alloc = false;
std::vector<HashK> g_fake_keys;
uint64_t g_fake_total = 0;  // > 0: the index's count when it is "too_many"
std::function<void()> g_index_copy;
std::function<void()> g_catalog_read_copy;
void catalog_read_acquired() { if (g_catalog_read_copy) g_catalog_read_copy(); }
// store.cpp's cleanup thread for revoked owners: held here while g_hold_cleanup is set (to see a store call do the revert)
std::atomic<bool> g_hold_cleanup{false};
std::atomic<int> g_cleanup_held{0};
void cleanup_worker_started() {
    if (!g_hold_cleanup.load()) return;
    ++g_cleanup_held;
    while (g_hold_cleanup.load()) std::this_thread::yield();
    --g_cleanup_held;
}
KilnOwnerRetiringFn g_owner_retiring = nullptr;
void* g_owner_retiring_user = nullptr;
KilnResult KILN_CALL observe_owner(KilnOwner, KilnOwnerRetiringFn fn, void* user, KilnHandle* handle) {
    g_owner_retiring = fn;
    g_owner_retiring_user = user;
    *handle = 1;
    return KILN_OK;
}
const void* g_fake_types = nullptr;  // carry tests: kiln.types (the resources' type maps), else the texture fixture
// kiln.bodies: who asked for room, "mod|what|first byte of the graph" in order; looked up only once a mod's graph was put
KilnBodiesApi g_fake_bodies{};
bool g_bodies_there = false;
int g_bodies_looked_up = 0;
std::vector<std::string> g_wants;
KilnResult KILN_CALL fake_want(KilnStr mod, KilnStr what, const uint8_t graph[16]) {
    g_wants.push_back(std::string(mod.ptr, mod.len) + "|" + std::string(what.ptr, what.len) + "|" + std::to_string(graph[0]));
    return KILN_OK;
}

const void* KILN_CALL fake_service(KilnStr name, uint32_t) {
    if (std::string_view(name.ptr, name.len) == KILN_BODIES_SERVICE) {
        ++g_bodies_looked_up;
        g_fake_bodies.header = {sizeof g_fake_bodies, KILN_BODIES_VERSION};
        g_fake_bodies.want = &fake_want;
        return g_bodies_there ? &g_fake_bodies : nullptr;
    }
    static const KilnHooksApi hooks = [] {
        KilnHooksApi t{};
        t.header = {sizeof t, KILN_HOOKS_VERSION};
        t.subscribe_owner_retiring = &observe_owner;
        return t;
    }();
    // kiln.types: the carry tests' own type maps (test_carry.cpp), else the texture layouts' fixture (texture_types_fixture.h)
    if (std::string_view(name.ptr, name.len) == KILN_TYPES_SERVICE) return g_fake_types ? g_fake_types : texture_fixture::api();
    return std::string_view(name.ptr, name.len) == KILN_HOOKS_SERVICE ? &hooks : nullptr;
}
bool resources_on() { return true; }
bool content_hooks_on() { return g_fake_content; }
bool g_fake_reads_visible = true;  // the game reads Kiln's container through Kiln's ReadFile (hooks.cpp)
bool content_reads_visible() { return g_fake_reads_visible; }
GameIndex game_index_keys(std::vector<HashK>* out, size_t max_keys, uint64_t* total, std::string* why) {
    if (g_fake_index_bad_alloc) throw std::bad_alloc();
    if (g_index_copy) g_index_copy();
    out->clear();
    *total = g_fake_total ? g_fake_total : g_fake_keys.size();
    *why = "fake";
    if (g_fake_index != GameIndex::ok) return g_fake_index;
    if (*total > max_keys) return GameIndex::too_many;
    *out = g_fake_keys;
    return GameIndex::ok;
}
bool content_on() {
    auto* file = disk::active().load();
    return file && file->queue() == disk::Queue::Live;
}
bool ui_on() { return g_fake_ui; }
// The start's I/O ring decision (assets.cpp, ioring_gate.h): Kiln's container in the queue unless a test says otherwise, and
// the store's notes of who registers files for it.
int g_fake_ioring = 1;
std::vector<std::pair<std::string, bool>> g_ioring_notes;  // {mod, or "owner <n>"; an icon's pixels}
int ioring_decided() { return g_fake_ioring; }
void ioring_note_files(KilnOwner owner, const std::string& mod, bool icon) {
    g_ioring_notes.emplace_back(mod.empty() ? "owner " + std::to_string(static_cast<unsigned long long>(owner)) : mod, icon);
}
bool g_fake_vfx_readable = true, g_fake_lookup_missing = false;
uint32_t game_handle(uintptr_t S, const Key& k) {  // as hooks.cpp: nothing before the resource system is up
    if (!S || g_fake_lookup_missing) return 0;
    const auto it = g_game.find(k);
    return it == g_game.end() ? 0 : it->second.handle;
}
size_t g_fake_resource_size = 0;  // carry tests: report an oversized copy without allocating it
bool game_data(uintptr_t S, uint32_t handle, DataSpan* out) {
    if (!S) return false;
    for (const auto& [k, r] : g_game)
        if (r.handle == handle) {
            *out = {reinterpret_cast<const uint8_t*>(r.bytes.data()), g_fake_resource_size ? g_fake_resource_size : r.bytes.size(), 0};
            return true;
        }
    return false;
}
bool g_fake_type_list_readable = true;  // false: the game's enumeration fails (hooks.cpp: a refused call or an error)
bool game_type_list(uintptr_t S, uint32_t type, const uint8_t** keys, uint64_t* count) {
    thread_local std::vector<uint8_t> raw;
    raw.clear();
    if (S && g_fake_type_list_readable)
        for (const auto& [k, r] : g_game) {
            (void)r;
            if (k.type != type) continue;
            const size_t at = raw.size();
            raw.resize(at + 32, 0);
            std::memcpy(raw.data() + at, &k, sizeof k);
        }
    *keys = raw.data();
    *count = raw.size() / 32;
    return S != 0 && g_fake_type_list_readable;
}
bool game_vfx_keys(uintptr_t S, std::vector<Key>* out) {
    out->clear();
    if (!S || !g_fake_vfx_readable) return false;
    for (const auto& [k, r] : g_game) {
        (void)r;
        if (k.type == 0xe64ee036u) out->push_back(k);
    }
    return true;
}
// The game's own blobs: the content map knows these (offset, container) and the containers are kiln_test_fs files.
std::map<std::tuple<uint32_t, uint32_t, uint32_t, uint32_t>, GameBlob> g_fake_game_blobs;
std::vector<std::string> g_fake_containers;
int g_fake_lazy_asks = 0, g_fake_resident_asks = 0;  // game_blob_find calls that may / may not ask the game's accessor
bool g_fake_copy_faults = false;                      // the game's resident bytes cannot be read (moved, unmapped)
std::function<void()> g_fake_after_copy;  // carry tests: interleave another scan/publication after the bytes were read
size_t g_fake_copied = 0;                 // carry tests: bytes of the game's copies read
bool game_copy(void* out, const void* game, size_t n) {
    if (g_fake_copy_faults) return false;
    std::memcpy(out, game, n);
    g_fake_copied += n;
    if (g_fake_after_copy) {
        auto after = std::move(g_fake_after_copy);
        g_fake_after_copy = nullptr;
        after();
    }
    return true;
}
bool game_blob_find(const HashK& h, GameBlob* out, bool lazy) {
    ++(lazy ? g_fake_lazy_asks : g_fake_resident_asks);
    const auto it = g_fake_game_blobs.find({h.size, h.h0, h.h1, h.h2});
    if (it == g_fake_game_blobs.end()) return false;
    *out = it->second;
    return true;
}
std::string game_container_path(uint16_t i) { return i < g_fake_containers.size() ? g_fake_containers[i] : std::string(); }
void flush_pending_textures() {}
Rgba resize(const Rgba& s, uint32_t, uint32_t) { return s; }
}  // namespace ka

namespace {
using namespace ka;

std::vector<std::string> g_log;
std::mutex g_log_mu;
const char* g_log_throws = nullptr;  // a line with this text runs out of memory
void KILN_CALL log_line(KilnOwner, int32_t, KilnStr s) {
    std::lock_guard lock(g_log_mu);
    g_log.emplace_back(s.ptr, s.len);
    if (g_log_throws && g_log.back().find(g_log_throws) != std::string::npos) throw std::bad_alloc();
}

int g_pass = 0, g_fail = 0;
void check(bool ok, const std::string& what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what.c_str());
    ++(ok ? g_pass : g_fail);
}

Key key(const char* guid, uint32_t type, uint32_t part = 0) {
    Key k{};
    if (!parse_guid(guid, k.g)) std::abort();
    k.type = type;
    k.part = part;
    return k;
}
KilnAssetKey ak(const Key& k) {
    KilnAssetKey a{};
    std::memcpy(a.guid, k.g, 16);
    a.type = k.type;
    a.part = k.part;
    return a;
}
KilnResult put(KilnOwner o, const Key& k, const std::string& bytes, uint32_t flags) {
    const KilnAssetKey a = ak(k);
    return op_resource_put(o, &a, bytes.data(), bytes.size(), flags);
}
KilnResult remove(KilnOwner o, const Key& k) {
    const KilnAssetKey a = ak(k);
    return op_resource_remove(o, &a);
}
std::string read(const Key& k) {  // what resource_read gives: an item's bytes, else the game's own
    const KilnAssetKey a = ak(k);
    std::vector<uint8_t> b(4096);
    size_t n = 0;
    const KilnResult r = op_resource_read(&a, b.data(), b.size(), &n);
    return r == KILN_OK ? std::string(b.begin(), b.begin() + n) : "<result " + std::to_string(r) + ">";
}
std::string by_handle(uint32_t h) {  // what the game's ResourceData hook serves for its handle
    ReadGuard g;
    const ResView* v = g_res.load();
    const Served* sv = v ? v->handle(h) : nullptr;
    return sv ? std::string(reinterpret_cast<const char*>(sv->data), sv->size) : "<not served>";
}
size_t items() {  // kiln.assets' item count, as its status reports it
    const std::string s = store_status_json();
    return std::strtoul(s.c_str() + s.find("\"resources\":") + 12, nullptr, 10);
}
bool logged(size_t from, const std::string& a, const std::string& b) {
    for (size_t i = from; i < g_log.size(); ++i)
        if (g_log[i].find(a) != std::string::npos && g_log[i].find(b) != std::string::npos) return true;
    return false;
}
std::string flag_name(uint32_t f) {
    if (!f) return "no flag";
    std::string s;
    if (f & KILN_ASSET_PUT_NEW) s += "|new";
    if (f & KILN_ASSET_PUT_OVERRIDE) s += "|override";
    if (f & KILN_ASSET_PUT_PIN) s += "|pin";
    return s.substr(1);
}

KilnContentHash kch(const HashK& h) { return KilnContentHash{h.size, h.h0, h.h1, h.h2}; }
std::string blob(const HashK& h) {  // what blob_read gives for a hash Kiln serves
    const KilnContentHash c = kch(h);
    std::vector<uint8_t> b(64);
    size_t n = 0;
    const KilnResult r = op_blob_read(&c, b.data(), b.size(), &n);
    return r == KILN_OK ? std::string(b.begin(), b.begin() + n) : "<result " + std::to_string(r) + ">";
}
std::vector<LedgerEntry> ledger_of(const HashK& h) {
    std::vector<LedgerEntry> r;
    for (const LedgerEntry& e : blob_ledger(nullptr))
        if (e.hash == h) r.push_back(e);
    return r;
}
// The winner as the store decided it before provenance: the last registration of the hash in registration order, where an
// owner's later registration of the same hash replaces its earlier one in place. Kept here as the reference the store must match.
struct Reference {
    struct Reg { KilnOwner owner; std::string bytes; };
    std::vector<Reg> regs;
    void add(KilnOwner o, const std::string& b) {
        for (auto& r : regs) if (r.owner == o) { r.bytes = b; return; }
        regs.push_back({o, b});
    }
    void remove(KilnOwner o) { std::erase_if(regs, [&](const Reg& r) { return r.owner == o; }); }
    std::string winner() const { return regs.empty() ? "<result 2>" : regs.back().bytes; }
};

void blob_provenance(KilnOwner manifest, KilnOwner mod, KilnOwner native) {
    const HashK game{8, 0x11111111, 0x22222222, 0x33333333};  // a game blob three registrations override
    const KilnContentHash gc = kch(game);
    Reference ref;
    uint64_t gen = catalog_generation();
    {
        OriginScope scope(KILN_BLOB_ORIGIN_MANIFEST);  // as load_manifest
        check(op_blob_override(manifest, &gc, "MANIFEST", 8) == KILN_OK, "a manifest override");
    }
    ref.add(manifest, "MANIFEST");
    check(catalog_generation() > gen, "the catalog generation moves on a registration");
    check(op_blob_override_ex(mod, &gc, "MANAGED!", 8, KILN_BLOB_ORIGIN_MANAGED) == KILN_OK, "a managed override (blob_override_ex)");
    ref.add(mod, "MANAGED!");
    check(op_blob_override(native, &gc, "NATIVE!!", 8) == KILN_OK, "a native override (legacy blob_override)");
    ref.add(native, "NATIVE!!");
    auto l = ledger_of(game);
    check(l.size() == 3 && l[0].origin == KILN_BLOB_ORIGIN_MANIFEST && l[1].origin == KILN_BLOB_ORIGIN_MANAGED &&
              l[2].origin == KILN_BLOB_ORIGIN_NATIVE_API && l[0].owner == manifest && l[1].owner == mod && l[2].owner == native &&
              l[0].is_override && l[1].is_override && l[2].is_override && l[0].sequence < l[1].sequence && l[1].sequence < l[2].sequence,
          "three registrations of the hash, each with its owner, origin, rising sequence and override flag");
    check(blob(game) == ref.winner() && blob(game) == "NATIVE!!", "the last registration is served, as before");
    // an owner registers again: in place (its place in the order stays), new sequence and origin
    const uint64_t managed_seq = l[1].sequence;
    check(op_blob_override_ex(mod, &gc, "MANAGED2", 8, KILN_BLOB_ORIGIN_NATIVE_API) == KILN_OK, "the managed owner registers again");
    ref.add(mod, "MANAGED2");
    l = ledger_of(game);
    check(l.size() == 3 && l[1].owner == mod && l[1].origin == KILN_BLOB_ORIGIN_NATIVE_API && l[1].sequence > managed_seq,
          "replaced in place: same place, the new origin, a new sequence");
    check(blob(game) == ref.winner() && blob(game) == "NATIVE!!", "the winner is unchanged by an earlier owner's re-registration");
    gen = catalog_generation();
    check(op_blob_remove(native, &gc) == KILN_OK, "the winner removes its override");
    ref.remove(native);
    check(blob(game) == ref.winner() && blob(game) == "MANAGED2" && ledger_of(game).size() == 2 && catalog_generation() > gen,
          "the next one down is served; the removed registration left the ledger; the generation moved");
    gen = catalog_generation();
    check(op_blob_remove(native, &gc) == KILN_OK && catalog_generation() == gen, "removing nothing moves nothing");
    op_revert_owner(mod);
    ref.remove(mod);
    l = ledger_of(game);
    check(blob(game) == ref.winner() && blob(game) == "MANIFEST" && l.size() == 1 && l[0].origin == KILN_BLOB_ORIGIN_MANIFEST &&
              catalog_generation() > gen,
          "revert_owner takes the owner's registration: the manifest's is served, its origin kept");
    // the external slots never take MANIFEST, GAME or a combination: nothing is added
    const size_t before = blob_ledger(nullptr).size();
    KilnContentHash out{};
    for (uint32_t bad : {0u, (uint32_t)KILN_BLOB_ORIGIN_GAME, (uint32_t)KILN_BLOB_ORIGIN_MANIFEST,
                         (uint32_t)(KILN_BLOB_ORIGIN_MANAGED | KILN_BLOB_ORIGIN_NATIVE_API), 16u})
        check(op_blob_add_ex(mod, "X", 1, &out, bad) == KILN_ERR_INVALID_ARGUMENT &&
                  op_blob_override_ex(mod, &gc, "12345678", 8, bad) == KILN_ERR_INVALID_ARGUMENT,
              "origin " + std::to_string(bad) + " refused on blob_add_ex and blob_override_ex");
    check(blob_ledger(nullptr).size() == before && blob(game) == "MANIFEST", "nothing added, the served bytes unchanged");
    // a new blob through blob_add_ex, then the same bytes from another owner: two registrations, one hash, the later served
    check(op_blob_add_ex(mod, "SAME-BYTES", 10, &out, KILN_BLOB_ORIGIN_MANAGED) == KILN_OK, "a managed blob_add_ex");
    const HashK added{out.size, out.hash0, out.hash1, out.hash2};
    KilnContentHash out2{};
    check(op_blob_add(native, "SAME-BYTES", 10, &out2) == KILN_OK && std::memcmp(&out, &out2, 16) == 0, "the same bytes again: the same hash");
    l = ledger_of(added);
    check(l.size() == 2 && l[0].origin == KILN_BLOB_ORIGIN_MANAGED && !l[0].is_override && l[1].origin == KILN_BLOB_ORIGIN_NATIVE_API &&
              l[1].owner == native && blob(added) == "SAME-BYTES",
          "two registrations of one added hash: MANAGED then NATIVE_API, neither an override");
    // the thread's scope ends with it: the default is NATIVE_API again
    check(current_origin() == KILN_BLOB_ORIGIN_NATIVE_API, "outside a scope the origin is NATIVE_API");
    op_revert_owner(native);
    op_revert_owner(mod);
    op_revert_owner(manifest);
}

// ---- the content blob catalog (0.2.0-dev.28): the ABI layouts, then the snapshot rules -----------------------------
static_assert(sizeof(KilnBlobCatalogInfo) == 32 && alignof(KilnBlobCatalogInfo) == 8, "KilnBlobCatalogInfo: 32 bytes, align 8");
static_assert(offsetof(KilnBlobCatalogInfo, generation) == 8 && offsetof(KilnBlobCatalogInfo, total) == 16 &&
              offsetof(KilnBlobCatalogInfo, flags) == 24 && offsetof(KilnBlobCatalogInfo, reason) == 28, "KilnBlobCatalogInfo offsets");
static_assert(sizeof(KilnBlobCatalogEntry) == 48 && alignof(KilnBlobCatalogEntry) == 8, "KilnBlobCatalogEntry: 48 bytes, align 8");
static_assert(offsetof(KilnBlobCatalogEntry, hash) == 8 && offsetof(KilnBlobCatalogEntry, origins) == 24 &&
              offsetof(KilnBlobCatalogEntry, selected_origin) == 28 && offsetof(KilnBlobCatalogEntry, selected_owner) == 32 &&
              offsetof(KilnBlobCatalogEntry, selected_sequence) == 40, "KilnBlobCatalogEntry offsets");

KilnBlobCatalogInfo cat_info() {
    KilnBlobCatalogInfo i{};
    i.size = sizeof i;
    return i;
}
std::vector<KilnBlobCatalogEntry> cat_all(KilnHandle h, uint64_t total) {
    std::vector<KilnBlobCatalogEntry> all(total);
    size_t n = 0;
    if (total && op_catalog_read(h, 0, all.data(), sizeof(KilnBlobCatalogEntry), all.size(), &n) != KILN_OK) all.clear();
    all.resize(n);
    return all;
}
const KilnBlobCatalogEntry* cat_find(const std::vector<KilnBlobCatalogEntry>& v, const HashK& h) {
    for (const auto& e : v)
        if (e.hash.size == h.size && e.hash.hash0 == h.h0 && e.hash.hash1 == h.h1 && e.hash.hash2 == h.h2) return &e;
    return nullptr;
}
bool cat_sorted(const std::vector<KilnBlobCatalogEntry>& v) {
    for (size_t i = 1; i < v.size(); ++i) {
        const auto& a = v[i - 1].hash;
        const auto& b = v[i].hash;
        const auto ka = std::make_tuple(a.size, a.hash0, a.hash1, a.hash2), kb = std::make_tuple(b.size, b.hash0, b.hash1, b.hash2);
        if (!(ka < kb)) return false;
    }
    return true;
}
std::vector<HashK> game_index(size_t n, uint32_t salt) {  // n distinct game hashes, unsorted (the catalog sorts)
    std::vector<HashK> v(n);
    for (size_t i = 0; i < n; ++i) v[i] = HashK{uint32_t(1000 + (i * 7919) % 50000), uint32_t(i * 2654435761u) ^ salt, uint32_t(i), 0x5eed};
    return v;
}

void blob_catalog(KilnOwner manifest, KilnOwner mod, KilnOwner native) {
    const int failed_before = g_fail;
    KilnHandle h = 99;
    KilnBlobCatalogInfo info = cat_info();
    // arguments
    check(op_catalog_open(0, 0, &h, &info) == KILN_ERR_INVALID_ARGUMENT && h == 0, "owner 0 refused");
    check(op_catalog_open(mod, 2, &h, &info) == KILN_ERR_INVALID_ARGUMENT, "an unknown mode refused");
    check(op_catalog_open(mod, 0, nullptr, &info) == KILN_ERR_INVALID_ARGUMENT && op_catalog_open(mod, 0, &h, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "a NULL handle or info refused");
    info.size = 31;
    check(op_catalog_open(mod, 0, &h, &info) == KILN_ERR_INVALID_ARGUMENT && info.size == 31 && info.status == 0, "info.size 31 refused, info untouched");
    // before the game's index is readable: the default open is NOT_READY with no handle; registrations-only works, incomplete
    g_fake_index_bad_alloc = true;
    bool allocation_refused = false;
    try {
        info = cat_info();
        allocation_refused = op_catalog_open(mod, 0, &h, &info) == KILN_ERR_BUFFER_TOO_SMALL && h == 0 &&
            info.status == KILN_BLOB_CATALOG_LIMIT_EXCEEDED && info.reason == KILN_BLOB_CATALOG_REASON_MEMORY_BUDGET;
    } catch (const std::bad_alloc&) { }
    g_fake_index_bad_alloc = false;
    check(allocation_refused, "catalog allocation failure refuses without escaping the native API");
    const HashK g_over{64, 0xa0, 1, 1}, g_only{32, 0xa1, 2, 2};
    const KilnContentHash over = kch(g_over);
    {
        OriginScope scope(KILN_BLOB_ORIGIN_MANIFEST);
        check(op_blob_override(manifest, &over, std::string(64, 'M').data(), 64) == KILN_OK, "a manifest override of a game blob");
    }
    KilnContentHash added{};
    check(op_blob_add_ex(mod, "MANAGED-ADDITION", 16, &added, KILN_BLOB_ORIGIN_MANAGED) == KILN_OK, "a managed addition");
    KilnContentHash again{};
    check(op_blob_add(native, "MANAGED-ADDITION", 16, &again) == KILN_OK && std::memcmp(&added, &again, 16) == 0,
          "the same hash registered twice (a native owner adds the same bytes)");
    const HashK a1{added.size, added.hash0, added.hash1, added.hash2};
    g_fake_index = GameIndex::not_ready;
    info = cat_info();
    h = 99;
    check(op_catalog_open(mod, KILN_BLOB_CATALOG_REQUIRE_COMPLETE, &h, &info) == KILN_ERR_UNAVAILABLE && h == 0 &&
              info.status == KILN_BLOB_CATALOG_NOT_READY && info.reason == KILN_BLOB_CATALOG_REASON_GAME_NOT_READY && info.total == 0,
          "open before the game's index is ready: NOT_READY, game-not-ready, no handle");
    info = cat_info();
    check(op_catalog_open(mod, KILN_BLOB_CATALOG_REGISTRATIONS_ONLY, &h, &info) == KILN_OK && h != 0 &&
              info.status == KILN_BLOB_CATALOG_INCOMPLETE && info.flags == KILN_BLOB_CATALOG_REGISTRATIONS_COMPLETE && info.total == 2,
          "registrations only: INCOMPLETE, exactly REGISTRATIONS_COMPLETE, the two registered hashes");
    auto regs = cat_all(h, info.total);
    const auto* ro = cat_find(regs, g_over);
    check(regs.size() == 2 && ro && ro->origins == KILN_BLOB_ORIGIN_MANIFEST && !(ro->flags & KILN_BLOB_CATALOG_OVERRIDDEN),
          "registrations only names no GAME origin and no override (it does not read the game's index)");
    check(op_catalog_close(h) == KILN_OK && op_catalog_close(h) == KILN_ERR_NOT_FOUND, "close, then a second close is NOT_FOUND");
    // the game's index readable: base entries + manifest override + managed addition + the same hash twice
    g_fake_keys = {g_only, g_over, HashK{32, 0x01, 0, 0}, HashK{16, 0xff, 0, 0}};
    g_fake_index = GameIndex::ok;
    info = cat_info();
    check(op_catalog_open(mod, KILN_BLOB_CATALOG_REQUIRE_COMPLETE, &h, &info) == KILN_OK && h != 0 && info.status == KILN_BLOB_CATALOG_COMPLETE &&
              info.flags == (KILN_BLOB_CATALOG_GAME_COMPLETE | KILN_BLOB_CATALOG_REGISTRATIONS_COMPLETE) && info.reason == 0 && info.total == 5,
          "complete: four game blobs and one added hash");
    const KilnHandle first = h;
    const KilnBlobCatalogInfo first_info = info;
    auto all = cat_all(h, info.total);
    check(all.size() == 5 && cat_sorted(all), "five entries, sorted by (size, hash0, hash1, hash2)");
    const auto* e_over = cat_find(all, g_over);
    const auto* e_only = cat_find(all, g_only);
    const auto* e_add = cat_find(all, a1);
    check(e_over && e_over->size == 48 && e_over->origins == (KILN_BLOB_ORIGIN_GAME | KILN_BLOB_ORIGIN_MANIFEST) &&
              e_over->selected_origin == KILN_BLOB_ORIGIN_MANIFEST && e_over->selected_owner == manifest && e_over->selected_sequence != 0 &&
              e_over->flags == KILN_BLOB_CATALOG_OVERRIDDEN,
          "the overridden game blob keeps GAME, adds MANIFEST, the manifest's registration is served, OVERRIDDEN");
    check(e_only && e_only->origins == KILN_BLOB_ORIGIN_GAME && e_only->selected_origin == KILN_BLOB_ORIGIN_GAME &&
              e_only->selected_owner == 0 && e_only->selected_sequence == 0 && e_only->flags == 0,
          "a game-only blob: GAME, the game's bytes, owner 0, sequence 0");
    check(e_add && e_add->origins == (KILN_BLOB_ORIGIN_MANAGED | KILN_BLOB_ORIGIN_NATIVE_API) &&
              e_add->selected_origin == KILN_BLOB_ORIGIN_NATIVE_API && e_add->selected_owner == native && e_add->flags == 0,
          "the hash registered twice: both origins, the later (native) registration served, not GAME, not overridden");
    check(blob(a1) == "MANAGED-ADDITION" && blob(g_over) == std::string(64, 'M'), "the served bytes are the catalog's winners");
    // a second open at the same generation shares the snapshot; a registration moves the generation, the open one stays
    KilnHandle shared = 0;
    info = cat_info();
    check(op_catalog_open(native, 0, &shared, &info) == KILN_OK && shared != first && info.generation == first_info.generation &&
              info.total == first_info.total,
          "a second open at the same generation: a new handle, the same generation and total");
    const HashK later{8, 0xb0, 3, 3};
    const KilnContentHash later_c = kch(later);
    check(op_blob_override_ex(mod, &later_c, "LATER!!!", 8, KILN_BLOB_ORIGIN_MANAGED) == KILN_OK && catalog_generation() > first_info.generation,
          "a registration while the snapshot is open moves the catalog's generation");
    check(cat_all(first, first_info.total).size() == 5 && !cat_find(cat_all(first, first_info.total), later) &&
              std::memcmp(cat_all(first, 5).data(), all.data(), 5 * sizeof(KilnBlobCatalogEntry)) == 0,
          "the open snapshot is unchanged: same entries, the new hash not in it");
    info = cat_info();
    KilnHandle newer = 0;
    check(op_catalog_open(mod, 0, &newer, &info) == KILN_OK && info.generation > first_info.generation && info.total == 6 &&
              cat_find(cat_all(newer, 6), later),
          "a new open: a newer generation with the new hash");
    // paging
    std::vector<uint8_t> page(3 * 64, 0xAB);
    size_t n = 99;
    check(op_catalog_read(first, 5, reinterpret_cast<KilnBlobCatalogEntry*>(page.data()), 64, 3, &n) == KILN_OK && n == 0 && page[0] == 0xAB,
          "first == total: 0 written, nothing touched");
    check(op_catalog_read(first, 6, reinterpret_cast<KilnBlobCatalogEntry*>(page.data()), 64, 3, &n) == KILN_ERR_INVALID_ARGUMENT && n == 0,
          "first > total refused");
    check(op_catalog_read(first, 0, reinterpret_cast<KilnBlobCatalogEntry*>(page.data()), 47, 3, &n) == KILN_ERR_INVALID_ARGUMENT,
          "an entry_size below 48 refused");
    check(op_catalog_read(first, 0, nullptr, 48, 3, &n) == KILN_ERR_INVALID_ARGUMENT && op_catalog_read(first, 0, nullptr, 48, 0, &n) == KILN_OK && n == 0 &&
              op_catalog_read(first, 0, reinterpret_cast<KilnBlobCatalogEntry*>(page.data()), 48, 1, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "out NULL with cap > 0, or written NULL, refused; cap 0 reads nothing");
    check(op_catalog_read(first, 3, reinterpret_cast<KilnBlobCatalogEntry*>(page.data()), 64, 3, &n) == KILN_OK && n == 2 &&
              std::memcmp(page.data(), &all[3], 48) == 0 && std::memcmp(page.data() + 64, &all[4], 48) == 0 &&
              std::all_of(page.begin() + 48, page.begin() + 64, [](uint8_t b) { return b == 0; }) &&
              std::all_of(page.begin() + 112, page.begin() + 128, [](uint8_t b) { return b == 0; }) && page[128] == 0xAB,
          "a 64-byte stride: the last two entries, their trailing 16 bytes zeroed, nothing past them written");
    check(op_catalog_read(12345, 0, reinterpret_cast<KilnBlobCatalogEntry*>(page.data()), 48, 1, &n) == KILN_ERR_NOT_FOUND, "an unknown handle: NOT_FOUND");
    // the index unreadable, unsupported, too big; the content hooks off
    g_fake_index = GameIndex::unreadable;
    info = cat_info();
    op_blob_remove(mod, &later_c);  // a new generation: no snapshot to share
    check(op_catalog_open(mod, 0, &h, &info) == KILN_ERR_UNAVAILABLE && h == 0 && info.status == KILN_BLOB_CATALOG_NOT_READY &&
              info.reason == KILN_BLOB_CATALOG_REASON_UNREADABLE_MAP,
          "an index that faults or moves while copied: NOT_READY, unreadable-map, no handle (never a partial snapshot)");
    g_fake_index = GameIndex::unsupported;
    check(op_catalog_open(mod, 0, &h, &info) == KILN_ERR_UNAVAILABLE && h == 0 && info.status == KILN_BLOB_CATALOG_UNAVAILABLE &&
              info.reason == KILN_BLOB_CATALOG_REASON_UNSUPPORTED_TABLE,
          "an index laid out otherwise: UNAVAILABLE, unsupported-table");
    g_fake_index = GameIndex::ok;
    g_fake_total = 1000001;
    check(op_catalog_open(mod, 0, &h, &info) == KILN_ERR_BUFFER_TOO_SMALL && h == 0 && info.status == KILN_BLOB_CATALOG_LIMIT_EXCEEDED &&
              info.reason == KILN_BLOB_CATALOG_REASON_ENTRY_BUDGET,
          "over 1,000,000 entries: LIMIT_EXCEEDED, entry budget, no handle (never truncated)");
    g_fake_total = 0;
    g_fake_content = false;
    check(op_catalog_open(mod, 1, &h, &info) == KILN_ERR_UNAVAILABLE && h == 0 && info.status == KILN_BLOB_CATALOG_UNAVAILABLE,
          "the content hooks off: UNAVAILABLE in either mode");
    g_fake_content = true;
    // 64 handles at most
    std::vector<KilnHandle> many;
    for (;;) {
        KilnHandle x = 0;
        info = cat_info();
        if (op_catalog_open(mod, 0, &x, &info) != KILN_OK) break;
        many.push_back(x);
    }
    check(many.size() + 3 == 64 && info.status == KILN_BLOB_CATALOG_LIMIT_EXCEEDED && info.reason == KILN_BLOB_CATALOG_REASON_MEMORY_BUDGET,
          "the 65th handle is refused: LIMIT_EXCEEDED (" + std::to_string(many.size() + 3) + " open)");
    // the owner's revert closes its handles; another owner's stay
    op_revert_owner(mod);
    check(op_catalog_read(first, 0, reinterpret_cast<KilnBlobCatalogEntry*>(page.data()), 48, 1, &n) == KILN_ERR_NOT_FOUND &&
              op_catalog_read(many[0], 0, reinterpret_cast<KilnBlobCatalogEntry*>(page.data()), 48, 1, &n) == KILN_ERR_NOT_FOUND &&
              op_catalog_read(shared, 0, reinterpret_cast<KilnBlobCatalogEntry*>(page.data()), 48, 1, &n) == KILN_OK && n == 1,
          "revert_owner closes that owner's handles only");
    check(op_catalog_close(shared) == KILN_OK, "the other owner closes its own");
    // Deterministic interleaving: an open has started copying the index when its owner is reverted.
    // The revert must also cancel the handle that has not been published yet.
    catalog_changed(kChangeReady);  // force a build rather than reuse an existing snapshot
    g_index_copy = [=] { op_revert_owner(mod); };
    info = cat_info();
    h = 99;
    const KilnResult interrupted = op_catalog_open(mod, 0, &h, &info);
    g_index_copy = {};
    check(interrupted == KILN_ERR_REVOKED && h == 0 && info.status == KILN_BLOB_CATALOG_UNAVAILABLE,
          "owner revert during open cancels the unpublished handle");
    if (h) op_catalog_close(h);
    info = cat_info();
    check(op_catalog_open(mod, 0, &h, &info) == KILN_OK && op_catalog_close(h) == KILN_OK,
          "an explicit revert permits a later open by the same live owner");
    info = cat_info();
    op_catalog_open(mod, 0, &h, &info);
    if (g_owner_retiring) g_owner_retiring(mod, g_owner_retiring_user);  // the core's raw owner_revoke notification
    check(g_owner_retiring && op_catalog_read(h, 0, reinterpret_cast<KilnBlobCatalogEntry*>(page.data()), 48, 1, &n) == KILN_ERR_NOT_FOUND,
          "raw owner revoke closes catalog handles without a managed Retiring handler");
    op_catalog_close(h);
    info = cat_info();
    h = 99;
    check(op_catalog_open(mod, 0, &h, &info) == KILN_ERR_REVOKED && h == 0,
          "a revoked owner cannot publish another handle after its cleanup callback");
    if (h) op_catalog_close(h);
    // 128 MiB for every distinct snapshot held: two of 999,000 entries fit (96 MB), a third does not
    g_fake_keys = game_index(999000, 1);
    std::vector<KilnHandle> big;
    for (int i = 0; i < 3; ++i) {
        KilnContentHash x{};
        op_blob_add(native, ("STEP" + std::to_string(i)).c_str(), 5, &x);  // a new generation each time: three distinct snapshots
        KilnHandle b = 0;
        info = cat_info();
        const KilnResult r = op_catalog_open(native, 0, &b, &info);
        if (i < 2) check(r == KILN_OK && info.total > 999000, "a large snapshot " + std::to_string(i + 1) + " opens (" + std::to_string(info.total) + " entries)");
        else check(r == KILN_ERR_BUFFER_TOO_SMALL && b == 0 && info.status == KILN_BLOB_CATALOG_LIMIT_EXCEEDED &&
                       info.reason == KILN_BLOB_CATALOG_REASON_MEMORY_BUDGET,
                   "a third distinct one would hold more than 128 MiB: LIMIT_EXCEEDED, memory budget");
        if (b) big.push_back(b);
    }
    // Hold a read's reference after its last handle closes: those bytes still count against the global budget.
    bool read_budget_refused = false;
    g_catalog_read_copy = [&] {
        op_catalog_close(big[0]);
        KilnContentHash x{};
        op_blob_add(native, "READ-IN-FLIGHT", 14, &x);
        KilnHandle next = 0;
        auto next_info = cat_info();
        read_budget_refused = op_catalog_open(native, 0, &next, &next_info) == KILN_ERR_BUFFER_TOO_SMALL && next == 0 &&
                              next_info.reason == KILN_BLOB_CATALOG_REASON_MEMORY_BUDGET;
        if (next) op_catalog_close(next);
    };
    KilnBlobCatalogEntry held_entry{};
    check(big.size() == 2 && op_catalog_read(big[0], 0, &held_entry, sizeof held_entry, 1, &n) == KILN_OK && n == 1 && read_budget_refused,
          "a closed snapshot retained by a page copy still counts against 128 MiB");
    g_catalog_read_copy = {};
    info = cat_info();
    check(op_catalog_open(native, 0, &h, &info) == KILN_OK && op_catalog_close(h) == KILN_OK,
          "the page copy releases its snapshot budget when it finishes");
    for (KilnHandle b : big) op_catalog_close(b);
    // a close (and an owner's revert) while another thread copies pages: the copy finishes on its own reference
    g_fake_keys = game_index(60000, 2);
    bool torn = false;
    int copies = 0;
    for (int round = 0; round < 40; ++round) {
        KilnHandle c = 0;
        info = cat_info();
        if (op_catalog_open(manifest, 0, &c, &info) != KILN_OK) { torn = true; break; }
        const uint64_t total = info.total;
        std::thread reader([&, c, total] {
            std::vector<KilnBlobCatalogEntry> pg(4096);
            for (uint64_t at = 0;;) {
                size_t got = 0;
                if (op_catalog_read(c, at, pg.data(), sizeof(KilnBlobCatalogEntry), pg.size(), &got) != KILN_OK) return;  // closed: fine
                for (size_t i = 0; i < got; ++i) torn |= pg[i].size != 48;
                ++copies;
                at += got;
                if (at >= total) at = 0;
            }
        });
        std::this_thread::sleep_for(std::chrono::microseconds(200 * (round % 5)));
        if (round % 2) op_catalog_close(c);
        else op_revert_owner(manifest);
        reader.join();
    }
    check(!torn && copies > 0, "40 closes and reverts during page copies: every copied entry whole (" + std::to_string(copies) + " pages)");
    g_fake_keys.clear();
    g_fake_index = GameIndex::not_ready;
    op_revert_owner(native);
    if (g_fail == failed_before) std::puts("PASS assets.catalog-snapshot");
}

// ---- a native owner the core revokes without revert_owner (kiln.hooks' owner-retiring observer) ----------------------------
bool wait_for(const std::function<bool()>& done, int ms = 10000) {
    for (int i = 0; i < ms; ++i) {
        if (done()) return true;
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }
    return done();
}
bool settle() { return wait_for([] { return store_cleanup_idle(); }); }  // the deferred revert done, no cleanup thread left
void revoke(KilnOwner o) { g_owner_retiring(o, g_owner_retiring_user); }  // what the core's owner_revoke calls
bool in_content(const HashK& h) {  // the content snapshot the hooks serve from lists the hash
    ReadGuard g;
    const ContentSnap* cs = g_content.load();
    return cs && cs->entries.count(h);
}
size_t ledger_count(KilnOwner o) {
    size_t n = 0;
    for (const LedgerEntry& e : blob_ledger(nullptr)) n += e.owner == o;
    return n;
}
HashK hk(const KilnContentHash& c) { return HashK{c.size, c.hash0, c.hash1, c.hash2}; }
// The registrations-only catalog `reader` opens now: every entry.
std::vector<KilnBlobCatalogEntry> catalog_now(KilnOwner reader) {
    KilnHandle h = 0;
    KilnBlobCatalogInfo info = cat_info();
    if (op_catalog_open(reader, KILN_BLOB_CATALOG_REGISTRATIONS_ONLY, &h, &info) != KILN_OK) return {};
    auto v = cat_all(h, info.total);
    op_catalog_close(h);
    return v;
}
bool catalog_names(const std::vector<KilnBlobCatalogEntry>& v, KilnOwner o) {
    return std::any_of(v.begin(), v.end(), [&](const KilnBlobCatalogEntry& e) { return e.selected_owner == o; });
}

void owner_revoked_without_revert(KilnOwner other, const Key& game_key, uint32_t game_key_handle, const std::string& game_bytes,
                                  const Key& icon_key) {
    const int failed_before = g_fail;
    catalog_start();  // kiln_plugin_main subscribes the observer
    check(g_owner_retiring != nullptr && settle(), "the store's cleanup observes native owner revocation");
    g_fake_index = GameIndex::not_ready;

    // A native owner overrides a game blob another owner overrode first (the later registration is served), adds a blob, overrides a
    // game resource and registers an icon; the other owner keeps a blob of its own.
    const KilnOwner gone = 41;
    const HashK game{8, 0x77, 0x88, 0x99};
    const KilnContentHash gc = kch(game);
    KilnContentHash other_own{}, gone_new{};
    check(op_blob_override(other, &gc, "OTHER!!!", 8) == KILN_OK && op_blob_add(other, "OTHER-OWN-BLOB", 14, &other_own) == KILN_OK,
          "another owner overrides the game blob and adds one");
    check(op_blob_override(gone, &gc, "GONE!!!!", 8) == KILN_OK && blob(game) == "GONE!!!!", "the native owner's later override is served");
    check(op_blob_add(gone, "GONE-NEW-BLOB", 13, &gone_new) == KILN_OK && blob(hk(gone_new)) == "GONE-NEW-BLOB", "it adds a blob");
    check(put(gone, game_key, "GONE-RES", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && by_handle(game_key_handle) == "GONE-RES",
          "it overrides a game resource");
    Rgba img;
    img.w = img.h = 1;
    img.px = {9, 8, 7, 6};
    check(op_icon_register(gone, icon_key.g, img) == KILN_OK && op_icon_state(icon_key.g) == KILN_ICON_PENDING, "it registers an icon");
    check(ledger_count(gone) == 3 && catalog_names(catalog_now(other), gone), "the ledger and a catalog snapshot list it (3 blobs)");
    const size_t items_before = items();
    const uint64_t gen = catalog_generation();

    // The core revokes it while a hook's reader is inside the snapshots: the callback returns at once, the revert waits.
    std::atomic<bool> holding{false}, release{false}, returned{false};
    std::thread reader([&] {
        ReadGuard g;
        holding = true;
        while (!release.load()) std::this_thread::yield();
    });
    wait_for([&] { return holding.load(); });
    std::thread revoker([&] {
        revoke(gone);
        returned = true;
    });
    const bool quick = wait_for([&] { return returned.load(); }, 5000);
    const bool pending = !store_cleanup_idle();
    release = true;  // (only now: a store call from here would wait for the cleanup thread, which waits for the reader)
    reader.join();
    revoker.join();
    check(quick, "the owner-retiring callback returns while a reader holds a snapshot (it does not wait)");
    check(pending, "the revert is still pending while the reader is inside (it runs on the cleanup thread, not in the callback)");
    check(settle(), "the deferred revert runs with no further store call (the cleanup thread)");

    // After the deferred step.
    check(blob(game) == "OTHER!!!" && in_content(game), "the other owner's override of the game blob is served again");
    check(!in_content(hk(gone_new)) && blob(hk(gone_new)) == "<result 2>", "the revoked owner's own blob is not served");
    check(by_handle(game_key_handle) == "<not served>" && read(game_key) == game_bytes, "the game's own resource bytes are served again");
    check(op_icon_state(icon_key.g) == KILN_ICON_NONE, "its icon is gone");
    check(ledger_count(gone) == 0 && items() == items_before - 2, "the ledger lists none of its blobs; its resource and icon texture are gone");
    check(blob(hk(other_own)) == "OTHER-OWN-BLOB" && ledger_count(other) == 2, "the other owner's blobs are untouched");
    check(catalog_generation() == gen + 1, "the catalog generation moved once (" + std::to_string(catalog_generation() - gen) + ")");
    {
        const auto v = catalog_now(other);
        const auto* e = cat_find(v, game);
        check(!catalog_names(v, gone) && !cat_find(v, hk(gone_new)) && e && e->selected_owner == other,
              "a new catalog snapshot does not list it; the game blob's winner is the other owner");
    }

    // Admission: nothing it calls registers anything any more.
    std::puts("-- 13b: registrations of the revoked owner");
    size_t mark = g_log.size();
    KilnContentHash x{};
    check(op_blob_add(gone, "LATE", 4, &x) == KILN_ERR_REVOKED && op_blob_add_ex(gone, "LATE", 4, &x, KILN_BLOB_ORIGIN_MANAGED) == KILN_ERR_REVOKED,
          "blob_add and blob_add_ex refused with KILN_ERR_REVOKED");
    check(op_blob_override(gone, &gc, "LATE!!!!", 8) == KILN_ERR_REVOKED &&
              op_blob_override_ex(gone, &gc, "LATE!!!!", 8, KILN_BLOB_ORIGIN_NATIVE_API) == KILN_ERR_REVOKED,
          "blob_override and blob_override_ex refused");
    check(put(gone, game_key, "LATE-RES", KILN_ASSET_PUT_OVERRIDE) == KILN_ERR_REVOKED && op_icon_register(gone, icon_key.g, img) == KILN_ERR_REVOKED,
          "resource_put and icon_register refused");
    check(logged(mark, "owner 41 blob", "revoked"), "the refusal is logged with the owner");
    check(ledger_count(gone) == 0 && items() == items_before - 2 && blob(game) == "OTHER!!!" && catalog_generation() == gen + 1,
          "nothing added, nothing served, the generation unchanged");

    // revert_owner after the deferred revert, and before a revocation: harmless either way.
    op_revert_owner(gone);
    check(catalog_generation() == gen + 1 && blob(game) == "OTHER!!!", "an explicit revert_owner after it is a no-op");
    revoke(gone);
    check(settle() && catalog_generation() == gen + 1, "a second revocation notice of the same owner is a no-op");
    const KilnOwner early = 42;
    check(op_blob_override(early, &gc, "EARLY!!!", 8) == KILN_OK && blob(game) == "EARLY!!!", "another native owner overrides the game blob");
    op_revert_owner(early);
    const uint64_t gen2 = catalog_generation();
    revoke(early);
    check(settle() && catalog_generation() == gen2 && blob(game) == "OTHER!!!", "a revert_owner before its revocation: the deferred step finds nothing");

    // With the cleanup thread held: the next store call, and a catalog open, take the revert on themselves.
    std::puts("-- 13c: the next store call does the revert");
    const KilnOwner late = 43;
    KilnContentHash late_new{};
    KilnHandle kept = 0;  // held open: the next open at the same generation would share its snapshot
    KilnBlobCatalogInfo kept_info = cat_info();
    check(op_blob_add(late, "LATE-OWNER-BLOB", 15, &late_new) == KILN_OK &&
              op_catalog_open(other, KILN_BLOB_CATALOG_REGISTRATIONS_ONLY, &kept, &kept_info) == KILN_OK &&
              catalog_names(cat_all(kept, kept_info.total), late),
          "a native owner adds a blob; an open snapshot at this generation lists it");
    g_hold_cleanup = true;
    revoke(late);
    const bool held = wait_for([] { return g_cleanup_held.load() == 1; });
    check(held && !store_cleanup_idle() && in_content(hk(late_new)), "revoked; the cleanup thread is held; its bytes are still served meanwhile");
    check(!catalog_names(catalog_now(other), late), "a catalog open after the mark does the revert first: the shared snapshot is not reused");
    check(!in_content(hk(late_new)) && ledger_count(late) == 0, "and its blob is no longer served");
    op_catalog_close(kept);
    g_hold_cleanup = false;
    check(settle(), "the released cleanup thread finds nothing left");
    const KilnOwner later = 44;
    KilnContentHash later_new{};
    check(op_blob_add(later, "LATER-OWNER-BLOB", 16, &later_new) == KILN_OK, "another native owner adds a blob");
    g_hold_cleanup = true;
    revoke(later);
    wait_for([] { return g_cleanup_held.load() == 1; });
    const uint64_t gen3 = catalog_generation();
    check(op_blob_remove(other, &other_own) == KILN_OK && !in_content(hk(later_new)) && catalog_generation() == gen3 + 2,
          "another owner's store call reverts it first (one generation step for the revert, one for the removal)");
    g_hold_cleanup = false;
    check(settle(), "the released cleanup thread finds nothing left");

    // A registration racing the mark: never survives the cleanup.
    std::puts("-- 13d: registrations racing the revocation");
    int survivors = 0, raced = 0, accepted_total = 0;
    for (int round = 0; round < 200; ++round) {
        const KilnOwner o = 1000 + round;
        std::vector<HashK> blobs;
        std::vector<Key> keys;
        std::atomic<bool> go{false};
        std::thread writer([&] {
            while (!go.load()) std::this_thread::yield();
            for (int i = 0; i < 400; ++i) {  // until refused (bounded: a store that never refuses fails below instead of hanging)
                const std::string bytes = "RACE-" + std::to_string(round) + "-" + std::to_string(i);
                if (i % 3 == 2) {
                    char guid[40];
                    std::snprintf(guid, sizeof guid, "77777777-0000-0000-%04d-%012d", round, i);
                    const Key k = key(guid, 0x12345678u);
                    if (put(o, k, bytes, KILN_ASSET_PUT_NEW) != KILN_OK) return;
                    keys.push_back(k);
                } else {
                    KilnContentHash h{};
                    if (op_blob_add(o, bytes.data(), bytes.size(), &h) != KILN_OK) return;
                    blobs.push_back(hk(h));
                }
            }
        });
        go = true;
        std::this_thread::sleep_for(std::chrono::microseconds(37 * (round % 11)));
        revoke(o);
        writer.join();
        if (!settle()) {
            ++survivors;
            continue;
        }
        accepted_total += static_cast<int>(blobs.size() + keys.size());
        raced += !blobs.empty() || !keys.empty();
        for (const HashK& h : blobs) survivors += in_content(h) || blob(h) != "<result 2>";
        for (const Key& k : keys) survivors += read(k) != "<result 2>";
        survivors += static_cast<int>(ledger_count(o));
    }
    check(survivors == 0 && raced > 0, "200 rounds of registrations racing the mark: none survives (" + std::to_string(accepted_total) +
                                           " accepted before the mark in " + std::to_string(raced) + " rounds, all reverted)");
    check(blob(game) == "OTHER!!!" && ledger_count(other) == 1, "the other owner's registrations untouched by all of it");
    op_revert_owner(other);
    if (g_fail == failed_before) std::puts("PASS assets.revoked-owner-cleanup");
}

const char* kGraphGuid = "21319e83-5087-4fff-8795-22997843649e";
const char* kGraphKeyText = "21319e83-5087-4fff-8795-22997843649e:keen::anim_graph::runtime_graph::AnimationGraphResource2_0:0";
constexpr uint32_t kGraphHandle = 100, kOtherGraphHandle = 101, kItemHandle = 102, kIconHandle = 103;
}  // namespace

// kiln.ui reads the game's UI font through blob_read, the first time a Kiln page in the game's look opens (the mod
// manager): two blobs of about 85 KB, each in one of the game's ~1 GB enshrouded_NNN.dat containers. blob_read read the
// whole container into memory to copy one blob out: about 2 GB from a hard disk, 24.6 s in a player's log between the
// page opening and "the game's UI font loaded" (GitHub #39, Nexus 179900169: the game fell out of borderless fullscreen
// on the first open). The made-up container is 64 MiB; the blob is 85 000 bytes near its end.
void game_blob_range() {
    using kiln_test_fs::bytes_read;
    constexpr uint64_t kContainer = 64ull << 20, kOffset = (40ull << 20) + 123;
    constexpr uint32_t kSize = 85000;
    kiln_test_fs::files.push_back({L"C:\\Game\\enshrouded_000.dat", kContainer});
    kiln_test_fs::files.push_back({L"C:\\Game\\enshrouded_001.dat", kOffset + 10});  // shorter than the blob's end
    g_fake_containers = {"C:\\Game\\enshrouded_000.dat", "C:\\Game\\enshrouded_001.dat", "C:\\Game\\enshrouded_002.dat"};
    const KilnContentHash font{kSize, 0xF0F0F0F0u, 0x12345678u, 0x9ABCDEF0u};
    const KilnContentHash cut{kSize, 0x0BADF00Du, 1, 2}, gone{kSize, 0xDEADBEEFu, 3, 4};
    g_fake_game_blobs[{font.size, font.hash0, font.hash1, font.hash2}] = GameBlob{kOffset, 0};
    g_fake_game_blobs[{cut.size, cut.hash0, cut.hash1, cut.hash2}] = GameBlob{kOffset, 1};
    g_fake_game_blobs[{gone.size, gone.hash0, gone.hash1, gone.hash2}] = GameBlob{kOffset, 2};  // no such file

    std::vector<uint8_t> buf(kSize);
    size_t n = 0;
    bytes_read = 0;
    const auto t0 = std::chrono::steady_clock::now();
    const KilnResult r = op_blob_read(&font, buf.data(), buf.size(), &n);
    const auto ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
    bool same = r == KILN_OK && n == kSize;
    for (uint32_t i = 0; same && i < kSize; ++i) same = buf[i] == kiln_test_fs::byte_at(kOffset + i);
    check(same, "a game blob's bytes are the container's at its offset (result " + std::to_string(r) + ", " + std::to_string(n) + " bytes)");
    const uint64_t read_once = bytes_read;
    check(read_once == kSize, "a game blob reads its own " + std::to_string(kSize) + " bytes of a " + std::to_string(kContainer) +
                                  "-byte container, not the container (" + std::to_string(read_once) + " bytes read, " +
                                  std::to_string(static_cast<int>(ms)) + " ms here; a whole container of the game is ~1 GB, "
                                  "about 10 s from a hard disk at 100 MB/s)");

    // the size query (no buffer) answers the size and reads nothing
    bytes_read = 0;
    n = 0;
    const KilnResult query = op_blob_read(&font, nullptr, 0, &n);
    check(query == KILN_ERR_BUFFER_TOO_SMALL && n == kSize && bytes_read == 0,
          "a size query answers the blob's size and reads nothing (" + std::to_string(bytes_read) + " bytes read)");
    // as before: a blob past its container's end is not found, a container that cannot be opened is an internal error
    bytes_read = 0;
    const KilnResult past = op_blob_read(&cut, buf.data(), buf.size(), &n);
    check(past == KILN_ERR_NOT_FOUND && bytes_read == 0,
          "a blob past its container's end is not found, and nothing is read for it (" + std::to_string(bytes_read) + " bytes read)");
    check(op_blob_read(&gone, buf.data(), buf.size(), &n) == KILN_ERR_INTERNAL, "a container that cannot be opened: internal error");
    // off the game's threads (the item icon worker, the names task): the resident read never asks the game for its content
    // index itself; blob_read as before may (the game's own threads)
    g_fake_lazy_asks = g_fake_resident_asks = 0;
    const KilnResult resident = op_blob_read(&font, buf.data(), buf.size(), &n, true);
    check(resident == KILN_OK && g_fake_resident_asks == 1 && g_fake_lazy_asks == 0,
          "blob_read_resident finds a game blob without the content map's lazy accessor");
    (void)op_blob_read(&font, buf.data(), buf.size(), &n);
    check(g_fake_lazy_asks == 1, "blob_read may still ask the accessor (its callers run on the game's threads)");
    bool closed = true;
    for (const auto& o : kiln_test_fs::opens) closed = closed && o.closed;
    check(closed, "every container opened is closed again");
}

// assets.json's blob "hash" and the dump's "blob:" spec: <size>-<h0>-<h1>-<h2>, the size in decimal and the three words in hex
// (ContentHash.ToString, hash_str). A blob whose hash cannot be read is refused, never served under a key kiln.assets
// derives: the game then asks for the named hash and finds nothing ("Could not find content ... in kfc!", GT's first lab).
void hash_text() {
    HashK h{};
    check(parse_hash("7170-f308b489-d7bff57f-264db8de", &h) && h == HashK{7170, 0xf308b489u, 0xd7bff57fu, 0x264db8deu},
          "parse_hash reads <decimal size>-<h0>-<h1>-<h2>");
    check(parse_hash("4294967295-1-a-FFFFFFFF", &h) && h == HashK{0xffffffffu, 1, 10, 0xffffffffu},
          "parse_hash: the largest size, 1 to 8 hex digits per word, either case");
    check(parse_hash(hash_str(HashK{760390, 1, 2, 3}), &h) && h == HashK{760390, 1, 2, 3}, "parse_hash reads hash_str back");
    for (const char* bad : {"1c02-f308b489-d7bff57f-264db8de", "7170-f308b489-d7bff57f-264db8dex", "7170-f308b489-d7bff57f-264db8de ",
                            " 7170-1-2-3", "+7170-1-2-3", "-7170-1-2-3", "7170-0x1-2-3", "7170-+1-2-3", "7170--1-2", "7170-1-2",
                            "7170-1-2-3-4", "4294967296-1-2-3", "99999999999-1-2-3", "7170-100000000-2-3", "7170-1-2-", "", "-",
                            "7170-1-2-3\n"}) {
        HashK keep{9, 9, 9, 9};
        check(!parse_hash(bad, &keep) && keep == HashK{9, 9, 9, 9}, std::string("parse_hash refuses \"") + bad + "\" and leaves its output");
    }
    // the manifest's rule for a blob entry's "hash"
    std::string text = "7170-f308b489-d7bff57f-264db8de";
    check(blob_hash_refusal("terrain/l6.bin", &text, "\"" + text + "\"", &h).empty() && h.size == 7170, "a blob's hash that reads is served under");
    text = "1c02-f308b489-d7bff57f-264db8de";  // kfc before afa1bece: the size in hex
    const std::string why = blob_hash_refusal("terrain/l6.bin", &text, "\"" + text + "\"", &h);
    check(why == "blob terrain/l6.bin: bad hash \"1c02-f308b489-d7bff57f-264db8de\" (want <decimal size>-<h0>-<h1>-<h2>)",
          "a blob's hash with a hex size is refused, naming the file and the form (" + why + ")");
    check(blob_hash_refusal("a.bin", nullptr, "7170", &h) == "blob a.bin: bad hash 7170 (want <decimal size>-<h0>-<h1>-<h2>)",
          "a blob's hash that is not a string is refused");
    const std::string longer(500, '7');
    check(blob_hash_refusal("a.bin", &longer, "\"" + longer + "\"", &h).size() < 200, "a long bad hash is shortened in the message");
    // shortened between two characters, never inside one: the message goes to kiln.log, the manifest's report and boot's issue as
    // UTF-8. Three-byte characters after the quote put byte 77 inside one.
    std::string euros;
    for (int i = 0; i < 40; ++i) euros += "\xE2\x82\xAC";
    const std::string cut = blob_hash_refusal("a.bin", &euros, "\"" + euros + "\"", &h);
    check(cut.find("\xE2\x82\xAC...") != std::string::npos && cut.find("\xE2\x82...") == std::string::npos &&
              cut.find("\xE2...") == std::string::npos,
          "a long bad hash is shortened at a character boundary");

    // load_manifest's rule for a blob entry, on the parsed entry (blob_hash.h): no "hash" is a new blob, a "hash" that reads is
    // that key, and any other "hash" (not a string, or not the text) refuses the entry
    using nlohmann::json;
    auto entry = [&](const char* text, bool* named, HashK* out) { return blob_entry_hash(json::parse(text), "a.bin", named, out); };
    const std::string want = " (want <decimal size>-<h0>-<h1>-<h2>)";
    bool named = true;
    h = HashK{9, 9, 9, 9};
    check(entry(R"({"kind": "blob", "file": "a.bin"})", &named, &h).empty() && !named && h == HashK{9, 9, 9, 9},
          "a blob entry without a hash is a new blob");
    check(entry(R"({"kind": "blob", "hash": "7170-f308b489-d7bff57f-264db8de", "file": "a.bin"})", &named, &h).empty() && named &&
              h == HashK{7170, 0xf308b489u, 0xd7bff57fu, 0x264db8deu},
          "a blob entry's hash that reads is its key");
    named = false;
    check(entry(R"({"hash": "1c02-f308b489-d7bff57f-264db8de"})", &named, &h) == "blob a.bin: bad hash \"1c02-f308b489-d7bff57f-264db8de\"" + want &&
              named,
          "a blob entry's hash with a hex size refuses the entry");
    check(entry(R"({"hash": "7170-1-2-3 "})", &named, &h) == "blob a.bin: bad hash \"7170-1-2-3 \"" + want, "a hash with a trailing space refuses the entry");
    check(entry(R"({"hash": ""})", &named, &h) == "blob a.bin: bad hash \"\"" + want && named, "an empty hash refuses the entry");
    check(entry(R"({"hash": 7170})", &named, &h) == "blob a.bin: bad hash 7170" + want && named, "a number refuses the entry");
    check(entry(R"({"hash": null})", &named, &h) == "blob a.bin: bad hash null" + want && named, "null refuses the entry, as any value but the text");
    check(entry(R"({"hash": true})", &named, &h) == "blob a.bin: bad hash true" + want, "true refuses the entry");
    check(entry(R"({"hash": [7170, 1, 2, 3]})", &named, &h) == "blob a.bin: bad hash [...]" + want, "an array refuses the entry, shown by its kind");
    check(entry(R"({"hash": {"size": 7170}})", &named, &h) == "blob a.bin: bad hash {...}" + want, "an object refuses the entry, shown by its kind");
    check(entry(R"({"hash": "été"})", &named, &h) == "blob a.bin: bad hash \"\xC3\xA9t\xC3\xA9\"" + want, "a non-ASCII hash is shown as UTF-8");
    // a hash that reads but names another size than the file's: the entry is refused naming both, not as "failed" (kiln-vfxcook
    // up to 31.21 wrote the size in hex, and 0x2820 written as 2820 reads)
    check(blob_size_refusal("a.bin", HashK{10272, 1, 2, 3}, 10272).empty(), "a blob as long as its hash says is served");
    check(blob_size_refusal("cooked/blob.bin", HashK{2820, 1, 2, 3}, 10272) ==
              "blob cooked/blob.bin: its hash says 2820 bytes, the file has 10272 (the size is decimal)",
          "a blob of another length than its hash says is refused naming both");
}

void run_fast_path_and_ebr_tests() {
    // 18. Vanilla override atomic fast-bail, FlatHandleTable growth/precedence, and new-resource type bloom.
    {
        std::puts("-- fast-paths: vanilla override count, flat handle lookup, new-resource type bloom");
        const KilnOwner o_fast = 98;
        const uint32_t t_new = 0x51525354u;
        const uint32_t t_other = 0x13572468u;
        const uint32_t base_van = g_res_vanilla_overrides.load(std::memory_order_acquire);

        // Adding a new (synthetic) resource must NOT bump vanilla override count, and MUST set its type bloom bit.
        const Key nk = key("f1000001-0000-4000-8000-000000000001", t_new);
        const KilnAssetKey nk_k = ak(nk);
        check(op_resource_put(o_fast, &nk_k, "SYNTH", 5, 0) == KILN_OK, "fast-path: put synthetic resource");
        check(g_res_vanilla_overrides.load(std::memory_order_acquire) == base_van,
              "fast-path: synthetic resource does not bump vanilla override count");
        const uint64_t bm = g_res_new_type_bloom.load(std::memory_order_acquire);
        check((bm & type_bloom_mask(t_new)) == type_bloom_mask(t_new),
              "fast-path: new-resource type bloom matches registered new type");

        // Adding 24 vanilla overrides (triggering FlatHandleTable::grow past initial 16 slots and delta adds).
        std::vector<Key> van_keys;
        for (uint32_t i = 0; i < 24; ++i) {
            char gs[40];
            std::snprintf(gs, sizeof gs, "f20000%02x-0000-4000-8000-0000000000%02x", i, i);
            Key vk = key(gs, t_other);
            const uint32_t gh = 40000u + i;
            g_game[vk] = {gh, "ORIG"};
            const KilnAssetKey vkk = ak(vk);
            char payload[16];
            std::snprintf(payload, sizeof payload, "OV-%02u", i);
            check(op_resource_put(o_fast, &vkk, payload, std::strlen(payload), KILN_ASSET_PUT_OVERRIDE) == KILN_OK,
                  "fast-path: put vanilla override");
            van_keys.push_back(vk);
        }
        check(g_res_vanilla_overrides.load(std::memory_order_acquire) == base_van + 24,
              "fast-path: vanilla override count reflects all 24 active vanilla overrides");
        {
            ReadGuard rg;
            const ResView* v = g_res.load(kEbrLoad);
            check(v != nullptr && v->vanilla_handles != nullptr && v->vanilla_handles->count == base_van + 24,
                  "fast-path: ResView flat vanilla handle table holds all overrides");
            bool all_ok = true;
            for (uint32_t i = 0; i < 24; ++i) {
                const Served* sv = v->handle(40000u + i);
                char expect[16];
                std::snprintf(expect, sizeof expect, "OV-%02u", i);
                if (!sv || sv->handle != 40000u + i || sv->size != std::strlen(expect) ||
                    std::memcmp(sv->data, expect, sv->size) != 0) {
                    all_ok = false;
                    break;
                }
            }
            check(all_ok && v->handle(49999u) == nullptr && v->handle(0) == nullptr,
                  "fast-path: flat handle lookup finds every override and misses absent/zero handles");
        }

        // Removing all vanilla overrides restores count to base_van while synthetic handle remains intact.
        for (const Key& vk : van_keys) {
            const KilnAssetKey vkk = ak(vk);
            check(op_resource_remove(o_fast, &vkk) == KILN_OK, "fast-path: remove vanilla override");
        }
        check(g_res_vanilla_overrides.load(std::memory_order_acquire) == base_van,
              "fast-path: vanilla override count returns to baseline after removals");
        {
            ReadGuard rg;
            const ResView* v = g_res.load(kEbrLoad);
            check(v && v->handle(40000u) == nullptr && v->key(nk) != nullptr && v->handle(v->key(nk)->handle) != nullptr,
                  "fast-path: synthetic handle still served after vanilla overrides removed");
        }
        op_revert_owner(o_fast);
    }

    // 19. Per-thread EBR ReadGuard: nested guards, concurrent readers + short-lived exiting threads vs rapid writers.
    {
        std::puts("-- ebr: concurrent per-thread ReadGuard, nesting, and thread-exit slot reuse");
        const KilnOwner o_ebr = 99;
        const uint32_t t_ebr = 0x61626364u;
        const Key ebr_van = key("f3000001-0000-4000-8000-000000000001", t_ebr);
        g_game[ebr_van] = {55001u, "EBR-BASE"};
        const KilnAssetKey ebr_van_k = ak(ebr_van);
        const Key ebr_new = key("f3000002-0000-4000-8000-000000000002", t_ebr);
        const KilnAssetKey ebr_new_k = ak(ebr_new);
        // one owner's new resource, replaced by its overrides under one handle: each version says its own length
        const Key ebr_own = key("f3000003-0000-4000-8000-000000000003", t_ebr);
        const KilnAssetKey ebr_own_k = ak(ebr_own);
        (void)op_resource_put(o_ebr, &ebr_own_k, "\1", 1, KILN_ASSET_PUT_NEW);
        const uint32_t own_handle = [&] {
            ReadGuard g;
            const Served* sv = g_res.load()->key(ebr_own);
            return sv ? sv->handle : 0u;
        }();
        check(own_handle >= kSynthBase, "ebr: an owner's new resource has a handle");

        std::atomic<bool> stop{false};
        std::atomic<uint64_t> read_ops{0};
        std::atomic<bool> bad_read{false};

        auto reader_fn = [&] {
            while (!stop.load(std::memory_order_relaxed)) {
                ReadGuard outer;
                const ResView* v1 = g_res.load(kEbrLoad);
                {
                    ReadGuard inner;  // nested ReadGuard on the same thread must preserve outer epoch
                    const ResView* v2 = g_res.load(kEbrLoad);
                    if (v2) {
                        if (const Served* sv = v2->handle(55001u)) {
                            if (sv->size != 5 || sv->data[0] != 'E') bad_read.store(true, std::memory_order_relaxed);
                        }
                        const Served* own = v2->handle(own_handle);
                        if (!own || own->size == 0 || own->data[0] != own->size || own->data[own->size - 1] != own->size)
                            bad_read.store(true, std::memory_order_relaxed);
                        if (const Served* sv = v2->key(ebr_new)) {
                            if (sv->size != 5 || sv->data[0] != 'N') bad_read.store(true, std::memory_order_relaxed);
                        }
                    }
                }
                // After inner guard exits, outer guard MUST still keep v1 alive!
                if (v1) {
                    (void)v1->handle(55001u);
                    (void)v1->any_keys();
                }
                read_ops.fetch_add(1, std::memory_order_relaxed);
            }
        };

        std::vector<std::thread> readers;
        for (int i = 0; i < 4; ++i) readers.emplace_back(reader_fn);

        // Short-lived threads repeatedly spawn, read under ReadGuard, and exit to exercise slot release + reuse.
        std::thread churn([&] {
            for (int wave = 0; wave < 24 && !stop.load(std::memory_order_relaxed); ++wave) {
                std::thread t([&] {
                    for (int k = 0; k < 32; ++k) {
                        ReadGuard g;
                        if (const ResView* v = g_res.load(kEbrLoad)) (void)v->handle(55001u);
                    }
                });
                t.join();
            }
        });

        for (int iter = 0; iter < 120; ++iter) {
            char vbuf[16];
            std::snprintf(vbuf, sizeof vbuf, "E%04d", iter % 10000);
            char nbuf[16];
            std::snprintf(nbuf, sizeof nbuf, "N%04d", iter % 10000);
            (void)op_resource_put(o_ebr, &ebr_van_k, vbuf, 5, KILN_ASSET_PUT_OVERRIDE);
            (void)op_resource_put(o_ebr, &ebr_new_k, nbuf, 5, 0);
            const std::string version(1 + iter % 100, static_cast<char>(1 + iter % 100));
            (void)op_resource_put(o_ebr, &ebr_own_k, version.data(), version.size(), KILN_ASSET_PUT_OVERRIDE);
            if ((iter & 3) == 3) (void)op_resource_remove(o_ebr, &ebr_van_k);
        }

        stop.store(true, std::memory_order_release);
        churn.join();
        for (auto& t : readers) t.join();
        op_revert_owner(o_ebr);
        check(!bad_read.load() && read_ops.load() > 0,
              "ebr: concurrent readers, nested guards, and exiting threads observed only valid snapshots");
    }
}

std::string data(const Key& k) {  // what resource_data gives
    const KilnAssetKey a = ak(k);
    const void* p = nullptr;
    size_t n = 0;
    const KilnResult r = op_resource_data(&a, &p, &n);
    return r == KILN_OK ? std::string(static_cast<const char*>(p), n) : "<result " + std::to_string(r) + ">";
}
bool is_new(const Key& k) {
    const KilnAssetKey a = ak(k);
    return op_resource_is_new(&a) == 1;
}
uint32_t new_handle(const Key& k) {  // what the game's ResourceByKey hook answers for a mod's new resource; 0: the game's own lookup
    ReadGuard g;
    const ResView* v = g_res.load();
    const Served* sv = v ? v->key(k) : nullptr;
    return sv && sv->is_new ? sv->handle : 0;
}
size_t listed(const Key& k) {  // how often resource_list names the key
    std::vector<KilnAssetKey> keys(1024);
    size_t n = 0, times = 0;
    if (op_resource_list(k.type, keys.data(), keys.size(), &n) != KILN_OK) return 99;
    for (size_t i = 0; i < n; ++i) times += std::memcmp(keys[i].guid, k.g, 16) == 0;
    return times;
}

// A put the game does not take (an override of a key it lacks, a new resource whose key it has) is skipped: resource_read and
// resource_data give what the game gets, and the skipped bytes neither reach it by handle nor hide what is served for the key.
void skipped_puts() {
    const uint32_t t = 0x0badf11du;
    const KilnOwner a = 201, b = 202, gen1 = 203;
    const std::string none = "<result " + std::to_string(KILN_ERR_NOT_FOUND) + ">";
    auto skipped_pair = [&](const std::string& level, const Key& absent, const Key& present, uint32_t handle) {
        check(read(absent) == none && data(absent) == none, level + ": a skipped override of a key the game lacks is not read (" + read(absent) + ")");
        check(read(present) == "GAME" && data(present) == "GAME" && by_handle(handle) == "<not served>",
              level + ": a skipped new put of a game key reads as the game's own (" + read(present) + ")");
        check(!is_new(absent) && !is_new(present) && !listed(absent) && listed(present) == 1, level + ": neither counts or lists as a new resource");
    };
    const auto in_delta = [](const Key& k) {
        ReadGuard g;
        return g_res.load()->delta->keys.count(k) != 0;
    };

    // Put before the resource service is up (an assets.json), bound at ready: the whole index is built (the base).
    const Key absent1 = key("5c1bbed0-0000-4000-8000-000000000001", t), present1 = key("5c1bbed0-0000-4000-8000-000000000002", t);
    g_game[present1] = {0x5c01, "GAME"};
    g_S = 0;
    check(put(a, absent1, "SKIPPED", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && put(a, present1, "SKIPPED", KILN_ASSET_PUT_NEW) == KILN_OK,
          "skipped: both puts are taken before the resource service is up");
    check(read(absent1) == none, "skipped: nothing is read before the bind, as for any put");
    const size_t news = op_resource_new_count(t);
    g_S = 1;
    on_resource_system_ready(1);
    skipped_pair("base", absent1, present1, 0x5c01);

    // Put while it is up, the first item of the key: the delta.
    const Key absent2 = key("5c1bbed0-0000-4000-8000-000000000003", t), present2 = key("5c1bbed0-0000-4000-8000-000000000004", t);
    const Key plain = key("5c1bbed0-0000-4000-8000-000000000005", t);
    g_game[present2] = {0x5c02, "GAME"};
    check(put(a, absent2, "SKIPPED", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && put(a, present2, "SKIPPED", KILN_ASSET_PUT_NEW) == KILN_OK &&
              op_resource_new_count(t) == news,
          "skipped: both puts are taken while it is up, and no new resource is counted");
    check(put(a, plain, "SERVED", KILN_ASSET_PUT_NEW) == KILN_OK && in_delta(plain) && !in_delta(absent2) && !in_delta(present2),
          "delta: a served put goes into the delta, the skipped ones do not");
    skipped_pair("delta", absent2, present2, 0x5c02);
    check(read(plain) == "SERVED" && is_new(plain) && listed(plain) == 1, "delta: the served new resource beside them is read and listed");

    // The same owner's next put of the key decides again, each way.
    const Key own = key("5c1bbed0-0000-4000-8000-000000000006", t);
    g_game[own] = {0x5c03, "GAME"};
    check(put(a, own, "OVER", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && by_handle(0x5c03) == "OVER" && read(own) == "OVER", "again: an override is served");
    check(put(a, own, "OVER-2", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && by_handle(0x5c03) == "OVER-2" && data(own) == "OVER-2",
          "again: and the next one");
    check(put(a, absent2, "NOW-NEW", 0) == KILN_OK && read(absent2) == "NOW-NEW" && is_new(absent2) && by_handle(new_handle(absent2)) == "NOW-NEW",
          "again: a skipped override put with no flag is a new resource");

    // An override of the owner's own new resource replaces it: the game keeps the handle it has and gets the new bytes.
    const uint32_t h = new_handle(plain);
    check(h && put(a, plain, "EDITED", KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "own new: an override by its owner is taken");
    check(new_handle(plain) == h && by_handle(h) == "EDITED" && read(plain) == "EDITED" && data(plain) == "EDITED",
          "own new: and served under the same handle (handle " + by_handle(h) + ", read " + read(plain) + ")");
    check(is_new(plain) && listed(plain) == 1, "own new: and stays one new resource of the type");
    const Key went = key("5c1bbed0-0000-4000-8000-000000000007", t);
    check(put(a, went, "NEW", KILN_ASSET_PUT_NEW) == KILN_OK && new_handle(went), "own new: another one");
    g_game[went] = {0x5c04, "GAME"};
    check(put(a, went, "SKIPPED", KILN_ASSET_PUT_NEW) == KILN_OK && read(went) == "GAME" && !new_handle(went), "own new: skipped once the game has the key");
    g_game.erase(went);
    check(put(a, went, "SKIPPED", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && read(went) == none && !new_handle(went),
          "own new: an override after that has nothing to replace (no handle is left from before the skip)");

    // Another owner's override replaces a mod's new resource (replaced_resources); its skipped put hides nothing that is served.
    check(put(b, plain, "REPLACED", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && put(b, own, "SKIPPED", KILN_ASSET_PUT_NEW) == KILN_OK, "other owner: its puts are taken");
    check(new_handle(plain) == h && read(plain) == "REPLACED" && data(plain) == "REPLACED",
          "other owner: its override of a mod's new resource is served under that one's handle (read " + read(plain) +
              ", handle " + std::to_string(new_handle(plain)) + ")");
    check(read(own) == "OVER-2" && by_handle(0x5c03) == "OVER-2",
          "other owner: its skipped new put does not hide an override (read " + read(own) + ")");
    set_owner_names([](KilnOwner o) {
        OwnerNameRec r;
        r.known = true, r.generation = o == 203 ? 1 : 0;
        return r;
    });
    const KilnResult by_gen1 = put(gen1, own, "SKIPPED", KILN_ASSET_PUT_NEW);
    check(by_gen1 == KILN_OK && read(own) == "OVER-2" && by_handle(0x5c03) == "OVER-2",
          "other owner: nor does a generation-1 one over a generation-0 layer (read " + read(own) + ")");
    set_owner_names(nullptr);
    const KilnResult removed = remove(a, plain);
    check(removed == KILN_OK && read(plain) == none && !new_handle(plain) && is_new(plain),
          "other owner: the mod's own removed, the override has nothing to replace (" + read(plain) + "); the key stays known as once new");

    for (const KilnOwner o : {a, b, gen1}) op_revert_owner(o);
    for (const Key& k : {present1, present2, own}) g_game.erase(k);
}

// An owner's next put of a key it already serves replaces its own bytes, whichever flag it names. Nothing depends on whether the
// resource service was up, or on the order two owners put in.
void own_puts() {
    const uint32_t t = 0x0badf12du;
    const KilnOwner a = 211, b = 212, c = 213;
    const std::string none = "<result " + std::to_string(KILN_ERR_NOT_FOUND) + ">";
    uint32_t next = 1;
    auto fresh_key = [&](const char* game) {  // a key of its own; `game`: the bytes the game has for it, or none
        char g[40];
        std::snprintf(g, sizeof g, "5d1bbed0-0000-4000-8000-%012x", next);
        const Key k = key(g, t);
        if (game) g_game[k] = {0x5d000u + next, game};
        ++next;
        return k;
    };
    auto waiting = [&](const std::function<void()>& puts) {  // puts made before the game's resource service is up
        g_S = 0;
        puts();
        g_S = 1;
        on_resource_system_ready(1);
    };
    auto gets = [&](const Key& k) {  // what the game gets: by key for a new resource, by its own handle for an override
        const auto g = g_game.find(k);
        return by_handle(g == g_game.end() ? new_handle(k) : g->second.handle);
    };

    // An override of a game resource put again as new (33.21 served it): the owner's layer stays, with the new bytes.
    const Key over = fresh_key("GAME");
    check(put(a, over, "ONE", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && gets(over) == "ONE", "own override: served");
    check(put(a, over, "TWO", KILN_ASSET_PUT_NEW) == KILN_OK && gets(over) == "TWO" && read(over) == "TWO",
          "own override: put again as new, the game still gets this owner's bytes (" + gets(over) + ")");
    check(!is_new(over) && listed(over) == 1, "own override: and it is not counted as a new resource");
    check(remove(a, over) == KILN_OK && gets(over) == "<not served>" && read(over) == "GAME", "own override: removed, the game has its own back");

    // Every pair and triple of flags by one owner, for a key the game has and one it lacks: the same outcome whether the resource
    // service was up or not.
    const uint32_t modes[] = {0, KILN_ASSET_PUT_NEW, KILN_ASSET_PUT_OVERRIDE};
    std::string differ, lost;
    for (int n = 2; n <= 3; ++n)
        for (int seq = 0; seq < (n == 2 ? 9 : 27); ++seq)
            for (const char* game : {static_cast<const char*>(nullptr), "GAME"}) {
                std::vector<uint32_t> flags;
                for (int i = 0, v = seq; i < n; ++i, v /= 3) flags.push_back(modes[v % 3]);
                const Key up = fresh_key(game), down = fresh_key(game);
                auto puts = [&](const Key& k) {
                    for (size_t i = 0; i < flags.size(); ++i) put(a, k, "P" + std::to_string(i), flags[i]);
                };
                puts(up);
                waiting([&] { puts(down); });
                const bool fits = std::any_of(flags.begin(), flags.end(), [&](uint32_t f) { return f != (game ? KILN_ASSET_PUT_NEW : KILN_ASSET_PUT_OVERRIDE); });
                const std::string last = "P" + std::to_string(n - 1), want = fits ? last : "<not served>";
                std::string name = game ? " game:" : " absent:";
                for (const uint32_t f : flags) name += flag_name(f) + ",";
                if (gets(up) != want || read(up) != (fits ? last : game ? "GAME" : none)) lost += name;
                if (gets(down) != gets(up) || read(down) != read(up)) differ += name;
            }
    check(lost.empty(), "own puts: the last bytes are served once any of the puts fits the game, else nothing is:" + lost);
    check(differ.empty(), "own puts: made before the resource service is up, they come out as when it is up:" + differ);

    // Longer, shorter and empty bytes under one handle; what a reader was given stays as it was.
    const Key sized = fresh_key(nullptr);
    const KilnAssetKey sk = ak(sized);
    check(put(a, sized, "FIRST", KILN_ASSET_PUT_NEW) == KILN_OK, "own new, sizes: registered");
    const uint32_t h = new_handle(sized);
    const void* held = nullptr;
    size_t held_n = 0;
    check(h && op_resource_data(&sk, &held, &held_n) == KILN_OK && held_n == 5, "own new, sizes: a reader takes a view");
    bool sizes = true;
    for (const size_t n : {size_t{3000}, size_t{1}, size_t{0}, size_t{4096}}) {
        const std::string bytes(n, static_cast<char>('a' + n % 23));
        sizes = sizes && put(a, sized, bytes, KILN_ASSET_PUT_OVERRIDE) == KILN_OK && new_handle(sized) == h && by_handle(h) == bytes && read(sized) == bytes;
    }
    check(sizes, "own new, sizes: each override is served whole under the same handle");
    check(std::string(static_cast<const char*>(held), held_n) == "FIRST", "own new, sizes: the bytes the reader holds are unchanged");
    check(put(a, sized, "LAYOUT", KILN_ASSET_PUT_OVERRIDE | KILN_ASSET_PUT_GAME_LAYOUT) == KILN_OK && by_handle(h) == "LAYOUT" && !carry_tracked(sized),
          "own new: an override that asks to follow the game's copy is served too, and follows nothing");

    // A put that is refused leaves the earlier one as it is.
    const Key pinned = fresh_key(nullptr);
    check(put(a, pinned, "PINNED", KILN_ASSET_PUT_NEW | KILN_ASSET_PUT_PIN) == KILN_OK, "refused: a pinned new resource");
    const uint32_t ph = new_handle(pinned);
    check(put(a, pinned, "NO", KILN_ASSET_PUT_OVERRIDE) == KILN_ERR_UNAVAILABLE && ph && new_handle(pinned) == ph && by_handle(ph) == "PINNED" && read(pinned) == "PINNED",
          "refused: the owner's next put of it changes nothing");

    // The owner gone, its handle is dead; another owner's resource of the key gets its own.
    op_revert_owner(a);
    check(by_handle(h) == "<not served>" && read(sized) == none, "unload: the replaced resource is gone, by key and by handle");
    check(put(b, sized, "RELOADED", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && read(sized) == none, "reload: a new owner's override does not bring it back");
    check(put(b, sized, "RELOADED", KILN_ASSET_PUT_NEW) == KILN_OK && new_handle(sized) && new_handle(sized) != h && gets(sized) == "RELOADED" &&
              by_handle(h) == "<not served>", "reload: its new resource is served under a handle of its own");
    op_revert_owner(b);

    // Two owners' skipped puts beside a good one, in every order, made before and while the service is up.
    struct Who { KilnOwner owner; const char* bytes; bool good; };
    std::vector<Who> who{{a, "GOOD", true}, {b, "BAD-B", false}, {c, "BAD-C", false}};
    std::string wrong;
    std::sort(who.begin(), who.end(), [](const Who& x, const Who& y) { return x.owner < y.owner; });
    do
        for (const bool up : {true, false}) {
            const Key k = fresh_key("GAME");
            auto puts = [&] {
                for (const Who& w : who) put(w.owner, k, w.bytes, w.good ? KILN_ASSET_PUT_OVERRIDE : KILN_ASSET_PUT_NEW);
            };
            if (up) puts();
            else waiting(puts);
            bool ok = gets(k) == "GOOD" && read(k) == "GOOD" && listed(k) == 1;
            remove(b, k);
            ok = ok && gets(k) == "GOOD" && read(k) == "GOOD";
            remove(a, k);
            ok = ok && gets(k) == "<not served>" && read(k) == "GAME";
            remove(c, k);
            if (!ok) wrong += std::string(up ? " up:" : " waiting:") + who[0].bytes + "," + who[1].bytes + "," + who[2].bytes;
        }
    while (std::next_permutation(who.begin(), who.end(), [](const Who& x, const Who& y) { return x.owner < y.owner; }));
    check(wrong.empty(), "owners: skipped puts never hide or remove the good one, in any order:" + wrong);

    // kiln.log names the mod, the resource and what to do, once per put.
    set_owner_names([](KilnOwner o) {
        OwnerNameRec r;
        r.known = o == 211 || o == 212, r.mod = o == 211 ? "maker.mod" : o == 212 ? "editor.mod" : "";
        return r;
    });
    const auto times = [](size_t from, const Key& k) {
        size_t n = 0;
        for (size_t i = from; i < g_log.size(); ++i) n += g_log[i].find(key_str(k)) != std::string::npos;
        return n;
    };
    const Key made = fresh_key(nullptr), absent = fresh_key(nullptr), present = fresh_key("GAME"), early = fresh_key(nullptr);
    size_t from = g_log.size();
    check(put(a, made, "MADE", KILN_ASSET_PUT_NEW) == KILN_OK && put(a, made, "MADE-2", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && !times(from, made),
          "log: an owner's override of its own new resource says nothing");
    from = g_log.size();
    check(put(b, absent, "LOST", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && logged(from, "editor.mod", key_str(absent)) && logged(from, key_str(absent), "Assets.Register"),
          "log: an override of nothing names the mod, the resource and Assets.Register");
    check(put(b, present, "NEW", KILN_ASSET_PUT_NEW) == KILN_OK && logged(from, "editor.mod", key_str(present)) && logged(from, key_str(present), "Assets.Override"),
          "log: a new resource whose key the game has names the mod, the resource and Assets.Override");
    waiting([&] { put(b, early, "EDIT", KILN_ASSET_PUT_OVERRIDE); });
    check(logged(from, "editor.mod", key_str(early)), "log: so does a put bound when the resource service comes up");
    {
        RegCtx c;
        c.mod = "folder.mod";  // an assets.json: its folder's own owner, the mod named by the registration
        RegScope scope(c);
        put(214, absent, "LOST", KILN_ASSET_PUT_OVERRIDE);
    }
    check(logged(from, "folder.mod", key_str(absent)), "log: a manifest's put names its folder's mod");
    on_resource_system_ready(1);
    check(times(from, present) == 1 && times(from, early) == 1 && times(from, absent) == 2, "log: once per put");
    op_revert_owner(214);
    set_owner_names(nullptr);

    for (const KilnOwner o : {a, b, c}) op_revert_owner(o);
    std::erase_if(g_game, [&](const auto& g) { return g.first.type == t; });
}

// An override of a resource another mod made is served in its place, as an override of a game resource is: the same handle, the
// order among overrides unchanged, and only while the mod that made it has it there.
void replaced_resources() {
    const uint32_t t = 0x0badf13du;
    const KilnOwner maker = 221, b = 222, c = 223, again = 224, gen1 = 225, service = 226;
    // Named as the Gate names them: an owner it does not know is one of Kiln's own, and its puts are layers composed over what it read.
    set_owner_names([](KilnOwner o) {
        OwnerNameRec r;
        r.known = true, r.generation = o == 225 ? 1 : 0, r.mod = o == 221 ? "maker.mod" : o == 222 ? "editor.mod" : "mod" + std::to_string(o);
        if (o == 226) r.service = true, r.mod = r.label = "kiln.content";
        return r;
    });
    const std::string none = "<result " + std::to_string(KILN_ERR_NOT_FOUND) + ">";
    uint32_t next = 1;
    auto fresh_key = [&](const char* game) {
        char g[40];
        std::snprintf(g, sizeof g, "5e1bbed0-0000-4000-8000-%012x", next);
        const Key k = key(g, t);
        if (game) g_game[k] = {0x5e000u + next, game};
        ++next;
        return k;
    };
    auto gets = [&](const Key& k) {
        const auto g = g_game.find(k);
        return by_handle(g == g_game.end() ? new_handle(k) : g->second.handle);
    };

    // Every order of a maker and two overriding mods, waiting and while the service is up; beside it the same two overrides of a
    // game resource, which decide the order.
    struct Who { KilnOwner owner; const char* bytes; };
    std::vector<Who> who{{maker, "MADE"}, {b, "BY-B"}, {c, "BY-C"}};
    std::string wrong;
    do
        for (const bool up : {true, false})
            for (const uint32_t made_as : {uint32_t{KILN_ASSET_PUT_NEW}, 0u}) {
                const Key k = fresh_key(nullptr), game = fresh_key("GAME");
                const size_t news = op_resource_new_count(t);
                if (!up) g_S = 0;
                for (const Who& w : who) {
                    put(w.owner, k, w.bytes, w.owner == maker ? made_as : KILN_ASSET_PUT_OVERRIDE);
                    if (w.owner != maker) put(w.owner, game, w.bytes, KILN_ASSET_PUT_OVERRIDE);
                }
                if (!up) g_S = 1, on_resource_system_ready(1);
                const uint32_t h = new_handle(k);
                const std::string winner = read(game);  // the order Kiln has for a game resource
                const KilnOwner win = winner == "BY-B" ? b : c, lose = win == b ? c : b;
                bool ok = (winner == "BY-B" || winner == "BY-C") && h && read(k) == winner && data(k) == winner && by_handle(h) == winner && is_new(k) &&
                          listed(k) == 1 && op_resource_new_count(t) == news + 1;
                remove(win, k), remove(win, game);  // the winner unloads: the other override
                ok = ok && new_handle(k) == h && read(k) == read(game) && by_handle(h) == read(game);
                remove(lose, k);  // both unloaded: the maker's own bytes, the handle the game has
                ok = ok && new_handle(k) == h && read(k) == "MADE" && by_handle(h) == "MADE" && listed(k) == 1;
                put(win, k, "AGAIN", KILN_ASSET_PUT_OVERRIDE);  // and back
                ok = ok && new_handle(k) == h && by_handle(h) == "AGAIN";
                remove(maker, k);  // the maker unloads: nothing is left of it
                ok = ok && !new_handle(k) && read(k) == none && data(k) == none && by_handle(h) == "<not served>" && !listed(k);
                put(again, k, "MADE-2", made_as);  // and is loaded again while the override stays
                ok = ok && new_handle(k) && new_handle(k) != h && gets(k) == "AGAIN" && read(k) == "AGAIN" && by_handle(h) == "<not served>" && listed(k) == 1;
                remove(win, k);
                ok = ok && gets(k) == "MADE-2" && read(k) == "MADE-2";
                remove(again, k), remove(lose, game);
                if (!ok) wrong += std::string(up ? " up" : " waiting") + (made_as ? "/new:" : "/either:") + who[0].bytes + "," + who[1].bytes + "," + who[2].bytes;
            }
    while (std::next_permutation(who.begin(), who.end(), [](const Who& x, const Who& y) { return x.owner < y.owner; }));
    check(wrong.empty(), "replaced: two overrides, a maker, every order; unload and reload of each:" + wrong);

    // What a reader holds and what it gets next: as for a game resource.
    const Key k = fresh_key(nullptr);
    const KilnAssetKey kk = ak(k);
    put(maker, k, "MADE", KILN_ASSET_PUT_NEW);
    const uint32_t h = new_handle(k);
    const void* held = nullptr;
    size_t held_n = 0;
    check(op_resource_data(&kk, &held, &held_n) == KILN_OK && held_n == 4, "replaced: the game has read the resource before the override");
    check(put(b, k, std::string(5000, 'b'), KILN_ASSET_PUT_OVERRIDE) == KILN_OK && by_handle(h) == std::string(5000, 'b'),
          "replaced: its next read by the handle it has gets the override, whatever its size");
    check(std::string(static_cast<const char*>(held), held_n) == "MADE", "replaced: the bytes it holds are unchanged");
    check(put(maker, k, "MADE-NEXT", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && by_handle(h) == std::string(5000, 'b'),
          "replaced: the maker's own next bytes stay beneath the override");
    check(put(b, k, "LAYOUT", KILN_ASSET_PUT_OVERRIDE | KILN_ASSET_PUT_GAME_LAYOUT) == KILN_OK && by_handle(h) == "LAYOUT" && !carry_tracked(k),
          "replaced: an override that asks to follow the game's copy follows nothing here");

    // What does not fit is skipped or refused, and the resource stays.
    Key other_type = k, other_part = k;
    other_type.type = t + 1, other_part.part = 1;
    remove(b, k);
    size_t from = g_log.size();
    check(put(b, other_type, "TYPE", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && put(b, other_part, "PART", KILN_ASSET_PUT_OVERRIDE) == KILN_OK &&
              read(other_type) == none && read(other_part) == none && logged(from, key_str(other_type), "skipped") && logged(from, key_str(other_part), "skipped"),
          "replaced: an override under another type or part is skipped with a reason");
    check(op_resource_put(b, &kk, nullptr, 8, KILN_ASSET_PUT_OVERRIDE) == KILN_ERR_INVALID_ARGUMENT && read(k) == "MADE-NEXT" && by_handle(h) == "MADE-NEXT",
          "replaced: one without bytes is refused, and the original is served");
    const Key pinned = fresh_key(nullptr);
    put(maker, pinned, "PINNED", KILN_ASSET_PUT_NEW | KILN_ASSET_PUT_PIN);
    check(put(b, pinned, "NO", KILN_ASSET_PUT_OVERRIDE) == KILN_ERR_UNAVAILABLE && read(pinned) == "PINNED", "replaced: a pinned one is refused");

    // A Kiln service's layer composed over such a resource goes with the copy it was made from, as over a game resource.
    const Key layered = fresh_key(nullptr);
    put(maker, layered, "MADE", KILN_ASSET_PUT_NEW), put(b, layered, "BY-B", KILN_ASSET_PUT_OVERRIDE);
    const uint32_t lh = new_handle(layered);
    check(read(layered) == "BY-B" && put(service, layered, "BY-B+KILN", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && by_handle(lh) == "BY-B+KILN",
          "replaced: a Kiln layer composed over the override is served");
    remove(b, layered);
    check(by_handle(lh) == "MADE" && read(layered) == "MADE", "replaced: and goes with the override it was made from");
    check(put(service, layered, "MADE+KILN", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && by_handle(lh) == "MADE+KILN",
          "replaced: composed over the maker's own copy, it is served in its place");
    from = g_log.size();
    check(put(b, layered, "BY-B-AGAIN", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && by_handle(lh) == "BY-B-AGAIN" &&
              logged(from, "editor.mod", "whole after the changes of Kiln (kiln.content)"),
          "replaced: an override put after it is served without Kiln's changes, and kiln.log says so");
    remove(maker, layered);
    check(read(layered) == none && !new_handle(layered), "replaced: and nothing of it is left when the maker goes");

    // Generations: a new-SDK layer is above an old-SDK one, as for a game resource.
    const Key by1 = fresh_key(nullptr), over1 = fresh_key(nullptr);
    put(gen1, by1, "NEW-SDK", KILN_ASSET_PUT_NEW), put(b, by1, "OLD-SDK", KILN_ASSET_PUT_OVERRIDE);
    put(gen1, over1, "NEW-SDK", KILN_ASSET_PUT_OVERRIDE), put(b, over1, "OLD-SDK", KILN_ASSET_PUT_OVERRIDE), put(maker, over1, "MADE", KILN_ASSET_PUT_NEW);
    check(read(by1) == "NEW-SDK" && gets(by1) == "NEW-SDK" && read(over1) == "NEW-SDK" && gets(over1) == "NEW-SDK", "replaced: a new-SDK layer stays above an old-SDK one");

    // The game has the key after all: the next put is an override of the game's, under the game's handle.
    const Key came = fresh_key(nullptr);
    put(maker, came, "MADE", KILN_ASSET_PUT_NEW), put(b, came, "BY-B", KILN_ASSET_PUT_OVERRIDE);
    g_game[came] = {0x5eff0, "GAME"};
    check(put(b, came, "BY-B-2", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && by_handle(0x5eff0) == "BY-B-2" && read(came) == "BY-B-2",
          "replaced: once the game has the key, the override is the game's, as today");

    // An owner that replaced another's and then makes the key itself has a resource of its own.
    const Key both = fresh_key(nullptr);
    put(maker, both, "MADE", KILN_ASSET_PUT_NEW), put(b, both, "BY-B", KILN_ASSET_PUT_OVERRIDE);
    const uint32_t mh = new_handle(both);
    check(put(b, both, "B-NEW", KILN_ASSET_PUT_NEW) == KILN_OK && new_handle(both) != mh && by_handle(mh) == "MADE" && gets(both) == "B-NEW" && listed(both) == 1,
          "replaced: its own new resource has its own handle, and the key is listed once");
    remove(maker, both);
    check(gets(both) == "B-NEW", "replaced: and it stays when the other mod goes");

    // kiln.log: who made it and who replaces it, once.
    const Key said = fresh_key(nullptr);
    from = g_log.size();
    put(maker, said, "MADE", KILN_ASSET_PUT_NEW), put(b, said, "ONE", KILN_ASSET_PUT_OVERRIDE), put(b, said, "TWO", KILN_ASSET_PUT_OVERRIDE);
    size_t lines = 0;
    for (size_t i = from; i < g_log.size(); ++i) lines += g_log[i].find(key_str(said)) != std::string::npos;
    check(lines == 1 && logged(from, key_str(said), "maker.mod") && logged(from, key_str(said), "editor.mod") && !logged(from, key_str(said), "skipped"),
          "replaced: kiln.log names the resource, who made it and who replaces it, once (" + std::to_string(lines) + ")");
    const Key early = fresh_key(nullptr);
    from = g_log.size();
    put(b, early, "EARLY", KILN_ASSET_PUT_OVERRIDE);
    check(logged(from, key_str(early), "skipped"), "replaced: an override that comes first says it has nothing to replace yet");
    from = g_log.size();
    put(maker, early, "MADE", KILN_ASSET_PUT_NEW);
    check(logged(from, "maker.mod", "editor.mod") && gets(early) == "EARLY", "replaced: and is served, and said, once the other mod makes it");
    set_owner_names(nullptr);

    for (const KilnOwner o : {maker, b, c, again, gen1, service}) op_revert_owner(o);
    std::erase_if(g_game, [&](const auto& g) { return g.first.type == t; });
}

// A mod that makes, changes and removes a resource and two that override it, on their own threads, with readers beside them: every
// view a reader gets is whole, and the end is the one the order of puts gives.
void replaced_from_threads() {
    const Key k = key("5e2bbed0-0000-4000-8000-000000000001", 0x0badf14du);
    const KilnAssetKey kk = ak(k);
    std::atomic<bool> stop{false}, bad{false};
    std::atomic<uint64_t> served{0};
    auto version = [](char who, int i) { return std::string(2 + i % 60, who) + char(2 + i % 60); };  // who, as often as its last byte says
    auto whole = [](const Served* sv) {
        const uint8_t last = sv->size ? sv->data[sv->size - 1] : 0;
        return sv->size >= 3 && size_t(last) + 1 == sv->size && sv->data[0] >= 'a' && sv->data[0] <= 'c' && sv->data[0] == sv->data[sv->size - 2];
    };
    std::vector<std::thread> readers;
    for (int i = 0; i < 3; ++i)
        readers.emplace_back([&] {
            while (!stop.load(std::memory_order_relaxed)) {
                ReadGuard g;
                const ResView* v = g_res.load(kEbrLoad);
                const Served* sv = v ? v->key(k) : nullptr;
                if (!sv) continue;
                const Served* at = v->handle(sv->handle);
                std::vector<Key> keys;
                v->new_keys(k.type, &keys);
                if (!sv->is_new || sv->handle < kSynthBase || !whole(sv) || !at || at->data != sv->data || std::count(keys.begin(), keys.end(), k) != 1)
                    bad.store(true, std::memory_order_relaxed);
                served.fetch_add(1, std::memory_order_relaxed);
            }
        });
    std::vector<std::thread> writers;
    for (const char who : {'a', 'b', 'c'})
        writers.emplace_back([&, who] {
            const KilnOwner owner = 230 + (who - 'a');
            for (int i = 0; i < 150; ++i) {
                const std::string bytes = version(who, i);
                if (op_resource_put(owner, &kk, bytes.data(), bytes.size(), who == 'a' ? KILN_ASSET_PUT_NEW : KILN_ASSET_PUT_OVERRIDE) != KILN_OK) bad = true;
                if (i % 7 == 6) (void)op_resource_remove(owner, &kk);
            }
        });
    for (auto& w : writers) w.join();
    op_resource_remove(231, &kk), op_resource_remove(232, &kk), op_resource_remove(230, &kk);
    put(231, k, version('b', 1), KILN_ASSET_PUT_OVERRIDE), put(230, k, version('a', 1), KILN_ASSET_PUT_NEW), put(232, k, version('c', 1), KILN_ASSET_PUT_OVERRIDE);
    for (int i = 0; i < 200 && !served.load(); ++i) std::this_thread::sleep_for(std::chrono::milliseconds(5));
    stop = true;
    for (auto& r : readers) r.join();
    check(!bad && served.load(), "threads: every view of a resource made and overridden on three threads is whole, one resource, one handle");
    check(read(k) == version('c', 1) && by_handle(new_handle(k)) == version('c', 1), "threads: the last override is served in the end");
    for (const KilnOwner o : {230, 231, 232}) op_revert_owner(o);
    check(!new_handle(k), "threads: and nothing is left once they are gone");
}

// ---- 2026-12-22: a mod's sound over 1 s never played -------------------------------------------------------------------------------
// What the game's sound loader does with a streamed take (client 27410447 0x109ecb0, docs/re/audio.md 3.4): it reads
// SoundResource.streamedData.hash of the resource Kiln serves, reads that many bytes of the blob the content map names, and
// keeps them only when the game's own ContentHash of them equals that hash (all four words); else the sound is failed, without a
// line in the game's log, and every play of it is silent. kvb::content_hash is the game's function (tools/kfc: the hash of
// every game blob tried). A SoundResource is 64 bytes with the hash at +24 (its reflection).
#ifndef KILN_ASSETS_VFX_BASELINE  // run_vfx.sh's historical store has none of this
namespace {
using namespace ka;
constexpr size_t kSoundHashAt = 24;
std::string game_loads(const Key& sound) {
    const KilnAssetKey a = ak(sound);
    const void* res = nullptr;
    size_t len = 0;
    if (op_resource_data(&a, &res, &len) != KILN_OK || len != 64) return "no resource";
    HashK h;
    std::memcpy(&h, static_cast<const uint8_t*>(res) + kSoundHashAt, 16);
    std::vector<uint8_t> got;
    {
        ReadGuard g;
        const ContentSnap* cs = g_content.load();
        if (!cs) return "not found";
        const auto at = cs->entries.find(h);
        if (at == cs->entries.end()) return "not found";
        for (const Extent& e : cs->extents)
            if (e.offset == at->second && e.size >= h.size) {
                got.assign(e.data, e.data + h.size);
                if (e.note) sound_note_read(*e.note, h.size);
                break;
            }
    }
    const kvb::ContentHash real = kvb::content_hash(got.data(), got.size());
    return real.size == h.size && real.h0 == h.h0 && real.h1 == h.h1 && real.h2 == h.h2 ? "played" : "refused";
}
std::string take_bytes(size_t n, uint8_t seed) {  // a made-up QOA blob
    std::string s(n, '\0');
    for (size_t i = 0; i < n; ++i) s[i] = static_cast<char>(seed + i * 31 + (i >> 8));
    return s;
}
std::string sound_resource(const HashK& h) {  // a SoundResource naming that blob, every other byte made up
    std::string r(64, '\x5a');
    std::memcpy(&r[kSoundHashAt], &h, 16);
    return r;
}

HashK served_hash(const Key& sound) {  // streamedData.hash of the resource as Kiln serves it
    const std::string r = read(sound);
    HashK h{};
    if (r.size() == 64) std::memcpy(&h, r.data() + kSoundHashAt, 16);
    return h;
}
HashK game_hash(const std::string& b) {
    const kvb::ContentHash g = kvb::content_hash(b.data(), b.size());
    return {g.size, g.h0, g.h1, g.h2};
}
size_t lines_with(size_t from, const std::string& a, const std::string& b) {
    std::lock_guard lock(g_log_mu);
    size_t n = 0;
    for (size_t i = from; i < g_log.size(); ++i) n += g_log[i].find(a) != std::string::npos && g_log[i].find(b) != std::string::npos;
    return n;
}

void streamed_sounds(KilnOwner manifest) {
    bool ok;
    const uint32_t sound_type = type_hash("keen::SoundResource", &ok);
    check(sound_type == kSoundType, "sound: kSoundType is fnv1a of keen::SoundResource");
    // assets.json's way (assets.cpp, the "patch" of a resource entry): the blob added, its key written into the resource
    const Key a = key("a0000000-0000-4000-8000-000000000001", sound_type);
    const std::string bytes = take_bytes(200'000, 7);
    KilnContentHash added{};
    check(op_blob_add(manifest, bytes.data(), bytes.size(), &added) == KILN_OK, "sound: the take's blob is added");
    check(put(manifest, a, sound_resource(hk(added)), KILN_ASSET_PUT_NEW) == KILN_OK, "sound: the SoundResource naming it is put");
    check(store_sound_take(a.g) == KILN_ASSETS_SOUND_UNREAD, "sound: not read yet: no play of it can have been heard");
    const size_t mark = g_log.size();
    const std::string how = game_loads(a);
    check(how == "played", "sound: the game keeps a manifest's long take (" + how + ")");
    check(store_sound_take(a.g) == KILN_ASSETS_SOUND_READ, "sound: read");
    check(game_loads(a) == "played" && lines_with(mark, "a0000000-0000-4000-8000-000000000001", "answered 200000 of 200000") == 1,
          "sound: one line at the blob's first read, none at the next");
    check(served_hash(a) == game_hash(bytes), "sound: the served resource names the game's hash of the bytes");
    check(blob(hk(added)) != "<result " + std::to_string(KILN_ERR_NOT_FOUND) + ">", "sound: the key blob_add gave still reads");

    // Kiln.Assets' way (AddBlob, then the resource): the same
    const Key b = key("a0000000-0000-4000-8000-000000000002", sound_type);
    const std::string other = take_bytes(100'003, 99);
    const KilnOwner code = 711;
    KilnContentHash by_code{};
    check(op_blob_add_ex(code, other.data(), other.size(), &by_code, KILN_BLOB_ORIGIN_MANAGED) == KILN_OK &&
              put(code, b, sound_resource(hk(by_code)), KILN_ASSET_PUT_NEW) == KILN_OK && game_loads(b) == "played",
          "sound: the game keeps a take a mod registered in code");
    // the same bytes under a second sound: one blob, one note
    const Key c = key("a0000000-0000-4000-8000-000000000003", sound_type);
    check(put(code, c, sound_resource(hk(by_code)), KILN_ASSET_PUT_NEW) == KILN_OK && game_loads(c) == "played" &&
              store_sound_take(c.g) == KILN_ASSETS_SOUND_READ && served_hash(c) == served_hash(b),
          "sound: a second sound of the same bytes plays and shares the read state");
    // removing the blob by the key blob_add gave takes the copy under the game's hash along
    check(op_blob_remove(code, &by_code) == KILN_OK && game_loads(b) == "not found", "sound: a removed blob is not served under either key");
    op_revert_owner(code);

    // a resource that already names the game's hash, and one that names a game blob, are served as put
    const Key d = key("a0000000-0000-4000-8000-000000000004", sound_type);
    const std::string exact = take_bytes(70'001, 3);
    const HashK own = game_hash(exact);
    const KilnContentHash own_c = kch(own);
    check(op_blob_override(manifest, &own_c, exact.data(), exact.size()) == KILN_OK &&
              put(manifest, d, sound_resource(own), KILN_ASSET_PUT_NEW) == KILN_OK && read(d) == sound_resource(own) &&
              store_sound_take(d.g) == KILN_ASSETS_SOUND_UNREAD && game_loads(d) == "played",
          "sound: a blob already under the game's hash is served as it is");
    const Key e = key("a0000000-0000-4000-8000-000000000005", sound_type);
    const HashK games_own{4321, 1, 2, 3};
    check(put(manifest, e, sound_resource(games_own), KILN_ASSET_PUT_NEW) == KILN_OK && read(e) == sound_resource(games_own) &&
              store_sound_take(e.g) == KILN_ASSETS_SOUND_UNKNOWN,
          "sound: a sound of a game blob is left alone");
    g_fake_reads_visible = false;
    check(store_sound_take(d.g) == KILN_ASSETS_SOUND_UNREAD || store_sound_take(d.g) == KILN_ASSETS_SOUND_READ, "sound: a read is remembered");
    const Key f = key("a0000000-0000-4000-8000-000000000006", sound_type);
    const std::string unseen = take_bytes(60'007, 11);
    KilnContentHash u{};
    check(op_blob_add(manifest, unseen.data(), unseen.size(), &u) == KILN_OK &&
              put(manifest, f, sound_resource(hk(u)), KILN_ASSET_PUT_NEW) == KILN_OK &&
              store_sound_take(f.g) == KILN_ASSETS_SOUND_UNKNOWN,
          "sound: where Kiln does not see the game's reads it does not say unread");
    g_fake_reads_visible = true;

    // a take of 1 s or less: its samples follow the resource's struct and are never looked at, whatever bytes they hold
    const Key g = key("a0000000-0000-4000-8000-000000000007", sound_type);
    std::string inline_take(4'000, '\x11');
    std::memset(&inline_take[kSoundHashAt], 0, 16);
    std::memcpy(&inline_take[1'024], &added, 16);
    check(put(manifest, g, inline_take, KILN_ASSET_PUT_NEW) == KILN_OK && read(g) == inline_take &&
              store_sound_take(g.g) == KILN_ASSETS_SOUND_UNKNOWN,
          "sound: a take of 1 s or less is served as put");

    // A hand-written assets.json may list the SoundResource before its blob.
    const KilnOwner late = 712;
    const Key l = key("a0000000-0000-4000-8000-000000000008", sound_type);
    const std::string late_bytes = take_bytes(123'457, 41);
    const HashK late_key = content_hash_of(late_bytes.data(), late_bytes.size());
    check(put(late, l, sound_resource(late_key), KILN_ASSET_PUT_NEW) == KILN_OK && game_loads(l) == "not found" &&
              store_sound_take(l.g) == KILN_ASSETS_SOUND_UNKNOWN,
          "sound.late: a resource whose blob is not here yet");
    KilnContentHash late_h{};
    check(op_blob_add(late, late_bytes.data(), late_bytes.size(), &late_h) == KILN_OK && hk(late_h) == late_key &&
              served_hash(l) == game_hash(late_bytes) && store_sound_take(l.g) == KILN_ASSETS_SOUND_UNREAD && game_loads(l) == "played",
          "sound.late: its blob comes: the resource is served naming the game's hash");
    // the blob goes and comes back, the resource stays
    check(op_blob_remove(late, &late_h) == KILN_OK && game_loads(l) == "not found" &&
              op_blob_add(late, late_bytes.data(), late_bytes.size(), &late_h) == KILN_OK && game_loads(l) == "played",
          "sound.late: a blob removed and added again plays");

    // A mod's hot reload: everything off, the same again. The game keeps a take it has read, and reads it no second time.
    op_revert_owner(late);
    check(read(l) != sound_resource(late_key) && store_sound_take(l.g) == KILN_ASSETS_SOUND_UNKNOWN, "sound.reload: the mod's sound goes with it");
    const size_t reload_mark = g_log.size();
    check(op_blob_add(late, late_bytes.data(), late_bytes.size(), &late_h) == KILN_OK &&
              put(late, l, sound_resource(late_key), KILN_ASSET_PUT_NEW) == KILN_OK && store_sound_take(l.g) == KILN_ASSETS_SOUND_READ &&
              game_loads(l) == "played" && lines_with(reload_mark, "assets: sound ", "") == 0,
          "sound.reload: a take read before the reload is not told as never read after it, nor said again");

    // Two mods with the same bytes under two sounds: one goes, the other's still plays.
    const KilnOwner twin = 713;
    const Key m = key("a0000000-0000-4000-8000-000000000009", sound_type);
    check(op_blob_add(twin, late_bytes.data(), late_bytes.size(), nullptr) == KILN_OK &&
              put(twin, m, sound_resource(late_key), KILN_ASSET_PUT_NEW) == KILN_OK && game_loads(m) == "played",
          "sound.twins: another mod's sound of the same bytes");
    op_revert_owner(late);
    check(game_loads(m) == "played", "sound.twins: it still plays when the first mod goes");
    // The later put of a key is what the game gets: its take's state is told, not that of the put under it.
    const std::string over_bytes = take_bytes(64'000, 77);
    KilnContentHash over_h{};
    const KilnOwner over = 714;
    check(op_blob_add(over, over_bytes.data(), over_bytes.size(), &over_h) == KILN_OK &&
              put(over, m, sound_resource(hk(over_h)), KILN_ASSET_PUT_OVERRIDE) == KILN_OK &&
              store_sound_take(m.g) == (served_hash(m) == game_hash(over_bytes) ? KILN_ASSETS_SOUND_UNREAD : KILN_ASSETS_SOUND_READ),
          "sound.twins: the state told is of the take the game gets");
    op_revert_owner(over);
    check(game_loads(m) == "played" && store_sound_take(m.g) == KILN_ASSETS_SOUND_READ, "sound.twins: and again without the override");
    op_revert_owner(twin);

    // A reload with other bytes under the same sound: the game may still hold the take it read, and play that.
    const KilnOwner edited = 715;
    const Key n = key("a0000000-0000-4000-8000-000000000013", sound_type);
    const auto put_take = [&](const std::string& b) {
        KilnContentHash h{};
        return op_blob_add(edited, b.data(), b.size(), &h) == KILN_OK && put(edited, n, sound_resource(hk(h)), KILN_ASSET_PUT_NEW) == KILN_OK;
    };
    check(put_take(take_bytes(88'001, 51)) && store_sound_take(n.g) == KILN_ASSETS_SOUND_UNREAD && game_loads(n) == "played",
          "sound.edited: the first bytes are read");
    op_revert_owner(edited);
    check(put_take(take_bytes(66'001, 52)) && store_sound_take(n.g) == KILN_ASSETS_SOUND_UNKNOWN,
          "sound.edited: new bytes the game has not read are not told as never heard");
    check(game_loads(n) == "played" && store_sound_take(n.g) == KILN_ASSETS_SOUND_READ, "sound.edited: read, once the game asks for them");
    op_revert_owner(edited);
}
}  // namespace
#endif

// Mods' own animation graphs are told to kiln.bodies (store_graphs_tell): each once, also one put before the service was there; taken
// back at the end of a world once the mod is gone. Without a mod's graph the service is not even looked up.
void graphs_told() {
    bool ok;
    const uint32_t graph_type = type_hash("keen::anim_graph::runtime_graph::AnimationGraphResource2_0", &ok);
    const Key made = key("000000a1-0000-4000-8000-000000000001", graph_type), more = key("000000a2-0000-4000-8000-000000000002", graph_type),
              games = key("000000a3-0000-4000-8000-000000000003", graph_type), item = key("000000a4-0000-4000-8000-000000000004", 0x0badf14eu);
    g_game[games] = {0x5f100u, "GAME-GRAPH"};
    const KilnOwner a = 241, b = 242;
    auto as = [](const char* mod, auto&& fn) {
        RegCtx ctx;
        ctx.mod = mod;
        RegScope scope(ctx);
        return fn();
    };
    g_wants.clear();
    g_bodies_looked_up = 0;
    check(put(a, item, "X", KILN_ASSET_PUT_NEW) == KILN_OK && g_bodies_looked_up == 0 && g_wants.empty(),
          "graphs: a mod's other resource asks for nothing");
    store_world(KILN_WORLD_SERVER, true);
    store_world(KILN_WORLD_SERVER, false);
    store_graphs_tell();
    check(g_bodies_looked_up == 0, "graphs: no mod graph: kiln.bodies is not looked up, at a world's end neither");
    check(as("mod-a", [&] { return put(a, made, "GRAPH", KILN_ASSET_PUT_NEW); }) == KILN_OK && g_bodies_looked_up == 1 && g_wants.empty(),
          "graphs: put before kiln.bodies is there: kept");
    g_bodies_there = true;
    store_graphs_tell();
    const std::string told = "mod-a|an animation graph|" + std::to_string(made.g[0]);
    check(g_wants == std::vector<std::string>{told}, "graphs: told once it is there");
    store_graphs_tell();
    check(as("mod-a", [&] { return put(a, made, "GRAPH-2", KILN_ASSET_PUT_NEW); }) == KILN_OK && g_wants.size() == 1, "graphs: put again: not told again");
    check(as("mod-b", [&] { return put(b, games, "OWN", KILN_ASSET_PUT_OVERRIDE); }) == KILN_OK && g_wants.size() == 2 &&
              g_wants[1] == "mod-b|an animation graph|" + std::to_string(games.g[0]),
          "graphs: a mod's own version of a game graph is told too");
    check(as("mod-b", [&] { return put(b, more, "OWN-2", KILN_ASSET_PUT_NEW); }) == KILN_OK && g_wants.size() == 3, "graphs: and its second one");
    store_world(KILN_WORLD_SERVER, true);
    op_revert_owner(b);
    check(g_wants.size() == 3, "graphs: the mod goes while a world runs: nothing changes in it");
    store_world(KILN_WORLD_SERVER, false);
    std::vector<std::string> gone(g_wants.begin() + 3, g_wants.end());
    std::sort(gone.begin(), gone.end());
    std::vector<std::string> want{"mod-b||" + std::to_string(games.g[0]), "mod-b||" + std::to_string(more.g[0])};
    std::sort(want.begin(), want.end());
    check(gone == want, "graphs: at that world's end its two are taken back, the other mod's stays");
    op_revert_owner(a);
    check(g_wants.size() == 6, "graphs: a mod removed between worlds must withdraw before the next world opens");
    store_graphs_tell();
    check(g_wants.size() == 6 && g_wants.back() == "mod-a||" + std::to_string(made.g[0]), "graphs: and the last one");
    g_bodies_there = false;
}

// Which override came while the worlds that run now were running (store_world, store_resource_late): the game's registries hold what was
// served before it. A whole resource of a kind they hold is said once per key; any other kind, a new resource and a put with no world
// running say nothing.
void late_overrides() {
    bool ok;
    const uint32_t held = type_hash("keen::ecs::TemplateResource", &ok), other = 0x0badf14eu;
    const KilnOwner a = 231, b = 232;
    uint32_t next = 1;
    auto fresh_key = [&](uint32_t type, bool game) {
        char g[40];
        std::snprintf(g, sizeof g, "1a7e0000-0000-4000-8000-%012x", next);
        const Key k = key(g, type);
        if (game) g_game[k] = {0x5f000u + next, "GAME"};
        ++next;
        return k;
    };
    auto late = [](const Key& k) {
        const KilnAssetKey q = ak(k);
        return store_resource_late(&q);
    };
    auto said = [&](size_t from, const Key& k) {
        size_t n = 0;
        for (size_t i = from; i < g_log.size(); ++i)
            n += g_log[i].find(key_str(k)) != std::string::npos && g_log[i].find("from the next world on") != std::string::npos;
        return n;
    };
    const Key early = fresh_key(held, true), during = fresh_key(held, true), plain = fresh_key(other, true), made = fresh_key(held, false),
              nobody = fresh_key(held, true);
    size_t from = g_log.size();
    check(put(a, early, "EARLY", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && !late(early) && said(from, early) == 0,
          "late: an override put while no world runs is not late, and nothing is said");
    store_world(KILN_WORLD_SERVER, true);
    check(!late(early) && !late(nobody), "late: a world starts: neither it nor the game's own is late");
    check(put(a, during, "ONE", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && late(during) && said(from, during) == 1,
          "late: put while the world runs: late, said once");
    check(put(a, during, "TWO", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && put(b, during, "THREE", KILN_ASSET_PUT_OVERRIDE) == KILN_OK &&
              late(during) && said(from, during) == 1,
          "late: put again, by another mod too: still one line for the resource");
    check(put(a, plain, "PLAIN", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && late(plain) && said(from, plain) == 0,
          "late: a kind the game's registries do not hold: late, but not said");
    check(put(a, made, "MADE", KILN_ASSET_PUT_NEW) == KILN_OK && !late(made) && said(from, made) == 0, "late: a new resource is not");
    check(put(b, early, "OVER", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && late(early), "late: another mod's over the early one is");
    check(remove(b, early) == KILN_OK && !late(early), "late: and the early one is not, once that goes");
    store_world(KILN_WORLD_CLIENT, true);
    check(late(during), "late: a hosted game's second world is the same run");
    store_world(KILN_WORLD_SERVER, false);
    check(late(during), "late: one of the two worlds still runs");
    store_world(KILN_WORLD_CLIENT, false);
    check(!late(during), "late: no world runs");
    store_world(KILN_WORLD_SERVER, true);
    check(!late(during), "late: the next world reads it from its start");
    check(put(b, during, "FOUR", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && late(during), "late: put again while that one runs");
    store_world(KILN_WORLD_SERVER, true);
    check(!late(during), "late: a world that starts without a stop of the last one reads it from its start too");
    store_world(KILN_WORLD_CLIENT, true);
    check(put(b, during, "FIVE", KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "late: put in a hosted game");
    store_world(KILN_WORLD_SERVER, true);
    check(late(during), "late: one of two worlds starts again: the other still holds what it read");
    store_world(KILN_WORLD_CLIENT, false);
    store_world(KILN_WORLD_SERVER, false);
    check(!late(during), "late: both stopped");

    // Whose a block is: the game's own copy keeps being the resource's under an override, and what Kiln serves is Kiln's.
    auto data = [](const Key& k) {
        const KilnAssetKey q = ak(k);
        const void* p = nullptr;
        size_t n = 0;
        return op_resource_data(&q, &p, &n) == KILN_OK ? std::pair<const void*, size_t>{p, n} : std::pair<const void*, size_t>{nullptr, 0};
    };
    auto block = [](const Key& k, std::pair<const void*, size_t> b) {
        const KilnAssetKey q = ak(k);
        return store_resource_block(&q, b.first, b.second);
    };
    const auto own = data(nobody);
    check(own.first && block(nobody, own) == KILN_ASSETS_BLOCK_GAME, "block: the game's own copy");
    check(block(nobody, {own.first, own.second + 1}) == KILN_ASSETS_BLOCK_NONE && block(early, own) == KILN_ASSETS_BLOCK_NONE,
          "block: another size, another resource: not its block");
    check(put(a, nobody, "MINE", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && data(nobody).first != own.first &&
              block(nobody, data(nobody)) == KILN_ASSETS_BLOCK_KILN,
          "block: an override is Kiln's");
    check(block(nobody, own) == KILN_ASSETS_BLOCK_GAME, "block: under it the game's own copy is still the resource's");
    check(block(made, data(made)) == KILN_ASSETS_BLOCK_KILN, "block: a new resource is Kiln's");
    op_revert_owner(a), op_revert_owner(b);
    std::erase_if(g_game, [&](const auto& g) { return g.first.type == other || key_str(g.first).find("1a7e0000-0000") != std::string::npos; });
}

#ifdef KILN_ASSETS_HOOK_HANDLES
// hooks.cpp's two lookups by handle (on_data_before, on_key_of_before; cut out by run.sh) over this store, with the SDK's
// events reduced to what they use. Another loader further down the chain numbers resources of its own: Enshwick's served
// handles have the top bit set.
namespace hooked {
namespace gf::assets {
namespace resourceData { struct BeforeEvent { void* out; uint32_t handle; bool answered = false; void cancel(void*) { answered = true; } }; }
namespace resourceKeyOf { struct BeforeEvent { void* out; uint32_t handle; bool answered = false; void cancel(void*) { answered = true; } }; }
}  // namespace gf::assets
thread_local bool tl_bypass_data = false, tl_bypass_key_of = false;
#include "hook_handles.inc"

// What Kiln answers for a handle: nothing (the next one in the chain does), its bytes, or "not available".
std::string served_as(uint32_t handle) {
    DataSpan d{reinterpret_cast<const uint8_t*>("?"), 1, 0};
    gf::assets::resourceData::BeforeEvent ev{&d, handle};
    on_data_before(ev);
    if (!ev.answered) return "passed on";
    return d.data ? std::string(reinterpret_cast<const char*>(d.data), d.size) : "not available";
}
bool answers_key_of(uint32_t handle) {
    KeyOfResult r{};
    gf::assets::resourceKeyOf::BeforeEvent ev{&r, handle};
    on_key_of_before(ev);
    return ev.answered;
}

void other_loaders_handles(uint32_t type) {
    const KilnOwner mod = 401;  // an owner no earlier section touched
    constexpr uint32_t kTheirs = 0x80000001u;  // Enshwick's first served handle
    const Key ours = key("55555555-6666-7777-8888-999999999999", type), theirs = key("66666666-7777-8888-9999-aaaaaaaaaaaa", type);
    const auto handle_of = [](const Key& k) {
        ReadGuard g;
        const Served* sv = g_res.load()->key(k);
        return sv ? sv->handle : 0u;
    };
    const KilnResult made = put(mod, ours, "KILN-NEW", KILN_ASSET_PUT_NEW);
    check(made == KILN_OK, "other loaders: Kiln serves a new resource (result " + std::to_string(made) + ")");
    const uint32_t own = handle_of(ours);
    check(own >= kSynthBase && served_as(own) == "KILN-NEW" && answers_key_of(own), "other loaders: Kiln answers for its own handle");
    check(served_as(kTheirs) == "passed on", "other loaders: the data of their handle is theirs to answer, not \"not available\"");
    check(!answers_key_of(kTheirs), "other loaders: the key of their handle is theirs to answer");
    check(served_as(own + 1000) == "passed on" && !answers_key_of(own + 1000), "other loaders: a handle Kiln never gave out is not Kiln's");

    // A mod overrides a resource the other loader serves: Kiln answers that handle with the mod's bytes while it does.
    g_game[theirs] = {kTheirs, "THEIRS"};
    const KilnResult over = put(mod, theirs, "KILN-OVER", KILN_ASSET_PUT_OVERRIDE);
    check(over == KILN_OK, "other loaders: an override of their resource (result " + std::to_string(over) + ")");
    check(served_as(kTheirs) == "KILN-OVER", "other loaders: their handle serves the override");
    check(!answers_key_of(kTheirs), "other loaders: the key of an overridden handle stays theirs");
    check(remove(mod, theirs) == KILN_OK && served_as(kTheirs) == "passed on", "other loaders: without the override, theirs again");

    check(remove(mod, ours) == KILN_OK && served_as(own) == "not available" && answers_key_of(own),
          "other loaders: a handle of Kiln's whose resource is gone is still Kiln's to refuse");
    // The mod is loaded again: its resource gets a new handle, and the game may still hold the old one.
    check(put(mod, ours, "KILN-AGAIN", KILN_ASSET_PUT_NEW) == KILN_OK, "other loaders: the same resource once more");
    const uint32_t again = handle_of(ours);
    check(again > own && served_as(again) == "KILN-AGAIN" && served_as(own) == "not available",
          "other loaders: the new handle serves, the old one is still Kiln's to refuse");
    op_revert_owner(mod);
    check(served_as(again) == "not available" && answers_key_of(again) && served_as(kTheirs) == "passed on",
          "other loaders: the handles of a mod that stopped stay Kiln's to refuse");
    g_game.erase(theirs);
}
}  // namespace hooked
#endif

// Every blob registration goes (the disk cases below admit one content file after another, which a game does once: a
// blob whose RAM copy an earlier file released cannot be written to the next one).
void drop_every_blob() {
    for (const LedgerEntry& e : blob_ledger(nullptr)) op_revert_owner(e.owner);
}
// The RAM copies go at admission while other threads are in blob_read (assets.disk_container): every read returns the
// blob, from the copy or from the file, never freed memory. Run under ThreadSanitizer too (--ebr-only).
void run_release_race_tests() {
    struct LockedFile final : disk::File {
        std::mutex mu;
        std::vector<uint8_t> at;
        bool write_at(uint64_t off, const uint8_t* p, size_t n, uint32_t* err) override {
            std::lock_guard lock(mu);
            if (at.size() < off + n) at.resize(off + n);
            std::memcpy(at.data() + off, p, n);
            return *err = 0, true;
        }
        bool read_at(uint64_t off, uint8_t* p, size_t n, uint32_t* err) override {
            std::lock_guard lock(mu);
            if (at.size() < off + n) return *err = 0, false;
            std::memcpy(p, at.data() + off, n);
            return *err = 0, true;
        }
    };
    const KilnOwner o = 9100;
    std::vector<std::pair<KilnContentHash, std::string>> blobs;
    for (int i = 0; i < 24; ++i) {
        std::string s(5000 + static_cast<size_t>(i), static_cast<char>('a' + i));  // distinct lengths: distinct host hashes
        KilnContentHash h{};
        check(op_blob_add(o, s.data(), s.size(), &h) == KILN_OK, "ram.race: register");
        blobs.emplace_back(h, std::move(s));
    }
    std::atomic<bool> stop{false}, bad{false};
    std::atomic<uint64_t> reads{0};
    std::vector<std::thread> readers;
    for (int t = 0; t < 4; ++t)
        readers.emplace_back([&] {
            std::vector<uint8_t> out(8000);
            while (!stop.load(std::memory_order_relaxed))
                for (const auto& [h, want] : blobs) {
                    size_t n = 0;
                    if (op_blob_read(&h, out.data(), out.size(), &n) != KILN_OK || n != want.size() ||
                        std::memcmp(out.data(), want.data(), n) != 0)
                        bad.store(true);
                    reads.fetch_add(1, std::memory_order_relaxed);
                }
        });
    wait_for([&] { return reads.load() > 200; });
    auto* box = new disk::Container(std::make_unique<LockedFile>(), "race.dat");
    std::string why;
    const bool in = store_disk_admit(box, &why);
    const uint64_t before = reads.load();
    wait_for([&] { return reads.load() > before + 200; });
    stop.store(true);
    for (auto& t : readers) t.join();
    check(in && !bad.load(), "ram.race: every read saw the blob while the RAM copies went (" + why + ")");
    op_revert_owner(o);
    disk::active().store(nullptr);
}

int main(int argc, char** argv) {
    KilnApi api{};
    api.log = log_line;
    api.service = fake_service;
    g_api = &api;
    g_self = 1;
    if (argc > 1 && std::string_view(argv[1]) == "--ebr-only") {
        g_S = 1;
        on_resource_system_ready(1);
        run_fast_path_and_ebr_tests();
        replaced_from_threads();
        run_release_race_tests();
        std::printf("%d passed, %d failed\n", g_pass, g_fail);
        return g_fail ? 1 : 0;
    }
    bool ok;
    const uint32_t graph_type = type_hash("keen::anim_graph::runtime_graph::AnimationGraphResource2_0", &ok);
    check(graph_type == kPlayerGraphType && graph_type == 0xa345050eu, "the graph type hash is FNV-1a of its qualified name (0xa345050e)");
    const uint32_t item_type = type_hash("keen::ItemInfo", &ok), other_type = 0x12345678u;
    const Key graph = key(kGraphGuid, graph_type);
    const Key other_graph = key("11111111-2222-3333-4444-555555555555", graph_type);  // another graph (an NPC's, say)
    const Key graph_guid_item = key(kGraphGuid, item_type);
    const Key graph_part1 = key(kGraphGuid, graph_type, 1);
    const Key item = key("22222222-3333-4444-5555-666666666666", item_type);
    const Key icon = key("33333333-4444-5555-6666-777777777777", KILN_ASSET_TYPE_UI_TEXTURE);
    const Key fresh = key("44444444-5555-6666-7777-888888888888", other_type);
    g_game[graph] = {kGraphHandle, "GAME-GRAPH"};
    g_game[other_graph] = {kOtherGraphHandle, "GAME-OTHER-GRAPH"};
    g_game[item] = {kItemHandle, "GAME-ITEM"};
    g_game[icon] = {kIconHandle, "GAME-ICON"};
    const KilnOwner manifest = 11, playeranim = 21, mod = 31;
    const std::string merged = "MERGED-GRAPH";

    // 1. Reserved before any pin: at boot (no resource system yet, where assets.json manifests are loaded) and once it is up.
    std::puts("-- 1: the graph key without the pin flag, before any pin");
    size_t mark = g_log.size();
    for (uint32_t f : {0u, (uint32_t)KILN_ASSET_PUT_OVERRIDE, (uint32_t)KILN_ASSET_PUT_NEW})
        check(put(manifest, graph, "MOD-GRAPH", f) == KILN_ERR_UNAVAILABLE, "boot: put (" + flag_name(f) + ") refused with KILN_ERR_UNAVAILABLE");
    check(items() == 0, "boot: nothing added");
    check(logged(mark, kGraphKeyText, "reserved for kiln.playeranim"), "boot: the log line names the key");
    unsigned readiness = 0;
    auto notify = +[](void* user) { ++*static_cast<unsigned*>(user); };
    check(op_when_resources_ready(notify, &readiness) == KILN_OK && readiness == 0, "registering before publication queues the callback");
    g_S = 1;
    on_resource_system_ready(1);
    check(readiness == 1, "normal resource publication runs the queued callback exactly once");
    check(op_when_resources_ready(notify, &readiness) == KILN_OK && readiness == 2, "registering after publication immediately replays ready");
    mark = g_log.size();
    for (uint32_t f : {0u, (uint32_t)KILN_ASSET_PUT_OVERRIDE, (uint32_t)KILN_ASSET_PUT_NEW})
        check(put(mod, graph, "MOD-GRAPH", f) == KILN_ERR_UNAVAILABLE, "up: put (" + flag_name(f) + ") refused with KILN_ERR_UNAVAILABLE");
    check(items() == 0, "up: nothing added");
    check(read(graph) == "GAME-GRAPH" && by_handle(kGraphHandle) == "<not served>", "up: the game's own graph is what is read and served");
    check(logged(mark, kGraphKeyText, "reserved for kiln.playeranim"), "up: the log line names the key");
    // resource_read copies the game's resident bytes off the game's threads too (the item icon worker, the names task): a
    // copy that would fault (the game moved or dropped the resource) is "not found", never a crash
    g_fake_copy_faults = true;
    check(read(item) == "<result " + std::to_string(KILN_ERR_NOT_FOUND) + ">", "a game resource whose bytes cannot be read is not found");
    g_fake_copy_faults = false;
    check(read(item) == "GAME-ITEM", "and read again once they can");

    // 2. The pin: kiln.playeranim's put.
    std::puts("-- 2: the pinning put");
    check(put(playeranim, graph, merged, KILN_ASSET_PUT_OVERRIDE | KILN_ASSET_PUT_PIN) == KILN_OK, "put (override|pin) accepted");
    check(read(graph) == merged, "resource_read gives the pinned bytes");
    check(by_handle(kGraphHandle) == merged, "served for the game's handle (an override)");
    check(items() == 1, "one item");

    // 3. Nobody puts a pinned key again, its owner included.
    std::puts("-- 3: puts after the pin");
    for (uint32_t f : {0u, (uint32_t)KILN_ASSET_PUT_OVERRIDE, (uint32_t)KILN_ASSET_PUT_NEW, (uint32_t)KILN_ASSET_PUT_PIN,
                       (uint32_t)(KILN_ASSET_PUT_OVERRIDE | KILN_ASSET_PUT_PIN)}) {
        mark = g_log.size();
        check(put(mod, graph, "MOD-GRAPH", f) == KILN_ERR_UNAVAILABLE && logged(mark, kGraphKeyText, "refused"),
              "another owner's put (" + flag_name(f) + ") refused, logged with the key");
    }
    for (uint32_t f : {(uint32_t)KILN_ASSET_PUT_OVERRIDE, (uint32_t)(KILN_ASSET_PUT_OVERRIDE | KILN_ASSET_PUT_PIN)}) {
        mark = g_log.size();
        check(put(playeranim, graph, "MERGED-AGAIN", f) == KILN_ERR_UNAVAILABLE && logged(mark, kGraphKeyText, "pinned"),
              "the pinning owner's own put (" + flag_name(f) + ") refused, logged with the key");
    }
    check(read(graph) == merged && by_handle(kGraphHandle) == merged && items() == 1, "the pinned bytes are still read and served; one item");

    // 4. No removal.
    std::puts("-- 4: removals");
    mark = g_log.size();
    check(remove(playeranim, graph) == KILN_ERR_UNAVAILABLE, "removal by the pinning owner refused");
    check(remove(mod, graph) == KILN_ERR_UNAVAILABLE, "removal by another owner refused");
    check(logged(mark, kGraphKeyText, "removal refused"), "the log line names the key");
    check(read(graph) == merged && by_handle(kGraphHandle) == merged && items() == 1, "the pinned bytes stay");

    // 5. revert_owner of the pinning owner (also what kiln.assets does when it sees the owner revoked).
    std::puts("-- 5: revert_owner of the pinning owner");
    check(put(playeranim, item, "PA-ITEM", KILN_ASSET_PUT_OVERRIDE) == KILN_OK && put(playeranim, fresh, "PA-NEW", KILN_ASSET_PUT_NEW) == KILN_OK,
          "the owner has two other resources");
    check(read(item) == "PA-ITEM" && read(fresh) == "PA-NEW" && items() == 3, "both served");
    op_revert_owner(playeranim);
    check(read(graph) == merged && by_handle(kGraphHandle) == merged, "the pinned bytes stay served");
    check(read(item) == "GAME-ITEM" && read(fresh) == "<result 2>" && by_handle(kItemHandle) == "<not served>" && items() == 1,
          "its other resources are gone");
    check(put(mod, graph, "MOD-GRAPH", KILN_ASSET_PUT_OVERRIDE) == KILN_ERR_UNAVAILABLE && read(graph) == merged, "the pin outlives the revert");

    // 6. What is not reserved: the reservation is the one key.
    std::puts("-- 6: neighbours of the key");
    check(!player_graph_key(other_graph) && !player_graph_key(graph_guid_item) && !player_graph_key(graph_part1) && player_graph_key(graph),
          "player_graph_key matches the graph key only");
    check(put(mod, other_graph, "MOD-OTHER-GRAPH", 0) == KILN_OK && read(other_graph) == "MOD-OTHER-GRAPH" &&
              by_handle(kOtherGraphHandle) == "MOD-OTHER-GRAPH",
          "another key of the graph type: put and served");
    check(put(mod, graph_guid_item, "MOD-SAME-GUID", KILN_ASSET_PUT_NEW) == KILN_OK && read(graph_guid_item) == "MOD-SAME-GUID",
          "the graph's GUID with another type: put and served");
    check(put(mod, graph_part1, "MOD-PART-1", 0) == KILN_OK && read(graph_part1) == "MOD-PART-1", "the graph's GUID and type, part 1: put and served");
    check(remove(mod, other_graph) == KILN_OK && remove(mod, graph_guid_item) == KILN_OK && remove(mod, graph_part1) == KILN_OK &&
              read(other_graph) == "GAME-OTHER-GRAPH" && read(graph_guid_item) == "<result 2>" && read(graph_part1) == "<result 2>",
          "and removed again");
    check(read(graph) == merged && items() == 1, "the pinned graph unchanged");

    // 7. The index is built again after 64 new keys (the delta): the pinned bytes come through it.
    std::puts("-- 7: more than 64 puts after the pin");
    const ResSnap* base_before;
    {
        ReadGuard g;
        base_before = g_res.load()->base;
    }
    bool all = true;
    for (int i = 0; i < 70; ++i) {
        char guid[40];
        std::snprintf(guid, sizeof guid, "55555555-0000-0000-0000-%012d", i);
        all = put(mod, key(guid, other_type), "MOD-NEW-" + std::to_string(i), KILN_ASSET_PUT_NEW) == KILN_OK && all;
    }
    bool rebuilt, in_base;
    {
        ReadGuard g;
        const ResView* v = g_res.load();
        rebuilt = v->base != base_before && v->delta->keys.size() < 64;
        in_base = v->base->keys.count(graph) == 1;
    }
    check(all && items() == 71, "70 new keys put");
    check(rebuilt, "the base was built again");
    check(in_base && read(graph) == merged && by_handle(kGraphHandle) == merged, "the pinned bytes are in it and served");
    check(put(mod, graph, "MOD-GRAPH", KILN_ASSET_PUT_OVERRIDE) == KILN_ERR_UNAVAILABLE && read(graph) == merged, "and still take no put");

    // 8. A pin of any key: refused while another owner has an item of it (the later item would be served), then holds.
    std::puts("-- 8: a pin over another owner's item");
    check(put(mod, item, "MOD-ITEM", KILN_ASSET_PUT_OVERRIDE) == KILN_OK, "another owner overrides a game key");
    mark = g_log.size();
    check(put(playeranim, item, "PA-ITEM", KILN_ASSET_PUT_OVERRIDE | KILN_ASSET_PUT_PIN) == KILN_ERR_UNAVAILABLE &&
              logged(mark, "22222222-3333-4444-5555-666666666666", "pin refused"),
          "a pin of it is refused, logged with the key");
    check(read(item) == "MOD-ITEM" && by_handle(kItemHandle) == "MOD-ITEM", "the other owner's bytes are served");
    check(remove(mod, item) == KILN_OK && put(playeranim, item, "PA-ITEM", KILN_ASSET_PUT_OVERRIDE | KILN_ASSET_PUT_PIN) == KILN_OK,
          "once it is gone, the pin is taken");
    check(put(mod, item, "MOD-ITEM", KILN_ASSET_PUT_OVERRIDE) == KILN_ERR_UNAVAILABLE && read(item) == "PA-ITEM", "and holds");

    // 9. The icon calls are puts and removals of a UI texture key too.
    std::puts("-- 9: icons on a pinned UI texture key");
    check(put(playeranim, icon, "PA-ICON", KILN_ASSET_PUT_OVERRIDE | KILN_ASSET_PUT_PIN) == KILN_OK && read(icon) == "PA-ICON", "a UI texture key pinned");
    g_client = true;
    g_fake_ui = true;
    Rgba img;
    img.w = img.h = 1;
    img.px = {1, 2, 3, 4};
    check(op_icon_register(mod, icon.g, img) == KILN_ERR_UNAVAILABLE, "icon_register of it refused");
    op_icon_remove(playeranim, icon.g);
    check(read(icon) == "PA-ICON" && by_handle(kIconHandle) == "PA-ICON", "icon_remove leaves it; the pinned bytes are served");

    // 10. What a dedicated server skips of an assets.json, by what the entry is (no mark in the file needed).
    std::puts("-- 10: the manifest entries only a game client uses");
    const uint32_t model = type_hash("keen::RenderModel", &ok), tmpl = type_hash("keen::ecs::TemplateResource", &ok), clip = type_hash("keen::JointAnimation", &ok);
    const uint32_t snd = type_hash("keen::SoundResource", &ok), cue = type_hash("keen::SoundContainerResource", &ok),
                   vo = type_hash("keen::VoiceoverResource", &ok);
    check(model == 0x177394c7u && client_only_type(model) && client_only_render_type(model) && client_only_type(type_hash("0x177394C7", &ok)),
          "a RenderModel, by name and by hex");
    check(client_only_type(type_hash("keen::RenderMaterialResource", &ok)) && client_only_type(type_hash("keen::RenderTextureResource", &ok)) &&
              client_only_type(type_hash("keen::UiTextureResource", &ok)) && client_only_type(KILN_ASSET_TYPE_UI_TEXTURE),
          "materials, textures and UI textures, each by its name's hash");
    check(client_only_type(snd) && client_only_type(cue) && !client_only_render_type(snd) && !client_only_render_type(cue),
          "SoundResource and SoundContainerResource are client-only, and not render-only model marks");
    check(!client_only_type(tmpl) && !client_only_type(clip) && !client_only_type(type_hash("keen::ImpactProgram", &ok)) &&
              !client_only_type(type_hash("keen::ModelHierarchyResource", &ok)) && !client_only_type(vo) &&
              !client_only_type(kPlayerGraphType) && !client_only_type(0),
          "what a server serves is not client-only");
    const std::vector<ManifestItem> entries = {
        {"blob", "cooked/blade.blob", 0, {}},                         // 0 a model's render data
        {"resource", "cooked/blade.bin", model, {"cooked/blade.blob"}},  // 1 the model that patches it in
        {"resource", "cooked/visual.bin", tmpl, {}},                  // 2 a visual template: both sides
        {"resource", "cooked/clip.bin", clip, {}},                    // 3 a clip: both sides
        {"blob", "cooked/shared.blob", 0, {}},                        // 4 patched into a model and into a template: a server needs it
        {"resource", "cooked/m2.bin", model, {"cooked\\shared.blob"}},  // 5
        {"resource", "cooked/t2.bin", tmpl, {"cooked/shared.blob"}},  // 6
        {"blob", "cooked/alone.blob", 0, {}},                         // 7 named by no resource: loaded
        {"blob", "", 0, {}},                                          // 8 a hash-only blob
        {"icon", "icons/a.png", 0, {}},                               // 9 the loader skips an icon by its kind
        {"resource", "cooked/Blade.bin", model, {"cooked/Blade.blob"}},  // 10 another spelling is another file here
        {"blob", "cooked/sound/chime.qoa", 0, {}},                    // 11 a sound's QOA blob
        {"resource", "cooked/sound/chime.sound.bin", snd, {"cooked/sound/chime.qoa"}},  // 12 client-only sound
        {"resource", "cooked/sound/chime.cue.bin", cue, {}},          // 13 client-only cue
        {"resource", "cooked/sound/hello.vo.bin", vo, {}},            // 14 voice-over: served on both sides
    };
    check(client_only_entries(entries) == std::vector<bool>{true, true, false, false, false, true, false, false, false, false, true, true, true, true, false},
          "models, sounds, cues and blobs only they patch in are skipped; templates, clips, voice-overs and shared blobs are loaded");
    check(client_only_entries({}).empty(), "an empty manifest");
    // a blob that overrides the game's content of a fixed hash: a server mod may read that hash, so the server keeps the override even
    // when a model patches the same file in (only "side": "client" in the manifest keeps it from a server)
    const std::vector<ManifestItem> fixed = {
        {"blob", "cooked/shared.blob", 0, {}, true},
        {"resource", "cooked/blade.bin", model, {"cooked/shared.blob"}, false},
        {"blob", "cooked/own.blob", 0, {}, false},
        {"resource", "cooked/other.bin", model, {"cooked/own.blob"}, false},
    };
    check(client_only_entries(fixed) == std::vector<bool>{false, true, true, true}, "a blob with a fixed hash is kept for the server, the model and a blob only it uses are not");

    // 11. Blob provenance (0.2.0-dev.28): every registration keeps owner, origin, sequence and override; which bytes are served is
    // decided as before (the last registration of a hash; an owner's second one replaces its first in place).
    std::puts("-- 11: blob provenance and the served winner");
    blob_provenance(manifest, mod, playeranim);

    // 12. The content blob catalog (0.2.0-dev.28).
    std::puts("-- 12: the content blob catalog");
    blob_catalog(manifest, mod, playeranim);

    // 13. A native owner the core revokes without revert_owner (0.2.0-dev.28): its registrations and served bytes go, deferred.
    std::puts("-- 13: an owner revoked without revert_owner");
    const Key spare = key("66666666-7777-8888-9999-aaaaaaaaaaaa", other_type);
    g_game[spare] = {104, "GAME-SPARE"};
    owner_revoked_without_revert(40, spare, 104, "GAME-SPARE", key("88888888-9999-aaaa-bbbb-cccccccccccc", KILN_ASSET_TYPE_UI_TEXTURE));
    settle();

    // 14. The game's own blob is read from its container alone (inbox 18e, 0.2.0-dev.29.2).
    std::puts("-- 14: a game blob reads its own bytes, not its container");
    game_blob_range();

    // 15. The hash text of assets.json's blob "hash" and the dump's "blob:" spec (dev.32 GT's lab; 31.x patch).
    std::puts("-- 15: the hash text: decimal size, hex words, nothing else");
    hash_text();

    // 16. resource_list of a type other than VFX (sweep s2): a game list that cannot be read is not an empty one.
    std::puts("-- 16: resource_list: an unreadable game list fails, a readable empty one does not");
    {
        const uint32_t list_type = 0x0badf00du, empty_type = 0x0badf00eu;
        const Key added = key("66666666-7777-8888-9999-aaaaaaaaaaaa", list_type);
        const Key game_own = key("77777777-8888-9999-aaaa-bbbbbbbbbbbb", list_type);
        check(put(161, added, "MOD-NEW", KILN_ASSET_PUT_NEW) == KILN_OK, "list: a mod's new resource of the type");
        g_game[game_own] = {0x5151, "GAME-LISTED"};
        KilnAssetKey listed[4]{};
        size_t n = 99;
        check(op_resource_list(list_type, nullptr, 0, &n) == KILN_ERR_BUFFER_TOO_SMALL && n == 2,
              "list: the probe counts the game's key and the new one");
        check(op_resource_list(list_type, listed, 4, &n) == KILN_OK && n == 2 &&
                  std::memcmp(listed[0].guid, game_own.g, 16) == 0 && std::memcmp(listed[1].guid, added.g, 16) == 0,
              "list: the game's keys, then the new ones");
        n = 99;
        check(op_resource_list(empty_type, nullptr, 0, &n) == KILN_OK && n == 0,
              "list: a readable list with no keys is KILN_OK and 0");
        g_fake_vfx_readable = false;
        n = 99;
        check(op_resource_list(0xe64ee036u, nullptr, 0, &n) == KILN_ERR_UNAVAILABLE && n == 0,
              "list: VFX also clears the count when the game list is unavailable");
        g_fake_vfx_readable = true;
        g_fake_type_list_readable = false;
        n = 99;
        check(op_resource_list(list_type, nullptr, 0, &n) == KILN_ERR_UNAVAILABLE && n == 0,
              "list: the probe of an unreadable game list fails instead of counting the new keys alone");
        n = 99;
        check(op_resource_list(list_type, listed, 4, &n) == KILN_ERR_UNAVAILABLE && n == 0,
              "list: an unreadable game list fails with room for every key");
        n = 99;
        check(op_resource_list(empty_type, nullptr, 0, &n) == KILN_ERR_UNAVAILABLE && n == 0,
              "list: an unreadable game list is not an empty one");
#ifndef KILN_ASSETS_VFX_BASELINE  // The historical store linked by run_vfx.sh has no dump helper.
        std::string dump = "previous list";
        check(resource_list_json(list_type, dump, n) == KILN_ERR_UNAVAILABLE && dump == "previous list",
              "list dump: a failed enumeration does not replace the previous list");
        g_fake_type_list_readable = true;
        check(resource_list_json(list_type, dump, n) == KILN_OK && n == 2 &&
                  dump.find(key_str(game_own)) != std::string::npos && dump.find(key_str(added)) != std::string::npos,
              "list dump: includes both the game and mod GUIDs");
#else
        g_fake_type_list_readable = true;
#endif
        check(op_resource_list(list_type, listed, 4, &n) == KILN_OK && n == 2, "list: a readable list again");
        check(op_resource_list(list_type, nullptr, 4, &n) == KILN_ERR_INVALID_ARGUMENT,
              "list: a nonempty result needs a destination when the capacity is sufficient");
        g_fake_copy_faults = true;
        check(op_resource_list(list_type, listed, 4, &n) == KILN_ERR_UNAVAILABLE && n == 0,
              "list: a failed game key copy leaves no usable count");
        g_fake_copy_faults = false;
        g_game.erase(game_own);
        check(remove(161, added) == KILN_OK, "list: the new resource is taken off");
    }

    // No type provider: icon writes must not guess a serialized texture layout.
    texture_fixture::available = false;
    g_client = true;
    g_fake_ui = true;
    Rgba missing_layout_image{1, 1, {255, 255, 255, 255}};
    const uint8_t missing_layout_guid[16] = {0x77};
    const size_t before_missing = items(), missing_log = g_log.size();
    check(op_icon_register(91, missing_layout_guid, missing_layout_image) == KILN_ERR_UNAVAILABLE,
          "icon write refuses a missing texture layout");
    check(items() == before_missing && logged(missing_log, "icon unavailable", "kiln.types unavailable"),
          "missing layout publishes nothing and names the reason");
    texture_fixture::available = true;
    const auto saved_types = texture_fixture::types();
    auto& moved_texture = texture_fixture::types().at("keen::UiTextureResource");
    moved_texture.size += 16;
    for (auto& f : moved_texture.fields) f.offset += 16;
    texture_fixture::types().at("keen::TextureType").values[0].value = 7;
    texture_fixture::types().at("keen::PixelFormat").values[0].value = 101;
    check(op_icon_register(91, missing_layout_guid, missing_layout_image) == KILN_OK,
          "icon write uses relocated reflected fields and enum values");
    Key moved_key{};
    std::memcpy(moved_key.g, missing_layout_guid, sizeof moved_key.g);
    moved_key.type = KILN_ASSET_TYPE_UI_TEXTURE;
    const std::string moved_bytes = read(moved_key);
    uint32_t moved_w = 0, moved_h = 0, moved_blob_size = 0;
    if (moved_bytes.size() == 72) {
        std::memcpy(&moved_w, moved_bytes.data() + 56, 4);
        std::memcpy(&moved_h, moved_bytes.data() + 60, 4);
        std::memcpy(&moved_blob_size, moved_bytes.data() + 16, 4);
    }
    check(moved_bytes.size() == 72 && moved_w == 1 && moved_h == 1 && moved_blob_size == 4 &&
              moved_bytes[64] == 7 && moved_bytes[65] == 101 && moved_bytes[66] == 1 && moved_bytes[67] == 0,
          "the served icon has the reflected resource size, header and hash location");
    op_revert_owner(91);
    texture_fixture::types() = saved_types;

    // 16. Lock-free resource hook mask and out-of-lock sync callback (lazy resource hooks).
    {
        static std::atomic<int> sync_calls{0};
        static std::atomic<uint8_t> last_mask{0};
        set_res_hooks_sync(+[]() -> bool {
            // Must run outside g_mu: store_status_json() takes g_mu.
            (void)store_status_json();
            last_mask.store(g_res_hook_mask.load(std::memory_order_acquire));
            sync_calls.fetch_add(1);
            return true;
        });
        const int before_sync = sync_calls.load();
        const Key ov = key("99999999-aaaa-bbbb-cccc-dddddddddddd", other_type);
        g_game[ov] = {777, "GAME-OV"};
        const KilnAssetKey ov_k = ak(ov);
        const char ov_bytes[] = "OVERRIDE";
        check(op_resource_put(92, &ov_k, ov_bytes, sizeof ov_bytes - 1, KILN_ASSET_PUT_OVERRIDE) == KILN_OK,
              "hook mask: override put succeeds");
        check((g_res_hook_mask.load() & kResHookHandles) != 0, "hook mask: handles bit set on active override");
        const Key nw = key("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", other_type);
        const KilnAssetKey nw_k = ak(nw);
        const char nw_bytes[] = "NEWRES";
        check(op_resource_put(92, &nw_k, nw_bytes, sizeof nw_bytes - 1, 0) == KILN_OK,
              "hook mask: new resource put succeeds");
        check((g_res_hook_mask.load() & (kResHookNew | kResHookHandles | kResHookEverNew)) ==
                  (kResHookNew | kResHookHandles | kResHookEverNew),
              "hook mask: new + handles + ever_new bits set on new resource");
        check(op_resource_remove(92, &nw_k) == KILN_OK, "hook mask: remove new resource");
        check((g_res_hook_mask.load() & kResHookNew) == 0 && (g_res_hook_mask.load() & kResHookHandles) != 0 &&
                  (g_res_hook_mask.load() & kResHookEverNew) != 0,
              "hook mask: new bit clears when new resource removed while override stays");
        check(op_resource_remove(92, &ov_k) == KILN_OK, "hook mask: remove override");
        check(sync_calls.load() > before_sync && last_mask.load() == g_res_hook_mask.load(),
              "hook mask: sync callback ran outside g_mu and observed final mask");
        set_res_hooks_sync(nullptr);
    }

    // 17. A lazy resource hook that did not install is retried at the next store calls, a bounded number of times.
    {
        static std::atomic<int> calls{0};
        static std::atomic<int> fail_left{0};
        set_res_hooks_sync(+[]() -> bool {
            calls.fetch_add(1);
            if (fail_left.load() > 0) {
                fail_left.fetch_sub(1);
                return false;
            }
            return true;
        });
        const Key nk = key("bbbbbbbb-cccc-dddd-eeee-ffffffffffff", other_type);
        const KilnAssetKey nk_k = ak(nk);
        const char nk_bytes[] = "RETRY";
        fail_left = 1;
        calls = 0;
        check(op_resource_put(93, &nk_k, nk_bytes, sizeof nk_bytes - 1, 0) == KILN_OK, "hook retry: new resource put");
        check(calls.load() >= 1, "hook retry: the mask change synced");
        (void)store_status_json();  // any store call: no mask change, a failed sync is retried
        check(calls.load() >= 2 && fail_left.load() == 0, "hook retry: the failed sync was retried at a later store call");
        const int settled = calls.load();
        (void)store_status_json();
        check(calls.load() == settled, "hook retry: a sync that went in is not retried");
        fail_left = 1000;
        calls = 0;
        check(op_resource_remove(93, &nk_k) == KILN_OK, "hook retry: remove (a mask change that fails)");
        for (int i = 0; i < 20; ++i) (void)store_status_json();
        check(calls.load() == static_cast<int>(kResHooksRetries), "hook retry: bounded retries while it keeps failing");
        // No new resource is served now, but synthetic handles were minted: ResourceData stays wanted (EverNew), so a stale
        // synthetic handle the game still holds is answered "not available" (hooks.cpp on_data_before), not passed on.
        check((g_res_hook_mask.load() & kResHookNew) == 0 && (g_res_hook_mask.load() & kResHookEverNew) != 0,
              "hook mask: EverNew stays once the new resources are gone");
        fail_left = 0;
        set_res_hooks_sync(nullptr);
    }

    // 18. A put the game does not take is never read or served, and hides nothing.
    std::puts("-- 18: skipped puts");
    skipped_puts();
    own_puts();
    replaced_resources();
    replaced_from_threads();
#ifdef KILN_ASSETS_HOOK_HANDLES
    std::puts("-- 19: handles of other loaders");
    hooked::other_loaders_handles(other_type);
#endif

    // mel-1211b: the store's side of the I/O ring decision. Every blob registration tells the decision its mod; Kiln's own
    // icons are not counted; and with Kiln's container out of the game's queue (the game kept its own file loading) the UI
    // cache's refill leaves icons FAILED, so their items keep aliasing to the base icon instead of drawing a blob no content
    // map has.
    {
        std::puts("-- ioring: who registers files, and icons when Kiln's container is out");
        g_client = true;
        g_fake_ui = true;
        g_ioring_notes.clear();
        KilnContentHash nh{};
        {
            RegCtx c;
            c.mod = "glow-mod";
            RegScope scope(c);
            check(op_blob_add(171, "GLOW-MOD-BLOB", 13, &nh) == KILN_OK, "ioring: a mod's blob registers");
        }
        check(g_ioring_notes.size() == 1 && g_ioring_notes[0].first == "glow-mod" && !g_ioring_notes[0].second,
              "ioring: the blob's mod is noted for the decision");
        std::vector<std::string> owners = blob_owners_now();
        check(std::find(owners.begin(), owners.end(), "glow-mod") != owners.end(), "ioring: blob_owners_now names the mod");
        const size_t before = owners.size();
        Rgba im;
        im.w = im.h = 1;
        im.px = {5, 6, 7, 8};
        const uint8_t kiln_icon[16] = {0xA1, 0xB2, 0xC3, 0xD4, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xAA, 0xBB, 0x01};
        check(op_icon_register(172, kiln_icon, im) == KILN_OK && op_icon_state(kiln_icon) == KILN_ICON_PENDING,
              "ioring: Kiln's own icon (no mod) registers");
        check(!g_ioring_notes.empty() && g_ioring_notes.back().second, "ioring: its pixels are noted as an icon's");
        owners = blob_owners_now();
        check(owners.size() == before, "ioring: Kiln's own icon does not count as files to serve");
        g_fake_ioring = 0;
        icons_after_populate(~0ull);
        check(op_icon_state(kiln_icon) == KILN_ICON_FAILED, "ioring: the game kept its own file loading: the icon is not served");
        g_fake_ioring = 1;
        const uint8_t mod_icon[16] = {0xA1, 0xB2, 0xC3, 0xD4, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xAA, 0xBB, 0x02};
        {
            RegCtx c;
            c.mod = "glow-mod";
            RegScope scope(c);
            check(op_icon_register(171, mod_icon, im) == KILN_OK, "ioring: a mod's icon registers");
        }
        icons_after_populate(~0ull);
        check(op_icon_state(mod_icon) == KILN_ICON_SERVED, "ioring: with Kiln's container in the queue the icon is served");
        op_icon_remove(172, kiln_icon);
        op_icon_remove(171, mod_icon);

        // Owners as the Gate names them (gate_binder.cpp name_of): a Kiln service's owner carries "kiln.<service>" as its mod
        // (the null item's icon is kiln.content's), so it must not count as a mod's; kiln.skills' "skills:<mod>" owner is
        // named by no rule, and its hint names the mod.
        set_owner_names([](KilnOwner o) {
            OwnerNameRec r;
            if (o == 181) r.mod = r.label = "kiln.content", r.known = true, r.service = true;
            if (o == 182) r.hint = "talent-mod";
            if (o == 183) r.mod = r.label = "kiln.vfx", r.known = true, r.service = true;
            return r;
        });
        std::string label;
        check(owner_mod(181, &label).empty() && label == "kiln.content", "ioring: a Kiln service's owner is Kiln's own, not a mod");
        check(owner_mod(182, &label) == "talent-mod" && label == "talent-mod", "ioring: an unnamed owner's hint names its mod");
        const size_t base = blob_owners_now().size();
        const uint8_t null_icon[16] = {0xA1, 0xB2, 0xC3, 0xD4, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xAA, 0xBB, 0x03};
        const uint8_t talent_icon[16] = {0xA1, 0xB2, 0xC3, 0xD4, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xAA, 0xBB, 0x04};
        check(op_icon_register(181, null_icon, im) == KILN_OK && blob_owners_now().size() == base,
              "ioring: the null item's icon (kiln.content's owner) does not count as files to serve");
        im.px = {9, 9, 9, 9};
        check(op_icon_register(182, talent_icon, im) == KILN_OK, "ioring: a talent icon registers");
        owners = blob_owners_now();
        check(owners.size() == base + 1 && std::find(owners.begin(), owners.end(), "talent-mod") != owners.end(),
              "ioring: a talent icon counts for its mod");
        check(op_blob_add(183, "VFX-COOK-BLOB", 13, &nh) == KILN_OK, "ioring: kiln.vfx's blob for a mod registers");
        owners = blob_owners_now();
        check(std::find(owners.begin(), owners.end(), "kiln.vfx") != owners.end(), "ioring: a service's blob (not an icon) counts by its name");
        op_icon_remove(181, null_icon);
        op_icon_remove(182, talent_icon);
        op_blob_remove(183, &nh);
        set_owner_names(nullptr);
    }

    // dev.33 assets.disk_container (container_disk.h): the store's side. Offsets are the registration's own and never handed
    // out twice; the disk container is admitted with every blob so far written and read back; from then on a blob is
    // written before the content snapshot lists it, and one the disk refuses (full) is refused to its caller, the earlier
    // registration of its hash staying served; an icon whose pixels are refused is refused whole.
    {
        std::puts("-- disk container: stable offsets, admission, write before advertise, a full disk");
        struct MemFile final : disk::File {
            std::map<uint64_t, uint8_t> at;  // sparse
            int writes = 0, fail_write_at = -1;
            bool reads_fail = false;    // the drive refuses every read (error 23: a bad sector)
            uint64_t ends_at = ~0ull;   // the file is shorter than what was written: a read past here comes up short
            bool write_at(uint64_t off, const uint8_t* p, size_t n, uint32_t* err) override {
                if (writes++ == fail_write_at) return *err = 112, false;
                for (size_t i = 0; i < n; ++i) at[off + i] = p[i];
                return *err = 0, true;
            }
            bool read_at(uint64_t off, uint8_t* p, size_t n, uint32_t* err) override {
                if (reads_fail) return *err = 23, false;
                if (off + n > ends_at) return *err = 0, false;
                for (size_t i = 0; i < n; ++i) {
                    auto it = at.find(off + i);
                    p[i] = it == at.end() ? 0 : it->second;
                }
                return *err = 0, true;
            }
            std::string bytes(uint64_t off, size_t n) const {
                std::string out(n, '\0');
                for (size_t i = 0; i < n; ++i) {
                    auto it = at.find(off + i);
                    out[i] = it == at.end() ? 0 : static_cast<char>(it->second);
                }
                return out;
            }
        };
        const auto offset_of = [](const KilnContentHash& c) -> int64_t {
            const ContentSnap* cs = g_content.load();
            if (!cs) return -1;
            auto it = cs->entries.find(hk(c));
            return it == cs->entries.end() ? -1 : static_cast<int64_t>(it->second);
        };
        const KilnOwner o = 191;
        const auto read_back = [](const KilnContentHash& c) {  // what blob_read gives (blob() reads at most 64 bytes)
            std::vector<uint8_t> v(256);
            size_t n = 0;
            return op_blob_read(&c, v.data(), v.size(), &n) == KILN_OK ? std::string(v.begin(), v.begin() + n) : std::string("<refused>");
        };
        // The host bcrypt shim gives a zero digest (a blob's hash is {size, 0, 0, 0}): each blob here has its own length.
        const auto bytes_of = [](char tag, size_t n) { return std::string("DISK-") + std::string(n - 5, tag); };
        const std::string A = bytes_of('A', 101), B = bytes_of('B', 102), C = bytes_of('C', 103), D = bytes_of('D', 104),
                          E = bytes_of('E', 105), F = bytes_of('F', 106), G = bytes_of('G', 107);
        KilnContentHash a{}, b{}, c{};
        check(op_blob_add(o, A.data(), A.size(), &a) == KILN_OK && op_blob_add(o, B.data(), B.size(), &b) == KILN_OK,
              "disk: two blobs register before the decision");
        // the cooks name a model's or a long sound's file twice (a blob entry and the resource's patch blob): one copy
        const auto ram_of = [&](const KilnContentHash& h) -> const uint8_t* {  // the RAM copy the snapshot hands out; null: none
            const int64_t at = offset_of(h);
            ReadGuard g;
            for (const Extent& e : g_content.load()->extents)
                if (static_cast<int64_t>(e.offset) == at) return e.data;
            return nullptr;
        };
        const uint8_t* once = ram_of(b);
        KilnContentHash again{};
        check(once && op_blob_add(o, B.data(), B.size(), &again) == KILN_OK && ram_of(b) == once,
              "ram.twice: the same bytes registered again keep the copy Kiln has");
        const int64_t off_a = offset_of(a), off_b = offset_of(b);
        check(off_a >= 0 && off_b > off_a && off_a % static_cast<int64_t>(disk::kAlign) == 0 && off_b % static_cast<int64_t>(disk::kAlign) == 0,
              "disk: each has its own 16 KiB step (" + std::to_string(off_a) + ", " + std::to_string(off_b) + ")");
        op_blob_remove(o, &a);
        check(op_blob_add(o, C.data(), C.size(), &c) == KILN_OK && offset_of(c) == off_b && offset_of(b) == off_a,
              "legacy.offsets: until disk admission, a removal packs the remaining extents as before");
        KilnContentHash game{4, 0xD15C, 0xD15C, 0xD15C};
        check(op_blob_override(o, &game, "OLD1", 4) == KILN_OK, "disk: an override of a game hash");
        const int64_t off_old = offset_of(game);
        check(op_blob_override(o, &game, "NEW2", 4) == KILN_OK && offset_of(game) == off_old,
              "legacy.offsets: replacements keep their place until disk admission");

        // admission that fails (the disk refuses the first write): nothing changes, no container is active
        auto* bad = new MemFile;
        bad->fail_write_at = 0;
        auto* refused = new disk::Container(std::unique_ptr<disk::File>(bad), "bad.dat");
        std::string why;
        const bool refused_ok = !store_disk_admit(refused, &why);
        check(refused_ok && disk::active().load() == nullptr && why.find("disk is full") != std::string::npos,
              "disk.admit: a container the disk refuses is not admitted (" + why + ")");
        check(ram_of(b) != nullptr && read_back(b) == B, "ram.kept: a refused container leaves the RAM copies as they were");
        KilnContentHash d{};
        const int bad_writes = bad->writes;
        check(op_blob_add(o, D.data(), D.size(), &d) == KILN_OK && bad->writes == bad_writes, "disk.admit: later blobs never touch it");

        KilnContentHash empty{};
        check(op_blob_add(o, nullptr, 0, &empty) == KILN_OK, "disk.admit: empty registration before the decision");
        // admission: every registered blob is in the file at its offset before the store switches over
        auto* mem = new MemFile;
        auto* box = new disk::Container(std::unique_ptr<disk::File>(mem), "mem.dat");
        const auto counted = [] { return nlohmann::json::parse(store_memory_json()).at("cooked").get<uint64_t>(); };
        const uint64_t counted_before = counted();
        check(store_disk_admit(box, &why) && disk::active().load() == box, "disk.admit: the container is admitted");
        check(counted_before >= counted() + B.size() + C.size() + D.size() + 4,
              "ram.released: the memory line counts the freed copies no more (" + std::to_string(counted_before) + " before, " + std::to_string(counted()) + " after)");
        check(mem->bytes(offset_of(b), B.size()) == B && mem->bytes(offset_of(c), C.size()) == C &&
                  mem->bytes(offset_of(d), D.size()) == D && mem->bytes(offset_of(game), 4) == "NEW2",
              "disk.admit: every blob the content map lists is in the file at its offset");

        const auto old = offset_of(game);
        const auto empty_end = offset_of(empty) + static_cast<int64_t>(disk::kAlign);
        check(op_blob_override(o, &game, "KEEP", 4) == KILN_OK && offset_of(game) >= empty_end && offset_of(game) > old &&
                  mem->bytes(old, 4) == "NEW2", "disk.offsets: a replaced registration remains readable at its old offset");
        const auto removed = offset_of(game);
        op_blob_remove(o, &game);
        check(op_blob_override(o, &game, "NEW2", 4) == KILN_OK && offset_of(game) > removed &&
                  mem->bytes(removed, 4) == "KEEP", "disk.offsets: a removed registration remains readable after a new put");
        check(!store_disk_admit(box, &why), "disk.admit: a second admission cannot rewrite active extents");
        // after admission the file is the only copy: nothing is handed out from RAM, and reads come from the file
        {
            bool none = true;
            ReadGuard g;
            for (const Extent& e : g_content.load()->extents) none = none && !e.data;
            check(none, "ram.released: no blob keeps a RAM copy once the content file has it");
        }
        mem->at[static_cast<uint64_t>(offset_of(b))] = 'x';
        check(read_back(b) == "x" + B.substr(1), "ram.read: blob_read reads the content file");
        mem->at[static_cast<uint64_t>(offset_of(b))] = static_cast<uint8_t>(B[0]);
        {
            const size_t mark = g_log.size();
            std::vector<uint8_t> out(256);
            size_t n = 0;
            mem->reads_fail = true;
            const KilnResult bad_drive = op_blob_read(&b, out.data(), out.size(), &n);
            mem->reads_fail = false, mem->ends_at = static_cast<uint64_t>(offset_of(b));
            const KilnResult cut = op_blob_read(&b, out.data(), out.size(), &n);
            mem->ends_at = ~0ull;
            check(bad_drive == KILN_ERR_INTERNAL && cut == KILN_ERR_INTERNAL && read_back(b) == B,
                  "ram.read-fails: a read the drive refuses, or a short one, is an error to the caller and only that read");
            check(lines_with(mark, "content file", "error 23") == 1 && lines_with(mark, "content file", "reading") == 2,
                  "ram.read-fails: each says which blob and why");
            size_t need = 0;
            check(op_blob_read(&b, nullptr, 0, &need) == KILN_ERR_BUFFER_TOO_SMALL && need == B.size(),
                  "ram.size: the size is asked without a read");
        }
        {
            const int writes_now = mem->writes;
            const int64_t at = offset_of(b);
            check(op_blob_add(o, B.data(), B.size(), &again) == KILN_OK && mem->writes == writes_now && offset_of(b) == at,
                  "ram.twice-disk: the same bytes again are not written again");
        }
        // after admission: written and read back before the snapshot lists it
        KilnContentHash e{};
        const int writes = mem->writes;
        check(op_blob_add(o, E.data(), E.size(), &e) == KILN_OK && mem->writes == writes + 1 && offset_of(e) > offset_of(d) &&
                  mem->bytes(offset_of(e), E.size()) == E && read_back(e) == E,
              "disk.publish: a later blob is in the file at the offset the content map lists");

        // a full disk: the registration is refused, nothing lists it, the earlier bytes of the hash stay served
        const uint64_t gen = g_content_gen.load();
        mem->fail_write_at = mem->writes;
        KilnContentHash f{};
        check(op_blob_add(o, F.data(), uint64_t{1} << 32, &f) == KILN_ERR_INVALID_ARGUMENT && mem->writes == mem->fail_write_at,
              "disk.full: a blob too large for its hash is refused before copying");
        check(op_blob_add(o, F.data(), F.size(), &f) == KILN_ERR_UNAVAILABLE, "disk.full: a blob the disk refuses is refused to its caller");
        f = KilnContentHash{12, 0, 0, 0};
        {
            HashK fh = content_hash_of(F.data(), F.size());
            f = KilnContentHash{fh.size, fh.h0, fh.h1, fh.h2};
        }
        check(offset_of(f) == -1 && g_content_gen.load() == gen, "disk.full: no content snapshot lists it");
        const int64_t served = offset_of(game);
        mem->fail_write_at = mem->writes;
        check(op_blob_override(o, &game, "BAD3", 4) == KILN_ERR_UNAVAILABLE && offset_of(game) == served &&
                  mem->bytes(served, 4) == "NEW2" && blob(hk(game)) == "NEW2",
              "disk.full: a refused replacement leaves the earlier registration served, bytes and all");
        KilnContentHash g{};
        check(op_blob_add(o, G.data(), G.size(), &g) == KILN_OK && offset_of(g) > served && offset_of(g) > offset_of(e) + 2 * static_cast<int64_t>(disk::kAlign) - 1,
              "disk.full: the refused registrations' offsets are burned (never handed out again)");

        // an icon whose pixels the disk refuses: refused whole, no UI texture names missing bytes
        g_client = true;
        g_fake_ui = true;
        Rgba im;
        im.w = im.h = 1;
        im.px = {1, 2, 3, 4};
        const uint8_t disk_icon[16] = {0xD1, 0x5C, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x01};
        mem->fail_write_at = mem->writes;
        check(op_icon_register(o, disk_icon, im) == KILN_ERR_UNAVAILABLE && op_icon_state(disk_icon) == KILN_ICON_NONE,
              "disk.icon: an icon whose pixels the disk refuses is refused, no UI texture registered");
        check(op_icon_register(o, disk_icon, im) == KILN_OK, "disk.icon: once the disk takes them the icon registers");
        g_fake_ioring = 0;
        box->transition(disk::Queue::Opening);
        icons_after_populate(~0ull);  // the UI key can arrive before its reader
        check(op_icon_state(disk_icon) == KILN_ICON_PENDING, "disk.icon: a populated key still waits for queue admission");
        box->transition(disk::Queue::Live);
        check(op_icon_state(disk_icon) == KILN_ICON_SERVED, "disk.icon: a populated disk-backed icon is served");
        const auto before_replace = g_icon_want.load();
        check(op_icon_register(o, disk_icon, im) == KILN_OK, "disk.icon: replacement while the old refill runs");
        icons_after_populate(before_replace);
        check(op_icon_state(disk_icon) == KILN_ICON_PENDING, "disk.icon: an old refill cannot serve a newer icon");
        icons_after_populate(g_icon_want.load());
        check(op_icon_state(disk_icon) == KILN_ICON_SERVED, "disk.icon: current refill serves the replacement");
        box->transition(disk::Queue::Closed);
        check(op_icon_state(disk_icon) == KILN_ICON_FAILED, "disk.icon: an earlier served icon loses the withdrawn queue");
        check(op_icon_register(o, disk_icon, im) == KILN_ERR_UNAVAILABLE,
              "disk.icon: a refused queue takes no later registrations");
        box->transition(disk::Queue::Opening);
        check(op_icon_state(disk_icon) == KILN_ICON_FAILED, "disk.icon: the withdrawn queue stays off for this process");
        g_fake_ioring = 1;
        op_icon_remove(o, disk_icon);
        const auto pending = offset_of(g);
        op_revert_owner(o);
        check(offset_of(g) == -1 && mem->bytes(pending, G.size()) == G && mem->bytes(old, 4) == "NEW2",
              "disk.retire: removal of the owner preserves bytes at both old and pending offsets");
        // no memory while the RAM copies go: the content file is in use by then, so its caller must not see an exception
        // (it would delete the file under the store)
        {
            drop_every_blob();
            disk::active().store(nullptr);
            const std::string K = bytes_of('K', 111);
            KilnContentHash k{};
            check(op_blob_add(o, K.data(), K.size(), &k) == KILN_OK, "disk.commit: a blob before the admission");
            auto* late = new disk::Container(std::make_unique<MemFile>(), "late.dat");
            bool in = false, escaped = false;
            g_log_throws = "no longer in memory";
            try {
                in = store_disk_admit(late, &why);
            } catch (const std::bad_alloc&) {
                escaped = true;
            }
            g_log_throws = nullptr;
            check(in && !escaped && disk::active().load() == late && read_back(k) == K,
                  "disk.commit: an admitted content file stays, whatever fails after it is in use");
            op_revert_owner(o);
        }
#ifndef KILN_ASSETS_VFX_BASELINE
        // a long sound with the content file on disk: the game reads the file itself; one the disk refuses is said
        {
            bool ok;
            const uint32_t sound_type = type_hash("keen::SoundResource", &ok);
            // a fresh content file (the icon cases above withdrew theirs): a sound registered before it is admitted is said then
            drop_every_blob();
            disk::active().store(nullptr);
            mem = new MemFile;
            box = new disk::Container(std::unique_ptr<disk::File>(mem), "sound.dat");
            const Key early = key("a0000000-0000-4000-8000-000000000010", sound_type);
            KilnContentHash early_h{};
            const std::string early_bytes = take_bytes(75'009, 20);
            check(op_blob_add(o, early_bytes.data(), early_bytes.size(), &early_h) == KILN_OK &&
                      put(o, early, sound_resource(hk(early_h)), KILN_ASSET_PUT_NEW) == KILN_OK,
                  "sound.disk: a sound put before the content file is admitted");
            const size_t admit_mark = g_log.size();
            std::string refused_why;
            check(store_disk_admit(box, &refused_why) &&
                      lines_with(admit_mark, "a0000000-0000-4000-8000-000000000010", "Kiln cannot see the read") == 1,
                  "sound.disk: at admission, one line that Kiln cannot see the game's read of it (" + refused_why + ")");
            {
                const HashK named = content_hash_of(early_bytes.data(), early_bytes.size()), game = game_hash(early_bytes);
                ReadGuard g;
                const ContentSnap* cs = g_content.load();
                check(cs->entries.count(named) && cs->entries.count(game) && cs->entries.at(named) == cs->entries.at(game),
                      "sound.shares-admit: a copy made before admission shares the blob's place in the file");
            }
            const auto sound_on_disk = [&](const Key& k, const std::string& bytes, bool unreadable) {
                KilnContentHash h{};
                if (op_blob_add(o, bytes.data(), bytes.size(), &h) != KILN_OK) return false;
                mem->reads_fail = unreadable;
                const bool ok_put = put(o, k, sound_resource(hk(h)), KILN_ASSET_PUT_NEW) == KILN_OK;
                mem->reads_fail = false;
                return ok_put;
            };
            const Key told = key("a0000000-0000-4000-8000-000000000011", sound_type);
            size_t mark = g_log.size();
            const int writes_before = mem->writes;
            check(sound_on_disk(told, take_bytes(80'011, 21), false) && served_hash(told) == game_hash(take_bytes(80'011, 21)) &&
                      store_sound_take(told.g) == KILN_ASSETS_SOUND_UNKNOWN &&
                      lines_with(mark, "a0000000-0000-4000-8000-000000000011", "Kiln cannot see the read") == 1,
                  "sound.disk: served under the game's hash, one line that Kiln cannot see the read");
            {
                const std::string bytes = take_bytes(80'011, 21);
                const HashK named = content_hash_of(bytes.data(), bytes.size()), game = game_hash(bytes);
                ReadGuard g;
                const ContentSnap* cs = g_content.load();
                check(mem->writes == writes_before + 1 && cs->entries.count(named) && cs->entries.count(game) &&
                          cs->entries.at(named) == cs->entries.at(game),
                      "sound.shares: the copy under the game's hash is the blob's own place in the file, written once");
            }
            const Key unreadable = key("a0000000-0000-4000-8000-000000000012", sound_type);
            mark = g_log.size();
            check(sound_on_disk(unreadable, take_bytes(90'013, 22), true) && store_sound_take(unreadable.g) == KILN_ASSETS_SOUND_REFUSED &&
                      lines_with(mark, "a0000000-0000-4000-8000-000000000012", "will not play") == 1,
                  "sound.unreadable: a blob the file will not give back: the sound is said and reads refused");
        }
#endif
        drop_every_blob();
        disk::active().store(nullptr);  // the rest of the process's tests run without it
    }

    // 17. A mod's sound over 1 s (2026-12-22): the game reads its blob and checks it against the resource's hash.
    std::puts("-- 17: long sounds: the blob passes the game's own check");
#ifndef KILN_ASSETS_VFX_BASELINE
    streamed_sounds(manifest);
#endif

    std::puts("-- 20: overrides put while a world runs, and whose a block is");
    late_overrides();
    graphs_told();
    // 21. The host's memory line (kiln_assets_internal.h memory, model_mods): the copies Kiln keeps, by mod and by kind.
    std::puts("-- 21: the copies Kiln keeps, by mod");
    {
        set_owner_names([](KilnOwner o) {
            OwnerNameRec r;
            if (o == 301) r.mod = "alpha.mod", r.known = true;
            if (o == 302) r.mod = r.label = "kiln.vfx.dll", r.known = true, r.service = true;
            if (o == 303) r.mod = r.label = "kiln.content", r.known = true, r.service = true;
            return r;
        });
        const auto held = [] { return nlohmann::json::parse(store_memory_json()); };
        const auto of = [](const nlohmann::json& j, const std::string& mod) {
            for (const auto& m : j.at("mods"))
                if (m.at(0) == mod) return std::make_pair(m.at(1).get<uint64_t>(), m.at(2).get<uint64_t>());
            return std::make_pair(uint64_t{0}, uint64_t{0});
        };
        const auto hash_for = [](uint32_t size, uint32_t n) { return KilnContentHash{size, 0x18181818u, n, 7u}; };
        const auto before = held();
        const std::string mine(1000, 'a'), picture(2000, 'b'), stock(300, 'c');
        KilnContentHash added{};
        check(op_blob_add(301, mine.data(), mine.size(), &added) == KILN_OK, "memory: a mod's blob");
        const KilnContentHash ph = hash_for(2000, 1), sh = hash_for(300, 2);
        check(op_blob_override(302, &ph, picture.data(), picture.size()) == KILN_OK, "memory: an effect picture kiln.vfx serves");
        store_blob_for(302, "beta.mod", ph);
        check(op_blob_override(302, &sh, stock.data(), stock.size()) == KILN_OK, "memory: effect data of kiln.vfx's own");
        auto now = held();
        check(now.at("cooked").get<uint64_t>() - before.at("cooked").get<uint64_t>() == 1000 &&
                  now.at("effects").get<uint64_t>() - before.at("effects").get<uint64_t>() == 2300,
              "memory: cooked files and effects apart: " + now.dump());
        check(of(now, "alpha.mod") == std::make_pair(uint64_t{1000}, uint64_t{0}) && of(now, "beta.mod") == std::make_pair(uint64_t{0}, uint64_t{2000}),
              "memory: each mod's own, effect data of no mod counted for none: " + now.dump());
        for (const auto& m : now.at("mods"))
            check(m.at(0).get<std::string>().rfind("kiln.", 0) != 0, "memory: a Kiln service is no mod: " + m.dump());
        // A model: its name is the game's (keen::RenderModel: debugName, a BlobString, at offset 0).
        const auto model = [](const std::string& name) {
            std::string b(8, 0);
            const int32_t rel = 8;
            const uint32_t len = static_cast<uint32_t>(name.size());
            std::memcpy(b.data(), &rel, 4);
            std::memcpy(b.data() + 4, &len, 4);
            return b + name;
        };
        const Key body = key("a1800000-0000-4000-8000-000000000001", 0x177394c7u), other = key("a1800000-0000-4000-8000-000000000002", 0x177394c7u),
                  twin = key("a1800000-0000-4000-8000-000000000003", 0x177394c7u), plain = key("a1800000-0000-4000-8000-000000000004", 0x11112222u),
                  bad = key("a1800000-0000-4000-8000-000000000005", 0x177394c7u);
        const std::string body_bytes = model("cave_wyrm_body");
        check(put(301, body, body_bytes, KILN_ASSET_PUT_NEW) == KILN_OK && put(303, other, model("lantern"), KILN_ASSET_PUT_NEW) == KILN_OK &&
                  put(301, plain, model("cave_wyrm_wing"), KILN_ASSET_PUT_NEW) == KILN_OK &&
                  put(301, bad, std::string("\xff\xff\xff\x7f\x10\x00\x00\x00", 8), KILN_ASSET_PUT_NEW) == KILN_OK,
              "memory: models are put");
        {
            RegCtx c;
            c.mod = "gamma.mod";
            RegScope scope(c);
            check(put(304, twin, model("cave_wyrm_body"), KILN_ASSET_PUT_NEW) == KILN_OK, "memory: a second mod's model of the same name");
        }
        check(store_model_mods("cave_wyrm_body") == "alpha.mod, gamma.mod", "memory: the mods of a model: " + store_model_mods("cave_wyrm_body"));
        check(store_model_mods("cave_wyrm_wing").empty(), "memory: a resource that is no model names nobody");
        check(store_model_mods("lantern").empty() && store_model_mods("cave_wyrm").empty() && store_model_mods("").empty(),
              "memory: Kiln's own model, a part of a name and no name name nobody");
        now = held();
        check(of(now, "alpha.mod").first == 1000 + body_bytes.size() + model("cave_wyrm_wing").size() + 8, "memory: resources count: " + now.dump());
        op_revert_owner(301);
        now = held();
        check(of(now, "alpha.mod").first == 0 && store_model_mods("cave_wyrm_body") == "gamma.mod", "memory: a removed mod's copies are not listed");
        for (const KilnOwner o : {302, 303, 304}) op_revert_owner(o);
        set_owner_names(nullptr);
    }

    // The first model with a swinging line that has a wind (../line_wind_format.h) is told on, once, whoever listens first.
    {
        const auto swinging = [](bool wind) {  // RenderModel.chain, one RenderModelChain2, the cook's mark in it
            std::string b(0x120 + 140, 0);
            const int32_t chain = 0x100 - 0xe0, lines = 0x120 - 0x108;
            const uint32_t one = 1;
            std::memcpy(b.data() + 0xe0, &chain, 4);
            std::memcpy(b.data() + 0x108, &lines, 4);
            std::memcpy(b.data() + 0x10c, &one, 4);
            b[0x120] = 1;
            if (wind) std::memcpy(b.data() + 0x121, "KW1", 3);
            return b;
        };
        int told = 0;
        const auto count = +[](void* user) {
            ++*static_cast<int*>(user);
            // none of the store's locks is held
            const Key again = key("a1900000-0000-4000-8000-000000000009", 0x11112222u);
            check(put(311, again, "x", KILN_ASSET_PUT_NEW) == KILN_OK && remove(311, again) == KILN_OK, "wind: the listener can use the store");
        };
        const Key still = key("a1900000-0000-4000-8000-000000000001", 0x177394c7u), windy = key("a1900000-0000-4000-8000-000000000002", 0x177394c7u),
                  more = key("a1900000-0000-4000-8000-000000000003", 0x177394c7u), other = key("a1900000-0000-4000-8000-000000000004", 0x11112222u);
        store_on_windy_model(count, &told);
        check(put(311, still, swinging(false), KILN_ASSET_PUT_NEW) == KILN_OK && put(311, other, swinging(true), KILN_ASSET_PUT_NEW) == KILN_OK && told == 0,
              "wind: a line without one and a resource that is no model say nothing");
        check(put(311, windy, swinging(true), KILN_ASSET_PUT_NEW) == KILN_OK && told == 1, "wind: the first model with a wind is told on");
        check(put(311, more, swinging(true), KILN_ASSET_PUT_NEW) == KILN_OK && told == 1, "wind: and no other");
        store_on_windy_model(nullptr, nullptr);
        check(told == 1, "wind: taking the listener back calls nobody");
        store_on_windy_model(count, &told);
        check(told == 2, "wind: a later listener hears of it at once");
        store_on_windy_model(nullptr, nullptr);
        op_revert_owner(311);
    }

    run_fast_path_and_ebr_tests();

    std::printf("%d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
