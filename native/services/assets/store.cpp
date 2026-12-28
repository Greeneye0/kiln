// SPDX-License-Identifier: MIT
// kiln.assets: the store (resources, content blobs, icons). The hooks (hooks.cpp) read immutable snapshots this file
// publishes under one lock. Memory the game may hold a pointer into is never freed.
//
// Everything reduces to two kinds of registration:
//  - a resource: bytes served for a KilnAssetKey, either new (synthetic handle, added to its type's list) or an
//    override of a game resource (keeps the game's handle, swaps the data).
//  - a content blob: bytes served for a ContentHash, either new (hash derived from the bytes) or an override of a
//    game hash. Resources reference blobs; the client streams a blob when it needs the resource's pixels / mesh.
// An icon is a blob (RGBA8 pixels) + a new UiTextureResource that references it, plus a tracked UI state for the GUID.
#include <algorithm>
#include <new>
#include <optional>
#include <string_view>
#include <thread>
#include <unordered_set>
#include <utility>

#if defined(__SANITIZE_THREAD__)
#define KA_TSAN 1
#elif defined(__has_feature)
#if __has_feature(thread_sanitizer)
#define KA_TSAN 1
#endif
#endif

#if defined(__linux__) && !defined(KA_TSAN)
#include <linux/membarrier.h>
#include <sys/syscall.h>
#include <unistd.h>
#endif

#include "nlohmann/json.hpp"

#include "../vfx/cook/contenthash.h"  // the game's ContentHash (a streamed sound's bytes are checked against it)
#include "../line_wind_format.h"
#include "assets.h"
#include "container_disk.h"
#include "kiln_assets_internal.h"
#include "registry.h"
#include "services/kiln_bodies.h"
#include "texture_layout.h"
#include "vfx_preflight.h"

