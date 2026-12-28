// SPDX-License-Identifier: MIT
// kiln.vfx, a simulated game: the same class of game as game.cpp, with a registered set built by the game's insertion rule, a small
// FX pool that follows the FxController's rules (a start for an unknown GUID finishes the entry; an entry lives until its end
// time, its handles are generation-checked) and two entities. It proves the queue, the guard's logic and the C# to C layouts;
// nothing about the real game. Used by tests/ and by a lab with kiln/config/vfx.json {"sim": true}.
// gate: exempt lab tier (writes only into the memory of this simulated game, records_ below)
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstring>
#include <map>
#include <mutex>
#include <vector>

#include "game.h"
#include "resource_read.h"
#include "shaders/kiln_vfx_params.h"

namespace kvx {

namespace {

constexpr uint64_t kCapacity = 4096;
std::atomic<unsigned> distance_reads{0}, distance_writes{0};
constexpr uint32_t kSimFloatType = 0x90b5085du, kSimColorType = 0x53039620u;  // DsTypeIds: VfxEffectParameterFloat, VfxEffectParameterColor

struct SimFx {
    int64_t end = 0;
    bool has_end = false;
    uint32_t instance = 0;
    bool dead = false;
    // the instance's 64-byte user parameter block (slot+0x74 in the game), and what a new instance starts from: the start block
    // when the start passed one (FxParams.has), else the VFX's defaults (VfxCreateInstance's rule)
    int res = -1;
    uint32_t start[16] = {};
    uint32_t block[16] = {};
};

class SimGame final : public Game {
public:
    SimGame() {
        bits_.assign(kCapacity / 64, 0);
        keys_.assign(kCapacity * 2, 0);
        values_.assign(kCapacity, 0);
        for (int i = 0; i < kSimKnown; ++i) {
            uint8_t g[16];
            sim_known_guid(i, g);
            insert(g, static_cast<uint32_t>(i));
        }
        make_resource(res_[0], 10, -1.f, -1.f, false);
        make_resource(res_[1], 0, 2.f, 1.5f, true);
        make_kiln_resource(res_[2]);
        for (int i=0; i<kSimKnown; ++i) {
            const uintptr_t ptr = reinterpret_cast<uintptr_t>(res_[i]);
            std::memcpy(records_[i] + 0x10, &ptr, sizeof ptr);
        }
    }

    bool can_play() const override { return true; }
    bool has_guard() const override { return true; }
    bool is_sim() const override { return true; }

    MapView map(void*) override {
        MapView v;
        v.count = count_;
        v.capacity = kCapacity;
        v.bits = bits_.data();
        v.keys = keys_.data();
        v.values = values_.data();
        return v;
    }
    int is_registered(void*, const uint8_t guid[16]) override { return map_find(map(nullptr), guid); }
    bool vfx_lengths(void* fxc, const uint8_t guid[16], VfxLengths* out) override {
        uint8_t bytes[kResourceBytes];
        if (!read_resource(fxc,guid,bytes,sizeof bytes)) return false;
        read_lengths(bytes,ResLayout{},out); return true;
    }
    bool vfx_params(void* fxc, const uint8_t guid[16], VfxParamLayout* out) override {
        uint8_t bytes[kResourceBytes];
        if (!read_resource(fxc,guid,bytes,sizeof bytes)) return false;
        read_params(bytes,ResLayout{},out); return true;
    }
    bool enable_culling() override { return true; }
    uintptr_t culling_slot(void*, const uint8_t* guid, KilnVfxDistance* out) override {
        ++distance_reads;
        uintptr_t p = 0;
        if (!resource_pointer(map(nullptr), guid, sizeof *out, 0xc0, 0x10,
            [&](ResourceTable* t) {
                t->records = reinterpret_cast<uintptr_t>(records_);
                t->capacity = table_capacity_;
                return t->capacity <= kSimKnown;
            }, [](uintptr_t src, void* dst, size_t n) { std::memcpy(dst, reinterpret_cast<void*>(src), n); return true; }, &p)) return 0;
        std::memcpy(out, reinterpret_cast<void*>(p), sizeof *out);
        return p;
    }
    bool write_culling(uintptr_t p, const KilnVfxDistance& value) override {
        ++distance_writes;
        std::memcpy(reinterpret_cast<void*>(p), &value, sizeof value);
        return true;
    }
    bool read_resource(void*, const uint8_t guid[16], void* out, size_t n) override {
        if (n > kResourceBytes) return false;
        return resource_copy(map(nullptr), guid, out, n, 0xc0, 0x10,
            [&](ResourceTable* t) {
                t->records = reinterpret_cast<uintptr_t>(records_); t->capacity = table_capacity_;
                if (shrink_table_) { table_capacity_ = 1; shrink_table_ = false; }
                return t->capacity <= kSimKnown;
            }, [](uintptr_t p, void* dst, size_t bytes) { std::memcpy(dst, reinterpret_cast<void*>(p), bytes); return true; });
    }

