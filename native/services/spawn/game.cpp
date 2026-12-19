// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.spawn's engine side of the spawn and destroy actions)
#include "game.h"

#include <windows.h>

#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>

#include "entity_scan.h"
#include "game_functions/abilities.g.h"
#include "game_functions/core.g.h"
#include "game_functions/items.g.h"
#include "game_functions/spawn.g.h"
#include "game_functions/world.g.h"
#include "spawn_owner.h"

namespace kspawn {

bool Guid::zero() const {
    for (uint8_t v : b)
        if (v) return false;
    return true;
}
bool Guid::operator==(const Guid& o) const { return std::memcmp(b, o.b, 16) == 0; }
bool Guid::operator<(const Guid& o) const { return std::memcmp(b, o.b, 16) < 0; }

std::string Guid::text() const {
    // Windows layout: Data1 (u32 LE), Data2 (u16 LE), Data3 (u16 LE), then 8 bytes in order.
    char s[40];
    std::snprintf(s, sizeof s, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", b[3], b[2], b[1],
                  b[0], b[5], b[4], b[7], b[6], b[8], b[9], b[10], b[11], b[12], b[13], b[14], b[15]);
    return s;
}

bool Guid::parse(std::string_view s, Guid* out) {
    uint8_t hex[16];
    int n = 0, half = -1;
    for (char c : s) {
        int v;
        if (c >= '0' && c <= '9') v = c - '0';
        else if (c >= 'a' && c <= 'f') v = c - 'a' + 10;
        else if (c >= 'A' && c <= 'F') v = c - 'A' + 10;
        else if (c == '-' || c == '{' || c == '}' || c == ' ') continue;
        else return false;
        if (n >= 16) return false;
        if (half < 0) half = v;
        else {
            hex[n++] = static_cast<uint8_t>(half << 4 | v);
            half = -1;
        }
    }
    if (n != 16 || half >= 0) return false;
    // text order -> Windows memory layout
    const int order[16] = {3, 2, 1, 0, 5, 4, 7, 6, 8, 9, 10, 11, 12, 13, 14, 15};
    for (int i = 0; i < 16; ++i) out->b[i] = hex[order[i]];
    return true;
}

double fixed_to_m(int64_t v) { return static_cast<double>(v) / 4294967296.0; }
int64_t m_to_fixed(double m) { return std::llround(m * 4294967296.0); }

namespace game {
namespace {

namespace gf = kiln::gate::functions;

struct ComponentRef {
    void* data;
    uint64_t size;
};

struct Offsets {
    int64_t storage = 0;  // world -> entity storage
    int64_t kind = 8;
    int64_t clock = 0, period = -1;
    int64_t entity_map = 0, entity_cap = 0, entity_records = 0;
    int64_t rec_id = 0x10, rec_parent = 0x14, rec_template = 0;
    int64_t tmap = 0, tmap_cap = 0, tmap_values = 0, tname = 0x10, tfamily = 0x20;
    int64_t cmap = -1, tcomps = 0x28;  // registry: hash -> dynamic type index map; template info: type bitset
};

// Generic engine hash map (keen HashMap: occupancy bitset ptr +0x08, capacity +0x10, keys ptr +0x28, values ptr
// +0x40, count +0x54). Seen in the lookups 0x650c50 (EntityId -> record) and 0x6510b0 (Guid -> template info).
constexpr int64_t kMapBits = 0x08, kMapKeys = 0x28, kMapCount = 0x54;

KilnOwner g_owner = 0;
Offsets g_o;
bool g_can_destroy = false, g_can_component = false;
bool g_have_entities = false, g_have_templates = false;
bool g_have_family = false;  // spawn/template.family resolved (since 0.2.0-dev.32.18)

// The server world: from the core (KilnApi.server_world, set at the first server-world step) or, with an older core
// that lacks it, from a capture-only subscription before SimStep.
uintptr_t(KILN_CALL* g_core_world)(void) = nullptr;
std::atomic<uintptr_t> g_captured{0};  // storage pointer seen by the fallback hook

std::atomic<kspawn::owner::Registry*> g_owner_reg{nullptr};
std::atomic<bool> g_owner_ok{false};

struct HintStack {
    static constexpr uint32_t kCap = 16;
    kspawn::owner::Hint saved[kCap]{};
    uint32_t depth = 0;
    void push(const kspawn::owner::Hint& next) noexcept {
        if (depth < kCap) saved[depth] = kspawn::owner::thread_hint();
        ++depth;
        kspawn::owner::thread_hint() = next;
    }
    void pop() noexcept {
        if (depth == 0) return;
        --depth;
        kspawn::owner::thread_hint() = depth < kCap ? saved[depth] : kspawn::owner::Hint{};
    }
};
thread_local HintStack t_hints;

uintptr_t world_ptr() {
    if (g_core_world) return g_core_world();
    const uintptr_t s = g_captured.load(std::memory_order_relaxed);
    return s ? s - static_cast<uintptr_t>(g_o.storage) : 0;
}

uintptr_t storage_ptr() {
    const uintptr_t w = world_ptr();
    return w ? w + static_cast<uintptr_t>(g_o.storage) : 0;
}

// ---- SEH-guarded memory reads (no C++ objects with destructors in these functions) ----

bool seh_copy_transform(const void* p, WorldTransform* out) {
    __try {
        if (!p) return false;
        *out = *static_cast<const WorldTransform*>(p);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool seh_read_u32(const void* p, uint32_t* out) {
    __try {
        if (!p) return false;
        *out = *static_cast<const uint32_t*>(p);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

struct OwnerOffsets {
    int64_t actor_used_item = -1, actor_ammo_item = -1, actor_break_hier = -1;
    int64_t ctx_iter_ctx = -1, imp_parent = -1, imp_root_override = -1, imp_break_hier = -1;
    int64_t cmd_comp_count = -1, cmd_comps = -1, cmd_world_tag = -1;
    int64_t storage_next_id = -1;
} g_owner_offs;

bool seh_actor_params(const uint8_t* params, uint32_t* used_item, uint32_t* ammo_item, uint8_t* break_hier) {
    __try {
        *used_item = 0;
        *ammo_item = 0;
        *break_hier = 0;
        if (params) {
            if (g_owner_offs.actor_used_item >= 0)
                *used_item = *reinterpret_cast<const uint32_t*>(params + g_owner_offs.actor_used_item);
            if (g_owner_offs.actor_ammo_item >= 0)
                *ammo_item = *reinterpret_cast<const uint32_t*>(params + g_owner_offs.actor_ammo_item);
            if (g_owner_offs.actor_break_hier >= 0)
                *break_hier = *reinterpret_cast<const uint8_t*>(params + g_owner_offs.actor_break_hier);
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool read_actor_hint(void* actor_iter, const uint8_t* params, uint32_t* spawner, uint32_t* used_item,
                     uint32_t* ammo_item, uint8_t* break_hier) {
    *spawner = 0;
    if (!seh_actor_params(params, used_item, ammo_item, break_hier)) return false;
    if (actor_iter) {
        const auto res = gf::world::currentEntityId::call(g_owner, actor_iter, spawner);
        if (!res.ok()) return false;
        if (res.value && res.value != spawner && !seh_read_u32(res.value, spawner)) return false;
    }
    return true;
}

bool seh_impact_params(uintptr_t ctx, const uint8_t* params, uint32_t* impact_id, uint32_t* program_id,
                       uint32_t* parent, uint32_t* root_override, uint8_t* break_hier, uintptr_t* iter_out) {
    __try {
        // kiln-game-value: kept: matches keen::impact NativeCtx::impact_id (+0x40) in native/services/abilities/engine.h:52
        *impact_id = ctx ? *reinterpret_cast<const uint32_t*>(ctx + 0x40) : 0u;
        // kiln-game-value: kept: matches keen::impact NativeCtx::program_id (+0x54) in native/services/abilities/engine.h:54
        *program_id = ctx ? *reinterpret_cast<const uint32_t*>(ctx + 0x54) : 0u;
        *parent = (params && g_owner_offs.imp_parent >= 0)
                      ? *reinterpret_cast<const uint32_t*>(params + g_owner_offs.imp_parent)
                      : 0u;
        *root_override = (params && g_owner_offs.imp_root_override >= 0)
                             ? *reinterpret_cast<const uint32_t*>(params + g_owner_offs.imp_root_override)
                             : 0u;
        *break_hier = (params && g_owner_offs.imp_break_hier >= 0)
                          ? *reinterpret_cast<const uint8_t*>(params + g_owner_offs.imp_break_hier)
                          : 0u;
        *iter_out = 0;
        if (!*parent && !*root_override && ctx && g_owner_offs.ctx_iter_ctx >= 0) {
            const auto iter_ctx = *reinterpret_cast<const uintptr_t*>(ctx + g_owner_offs.ctx_iter_ctx);
            *iter_out = iter_ctx ? *reinterpret_cast<const uintptr_t*>(iter_ctx) : 0;
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool read_impact_hint(void* ctx, const uint8_t* params, uint32_t* impact_id, uint32_t* program_id,
                      uint32_t* parent, uint32_t* root_override, uint8_t* break_hier) {
    uintptr_t iter = 0;
    if (!seh_impact_params(reinterpret_cast<uintptr_t>(ctx), params, impact_id, program_id, parent, root_override,
                           break_hier, &iter))
        return false;
    if (iter) {
        const auto res = gf::world::currentEntityId::call(g_owner, reinterpret_cast<void*>(iter), parent);
        if (!res.ok()) return false;
        if (res.value && res.value != parent && !seh_read_u32(res.value, parent)) return false;
    }
    return true;
}

bool seh_cmd_create_snapshot(uintptr_t queue, const uint32_t* out_id, const uint8_t* spec,
                             kspawn::owner::CaptureIn* cap) {
    __try {
        *cap = kspawn::owner::CaptureIn{};
        const uint32_t spawned = out_id ? *out_id : 0u;
        if (!spawned || !spec) return false;
        cap->spawned = spawned;
        if (queue && g_owner_offs.cmd_world_tag >= 0)
            cap->world_tag = static_cast<uint64_t>(*reinterpret_cast<const uintptr_t*>(queue + g_owner_offs.cmd_world_tag));
        std::memcpy(cap->tmpl.b, spec + 4, 16);
        const uint64_t comp_count = (g_owner_offs.cmd_comp_count >= 0)
                                        ? *reinterpret_cast<const uint64_t*>(spec + g_owner_offs.cmd_comp_count)
                                        : 0u;
        const auto* comps = (g_owner_offs.cmd_comps >= 0)
                                ? *reinterpret_cast<const kspawn::owner::RawComp* const*>(spec + g_owner_offs.cmd_comps)
                                : nullptr;
        if (comps && comp_count > 0 && comp_count <= 256) {
            cap->comps = kspawn::owner::parse_comps(comps, comp_count);
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void init_owner_hooks(const KilnApi* api, const KilnGateFunctionsApi* gf_api, KilnOwner owner);

void on_actor_spawn_before(gf::spawn::actorSpawnEntity::BeforeEvent& ev) {
    kspawn::owner::Hint h{};
    if (g_owner_reg.load(std::memory_order_acquire) != nullptr) {
        uint32_t spawner = 0, used = 0, ammo = 0;
        uint8_t brk = 0;
        if (read_actor_hint(ev.actorIter, static_cast<const uint8_t*>(ev.params), &spawner, &used, &ammo, &brk) &&
            (spawner || used || ammo)) {
            h.active = true;
            h.source_kind = KILN_SPAWN_OWNER_SOURCE_ACTOR;
            h.spawner = spawner;
            h.item_id = ammo ? ammo : used;
            h.used_item = used, h.ammo_item = ammo;
            if (ammo) h.flags |= KILN_SPAWN_OWNER_FLAG_AMMO_ITEM;
            if (brk) h.flags |= KILN_SPAWN_OWNER_FLAG_BROKEN_HIERARCHY;
        }
    }
    t_hints.push(h);
}

void on_actor_spawn_after(gf::spawn::actorSpawnEntity::AfterEvent&) { t_hints.pop(); }

void on_impact_spawn_before(gf::abilities::spawnFromImpact::BeforeEvent& ev) {
    kspawn::owner::Hint h{};
    if (g_owner_reg.load(std::memory_order_acquire) != nullptr) {
        uint32_t impact_id = 0, program_id = 0, parent = 0, root_override = 0;
        uint8_t brk = 0;
        if (read_impact_hint(ev.nativeCtx, static_cast<const uint8_t*>(ev.spawnParams), &impact_id, &program_id,
                             &parent, &root_override, &brk) &&
            (impact_id || program_id || parent || root_override)) {
            h.active = true;
            h.source_kind = KILN_SPAWN_OWNER_SOURCE_IMPACT;
            h.spawner = parent;
            h.root_override = root_override;
            h.impact_id = impact_id;
            h.program_id = program_id;
            if (brk) h.flags |= KILN_SPAWN_OWNER_FLAG_BROKEN_HIERARCHY;
        }
    }
    t_hints.push(h);
}

void on_impact_spawn_after(gf::abilities::spawnFromImpact::AfterEvent&) { t_hints.pop(); }

void on_cmd_create_after(gf::items::commandCreateEntity::AfterEvent& ev) {
    if (kspawn::owner::Registry* const reg = g_owner_reg.load(std::memory_order_acquire)) {
        if (world_ready()) {
            if (g_owner_offs.storage_next_id >= 0) {
                const uintptr_t s = storage_ptr();
                if (s) {
                    const uint64_t swt = static_cast<uint64_t>(s + static_cast<uintptr_t>(g_owner_offs.storage_next_id));
                    if (reg->fast_server_world_tag() != swt) reg->set_server_world_tag(swt);
                }
            }
            kspawn::owner::CaptureIn cap{};
            if (seh_cmd_create_snapshot(reinterpret_cast<uintptr_t>(ev.queue), static_cast<const uint32_t*>(ev.outId),
                                        static_cast<const uint8_t*>(ev.spec), &cap)) {
                cap.hint = kspawn::owner::thread_hint();
                reg->on_create(cap);
            }
        }
    }
}

uint32_t entity_hash(uint32_t k) {  // 0x650c50
    uint32_t x = ((k >> 16) ^ k) * 0x45d9f3bu;
    x = ((x >> 16) ^ x) * 0x45d9f3bu;
    return (x >> 16) ^ x;
}

// Entity map lookup -> template info pointer (0 if no entity). *found = entity exists.
bool seh_entity_template(uintptr_t storage, uint32_t id, Guid* out, uint32_t* parent, bool* found) {
    __try {
        *found = false;
        const uintptr_t map = storage + static_cast<uintptr_t>(g_o.entity_map);
        const uint64_t cap = *reinterpret_cast<const uint64_t*>(storage + g_o.entity_cap);
        if (cap == 0 || (cap & (cap - 1)) != 0) return false;
        if (*reinterpret_cast<const uint32_t*>(map + kMapCount) == 0) return true;
        const uint64_t* bits = *reinterpret_cast<uint64_t* const*>(map + kMapBits);
        const uint32_t* keys = *reinterpret_cast<uint32_t* const*>(map + kMapKeys);
        const uintptr_t* recs = *reinterpret_cast<uintptr_t* const*>(storage + g_o.entity_records);
        uint64_t i = entity_hash(id) & (cap - 1);
        for (uint64_t steps = 0; steps < cap; ++steps) {
            if (!((bits[i >> 6] >> (i & 63)) & 1)) return true;  // empty slot: not present
            if (keys[i] == id) {
                const uintptr_t rec = recs[i];
                if (!rec || *reinterpret_cast<const uint32_t*>(rec + g_o.rec_id) != id) return false;
                *found = true;
                *parent = *reinterpret_cast<const uint32_t*>(rec + g_o.rec_parent);
                const uintptr_t ti = *reinterpret_cast<const uintptr_t*>(rec + g_o.rec_template);
                if (!ti) return false;
                for (int k = 0; k < 16; ++k) out->b[k] = reinterpret_cast<const uint8_t*>(ti)[k];
                return true;
            }
            i = i + 1 < cap ? i + 1 : 0;
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *found = false;
        return false;
    }
}

using scan::EntityRaw;

// Walks the entity map. Returns entries written (<= cap_out); *total = occupied slots; *bad = key/record mismatches.
size_t seh_entities(uintptr_t storage, EntityRaw* out, size_t cap_out, size_t* total, size_t* bad, unsigned long* code) {
    __try {
        *total = 0;
        *bad = 0;
        const uintptr_t map = storage + static_cast<uintptr_t>(g_o.entity_map);
        const uint64_t cap = *reinterpret_cast<const uint64_t*>(storage + g_o.entity_cap);
        const uint64_t* bits = *reinterpret_cast<uint64_t* const*>(map + kMapBits);
        const uint32_t* keys = *reinterpret_cast<uint32_t* const*>(map + kMapKeys);
        const uintptr_t* recs = *reinterpret_cast<uintptr_t* const*>(storage + g_o.entity_records);
        return scan::scan_all(bits, keys, recs, cap, g_o.rec_id, g_o.rec_parent, g_o.rec_template, out, cap_out, total, bad);
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}

size_t seh_entities_for_guid(uintptr_t storage, const uint8_t want[16], uint32_t* out, size_t cap_out, size_t* matched,
                             size_t* bad, unsigned long* code) {
    __try {
        *matched = 0;
        *bad = 0;
        const uintptr_t map = storage + static_cast<uintptr_t>(g_o.entity_map);
        const uint64_t cap = *reinterpret_cast<const uint64_t*>(storage + g_o.entity_cap);
        const uint64_t* bits = *reinterpret_cast<uint64_t* const*>(map + kMapBits);
        const uint32_t* keys = *reinterpret_cast<uint32_t* const*>(map + kMapKeys);
        const uintptr_t* recs = *reinterpret_cast<uintptr_t* const*>(storage + g_o.entity_records);
        return scan::scan_by_template(bits, keys, recs, cap, g_o.rec_id, g_o.rec_template, want, out, cap_out, matched, bad);
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}

struct TemplateRaw {
    uint8_t guid[16];
    uint8_t family;
    uint8_t name_len;  // copied length (<= 127)
    uint8_t bits;      // 1 DoNotSave, 2 LifeTime, 4 CurrentTransform, 8 RandomLoot and RandomLootContainer, 0x80 bits valid
    char name[128];
};

// Dynamic component type index of `hash` (registry map at +0x88, identity hash; see 0x64dc40). -1 if unknown.
int seh_type_index(uintptr_t registry, uint32_t hash) {
    __try {
        if (g_o.cmap < 0) return -1;
        const uintptr_t map = registry + static_cast<uintptr_t>(g_o.cmap);
        const uint64_t cap = *reinterpret_cast<const uint64_t*>(map + 0x10);
        if (cap == 0 || (cap & (cap - 1)) != 0 || *reinterpret_cast<const uint32_t*>(map + kMapCount) == 0) return -1;
        const uint64_t* bits = *reinterpret_cast<uint64_t* const*>(map + kMapBits);
        const uint32_t* keys = *reinterpret_cast<uint32_t* const*>(map + kMapKeys);
        const uint16_t* vals = *reinterpret_cast<uint16_t* const*>(map + 0x40);
        uint64_t i = hash & (cap - 1);
        for (uint64_t steps = 0; steps < cap; ++steps) {
            if (!((bits[i >> 6] >> (i & 63)) & 1)) return -1;
            if (keys[i] == hash) return vals[i];
            i = i + 1 < cap ? i + 1 : 0;
        }
        return -1;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}

bool tbit(uintptr_t ti, int idx) {
    if (idx < 0 || idx >= 4096) return false;
    const uint64_t w = *reinterpret_cast<const uint64_t*>(ti + g_o.tcomps + (idx >> 6) * 8);
    return (w >> (idx & 63)) & 1;
}

size_t seh_templates(uintptr_t registry, TemplateRaw* out, size_t cap_out, size_t* total, size_t* bad,
                     const int* idx /* DoNotSave, LifeTime, CurrentTransform, RandomLoot, RandomLootContainer */,
                     unsigned long* code) {
    __try {
        *total = 0;
        *bad = 0;
        const uintptr_t map = registry + static_cast<uintptr_t>(g_o.tmap);
        const uint64_t cap = *reinterpret_cast<const uint64_t*>(registry + g_o.tmap_cap);
        if (cap == 0 || (cap & (cap - 1)) != 0 || cap > (1ull << 24)) {
            *bad = 1;
            return 0;
        }
        const uint64_t* bits = *reinterpret_cast<uint64_t* const*>(map + kMapBits);
        const uint8_t* keys = *reinterpret_cast<uint8_t* const*>(map + kMapKeys);
        const uintptr_t* vals = *reinterpret_cast<uintptr_t* const*>(registry + g_o.tmap_values);
        size_t n = 0;
        for (uint64_t i = 0; i < cap; ++i) {
            if (!((bits[i >> 6] >> (i & 63)) & 1)) continue;
            const uintptr_t ti = vals[i];
            if (!ti) continue;
            ++*total;
            const uint8_t* key = keys + i * 16;
            const uint8_t* tg = reinterpret_cast<const uint8_t*>(ti);
            bool same = true;
            for (int k = 0; k < 16; ++k) same = same && key[k] == tg[k];
            if (!same) {
                ++*bad;
                continue;
            }
            if (n >= cap_out) continue;
            TemplateRaw& r = out[n++];
            for (int k = 0; k < 16; ++k) r.guid[k] = key[k];
            r.family = *reinterpret_cast<const uint8_t*>(ti + g_o.tfamily);
            r.bits = 0;
            if (idx[0] >= 0 && idx[2] >= 0) {
                r.bits = 0x80 | (tbit(ti, idx[0]) ? 1 : 0) | (tbit(ti, idx[1]) ? 2 : 0) | (tbit(ti, idx[2]) ? 4 : 0);
                if (idx[3] >= 0 && idx[4] >= 0 && tbit(ti, idx[3]) && tbit(ti, idx[4])) r.bits |= 8;
            }
            const char* nm = *reinterpret_cast<const char* const*>(ti + g_o.tname);
            const uint64_t len = *reinterpret_cast<const uint64_t*>(ti + g_o.tname + 8);
            size_t L = 0;
            if (nm && len < 4096) {
                while (L < len && L < 127 && nm[L]) {
                    r.name[L] = nm[L];
                    ++L;
                }
            }
            r.name[L] = 0;
            r.name_len = static_cast<uint8_t>(L);
        }
        return n;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}

int64_t seh_period(uintptr_t storage) {
    __try {
        return g_o.period < 0 ? 0 : *reinterpret_cast<const int64_t*>(storage + g_o.period);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}

int64_t seh_now(uintptr_t storage) {
    __try {
        if (g_o.period < 0) return 0;
        const int64_t period = *reinterpret_cast<const int64_t*>(storage + g_o.period);
        const uint32_t tick = *reinterpret_cast<const uint32_t*>(storage + g_o.clock);
        return tick ? period * static_cast<int64_t>(tick) : 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}

bool cst(const KilnApi* api, const char* name, int64_t* out) {
    return api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK;
}

void init_owner_hooks(const KilnApi* api, const KilnGateFunctionsApi* gf_api, KilnOwner owner) {
    g_owner_ok.store(false, std::memory_order_release);
    if (!api->feature(KilnStr{"spawn.owner", 11})) return;
    if (!gf::items::commandCreateEntity::is_resolved(gf_api) || !gf::spawn::actorSpawnEntity::is_resolved(gf_api) ||
        !gf::abilities::spawnFromImpact::is_resolved(gf_api) || !gf::world::currentEntityId::is_resolved(gf_api))
        return;
    OwnerOffsets offs{};
    if (!cst(api, "spawn/actor_params.used_item", &offs.actor_used_item) ||
        !cst(api, "spawn/actor_params.ammo_item", &offs.actor_ammo_item) ||
        !cst(api, "spawn/actor_params.break_hierarchy", &offs.actor_break_hier) ||
        !cst(api, "abilities/impact_ctx.iter_ctx", &offs.ctx_iter_ctx) ||
        !cst(api, "abilities/impact_spawn.parent", &offs.imp_parent) ||
        !cst(api, "abilities/impact_spawn.root_override", &offs.imp_root_override) ||
        !cst(api, "abilities/impact_spawn.break_hierarchy", &offs.imp_break_hier) ||
        !cst(api, "items/cmd_create.comp_count", &offs.cmd_comp_count) ||
        !cst(api, "items/cmd_create.comps", &offs.cmd_comps) ||
        !cst(api, "items/cmd_create.world_tag", &offs.cmd_world_tag))
        return;
    int64_t next_id_off = -1;
    if (cst(api, "items/storage.next_id", &next_id_off) && next_id_off > 0) offs.storage_next_id = next_id_off;
    g_owner_offs = offs;
    gf::Subscription actor_after =
        gf::spawn::actorSpawnEntity::after(gf_api, owner, &on_actor_spawn_after, 0, 0, "spawn/ActorSpawnEntity.after");
    if (!actor_after) return;
    gf::Subscription actor_before =
        gf::spawn::actorSpawnEntity::before(gf_api, owner, &on_actor_spawn_before, 0, 0, "spawn/ActorSpawnEntity");
    if (!actor_before) return;
    gf::Subscription impact_after =
        gf::abilities::spawnFromImpact::after(gf_api, owner, &on_impact_spawn_after, 0, 0, "abilities/SpawnFromImpact.after");
    if (!impact_after) return;
    gf::Subscription impact_before =
        gf::abilities::spawnFromImpact::before(gf_api, owner, &on_impact_spawn_before, 0, 0, "abilities/SpawnFromImpact");
    if (!impact_before) return;
    gf::Subscription cmd_after =
        gf::items::commandCreateEntity::after(gf_api, owner, &on_cmd_create_after, 0, 0, "items/CommandCreateEntity");
    if (!cmd_after) return;
    (void)actor_after.detach();
    (void)actor_before.detach();
    (void)impact_after.detach();
    (void)impact_before.detach();
    (void)cmd_after.detach();
    g_owner_ok.store(true, std::memory_order_release);
}

}  // namespace

bool init(const KilnApi* api, KilnOwner owner, std::string& why) {
    g_owner = owner;
    const KilnGateFunctionsApi* gf_api = gf::bound() ? gf::bound() : gf::bind_from(api);
    if (!gf_api) return why = "kiln.gate.functions unavailable", false;
    if (!gf::core::simStep::is_resolved(gf_api)) return why = "SimStep unresolved", false;
    if (!gf::spawn::spawnWrapper::is_resolved(gf_api)) return why = "SpawnWrapper unresolved", false;
    if (!gf::world::getEntityTransform::is_resolved(gf_api)) return why = "GetEntityTransform unresolved", false;
    if (!cst(api, "world.storage", &g_o.storage) || g_o.storage <= 0) return why = "world.storage unresolved", false;
    cst(api, "storage.kind", &g_o.kind);
    if (!cst(api, "storage.clock", &g_o.clock)) g_o.clock = 0;
    if (!cst(api, "storage.clock_period", &g_o.period)) g_o.period = -1;
    g_can_component = gf::world::getComponent::is_resolved(gf_api);
    g_can_destroy = gf::spawn::destroyEntity::is_resolved(gf_api);

    g_have_entities = cst(api, "spawn/storage.entity_map", &g_o.entity_map) &&
                      cst(api, "spawn/storage.entity_map_cap", &g_o.entity_cap) &&
                      cst(api, "spawn/storage.entity_records", &g_o.entity_records) &&
                      cst(api, "spawn/record.template", &g_o.rec_template) && cst(api, "spawn/record.id", &g_o.rec_id) &&
                      g_o.entity_cap == g_o.entity_map + 0x10 && g_o.entity_records == g_o.entity_map + 0x40;
    g_have_templates = cst(api, "spawn/registry.template_map", &g_o.tmap) &&
                       cst(api, "spawn/registry.template_map_cap", &g_o.tmap_cap) &&
                       cst(api, "spawn/registry.template_map_values", &g_o.tmap_values) &&
                       cst(api, "spawn/template.name", &g_o.tname) && g_o.tmap_cap == g_o.tmap + 0x10 &&
                       g_o.tmap_values == g_o.tmap + 0x40;
    g_have_family = cst(api, "spawn/template.family", &g_o.tfamily) && g_o.tfamily > 0;
    cst(api, "spawn/record.parent", &g_o.rec_parent);
    if (!cst(api, "spawn/registry.component_map", &g_o.cmap)) g_o.cmap = -1;
    cst(api, "spawn/template.components", &g_o.tcomps);

    init_owner_hooks(api, gf_api, owner);

    if (api->size >= offsetof(KilnApi, server_world) + sizeof(api->server_world) && api->server_world) {
        g_core_world = api->server_world;
        return true;
    }
    // Runs before the core's own SimStep link, as the old layered hook did.
    gf::Subscription cap_sub = gf::core::simStep::before(
        gf_api, owner,
        [](gf::core::simStep::BeforeEvent& ev) {
            const uintptr_t storage = reinterpret_cast<uintptr_t>(ev.storage);
            if (storage && *reinterpret_cast<const uint8_t*>(storage + g_o.kind) == 0)
                g_captured.store(storage, std::memory_order_relaxed);
        },
        100, 0, "spawn/SimStep");
    if (!cap_sub)
        return why = "could not hook SimStep for the world pointer (old core without server_world)", false;
    (void)cap_sub.detach();
    return true;
}

bool can_destroy() { return g_can_destroy; }
bool can_list_templates() { return g_have_templates; }
bool can_list_entities() { return g_have_entities; }
bool world_ready() { return world_ptr() != 0; }
bool can_track_owner() { return g_owner_ok.load(std::memory_order_acquire); }
void attach_owner_registry(kspawn::owner::Registry* reg) { g_owner_reg.store(reg, std::memory_order_release); }
uint64_t server_world_tag() {
    if (g_owner_offs.storage_next_id < 0) return 0;
    const uintptr_t s = storage_ptr();
    return s ? static_cast<uint64_t>(s + static_cast<uintptr_t>(g_owner_offs.storage_next_id)) : 0;
}
bool world_from_core() { return g_core_world != nullptr; }

int64_t ecs_now() {
    const uintptr_t s = storage_ptr();
    return s ? seh_now(s) : 0;
}

int64_t tick_period() {
    const uintptr_t s = storage_ptr();
    return s ? seh_period(s) : 0;
}

uint32_t create(const Guid& tmpl, const SpawnComponent* comps, size_t count, unsigned long* fault) {
    *fault = 0;
    const uintptr_t w = world_ptr();
    if (!w) return 0;
    const SpawnSlice slice{comps, count};
    const auto res = gf::spawn::spawnWrapper::call(g_owner, reinterpret_cast<void*>(w), &tmpl, &slice);
    if (!res.ok()) {
        *fault = (res.status == KILN_GF_ERR_FAULTED) ? 0xC0000005u : static_cast<unsigned long>(res.status);
        return 0;
    }
    return res.value;
}

bool destroy(uint32_t id, unsigned long* fault) {
    *fault = 0;
    const uintptr_t s = storage_ptr();
    if (!s || !g_can_destroy || id == 0) return false;
    const auto res = gf::spawn::destroyEntity::call(g_owner, reinterpret_cast<void*>(s), id, 1, 0);
    if (!res.ok()) {
        *fault = (res.status == KILN_GF_ERR_FAULTED) ? 0xC0000005u : static_cast<unsigned long>(res.status);
        return false;
    }
    return res.value != 0;
}

bool transform(uint32_t id, WorldTransform* out) {
    const uintptr_t w = world_ptr();
    if (!w || !id) return false;
    const auto res = gf::world::getEntityTransform::call(g_owner, reinterpret_cast<void*>(w), id);
    return res.ok() && res.value && seh_copy_transform(res.value, out);
}

bool component(uint32_t id, uint32_t hash, void** data, uint64_t* size) {
    const uintptr_t w = world_ptr();
    if (!w || !g_can_component || !id) return false;
    ComponentRef r{nullptr, 0};
    const auto res = gf::world::getComponent::call(g_owner, &r, reinterpret_cast<void*>(w), hash, id);
    if (!res.ok() || !r.data) return false;
    *data = r.data;
    *size = r.size;
    return true;
}

bool entity_template(uint32_t id, Guid* out, uint32_t* parent) {
    const uintptr_t s = storage_ptr();
    if (!s || !g_have_entities || !id) return false;
    bool found = false;
    uint32_t p = 0;
    const bool ok = seh_entity_template(s, id, out, &p, &found) && found;
    if (parent) *parent = p;
    return ok;
}

bool templates(std::vector<TemplateRow>& out) {
    out.clear();
    const uintptr_t s = storage_ptr();
    if (!s || !g_have_templates) return false;
    const uintptr_t registry = *reinterpret_cast<const uintptr_t*>(s);  // storage[0]: component/template registry
    std::vector<TemplateRaw> raw(1024);
    size_t total = 0, bad = 0;
    unsigned long code = 0;
    const int idx[5] = {seh_type_index(registry, kDoNotSave), seh_type_index(registry, fnv1a("keen::ecs::LifeTime")),
                        seh_type_index(registry, kCurrentTransform), seh_type_index(registry, kRandomLoot),
                        seh_type_index(registry, kRandomLootContainer)};
    for (int pass = 0; pass < 3; ++pass) {
        const size_t n = seh_templates(registry, raw.data(), raw.size(), &total, &bad, idx, &code);
        if (code || bad) return false;
        if (n == total) {
            raw.resize(n);
            break;
        }
        raw.resize(total + 64);
    }
    out.reserve(raw.size());
    for (const TemplateRaw& r : raw) {
        TemplateRow row;
        std::memcpy(row.guid.b, r.guid, 16);
        row.name.assign(r.name, r.name_len);
        row.family = g_have_family ? r.family : 0;
        row.family_known = g_have_family;
        row.flags_known = (r.bits & 0x80) != 0;
        row.do_not_save = (r.bits & 1) != 0;
        row.lifetime = (r.bits & 2) != 0;
        row.transform = (r.bits & 4) != 0;
        row.random_loot = (r.bits & 8) != 0;
        out.push_back(std::move(row));
    }
    return true;
}

bool entities(std::vector<EntityRow>& out) {
    out.clear();
    const uintptr_t s = storage_ptr();
    if (!s || !g_have_entities) return false;
    std::vector<EntityRaw> raw(32768);
    size_t total = 0, bad = 0;
    unsigned long code = 0;
    for (int pass = 0; pass < 3; ++pass) {
        const size_t n = seh_entities(s, raw.data(), raw.size(), &total, &bad, &code);
        if (code || bad) return false;
        if (n == total) {
            raw.resize(n);
            break;
        }
        raw.resize(total + 1024);
    }
    out.reserve(raw.size());
    for (const EntityRaw& r : raw) {
        EntityRow row;
        row.id = r.id;
        row.has_tmpl = r.has != 0;
        row.parent = r.parent;
        std::memcpy(row.tmpl.b, r.guid, 16);
        out.push_back(row);
    }
    return true;
}

bool entities_by_template(const Guid& tmpl, std::vector<uint32_t>& out) {
    out.clear();
    const uintptr_t s = storage_ptr();
    if (!s || !g_have_entities) return false;
    out.resize(256);
    size_t matched = 0, bad = 0;
    unsigned long code = 0;
    for (int pass = 0; pass < 3; ++pass) {
        const size_t n = seh_entities_for_guid(s, tmpl.b, out.data(), out.size(), &matched, &bad, &code);
        if (code || bad) {
            out.clear();
            return false;
        }
        if (n == matched) {
            out.resize(n);
            return true;
        }
        out.resize(matched + 64);
    }
    out.clear();
    return false;
}

namespace {
bool seh_map_header(uintptr_t s, uint64_t* cap, uint32_t* cnt) {
    __try {
        *cap = *reinterpret_cast<const uint64_t*>(s + g_o.entity_cap);
        *cnt = *reinterpret_cast<const uint32_t*>(s + g_o.entity_map + kMapCount);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
}  // namespace

std::string entity_map_stats() {
    const uintptr_t s = storage_ptr();
    if (!s || !g_have_entities) return "no world";
    uint64_t cap = 0;
    uint32_t cnt = 0;
    if (!seh_map_header(s, &cap, &cnt)) return "fault reading the map header";
    size_t total = 0, bad = 0;
    unsigned long code = 0;
    EntityRaw one{};
    seh_entities(s, &one, 1, &total, &bad, &code);
    char buf[160];
    std::snprintf(buf, sizeof buf, "cap %llu, count %u, occupied %zu, mismatched %zu, fault 0x%lx",
                  static_cast<unsigned long long>(cap), cnt, total, bad, code);
    return buf;
}

}  // namespace game
}  // namespace kspawn