namespace ka {

const KilnApi* g_api = nullptr;
KilnOwner g_self = 0;
bool g_client = false;
std::atomic<const ResView*> g_res{nullptr};
std::atomic<uint8_t> g_res_hook_mask{0};
std::atomic<uint32_t> g_res_vanilla_overrides{0};
std::atomic<uint32_t> g_res_synth_end{kSynthBase};
std::atomic<uint64_t> g_res_new_type_bloom{0};
std::atomic<const ContentSnap*> g_content{nullptr};
std::atomic<uint64_t> g_content_gen{0};
std::atomic<const IconSnap*> g_icons{nullptr};
std::atomic<uint64_t> g_icon_want{0};
std::atomic<uint64_t> g_icon_served{0};
#ifdef KILN_ASSETS_CATALOG_TEST
void cleanup_worker_started();  // the host test can hold the cleanup thread before it takes g_mu
#endif

// ---- readers and reclamation (per-thread alignas(64) EBR slots) -----------------------------------------------
// Eliminates cross-core cache-line bouncing on hot ResourceData / ResourceByKey / icon_state reads.
// On native Windows (outside Wine/Proton) and Linux without TSan (when membarrier PRIVATE_EXPEDITED is available),
// ReadGuard uses release stores + compiler signal fence (ZERO LOCK instructions on readers), while cold
// synchronize() issues FlushProcessWriteBuffers() / SYS_membarrier(MEMBARRIER_CMD_PRIVATE_EXPEDITED).
// Under Wine/Proton (NtFlushProcessWriteBuffers is a stub) or TSan, both sides use seq_cst on per-thread slots
// (still zero cross-core cache-line bouncing between reader threads).
struct alignas(64) EbrSlot {
    std::atomic<uint64_t> epoch{0};  // 0: outside any ReadGuard; else g_epoch read at outermost enter
    bool taken = true;               // guarded by SlotRegistry::mu
    uint32_t depth = 0;              // owning thread only (nested ReadGuard keeps outermost epoch)
};

namespace {

alignas(64) std::atomic<uint64_t> g_epoch{1};
alignas(64) std::atomic<int64_t> g_fallback_inside[2];  // post-TLS-teardown / OOM fallback only

struct SlotRegistry {
    std::mutex mu;
    std::vector<std::unique_ptr<EbrSlot>> slots;
};

SlotRegistry& slot_registry() noexcept {
    // Process lifetime: detached threads exiting during process teardown may still release slots.
    static auto* reg = new SlotRegistry();
    return *reg;
}

#if defined(_WIN32)
alignas(64) std::atomic<uint8_t> g_asymmetric_state{0};  // 0: uninit, 1: symmetric (Wine/Proton), 2: asymmetric
void ebr_ensure_asymmetric_init() noexcept {
    if (g_asymmetric_state.load(std::memory_order_acquire) != 0) return;
    HMODULE nt = GetModuleHandleW(L"ntdll.dll");
    const bool native_win = nt != nullptr && GetProcAddress(nt, "wine_get_version") == nullptr;
    uint8_t expected = 0;
    g_asymmetric_state.compare_exchange_strong(expected, native_win ? uint8_t{2} : uint8_t{1}, std::memory_order_acq_rel);
}
inline bool ebr_use_asymmetric() noexcept {
    return g_asymmetric_state.load(std::memory_order_relaxed) == 2u;
}
inline void ebr_asymmetric_barrier() noexcept { FlushProcessWriteBuffers(); }
#elif defined(__linux__) && !defined(KA_TSAN)
alignas(64) std::atomic<uint8_t> g_asymmetric_state{0};  // 0: uninit, 1: disabled, 2: enabled
void ebr_ensure_asymmetric_init() noexcept {
    if (g_asymmetric_state.load(std::memory_order_acquire) != 0) return;
    static std::once_flag once;
    std::call_once(once, []() noexcept {
        bool ok = false;
        const long cmds = syscall(SYS_membarrier, MEMBARRIER_CMD_QUERY, 0);
        if (cmds >= 0 && (cmds & MEMBARRIER_CMD_PRIVATE_EXPEDITED) != 0) {
            ok = (syscall(SYS_membarrier, MEMBARRIER_CMD_REGISTER_PRIVATE_EXPEDITED, 0) == 0);
        }
        uint8_t expected = 0;
        g_asymmetric_state.compare_exchange_strong(expected, ok ? uint8_t{2} : uint8_t{1}, std::memory_order_acq_rel);
    });
}
inline bool ebr_use_asymmetric() noexcept {
    return g_asymmetric_state.load(std::memory_order_relaxed) == 2u;
}
inline void ebr_asymmetric_barrier() noexcept {
    ebr_ensure_asymmetric_init();
    if (ebr_use_asymmetric()) {
        (void)syscall(SYS_membarrier, MEMBARRIER_CMD_PRIVATE_EXPEDITED, 0);
    } else {
        std::atomic_thread_fence(std::memory_order_seq_cst);
    }
}
#else
inline constexpr void ebr_ensure_asymmetric_init() noexcept {}
inline constexpr bool ebr_use_asymmetric() noexcept { return false; }
inline void ebr_asymmetric_barrier() noexcept { std::atomic_thread_fence(std::memory_order_seq_cst); }
#endif

EbrSlot* acquire_slot() noexcept {
    try {
        SlotRegistry& reg = slot_registry();
        std::lock_guard lock(reg.mu);
        for (const auto& up : reg.slots) {
            if (!up->taken) {
                up->taken = true;
                up->depth = 0;
                return up.get();
            }
        }
        auto s = std::make_unique<EbrSlot>();
        EbrSlot* raw = s.get();
        reg.slots.push_back(std::move(s));
        return raw;
    } catch (...) {
        return nullptr;
    }
}

#if defined(_MSC_VER)
__declspec(noinline)
#elif defined(__GNUC__) || defined(__clang__)
__attribute__((noinline))
#endif
EbrSlot* init_my_slot_cold(EbrSlot*& cached_ref, bool& failed_ref) noexcept {
    ebr_ensure_asymmetric_init();
    struct Cleanup {
        EbrSlot** cached;
        bool* failed;
        EbrSlot* slot;
        Cleanup(EbrSlot** c, bool* f, EbrSlot* s) noexcept : cached(c), failed(f), slot(s) {}
        ~Cleanup() {
            *cached = nullptr;
            *failed = true;  // route any post-teardown ReadGuard on this exiting thread to g_fallback_inside
            if (!slot) return;
            slot->depth = 0;
            slot->epoch.store(0, std::memory_order_seq_cst);
            SlotRegistry& reg = slot_registry();
            std::lock_guard lock(reg.mu);
            slot->taken = false;
        }
    };
    EbrSlot* s = acquire_slot();
    if (!s) {
        failed_ref = true;
        return nullptr;
    }
    static thread_local Cleanup cleanup(&cached_ref, &failed_ref, s);
    cached_ref = s;
    return s;
}

inline EbrSlot* my_slot() noexcept {
    // Trivially constant-initialized TLS pointers: zero per-call TLS guard check on hot reads.
    static thread_local EbrSlot* cached = nullptr;
    static thread_local bool failed = false;
    if (cached != nullptr) [[likely]] return cached;
    if (failed) [[unlikely]] return nullptr;
    return init_my_slot_cold(cached, failed);
}

// Returns once no reader can still use what was unpublished before the call (a writer, under g_mu). Readers are short: a hook's lookup.
void synchronize() {
    ebr_ensure_asymmetric_init();
    const uint64_t old_e = g_epoch.fetch_add(1, std::memory_order_seq_cst);
    if (ebr_use_asymmetric()) ebr_asymmetric_barrier();
    std::vector<EbrSlot*> snap;
    {
        SlotRegistry& reg = slot_registry();
        std::lock_guard lock(reg.mu);
        snap.reserve(reg.slots.size());
        for (const auto& up : reg.slots) snap.push_back(up.get());
    }
    for (int spins = 0;; ++spins) {
        bool busy = g_fallback_inside[old_e & 1].load(std::memory_order_seq_cst) != 0;
        if (!busy) {
            for (EbrSlot* s : snap) {
                const uint64_t e = s->epoch.load(std::memory_order_seq_cst);
                if (e != 0 && e <= old_e) {
                    busy = true;
                    break;
                }
            }
        }
        if (!busy) return;
        if (spins < 64) YieldProcessor();
        else Sleep(0);
    }
}
}  // namespace

ReadGuard::ReadGuard() noexcept : slot_(my_slot()) {
    if (slot_) [[likely]] {
        if (slot_->depth++ == 0) {
            if (ebr_use_asymmetric()) [[likely]] {
                slot_->epoch.store(g_epoch.load(std::memory_order_acquire), std::memory_order_release);
                std::atomic_signal_fence(std::memory_order_seq_cst);
            } else {
                slot_->epoch.store(g_epoch.load(std::memory_order_seq_cst), std::memory_order_seq_cst);
            }
        }
        return;
    }
    for (;;) {
        fallback_epoch_ = g_epoch.load(std::memory_order_seq_cst);
        g_fallback_inside[fallback_epoch_ & 1].fetch_add(1, std::memory_order_seq_cst);
        if (g_epoch.load(std::memory_order_seq_cst) == fallback_epoch_) return;
        g_fallback_inside[fallback_epoch_ & 1].fetch_sub(1, std::memory_order_seq_cst);
    }
}

ReadGuard::~ReadGuard() noexcept {
    if (slot_) [[likely]] {
        if (--slot_->depth != 0) return;
        if (ebr_use_asymmetric()) [[likely]] {
            slot_->epoch.store(0, std::memory_order_release);
            std::atomic_signal_fence(std::memory_order_seq_cst);
        } else {
            slot_->epoch.store(0, std::memory_order_seq_cst);
        }
        return;
    }
    g_fallback_inside[fallback_epoch_ & 1].fetch_sub(1, std::memory_order_seq_cst);
}

const Served* ResView::key(const Key& k) const {
    if (!delta->keys.empty()) {
        if (auto it = delta->keys.find(k); it != delta->keys.end()) return &it->second;
    }
    if (base->keys.empty()) return nullptr;
    auto it = base->keys.find(k);
    return it == base->keys.end() ? nullptr : &it->second;
}

const Served* ResView::handle(uint32_t h) const {
    if (!h) return nullptr;
    if (h < kSynthBase) {
        return vanilla_handles ? vanilla_handles->find(h) : nullptr;
    }
    if (!delta->handles.empty()) {
        if (auto it = delta->handles.find(h); it != delta->handles.end()) return &it->second;
    }
    if (base->handles.empty()) return nullptr;
    auto it = base->handles.find(h);
    return it == base->handles.end() ? nullptr : &it->second;
}

const Key* ResView::synth(uint32_t h) const {
    if (!delta->synth_keys.empty()) {
        if (auto it = delta->synth_keys.find(h); it != delta->synth_keys.end()) return &it->second;
    }
    if (base->synth_keys.empty()) return nullptr;
    auto it = base->synth_keys.find(h);
    return it == base->synth_keys.end() ? nullptr : &it->second;
}

bool ResView::ever_new(const Key& k) const { return delta->ever_new.count(k) || base->ever_new.count(k); }

size_t ResView::new_count(uint32_t type) const {
    size_t n = 0;
    for (const ResSnap* s : {base, delta})
        if (auto it = s->ever_new_by_type.find(type); it != s->ever_new_by_type.end()) n += it->second;
    return n;
}

void ResView::new_keys(uint32_t type, std::vector<Key>* out) const {
    for (const ResSnap* s : {base, delta})
        if (auto it = s->new_by_type.find(type); it != s->new_by_type.end()) out->insert(out->end(), it->second.begin(), it->second.end());
}

namespace {

std::mutex g_mu;  // guards the item vectors and rebuilds
std::atomic<ResHooksSyncFn> g_res_hooks_sync{nullptr};
thread_local bool t_res_hooks_dirty = false;
std::atomic<uint32_t> g_res_hooks_failed{0};  // failed syncs in a row; while 1..kResHooksRetries-1, every flush retries

void flush_res_hooks_sync() {
    const bool dirty = t_res_hooks_dirty;
    const uint32_t failed = g_res_hooks_failed.load(std::memory_order_acquire);
    if (!dirty && (failed == 0 || failed >= kResHooksRetries)) return;
    t_res_hooks_dirty = false;
    auto fn = g_res_hooks_sync.load(std::memory_order_acquire);
    if (!fn) return;
    if (fn()) g_res_hooks_failed.store(0, std::memory_order_release);
    else if (dirty) g_res_hooks_failed.store(1, std::memory_order_release);  // a new mask: its retries start again
    else g_res_hooks_failed.fetch_add(1, std::memory_order_acq_rel);
}

// Puts the game did not take and overrides of another mod's resource, bound by this thread under g_mu: their kiln.log lines are
// written once the lock is free (a mod's name comes from the Gate's owner table).
struct PutNote {
    KilnOwner owner;
    Key key;
    std::string mod;
    uint32_t flags;
    KilnOwner maker = 0;  // whose resource the override replaces; 0: the put is skipped
    std::string maker_mod{};
};
thread_local std::vector<PutNote> t_put_notes;
std::string put_by(KilnOwner owner, const std::string& mod) {
    std::string label;
    const std::string who = !mod.empty() ? mod : owner_mod(owner, &label);
    return !who.empty() ? who : !label.empty() ? label : "owner " + std::to_string(static_cast<unsigned long long>(owner));
}
void log_put_notes() {
    for (const PutNote& p : std::exchange(t_put_notes, {})) {
        const std::string who = put_by(p.owner, p.mod);
        if (p.maker)
            LOGI("assets: %s, a resource %s made, is replaced by %s's override", key_str(p.key).c_str(), put_by(p.maker, p.maker_mod).c_str(), who.c_str());
        else if (p.flags & KILN_ASSET_PUT_OVERRIDE)
            LOGW("assets: %s: %s is not in the game and no mod has made it; 'override' skipped until one does. Check its GUID, type and "
                 "part; a resource of your own is put as new (Assets.Register, \"mode\": \"new\")", who.c_str(), key_str(p.key).c_str());
        else if (p.key.type == KILN_ASSET_TYPE_UI_TEXTURE)  // an icon for a game item: assets.cpp retextures it instead
            LOGD("assets: %s: %s is a game item's icon texture: retextured instead of a new one", who.c_str(), key_str(p.key).c_str());
        else
            LOGW("assets: %s: %s already exists in the game; 'new' skipped, the game keeps its own. To replace it, put it as an override "
                 "(Assets.Override, \"mode\": \"override\")", who.c_str(), key_str(p.key).c_str());
    }
}

// ---- composed layers ------------------------------------------------------------------------------------------------------
// A Kiln service that reads the served copy of a resource, changes it and puts it back as Kiln's own layer (kiln.content's
// patches, combat bodies and registry writes, quests, skills, the world tables, surfaces) stands where that copy stands: its
// generation, right above it, and gone when that copy is removed or given other bytes. (composed_over_locked)
constexpr uint64_t kGameCopy = UINT64_MAX;      // ResItem::over: composed over the game's own copy
constexpr uint64_t kLostCopy = UINT64_MAX - 1;  // composed over a copy that is served no more: such a put is refused
constexpr size_t kReadsMax = 65536;  // only served copies of Kiln's count; a clear costs a put its place
struct ReadCopy {
    const uint8_t* bytes = nullptr;  // never freed; null: the game's own copy, or no read
    size_t size = 0;
    KilnOwner back = 0;  // its own owner took it back since: for that one's next put the copy beneath is the one read
    const uint8_t* under = nullptr;
    size_t under_size = 0;
};
thread_local std::unordered_map<Key, ReadCopy, KeyHash> t_reads;  // the Kiln copy this thread last read, per key
void note_read(const Key& k, const uint8_t* copy, size_t size) {
    if (t_reads.size() >= kReadsMax) t_reads.clear();
    t_reads[k] = {copy, size, 0, nullptr, 0};
}
void forget_read(const Key& k) {  // the game's own copy was read: nearly every read, so no lookup without a note
    if (!t_reads.empty()) t_reads.erase(k);
}
ReadCopy take_read(const Key& k) {
    const auto it = t_reads.find(k);
    if (it == t_reads.end()) return {};
    const ReadCopy r = it->second;
    t_reads.erase(it);
    return r;
}
// Whose changes a composed copy holds, for the log (store_composed_by): said by the service right before its put.
struct Changes {
    std::string mods;         // their ids, ", " between them; "": the owner's own
    bool next_world = false;  // the service makes them again when a world loads, not only at the next start
};
struct ChangesOf {
    Key key;
    Changes by;
};
thread_local std::optional<ChangesOf> t_changes;
struct LostChanges {
    Key key;
    const uint8_t* bytes;  // the copy they were in or made from (never freed): the resource's name for the log
    size_t size;
    KilnOwner owner;
    Changes by;
};
struct CoveredChanges {
    PutNote put;  // the mod's
    const uint8_t* bytes;
    size_t size;
    struct Under {
        LostChanges part;     // Kiln's copy beneath, and the mod's copy it was made from
        const uint8_t* base;  // null: the game's own
        size_t base_size;
    };
    std::vector<Under> under;
};
thread_local std::vector<LostChanges> t_gone;        // composed copies dropped with the copy they were made from
thread_local std::vector<CoveredChanges> t_covered;  // a mod's copy served over Kiln's changes that were there first
thread_local std::vector<Key> t_whole;               // keys that may now be replaced whole by two mods
void log_layers();

struct StoreLock {
    std::unique_lock<std::mutex> lock;
    StoreLock() : lock(g_mu) {}
    void unlock() {
        if (lock.owns_lock()) {
            lock.unlock();
            flush_res_hooks_sync();
            log_put_notes();
            log_layers();
        }
    }
    ~StoreLock() { unlock(); }
    StoreLock(const StoreLock&) = delete;
    StoreLock& operator=(const StoreLock&) = delete;
};

struct ResItem {
    KilnOwner owner;
    Key key;
    // keep_alloc'd and NEVER freed, also after another block is served over it: the game holds pointers into a block it
    // was handed, and the 1.0 API (KILN_ASSETS_BLOCK_KILN) takes field edits out of old blocks. Only blobs may leave
    // memory (BlobItem); don't tidy this up.
    const uint8_t* bytes;
    size_t size;
    uint32_t flags;
    bool bound = false;
    bool is_new = false;
    uint32_t handle = 0;  // synthetic (new) or the game's (override)
    bool vfx_refused = false;
    std::string mod{};
    uint64_t registration = 0;
    std::vector<std::string> omissions{};  // deduplicated per put; removed/replaced registrations retain no reports
    RegCtx ctx{};                          // the asset registry's provenance of the put (RegScope)
    uint32_t gen = 0;                      // its layer generation (layer_generation, taken at the put)
    bool skipped = false;                  // bound, but the game does not take it (a new key it has, an override of none)
    std::string skip_why{};
    bool replaces = false;                 // an override of a key the game lacks: served in place of the new resource another owner
                                           // made, under its handle, else skipped (replace_made_locked, at every rebuild)
    KilnOwner maker = 0;                   // the owner of that resource; 0: none is served
    uint32_t put_world = 0;                // g_world_run at the put
    uint64_t content = 0;                  // the copy's number: new with other bytes, except a composed item put again
    uint64_t over = 0;                     // composed over an item (its `content`) or over kGameCopy; 0: not composed
    bool kiln = false;                     // Kiln's own (owner_generation -1), composed or not
    Changes changes{};                     // whose changes Kiln's own copy holds
};
struct BlobItem {
    KilnOwner owner;
    HashK hash;
    // The copy in memory; null once Kiln's content file has the bytes at `offset` (assets.disk_container), which is then
    // the only copy (blob_bytes_locked reads it).
    const uint8_t* bytes;
    size_t size;
    bool is_override;
    uint32_t origin;    // KILN_BLOB_ORIGIN_* of the registration (since 0.2.0-dev.28)
    uint64_t sequence;  // its number; a removed registration leaves g_blobs (the catalog lists live ones only)
    RegCtx ctx{};       // the asset registry's provenance (RegScope)
    uint32_t gen = 0;   // its layer generation (layer_generation, taken at the registration)
    // Only used on disk, from admission on. A replacement with other bytes gets a new extent; a sound's copy under the
    // game's hash shares its blob's.
    uint64_t offset = 0;
    // A sound's blob served under the game's hash: the key it was registered under (size 0: not such a copy), which takes it
    // along when removed; and what Kiln says and knows about the game's reads of it.
    HashK alias_of{};
    SoundNote* note = nullptr;
    std::string for_mod{};  // the mod a service's blob is for (store_blob_for), for store_memory_json only
};
// A reference another Kiln service declared (kiln_assets.h ref_declare): an asset registry entry of its own (a VFX block, a
// player state) that may name the asset it is served as.
struct RefItem {
    KilnOwner owner;
    std::string id, kind, asset, state, mod, label, source;
    uint64_t sequence;
    uint32_t gen = 0;
};
struct IconItem {
    KilnOwner owner;
    Guid16 guid;
    std::shared_ptr<std::atomic<int32_t>> state;
    bool ok = false;  // false = FAILED (bad PNG, etc.)
    uint64_t generation = 0;  // earliest refill that could include this registration
};

std::vector<ResItem> g_items;
// The worlds that run now, a bit per kind, and which run of worlds it is: a new number when the first of them starts, 0 while none
// runs (store_world). A hosted game's server world and client world are one run. A kind that starts again while it is up lost its
// last world without a stop event (the core's tick.cpp begin_world): the only one up, it is a new run.
std::mutex g_world_mu;  // leaf
uint32_t g_worlds_up = 0, g_world_runs = 0;
std::atomic<uint32_t> g_world_run{0};
std::unordered_set<Key, KeyHash> g_late_said;  // under g_mu: keys whose override in a running world was named in kiln.log
// The kinds whose registry takes its pointer in a world's first frame and never asks again in that world, so an override put while it
// runs is always too late (FNV-1a of the type's name; docs/re/content.md "Two loader shapes"). Items, action sequences and perks are
// asked for a frame later: a dedicated server's OnLoad is still in time for them, so nothing is said about those.
constexpr uint32_t type_hash_of(std::string_view name) {
    uint32_t h = 0x811c9dc5u;
    for (char c : name) h = (h ^ static_cast<uint8_t>(c)) * 0x01000193u;
    return h;
}
constexpr uint32_t kHeldKinds[] = {
    type_hash_of("keen::ecs::TemplateResource"),       type_hash_of("keen::BalancingTable"),
    type_hash_of("keen::BuffTypeCollectionResource"),  type_hash_of("keen::enemy::EnemyArsenalResource"),
    type_hash_of("keen::SkillTreeResource"),           type_hash_of("keen::RecipeRegistryResource"),
};
static_assert(kHeldKinds[0] == 0x39768775u && kHeldKinds[1] == 0x9398e747u);  // docs/re/gamedata.md
std::atomic<uint32_t> g_vfx_capacity{2048};
bool g_vfx_known = false, g_vfx_ready_started = false;
std::string g_vfx_why = "original VFX census not initialized";
VfxKeys g_vfx_stock, g_vfx_lifetime;  // bound additions hold room for the rest of the game process
// Every distinct key that holds a slot (stock, the game's list, lifetime, waiting additions), kept so that thousands of puts
// cost thousands of lookups. A new addition is inserted; anything that can take one away only marks it for a rebuild.
VfxKeys g_vfx_held;
std::vector<Key> g_vfx_held_game;  // the game list it was built from
bool g_vfx_held_stale = true;
std::unordered_set<std::string> g_vfx_mod_names;  // interned for Served::mod; never erased
// The listing limit (vfx_listing): read without a lock by the type-list hook.
std::atomic<uint32_t> g_vfx_listed{2048};
std::atomic<bool> g_vfx_live{false};
// kiln.vfx's answer for a larger table (set_room_request): asked once, with no store lock held.
using VfxRoomFn = uint32_t(KILN_CALL*)(void*, uint32_t);
KilnOwner g_vfx_room_owner = 0;
VfxRoomFn g_vfx_room_fn = nullptr;
void* g_vfx_room_user = nullptr;
bool g_vfx_room_asked = false;
uint32_t g_vfx_room_kept = 0;  // effects that are put only once the resources are up (vfx_need_room): a put before that leaves their places
std::mutex g_vfx_ask_mu;  // held across the call, so that a second caller waits for the answer; taken before g_mu
thread_local bool t_vfx_asking = false;
std::mutex g_vfx_req_mu;  // the two maps below; taken alone, under g_mu or under a view's merged_mu
std::set<std::string> g_vfx_required;
std::map<KilnOwner, std::string> g_vfx_owner_mods;
// Keys put with KILN_ASSET_PUT_PIN, and the owner that pinned each: process-lived. A pinned key's item is the only item of that key (a
// pin is refused while another owner has one) and stays: no put, no removal and no revert_owner takes it, the pinning owner's included.
// But one: a Kiln service's pin composed over the copy served now is taken, right above that copy, which stays beneath it.
std::unordered_map<Key, KilnOwner, KeyHash> g_pinned;
std::unordered_map<Key, std::vector<size_t>, KeyHash> g_item_at;  // g_items indices by key
std::vector<BlobItem> g_blobs;
std::vector<IconItem> g_iconv;
std::vector<RefItem> g_refs;
uint64_t g_next_ref = 0;
// Under g_mu, process-lived. The notes by the hash the SoundResource names as served: a mod's hot reload registers the same bytes
// again, and the game does not read a take it still holds a second time, so what is known of it stays. And the game's hash of
// every blob a sound named by Kiln's own key (blob_add's), so a blob removed and added again is served under both again.
std::unordered_map<HashK, SoundNote*, HashKHash> g_sound_notes;
std::unordered_map<HashK, HashK, HashKHash> g_sound_game_hash;
std::atomic<uint64_t> g_reg_gen{1};  // the asset registry's generation: moves with every change of a layer (under g_mu)
void touch() { g_reg_gen.fetch_add(1, std::memory_order_acq_rel); }

uint32_t g_next_synth = 0;
uint64_t g_next_resource_registration = 0;
uint64_t g_next_sequence = 0;  // blob registrations, under g_mu
// Only the admitted disk generation needs immutable offsets. The IOCP path still packs each snapshot.
uint64_t g_next_offset = 0;  // under g_mu
// The catalog generation and the last change (catalog_changed): atomics, so the content hook can say "ready" lock-free.
std::atomic<uint64_t> g_catalog_gen{1};
std::atomic<uint32_t> g_catalog_why{kChangeNone};
thread_local uint32_t t_origin = 0;  // OriginScope
thread_local const RegCtx* t_reg = nullptr;  // RegScope
// The registration context of a put on this thread (RegScope), else a call of the API.
RegCtx ctx_now(const char* via) {
    RegCtx c = t_reg ? *t_reg : RegCtx{};
    if (c.via.empty()) c.via = via;
    // a call of the table: Kiln.Assets' blob calls say managed (blob_add_ex), every other call is the table's ("api": Kiln.Assets'
    // resource calls, Kiln's services, a native mod)
    if (c.origin.empty()) c.origin = t_origin == KILN_BLOB_ORIGIN_MANAGED ? "managed" : t_origin == KILN_BLOB_ORIGIN_MANIFEST ? "manifest" : "api";
    if (c.source.empty()) c.source = "code";
    return c;
}

// Owners the core revoked (kiln.hooks' owner-retiring observer), whether or not anyone calls revert_owner for them. The
// observer must not wait, and taking their registrations off rebuilds snapshots, which waits for readers: so the observer
// only marks the owner here, and the revert runs later under g_mu, from the next store operation or from a cleanup thread
// the mark starts, whichever comes first. A marked owner's registrations are refused from the mark on (a call racing the
// mark either lands before the revert, which takes it off, or is refused).
std::mutex g_retire_mu;                  // the marks only: held for bookkeeping, never while waiting; taken after g_mu, never before
std::unordered_set<KilnOwner> g_retired; // every owner marked (native owner ids are never reused)
std::vector<KilnOwner> g_retire_queue;   // marked, not reverted yet
std::atomic<bool> g_retire_due{false};   // g_retire_queue is not empty (read without the lock)
std::atomic<bool> g_retire_worker{false};  // a cleanup thread is started or running

VfxKeys vfx_reserved_locked() {
    VfxKeys held = g_vfx_lifetime;
    for (const ResItem& it : g_items)
        if (it.key.type == kVfxType && !it.bound && !(it.flags & KILN_ASSET_PUT_OVERRIDE) && !g_vfx_stock.count(it.key))
            held.insert(it.key);
    return held;
}

const VfxKeys& vfx_held_locked(const std::vector<Key>& game) {
    if (g_vfx_held_stale || game != g_vfx_held_game) {
        g_vfx_held = vfx_reserved_locked();
        g_vfx_held.insert(g_vfx_stock.begin(), g_vfx_stock.end());
        g_vfx_held.insert(game.begin(), game.end());
        g_vfx_held_game = game;
        g_vfx_held_stale = false;
    }
    return g_vfx_held;
}

// The game's own VFX list, read once for a put or a bind pass. S 0: the game has none yet.
struct GameVfx {
    bool read = false, ok = false;
    std::vector<Key> keys;
    VfxKeys set;
    bool load(uintptr_t S) {
        if (read) return ok;
        read = true;
        ok = !S || game_vfx_keys(S, &keys);
        if (!ok) keys.clear();
        set.insert(keys.begin(), keys.end());
        return ok;
    }
};

bool vfx_room_locked(const Key& k, uintptr_t S, GameVfx& game, std::string* why) {
    if (!g_vfx_known) { *why = g_vfx_why; return false; }
    if (!game.load(S)) { *why = "original VFX type enumeration unreadable"; return false; }
    const VfxKeys& held = vfx_held_locked(game.keys);
    if (held.size() + (held.count(k) ? 0 : 1) <= g_vfx_capacity.load()) return true;
    *why = "VFX capacity exhausted (stock, other loaders and reserved additions)";
    return false;
}

void vfx_refusal(KilnOwner owner, const Key& k, const std::string& why) {
    LOGW("assets: owner %llu resource %s refused: %s; VFX capacity %u", static_cast<unsigned long long>(owner),
         key_str(k).c_str(), why.c_str(), g_vfx_capacity.load());
}

void queue_omission_locked(ResItem& it, const std::string& why, std::vector<ResourceOmission>* reports) {
    if (std::find(it.omissions.begin(), it.omissions.end(), why) != it.omissions.end()) return;
    reports->push_back({it.owner, it.key, it.mod, why, false, it.replaces});
    it.omissions.push_back(why);
}

void publish_omissions(const std::vector<ResourceOmission>& reports) {
    for (const ResourceOmission& r : reports) report_resource_omission(r);
}

// ---- snapshot builders (under g_mu) -----------------------------------------------------------------------------
void rebuild_content_locked(bool admitting = false) {
    auto cs = std::make_unique<ContentSnap>();
    cs->gen = g_content_gen.fetch_add(1) + 1;
    std::unordered_map<HashK, uint32_t, HashKHash> gen_of;  // the served registration's generation per hash
    const bool on_disk = admitting || disk::active().load(std::memory_order_acquire) != nullptr;
    uint64_t cursor = 0;
    for (auto& b : g_blobs) {
        const uint64_t off = on_disk ? b.offset : cursor;
        if (!on_disk) cursor += disk::align_up(b.size);
        // the last registration of a hash is served, a generation-1 one over every generation-0 one (two stacks)
        if (auto [g, fresh] = gen_of.try_emplace(b.hash, b.gen); fresh || b.gen >= g->second) cs->entries[b.hash] = off, g->second = b.gen;
        cs->extents.push_back({off, b.size, b.bytes, b.note});
    }
    std::sort(cs->extents.begin(), cs->extents.end(), [](const Extent& a, const Extent& b) { return a.offset < b.offset; });
    const ContentSnap* old = g_content.exchange(cs.release(), std::memory_order_seq_cst);
    if (old) {
        synchronize();
        delete old;  // the blobs' bytes stay (release_copies_locked alone frees them), and so do the merged content maps (hooks.cpp)
    }
}

void bind_item_locked(ResItem& it, uintptr_t S, GameVfx& game, std::vector<ResourceOmission>* reports) {
    if (it.bound || !S) return;
    it.vfx_refused = false;
    if (std::exchange(it.replaces, false)) it.is_new = false, it.handle = 0;  // another owner's handle, not one it serves
    const uint32_t gh = game_handle(S, it.key);
    const bool want_new = it.flags & KILN_ASSET_PUT_NEW;
    const bool want_over = it.flags & KILN_ASSET_PUT_OVERRIDE;
    // Bound, but the game does not take it: nothing of it is served (add_served), a handle of the item's earlier put included.
    // What this owner serves already (it.handle, kept by its next put) is replaced instead, whichever flag that put names.
    const auto skip = [&it](const char* why) {
        it.bound = true, it.is_new = false, it.handle = 0;
        it.skipped = true, it.skip_why = why;
        t_put_notes.push_back({it.owner, it.key, it.ctx.mod, it.flags});
    };
    if (gh) {
        if (want_new && it.handle != gh) return skip("a new resource whose key the game has");
        it.is_new = false;
        it.handle = gh;
    } else {
        if (want_over) {
            if (!it.is_new) return it.replaces = true, skip("an override of a resource the game does not have");
            it.bound = true;  // its own new resource (Assets.Register then Assets.Override, a second Gate write): the same handle
            return;
        }
        if (it.key.type == kVfxType) {
            std::string why;
            // A failed key lookup must never turn an original resource into a synthetic alias.
            if (g_vfx_stock.count(it.key)) why = "stock VFX key could not bind to its original handle";
            else if (!game.load(S)) why = "original VFX type enumeration unreadable";
            else if (game.set.count(it.key)) why = "other-loader VFX key could not bind to its original handle";
            else vfx_room_locked(it.key, S, game, &why);
            if (!why.empty()) {
                queue_omission_locked(it, why, reports);
                it.bound = true, it.is_new = false, it.handle = 0;
                it.vfx_refused = true;
                g_vfx_held_stale = true;  // its reservation goes
                return;
            }
            g_vfx_lifetime.insert(it.key);
            if (!g_vfx_held_stale) g_vfx_held.insert(it.key);
        }
        it.is_new = true;
        it.handle = kSynthBase + g_next_synth++;
        g_res_synth_end.store(it.handle + 1, std::memory_order_release);  // before the snapshot that holds it is published
    }
    it.bound = true;
}

void bind_resources_locked(uintptr_t S, std::vector<ResourceOmission>* reports) {
    GameVfx game;
    for (auto& it : g_items) bind_item_locked(it, S, game, reports);
    touch();
}

void reindex_locked() {
    g_item_at.clear();
    for (size_t i = 0; i < g_items.size(); ++i) g_item_at[g_items[i].key].push_back(i);
}

// One bound item into a level of the index; `known` (the base, for a delta): what the level adds to.
void add_served(ResSnap* s, const ResItem& it, const ResSnap* known) {
    // What the game does not get (skipped, a refused VFX) must not be read or served, nor hide what is served for the key.
    if (it.skipped || (it.key.type == kVfxType && !it.handle)) return;
    Served sv{it.bytes, it.size, it.handle, it.is_new, it.registration, it.gen};
    sv.put_world = it.put_world;
    if (it.key.type == kVfxType) {
        // an override of another owner's VFX (replace_made_locked) takes no place in the game's list: the place stays that owner's
        const auto made = it.replaces ? s->keys.find(it.key) : s->keys.end();
        if (made != s->keys.end()) sv.owner = made->second.owner, sv.mod = made->second.mod;
        else sv.owner = it.owner, sv.mod = &*g_vfx_mod_names.insert(it.mod).first;
    }
    // the last bound item of a key is served, a generation-1 one over every generation-0 one (two stacks, owner Q1)
    auto serve = [&](Served& at, bool fresh) {
        if (fresh || sv.generation >= at.generation) at = sv;
    };
    bool listed = false;
    {
        auto [at, fresh] = s->keys.try_emplace(it.key, sv);
        listed = !fresh && at->second.is_new;
        serve(at->second, fresh);
    }
    if (it.handle) {
        auto [at, fresh] = s->handles.try_emplace(it.handle, sv);
        serve(at->second, fresh);
    }
    if (it.is_new) {
        if (!(known && known->ever_new.count(it.key)) && s->ever_new.emplace(it.key, true).second) ++s->ever_new_by_type[it.key.type];
        auto& keys = s->new_by_type[it.key.type];
        // a key is listed once, however many owners made or replaced it
        if (it.key.type != kVfxType ? !listed : std::find(keys.begin(), keys.end(), it.key) == keys.end()) keys.push_back(it.key);
        s->synth_keys[it.handle] = it.key;
    }
}

// Publishes {base, delta, vanilla_handles}; what the old view had and the new one does not is freed once no reader can hold it.
void publish_locked(const ResSnap* base, const ResSnap* delta, const FlatHandleTable* vanilla_handles) {
    static uint64_t gen = 0;
    auto* v = new ResView();
    v->gen = ++gen;
    v->base = base;
    v->delta = delta;
    v->vanilla_handles = vanilla_handles;
    uint64_t new_bloom = 0;
    for (const ResSnap* s : {base, delta})
        for (const auto& [type, keys] : s->new_by_type)
            if (!keys.empty()) new_bloom |= type_bloom_mask(type);
    const ResView* old = g_res.exchange(v, std::memory_order_seq_cst);
    g_res_vanilla_overrides.store(vanilla_handles ? vanilla_handles->count : 0u, std::memory_order_release);
    g_res_new_type_bloom.store(new_bloom, std::memory_order_release);
    const uint8_t new_mask = (v->any_new() ? kResHookNew : 0u) | (v->any_handles() ? kResHookHandles : 0u) |
                             ((!v->base->ever_new.empty() || !v->delta->ever_new.empty()) ? kResHookEverNew : 0u);
    const uint8_t old_mask = g_res_hook_mask.exchange(new_mask, std::memory_order_acq_rel);
    if (new_mask != old_mask) t_res_hooks_dirty = true;
    if (!old) return;
    synchronize();
    if (old->base != base) delete old->base;
    if (old->delta != delta) delete old->delta;
    if (old->vanilla_handles != vanilla_handles) delete old->vanilla_handles;
    delete old;  // the merged key lists it handed out stay: the game holds them
}

// KILN_ASSET_PUT_GAME_LAYOUT (carry.cpp): after a publication, tell carry.cpp what is served now for `k`. Carried: an override
// of a game resource (the game's handle) whose bound items all carry the flag; a live item without it ends carrying for the key.
void carry_sync_key_locked(const Key& k) {
    const ResView* v = g_res.load(std::memory_order_acquire);
    const Served* sv = v ? v->key(k) : nullptr;
    const auto at = g_item_at.find(k);
    if (!sv || sv->is_new || !sv->handle || at == g_item_at.end()) return carry_forget_locked(k);
    bool flagged = false;
    std::string off;
    for (size_t i : at->second) {
        const ResItem& it = g_items[i];
        if (!it.bound || it.skipped) continue;
        if (it.flags & KILN_ASSET_PUT_GAME_LAYOUT) flagged = true;
        else if (off.empty())
            off = "owner " + std::to_string(static_cast<unsigned long long>(it.owner)) + (it.mod.empty() ? "" : " (" + it.mod + ")") +
                  " put it without KILN_ASSET_PUT_GAME_LAYOUT";
    }
    if (!flagged && !carry_tracked(k)) return;  // never carried: nothing to say
    carry_served_locked(k, sv->handle, sv->data, sv->size, sv->registration, off.empty() ? nullptr : off.c_str());
}

// Every key that is carried, or has an item put with the flag (after a rebuild of the whole index).
void carry_sync_all_locked() {
    for (const Key& k : carry_keys())
        if (!g_item_at.count(k)) carry_forget_locked(k);
    for (const auto& [k, at] : g_item_at) {
        bool any = carry_tracked(k);
        for (size_t i : at)
            if (g_items[i].flags & KILN_ASSET_PUT_GAME_LAYOUT) any = true;
        if (any) carry_sync_key_locked(k);
    }
}

// An override of a resource another owner made (the game lacks the key) is served in its place, under its handle, for as long as
// that one is served. Runs after every other item is in, so it does not matter which of the two was put first; among such
// overrides the store's order stands, as for a game resource.
void replace_made_locked(ResSnap* s, ResItem& it) {
    const auto at = s->keys.find(it.key);
    const bool made = at != s->keys.end() && at->second.is_new;
    it.is_new = made;
    it.handle = made ? at->second.handle : 0;
    it.skipped = !made;
    const KilnOwner before = std::exchange(it.maker, 0);
    if (!made) return;
    add_served(s, it, nullptr);
    std::string maker_mod;
    for (size_t i : g_item_at[it.key])
        if (const ResItem& m = g_items[i]; !m.replaces && m.is_new && m.handle == it.handle) it.maker = m.owner, maker_mod = m.ctx.mod;
    std::erase_if(t_put_notes, [&](const PutNote& n) { return !n.maker && n.owner == it.owner && n.key == it.key; });
    if (it.maker != before && s->keys.at(it.key).registration == it.registration)
        t_put_notes.push_back({it.owner, it.key, it.ctx.mod, it.flags, it.maker, std::move(maker_mod)});
}

// Everything again: a new base from every bound item, an empty delta.
void rebuild_resources_locked() {
    auto* b = new ResSnap();
    if (const ResView* cur = g_res.load(std::memory_order_acquire)) {  // keys once new stay so
        b->ever_new = cur->base->ever_new;
        b->ever_new_by_type = cur->base->ever_new_by_type;
        for (const auto& [k, unused] : cur->delta->ever_new)
            if (b->ever_new.emplace(k, true).second) ++b->ever_new_by_type[k.type];
    }
    for (const auto& it : g_items)
        if (it.bound && !it.replaces) add_served(b, it, nullptr);
    for (auto& it : g_items)
        if (it.bound && it.replaces) replace_made_locked(b, it);
    FlatHandleTable* vh = nullptr;
    for (const auto& [h, sv] : b->handles) {
        if (h && h < kSynthBase) {
            if (!vh) vh = new FlatHandleTable();
            vh->insert(sv);
        }
    }
    publish_locked(b, new ResSnap(), vh);
    carry_sync_all_locked();
}

// A bound item with a key no other item has, at the end of g_items: into a copy of the small delta; the base is built again when the
// delta has grown, so a put costs about the same however many resources there are.
constexpr size_t kDeltaMax = 64;
void add_resource_locked(const ResItem& it) {
    const ResView* cur = g_res.load(std::memory_order_acquire);
    if (!cur || cur->delta->keys.size() >= kDeltaMax) return rebuild_resources_locked();
    auto* d = new ResSnap(*cur->delta);
    add_served(d, it, cur->base);
    const FlatHandleTable* vh = cur->vanilla_handles;
    if (it.handle && it.handle < kSynthBase) {
        auto* next_vh = cur->vanilla_handles ? new FlatHandleTable(*cur->vanilla_handles) : new FlatHandleTable();
        next_vh->insert(Served{it.bytes, it.size, it.handle, it.is_new, it.registration, it.gen});
        vh = next_vh;
    }
    publish_locked(cur->base, d, vh);
    carry_sync_key_locked(it.key);
}

void rebuild_icons_locked(IconItem* changed = nullptr) {
    auto* ic = new IconSnap();
    ic->gen = g_icon_want.load() + 1;  // the store lock serializes generations
    if (changed) changed->generation = ic->gen;
    for (auto& i : g_iconv) ic->state[i.guid] = i.state;
    const IconSnap* old = g_icons.exchange(ic, std::memory_order_seq_cst);
    if (old) {
        synchronize();
        delete old;
    }
    g_icon_want.store(ic->gen);  // the UI cache should refill to learn new icon keys
}

// resource_put core (under g_mu). Replaces this owner's earlier resource for the same key. The item's index; *changed: what
// was composed over the earlier one is stale.
size_t put_resource_copy_locked(KilnOwner owner, const Key& k, const uint8_t* copy, size_t len, uint32_t flags, uint32_t gen,
                                std::string_view mod = {}, bool* changed = nullptr) {
    std::string origin(mod);
    RegCtx ctx = ctx_now(flags & KILN_ASSET_PUT_PIN ? "pin" : "resource");
    if (!origin.empty()) ctx.mod = origin, ctx.source = ctx.source == "code" ? "kiln" : ctx.source;  // kiln.vfx's cook, for a mod
    if ((flags & KILN_ASSET_PUT_PIN) && ctx.source == "code") ctx.source = "kiln";  // a service's own build (the merged player graph)
    touch();
    std::vector<size_t>& at = g_item_at[k];
    for (size_t i : at)
        if (ResItem& it = g_items[i]; it.owner == owner) {
            // other bytes: what was composed over the earlier ones is stale. A composed item put again is the same layer.
            const bool stale = !it.over && !(it.size == len && (!len || std::memcmp(it.bytes, copy, len) == 0));
            if (changed) *changed = stale;
            it.bytes = copy;
            it.size = len;
            // Two waiting puts that name different cases are taken as either: the one that fits the game is known at the bind, and
            // while the game is up it would have been served and then replaced.
            constexpr uint32_t mode = KILN_ASSET_PUT_NEW | KILN_ASSET_PUT_OVERRIDE;
            it.flags = !it.bound && ((it.flags ^ flags) & mode) ? flags & ~mode : flags;
            it.mod = std::move(origin);
            it.registration = ++g_next_resource_registration;
            if (stale) it.content = it.registration;
            it.omissions.clear();
            it.bound = false;  // rebind (bytes changed; a new override keeps its handle after bind)
            it.skipped = false, it.skip_why.clear();
            it.ctx = std::move(ctx);
            it.gen = gen;
            it.put_world = g_world_run.load(std::memory_order_acquire);
            if (k.type == kVfxType) g_vfx_held_stale = true;  // it may hold a slot now that it did not, or no longer
            return i;
        }
    at.push_back(g_items.size());
    if (k.type == kVfxType && !(flags & KILN_ASSET_PUT_OVERRIDE) && !g_vfx_held_stale) g_vfx_held.insert(k);
    ResItem it{owner, k, copy, len, flags};
    it.mod = std::move(origin);
    it.registration = it.content = ++g_next_resource_registration;
    it.ctx = std::move(ctx);
    it.gen = gen;
    it.put_world = g_world_run.load(std::memory_order_acquire);
    g_items.push_back(std::move(it));
    return g_items.size() - 1;
}

// The item a thread's read was of: by its bytes' address, else the same bytes put again meanwhile (the copy is a new one).
size_t read_item_locked(const Key& k, const ReadCopy& read) {
    size_t found = SIZE_MAX;
    const auto at = read.bytes ? g_item_at.find(k) : g_item_at.end();
    if (at == g_item_at.end()) return found;
    for (size_t i : at->second)
        if (!g_items[i].skipped && g_items[i].bytes == read.bytes) return i;
    for (size_t i : at->second)
        if (const ResItem& it = g_items[i]; !it.skipped && it.size == read.size && (!it.size || std::memcmp(it.bytes, read.bytes, it.size) == 0) &&
                                            (found == SIZE_MAX || it.gen >= g_items[found].gen))
            found = i;
    return found;
}

// What a put by one of Kiln's own owners over `k` is composed over, and its generation: the item whose copy this thread read
// (*from: the put goes right above it). Its own earlier composed item, read again or put again without a new read (a rebuild),
// stays where it is. No Kiln copy read: the game's own (generation 0) for a put that keeps the game's layout, else a plain put.
// A copy read that is there no more (its mod removed it or put another between the read and this put): kLostCopy.
uint32_t composed_over_locked(KilnOwner owner, const Key& k, uint32_t flags, const ReadCopy& read, size_t* from, uint64_t* over) {
    const ResItem* mine = nullptr;
    const auto at = g_item_at.find(k);
    if (at != g_item_at.end())
        for (size_t i : at->second)
            if (g_items[i].owner == owner) mine = &g_items[i];
    const size_t of = read_item_locked(k, read);
    const ResItem* source = of == SIZE_MAX ? nullptr : &g_items[of];
    if (read.bytes && !source) {
        *over = kLostCopy;
        return 0;
    }
    if (source && source != mine) {
        *from = of;
        *over = source->content;
        // its own work, composed on by another service and read back: what its own stood on still holds
        for (const ResItem* p = source; mine && p && p->over;) {
            if (p->over == mine->content) {
                *over = mine->over;
                break;
            }
            const ResItem* up = nullptr;
            for (size_t i : at->second)
                if (g_items[i].content == p->over) up = &g_items[i];
            p = up;
        }
        return source->gen;
    }
    if (mine && (mine->over || source)) {
        *over = mine->over;
        return mine->gen;
    }
    if (flags & KILN_ASSET_PUT_GAME_LAYOUT) *over = kGameCopy;
    return 0;
}

// Moves the item right above the one it was composed over when another item of the key is on the wrong side of it: a put that
// came between the read and this one keeps its place. (Only the order of one key's items decides anything.)
void place_above_locked(size_t item, size_t from) {
    if (item > from) {
        const std::vector<size_t>& at = g_item_at[g_items[item].key];
        if (std::none_of(at.begin(), at.end(), [&](size_t i) { return i > from && i < item; })) return;
    }
    const auto b = g_items.begin();
    if (item > from) std::rotate(b + from + 1, b + item, b + item + 1);
    else std::rotate(b + item, b + item + 1, b + from + 1);
    reindex_locked();
}

// A composed copy whose source is gone (removed, or given other bytes) holds that copy's bytes: it goes too. How many went;
// the caller reindexes and rebuilds. `only`: nothing but this key changed, and g_item_at is current.
size_t drop_lost_locked(const Key* only = nullptr) {
    const auto on_copy = [](const ResItem& it) { return it.over && it.over != kGameCopy; };
    if (only) {
        const auto at = g_item_at.find(*only);
        if (at == g_item_at.end() || std::none_of(at->second.begin(), at->second.end(), [&](size_t i) { return on_copy(g_items[i]); })) return 0;
    } else if (std::none_of(g_items.begin(), g_items.end(), on_copy)) {
        return 0;
    }
    size_t n = 0;
    for (size_t went = 1; went; n += went) {  // and what was composed over those
        std::unordered_set<uint64_t> there;
        for (const ResItem& it : g_items) there.insert(it.content);
        went = std::erase_if(g_items, [&](const ResItem& it) {
            if (!on_copy(it) || there.count(it.over) || g_pinned.count(it.key)) return false;
            if (it.key.type == kVfxType) g_vfx_held_stale = true;
            t_gone.push_back({it.key, it.bytes, it.size, it.owner, it.changes});
            return true;
        });
    }
    return n;
}

// A mod's copy that is served over changes Kiln made in the resource before it was put (log_covered: unless they are in it).
void note_covered_locked(const ResItem& put, std::string_view mod) {
    const ResView* v = g_res.load(std::memory_order_acquire);
    const Served* sv = v ? v->key(put.key) : nullptr;
    if (!sv || (sv->is_new && !put.replaces) || sv->data != put.bytes) return;
    CoveredChanges c{{put.owner, put.key, std::string(mod), 0}, put.bytes, put.size, {}};
    const std::vector<size_t>& at = g_item_at[put.key];
    for (size_t i : at) {
        const ResItem& it = g_items[i];
        if (!it.kiln || it.skipped) continue;
        const ResItem* base = &it;  // down to the copy that is not Kiln's
        for (size_t steps = 0; base && base->kiln && steps <= at.size(); ++steps) {
            const uint64_t over = base->over;
            base = nullptr;
            for (size_t j : at)
                if (over && g_items[j].content == over) base = &g_items[j];
        }
        c.under.push_back({{it.key, it.bytes, it.size, it.owner, it.changes}, base ? base->bytes : nullptr, base ? base->size : 0});
    }
    if (!c.under.empty()) t_covered.push_back(std::move(c));
}

// A resource for a log line: its type, its own name when its type has a "name" or "debugName" string (kiln.types), its asset id.
std::string resource_words(const Key& k, const uint8_t* bytes, size_t size) {
    std::string type = type_name(k.type), name;
    const auto* t = g_api && g_api->service ? static_cast<const KilnTypesApi*>(g_api->service(
                                                  KilnStr{KILN_TYPES_SERVICE, sizeof(KILN_TYPES_SERVICE) - 1}, KILN_TYPES_VERSION))
                                            : nullptr;
    if (t && (t->header.size < offsetof(KilnTypesApi, type_field) + sizeof(void*) || !t->type_by_hash || !t->type_info || !t->type_field)) t = nullptr;
    const KilnType* root = t ? t->type_by_hash(k.type) : nullptr;
    KilnTypeInfo info{};
    info.size = sizeof info;
    if (root && t->type_info(root, &info) == KILN_OK) {
        if (info.qualified_name.ptr && info.qualified_name.len) type.assign(info.qualified_name.ptr, info.qualified_name.len);
        for (uint32_t i = 0; name.empty() && i < info.field_count && i < 256; ++i) {
            KilnTypeField f{};
            KilnTypeInfo of{};
            of.size = sizeof of;
            if (t->type_field(root, i, &f) != KILN_OK || !f.type || t->type_info(f.type, &of) != KILN_OK ||
                (of.kind != KILN_TYPE_BLOB_STRING && of.kind != KILN_TYPE_BLOB_ARRAY))
                continue;
            const std::string_view member(f.name.ptr, f.name.len);
            if ((member != "name" && member != "debugName") || size < 8 || f.offset > size - 8) continue;
            int32_t rel = 0;
            uint32_t len = 0;
            std::memcpy(&rel, bytes + f.offset, 4);
            std::memcpy(&len, bytes + f.offset + 4, 4);
            const int64_t at = static_cast<int64_t>(f.offset) + rel;
            if (!rel || !len || len > 128 || at < 0 || static_cast<uint64_t>(at) + len > size) continue;
            name.assign(len, '\0');
            std::memcpy(name.data(), bytes + at, len);
            if (!name.back()) name.pop_back();
            for (char& c : name)
                if (static_cast<unsigned char>(c) < 0x20) c = '?';
        }
    }
    return type + (name.empty() ? "" : " \"" + name + "\"") + " (" + reg::resource_id("game", k.type, k.g, k.part, false) + ")";
}

// The game's own copy of a resource, whatever is served over it. No store lock held.
std::vector<uint8_t> game_bytes(const Key& k) {
    std::vector<uint8_t> out;
    DataSpan sp{};
    const uintptr_t S = g_S.load();
    const uint32_t h = S ? game_handle(S, k) : 0;
    if (!h || !game_data(S, h, &sp) || !sp.data || !sp.size) return out;
    out.resize(sp.size);
    if (!game_copy(out.data(), sp.data, sp.size)) out.clear();
    return out;
}

// Whether `copy` has everything `part` changed in `base`, in the same places: it was made from it, or is a patch that has both.
// Nothing is lost under such a copy. An unreadable base: no.
bool holds_changes(const uint8_t* copy, size_t size, const uint8_t* part, size_t part_size, const uint8_t* base, size_t base_size) {
    if (!base_size) return false;
    for (size_t i = 0; i < part_size; ++i)
        if ((i >= base_size || part[i] != base[i]) && (i >= size || copy[i] != part[i])) return false;
    return true;
}

// The mods whose changes these copies hold, each once: as their service named them, else the owner's mod ("bootpack:<mod>"), else
// the service.
std::string changes_by(const std::vector<LostChanges>& lost, bool next_world) {
    std::string out;
    std::set<std::string> named;
    for (const LostChanges& l : lost) {
        if (l.by.next_world != next_world) continue;
        std::string all = l.by.mods, label;
        if (all.empty()) all = owner_mod(l.owner, &label);
        if (all.empty()) all = !label.empty() ? "Kiln (" + label + ")" : "Kiln";
        for (size_t at = 0; at < all.size();) {
            const size_t end = std::min(all.find(", ", at), all.size());
            if (const std::string who = all.substr(at, end - at); !who.empty() && named.insert(who).second) out += (out.empty() ? "" : ", ") + who;
            at = end + 2;
        }
    }
    return out;
}

// What a player with many mods reads of one kind in a start: these lines, then one that says no more follow (true: this one is it).
constexpr uint32_t kLinesOfAKind = 5;
bool line_left(std::atomic<uint32_t>& lines, bool* last) {
    const uint32_t n = lines.fetch_add(1);
    *last = n == kLinesOfAKind;
    return n <= kLinesOfAKind;
}

// Changes Kiln made in a mod's copy went with that copy. One line per operation, however many resources it took.
void log_gone() {
    if (t_gone.empty()) return;
    static std::atomic<uint32_t> lines{0};
    const std::vector<LostChanges> gone = std::exchange(t_gone, {});
    for (const bool next_world : {false, true}) {
        std::unordered_set<Key, KeyHash> keys;
        std::string what;
        for (const LostChanges& g : gone)
            if (g.by.next_world == next_world && keys.insert(g.key).second && keys.size() <= kLinesOfAKind)
                what += (what.empty() ? "" : ", ") + resource_words(g.key, g.bytes, g.size);
        bool last = false;
        if (keys.empty() || !line_left(lines, &last)) continue;
        if (last) {
            LOGW("assets: more resources lost mods' changes with the copy they were made in; no more of these lines this start");
            continue;
        }
        if (keys.size() > kLinesOfAKind) what += " and " + std::to_string(keys.size() - kLinesOfAKind) + " more";
        LOGW("assets: %zu resource%s without the changes of %s until %s: they were made in another mod's copy, and that mod was removed, "
             "reloaded or gave it other bytes while the game runs: %s", keys.size(), keys.size() == 1 ? " is" : "s are",
             changes_by(gone, next_world).c_str(), next_world ? "the next world is loaded" : "the next start", what.c_str());
    }
}

// A mod's copy covers changes made in the resource before it: once per resource, and only when they are not in that copy.
void log_covered() {
    static std::atomic<uint32_t> lines{0};
    if (lines.load() > kLinesOfAKind) t_covered.clear();
    if (t_covered.empty()) return;
    static std::mutex said_mu;
    static std::unordered_set<Key, KeyHash> said;
    for (const CoveredChanges& c : std::exchange(t_covered, {})) {
        if (std::lock_guard lock(said_mu); said.count(c.put.key)) continue;
        std::vector<LostChanges> lost;
        std::vector<uint8_t> game;
        for (const CoveredChanges::Under& u : c.under) {
            if (!u.base && game.empty()) game = game_bytes(c.put.key);
            if (!holds_changes(c.bytes, c.size, u.part.bytes, u.part.size, u.base ? u.base : game.data(), u.base ? u.base_size : game.size()))
                lost.push_back(u.part);
        }
        if (lost.empty()) continue;
        {
            std::lock_guard lock(said_mu);
            if (!said.insert(c.put.key).second) continue;
        }
        bool last = false;
        if (!line_left(lines, &last)) return;
        if (last) {
            LOGW("assets: more resources were replaced whole after changes were made in them; no more of these lines this start");
            return;
        }
        std::string by = changes_by(lost, false);
        if (const std::string at_worlds = changes_by(lost, true); !at_worlds.empty()) by += (by.empty() ? "" : ", ") + at_worlds;
        LOGW("assets: %s replaced %s whole after the changes of %s were made in it: its copy is served without them",
             put_by(c.put.owner, c.put.mod).c_str(), resource_words(c.put.key, c.bytes, c.size).c_str(), by.c_str());
    }
}

// Two mods replacing one resource whole: one line per resource and start naming it, whose copy is served and whose is not, in
// the asset registry's words; past kLinesOfAKind one line that there are more. Not said of a copy whose changes the served one
// holds (made from it, or a patch for both mods). Nothing is refused.
void log_whole() {
    static std::atomic<uint32_t> lines{0};
    if (lines.load() > kLinesOfAKind) t_whole.clear();
    static std::mutex said_mu;
    static std::unordered_set<Key, KeyHash> said;
    for (const Key& k : std::exchange(t_whole, {})) {
        if (std::lock_guard lock(said_mu); said.count(k)) continue;
        struct Copy {
            KilnOwner owner;
            std::string mod;
            uint32_t gen;
            const uint8_t* bytes;  // never freed
            size_t size;
        };
        std::vector<Copy> copies;  // the whole copies of this game resource, in the store's order, none of them composed
        {
            std::lock_guard lock(g_mu);
            if (const auto at = g_item_at.find(k); at != g_item_at.end())
                for (size_t i : at->second)
                    if (const ResItem& it = g_items[i]; it.bound && !it.skipped && !it.over && !it.is_new && it.handle)
                        copies.push_back({it.owner, !it.mod.empty() ? it.mod : it.ctx.mod, it.gen, it.bytes, it.size});
        }
        if (copies.size() < 2) continue;
        const Copy* win = nullptr;
        std::string winner;
        std::vector<std::pair<std::string, const Copy*>> mods;  // Kiln's own layers have no mod
        for (const Copy& c : copies) {
            const std::string who = !c.mod.empty() ? c.mod : owner_mod(c.owner, nullptr);
            if (who.empty()) continue;
            if (!win || c.gen >= win->gen) win = &c, winner = who;
            mods.emplace_back(who, &c);
        }
        std::string losers;
        std::set<std::string> named;
        bool older = false;
        std::vector<uint8_t> game;
        for (const auto& [who, c] : mods) {
            if (who == winner || named.count(who)) continue;
            if (game.empty()) game = game_bytes(k);
            if (holds_changes(win->bytes, win->size, c->bytes, c->size, game.data(), game.size())) continue;
            named.insert(who);
            losers += (losers.empty() ? "" : ", ") + who, older = older || c->gen < win->gen;
        }
        if (losers.empty()) continue;
        {
            std::lock_guard lock(said_mu);
            if (!said.insert(k).second) continue;
        }
        bool last = false;
        if (!line_left(lines, &last)) return;
        if (last) {
            LOGW("assets: more resources are replaced whole by two mods: the launcher's Registry Conflicts names them all");
            return;
        }
        LOGW("assets: two mods replace the whole resource %s: %s's layer is served over %s's (%s)",
             resource_words(k, win->bytes, win->size).c_str(), winner.c_str(), losers.c_str(),
             older ? "a new-SDK layer sits above old-SDK layers, whatever the load order" : "the later registration wins");
    }
}

void log_layers() {
    try {
        log_gone();
        log_covered();
        log_whole();
    } catch (...) {  // called as a lock ends: a line that cannot be made is left out
    }
}

// A blob read back from Kiln's content file (assets.disk_container), which has the only copy. A failure is the caller's
// error, with one line per blob and reason. Any thread: a published extent is never written again.
bool read_published(const HashK& h, uint64_t offset, uint8_t* dst, size_t n, std::string* why) {
    const disk::Container* c = disk::active().load(std::memory_order_acquire);
    const disk::Result r = c ? c->read(offset, dst, n) : disk::Result{disk::Why::NotOpen, 0};
    if (r.ok()) return true;
    *why = r.text();
    static std::mutex said_mu;
    static std::unordered_set<std::string> said;
    std::lock_guard lock(said_mu);
    if (said.insert(hash_str(h) + *why).second)
        LOGW("assets: blob %s (%zu bytes) cannot be read from Kiln's content file %s: %s", hash_str(h).c_str(), n,
             c ? c->path().c_str() : "(none)", why->c_str());
    return false;
}

// A registration's bytes for a reader under g_mu: the copy in memory, or read back into `keep`. Null and *why when the
// content file does not give them.
const uint8_t* blob_bytes_locked(const BlobItem& b, std::vector<uint8_t>* keep, std::string* why) {
    if (b.bytes) return b.bytes;
    keep->resize(b.size ? b.size : 1);
    return read_published(b.hash, b.offset, keep->data(), b.size, why) ? keep->data() : nullptr;
}

// Precedence (unchanged by provenance): the content snapshot serves, for each hash, the last registration of it in g_blobs, a
// generation-1 one over every generation-0 one (two stacks); an owner's second registration of a hash replaces its first in
// place (keeps its place, takes a new sequence, origin and generation).
// `have`: the registration these bytes are already in (a sound's copy under the game's hash): its copy in memory or its
// place in the content file is used again, and nothing is copied or written.
KilnResult add_blob_locked(KilnOwner owner, const void* data, size_t len, const HashK* fixed, bool is_override,
                           HashK* out, uint32_t gen, const BlobItem* have = nullptr) {
    if (len > UINT32_MAX) return KILN_ERR_INVALID_ARGUMENT;  // ContentHash.size and BCryptHash's length
    const HashK h = fixed ? *fixed : content_hash_of(data, len);
    if (is_override && fixed && fixed->size != len) return KILN_ERR_INVALID_ARGUMENT;
    disk::Container* const c = disk::active().load(std::memory_order_acquire);
    // The same owner registering the same bytes again under the key derived from them (their SHA-256): a cook names a
    // model's or a long sound's file twice, as a blob and as its resource's patch. What Kiln has of it stays, so the file
    // is kept once and written once. (A content file the game refused takes no registration, this one included.)
    if (!have && !fixed && (!c || !c->refused()))
        for (const BlobItem& b : g_blobs)
            if (b.owner == owner && b.hash == h && !b.is_override && !b.alias_of.size) {
                have = &b;
                break;
            }
    const uint8_t* copy = nullptr;
    uint64_t offset = 0;
    if (have) {
        copy = have->bytes, offset = have->offset;  // read before g_blobs grows
    } else if (c) {
        // The disk container (assets.disk_container): the bytes are written and read back before anything advertises
        // them, and the file is the only copy Kiln keeps. A failure (a full disk, a write error) refuses the registration
        // here; the earlier registration of the same hash, if any, stays served, and the offset is never used again.
        offset = g_next_offset;
        const uint64_t room = disk::kMaxOffset + 1 - offset;
        if (len > room || !room) return KILN_ERR_UNAVAILABLE;
        g_next_offset += disk::extent_span(len);
        const disk::Result r = c->publish(offset, static_cast<const uint8_t*>(data), len);
        if (!r.ok()) {
            LOGW("assets: owner %llu blob %s refused: Kiln's content file %s: %s", static_cast<unsigned long long>(owner),
                 hash_str(h).c_str(), c->path().c_str(), r.text().c_str());
            return KILN_ERR_UNAVAILABLE;
        }
    } else {
        copy = keep_copy(data, len);
        if (!copy) return KILN_ERR_INTERNAL;
    }
    const uint32_t origin = current_origin();
    RegCtx ctx = ctx_now("blob");
    ioring_note_files(owner, ctx.mod, ctx.via == "icon");  // remembered for the next start's I/O ring decision (ioring_gate.h)
    touch();
    for (auto& b : g_blobs)
        if (b.owner == owner && b.hash == h) {
            b.bytes = copy;
            b.size = len;
            b.is_override = is_override;
            b.origin = origin;
            b.sequence = ++g_next_sequence;
            b.ctx = std::move(ctx);
            b.gen = gen;
            b.offset = offset;
            if (out) *out = h;
            return KILN_OK;
        }
    const auto note = g_sound_notes.find(h);
    g_blobs.push_back({owner, h, copy, len, is_override, origin, ++g_next_sequence, std::move(ctx), gen, offset, {},
                       note == g_sound_notes.end() ? nullptr : note->second});
    if (out) *out = h;
    return KILN_OK;
}

// Takes the owners' registrations off (pinned keys stay), with one rebuild of each snapshot it touched and one catalog
// generation step when blobs went (under g_mu).
struct Reverted {
    size_t resources = 0, blobs = 0, icons = 0;
};
Reverted revert_owners_locked(const std::vector<KilnOwner>& owners) {
    const auto of = [&](KilnOwner o) { return std::find(owners.begin(), owners.end(), o) != owners.end(); };
    const auto re = [](auto& v, auto pred) {
        const size_t n = v.size();
        v.erase(std::remove_if(v.begin(), v.end(), pred), v.end());
        return n - v.size();
    };
    Reverted r;
    r.resources = re(g_items, [&](const ResItem& it) {
        if (!of(it.owner) || g_pinned.count(it.key)) return false;
        if (it.key.type == kVfxType) g_vfx_held_stale = true;
        return true;
    });
    if (r.resources) r.resources += drop_lost_locked();
    r.blobs = re(g_blobs, [&](const BlobItem& b) { return of(b.owner); });
    for (auto& i : g_iconv)
        if (of(i.owner)) i.state->store(KILN_ICON_NONE);
    r.icons = re(g_iconv, [&](const IconItem& i) { return of(i.owner); });
    const size_t refs = re(g_refs, [&](const RefItem& x) { return of(x.owner); });
    if (r.resources || r.blobs || r.icons || refs) touch();
    if (r.resources) reindex_locked(), rebuild_resources_locked();
    if (r.blobs || r.icons) rebuild_content_locked();
    if (r.blobs) catalog_changed(kChangeRevoke);
    if (r.icons) rebuild_icons_locked();
    return r;
}

// The deferred half of a revocation (under g_mu): reverts every owner marked since the last time. One atomic load when
// nothing is due, so every store operation can afford it.
void drain_retired_locked() {
    if (!g_retire_due.load()) return;
    std::vector<KilnOwner> owners;
    {
        std::lock_guard lock(g_retire_mu);
        owners.swap(g_retire_queue);
        g_retire_due.store(false);
    }
    if (owners.empty()) return;
    if (std::find(owners.begin(), owners.end(), g_vfx_room_owner) != owners.end()) g_vfx_room_fn = nullptr;
    const Reverted r = revert_owners_locked(owners);
    for (const KilnOwner o : owners)
        LOGD("assets: owner %llu was revoked: its registrations are taken off", static_cast<unsigned long long>(o));
    if (r.resources || r.blobs || r.icons)
        LOGI("assets: %zu revoked owner(s) without revert_owner: %zu resource(s), %zu blob(s), %zu icon(s) taken off",
             owners.size(), r.resources, r.blobs, r.icons);
}

// Admission (under g_mu, after drain_retired_locked): a revoked owner registers nothing more.
bool retired_locked(KilnOwner owner, const char* what, const Key* k = nullptr) {
    {
        std::lock_guard lock(g_retire_mu);
        if (!g_retired.count(owner)) return false;
    }
    LOGW("assets: owner %llu %s%s%s refused: the owner was revoked", static_cast<unsigned long long>(owner), what, k ? " " : "",
         k ? key_str(*k).c_str() : "");
    return true;
}

// The cleanup thread: runs the deferred revert as soon as g_mu and the readers allow, then ends (a mark that comes in
// while it finishes is seen by the check after it clears its flag, or starts a new thread).
void cleanup_worker() {
#ifdef KILN_ASSETS_CATALOG_TEST
    cleanup_worker_started();
#endif
    for (;;) {
        {
            StoreLock lock;
            drain_retired_locked();
        }
        try {
            if (!g_world_run.load(std::memory_order_acquire)) store_graphs_tell();
        } catch (...) {
            // A later graph put or world close retries the snapshot.
        }
        g_retire_worker.store(false);
        if (!g_retire_due.load() || g_retire_worker.exchange(true)) return;
    }
}

}  // namespace

// Only the registration that was left out, while it is still the live one: not a replacement's, not a retry's. And with it every
// other item served under its handle: the resource made and the overrides of it are one VFX.
static void queue_current_locked(const std::vector<ResourceRegistration>& omitted, const char* why,
                                 std::vector<ResourceOmission>* reports) {
    for (const ResourceRegistration& r : omitted) {
        const auto at = g_item_at.find(r.key);
        if (at == g_item_at.end()) continue;
        uint32_t handle = 0;
        for (size_t i : at->second)
            if (const ResItem& it = g_items[i]; it.registration == r.registration && it.bound && it.is_new) handle = it.handle;
        for (size_t i : at->second)
            if (ResItem& it = g_items[i]; handle && it.bound && it.is_new && it.handle == handle) queue_omission_locked(it, why, reports);
    }
}

void report_vfx_omissions(const std::vector<ResourceRegistration>& omitted, const char* why) {
    if (omitted.empty()) return;
    std::vector<ResourceOmission> reports;
    {
        StoreLock lock;
        drain_retired_locked();
        queue_current_locked(omitted, why, &reports);
    }
    publish_omissions(reports);
}

void report_vfx_trim(const std::vector<std::vector<ResourceRegistration>>& mods, uint32_t room, uint32_t left) {
    struct Line {
        ResourceOmission first;  // stands for the mod: one line here and one fault to kiln.boot, not one per effect
        size_t effects;          // the mod's own, or its overrides of the left-out mod's
        Served made;             // one of the left-out effects: whose they are
    };
    std::vector<Line> lines;
    {
        StoreLock lock;
        drain_retired_locked();
        for (const std::vector<ResourceRegistration>& regs : mods) {
            std::vector<ResourceOmission> reports;
            queue_current_locked(regs, "the game's effect table is full", &reports);
            if (reports.empty()) continue;  // said already, or gone since
            const ResView* v = g_res.load(std::memory_order_acquire);
            const Served* made = v ? v->key(reports.front().key) : nullptr;
            // The left-out mod itself, and each mod with overrides of its effects: nothing of those is seen either.
            std::map<std::pair<KilnOwner, std::string>, size_t> at;
            for (ResourceOmission& r : reports) {
                const auto [line, fresh] = at.try_emplace({r.replaces ? r.owner : 0, r.replaces ? r.mod : std::string()}, lines.size());
                if (!fresh) {
                    if (r.replaces) ++lines[line->second].effects;
                    continue;
                }
                r.quiet = true;
                const size_t effects = r.replaces ? 1 : regs.size();
                lines.push_back({std::move(r), effects, made ? *made : Served{}});
            }
        }
    }
    const auto name = [](const Served& sv) {
        std::string who = vfx_mod_of(sv).mod, label;
        if (who.empty()) who = owner_mod(sv.owner, &label);
        return !who.empty() ? who : !label.empty() ? label : "owner " + std::to_string(static_cast<unsigned long long>(sv.owner));
    };
    for (Line& l : lines) {
        Served by;
        by.owner = l.first.owner, by.mod = &l.first.mod;
        const std::string who = name(by);
        // A mod's own code over the effects Kiln built from its files: another owner, the same mod. Its own line says it.
        if (l.first.replaces && l.made.owner && who == name(l.made)) continue;
        l.first.why = std::to_string(l.effects) + (l.first.replaces ? " override(s) of another mod's effects not loaded, as that mod's are not" : " effect(s) not loaded") +
                      ": the game's effect table has room for " + std::to_string(room) + " and " + std::to_string(left) + " are left";
        LOGW("assets: %s: %s. The rest of the mod works.", who.c_str(), l.first.why.c_str());
        report_resource_omission(l.first);
    }
}

void vfx_required_mods(std::set<std::string> mods) {
    std::lock_guard lock(g_vfx_req_mu);
    g_vfx_required = std::move(mods);
    g_vfx_owner_mods.clear();
}
void vfx_required_owner(KilnOwner owner, const std::string& mod) {
    std::lock_guard lock(g_vfx_req_mu);
    g_vfx_required.insert(mod);
    g_vfx_owner_mods[owner] = mod;
}
VfxMod vfx_mod_of(const Served& sv) {
    VfxMod m;
    if (sv.mod) m.mod = *sv.mod;
    std::lock_guard lock(g_vfx_req_mu);
    if (m.mod.empty())
        if (const auto it = g_vfx_owner_mods.find(sv.owner); it != g_vfx_owner_mods.end()) m.mod = it->second;
    m.required = !m.mod.empty() && g_vfx_required.count(m.mod) != 0;
    m.group = m.mod.empty() ? "owner " + std::to_string(static_cast<unsigned long long>(sv.owner)) : "mod " + m.mod;
    return m;
}

void store_owner_retired(KilnOwner owner) {
    {
        std::lock_guard lock(g_retire_mu);
        if (!g_retired.insert(owner).second) return;  // marked before
        g_retire_queue.push_back(owner);
        g_retire_due.store(true);
    }
    if (g_retire_worker.exchange(true)) return;  // the running thread sees the mark before it ends
    try {
        std::thread(cleanup_worker).detach();  // starting a thread does not wait for it
    } catch (...) {
        g_retire_worker.store(false);
        LOGW("assets: no cleanup thread for revoked owner %llu: its registrations go with the next store call",
             static_cast<unsigned long long>(owner));
    }
}

void set_res_hooks_sync(ResHooksSyncFn fn) {
    g_res_hooks_sync.store(fn, std::memory_order_release);
    g_res_hooks_failed.store(0, std::memory_order_release);
}

void store_drain_retired() {
    if (!g_retire_due.load()) return;
    StoreLock lock;
    drain_retired_locked();
}

bool store_cleanup_idle() { return !g_retire_due.load() && !g_retire_worker.load(); }

void vfx_preflight_start(const std::wstring& path, uint32_t capacity) {
    StoreLock lock;
    if (g_vfx_ready_started || g_S.load()) return;
    g_vfx_capacity.store(capacity ? capacity : 2048);
    if (!g_vfx_live.load()) g_vfx_listed.store(capacity ? capacity : 2048);  // read from the unpatched code: the stock number
    g_vfx_held_stale = true;
    try {
        g_vfx_known = read_vfx_census(std::filesystem::path(path), &g_vfx_stock, &g_vfx_why);
    } catch (...) {
        g_vfx_known = false;
        g_vfx_stock.clear();
        g_vfx_why = "original VFX census could not be read";
    }
    if (g_vfx_known) LOGI("assets: original VFX census %zu distinct key(s), capacity %u", g_vfx_stock.size(), capacity);
    else LOGW("assets: new VFX resources unavailable: %s", g_vfx_why.c_str());
}

uint32_t vfx_capacity() { return g_vfx_capacity.load(); }
VfxListing vfx_listing() {
    const uint32_t listed = g_vfx_listed.load();
    return {listed, g_vfx_live.load() || g_vfx_capacity.load() <= listed};
}
KilnResult KILN_CALL op_vfx_set_live_capacity(KilnOwner owner, uint32_t capacity) {
    if (!owner || !capacity || capacity > 4096) return KILN_ERR_INVALID_ARGUMENT;
    g_vfx_listed.store(capacity);
    g_vfx_live.store(true);
    return KILN_OK;
}
KilnResult KILN_CALL op_vfx_set_room_request(KilnOwner owner, uint32_t(KILN_CALL* fn)(void*, uint32_t), void* user) {
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    StoreLock lock;
    drain_retired_locked();
    if (retired_locked(owner, "VFX room request")) return KILN_ERR_REVOKED;
    g_vfx_room_owner = owner, g_vfx_room_fn = fn, g_vfx_room_user = user;
    g_vfx_room_asked = false;
    return KILN_OK;
}

KilnResult KILN_CALL op_vfx_budget(KilnAssetsVfxBudget* out) {
    if (!out || out->size < sizeof(KilnAssetsVfxBudget)) return KILN_ERR_INVALID_ARGUMENT;
    StoreLock lock;
    drain_retired_locked();
    if (!g_vfx_known) return KILN_ERR_UNAVAILABLE;
    VfxKeys held = vfx_reserved_locked();
    if (const uintptr_t S = g_S.load()) {
        std::vector<Key> original;
        if (!game_vfx_keys(S, &original)) return KILN_ERR_UNAVAILABLE;
        for (const Key& k : original)
            if (!g_vfx_stock.count(k)) held.insert(k);
    }
    out->capacity = g_vfx_capacity.load();
    out->game = static_cast<uint32_t>(g_vfx_stock.size());
    out->reserved = static_cast<uint32_t>(held.size());
    return KILN_OK;
}

KilnResult KILN_CALL op_vfx_set_capacity(KilnOwner owner, uint32_t capacity) {
    if (!owner || (capacity != 2048 && capacity != 4096)) return KILN_ERR_INVALID_ARGUMENT;
    StoreLock lock;
    drain_retired_locked();
    if (retired_locked(owner, "VFX capacity")) return KILN_ERR_REVOKED;
    if (g_S.load() || g_vfx_ready_started) {
        LOGW("assets: owner %llu VFX capacity %u refused: resources-ready has started", static_cast<unsigned long long>(owner), capacity);
        return KILN_ERR_UNAVAILABLE;
    }
    g_vfx_capacity.store(capacity);
    LOGI("assets: owner %llu recorded installed VFX capacity %u", static_cast<unsigned long long>(owner), capacity);
    return KILN_OK;
}

OriginScope::OriginScope(uint32_t origin) : prev_(t_origin) { t_origin = origin; }
OriginScope::~OriginScope() { t_origin = prev_; }
uint32_t current_origin() { return t_origin ? t_origin : static_cast<uint32_t>(KILN_BLOB_ORIGIN_NATIVE_API); }

uint64_t catalog_generation() { return g_catalog_gen.load(std::memory_order_acquire); }
void catalog_changed(CatalogChange why) {
    g_catalog_why.store(why, std::memory_order_relaxed);
    g_catalog_gen.fetch_add(1, std::memory_order_acq_rel);
}
std::string catalog_status_json() {
    static const char* const names[] = {"none", "ready", "registration", "remove", "revoke"};
    const uint32_t why = g_catalog_why.load(std::memory_order_relaxed);
    char b[128];
    std::snprintf(b, sizeof b, "\"catalog\":{\"generation\":%llu,\"change\":\"%s\"}",
                  static_cast<unsigned long long>(catalog_generation()), names[why < 5 ? why : 0]);
    return b;
}

std::vector<LedgerEntry> blob_ledger(uint64_t* generation) {
    StoreLock lock;  // the generation moves only under g_mu for ledger changes: the copy and it agree
    drain_retired_locked();      // a revoked owner's registrations are not listed once it is marked
    if (generation) *generation = catalog_generation();
    std::vector<LedgerEntry> out;
    out.reserve(g_blobs.size());
    for (const BlobItem& b : g_blobs) out.push_back({b.hash, b.owner, b.origin, b.sequence, b.is_override, b.gen});
    return out;
}

// The player's animation graph: 21319e83-5087-4fff-8795-22997843649e (game byte order below), keen::anim_graph::runtime_graph::
// AnimationGraphResource2_0, part 0. Reserved: only a pinning put takes it (kiln.playeranim's merge, kiln_assets.h).
bool player_graph_key(const Key& k) {
    static const uint8_t g[16] = {0x83, 0x9e, 0x31, 0x21, 0x87, 0x50, 0xff, 0x4f, 0x87, 0x95, 0x22, 0x99, 0x78, 0x43, 0x64, 0x9e};
    return k.part == 0 && k.type == kPlayerGraphType && std::memcmp(k.g, g, 16) == 0;
}

uint8_t* keep_alloc(size_t n) { return static_cast<uint8_t*>(::operator new(n, std::nothrow)); }
const uint8_t* keep_copy(const void* data, size_t n) {
    uint8_t* p = keep_alloc(n);
    if (p && data) std::memcpy(p, data, n);
    return p;
}

// Services waiting for the resource service: each runs once, whichever way S was first seen.
namespace {
struct ReadyCallback {
    void(KILN_CALL* fn)(void*);
    void* user;
};
std::mutex g_ready_mu;
std::vector<ReadyCallback> g_ready;
bool g_ready_ran = false;

void run_ready_callbacks() {
    std::vector<ReadyCallback> run;
    {
        std::lock_guard lock(g_ready_mu);
        g_ready_ran = true;
        run.swap(g_ready);
    }
    for (const ReadyCallback& c : run) c.fn(c.user);
}
}  // namespace

bool store_note_resource_system(uintptr_t S) {
    if (!S) return false;
    StoreLock lock;
    if (g_S.load()) return false;
    g_vfx_ready_started = true;
    g_S.store(S);
    return true;
}

void on_resource_system_ready(uintptr_t S) {
    std::vector<ResourceOmission> reports;
    {
        StoreLock lock;
        g_vfx_ready_started = true;
        drain_retired_locked();
        bind_resources_locked(S, &reports);
        rebuild_resources_locked();
        if (!g_items.empty()) LOGI("assets: bound %zu resource(s) to the game", g_items.size());
        for (const ResItem& it : g_items)  // in the order they were first put
            if (const std::vector<size_t>& at = g_item_at[it.key]; at.size() > 1 && &g_items[at.front()] == &it) t_whole.push_back(it.key);
    }
    publish_omissions(reports);
    // Outside g_mu: both read vanilla resources (needs S) and take g_mu themselves.
    run_ready_callbacks();
    flush_pending_textures();
}

KilnResult op_when_resources_ready(void(KILN_CALL* fn)(void*), void* user) {
    if (!fn) return KILN_ERR_INVALID_ARGUMENT;
    if (!resources_on()) return KILN_ERR_UNAVAILABLE;
    {
        std::lock_guard lock(g_ready_mu);
        if (!g_ready_ran) {
            g_ready.push_back({fn, user});
            return KILN_OK;
        }
    }
    fn(user);
    return KILN_OK;
}

// hooks.cpp tells us the UI cache has taken in the key set of generation `gen_used`.
void icons_after_populate(uint64_t gen_used) {
    g_icon_served.store(gen_used);
    // Kiln's container is not in the game's queue this start (the game kept its own file loading, ioring_gate.h): an icon's
    // pixels cannot be read, so every icon stays unusable (FAILED) and the callers keep aliasing (kiln.content: the base
    // item's icon) instead of drawing a texture whose blob no content map has.
    const auto* disk_file = disk::active().load(std::memory_order_acquire);
    // Remember the cache refill separately from queue readiness. op_icon_state overlays
    // the disk queue state so an early refill can become usable without a second refill.
    const bool populated = ioring_decided() != 0 || (disk_file && !disk_file->refused());
    StoreLock lock;
    for (auto& i : g_iconv)
        if (i.generation <= gen_used && i.ok && i.state->load() == KILN_ICON_PENDING)
            i.state->store(populated ? KILN_ICON_SERVED : KILN_ICON_FAILED);
    if (populated) LOGI("assets: the UI texture cache refilled with %zu icon key(s)", g_iconv.size());
    else
        LOGI("assets: the UI texture cache refilled; %zu icon(s) not served this start (the game keeps its own file loading)",
             g_iconv.size());
}

// ---- public operations (called by the service table and the manifest loader) -----------------------------------
std::string sound_name(const Guid16& sound) {  // the SoundResource as Kiln's log lines name a key
    Key k{};
    std::memcpy(k.g, sound.g, 16);
    k.type = kSoundType;
    return key_str(k);
}

// A read of Kiln's content file is the game's own (its I/O ring): Kiln says once that it cannot see it.
void tell_unseen(const BlobItem& b) {
    if (b.note && !b.note->told.exchange(true))
        LOGI("assets: sound %s: its blob %s (%zu bytes) is in Kiln's content file under the game's hash; the game reads that "
             "file itself, so Kiln cannot see the read",
             sound_name(b.note->sound).c_str(), hash_str(b.hash).c_str(), b.size);
}

// The game's sound loader checks a streamed take's bytes against the ContentHash its SoundResource names (client 27410447
// 0x109ee29..0x109ee70, docs/re/audio.md 3.4): on a mismatch it fails the sound without a line, and every play is silent. Kiln's
// own key for a new blob is not that hash, so a SoundResource naming one is served with the game's: the same bytes registered
// under it too, and it written into Kiln's copy of the resource.

// Where a SoundResource names a blob Kiln serves: found by value, not by a field's offset. Only the head of the resource is
// looked at (the struct is 64 bytes, its hash at +24): the samples of a take of 1 s or less follow it, 20 KB and more.
constexpr size_t kSoundHead = 128;
template <class Is>
size_t sound_blob_at(const uint8_t* res, size_t size, Is is) {  // the offset, or SIZE_MAX
    for (size_t off = 0; off + sizeof(HashK) <= std::min(size, kSoundHead); off += 4) {
        HashK h;
        std::memcpy(&h, res + off, sizeof h);
        if (h.size && is(h)) return off;
    }
    return SIZE_MAX;
}

// The registration rebuild_content_locked serves for a hash, or null.
const BlobItem* served_blob_locked(const HashK& h) {
    const BlobItem* served = nullptr;
    for (const BlobItem& b : g_blobs)
        if (b.hash == h && (!served || b.gen >= served->gen)) served = &b;
    return served;
}

// The bytes of `named` (registered as `source`) under the game's hash too, for this owner (once). They are the source's
// own: nothing is copied or written.
KilnResult sound_copy_locked(KilnOwner owner, const HashK& named, const BlobItem& source, const HashK& game, uint32_t gen,
                             bool* added) {
    for (const BlobItem& b : g_blobs)
        if (b.owner == owner && b.hash == game) return KILN_OK;
    const KilnResult r = add_blob_locked(owner, nullptr, source.size, &game, false, nullptr, gen, &source);
    if (r == KILN_OK) g_blobs.back().alias_of = named, *added = true;
    return r;
}

// Under g_mu; true when the content snapshot is to be built again.
bool sound_blob_locked(KilnOwner owner, const Key& k, std::vector<uint8_t>* res, uint32_t gen) {
    const ContentSnap* cs = g_content.load(std::memory_order_acquire);  // replaced under g_mu only
    if (!content_hooks_on() || !cs) return false;
    const size_t at = sound_blob_at(res->data(), res->size(), [&](const HashK& h) { return cs->entries.count(h) != 0; });
    if (at == SIZE_MAX) return false;  // a game blob, or none
    HashK named;
    std::memcpy(&named, res->data() + at, sizeof named);
    const BlobItem* served = served_blob_locked(named);
    if (!served) return false;
    const size_t n = served->size;
    HashK under = named;
    std::string refusal;
    bool changed = false;
    std::vector<uint8_t> read_back;
    std::string unread;
    if (const uint8_t* bytes = blob_bytes_locked(*served, &read_back, &unread); !bytes) {
        refusal = "Kiln could not read its blob back: " + unread;
    } else if (const kvb::ContentHash real = kvb::content_hash(bytes, n); !(HashK{real.size, real.h0, real.h1, real.h2} == named)) {
        const HashK game{real.size, real.h0, real.h1, real.h2};
        if (sound_copy_locked(owner, named, *served, game, gen, &changed) == KILN_OK) {  // `served` moves: not used after
            under = game;
            std::memcpy(res->data() + at, &game, sizeof game);
            g_sound_game_hash[named] = game;
        } else {
            refusal = "Kiln could not serve a copy under the game's hash";
        }
    }
    SoundNote*& note = g_sound_notes[under];
    if (!note) {
        Guid16 sound;
        std::memcpy(sound.g, k.g, 16);
        note = new SoundNote{sound, under, static_cast<uint32_t>(n), refusal};
        if (!refusal.empty())
            LOGW("assets: sound %s will not play: %s (%zu bytes, %s)", key_str(k).c_str(), refusal.c_str(), n,
                 hash_str(named).c_str());
    }
    for (BlobItem& b : g_blobs)
        if (b.hash == under) {
            if (b.note != note) b.note = note, changed = true;
            if (disk::active().load()) tell_unseen(b);
        }
    return changed;
}

// A blob was added under `h` (the content snapshot has it): the sounds that waited for it. A SoundResource put before its blob
// (a hand-written assets.json) is served naming the game's hash from now on; a blob added again under Kiln's own key
// (`own_key`) gets its copy under the game's hash back.
void sounds_of_blob_locked(KilnOwner owner, const HashK& h, uint32_t gen, bool own_key) {
    bool blobs = false, resources = false;
    if (const auto game = g_sound_game_hash.find(h); own_key && game != g_sound_game_hash.end())
        if (const BlobItem* b = served_blob_locked(h)) sound_copy_locked(owner, h, *b, HashK(game->second), gen, &blobs);
    for (ResItem& it : g_items) {
        if (it.key.type != kSoundType || sound_blob_at(it.bytes, it.size, [&](const HashK& x) { return x == h; }) == SIZE_MAX) continue;
        std::vector<uint8_t> res(it.bytes, it.bytes + it.size);
        if (sound_blob_locked(it.owner, it.key, &res, it.gen)) blobs = true;
        if (std::memcmp(res.data(), it.bytes, it.size) == 0) continue;
        const uint8_t* copy = keep_copy(res.data(), res.size());
        if (!copy) continue;
        it.bytes = copy;
        it.registration = ++g_next_resource_registration;
        resources = true;
    }
    if (blobs) rebuild_content_locked();
    if (resources) rebuild_resources_locked();
}

// A new effect that does not fit asks kiln.vfx for the larger table, once, before the game's resources start. The put's
// own check decides afterwards.
static void vfx_ask_room(const Key& k) {
    if (t_vfx_asking) return;  // a put from inside the answer
    std::lock_guard asking(g_vfx_ask_mu);
    VfxRoomFn fn = nullptr;
    void* user = nullptr;
    uint32_t need = 0;
    {
        StoreLock lock;
        drain_retired_locked();
        if (!g_vfx_room_fn || g_vfx_room_asked || g_vfx_ready_started || g_S.load() || !g_vfx_known || g_vfx_stock.count(k)) return;
        const VfxKeys& held = vfx_held_locked({});
        need = static_cast<uint32_t>(std::min<uint64_t>(held.size() + (held.count(k) ? 0 : 1) + uint64_t{g_vfx_room_kept}, UINT32_MAX));
        if (need <= g_vfx_capacity.load()) return;
        g_vfx_room_asked = true;
        fn = g_vfx_room_fn, user = g_vfx_room_user;
    }
    t_vfx_asking = true;
    const uint32_t got = fn(user, need);
    t_vfx_asking = false;
    StoreLock lock;
    if (!g_vfx_ready_started && !g_S.load() && got == 4096 && got > g_vfx_capacity.load()) {
        g_vfx_capacity.store(got);
        LOGI("assets: VFX capacity raised to %u: %u effects were asked for", got, need);
    }
}

uint32_t store_vfx_need_room(uint32_t extra_vfx) {
    if (!extra_vfx || t_vfx_asking) return g_vfx_capacity.load();
    std::lock_guard asking(g_vfx_ask_mu);
    VfxRoomFn fn = nullptr;
    void* user = nullptr;
    uint32_t need = 0;
    {
        StoreLock lock;
        drain_retired_locked();
        g_vfx_room_kept = extra_vfx;  // the last prepare's number: a generation prepared again counts its copies anew
        if (!g_vfx_room_fn || g_vfx_room_asked || g_vfx_ready_started || g_S.load() || !g_vfx_known) return g_vfx_capacity.load();
        const VfxKeys& held = vfx_held_locked({});
        const uint64_t total = static_cast<uint64_t>(held.size()) + extra_vfx;
        if (total <= g_vfx_capacity.load()) return g_vfx_capacity.load();
        need = total > 0xffffffffu ? 0xffffffffu : static_cast<uint32_t>(total);
        g_vfx_room_asked = true;
        fn = g_vfx_room_fn, user = g_vfx_room_user;
    }
    t_vfx_asking = true;
    const uint32_t got = fn(user, need);
    t_vfx_asking = false;
    StoreLock lock;
    if (!g_vfx_ready_started && !g_S.load() && got == 4096 && got > g_vfx_capacity.load()) {
        g_vfx_capacity.store(got);
        LOGI("assets: VFX capacity raised to %u: %u effects were asked for (including %u boot resource copies)", got, need, extra_vfx);
    }
    return g_vfx_capacity.load();
}

namespace {
struct VfxDataNote {
    std::string mod, id;
    uint32_t bytes = 0;
};
using VfxDataSinkFn = void(KILN_CALL*)(KilnStr mod, KilnStr id, uint32_t bytes, void* user);
std::mutex g_vfx_data_mu;
VfxDataSinkFn g_vfx_data_sink = nullptr;
void* g_vfx_data_user = nullptr;
std::vector<VfxDataNote> g_vfx_data_pending;
}  // namespace

void store_vfx_data_notify(std::string_view mod, std::string_view id, uint32_t bytes) {
    if (id.empty()) return;
    VfxDataSinkFn sink = nullptr;
    void* user = nullptr;
    {
        std::lock_guard lock(g_vfx_data_mu);
        if (!g_vfx_data_sink) {
            g_vfx_data_pending.push_back({std::string(mod), std::string(id), bytes});
            return;
        }
        sink = g_vfx_data_sink;
        user = g_vfx_data_user;
    }
    sink(KilnStr{mod.data(), mod.size()}, KilnStr{id.data(), id.size()}, bytes, user);
}

void store_vfx_set_data_sink(VfxDataSinkFn fn, void* user) {
    std::vector<VfxDataNote> flush;
    {
        std::lock_guard lock(g_vfx_data_mu);
        g_vfx_data_sink = fn;
        g_vfx_data_user = user;
        if (fn) flush.swap(g_vfx_data_pending);
    }
    for (const VfxDataNote& n : flush)
        fn(KilnStr{n.mod.data(), n.mod.size()}, KilnStr{n.id.data(), n.id.size()}, n.bytes, user);
}


// ---- mods' own animation graphs, told to kiln.bodies (kiln_bodies.h want) ----
// A body on a mod's graph can take several times the memory of the game's, so the store of animated bodies may need more room.
// Told once a (mod, graph) while it is served, and taken back when the mod goes. No mod graph: kiln.bodies is not even looked up.
namespace {
std::mutex g_graphs_mu;  // told graphs; taken before the store's lock, never inside it
std::set<std::pair<std::string, std::array<uint8_t, 16>>> g_graphs_told;
std::atomic<bool> g_graphs_seen{false};  // a mod's graph was put in this process
}  // namespace

void store_graphs_tell() {
    if (!g_graphs_seen.load(std::memory_order_acquire) || !g_api || !g_api->service) return;
    const auto* bodies = static_cast<const KilnBodiesApi*>(
        g_api->service(KilnStr{KILN_BODIES_SERVICE, sizeof(KILN_BODIES_SERVICE) - 1}, KILN_BODIES_VERSION));
    if (!bodies || bodies->header.size < offsetof(KilnBodiesApi, want) + sizeof bodies->want || !bodies->want) return;  // at the next look
    std::lock_guard one(g_graphs_mu);
    std::set<std::pair<std::string, std::array<uint8_t, 16>>> now;
    {
        StoreLock lock;
        for (const ResItem& it : g_items) {
            if (it.key.type != kPlayerGraphType || it.key.part != 0 || it.kiln || it.skipped) continue;
            std::array<uint8_t, 16> guid;
            std::memcpy(guid.data(), it.key.g, guid.size());
            now.insert({!it.mod.empty() ? it.mod : !it.ctx.mod.empty() ? it.ctx.mod : std::string("a mod"), guid});
        }
    }
    const auto tell = [&](const auto& row, std::string_view what) {
        (void)bodies->want(KilnStr{row.first.data(), row.first.size()}, KilnStr{what.data(), what.size()}, row.second.data());
    };
    for (const auto& row : now)
        if (!g_graphs_told.count(row)) tell(row, "an animation graph");
    for (const auto& row : g_graphs_told)
        if (!now.count(row)) tell(row, "");
    g_graphs_told = std::move(now);
}

static KilnResult resource_put(KilnOwner owner, const KilnAssetKey* key, const void* data, size_t len, uint32_t flags,
                               std::string_view mod) {
    if (!key || (!data && len)) return KILN_ERR_INVALID_ARGUMENT;
    if (!resources_on()) return KILN_ERR_UNAVAILABLE;
    Key k;
    std::memcpy(k.g, key->guid, 16);
    k.type = key->type;
    k.part = key->part;
    std::vector<ResourceOmission> reports;
    // the layer's generation (two stacks): asks the Gate's owner table, so before the store's lock
    const RegCtx* scope = RegScope::current();
    const int own = owner_generation(owner, !mod.empty() ? std::string(mod) : scope ? scope->mod : std::string(), scope);
    uint32_t gen = own > 0 ? 1u : 0u;
    if (k.type == kVfxType && !(flags & KILN_ASSET_PUT_OVERRIDE)) vfx_ask_room(k);
    StoreLock lock;
    drain_retired_locked();
    if (retired_locked(owner, "resource", &k)) return KILN_ERR_REVOKED;
    // Refusals come before anything is added: a pinned key, or the reserved player graph, never gets a second item.
    if (const auto p = g_pinned.find(k); p != g_pinned.end()) {
        LOGW("assets: owner %llu resource %s refused: key pinned for this process by owner %llu",
             static_cast<unsigned long long>(owner), key_str(k).c_str(), static_cast<unsigned long long>(p->second));
        return KILN_ERR_UNAVAILABLE;
    }
    if (player_graph_key(k) && !(flags & KILN_ASSET_PUT_PIN)) {
        LOGW("assets: owner %llu resource %s refused: player graph is reserved for kiln.playeranim; use player-states.json",
             static_cast<unsigned long long>(owner), key_str(k).c_str());
        return KILN_ERR_UNAVAILABLE;
    }
    const auto known = g_item_at.find(k);
    const bool fresh = known == g_item_at.end() || known->second.empty();  // no item has this key yet
    // Kiln's own override composed over a served copy stands where that copy stands
    size_t from = SIZE_MAX;
    uint64_t over = 0;
    if (flags & KILN_ASSET_PUT_PIN) {
        // A pin is what is served from then on, and it covers another owner's copy only when it was made from the one served now
        // (this thread's read of the key says so): nothing of that copy is lost, and no later put comes between them.
        const ReadCopy read = take_read(k);
        const ResItem* other = nullptr;
        if (!fresh)
            for (size_t i : known->second)
                if (g_items[i].owner != owner && !g_items[i].skipped) other = &g_items[i];
        if (other) {
            const size_t of = own < 0 && (flags & KILN_ASSET_PUT_OVERRIDE) ? read_item_locked(k, read) : SIZE_MAX;
            const ResView* v = g_res.load(std::memory_order_acquire);
            const Served* sv = v ? v->key(k) : nullptr;
            if (of == SIZE_MAX || !sv || sv->data != g_items[of].bytes) {
                LOGW("assets: owner %llu resource %s pin refused: owner %llu has an item of that key%s", static_cast<unsigned long long>(owner),
                     key_str(k).c_str(), static_cast<unsigned long long>(other->owner),
                     own < 0 && read.bytes ? ", and the pinned bytes were not made from the copy served now" : "");
                return KILN_ERR_UNAVAILABLE;
            }
            gen = composed_over_locked(owner, k, flags, read, &from, &over);
        }
    }
    GameVfx game;
    if (k.type == kVfxType && !(flags & KILN_ASSET_PUT_OVERRIDE) && !g_vfx_stock.count(k) && !game_handle(g_S.load(), k)) {
        std::string why;
        if (!vfx_room_locked(k, g_S.load(), game, &why)) {
            vfx_refusal(owner, k, why);
            return KILN_ERR_UNAVAILABLE;
        }
    }
    // KILN_ASSET_PUT_GAME_LAYOUT: the put is compared with this thread's read of the key (carry.cpp); a read lost to the caps
    // refuses it before anything is added, so a composition is never compared with a copy it was not made from
    struct PutEnd {
        bool on = false;
        ~PutEnd() {
            if (on) carry_put_end();
        }
    } put_end;
    if ((flags & KILN_ASSET_PUT_GAME_LAYOUT) && (flags & KILN_ASSET_PUT_OVERRIDE)) {
        put_end.on = true;
        if (!carry_put_begin(k)) {
            LOGW("assets: owner %llu resource %s refused: its layer was composed over a read of the served copy that kiln.assets "
                 "no longer keeps (too many reads open); read the resource again and put it again",
                 static_cast<unsigned long long>(owner), key_str(k).c_str());
            return KILN_ERR_UNAVAILABLE;
        }
    }
    Changes changes;
    if (t_changes && t_changes->key == k) changes = std::move(t_changes->by);
    t_changes.reset();
    if (own < 0 && (flags & KILN_ASSET_PUT_OVERRIDE) && !(flags & KILN_ASSET_PUT_PIN)) {
        ReadCopy read = take_read(k);
        if (read.back && read.back == owner) read = {read.under, read.under_size, 0, nullptr, 0};
        gen = composed_over_locked(owner, k, flags, read, &from, &over);
        if (over == kLostCopy) {  // it holds the bytes of a copy that is gone: said as such (log_gone)
            t_gone.push_back({k, read.bytes, read.size, owner, std::move(changes)});
            return KILN_ERR_UNAVAILABLE;
        }
    }
    std::vector<uint8_t> sound;  // a SoundResource as Kiln serves it (sound_blob_locked)
    if (k.type == kSoundType && len) {
        sound.assign(static_cast<const uint8_t*>(data), static_cast<const uint8_t*>(data) + len);
        if (sound_blob_locked(owner, k, &sound, gen)) {
            rebuild_content_locked();
            catalog_changed(kChangeRegistration);
        }
        data = sound.data();
    }
    const uint8_t* copy = keep_copy(data, len);
    if (!copy && len) return KILN_ERR_INTERNAL;
    bool changed = false;
    const size_t item = put_resource_copy_locked(owner, k, copy, len, flags, gen, mod, &changed);
    g_items[item].over = over, g_items[item].kiln = own < 0, g_items[item].changes = std::move(changes);
    if (from != SIZE_MAX) place_above_locked(item, from);
    if (changed && drop_lost_locked(&k)) reindex_locked();
    KilnResult r = KILN_OK;
    if (flags & KILN_ASSET_PUT_PIN) g_pinned.emplace(k, owner);
    const uintptr_t S = g_S.load();
    if (fresh) {
        ResItem& it = g_items.back();
        bind_item_locked(it, S, game, &reports);
        if (it.bound) add_resource_locked(it);
        if (it.vfx_refused) r = KILN_ERR_UNAVAILABLE;
    } else {  // a replaced resource, or another owner's under the same key: everything again, as the order of items decides
        bind_resources_locked(S, &reports);
        rebuild_resources_locked();
        if (k.type == kVfxType)
            for (size_t i : g_item_at[k])
                if (g_items[i].owner == owner && g_items[i].vfx_refused) r = KILN_ERR_UNAVAILABLE;
        if (S) {
            if (own >= 0)
                for (size_t i : g_item_at[k])
                    if (g_items[i].owner == owner) note_covered_locked(g_items[i], mod);
            t_whole.push_back(k);
        }
    }
    // A whole resource replaced while a world runs: the game's registries hold the one they got, and nothing says so but this line
    bool late = false;
    if ((flags & KILN_ASSET_PUT_OVERRIDE) && !(flags & KILN_ASSET_PUT_GAME_LAYOUT) && r == KILN_OK &&
        g_world_run.load(std::memory_order_acquire) && std::find(std::begin(kHeldKinds), std::end(kHeldKinds), k.type) != std::end(kHeldKinds)) {
        ReadGuard g;
        const ResView* v = g_res.load(kEbrLoad);
        const Served* sv = v ? v->key(k) : nullptr;
        late = sv && sv->data == copy && !sv->is_new && g_late_said.insert(k).second;
    }
    std::string who;
    if (late)
        who = !mod.empty() ? "mod " + std::string(mod)
              : scope && !scope->mod.empty() ? "mod " + scope->mod
                                             : "owner " + std::to_string(static_cast<unsigned long long>(owner));
    lock.unlock();
    publish_omissions(reports);
    if (k.type == kPlayerGraphType && own >= 0) {
        g_graphs_seen.store(true, std::memory_order_release);
        store_graphs_tell();
    }
    if (late)
        LOGW("assets: %s replaced the whole resource %s while a world runs: the game keeps the one it read when this world started, so "
             "what uses it (creatures, for a template) changes from the next world on",
             who.c_str(), key_str(k).c_str());
    return r;
}

// kiln.internal.assets composed_by / serves (kiln_assets_internal.h).
void store_composed_by(const KilnAssetKey* key, KilnStr mods, uint32_t again) {
    if (!key || (!mods.ptr && mods.len)) return;
    ChangesOf c;
    std::memcpy(c.key.g, key->guid, 16);
    c.key.type = key->type;
    c.key.part = key->part;
    c.by.mods.assign(mods.ptr ? mods.ptr : "", mods.len);
    c.by.next_world = again == KILN_ASSETS_AGAIN_NEXT_WORLD;
    t_changes = std::move(c);
}
uint32_t store_serves(KilnOwner owner, const KilnAssetKey* key) {
    if (!key) return 0;
    Key k;
    std::memcpy(k.g, key->guid, 16);
    k.type = key->type;
    k.part = key->part;
    StoreLock lock;
    drain_retired_locked();  // a mod that just went takes its copy, and what was made in it, along
    const ResView* v = g_res.load(std::memory_order_acquire);
    const Served* sv = v ? v->key(k) : nullptr;
    const auto at = g_item_at.find(k);
    if (!sv || at == g_item_at.end()) return 0;
    for (size_t i : at->second)
        if (g_items[i].owner == owner) {
            if (g_items[i].bytes != sv->data) return 0;
            forget_read(k);  // of a copy that covered it since and may be gone: its next put without a new read stays in place
            return 1;
        }
    return 0;
}

namespace {
struct Windy {
    std::mutex mu;
    std::atomic<bool> seen{false};
    void(KILN_CALL* fn)(void* user) = nullptr;
    void* user = nullptr;
};
Windy g_windy;

// After a put, no lock held: the first model with a line that has a wind is told on (kiln_assets_internal.h on_windy_model).
KilnResult note_windy(KilnResult r, const KilnAssetKey* key, const void* data, size_t len) {
    if (r != KILN_OK || key->type != kRenderModelType || g_windy.seen.load(std::memory_order_relaxed) || !kiln::line_wind::count(data, len)) return r;
    void(KILN_CALL* fn)(void*) = nullptr;
    void* user = nullptr;
    {
        const std::lock_guard lock(g_windy.mu);
        if (!g_windy.seen.exchange(true)) fn = g_windy.fn, user = g_windy.user;
    }
    if (fn) fn(user);
    return r;
}
}  // namespace

KilnResult op_resource_put(KilnOwner owner, const KilnAssetKey* key, const void* data, size_t len, uint32_t flags) {
    return note_windy(resource_put(owner, key, data, len, flags, {}), key, data, len);
}

void KILN_CALL store_on_windy_model(void(KILN_CALL* fn)(void* user), void* user) {
    {
        const std::lock_guard lock(g_windy.mu);
        g_windy.fn = fn, g_windy.user = user;
        if (!g_windy.seen.load(std::memory_order_relaxed)) return;
    }
    if (fn) fn(user);
}

KilnResult KILN_CALL op_vfx_resource_put(KilnOwner owner, KilnStr mod, const KilnAssetKey* key,
                                      const void* data, size_t len, uint32_t flags) {
    if (!mod.ptr && mod.len) return KILN_ERR_INVALID_ARGUMENT;
    return note_windy(resource_put(owner, key, data, len, flags, mod.len ? std::string_view(mod.ptr, mod.len) : std::string_view{}), key, data, len);
}

// An owner takes back its own copy, and this thread read that one: the owner's next put is composed over the copy beneath, not
// over one that is gone. Another service that read it here holds changes that are taken back: its put is refused.
void read_beneath_locked(KilnOwner owner, const Key& k) {
    const auto note = t_reads.find(k);
    const auto at = g_item_at.find(k);
    if (note == t_reads.end() || at == g_item_at.end()) return;
    ReadCopy& read = note->second;
    for (size_t i : at->second) {
        const ResItem& it = g_items[i];
        if (it.owner != owner || it.size != read.size || (it.bytes != read.bytes && it.size && std::memcmp(it.bytes, read.bytes, it.size) != 0)) continue;
        for (size_t j : at->second)
            if (g_items[j].content == it.over) read.under = g_items[j].bytes, read.under_size = g_items[j].size;
        read.back = owner;
        return;
    }
}

KilnResult op_resource_remove(KilnOwner owner, const KilnAssetKey* key) {
    if (!key) return KILN_ERR_INVALID_ARGUMENT;
    Key k;
    std::memcpy(k.g, key->guid, 16);
    k.type = key->type;
    k.part = key->part;
    StoreLock lock;
    drain_retired_locked();
    if (const auto p = g_pinned.find(k); p != g_pinned.end()) {
        LOGW("assets: owner %llu resource %s removal refused: key pinned for this process by owner %llu",
             static_cast<unsigned long long>(owner), key_str(k).c_str(), static_cast<unsigned long long>(p->second));
        return KILN_ERR_UNAVAILABLE;
    }
    read_beneath_locked(owner, k);
    const size_t n = g_items.size();
    g_items.erase(std::remove_if(g_items.begin(), g_items.end(),
                                 [&](const ResItem& it) { return it.owner == owner && it.key == k; }),
                  g_items.end());
    if (g_items.size() != n) {
        if (k.type == kVfxType) g_vfx_held_stale = true;
        touch();
        reindex_locked();
        if (drop_lost_locked(&k)) reindex_locked();
        rebuild_resources_locked();
    }
    return KILN_OK;
}

KilnResult op_resource_read(const KilnAssetKey* key, void* buffer, size_t cap, size_t* out_len) {
    if (!key) return KILN_ERR_INVALID_ARGUMENT;
    Key k;
    std::memcpy(k.g, key->guid, 16);
    k.type = key->type;
    k.part = key->part;
    // an override / new resource first
    {
        ReadGuard g;
        if (const ResView* v = g_res.load(kEbrLoad))
            if (const Served* sv = v->key(k)) {
                if (out_len) *out_len = sv->size;
                if (cap < sv->size) return KILN_ERR_BUFFER_TOO_SMALL;
                // a copy kept in step: this thread's next put of the key is compared with this read (copied with its baseline)
                if (!carry_note_read(sv->data, buffer, sv->size)) std::memcpy(buffer, sv->data, sv->size);
                note_read(k, sv->data, sv->size);
                return KILN_OK;
            }
    }
    // else the game's own: resident, but read off the game's threads too (the item icon worker, the names task), so the copy
    // cannot fault: a resource the game moved or dropped meanwhile is not found
    const uintptr_t S = g_S.load();
    const uint32_t h = game_handle(S, k);
    if (!h) return KILN_ERR_NOT_FOUND;
    DataSpan sp{};
    if (!game_data(S, h, &sp) || !sp.data) return KILN_ERR_NOT_FOUND;
    if (out_len) *out_len = sp.size;
    if (cap < sp.size) return KILN_ERR_BUFFER_TOO_SMALL;
    if (!game_copy(buffer, sp.data, sp.size)) return KILN_ERR_NOT_FOUND;
    forget_read(k);
    return KILN_OK;
}

// Zero-copy view: a Kiln override/new resource's bytes (stable, never freed), else the game's resident copy.
KilnResult op_resource_data(const KilnAssetKey* key, const void** ptr, size_t* len) {
    if (!key || !ptr || !len) return KILN_ERR_INVALID_ARGUMENT;
    Key k;
    std::memcpy(k.g, key->guid, 16);
    k.type = key->type;
    k.part = key->part;
    {
        ReadGuard g;
        if (const ResView* v = g_res.load(kEbrLoad))
            if (const Served* sv = v->key(k)) {
                carry_note_read(sv->data);  // a copy kept in step: this thread's next put of the key is compared with this read
                note_read(k, sv->data, sv->size);
                *ptr = sv->data;  // the bytes are never freed
                *len = sv->size;
                return KILN_OK;
            }
    }
    const uintptr_t S = g_S.load();
    const uint32_t h = game_handle(S, k);
    if (!h) return KILN_ERR_NOT_FOUND;
    DataSpan sp{};
    if (!game_data(S, h, &sp) || !sp.data) return KILN_ERR_NOT_FOUND;
    forget_read(k);
    *ptr = sp.data;
    *len = static_cast<size_t>(sp.size);
    return KILN_OK;
}

void store_world(uint32_t kind, bool started) {
    if (!started) store_graphs_tell();  // a mod that went during the world: the next one is made without its graphs
    std::lock_guard lock(g_world_mu);
    const uint32_t bit = kind < 32 ? 1u << kind : 0;
    const uint32_t others = g_worlds_up & ~bit;
    g_worlds_up = started ? others | bit : others;
    if (others) return;  // the run of the world that is up besides this one goes on
    g_world_run.store(started ? ++g_world_runs : 0, std::memory_order_release);
}

bool store_resource_late(const KilnAssetKey* key) {
    const uint32_t run = g_world_run.load(std::memory_order_acquire);
    if (!key || !run) return false;
    Key k;
    std::memcpy(k.g, key->guid, 16);
    k.type = key->type;
    k.part = key->part;
    ReadGuard g;
    const ResView* v = g_res.load(kEbrLoad);
    const Served* sv = v ? v->key(k) : nullptr;
    return sv && !sv->is_new && sv->put_world == run;
}

uint32_t store_resource_block(const KilnAssetKey* key, const void* data, size_t len) {
    if (!key || !data) return KILN_ASSETS_BLOCK_NONE;
    Key k;
    std::memcpy(k.g, key->guid, 16);
    k.type = key->type;
    k.part = key->part;
    {
        ReadGuard g;
        const ResView* v = g_res.load(kEbrLoad);
        const Served* sv = v ? v->key(k) : nullptr;
        if (sv && sv->data == data && sv->size == len) return KILN_ASSETS_BLOCK_KILN;
    }
    const uintptr_t S = g_S.load();
    const uint32_t h = game_handle(S, k);
    DataSpan sp{};
    return h && game_data(S, h, &sp) && sp.data == data && sp.size == len ? KILN_ASSETS_BLOCK_GAME : KILN_ASSETS_BLOCK_NONE;
}

int32_t op_resource_is_new(const KilnAssetKey* key) {
    if (!key) return 0;
    Key k;
    std::memcpy(k.g, key->guid, 16);
    k.type = key->type;
    k.part = key->part;
    ReadGuard g;
    if (const ResView* v = g_res.load(kEbrLoad)) return v->ever_new(k) ? 1 : 0;
    return 0;
}

size_t op_resource_new_count(uint32_t type) {
    ReadGuard g;
    const ResView* v = g_res.load(kEbrLoad);
    return v ? v->new_count(type) : 0;
}

KilnResult op_resource_list(uint32_t type, KilnAssetKey* out, size_t cap, size_t* out_count) {
    if (out_count) *out_count = 0;
    const uintptr_t S = g_S.load();
    if (type == kVfxType) {
        std::vector<Key> original, extra, merged;
        const bool readable = game_vfx_keys(S, &original);
        std::vector<ResourceRegistration> omitted;
        const VfxListing listing = vfx_listing();
        VfxTrim trim;
        {
            ReadGuard g;
            if (const ResView* v = g_res.load(kEbrLoad)) {
                v->new_keys(type, &extra);
                if (!readable) vfx_omitted(*v, extra, original, &omitted);
                else vfx_list(*v, original, extra, listing.capacity, &merged, &trim);
            } else if (readable) {
                vfx_merge(original, extra, listing.capacity, &merged);
            }
        }
        if (!readable) {
            report_vfx_omissions(omitted, "original VFX type enumeration unreadable or unsupported");
            return KILN_ERR_UNAVAILABLE;
        }
        if (listing.final && !trim.mods.empty()) report_vfx_trim(trim.mods, trim.room, trim.left);
        if (out_count) *out_count = merged.size();
        if (cap < merged.size()) return KILN_ERR_BUFFER_TOO_SMALL;
        if (!out && !merged.empty()) return KILN_ERR_INVALID_ARGUMENT;
        for (size_t i = 0; i < merged.size(); ++i) std::memcpy(&out[i], &merged[i], sizeof(Key));
        return KILN_OK;
    }
    const uint8_t* keys = nullptr;
    uint64_t gc = 0;
    // An unreadable game list is not an empty one: callers that look for a free id (playeranim's sequence ids) must not
    // take the new keys alone for every key of the type.
    if (!game_type_list(S, type, &keys, &gc) || (gc && !keys) || gc > SIZE_MAX / 32)
        return KILN_ERR_UNAVAILABLE;
    std::vector<Key> extra;
    {
        ReadGuard g;
        if (const ResView* v = g_res.load(kEbrLoad)) v->new_keys(type, &extra);
    }
    const size_t total = static_cast<size_t>(gc) + extra.size();
    if (cap < total) {
        if (out_count) *out_count = total;
        return KILN_ERR_BUFFER_TOO_SMALL;
    }
    if (!out && total) return KILN_ERR_INVALID_ARGUMENT;
    static_assert(sizeof(KilnAssetKey) == sizeof(Key));
    for (uint64_t i = 0; i < gc; ++i) {
        if (!game_copy(&out[i], keys + i * 32, sizeof(KilnAssetKey)) || out[i].type != type)
            return KILN_ERR_UNAVAILABLE;
    }
    if (out_count) *out_count = total;
    for (size_t i = 0; i < extra.size(); ++i) {
        std::memcpy(out[gc + i].guid, extra[i].g, 16);
        out[gc + i].type = extra[i].type;
        out[gc + i].part = extra[i].part;
    }
    return KILN_OK;
}

// A diagnostic dump must never replace a previous list with a failed or truncated enumeration.
KilnResult resource_list_json(uint32_t type, std::string& json, size_t& count) {
    std::vector<KilnAssetKey> keys(200000);
    const auto rc = op_resource_list(type, keys.data(), keys.size(), &count);
    if (rc != KILN_OK) return rc;
    auto array = nlohmann::json::array();
    for (size_t i = 0; i < count; ++i) {
        Key key{};
        std::memcpy(&key, &keys[i], sizeof key);
        array.push_back(key_str(key));
    }
    json = array.dump(2);
    return KILN_OK;
}

// The content file holds every blob, read back: their copies in memory go. The snapshot that still hands them out is
// replaced first and its readers waited for (rebuild_content_locked). hooks.cpp copies after its guard, but answers no
// read in a start whose content is in this file (on_io_create_override gives the game one of the two containers).
void release_copies_locked() {
    std::unordered_set<const uint8_t*> gone;
    size_t bytes = 0;
    for (BlobItem& b : g_blobs) {
        if (b.bytes && gone.insert(b.bytes).second) bytes += b.size;
        b.bytes = nullptr;
    }
    rebuild_content_locked();
    for (const uint8_t* p : gone) ::operator delete(const_cast<uint8_t*>(p));
    if (!gone.empty())
        LOGI("assets: %zu blob(s), %.1f MiB, are in Kiln's content file and no longer in memory", gone.size(), bytes / 1048576.0);
}

// The I/O ring decision's disk container (assets.cpp): every blob registered so far is written and read back, then the
// store publishes through `c` from here on (under the same lock, so no registration falls between). False and *why
// (the first blob that failed) leaves the store as it was: the start serves its files as before.
bool store_disk_admit(disk::Container* c, std::string* why) {
    if (!c) return *why = "no content file", false;
    StoreLock lock;
    drain_retired_locked();
    if (disk::active().load()) return *why = "a disk generation is already in use", false;
    uint64_t cursor = 0;
    std::unordered_map<const uint8_t*, uint64_t> written;  // a sound's copy under the game's hash has its blob's bytes
    for (BlobItem& b : g_blobs) {
        if (const auto w = written.find(b.bytes); b.size && w != written.end()) {
            b.offset = w->second;
            continue;
        }
        b.offset = cursor;
        const disk::Result r = c->publish(cursor, b.bytes, b.size);
        written.emplace(b.bytes, cursor);
        cursor += disk::extent_span(b.size);
        if (!r.ok()) {
            *why = "blob " + hash_str(b.hash) + ": " + r.text();
            return false;
        }
    }
    // Finish the allocating work before publishing a process-lifetime pointer to the caller's generation.
    rebuild_content_locked(true);  // zero-length registrations now occupy a whole step too
    g_next_offset = cursor;
    disk::active().store(c, std::memory_order_release);
    // `c` is in use from here on, and a caller that sees an exception deletes it. Cut short (no memory), the release only
    // leaves copies allocated: they are freed after the last step that can fail, and a blob without its copy is in the file.
    try {
        for (const BlobItem& b : g_blobs) tell_unseen(b);
        release_copies_locked();
    } catch (...) {
    }
    return true;
}

void sound_note_read(SoundNote& note, uint64_t bytes) {
    if (note.read.exchange(true, std::memory_order_acq_rel)) return;
    const std::string sound = sound_name(note.sound), hash = hash_str(note.hash);
    if (note.refusal.empty())
        LOGI("assets: sound %s: the game asked for its blob %s: answered %llu of %u bytes%s", sound.c_str(), hash.c_str(),
             static_cast<unsigned long long>(bytes), note.size, bytes < note.size ? " (its first read; the rest is asked for next)" : "");
    else
        LOGW("assets: sound %s: the game asked for its blob %s: answered %llu of %u bytes, but the game will refuse them and "
             "play it silent: %s", sound.c_str(), hash.c_str(), static_cast<unsigned long long>(bytes), note.size,
             note.refusal.c_str());
}

uint32_t store_sound_take(const uint8_t guid[16]) {
    Key k{};
    std::memcpy(k.g, guid, 16);
    k.type = kSoundType;
    StoreLock lock;
    const ResView* v = g_res.load(std::memory_order_acquire);  // replaced under g_mu only
    const Served* sv = v ? v->key(k) : nullptr;                // what the game gets for it now, whoever put it
    const SoundNote* note = nullptr;
    if (sv)
        (void)sound_blob_at(sv->data, sv->size, [&](const HashK& h) {
            const auto it = g_sound_notes.find(h);
            return it != g_sound_notes.end() && (note = it->second) != nullptr;
        });
    if (!note) return KILN_ASSETS_SOUND_UNKNOWN;
    if (!note->refusal.empty()) return KILN_ASSETS_SOUND_REFUSED;
    if (note->read.load(std::memory_order_acquire)) return KILN_ASSETS_SOUND_READ;
    if (disk::active().load() || !content_reads_visible()) return KILN_ASSETS_SOUND_UNKNOWN;
    // A reload gave the sound other bytes after the game had read the earlier ones: it may still hold and play those, and
    // then never asks for these.
    for (const auto& [hash, other] : g_sound_notes)
        if (other && std::memcmp(other->sound.g, guid, 16) == 0 && other->read.load(std::memory_order_acquire))
            return KILN_ASSETS_SOUND_UNKNOWN;
    return KILN_ASSETS_SOUND_UNREAD;
}

KilnResult op_blob_add(KilnOwner owner, const void* data, size_t len, KilnContentHash* out) {
    if (!data && len) return KILN_ERR_INVALID_ARGUMENT;
    if (!content_hooks_on()) return KILN_ERR_UNAVAILABLE;
    const RegCtx* scope = RegScope::current();
    const uint32_t gen = layer_generation(owner, scope ? scope->mod : std::string(), scope);  // before the store's lock
    StoreLock lock;
    drain_retired_locked();
    if (retired_locked(owner, "blob")) return KILN_ERR_REVOKED;
    HashK h;
    KilnResult r = add_blob_locked(owner, data, len, nullptr, false, &h, gen);
    if (r == KILN_OK) {
        rebuild_content_locked();
        sounds_of_blob_locked(owner, h, gen, true);
        catalog_changed(kChangeRegistration);
        if (out) std::memcpy(out, &h, 16);
    }
    return r;
}

KilnResult op_blob_override(KilnOwner owner, const KilnContentHash* hash, const void* data, size_t len) {
    if (!hash || (!data && len)) return KILN_ERR_INVALID_ARGUMENT;
    if (!content_hooks_on()) return KILN_ERR_UNAVAILABLE;
    HashK h;
    std::memcpy(&h, hash, 16);
    const RegCtx* scope = RegScope::current();
    const uint32_t gen = layer_generation(owner, scope ? scope->mod : std::string(), scope);  // before the store's lock
    StoreLock lock;
    drain_retired_locked();
    if (retired_locked(owner, "blob override")) return KILN_ERR_REVOKED;
    KilnResult r = add_blob_locked(owner, data, len, &h, true, nullptr, gen);
    if (r == KILN_OK) {
        rebuild_content_locked();
        sounds_of_blob_locked(owner, h, gen, false);
        catalog_changed(kChangeRegistration);
    }
    return r;
}

// The external slots name their origin: MANAGED or NATIVE_API only (MANIFEST is the manifest loader's own).
static bool api_origin(uint32_t origin) { return origin == KILN_BLOB_ORIGIN_MANAGED || origin == KILN_BLOB_ORIGIN_NATIVE_API; }
KilnResult op_blob_add_ex(KilnOwner owner, const void* data, size_t len, KilnContentHash* out, uint32_t origin) {
    if (!api_origin(origin)) return KILN_ERR_INVALID_ARGUMENT;
    OriginScope scope(origin);
    return op_blob_add(owner, data, len, out);
}
KilnResult op_blob_override_ex(KilnOwner owner, const KilnContentHash* hash, const void* data, size_t len, uint32_t origin) {
    if (!api_origin(origin)) return KILN_ERR_INVALID_ARGUMENT;
    OriginScope scope(origin);
    return op_blob_override(owner, hash, data, len);
}

KilnResult op_blob_remove(KilnOwner owner, const KilnContentHash* hash) {
    if (!hash) return KILN_ERR_INVALID_ARGUMENT;
    HashK h;
    std::memcpy(&h, hash, 16);
    StoreLock lock;
    drain_retired_locked();
    const size_t n = g_blobs.size();
    g_blobs.erase(std::remove_if(g_blobs.begin(), g_blobs.end(),
                                 [&](const BlobItem& b) {
                                     return b.owner == owner && (b.hash == h || (b.alias_of.size && b.alias_of == h));
                                 }),
                  g_blobs.end());
    if (g_blobs.size() != n) {
        touch();
        rebuild_content_locked();
        catalog_changed(kChangeRemove);
    }
    return KILN_OK;
}

KilnResult op_blob_read(const KilnContentHash* hash, void* buffer, size_t cap, size_t* out_len, bool resident) {
    if (!hash) return KILN_ERR_INVALID_ARGUMENT;
    HashK h;
    std::memcpy(&h, hash, 16);
    uint64_t at = 0;
    size_t size = 0;
    bool in_file = false;
    {
        ReadGuard g;
        if (const ContentSnap* cs = g_content.load(kEbrLoad)) {
            auto it = cs->entries.find(h);
            if (it != cs->entries.end())
                for (const Extent& e : cs->extents)
                    if (e.offset == it->second) {
                        if (out_len) *out_len = e.size;
                        if (cap < e.size) return KILN_ERR_BUFFER_TOO_SMALL;
                        if (!e.size) return KILN_OK;
                        if (e.data) {
                            std::memcpy(buffer, e.data, e.size);
                            return KILN_OK;
                        }
                        at = e.offset, size = e.size, in_file = true;
                        break;
                    }
        }
    }
    if (in_file) {  // read outside the guard: a writer waits for readers, and a published extent never changes
        std::string unread;
        return read_published(h, at, static_cast<uint8_t*>(buffer), size, &unread) ? KILN_OK : KILN_ERR_INTERNAL;
    }
    // the game's own blob: find it in the content map and read its bytes from the container. Only those bytes: a container
    // (enshrouded_NNN.dat) is about 1 GB, and reading all of it for kiln.ui's 85 KB font took 24.6 s on a player's hard
    // disk, with the game falling out of borderless fullscreen meanwhile (GitHub #39). A size query reads nothing.
    GameBlob gb;
    if (!game_blob_find(h, &gb, !resident)) return KILN_ERR_NOT_FOUND;
    const std::string path = game_container_path(gb.container);
    if (path.empty()) return KILN_ERR_NOT_FOUND;
    const std::wstring wpath = widen(path);
    std::string why;
    const bool fits = cap >= h.size && (buffer || h.size == 0);
    switch (read_file_range(wpath, gb.offset, h.size, fits ? buffer : nullptr, &why)) {
        case RangeRead::ok: break;
        case RangeRead::short_file: return KILN_ERR_NOT_FOUND;
        case RangeRead::failed: return KILN_ERR_INTERNAL;
    }
    if (out_len) *out_len = h.size;
    return fits ? KILN_OK : KILN_ERR_BUFFER_TOO_SMALL;
}

// ---- icons ------------------------------------------------------------------------------------------------------
// Builds the UiTextureResource (RGBA8, 1 mip) + its pixel blob, keyed by the item GUID, and tracks the UI state.
KilnResult op_icon_register(KilnOwner owner, const uint8_t guid[16], const Rgba& img) {
    if (!g_client || !ui_on()) return KILN_ERR_UNAVAILABLE;
    Rgba sq = img;
    const uint32_t side = std::min(std::max({img.w, img.h, 1u}), 512u);
    if (img.w != side || img.h != side) sq = resize(img, side, side);
    // pixel blob (RGBA8)
    const HashK blob = content_hash_of(sq.px.data(), sq.px.size());
    const auto* types = texture_layout::type_api(g_api);
    texture_layout::Layout layout;
    std::string why;
    size_t texture_type = 0, tiled = 0;
    uint8_t texture_2d = 0, rgba8 = 0;
    if (!texture_layout::load_layout(types, texture_layout::kUiTexture, &layout, &why)) {
        LOGW("assets: icon unavailable: %s", why.c_str());
        return KILN_ERR_UNAVAILABLE;
    }
    const auto* resource = types->type_by_name(texture_layout::name_of("keen::UiTextureResource"));
    if (!texture_layout::field(types, resource, "type", "keen::TextureType", sizeof(uint8_t), &texture_type, &why) ||
        !texture_layout::field(types, resource, "isTiled", "keen::bool", sizeof(uint8_t), &tiled, &why) ||
        !texture_layout::enum_byte(types, "keen::TextureType", "Texture2D", &texture_2d, &why) ||
        !texture_layout::enum_byte(types, "keen::PixelFormat", "R8G8B8A8_unorm", &rgba8, &why)) {
        LOGW("assets: icon unavailable: %s", why.c_str());
        return KILN_ERR_UNAVAILABLE;
    }
    std::vector<uint8_t> res(layout.size, 0);
    std::memcpy(res.data() + layout.hash, &blob, sizeof blob);
    std::memcpy(res.data() + layout.width, &sq.w, sizeof sq.w);
    std::memcpy(res.data() + layout.height, &sq.h, sizeof sq.h);
    res[texture_type] = texture_2d;
    res[layout.format] = rgba8;
    res[layout.levels] = 1;
    res[tiled] = 0;
    Key k;
    std::memcpy(k.g, guid, 16);
    k.type = KILN_ASSET_TYPE_UI_TEXTURE;
    k.part = 0;
    std::vector<ResourceOmission> reports;
    const RegCtx* scope = RegScope::current();
    const uint32_t gen = layer_generation(owner, scope ? scope->mod : std::string(), scope);  // before the store's lock
    StoreLock lock;
    drain_retired_locked();
    if (retired_locked(owner, "icon", &k)) return KILN_ERR_REVOKED;
    if (g_pinned.count(k)) {
        LOGW("assets: owner %llu icon %s refused: key pinned for this process", static_cast<unsigned long long>(owner), key_str(k).c_str());
        return KILN_ERR_UNAVAILABLE;
    }
    {
        // the icon is one asset (an item's icon) with this owner's layer; its pixels are that layer's, not an asset of their own
        RegCtx ctx = ctx_now("icon");
        ctx.via = "icon";
        if (ctx.source == "code") ctx.source = "kiln";  // Kiln made the UI texture from the picture
        RegCtx pixels_ctx = ctx;
        pixels_ctx.for_asset = reg::resource_id("game", k.type, k.g, 0, true);
        // Reserve the resource before committing its pixels. On refusal neither is registered.
        auto discard = [](const uint8_t* p) { ::operator delete(const_cast<uint8_t*>(p)); };
        std::unique_ptr<const uint8_t, decltype(discard)> copy(keep_copy(res.data(), res.size()), discard);
        if (!copy) return KILN_ERR_INTERNAL;
        {
            // The pixels first: with the disk container they are written and read back before anything names them; a
            // refusal (a full disk) refuses the icon too, so no UI texture points at bytes that are not there.
            RegScope pixels(pixels_ctx);
            if (const KilnResult r = add_blob_locked(owner, sq.px.data(), sq.px.size(), nullptr, false, nullptr, gen); r != KILN_OK)
                return r;
        }
        RegScope icon_scope(ctx);
        put_resource_copy_locked(owner, k, copy.release(), res.size(), KILN_ASSET_PUT_NEW, gen);
    }
    // track the GUID state
    Guid16 g;
    std::memcpy(g.g, guid, 16);
    IconItem* found = nullptr;
    for (auto& i : g_iconv)
        if (i.owner == owner && i.guid == g) found = &i;
    if (!found) {
        g_iconv.push_back({owner, g, std::make_shared<std::atomic<int32_t>>(KILN_ICON_PENDING), true});
        found = &g_iconv.back();
    } else {
        found->state->store(KILN_ICON_PENDING);
        found->ok = true;
    }
    bind_resources_locked(g_S.load(), &reports);
    rebuild_resources_locked();
    rebuild_content_locked();
    catalog_changed(kChangeRegistration);
    rebuild_icons_locked(found);
    lock.unlock();
    publish_omissions(reports);
    return KILN_OK;
}

KilnResult op_icon_remove(KilnOwner owner, const uint8_t guid[16]) {
    Guid16 g;
    std::memcpy(g.g, guid, 16);
    Key k;
    std::memcpy(k.g, guid, 16);
    k.type = KILN_ASSET_TYPE_UI_TEXTURE;
    k.part = 0;
    StoreLock lock;
    drain_retired_locked();
    for (auto& i : g_iconv)
        if (i.owner == owner && i.guid == g) i.state->store(KILN_ICON_NONE);
    g_iconv.erase(std::remove_if(g_iconv.begin(), g_iconv.end(),
                                 [&](const IconItem& i) { return i.owner == owner && i.guid == g; }),
                  g_iconv.end());
    if (!g_pinned.count(k))  // a pinned UI texture key keeps its item (the icon's UI state goes as above)
        g_items.erase(std::remove_if(g_items.begin(), g_items.end(),
                                     [&](const ResItem& it) { return it.owner == owner && it.key == k; }),
                      g_items.end());
    touch();
    reindex_locked();
    rebuild_resources_locked();
    return KILN_OK;
}

int32_t op_icon_state(const uint8_t guid[16]) {
    ReadGuard reading;
    const IconSnap* s = g_icons.load(kEbrLoad);
    if (!s) return KILN_ICON_NONE;
    Guid16 g;
    std::memcpy(g.g, guid, 16);
    auto it = s->state.find(g);
    if (it == s->state.end()) return KILN_ICON_NONE;
    const int32_t state = it->second->load(std::memory_order_relaxed);
    // A cache refill can precede queue withdrawal. Do not advertise pixels the game can no longer load.
    const auto* file = disk::active().load(std::memory_order_acquire);
    if (file && state != KILN_ICON_NONE) {
        if (file->refused()) return KILN_ICON_FAILED;
        if (state == KILN_ICON_SERVED && !content_on()) return KILN_ICON_PENDING;
    }
    return state;
}

// Also for an owner the core revoked: whichever of this and the deferred revert comes second finds nothing left.
void op_revert_owner(KilnOwner owner) {
    catalog_release_owner(owner);  // its catalog handles (the catalog's own lock, not g_mu)
    {
        StoreLock lock;
        drain_retired_locked();
        revert_owners_locked({owner});
    }
    if (!g_world_run.load(std::memory_order_acquire)) store_graphs_tell();
}

// ---- the asset registry (registry.h, DESIGN 6.1) ---------------------------------------------------------------------
RegScope::RegScope(RegCtx ctx) : ctx_(std::move(ctx)), prev_(t_reg) { t_reg = &ctx_; }
RegScope::~RegScope() { t_reg = prev_; }
const RegCtx* RegScope::current() { return t_reg; }

namespace {
OwnerNameFn g_owner_names = nullptr;
ModGenerationFn g_mod_generations = nullptr;
reg::OwnerName owner_name(void*, uint64_t owner) {
    reg::OwnerName n;
    if (g_owner_names) {
        const OwnerNameRec r = g_owner_names(owner);
        n.mod = r.mod, n.label = r.label, n.generation = r.generation, n.known = r.known;
    }
    if (owner == g_self && n.label.empty()) n.label = "kiln.assets";
    return n;
}
void copy_ctx(reg::Registration* r, const RegCtx& c) {
    r->via = c.via, r->origin = c.origin, r->source = c.source, r->mod = c.mod, r->label = c.label, r->for_asset = c.for_asset;
}
// Every live registration in the store's order (under g_mu): resources (the last bound one of a key is served), blobs (the
// last of a hash), references.
reg::Registration reg_of(const ResItem& it);
reg::Registration reg_of(const BlobItem& b);
reg::Registration reg_of(const RefItem& x);
std::vector<reg::Registration> registrations_locked() {
    std::vector<reg::Registration> out;
    out.reserve(g_items.size() + g_blobs.size() + g_refs.size());
    for (const bool replaces : {false, true})  // the overrides of a resource another owner made are above it, whichever came first
        for (const ResItem& it : g_items)
            if (it.replaces == replaces) out.push_back(reg_of(it));
    for (const BlobItem& b : g_blobs) out.push_back(reg_of(b));
    for (const RefItem& x : g_refs) out.push_back(reg_of(x));
    return out;
}
// The registrations one entry is made of (under g_mu): the resource items of its key (g_item_at), the blobs of its hash or
// registered for it, the Gate overrides that serve its bytes for another asset (its usedBy), and every reference (they are
// few; a reference names the asset it uses). What a Gate read of one asset needs, without building every entry.
std::vector<reg::Registration> registrations_of_locked(const reg::Id& id) {
    std::vector<reg::Registration> out;
    const std::string canon = reg::canonical(id);
    std::string why;
    if (id.form == reg::Id::Resource) {
        Key k;
        std::memcpy(k.g, id.guid, 16);
        k.type = id.type;
        k.part = id.part;
        if (const auto at = g_item_at.find(k); at != g_item_at.end())
            for (const bool replaces : {false, true})
                for (size_t i : at->second)
                    if (g_items[i].replaces == replaces) out.push_back(reg_of(g_items[i]));
    }
    // a Gate override that serves this asset's bytes for another one: a use of it (its usedBy)
    auto serves_this = [&](const RegCtx& c) {
        if (c.via != "gate" || c.source.find(':') == std::string::npos || c.source.rfind("file:", 0) == 0) return false;
        const auto of = reg::parse_id(c.source, &why);
        return of && reg::canonical(*of) == canon;
    };
    for (const BlobItem& b : g_blobs) {
        bool mine = id.form == reg::Id::Blob && b.hash.size == id.size && b.hash.h0 == id.h0 && b.hash.h1 == id.h1 && b.hash.h2 == id.h2;
        if (!mine && !b.ctx.for_asset.empty())
            if (const auto of = reg::parse_id(b.ctx.for_asset, &why)) mine = reg::canonical(*of) == canon;
        if (mine || serves_this(b.ctx)) out.push_back(reg_of(b));
    }
    if (id.form == reg::Id::Resource || id.form == reg::Id::Blob)
        for (const ResItem& it : g_items)
            if (serves_this(it.ctx) && !(id.form == reg::Id::Resource && it.key.type == id.type && it.key.part == id.part &&
                                         std::memcmp(it.key.g, id.guid, 16) == 0))
                out.push_back(reg_of(it));
    for (const RefItem& x : g_refs) out.push_back(reg_of(x));
    return out;
}
reg::Registration reg_of(const ResItem& it) {
    {
        reg::Registration r;
        r.what = reg::Registration::Resource;
        r.owner = it.owner;
        r.sequence = it.registration;
        std::memcpy(r.guid, it.key.g, 16);
        r.type = it.key.type, r.part = it.key.part, r.flags = it.flags;
        r.bound = it.bound, r.is_new = it.is_new, r.skipped = it.skipped, r.refused = it.vfx_refused;
        r.generation = it.gen;
        r.replaces = it.replaces;
        r.composed = it.over != 0;
        r.pinned = g_pinned.count(it.key) != 0;
        r.game = it.bound ? (it.skipped ? !(it.flags & KILN_ASSET_PUT_OVERRIDE) : !it.is_new) : (it.flags & KILN_ASSET_PUT_OVERRIDE) != 0;
        r.skip_why = it.vfx_refused ? "the game's VFX table has no room for it (see kiln.log)" : it.skip_why;
        copy_ctx(&r, it.ctx);
        if (!it.mod.empty()) r.mod = it.mod;
        return r;
    }
}
reg::Registration reg_of(const BlobItem& b) {
    {
        reg::Registration r;
        r.what = reg::Registration::Blob;
        r.owner = b.owner;
        r.sequence = b.sequence;
        r.size = b.hash.size, r.h0 = b.hash.h0, r.h1 = b.hash.h1, r.h2 = b.hash.h2;
        r.is_override = b.is_override, r.game = b.is_override, r.bound = true;
        r.generation = b.gen;
        copy_ctx(&r, b.ctx);
        return r;
    }
}
reg::Registration reg_of(const RefItem& x) {
    {
        reg::Registration r;
        r.what = reg::Registration::Ref;
        r.owner = x.owner;
        r.sequence = x.sequence;
        r.ref_id = x.id, r.ref_kind = x.kind, r.ref_asset = x.asset, r.ref_state = x.state;
        r.via = "ref", r.origin = "kiln", r.source = x.source.empty() ? "kiln" : x.source, r.mod = x.mod, r.label = x.label;
        r.bound = true;
        r.generation = x.gen;
        return r;
    }
}
// The built entries, kept until the next change (the Gate's reads ask often; a build walks every registration).
std::mutex g_snap_mu;  // after g_mu, never before; the build runs under it alone (owner names ask the Gate: no store lock held)
std::shared_ptr<const reg::Snapshot> g_snap;
std::shared_ptr<const reg::Snapshot> snapshot() {
    const uint64_t gen = g_reg_gen.load(std::memory_order_acquire);
    {
        std::lock_guard lock(g_snap_mu);
        if (g_snap && g_snap->generation == gen) return g_snap;
    }
    std::vector<reg::Registration> regs;
    uint64_t at = 0;
    {
        StoreLock lock;
        drain_retired_locked();
        regs = registrations_locked();
        at = g_reg_gen.load(std::memory_order_acquire);
    }
    auto built = std::make_shared<reg::Snapshot>(reg::build(regs, &owner_name, nullptr));
    built->generation = at;
    std::lock_guard lock(g_snap_mu);
    if (!g_snap || g_snap->generation <= at) g_snap = built;
    return built;
}
}  // namespace

// The I/O ring decision's view of the store (assets.cpp, ioring_gate.h).
std::string owner_mod(KilnOwner owner, std::string* label) {
    OwnerNameRec r = g_owner_names ? g_owner_names(owner) : OwnerNameRec{};
    if (owner == g_self && r.label.empty()) r.label = "kiln.assets";
    if (label) *label = !r.label.empty() ? r.label : r.hint;
    if (r.service) return {};  // Kiln's own owner ("kiln.content" for the null item's icon, kiln.vfx's for a cook)
    return !r.mod.empty() ? r.mod : r.hint;
}
std::vector<std::string> blob_owners_now() {
    std::vector<std::string> out;
    StoreLock lock;
    for (const BlobItem& b : g_blobs) {
        std::string label;
        const std::string mod = !b.ctx.mod.empty() ? b.ctx.mod : owner_mod(b.owner, &label);
        // Kiln's own icons (the null item's "Missing mod item") need no serving: unserved, their items keep the base icon
        if (mod.empty() && b.ctx.via == "icon") continue;
        out.push_back(!mod.empty() ? mod : !label.empty() ? label : "owner " + std::to_string(static_cast<unsigned long long>(b.owner)));
    }
    return out;
}

void set_owner_names(OwnerNameFn fn) {
    g_owner_names = fn;
    touch();
}
void set_mod_generations(ModGenerationFn fn) { g_mod_generations = fn; }

// A layer's generation (two stacks, owner Q1; assets.h). Called before the store's lock (the owner table is the Gate's).
uint32_t layer_generation(KilnOwner owner, const std::string& mod, const RegCtx* ctx) {
    return owner_generation(owner, mod, ctx) > 0 ? 1u : 0u;
}
// The same, telling Kiln's own layers apart: -1 (a service's own build, the icons it makes; no mod behind it).
int owner_generation(KilnOwner owner, const std::string& mod, const RegCtx* ctx) {
    const OwnerNameRec n = g_owner_names && owner ? g_owner_names(owner) : OwnerNameRec{};
    if (n.known && !n.service) return n.generation ? 1 : 0;  // a mod, a native mod, a plugin (a hosted package: 0)
    if (ctx && ctx->gen >= 0) return ctx->gen ? 1 : 0;      // a manifest's folder owner: its kiln.mod.json
    if (!mod.empty()) return g_mod_generations && g_mod_generations(mod) > 0 ? 1 : 0;  // a service acting for a mod
    return -1;
}
uint64_t store_registry_generation() { return g_reg_gen.load(std::memory_order_acquire); }
std::string store_registry_json() { return reg::report_json(*snapshot()); }
std::shared_ptr<const reg::Snapshot> store_registry_snapshot() { return snapshot(); }
// One entry: from the kept build when it is current, else built from that entry's registrations alone (a Gate read on a world's
// thread never builds every entry: 10,000 layers take a fraction of a second to build).
std::shared_ptr<const reg::Snapshot> store_registry_snapshot_of(const std::string& asset_id) {
    {
        std::lock_guard lock(g_snap_mu);
        if (g_snap && g_snap->generation == g_reg_gen.load(std::memory_order_acquire)) return g_snap;
    }
    std::string why;
    const auto id = reg::parse_id(asset_id, &why);
    if (!id || (id->form != reg::Id::Resource && id->form != reg::Id::Blob && id->form != reg::Id::Ref))
        return std::make_shared<reg::Snapshot>();
    std::vector<reg::Registration> regs;
    {
        StoreLock lock;
        drain_retired_locked();
        regs = registrations_of_locked(*id);
    }
    return std::make_shared<reg::Snapshot>(reg::build(regs, &owner_name, nullptr));
}
std::string store_registry_entry(const std::string& asset_id) { return reg::entry_json(*store_registry_snapshot_of(asset_id), asset_id); }
std::string store_registry_entry(const KilnAssetKey& key) {
    return store_registry_entry(reg::resource_id("game", key.type, key.guid, key.part, false));
}

// One owner's layer of one asset off (the Gate's empty override): its resource item of the key, and the blobs it registered for
// that asset (a retexture's pixels, an icon's); another owner's layers stay.
void store_remove_layer(KilnOwner owner, const KilnAssetKey& key, const std::string& asset_id) {
    Key k;
    std::memcpy(k.g, key.guid, 16);
    k.type = key.type;
    k.part = key.part;
    std::string why;
    const auto want = reg::parse_id(asset_id, &why);
    const std::string canon = want ? reg::canonical(*want) : std::string();
    StoreLock lock;
    drain_retired_locked();
    const size_t ni = g_items.size(), nb = g_blobs.size();
    if (!g_pinned.count(k))
        std::erase_if(g_items, [&](const ResItem& it) { return it.owner == owner && it.key == k; });
    std::erase_if(g_blobs, [&](const BlobItem& b) {
        if (b.owner != owner || b.ctx.for_asset.empty()) return false;
        const auto of = reg::parse_id(b.ctx.for_asset, &why);
        return of && reg::canonical(*of) == canon;
    });
    if (g_items.size() != ni) {
        reindex_locked();
        if (drop_lost_locked(&k)) reindex_locked();
        rebuild_resources_locked();
    }
    if (g_blobs.size() != nb) rebuild_content_locked(), catalog_changed(kChangeRemove);
    if (g_items.size() != ni || g_blobs.size() != nb) touch();
}

// {"id": "<mod>:<kind>/<name>", "kind": "vfx", "asset": "<asset id it is served as>", "mod": "<mod>", "label": "...",
//  "source": "kiln" | "file:<path>" | "code", "state": "registered" | "pending: ..."}: one reference of the owner; a second
// declaration of the same id by the same owner replaces it. KILN_ERR_INVALID_ARGUMENT: not such a document, or an id that is
// not a reference id.
KilnResult op_ref_declare(KilnOwner owner, KilnStr text) {
    if (!owner || (!text.ptr && text.len)) return KILN_ERR_INVALID_ARGUMENT;
    const nlohmann::json j = nlohmann::json::parse(std::string(text.ptr ? text.ptr : "", text.len), nullptr, false);
    if (!j.is_object() || !j.contains("id") || !j["id"].is_string()) return KILN_ERR_INVALID_ARGUMENT;
    auto str = [&](const char* k) { return j.contains(k) && j[k].is_string() ? j[k].get<std::string>() : std::string(); };
    std::string why;
    const auto id = reg::parse_id(str("id"), &why);
    if (!id || id->form != reg::Id::Ref) return KILN_ERR_INVALID_ARGUMENT;
    RefItem x{owner, reg::canonical(*id).substr(2), str("kind"), str("asset"), str("state"), str("mod"), str("label"), str("source"), 0};
    if (x.kind.empty()) x.kind = id->kind;
    if (!x.asset.empty() && !reg::parse_id(x.asset, &why)) return KILN_ERR_INVALID_ARGUMENT;
    x.gen = layer_generation(owner, x.mod, nullptr);  // before the store's lock
    StoreLock lock;
    drain_retired_locked();
    if (retired_locked(owner, "reference")) return KILN_ERR_REVOKED;
    x.sequence = ++g_next_ref;
    touch();
    for (RefItem& r : g_refs)
        if (r.owner == owner && r.id == x.id) {
            r = std::move(x);
            return KILN_OK;
        }
    g_refs.push_back(std::move(x));
    return KILN_OK;
}

KilnResult op_ref_remove(KilnOwner owner, KilnStr text) {
    if (!owner || (!text.ptr && text.len)) return KILN_ERR_INVALID_ARGUMENT;
    std::string why;
    const auto id = reg::parse_id(std::string(text.ptr ? text.ptr : "", text.len), &why);
    if (!id || id->form != reg::Id::Ref) return KILN_ERR_INVALID_ARGUMENT;
    const std::string want = reg::canonical(*id).substr(2);
    StoreLock lock;
    drain_retired_locked();
    const size_t n = g_refs.size();
    std::erase_if(g_refs, [&](const RefItem& r) { return r.owner == owner && r.id == want; });
    if (g_refs.size() != n) touch();
    return KILN_OK;
}

std::string store_status_json() {
    StoreLock lock;
    size_t new_res = 0, over_res = 0;
    for (auto& it : g_items) (it.flags & KILN_ASSET_PUT_OVERRIDE ? over_res : new_res)++;
    char b[384];
    std::snprintf(b, sizeof b, "\"resources\":%zu,\"resourcesNew\":%zu,\"resourcesOverride\":%zu,\"blobs\":%zu,\"icons\":%zu",
                  g_items.size(), new_res, over_res, g_blobs.size(), g_iconv.size());
    return std::string(b) + "," + catalog_status_json() + "," + carry_status_json();
}

void store_blob_for(KilnOwner owner, std::string_view mod, const KilnContentHash& hash) {
    HashK h;
    std::memcpy(&h, &hash, 16);
    StoreLock lock;
    for (size_t i = g_blobs.size(); i-- > 0;)  // asked right after its registration; an owner has a hash once
        if (g_blobs[i].owner == owner && g_blobs[i].hash == h) return void(g_blobs[i].for_mod.assign(mod));
}

// The copies Kiln keeps of what it serves, by kind and by mod. kiln.vfx's are effect files, everything else cooked files. A
// copy that two entries share counts once. A copy a later registration replaced is still allocated (the game may hold its
// pointer) and is not in this account.
std::string store_memory_json() {
    struct Copy {
        const uint8_t* bytes;
        size_t size;
        KilnOwner owner;
        std::string mod;  // "": the owner's
        bool effect;
    };
    std::vector<Copy> copies;
    {
        const std::lock_guard<std::mutex> lock(g_mu);  // not StoreLock: nothing changes, and a reader does no other thread's work
        copies.reserve(g_blobs.size() + g_items.size());
        for (const BlobItem& b : g_blobs)
            if (b.bytes && b.size) copies.push_back({b.bytes, b.size, b.owner, !b.for_mod.empty() ? b.for_mod : b.ctx.mod, !b.for_mod.empty()});
        for (const ResItem& it : g_items)
            if (it.bytes && it.size) copies.push_back({it.bytes, it.size, it.owner, !it.mod.empty() ? it.mod : it.ctx.mod, false});
    }
    // the rest without the lock: the owners' names are the Gate's, and the addresses are only compared
    struct Held {
        uint64_t cooked = 0, effects = 0;
    };
    std::map<std::string, Held> mods;
    uint64_t cooked = 0, effects = 0;
    std::unordered_set<const uint8_t*> seen;
    seen.reserve(copies.size());
    std::map<KilnOwner, std::pair<std::string, bool>> owners;  // the owner's mod ("": Kiln's own), and kiln.vfx's
    for (const Copy& c : copies) {
        if (!seen.insert(c.bytes).second) continue;
        auto at = owners.find(c.owner);
        if (at == owners.end()) {
            std::string label;
            std::string mod = owner_mod(c.owner, &label);
            at = owners.emplace(c.owner, std::make_pair(std::move(mod), label.rfind("kiln.vfx", 0) == 0)).first;
        }
        const bool effect = c.effect || at->second.second;
        (effect ? effects : cooked) += c.size;
        const std::string& mod = !c.mod.empty() ? c.mod : at->second.first;
        if (!mod.empty()) (effect ? mods[mod].effects : mods[mod].cooked) += c.size;
    }
    nlohmann::json list = nlohmann::json::array();
    for (const auto& [mod, held] : mods) list.push_back(nlohmann::json::array({mod, held.cooked, held.effects}));
    return nlohmann::json{{"cooked", cooked}, {"effects", effects}, {"mods", std::move(list)}}.dump(
        -1, ' ', false, nlohmann::json::error_handler_t::replace);
}

// The mods that registered a RenderModel whose debugName (a BlobString {i32 rel, u32 length} at offset 0, what the game's
// log calls the model) is `name`, ", " between them; "" when none did (a game model, Kiln's own, no such name).
std::string store_model_mods(std::string_view name) {
    if (name.empty()) return {};
    std::set<std::pair<KilnOwner, std::string>> found;  // whose, and the mod it names ("": the owner's)
    {
        const std::lock_guard<std::mutex> lock(g_mu);
        for (const ResItem& it : g_items) {
            if (it.key.type != kRenderModelType || it.skipped || !it.bytes || it.size < 8) continue;
            int32_t rel = 0;
            uint32_t length = 0;
            std::memcpy(&rel, it.bytes, 4);
            std::memcpy(&length, it.bytes + 4, 4);
            if (rel < 0 || length != name.size() || static_cast<size_t>(rel) > it.size || length > it.size - static_cast<size_t>(rel)) continue;
            if (std::memcmp(it.bytes + rel, name.data(), length) == 0) found.emplace(it.owner, !it.mod.empty() ? it.mod : it.ctx.mod);
        }
    }
    std::set<std::string> mods;
    for (const auto& [owner, named] : found)
        if (const std::string mod = !named.empty() ? named : owner_mod(owner, nullptr); !mod.empty()) mods.insert(mod);
    std::string out;
    for (const std::string& mod : mods) out += (out.empty() ? "" : ", ") + mod;
    return out;
}

}  // namespace ka