    uint32_t play_at(const Frame& f, const uint8_t guid[16], const WorldTransform& t, const FxParams& p, const FxTiming& d) override {
        last_start = p;
        last_timing = d;
        last_start_transform = t;
        return start(f, guid, d, p, true);
    }
    uint32_t play_on(const Frame& f, const uint8_t guid[16], const FxAttach& a, const FxParams& p, const FxTiming& d) override {
        last_start = p;
        last_timing = d;
        // the game starts an attached effect when the attachment resolves
        return start(f, guid, d, p, a.entity != kSimEntityNoSlot);
    }
    void stop(const Frame& f, uint32_t fx, bool immediate) override {
        auto it = fx_.find(fx);
        if (it == fx_.end()) return;
        if (immediate) {
            it->second.dead = true;
            return;
        }
        // the FxController's rule: while there is no instance it retries the start and an end time changes nothing
        if (!it->second.instance) return;
        it->second.has_end = true;
        it->second.end = f.now;
    }
    bool lookup(const Frame& f, uint32_t fx, uint32_t* instance) override {
        auto it = fx_.find(fx);
        if (it == fx_.end()) return false;
        if (it->second.dead || (it->second.instance && it->second.has_end && it->second.end <= f.now)) {
            fx_.erase(it);
            return false;
        }
        *instance = it->second.instance;
        return true;
    }
    void set_param(const Frame&, uint32_t instance, uint32_t hash, uint32_t type, const void* data, size_t size) override {
        last_param_hash = hash;
        last_param_type = type;
        last_param_instance = instance;
        last_param_size = size;
        std::memcpy(last_param, data, size < sizeof last_param ? size : sizeof last_param);
        ++params_applied;
        for (auto& kv : fx_)
            if (kv.second.instance == instance && !kv.second.dead) set_parameter(kv.second, hash, type, data, size);
        KV_I("vfx: sim: parameter 0x%08x type 0x%08x on instance 0x%x, %zu B", hash, type, instance, size);
    }
    // the fake's pools: every live entry is one effect, those with an instance are in the scene and simulate
    bool usage(void*, PoolUse* out, bool warn_on_miss) override {
        if (usage_missing_) {
            if (warn_on_miss) KV_W("vfx: the game's effect pools could not be read (sim)");
            return false;
        }
        uint32_t live = 0, instances = 0;
        for (const auto& kv : fx_)
            if (!kv.second.dead) ++live, instances += kv.second.instance ? 1 : 0;
        *out = PoolUse{live, 8192, instances, 8192, instances, 1024};
        return true;
    }
    bool can_move() const override { return can_move_; }
    void set_transform(const Frame&, uint32_t instance, const WorldTransform& t) override {
        last_move_instance = instance;
        last_move = t;
        ++moves;
    }
    bool entity_position(const Frame&, uint32_t entity, KilnVec3* out) override {
        if (entity == kSimEntity || entity == kSimEntityNoSlot) {
            *out = KilnVec3{1, 2, 3};
            return true;
        }
        if (entity == kSimEntityGoes) {
            if (!goes_at_) goes_at_ = updates_ + 30;
            if (updates_ >= goes_at_) return false;
            *out = KilnVec3{4, 5, 6};
            return true;
        }
        if (entity == server_entity_ && client_has_it_) {
            *out = KilnVec3{7, 8, 9};
            return true;
        }
        return false;
    }
    bool server_has(uint32_t entity) override {
        ++server_asks_;
        return server_entity_ && entity == server_entity_;
    }
    uint32_t server_entity_ = 0;
    bool client_has_it_ = false;
    unsigned server_asks_ = 0;
    uint32_t create_direct(const Frame&, const uint8_t guid[16]) override {
        if (map_find(map(nullptr), guid) != 1) {
            guard_refused(guid, "VfxCreateInstance");
            return 0;
        }
        return ++next_instance_;
    }
    void preload(const Frame&, const uint8_t*) override { ++preloads; }
    int64_t data_bytes(void*, const uint8_t guid[16]) override { return map_find(map(nullptr), guid) == 1 ? data_bytes_ : -1; }
    uint32_t hold_limit() const override { return hold_limit_; }
    bool data_use(void*, datastore::Use* out) override {
        if (!data_use_set_) return false;
        *out = data_use_;
        return true;
    }
    uint32_t data_missing(void*, uint32_t) override { return data_missing_; }
    int64_t data_index(void*, const uint8_t guid[16]) override {
        const int64_t slot = map_slot(map(nullptr), guid);
        return slot < 0 ? -1 : int64_t{values_[slot]};
    }
    bool data_guid(void*, uint32_t index, uint8_t out[16]) override {
        for (uint64_t i = 0; i < kCapacity; ++i)
            if (((bits_[i >> 6] >> (i & 63)) & 1) && values_[i] == index) return std::memcpy(out, &keys_[i * 2], 16), true;
        return false;
    }
    void add_known(const uint8_t guid[16]) { insert(guid, next_known_++); }
    int64_t data_bytes_ = -1;
    uint32_t data_missing_ = 0, hold_limit_ = UINT32_MAX, next_known_ = kSimKnown;
    datastore::Use data_use_;
    bool data_use_set_ = false;
    // The game's registry: the count limit is what its map was reserved for, half the slots (the game's reserve makes 2 x the
    // request), and its resources are listed (state 2) from the start.
    bool registry(void*, Registry* out) override {
        out->count = count_;
        out->slots = kCapacity;
        out->limit = static_cast<uint32_t>(kCapacity / 2);
        out->init_state = 2;
        return true;
    }
    const char* registry_missing() const override { return nullptr; }
    const char* bytes_missing() const override { return nullptr; }

