// SPDX-License-Identifier: MIT
// gate: binder stations (storage.craftingStock's live back-end: kiln.internal.basestock takes the registry's values, step 2; it edits the game's per-frame base stock lists and the area deposit's view of them, writes no game data)
// gate: raw-function (non-function code-range reach and call-site anchors: stations/RebuildBaseStockReach, stations/AddToBaseStockReach, stations/BaseStockForPlayerReach, stations/AreaDepositStockCall, stations/AreaDepositStockEnd)
// kiln.stations' live crafting-stock overlay (0.2.0-dev.32.3, cstock-live step 1). The table is kiln.internal.basestock v1
// (basestock_internal.h), the logic without game memory basestock_logic.h (host test tests/basestock_test.cpp), the
// evidence out/research/rcstock/ANSWER.md and docs/re/stations.md section 16.1; sigdb feature stations.stock_overlay
// (server.d/stations.json, the same code on the client).
//
//  - Values: per template GUID, the effective crafting stock (set / clear, any thread, under g_mu).
//  - Each world's Pre (the server world's on the tick thread, a client world's on its thread): the values are planned against
//    that world's own component (the template info's component set, at the InventoryCraftingStock type index), giving its
//    add and remove sets (template infos); only a difference makes an entry. While its add set is not empty, the entities of
//    those templates are cached (one walk of the entity map) when a set changed and every 30 steps. The hooks go in the
//    first time a world has an entry, after kiln.hooks' code-state check of everything they rely on: RebuildBaseStock,
//    AddToBaseStock, BaseStockForPlayer and the area deposit's call. Code another module patched in the first two (Cross-Base
//    Storage) stands the overlay down: no hook, the capability row says why, no value applies. Code patched in the last two
//    (Unified Tweaks Live inside BaseStockForPlayer), the guard's sigdb feature off or its hook refused leaves removals only
//    (follow-up B, research 4.3): templates made crafting stock make no entry and the pass adds nothing without the guard.
//  - The post-hook on RebuildBaseStock (every frame, each world's frame thread): after the game's rebuild, basestock::run()
//    over that world's lists, guarded; the marks (each list's game count and total) go to the guard.
//  - The mid hook at the area deposit's base-stock call (stations/AreaDepositStockRet): the view {list A, count} at
//    rbp + stations/deposit.view is cut back to the game's entries of a list the pass added to (guard_count). It goes in
//    before the post-hook, so no add happens without it.
//  - A fault in the pass, or code patched later, switches the overlay off: the marks stay until that world's next rebuild
//    (the lists of this frame may still hold Kiln's entries), then go.
#include "basestock.h"

#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <map>
#include <mutex>
#include <string>
#include <vector>

#include "basestock_internal.h"
#include "basestock_logic.h"
#include "stations.h"
#include "entity_template.h"
#include "game_functions/items.g.h"
#include "game_functions/stations.g.h"
#include "game_functions/world.g.h"
#include "kiln_call_site.hpp"
#include "services/kiln_caps.h"
#include "services/kiln_hooks.h"
#include "../../core/src/hooks_protect_internal.h"
#include "sets.h"  // items_server_world
#include "xfer.h"

#include <iterator>