    void set_table(uint64_t capacity, bool shrink) { table_capacity_ = capacity; shrink_table_ = shrink; }
    uint64_t table_capacity_ = kSimKnown;
    bool shrink_table_ = false;
    void tick() { ++updates_; }
    uint64_t updates_ = 0;
    uint64_t last_param_hash = 0, last_param_type = 0, last_param_instance = 0, last_param_size = 0, params_applied = 0, preloads = 0;
    uint8_t last_param[16] = {};
    FxParams last_start{};
    FxTiming last_timing{};
    WorldTransform last_start_transform{}, last_move{};
    uint32_t last_move_instance = 0;
    uint64_t moves = 0;
    bool can_move_ = true;
    bool usage_missing_ = false;
    // as the FxController re-creating an instance (culling, a retried start): every live FX gets a new one
    void renew_instances() {
        for (auto& kv : fx_)
            if (kv.second.instance && !kv.second.dead) {
                kv.second.instance = ++next_instance_;
                std::memcpy(kv.second.block, kv.second.start, sizeof kv.second.block);  // from the entry's start block, not the old instance's
            }
    }
    // as the FxController's retried start making an instance at last: every live FX without one gets its first, from its start block
    void give_instances() {
        for (auto& kv : fx_)
            if (!kv.second.instance && !kv.second.dead) {
                kv.second.instance = ++next_instance_;
                std::memcpy(kv.second.block, kv.second.start, sizeof kv.second.block);
            }
    }
    bool instance_block(uint32_t instance, uint32_t out[16]) const {
        for (const auto& kv : fx_)
            if (kv.second.instance == instance && !kv.second.dead) {
                std::memcpy(out, kv.second.block, sizeof kv.second.block);
                return true;
            }
        return false;
    }

private:
    // the game's VfxRegister: slot = low 32 bits & (capacity - 1), then linear
    void insert(const uint8_t guid[16], uint32_t value) {
        uint64_t k0, k1;
        std::memcpy(&k0, guid, 8);
        std::memcpy(&k1, guid + 8, 8);
        uint64_t i = k0 & 0xffffffffu & (kCapacity - 1);
        while ((bits_[i >> 6] >> (i & 63)) & 1) i = i + 1 < kCapacity ? i + 1 : 0;
        bits_[i >> 6] |= 1ull << (i & 63);
        keys_[i * 2] = k0;
        keys_[i * 2 + 1] = k1;
        values_[i] = value;
        ++count_;
    }

    // The fields of a VfxResource that read_lengths and read_params take, at the offsets of the real one (docs/re/vfx.md section 2). With a
    // colour: a "color" parameter after the floats, magenta by default, laid out as VFX_Dummy_Impact's.
    static void make_resource(uint8_t* r, uint32_t kill, float duration, float lifetime, bool colour) {
        std::memset(r, 0, kResourceBytes);
        const ResLayout l;
        std::memcpy(r + l.kill, &kill, 4);
        uint32_t count = 0;
        const int32_t rel = 0x100 - static_cast<int32_t>(l.params);  // the descriptions live past the fixed part
        uint8_t* p = r + 0x100;
        auto add = [&](const char* name, uint32_t type, const void* value) {
            uint32_t h = 0x811c9dc5u;
            for (const char* s = name; *s; ++s) h = (h ^ static_cast<uint8_t>(*s)) * 0x01000193u;
            const uint8_t start = static_cast<uint8_t>(count * 4);
            std::memcpy(p, &h, 4);
            std::memcpy(p + 4, &type, 4);
            p[8] = start;
            p[9] = 4;
            std::memcpy(r + l.defaults + start, value, 4);
            p += 12;
            ++count;
        };
        if (duration >= 0) add("duration", kSimFloatType, &duration);
        if (lifetime >= 0) add("lifetime", kSimFloatType, &lifetime);
        const uint8_t magenta[4] = {0xff, 0x00, 0xff, 0xff};
        if (colour) add("color", kSimColorType, magenta);
        if (count) std::memcpy(r + l.params, &rel, 4);
        std::memcpy(r + l.params + 4, &count, 4);
    }

    // A VFX as kiln-vfxcook builds one (cook/build.cpp): Kiln's per-play parameters at their KX_* offsets of the block, their defaults
    // and the word that says the block is Kiln's (shaders/kiln_vfx_params.h). No duration, lifetime or kill time.
    static void make_kiln_resource(uint8_t* r) {
        std::memset(r, 0, kResourceBytes);
        const ResLayout l;
        const int32_t rel = 0x100 - static_cast<int32_t>(l.params);
        uint8_t* p = r + 0x100;  // kiln-game-value: not a game value: where this made-up resource keeps its descriptions, as make_resource does
        uint32_t count = 0;
        auto add = [&](const char* name, uint32_t type, const void* value) {
            uint32_t h = 0x811c9dc5u;
            for (const char* s = name; *s; ++s) h = (h ^ static_cast<uint8_t>(*s)) * 0x01000193u;
            const uint8_t start = static_cast<uint8_t>(count * 4);
            std::memcpy(p, &h, 4);
            std::memcpy(p + 4, &type, 4);
            p[8] = start;
            p[9] = 4;
            std::memcpy(r + l.defaults + start, value, 4);
            p += 12;
            ++count;
        };
        const uint32_t white = 0xffffffffu, magic = KX_MAGIC_VALUE;
        const float one = 1.f, zero = 0.f;
        add("color", kSimColorType, &white);
        add("size", kSimFloatType, &one);
        add("speed", kSimFloatType, &one);
        add("brightness", kSimFloatType, &one);
        add("count", kSimFloatType, &one);
        add("age", kSimFloatType, &zero);
        std::memcpy(r + l.defaults + KX_MAGIC, &magic, 4);  // KX_* are byte offsets
        std::memcpy(r + l.params, &rel, 4);
        std::memcpy(r + l.params + 4, &count, 4);
    }

    // VfxSetParameter (docs/re/vfx.md 2.6): the last description of the name, then the type must match; a value equal
    // to the block's changes nothing, any other is copied in as given (the caller's size), at the description's start.
    void set_parameter(SimFx& fx, uint32_t hash, uint32_t type, const void* data, size_t size) {
        if (fx.res < 0) return;
        VfxParamLayout l;
        read_params(res_[fx.res], ResLayout{}, &l);
        const VfxParamSlot* last = nullptr;
        for (uint32_t i = 0; i < l.count; ++i)
            if (l.slots[i].hash == hash) last = &l.slots[i];
        if (!last || last->type != type) return;
        auto* b = reinterpret_cast<uint8_t*>(fx.block) + last->start;
        if (size == last->count && std::memcmp(b, data, size) == 0) return;
        std::memcpy(b, data, std::min(size, sizeof fx.block - last->start));
    }