namespace kitems {
namespace {

namespace gf = kiln::gate::functions;
using namespace basestock;

thread_local bool t_bs_gf_faulted = false;

template <typename R>
bool gf_ok(const R& r) {
    if (r.status == KILN_GF_ERR_FAULTED) t_bs_gf_faulted = true;
    return r.ok();
}

const KilnHooksApi* hooks_v2_api(const KilnApi* api) {
    return api ? static_cast<const KilnHooksApi*>(api->service(KilnStr{KILN_HOOKS_SERVICE, sizeof KILN_HOOKS_SERVICE - 1}, 2)) : nullptr;
}

#define LOGI(...) items_log(KILN_LOG_INFO, __VA_ARGS__)
#define LOGW(...) items_log(KILN_LOG_WARN, __VA_ARGS__)
#define LOGE(...) items_log(KILN_LOG_ERROR, __VA_ARGS__)

constexpr const char* kCap = "stations.stock_overlay";
constexpr const char* kGuardCap = "stations.stock_overlay_guard";  // follow-up B: without it, removals only
constexpr const char* kReadsCap = "items.placed_deposit";  // since 1.0: a placed container's own area deposit setting
constexpr uint32_t kHashStock = 0xe41a0d1fu;      // keen::ecs::InventoryCraftingStock
constexpr uint32_t kHashTransform = 0x027ac564u;  // keen::ecs::CurrentTransform
constexpr uint64_t kTransformSize = 0x38;         // WorldTransform (docs/re/spawn.md): i64 pos[3], f32 rot[4], f32 scale[3], pad
// The code the overlay relies on: RebuildBaseStock's and AddToBaseStock's whole functions, BaseStockForPlayer's (Unified Tweaks
// Live hooks inside it, C 0x46fb65), their lengths read from the loaded image's own .pdata at resolve (function_extent), and
// the area deposit's call from its lea of the view (stations/AreaDepositStockCall) to the end of the pattern
// (stations/AreaDepositStockEnd), which must lie inside one function (range_in_function). The extents must cover the
// patterns' reach, the build's stations/<function>Reach symbols (since 0.2.0-dev.32.16).
constexpr uint64_t kRecheckEvery = 256;           // steps between code-state checks while the hooks are in

template <typename T>
T rd(const void* p, int64_t off) {
    T v;
    std::memcpy(&v, static_cast<const uint8_t*>(p) + off, sizeof v);
    return v;
}
template <typename T>
void wr(void* p, int64_t off, T v) {
    std::memcpy(static_cast<uint8_t*>(p) + off, &v, sizeof v);
}
KilnStr str(const char* s) { return KilnStr{s, std::strlen(s)}; }

struct AddOut {
    uint8_t error;
    uint8_t pad[3];
    uint32_t value;
};
struct PtrSize {
    void* ptr;
    uint64_t size;
};

// sigdb stations.stock_overlay (resolve)
struct Layout {
    uintptr_t rebuild = 0, add = 0, deposit_ret = 0, stock_fn = 0;
    uintptr_t rebuild_reach = 0, add_reach = 0, stock_reach = 0, deposit_call = 0, deposit_end = 0;  // range ends (sigdb)
    CallRange deposit;  // [AreaDepositStockCall, AreaDepositStockEnd) (resolve)
    uint32_t rebuild_size = 0, add_size = 0, stock_size = 0;  // from the loaded image's .pdata (resolve)
    int64_t bases_count = 0, stride = 0, items = 0, items_count = 0, view = 0, view_count = 0, tpl_components = 0,
            dyn_components = 0, entity_map = 0, entity_cap = 0, entity_records = 0, rec_id = 0, rec_template = 0, tmap = 0,
            tmap_cap = 0, tmap_values = 0, tpl_bits = 0, hmap_bits = 0, hmap_keys = 0, hmap_count = 0, world_storage = 0;
};
Layout L;
bool g_feat = false;  // resolved and checked (resolve)

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;

std::mutex g_mu;  // the values, the worlds, the status text; never held while hooks are installed
Values g_values;
PlacedValues g_placed, g_remote_placed;  // one placed container's own values: this process's server world's, a joined client's
std::atomic<bool> g_any_deposit{false};  // g_placed holds an area deposit value (the two reads and the quick deposit ask it)
Values g_remote{2 * kMaxListGuids};  // each remote list has its own cap; keep the entire bounded message
std::atomic<uint32_t> g_status{KILN_BASESTOCK_UNAVAILABLE};
std::string g_why = "not resolved";  // g_mu

std::mutex g_install_mu;
KilnHandle g_rebuild_sub = 0, g_deposit_sub = 0;  // released handles; unsubscribed explicitly in retire_unused_hooks (no static dtor)
std::atomic<bool> g_hooks_on{false};
std::atomic<bool> g_off{false};          // stood down (foreign code, an install refused, a fault): no value applies
std::atomic<bool> g_armed{false};        // a world has an overlay entry (the post-hook takes the lock)
std::atomic<bool> g_marks_any{false};    // a world's marks name a cut (the guard takes the lock)
std::atomic<bool> g_fault_report{false};  // the post-hook or the guard faulted: Pre lowers the row and logs once
std::atomic<unsigned long> g_fault_code{0};
std::atomic<uint64_t> g_cuts{0};         // area deposits whose view the guard cut
// follow-up B (research 4.3): the area deposit's guard apart from the pass. Without it (its sigdb feature, its code ranges, its
// code state, its hook) templates taken out still apply and templates made crafting stock are refused.
bool g_guard_feat = false;                // stations.stock_overlay_guard resolved and checked (resolve)
std::atomic<bool> g_guard_on{false};      // the guard's hook is in: the pass may add
std::atomic<bool> g_guard_off{false};     // the guard cannot go in (or faulted): no adds from the next rebuild on
std::atomic<uint32_t> g_guard_gen{0};     // raised when the guard goes off: the worlds plan again without adds
std::atomic<bool> g_guard_fault{false};   // the guard faulted: Pre says it once
std::atomic<bool> g_guard_said{false};    // guard_off's line and capability row, once
// Since 1.0: the area deposit's two reads of each container (what its kind says, the switch on it), answered for a placed
// container that has a value of its own. In only when such a value first comes, and never taken out: without a value both
// give the game's answer.
bool g_reads_feat = false;               // items.placed_deposit resolved (resolve)
std::atomic<bool> g_reads_on{false};
std::atomic<bool> g_reads_failed{false};
int64_t g_record_id = 0;                 // spawn/record.id

// One world of this process: the server world [0], a client world [1].
struct World {
    const char* label = "";
    uintptr_t world = 0, storage = 0;  // storage = world + world.storage: RebuildBaseStock's second argument
    uint64_t version = UINT64_MAX;     // the values' version its sets come from
    uint32_t guard_gen = 0;            // g_guard_gen its sets were planned with
    Sets sets;
    std::vector<uint32_t> cache;       // entities of `add` templates, sorted
    uint64_t steps = 0, cache_step = 0, checked_step = 0;
    bool dirty = true;
    Mark marks[kMaxBases];
    uint32_t nmarks = 0;
    bool noted_limit = false, noted_full = false, noted_long = false, noted_cache = false, noted_first = false, noted_plan = false;
};
World g_worlds[2];  // g_mu

void set_status(uint32_t s, const std::string& why) {
    {
        std::lock_guard lock(g_mu);
        g_why = why;
    }
    g_status.store(s);
}

void lower(uint32_t reason, const char* why, const char* cap = kCap) {
    const auto* caps = static_cast<const KilnCapsApi*>(g_api ? g_api->service(str(KILN_CAPS_SERVICE), KILN_CAPS_VERSION) : nullptr);
    if (caps && caps->report) caps->report(g_owner, str(cap), KILN_CAP_UNAVAILABLE, reason, str(why));
}
// The guard cannot go in: removals only from now on (not with g_mu held). Its hook, if in, stays: it keeps cutting the views
// of this frame's lists until each world's next rebuild, which adds nothing.
void guard_off(const std::string& why, uint32_t reason = KILN_CAP_REASON_FAULTED) {
    g_guard_off.store(true);
    g_guard_gen.fetch_add(1);
    if (g_guard_said.exchange(true)) return;
    if (!g_off.load())
        set_status(KILN_BASESTOCK_REMOVALS_ONLY, "the area deposit's guard cannot go in (" + why +
                                                     "): templates made crafting stock are refused, templates taken out apply");
    LOGW("stations: the live crafting-stock overlay's area deposit guard cannot go in: %s. Templates taken out of crafting stock "
         "still apply; templates made crafting stock after the start are refused until a restart", why.c_str());
    lower(reason, "the area deposit's guard of the live crafting-stock overlay cannot go in (see kiln.log): removals only", kGuardCap);
}

// any world's marks naming a cut (g_mu held)
void marks_changed() {
    bool any = false;
    for (const World& w : g_worlds)
        for (uint32_t i = 0; i < w.nmarks && !any; ++i) any = w.marks[i].total > w.marks[i].game;
    g_marks_any.store(any, std::memory_order_release);
}
void armed_changed() {
    bool any = false;
    for (const World& w : g_worlds) any = any || !w.sets.empty();
    g_armed.store(any && !g_off.load(), std::memory_order_release);
}

// ---- game reads (guarded) ----
template <class F>
bool guarded(F* job, void (*fn)(F*), unsigned long* code) {
    const bool prev = t_bs_gf_faulted;
    t_bs_gf_faulted = false;
    bool seh_ok = false;
    __try {
        fn(job);
        seh_ok = true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        seh_ok = false;
    }
    const bool gf_fault = t_bs_gf_faulted;
    t_bs_gf_faulted = prev;
    if (seh_ok && gf_fault) {
        if (code) *code = 0xE0474601ul;
        return false;
    }
    return seh_ok;
}

// The entity's template info through the storage's entity map (0: none, gone, or the record disagrees).
uintptr_t entity_template(uintptr_t storage, uint32_t id) {
    return entity_template_info({L.entity_map, L.entity_cap, L.entity_records, L.rec_id, L.rec_template, L.hmap_bits, L.hmap_keys,
                                 L.hmap_count}, storage, id);
}

// plan(): the values against one world's own component
struct PlanJob {
    uintptr_t storage;
    const std::vector<std::pair<Guid, int8_t>>* values;
    bool adds;  // the area deposit's guard can go in: a template made crafting stock makes an entry
    Sets out;
    const char* why;
    bool ok;
};
void plan_impl(PlanJob* j) {
    const auto* reg = rd<uint8_t*>(reinterpret_cast<const void*>(j->storage), 0);
    if (!reg) return void(j->why = "the world has no ECS registry yet");
    const uint32_t h = kHashStock;
    const auto r1 = gf::items::componentMapFind::call(g_owner, const_cast<uint8_t*>(reg) + L.tpl_components, &h);
    if (!gf_ok(r1)) return void(j->why = "component map lookup is unavailable");
    const auto* ix = static_cast<const uint16_t*>(r1.value);
    if (!ix) {
        const auto r2 = gf::items::componentMapFind::call(g_owner, const_cast<uint8_t*>(reg) + L.dyn_components, &h);  // as the game's collector does
        if (!gf_ok(r2)) return void(j->why = "component map lookup is unavailable");
        ix = static_cast<const uint16_t*>(r2.value);
    }
    if (!ix || *ix >= kComponentBits) return void(j->why = "InventoryCraftingStock is not a component type of this world");
    const uint32_t index = *ix;
    const uint64_t cap = rd<uint64_t>(reg, L.tmap_cap);
    const auto* bits = rd<const uint64_t*>(reg + L.tmap, L.hmap_bits);
    const auto* vals = rd<const uint8_t* const*>(reg, L.tmap_values);
    if (cap == 0 || (cap & (cap - 1)) != 0 || cap > (1ull << 22) || !bits || !vals)
        return void(j->why = "the world's template map could not be read");
    std::map<Guid, const uint8_t*> wanted;
    for (const auto& [g, v] : *j->values) wanted.emplace(g, nullptr);
    for (uint64_t i = 0; i < cap; ++i) {
        if (!((bits[i >> 6] >> (i & 63)) & 1)) continue;
        const uint8_t* info = vals[i];
        if (!info) continue;
        Guid g;
        std::memcpy(g.b, info, 16);  // a template info starts with its GUID
        const auto it = wanted.find(g);
        if (it != wanted.end()) it->second = info;
    }
    j->out = plan(*j->values, [&](const Guid& g) {
        const auto it = wanted.find(g);
        if (it == wanted.end() || !it->second) return Facts{};
        const uint64_t word = rd<uint64_t>(it->second, L.tpl_bits + (index >> 6) * 8);
        return Facts{true, reinterpret_cast<uintptr_t>(it->second), ((word >> (index & 63)) & 1) != 0};
    }, j->adds);
    j->ok = true;
}

// the entities of `add` templates: one walk of the storage's entity map
struct CacheJob {
    uintptr_t storage;
    const Sets* sets;
    std::vector<uint32_t> out;
    bool ok, capped;
};
void cache_impl(CacheJob* j) {
    const auto* s = reinterpret_cast<const uint8_t*>(j->storage);
    const uint8_t* map = s + L.entity_map;
    const uint64_t cap = rd<uint64_t>(s, L.entity_cap);
    const auto* bits = rd<const uint64_t*>(map, L.hmap_bits);
    const auto* keys = rd<const uint32_t*>(map, L.hmap_keys);
    const auto* recs = rd<const uint8_t* const*>(s, L.entity_records);
    if (cap == 0 || (cap & (cap - 1)) != 0 || cap > (1ull << 26) || !bits || !keys || !recs) return;
    for (uint64_t w = 0; w < (cap + 63) / 64; ++w) {
        uint64_t word = bits[w];
        while (word) {
            const uint64_t k = w * 64 + static_cast<uint64_t>(__builtin_ctzll(word));
            word &= word - 1;
            const uint32_t id = keys[k];
            const uint8_t* rec = recs[k];
            if (!id || !rec || rd<uint32_t>(rec, L.rec_id) != id || !j->sets->adds(rd<uintptr_t>(rec, L.rec_template))) continue;
            if (j->out.size() >= kMaxCached) {
                j->capped = true;
                break;
            }
            j->out.push_back(id);
        }
    }
    std::sort(j->out.begin(), j->out.end());
    j->out.erase(std::unique(j->out.begin(), j->out.end()), j->out.end());
    j->ok = true;
}

// ---- the post-hook's pass ----
struct GameEnv {
    uint8_t* sys;
    uintptr_t storage, world;
    uint64_t game[kMaxBases];
    bool known[kMaxBases];
    uint32_t bases() {
        const uint32_t n = rd<uint32_t>(sys, L.bases_count);
        return n <= kMaxBases ? n : 0;
    }
    bool list(uint32_t i, uint32_t** ids, uint64_t* n) {
        const int64_t off = static_cast<int64_t>(i) * L.stride;
        *ids = rd<uint32_t*>(sys, L.items + off);
        *n = rd<uint64_t>(sys, L.items_count + off);
        return true;
    }
    void set_count(uint32_t i, uint64_t n) { wr<uint64_t>(sys, L.items_count + static_cast<int64_t>(i) * L.stride, n); }
    void game_count(uint32_t i, uint64_t n) {
        game[i] = n;
        known[i] = true;
    }
    uintptr_t template_of(uint32_t id) { return entity_template(storage, id); }
    bool record(uint32_t id, uint8_t* rec) {
        PtrSize ps{};
        if (!gf_ok(gf::world::getComponent::call(g_owner, &ps, reinterpret_cast<void*>(world), kHashTransform, id))) return false;
        if (!ps.ptr || ps.size < kTransformSize) return false;
        std::memset(rec, 0, kRecordSize);
        std::memcpy(rec, &id, 4);
        std::memcpy(rec + 8, ps.ptr, kTransformSize);
        return true;
    }
    uint8_t add(const uint8_t* rec) {
        AddOut out{0xff, {}, 0};
        const auto cr = gf::stations::addToBaseStock::call(g_owner, &out, sys, rec, uint8_t(0));
        if (!gf_ok(cr)) return 0xff;
        const auto* r = static_cast<const AddOut*>(cr.value);
        return r ? r->error : out.error;
    }
};
struct PassJob {
    GameEnv env;
    const Sets* sets;
    const std::vector<uint32_t>* cache;
    Mark marks[kMaxBases];
    uint32_t nmarks;
    Pass pass;
    bool adds;      // the guard is in
    bool deposits;  // the area deposit's two reads are answered for placed containers
};
void pass_impl(PassJob* j) { j->pass = run(j->env, *j->sets, *j->cache, j->marks, &j->nmarks, j->adds, j->deposits); }
// After a fault in the pass: each list as it stands, with the game's count where the pass knew it (else 0: the area deposit
// sees none of that base's entries in this frame).
void fault_marks_impl(PassJob* j) {
    const uint32_t nb = j->env.bases();
    j->nmarks = 0;
    for (uint32_t i = 0; i < nb; ++i) {
        uint32_t* ids = nullptr;
        uint64_t n = 0;
        j->env.list(i, &ids, &n);
        j->marks[i] = Mark{reinterpret_cast<uint64_t>(ids), j->env.known[i] ? std::min(j->env.game[i], n) : 0, n};
    }
    j->nmarks = nb;
}

void overlay(void* sys, void* storage) {
    std::lock_guard lock(g_mu);
    World* w = nullptr;
    for (World& x : g_worlds)
        if (x.storage && x.storage == reinterpret_cast<uintptr_t>(storage)) w = &x;
    if (!w) return;  // not a world Kiln steps (or not yet): its lists stay the game's
    if (g_off.load() || w->sets.empty()) {
        // this frame's lists are the game's alone: no cut any more
        if (w->nmarks) {
            w->nmarks = 0;
            marks_changed();
        }
        return;
    }
    PassJob j{};
    j.env.sys = static_cast<uint8_t*>(sys);
    j.env.storage = w->storage;
    j.env.world = w->world;
    j.sets = &w->sets;
    j.cache = &w->cache;
    j.adds = g_guard_on.load() && !g_guard_off.load();
    j.deposits = g_reads_on.load();
    unsigned long code = 0;
    if (!guarded(&j, &pass_impl, &code)) {
        unsigned long code2 = 0;
        if (!guarded(&j, &fault_marks_impl, &code2)) {
            // the lists cannot be read any more: the guard hides every entry of this world's bases in this frame
            for (uint32_t i = 0; i < j.nmarks && i < kMaxBases; ++i) j.marks[i].game = 0;
        }
        std::memcpy(w->marks, j.marks, sizeof w->marks);
        w->nmarks = j.nmarks;
        marks_changed();
        g_off.store(true);
        g_armed.store(false);
        g_fault_code.store(code);
        g_fault_report.store(true);
        return;
    }
    std::memcpy(w->marks, j.marks, sizeof w->marks);
    w->nmarks = j.nmarks;
    marks_changed();
    const Pass& p = j.pass;
    if (!w->noted_first && (p.added || p.removed)) {
        w->noted_first = true;
        LOGI("stations: crafting stock overlay applied in the %s: %u container(s) added to the bases' crafting stock, %u taken "
             "out (each frame after the game's rebuild; an added container takes no area deposits unless it was given them)",
             w->label, p.added, p.removed);
    }
    if (p.limited && !w->noted_limit) {
        w->noted_limit = true;
        LOGW("stations: crafting stock overlay (%s): %u container(s) the overlay would add are left out: a base's crafting "
             "stock list would pass 4096 entries (Kiln's craft payment leaves a longer list to the game)", w->label, p.limited);
    }
    if (p.full && !w->noted_full) {
        w->noted_full = true;
        LOGW("stations: crafting stock overlay (%s): a base's crafting stock list could not grow: containers after it are left out",
             w->label);
    }
    if (p.long_list && !w->noted_long) {
        w->noted_long = true;
        LOGW("stations: crafting stock overlay (%s): the game lists more than 4096 containers in a base: the overlay adds none "
             "there", w->label);
    }
}

// A stopped feature must leave no active hook links. Keep the guard (and the rebuild that clears its marks) until every
// world's unsafe tail has gone through the game's next rebuild, or that world stopped. Unsubscribe outside g_install_mu
// so it is safe when called from the rebuild after-hook itself.
void retire_unused_hooks() {
    if ((!g_off.load() && !g_guard_off.load()) || g_marks_any.load(std::memory_order_acquire)) return;
    KilnHandle drop_rebuild = 0, drop_deposit = 0;
    {
        std::lock_guard il(g_install_mu);
        if (g_marks_any.load(std::memory_order_acquire)) return;
        if (g_off.load()) {
            drop_rebuild = g_rebuild_sub;
            g_rebuild_sub = 0;
            g_hooks_on.store(false);
        }
        if (g_off.load() || g_guard_off.load()) {
            drop_deposit = g_deposit_sub;
            g_deposit_sub = 0;
            g_guard_on.store(false);
        }
    }
    if (const auto* f = gf::bound(); f && f->unsubscribe) {
        if (drop_rebuild) f->unsubscribe(drop_rebuild);
        if (drop_deposit) f->unsubscribe(drop_deposit);
    }
}
void on_rebuild_after(gf::stations::rebuildBaseStock::AfterEvent& ev) {
    if (g_armed.load(std::memory_order_acquire) || g_marks_any.load(std::memory_order_acquire)) overlay(ev.sys, ev.storage);
    retire_unused_hooks();
}

// ---- the area deposit's guard ----
struct ViewJob {
    uint8_t* view;
    uint64_t ptr, count;
};
void view_read_impl(ViewJob* j) {
    j->ptr = rd<uint64_t>(j->view, 0);
    j->count = rd<uint64_t>(j->view, L.view_count - L.view);
}
void view_write_impl(ViewJob* j) { wr<uint64_t>(j->view, L.view_count - L.view, j->count); }
void on_deposit(const gf::items::areaDeposit::tap_areaDepositStockRet::Event& ev) {
    if (!g_marks_any.load(std::memory_order_acquire)) return;
    ViewJob v{static_cast<uint8_t*>(ev.frameBase) + static_cast<ptrdiff_t>(L.view), 0, 0};
    unsigned long code = 0;
    if (!guarded(&v, &view_read_impl, &code)) {
        g_guard_off.store(true);  // no more adds from the next rebuild on; removals go on (Pre says it)
        g_guard_gen.fetch_add(1);
        g_fault_code.store(code);
        g_guard_fault.store(true);
        return;
    }
    uint64_t cut = v.count;
    {
        std::lock_guard lock(g_mu);
        for (const World& w : g_worlds) {
            const uint64_t c = guard_count(v.ptr, v.count, w.marks, w.nmarks);
            if (c < cut) cut = c;
        }
    }
    if (cut >= v.count) return;
    v.count = cut;
    if (!guarded(&v, &view_write_impl, &code)) {
        g_guard_off.store(true);
        g_guard_gen.fetch_add(1);
        g_fault_code.store(code);
        g_guard_fault.store(true);
        return;
    }
    g_cuts.fetch_add(1, std::memory_order_relaxed);
}

// ---- the area deposit's two reads of a container, for one that has its own value ----
using KindStock = void* (*)(void*, void*);
using OwnSwitch = void* (*)(void*, void*, void*);
std::atomic<KindStock> g_kind_next{};
std::atomic<OwnSwitch> g_switch_next{};
// kiln-game-value: kept: InventoryCraftingStock {u8 takes deposits}, DynamicInventoryCraftingStock {u8 set, u8 on} (stations.md 16)
alignas(8) uint8_t g_yes[8] = {1}, g_no[8] = {0}, g_unset[8] = {0, 0};

int32_t own_deposit(const void* record) {
    if (!record || !g_any_deposit.load(std::memory_order_acquire)) return -1;
    const uint32_t entity = rd<uint32_t>(record, g_record_id);  // the game has just looked this record up
    return basestock_placed_deposit(entity);
}
// What the container's kind says. The game reads the answer without a null check: a kind without the part says no here.
void* kind_stock(void* record, void* accessor) {
    __try {
        auto next = g_kind_next.load();
        if (!next) return g_no;
        void* said = next(record, accessor);
        const int32_t own = own_deposit(record);
        if (own >= 0) return own ? g_yes : g_no;
        return said && *static_cast<const uint8_t*>(said) ? g_yes : g_no;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return g_no;
    }
}
// The switch players have on the container counts as it stands; a container without one has none set.
void* own_switch(void* out, void* record, void* accessor) {
    // The game follows both pointers without checking. A missing component is normal. A failed read must never
    // turn a player's explicit "off" into the template default.
    static uint8_t disabled[2] = {1, 0};
    static thread_local PtrSize fallback{disabled, 2};
    __try {
        auto next = g_switch_next.load();
        auto* answer = next ? static_cast<PtrSize*>(next(out, record, accessor)) : nullptr;
        if (!answer) return &fallback;
        if (!answer->ptr) *answer = {g_unset, 2};
        if (answer->size < 2) return &fallback;
        const auto* bytes = static_cast<const volatile uint8_t*>(answer->ptr);
        (void)bytes[0];
        (void)bytes[1];
        return answer;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return &fallback;
    }
}
template <class Site, class Fn>
bool wrap(const char* name, Fn fn, std::atomic<Fn>& next) {
    KilnHookOrder order{};
    order.size = sizeof order;
    order.label = str(name);
    KilnHandle handle = 0;
    static_assert(sizeof next == sizeof(void*));
    return Site::wrap(g_owner, &order, reinterpret_cast<void*>(fn), reinterpret_cast<void**>(&next), &handle) == KILN_OK;
}
// Both or neither: the switch first, so the kind's answer never lets a container without one through to the game's own read.
bool install_reads() {
    if (g_reads_on.load()) return true;
    if (!g_reads_feat || g_reads_failed.load()) return false;
    namespace area = gf::items::areaDeposit;
    std::lock_guard il(g_install_mu);
    if (g_reads_on.load()) return true;
    if (g_reads_failed.load()) return false;
    if (!wrap<area::call_ownSwitch>("stations/PlacedDepositSwitch", &own_switch, g_switch_next) ||
        !wrap<area::call_kindStock>("stations/PlacedDepositKind", &kind_stock, g_kind_next)) {
        g_reads_failed.store(true);
        LOGW("stations: the area deposit's reads could not be hooked: a placed container's own area deposit setting does nothing "
             "until a restart");
        lower(KILN_CAP_REASON_FAULTED, "the area deposit's reads could not be hooked (see kiln.log)", kReadsCap);
        return false;
    }
    g_reads_on.store(true);
    return true;
}

// ---- the loaded image's .pdata (function_extent, range_in_function) ----
bool copy_guarded(void* dst, const void* src, size_t n) {
    __try {
        std::memcpy(dst, src, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
struct LoadedImage {
    const uint8_t* base = nullptr;
    uint32_t image_size = 0, table = 0, n = 0;
    uint32_t count() const { return n; }
    bool read(uint32_t rva, void* out, size_t len) const {
        return base && rva < image_size && len <= image_size - rva && copy_guarded(out, base + rva, len);
    }
    bool entry(uint32_t i, RuntimeFunction* out) const { return i < n && read(table + i * sizeof *out, out, sizeof *out); }
    // the game's exe: its headers, then the exception directory (the RUNTIME_FUNCTION table)
    bool open() {
        base = reinterpret_cast<const uint8_t*>(GetModuleHandleW(nullptr));
        IMAGE_DOS_HEADER dos{};
        IMAGE_NT_HEADERS64 nt{};
        if (!base || !copy_guarded(&dos, base, sizeof dos) || dos.e_magic != IMAGE_DOS_SIGNATURE ||
            !copy_guarded(&nt, base + dos.e_lfanew, sizeof nt) || nt.Signature != IMAGE_NT_SIGNATURE ||
            nt.OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC ||
            nt.OptionalHeader.NumberOfRvaAndSizes <= IMAGE_DIRECTORY_ENTRY_EXCEPTION)
            return false;
        image_size = nt.OptionalHeader.SizeOfImage;
        const IMAGE_DATA_DIRECTORY d = nt.OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_EXCEPTION];
        if (!d.VirtualAddress || d.Size < sizeof(RuntimeFunction) || d.VirtualAddress >= image_size || d.Size > image_size - d.VirtualAddress)
            return false;
        table = d.VirtualAddress;
        n = d.Size / sizeof(RuntimeFunction);
        return true;
    }
};
// The pass's two functions' lengths (core: a failure stands down) and the guard's (BaseStockForPlayer and the deposit range: a
// failure leaves removals only), from the loaded image. why / guard_why say which and what.
bool read_extents(std::string* why, std::string* guard_why) {
    LoadedImage img;
    if (!img.open()) {
        *why = "the game's exe has no readable .pdata (exception directory)";
        return false;
    }
    const auto base = reinterpret_cast<uintptr_t>(img.base);
    const auto rva = [&](uintptr_t a) { return a > base && a - base < img.image_size ? static_cast<uint32_t>(a - base) : 0u; };
    struct Fn {
        const char* name;
        uintptr_t at;
        uintptr_t end;  // the build's reach symbol
        uint32_t* out;
        bool guard;
    } const fns[3] = {{"RebuildBaseStock", L.rebuild, L.rebuild_reach, &L.rebuild_size, false},
                      {"AddToBaseStock", L.add, L.add_reach, &L.add_size, false},
                      {"BaseStockForPlayer", L.stock_fn, L.stock_reach, &L.stock_size, true}};
    for (const Fn& f : fns) {
        if (f.guard && !g_guard_feat) continue;
        uint32_t reach = 0;
        const Extent e = !pattern_reach(f.at, f.end, &reach) ? Extent{false, 0, "its sigdb reach is not after its start"}
                         : rva(f.at) ? function_extent(img, rva(f.at), reach) : Extent{false, 0, "not in the game's exe"};
        if (!e.ok) {
            char b[256];
            std::snprintf(b, sizeof b, "%s: %s (%u bytes, the pattern reaches %u)", f.name, e.why ? e.why : "?", e.size, reach);
            if (!f.guard) {
                *why = b;
                return false;
            }
            *guard_why = b;
            continue;
        }
        *f.out = e.size;
    }
    if (g_guard_feat && guard_why->empty()) {
        const uint32_t lo = rva(L.deposit.at);
        if (!lo || !L.deposit.size || !range_in_function(img, lo, lo + static_cast<uint32_t>(L.deposit.size)))
            *guard_why = "the area deposit's base-stock call does not lie inside one function (.pdata)";
    }
    return true;
}

// ---- stand-down and installation ----
std::string code_note(const Dep& d, uintptr_t at, size_t size) {
    char detail[384] = "";
    if (d.rc == KILN_OK && d.state == KILN_CODE_FOREIGN && g_api) {
        const auto* hi = static_cast<const KilnHooksInternalApi*>(g_api->service(str(KILN_HOOKS_INTERNAL_SERVICE), KILN_HOOKS_INTERNAL_VERSION));
        if (hi && hi->header.size >= offsetof(KilnHooksInternalApi, describe_code_conflict) + sizeof(hi->describe_code_conflict) &&
            hi->describe_code_conflict)
            hi->describe_code_conflict(at, size, detail, sizeof detail);
    }
    const char* state = d.rc != KILN_OK ? "unreadable" : d.state == KILN_CODE_FOREIGN ? "patched by another module" : "unknown";
    char b[640];
    std::snprintf(b, sizeof b, "%s is %s%s%s", d.name, state, detail[0] ? ": " : "", detail);
    return b;
}
// The code states of what the pass relies on (RebuildBaseStock, AddToBaseStock) and, while the guard can still go in, of what
// the guard relies on (BaseStockForPlayer, the deposit's call): code_verdict's answer, with the refused one's note.
CodeVerdict code_check(std::string* note) {
    const auto* h = hooks_v2_api(g_api);
    if (!h || h->header.size < offsetof(KilnHooksApi, code_state) + sizeof(h->code_state) || !h->code_state) {
        *note = "kiln.hooks' code-state check is not here";
        return {Verdict::StandDown, 0};
    }
    struct Range {
        const char* name;
        uintptr_t at;
        size_t size;
        bool guard;
    } const all[4] = {{"RebuildBaseStock", L.rebuild, L.rebuild_size, false},
                      {"AddToBaseStock", L.add, L.add_size, false},
                      {"BaseStockForPlayer", L.stock_fn, L.stock_size, true},
                      {"the area deposit's base-stock call", L.deposit.at, L.deposit.size, true}};
    const bool guard = g_guard_feat && !g_guard_off.load();
    Range ranges[4];
    Dep deps[4];
    uint32_t n = 0;
    for (const Range& r : all) {
        if (r.guard && !guard) continue;
        uint32_t state = KILN_CODE_UNKNOWN;
        uint64_t generation = 0;
        const KilnResult rc = r.at && r.size ? h->code_state(r.at, r.size, &state, &generation) : KILN_ERR_INVALID_ARGUMENT;
        ranges[n] = r;
        deps[n++] = Dep{r.name, state, rc, r.guard};
    }
    const CodeVerdict v = code_verdict(deps, n);
    if (v.first >= 0) *note = code_note(deps[v.first], ranges[v.first].at, ranges[v.first].size);
    return v;
}
void stand_down(const std::string& why, const char* row, uint32_t reason = KILN_CAP_REASON_FAULTED) {
    g_off.store(true);
    {
        std::lock_guard lock(g_mu);
        armed_changed();
    }
    set_status(KILN_BASESTOCK_STOOD_DOWN, why);
    LOGW("stations: the live crafting-stock overlay stands down: %s. storage.craftingStock values set after the start do not "
         "apply until a restart (start-time values still do)", why.c_str());
    lower(reason, row);
}
bool install() {
    std::lock_guard il(g_install_mu);
    if (g_hooks_on.load() || g_off.load()) return g_hooks_on.load();
    std::string note;
    const CodeVerdict v = code_check(&note);
    if (v.verdict == Verdict::StandDown) {
        stand_down(note, "another module patched the code the live crafting-stock overlay needs (see kiln.log)");
        return false;
    }
    if (v.verdict == Verdict::RemovalsOnly) guard_off(note);
    // the guard first: no container is added before the area deposit's view can be cut back
    gf::Subscription sub_deposit;
    if (g_guard_feat && !g_guard_off.load()) {
        sub_deposit = gf::items::areaDeposit::tap_areaDepositStockRet::observe(g_owner, &on_deposit, 0, 0, "stations/AreaDepositStockRet");
        if (sub_deposit.ok())
            g_guard_on.store(true);
        else
            guard_off("stations/AreaDepositStockRet could not be hooked");
    }
    auto sub_rebuild = gf::stations::rebuildBaseStock::after(g_owner, &on_rebuild_after, 0, 0, "stations/RebuildBaseStock");
    if (!sub_rebuild.ok()) {
        g_guard_on.store(false);
        stand_down("stations/RebuildBaseStock could not be hooked",
                   "the live crafting-stock overlay's hook could not be installed (see kiln.log)");
        return false;
    }
    g_deposit_sub = sub_deposit.release();
    g_rebuild_sub = sub_rebuild.release();
    g_hooks_on.store(true);
    if (g_guard_on.load() && !g_guard_off.load()) {
        set_status(KILN_BASESTOCK_ACTIVE, "the hooks are in (RebuildBaseStock post-hook, the area deposit's guard)");
        LOGI("stations: the live crafting-stock overlay is on: a post-hook on RebuildBaseStock edits the bases' crafting stock lists "
             "after the game's rebuild, and the area deposit's view is cut back to the game's own entries");
    } else {
        LOGI("stations: the live crafting-stock overlay is on for templates taken out of crafting stock only (a post-hook on "
             "RebuildBaseStock; the area deposit's guard cannot go in)");
    }
    return true;
}

void fault_pre() {
    if (g_guard_fault.exchange(false)) {
        char b[96];
        std::snprintf(b, sizeof b, "the area deposit's guard faulted (0x%08lx)", g_fault_code.load());
        guard_off(b);  // the hook already stopped the adds; this says it
    }
    if (!g_fault_report.exchange(false)) return;
    const unsigned long code = g_fault_code.load();
    set_status(KILN_BASESTOCK_STOOD_DOWN, "the overlay faulted (see kiln.log)");
    LOGE("stations: the live crafting-stock overlay faulted (0x%08lx): it is off until a restart; the bases' crafting stock "
         "lists are the game's from the next frame", code);
    lower(KILN_CAP_REASON_FAULTED, "the live crafting-stock overlay faulted (see kiln.log)");
}

// Each world's Pre, on that world's thread.
void world_pre(int kind, uintptr_t world) {
    fault_pre();
    retire_unused_hooks();
    if (!g_feat || g_off.load()) return;
    bool want_hooks = false;
    {
        std::lock_guard lock(g_mu);
        World& w = g_worlds[kind];
        if (world != w.world) {
            const char* label = w.label;
            w = World{};
            w.label = label;
            w.world = world;
            w.storage = world ? world + static_cast<uintptr_t>(L.world_storage) : 0;
            marks_changed();
            armed_changed();
        }
        if (!world) return;
        ++w.steps;
        // step 3: a joined Kiln client's world (no server world in this process) follows the server's lists; the server world,
        // and a hosting player's own client world, the values of this process (in process: nothing is sent to itself)
        const bool remote = kind == 1 && !items_server_world();
        const Values& src = remote ? g_remote : g_values;
        if (kind == 0) g_placed.prune(stations_incarnation);
        const PlacedValues& own = remote ? g_remote_placed : g_placed;
        const uint64_t v = (src.version() + own.version()) * 2 + (remote ? 1 : 0);  // both only ever rise
        const uint32_t gen = g_guard_gen.load();
        if (v != w.version || gen != w.guard_gen) {
            const auto values = src.list();
            PlanJob j{w.storage, &values, !g_guard_off.load(), {}, nullptr, false};
            unsigned long code = 0;
            const bool read = values.empty() || guarded(&j, &plan_impl, &code);
            if (!values.empty() && (!read || !j.ok)) {
                // not this world's registry yet (or a fault): planned again at the next step, said once
                if (!w.noted_plan) {
                    w.noted_plan = true;
                    if (!read)
                        LOGW("stations: crafting stock overlay (%s): the world's templates could not be read (0x%08lx): tried again "
                             "each step", w.label, code);
                    else
                        LOGW("stations: crafting stock overlay (%s): %s: tried again each step", w.label, j.why ? j.why : "not read");
                }
                return;
            }
            const bool was = !w.sets.empty();
            w.sets = std::move(j.out);
            plan_placed(own.all(), !g_guard_off.load(), &w.sets);
            w.version = v;
            w.guard_gen = gen;
            w.dirty = true;
            armed_changed();
            if (!w.sets.add_entities.empty() || !w.sets.remove_entities.empty())
                LOGI("stations: crafting stock overlay (%s): %zu placed container(s) made crafting stock (%zu take area deposits), "
                     "%zu taken out", w.label, w.sets.add_entities.size(), w.sets.deposit_entities.size(), w.sets.remove_entities.size());
            if (!w.sets.add.empty() || !w.sets.remove.empty() || was || w.sets.refused)
                LOGI("stations: crafting stock overlay (%s): %zu template(s) made crafting stock, %zu taken out (%u value(s) equal "
                     "to the world's own, %u template(s) not in this world, %u made crafting stock refused: the area deposit's "
                     "guard cannot go in)",
                     w.label, w.sets.add.size(), w.sets.remove.size(), w.sets.unchanged, w.sets.unknown, w.sets.refused);
        }
        if (w.sets.empty()) {
            w.cache.clear();
            return;
        }
        want_hooks = !g_hooks_on.load();
    }
    if (want_hooks && !install()) return;
    bool recheck = false, cache = false;
    Sets sets;  // the add set the cache is made for (walked without the lock)
    uint64_t version = 0;
    uintptr_t storage = 0;
    {
        std::lock_guard lock(g_mu);
        World& w = g_worlds[kind];
        if (w.world != world || w.sets.empty()) return;
        if (g_hooks_on.load() && w.steps - w.checked_step >= kRecheckEvery) {
            w.checked_step = w.steps;
            recheck = true;
        }
        if (w.sets.add.empty()) {
            w.cache = w.sets.add_entities;
        } else if (cache_due(w.steps, w.cache_step, w.dirty)) {
            cache = true;
            sets.add = w.sets.add;
            version = w.version;
            storage = w.storage;
        }
    }
    if (recheck) {
        std::string note;
        const CodeVerdict verdict = code_check(&note);
        if (verdict.verdict == Verdict::RemovalsOnly) guard_off(note + " (patched after the hooks went in)");
        if (verdict.verdict == Verdict::StandDown) {
            {
                // this frame's lists may hold Kiln's entries: the marks stay until each world's next rebuild
                std::lock_guard lock(g_mu);
                g_off.store(true);
                armed_changed();
            }
            set_status(KILN_BASESTOCK_STOOD_DOWN, note);
            LOGW("stations: the live crafting-stock overlay stands down: %s (patched after its hooks went in)", note.c_str());
            lower(KILN_CAP_REASON_FAULTED, "another module patched the code the live crafting-stock overlay needs (see kiln.log)");
            return;
        }
    }
    if (!cache) return;
    CacheJob c{storage, &sets, {}, false, false};
    unsigned long code = 0;
    const bool read = guarded(&c, &cache_impl, &code) && c.ok;
    std::lock_guard lock(g_mu);
    World& w = g_worlds[kind];
    if (w.world != world || w.version != version) return;  // the world or its sets changed meanwhile: the next step
    w.cache_step = w.steps;
    if (!read) {
        if (!w.noted_cache) {
            w.noted_cache = true;
            LOGW("stations: crafting stock overlay (%s): the world's entities could not be listed (0x%08lx): tried again in 30 steps",
                 w.label, code);
        }
        return;
    }
    if (c.capped && !w.noted_cache) {
        w.noted_cache = true;
        LOGW("stations: crafting stock overlay (%s): more than %u placed containers of templates made crafting stock: the rest "
             "are left out", w.label, kMaxCached);
    }
    w.cache.clear();
    std::set_union(c.out.begin(), c.out.end(), w.sets.add_entities.begin(), w.sets.add_entities.end(), std::back_inserter(w.cache));
    w.dirty = false;
}

void world_closed(int kind) {
    {
        std::lock_guard lock(g_mu);
        World& w = g_worlds[kind];
        const char* label = w.label;
        w = World{};
        w.label = label;
        marks_changed();
        armed_changed();
    }
    retire_unused_hooks();
}

void KILN_CALL client_pre(const KilnTickInfo* tick, void*) {
    (void)tick;
    world_pre(1, g_api->world(KILN_WORLD_CLIENT));
}
void KILN_CALL client_world(const KilnWorldEvent* ev, void*) {
    if (ev->kind != KILN_WORLD_CLIENT || ev->event != KILN_WORLD_STOPPING) return;
    world_closed(1);
    std::lock_guard lock(g_mu);
    g_remote.clear();  // the server's lists named that session's server
    g_remote_placed.clear();
}

// ---- kiln.internal.basestock v1 ----
KilnResult KILN_CALL t_set(const uint8_t* guid, int32_t value) {
    if (!guid) return KILN_ERR_INVALID_ARGUMENT;
    Guid g;
    std::memcpy(g.b, guid, 16);
    if (!set_accepts(g_status.load(), value)) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_mu);
    return g_values.set(g, value);
}
void KILN_CALL t_clear() {
    std::lock_guard lock(g_mu);
    g_values.clear();
}
uint32_t KILN_CALL t_status(char* why, uint32_t capacity) {
    if (why && capacity) {
        std::lock_guard lock(g_mu);
        std::snprintf(why, capacity, "%s", g_why.c_str());
    }
    return g_status.load();
}
const KilnBaseStockInternalApi kTable = {{sizeof(KilnBaseStockInternalApi), KILN_BASESTOCK_INTERNAL_VERSION}, &t_set, &t_clear, &t_status};

// The call that returns to `ret` as the exe file has it (kiln.hooks' read_original), else as the live code has it, calls
// `target`. sigdb leaves the area deposit's call target uncaptured (a changed call disables this feature alone): checked here.
struct CallJob {
    uintptr_t ret, target;
    bool ok;
};
void call_impl(CallJob* j) { j->ok = kiln::call_target(reinterpret_cast<const uint8_t*>(j->ret - 5), j->ret) == j->target; }
bool calls(uintptr_t ret, uintptr_t target) {
    if (ret < 5 || !target) return false;
    const auto* h = hooks_v2_api(g_api);
    uint8_t call[5] = {};
    if (h && h->header.size >= offsetof(KilnHooksApi, read_original) + sizeof(h->read_original) && h->read_original &&
        h->read_original(ret - 5, call, sizeof call) == KILN_OK)
        return kiln::call_target(call, ret) == target;
    CallJob j{ret, target, false};
    unsigned long code = 0;
    return guarded(&j, &call_impl, &code) && j.ok;
}

bool sym(const char* name, uintptr_t* out) {
    *out = 0;
    return g_api->symbol(str(name), out) == KILN_OK && *out;
}
bool cst(const char* name, int64_t* out) { return g_api->constant(str(name), out) == KILN_OK; }

}  // namespace

void basestock_resolve() {
    g_api = items_api();
    g_owner = items_owner();
    g_worlds[0].label = "server world";
    g_worlds[1].label = "client world";
    if (!g_api->feature(str(kCap))) {
        set_status(KILN_BASESTOCK_UNAVAILABLE, "stations.stock_overlay did not resolve on this game build");
        return;
    }
    L.rebuild = gf::stations::rebuildBaseStock::address();
    L.add = gf::stations::addToBaseStock::address();
    const bool syms = L.rebuild != 0 && L.add != 0 && gf::items::componentMapFind::is_resolved() &&
                      gf::world::getComponent::is_resolved() &&
                      sym("stations/RebuildBaseStockReach", &L.rebuild_reach) && sym("stations/AddToBaseStockReach", &L.add_reach);
    const bool csts = cst("stations/bases.count", &L.bases_count) && cst("stations/bases.stride", &L.stride) &&
                      cst("stations/stock.items", &L.items) && cst("stations/stock.items_count", &L.items_count) &&
                      cst("stations/registry.tpl_components", &L.tpl_components) && cst("items/registry.components", &L.dyn_components) &&
                      cst("spawn/storage.entity_map", &L.entity_map) && cst("spawn/storage.entity_map_cap", &L.entity_cap) &&
                      cst("spawn/storage.entity_records", &L.entity_records) && cst("spawn/record.id", &L.rec_id) &&
                      cst("spawn/record.template", &L.rec_template) && cst("spawn/registry.template_map", &L.tmap) &&
                      cst("spawn/registry.template_map_cap", &L.tmap_cap) && cst("spawn/registry.template_map_values", &L.tmap_values) &&
                      cst("spawn/template.components", &L.tpl_bits) && cst("items/hmap.bits", &L.hmap_bits) &&
                      cst("items/hmap.keys", &L.hmap_keys) && cst("items/hmap.count", &L.hmap_count) &&
                      cst("world.storage", &L.world_storage);
    // the layout the pass assumes: list A {ptr, count} records 0x130 apart
    const bool layout = syms && csts && L.stride == 0x130 && L.items_count == L.items + 8 && L.bases_count > 0 &&
                        L.bases_count < L.items && L.world_storage > 0 && L.entity_cap > L.entity_map &&
                        L.entity_records > L.entity_map && L.tmap_cap > L.tmap && L.tmap_values > L.tmap && L.hmap_keys > 0 &&
                        L.hmap_bits > 0 && L.hmap_count > 0;
    if (!layout) {
        const char* why = !syms || !csts ? "a symbol or constant of stations.stock_overlay did not resolve"
                                         : "a layout constant of stations.stock_overlay does not check out";
        set_status(KILN_BASESTOCK_UNAVAILABLE, why);
        lower(KILN_CAP_REASON_SYMBOL_MISSING, why);
        LOGW("stations: the live crafting-stock overlay is unavailable: %s", why);
        return;
    }
    const auto* h = hooks_v2_api(g_api);
    if (!h || h->header.size < offsetof(KilnHooksApi, code_state) + sizeof(h->code_state) || !h->code_state) {
        set_status(KILN_BASESTOCK_UNAVAILABLE, "kiln.hooks' code-state check is not here");
        lower(KILN_CAP_REASON_SERVICE_OLDER, "kiln.hooks' code-state check is not here");
        return;
    }
    // follow-up B: the area deposit's guard on its own (its feature, its view on the deposit's frame, the call's target)
    std::string guard_why;
    L.deposit_ret = gf::items::areaDeposit::tap_areaDepositStockRet::address();
    L.stock_fn = gf::stations::baseStockForPlayer::address();
    if (!g_api->feature(str(kGuardCap)))
        guard_why = "stations.stock_overlay_guard did not resolve on this game build";
    else if (!L.deposit_ret || !L.stock_fn ||
             !sym("stations/BaseStockForPlayerReach", &L.stock_reach) || !sym("stations/AreaDepositStockCall", &L.deposit_call) ||
             !sym("stations/AreaDepositStockEnd", &L.deposit_end) ||
             !cst("stations/deposit.view", &L.view) || !cst("stations/deposit.view_count", &L.view_count))
        guard_why = "a symbol or constant of stations.stock_overlay_guard did not resolve";
    else if (L.view_count != L.view + 8 || L.view <= 0 || L.view >= 0x80 || !calls(L.deposit_ret, L.stock_fn))
        guard_why = "the area deposit's view or its call of BaseStockForPlayer does not check out";
    else if (!deposit_range(L.deposit_call, L.deposit_ret, L.deposit_end, &L.deposit))
        guard_why = "the area deposit's checked call range does not hold its hooked return";
    g_guard_feat = guard_why.empty();
    std::string why;
    if (!read_extents(&why, &guard_why)) {
        stand_down(why, "the live crafting-stock overlay's code ranges do not check out on this build (see kiln.log)",
                   KILN_CAP_REASON_SYMBOL_MISSING);
        return;
    }
    g_feat = true;
    set_status(KILN_BASESTOCK_READY, "values apply: the hooks go in when a world first has an overlay entry");
    if (!guard_why.empty()) {
        g_guard_feat = false;
        guard_off(guard_why, KILN_CAP_REASON_SYMBOL_MISSING);
    }
    g_reads_feat = g_api->feature(str(kReadsCap)) && cst("spawn/record.id", &g_record_id) && g_record_id > 0;
    LOGI("stations: the live crafting-stock overlay is ready (kiln.internal.basestock; hooks on demand%s)",
         g_guard_off.load() ? "; templates taken out only" : "");
}

KilnResult basestock_publish(const KilnApi* api, KilnOwner owner) {
    return api->register_service(owner, KilnStr{KILN_BASESTOCK_INTERNAL_SERVICE, sizeof(KILN_BASESTOCK_INTERNAL_SERVICE) - 1}, &kTable);
}

void basestock_register() {
    if (!g_feat || g_api->side() != KILN_SIDE_CLIENT) return;
    KilnHandle h = 0;
    if (g_api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &client_pre, nullptr, &h) != KILN_OK ||
        g_api->subscribe_world(g_owner, &client_world, nullptr, &h) != KILN_OK)
        LOGW("stations: the live crafting-stock overlay follows the server world only here (no tick of the client world)");
}

void basestock_server_pre() { world_pre(0, items_server_world()); }

// step 3 (kiln.stations' base_stock_lists): the server world's overlay entries by template GUID, for its Kiln clients.
KilnResult basestock_server_lists(uint8_t* add, uint32_t add_cap, uint32_t* add_n, uint8_t* remove, uint32_t remove_cap, uint32_t* remove_n) {
    if (!add_n || !remove_n || (add_cap && !add) || (remove_cap && !remove)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    const World& w = g_worlds[0];
    static const std::vector<Guid> none;
    const std::vector<Guid>& a = g_off.load() ? none : w.sets.add_guids;
    const std::vector<Guid>& r = g_off.load() ? none : w.sets.remove_guids;
    *add_n = static_cast<uint32_t>(a.size());
    *remove_n = static_cast<uint32_t>(r.size());
    if (a.size() > add_cap || r.size() > remove_cap) return KILN_ERR_BUFFER_TOO_SMALL;
    for (size_t i = 0; i < a.size(); ++i) std::memcpy(add + 16 * i, a[i].b, 16);
    for (size_t i = 0; i < r.size(); ++i) std::memcpy(remove + 16 * i, r[i].b, 16);
    return KILN_OK;
}

// step 3 (kiln.stations' set_base_stock_lists): a joined Kiln client takes the server's lists (0 and 0 clears them).
KilnResult basestock_set_remote(const uint8_t* add, uint32_t add_n, const uint8_t* remove, uint32_t remove_n) {
    if (add_n > kMaxListGuids || remove_n > kMaxListGuids || (add_n && !add) || (remove_n && !remove)) return KILN_ERR_INVALID_ARGUMENT;
    std::vector<Guid> a(add_n), r(remove_n);
    for (uint32_t i = 0; i < add_n; ++i) std::memcpy(a[i].b, add + 16 * i, 16);
    for (uint32_t i = 0; i < remove_n; ++i) std::memcpy(r[i].b, remove + 16 * i, 16);
    uint32_t dropped = 0;
    const auto values = remote_values(a, r, &dropped);
    std::lock_guard lock(g_mu);
    Values next{2 * kMaxListGuids};
    for (const auto& [g, v] : values) next.set(g, v);
    // the same values: nothing changes (the client world plans again only when they differ)
    if (next.list() == g_remote.list()) return KILN_OK;
    g_remote.clear();
    for (const auto& [g, v] : values) g_remote.set(g, v);
    if (dropped) LOGW("stations: the server's crafting stock lists name %u template(s) in both lists: left out", dropped);
    return KILN_OK;
}

void basestock_server_closed() {
    world_closed(0);
    std::lock_guard lock(g_mu);
    g_placed.clear();  // entities of the world that went
    g_any_deposit.store(false, std::memory_order_release);
}

// ---- one placed container (since 1.0; kiln.internal.containers) ----
KilnResult basestock_set_placed(uint32_t entity, int32_t stock, int32_t deposit) {
    const uint32_t status = g_status.load();
    if ((stock >= 0 || deposit >= 0) && !set_accepts(status, stock)) return KILN_ERR_UNAVAILABLE;
    if (stock == 1 && !adds_apply(status)) return KILN_ERR_UNAVAILABLE;
    if (deposit >= 0 && !install_reads()) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_mu);
    const KilnResult rc = g_placed.set(entity, stock, deposit, stations_incarnation(entity));
    bool any = false;
    for (const auto& [id, v] : g_placed.all()) any = any || v.deposit >= 0;
    g_any_deposit.store(any, std::memory_order_release);
    return rc;
}
int32_t basestock_placed_deposit(uint32_t entity) {
    if (!g_any_deposit.load(std::memory_order_acquire)) return -1;
    std::lock_guard lock(g_mu);
    return g_placed.deposit(entity, stations_incarnation(entity));
}
KilnResult basestock_set_placed_stock(uint32_t entity, int32_t stock, int32_t* before) {
    const uint32_t status = g_status.load();
    if (!set_accepts(status, stock) || (stock == 1 && !adds_apply(status))) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_mu);
    const uint32_t stamp = stations_incarnation(entity);
    if (before) *before = g_placed.stock(entity, stamp);
    return g_placed.set(entity, stock, g_placed.deposit(entity, stamp), stamp);
}
bool basestock_is_stock(uint32_t entity, const uint8_t* guid) {
    Guid g;
    std::memcpy(g.b, guid, 16);
    const bool remote = !items_server_world();
    std::lock_guard lock(g_mu);
    const int32_t own = remote ? g_remote_placed.stock(entity) : g_placed.stock(entity, stations_incarnation(entity));
    return (own >= 0 ? own : (remote ? g_remote : g_values).value(g)) == 1;
}
bool basestock_can_add() { return adds_apply(g_status.load()); }
bool basestock_prepare() { return g_feat && install() && basestock_can_add(); }
KilnResult basestock_placed_lists(uint32_t* add, uint32_t add_cap, uint32_t* add_n, uint32_t* remove, uint32_t remove_cap, uint32_t* remove_n) {
    if (!add_n || !remove_n || (add_cap && !add) || (remove_cap && !remove)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mu);
    static const std::vector<uint32_t> none;
    const std::vector<uint32_t>& a = g_off.load() ? none : g_worlds[0].sets.add_entities;
    const std::vector<uint32_t>& r = g_off.load() ? none : g_worlds[0].sets.remove_entities;
    *add_n = static_cast<uint32_t>(a.size());
    *remove_n = static_cast<uint32_t>(r.size());
    if (a.size() > add_cap || r.size() > remove_cap) return KILN_ERR_BUFFER_TOO_SMALL;
    std::copy(a.begin(), a.end(), add);
    std::copy(r.begin(), r.end(), remove);
    return KILN_OK;
}
KilnResult basestock_set_remote_placed(const uint32_t* add, uint32_t add_n, const uint32_t* remove, uint32_t remove_n) {
    if (add_n > kMaxPlaced || remove_n > kMaxPlaced - add_n || (add_n && !add) || (remove_n && !remove)) return KILN_ERR_INVALID_ARGUMENT;
    std::map<uint32_t, int32_t> next;
    for (uint32_t i = 0; i < add_n; ++i) next[add[i]] = 1;
    for (uint32_t i = 0; i < remove_n; ++i) next[remove[i]] = 0;
    next.erase(0);
    std::lock_guard lock(g_mu);
    std::vector<uint32_t> gone;
    for (const auto& [entity, v] : g_remote_placed.all())
        if (!next.count(entity)) gone.push_back(entity);
    for (uint32_t entity : gone) g_remote_placed.set(entity, -1, -1);
    for (const auto& [entity, v] : next) g_remote_placed.set(entity, v, -1);  // an unchanged one changes nothing
    return KILN_OK;
}
uint32_t basestock_placed_status(char* why, uint32_t capacity, uint32_t* deposits) {
    if (deposits) *deposits = g_reads_feat && !g_reads_failed.load() ? 1 : 0;
    return t_status(why, capacity);
}

}  // namespace kitems