    uint32_t start(const Frame& f, const uint8_t guid[16], const FxTiming& d, const FxParams& p, bool resolved) {
        const uint32_t h = (++generation_ << 24) | (next_slot_++ & 0xffffff);
        SimFx fx;
        fx.has_end = d.has != 0;
        fx.end = d.has ? f.now + d.ns : 0;
        if (const int64_t slot = map_slot(map(nullptr), guid); slot >= 0 && values_[slot] < kSimKnown) {
            fx.res = static_cast<int>(values_[slot]);
            if (p.has) std::memcpy(fx.start, p.data, sizeof fx.start);
            else std::memcpy(fx.start, res_[fx.res] + ResLayout{}.defaults, sizeof fx.start);
            std::memcpy(fx.block, fx.start, sizeof fx.block);
        }
        // the guard at FxStart: an unknown GUID is emptied, and the game's empty-GUID path finishes the entry
        if (map_find(map(nullptr), guid) != 1) {
            guard_refused(guid, "FxStart");
            fx.dead = true;
        } else if (resolved) {
            fx.instance = ++next_instance_;
        }
        fx_[h] = fx;
        return h;
    }

    static constexpr size_t kResourceBytes = 0x200;
    std::vector<uint64_t> bits_, keys_;
    std::vector<uint32_t> values_;
    uint8_t res_[kSimKnown][kResourceBytes];
    uint8_t records_[kSimKnown][0xc0]{};
    uint64_t count_ = 0;
    uint64_t goes_at_ = 0;
    std::map<uint32_t, SimFx> fx_;
    uint32_t generation_ = 0, next_slot_ = 1, next_instance_ = 0x10000;
};

SimGame* sim() {
    static SimGame g;
    return &g;
}

}  // namespace

Game* sim_game() { return sim(); }
void sim_resource_table(uint64_t capacity, bool shrink) { sim()->set_table(capacity, shrink); }

void sim_known_guid(int n, uint8_t out[16]) {
    // Guid 5f5f5f5f-0000-4000-8000-00000000000<n + 1> in .NET's and the game's byte order
    static const uint8_t base[16] = {0x5f, 0x5f, 0x5f, 0x5f, 0x00, 0x00, 0x00, 0x40, 0x80, 0x00, 0, 0, 0, 0, 0, 0};
    std::memcpy(out, base, 16);
    out[15] = static_cast<uint8_t>(n + 1);
}

uint64_t sim_params_applied() { return sim()->params_applied; }
void sim_last_param(uint32_t* hash, uint32_t* type, float* first_float) {
    *hash = static_cast<uint32_t>(sim()->last_param_hash);
    *type = static_cast<uint32_t>(sim()->last_param_type);
    std::memcpy(first_float, sim()->last_param, sizeof(float));
}
uint64_t sim_preloads() { return sim()->preloads; }
void sim_add_known(const uint8_t guid[16]) { sim()->add_known(guid); }
void sim_set_data_bytes(int64_t bytes) { sim()->data_bytes_ = bytes; }
void sim_set_data_missing(uint32_t bytes) { sim()->data_missing_ = bytes; }
void sim_set_hold_limit(uint32_t bytes) { sim()->hold_limit_ = bytes; }
void sim_set_data_use(const datastore::Use* use) {
    sim()->data_use_set_ = use != nullptr;
    if (use) sim()->data_use_ = *use;
}
uint64_t sim_moves() { return sim()->moves; }
void sim_last_move(uint32_t* instance, WorldTransform* t) {
    *instance = sim()->last_move_instance;
    *t = sim()->last_move;
}
WorldTransform sim_last_start_transform() { return sim()->last_start_transform; }
void sim_set_can_move(bool on) { sim()->can_move_ = on; }
void sim_set_usage_missing(bool missing) { sim()->usage_missing_ = missing; }
void sim_set_server_entity(uint32_t entity, bool client_has_it) {
    sim()->server_entity_ = entity;
    sim()->client_has_it_ = client_has_it;
}
unsigned sim_server_asks() { return sim()->server_asks_; }
void sim_renew_instances() { sim()->renew_instances(); }
void sim_give_instances() { sim()->give_instances(); }
bool sim_instance_block(uint32_t instance, uint32_t out[16]) { return sim()->instance_block(instance, out); }
FxParams sim_last_start_params() { return sim()->last_start; }
FxTiming sim_last_start_timing() { return sim()->last_timing; }

namespace {
std::atomic<int64_t> g_sim_skew{0};
}
void sim_advance(int64_t ns) { g_sim_skew.fetch_add(ns); }

unsigned sim_culling_reads() { return distance_reads.load(); }
unsigned sim_culling_writes() { return distance_writes.load(); }

void sim_update() {
    core_culling_frame(nullptr);
    static std::atomic<int64_t> t0{0};
    const int64_t now = std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now().time_since_epoch()).count();
    int64_t expect = 0;
    t0.compare_exchange_strong(expect, now);
    sim()->tick();
    core_update(sim(), now - t0.load() + 1 + g_sim_skew.load());
}

}  // namespace kvx
