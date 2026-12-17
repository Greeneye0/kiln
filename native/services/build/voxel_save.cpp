// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.build's world-save observer and v6 terrain record compaction)
// Only the server world's synchronous snapshot has both a live altar level and the locked baked reader.
// No game pointers, loaded resources or decoded terrain are retained between saves.
#include "internal.h"
#include "voxel_save.h"
#include "block_runtime.h"
#include "game_functions/build.g.h"
#include "kiln_game_enum.hpp"
#include "services/kiln_base_rules.h"
#include "../../core/src/tickstats_internal.h"
#include "nlohmann/json.hpp"
#include <chrono>
#include <exception>
#include <filesystem>
#include <fstream>

namespace kb {
namespace voxel_save {
namespace {
namespace gf = kiln::gate::functions;
using Event = gf::build::voxelSaveRecord::AfterEvent;
using Id = std::array<uint8_t, 16>;
struct Region { Id id; Box box; };
struct Zone {
    int64_t lo[3], hi[3];
    Id id;
    uint32_t altar;
    uint8_t shape, owner, abandoned, pad;
};
static_assert(sizeof(Region) == 0x30 && sizeof(Zone) == 0x48);  // kiln-game-value: sigdb build/region.size and build/zone.stride checked at boot and in begin()
template<class T> struct Array { T* data; uint64_t count, capacity; };

struct Entry {
    Box box;
    uint32_t altar;
    std::optional<Box> stock; // absent for stock, smaller or unresolved zones
};
struct SaveStep {
    uint32_t session = 0;
    uint64_t step = 0;
    bool operator==(const SaveStep&) const = default;
};
struct PassStats {
    size_t enlarged = 0;
    size_t cached = 0;
    size_t incremental = 0;
    size_t rebuilt_chunks = 0;
    size_t cold = 0;
    size_t unchanged = 0;
    std::chrono::steady_clock::duration elapsed{};
    float noted_ms = 0.0f;
};
struct Plan {
    SaveStep when;
    uint64_t epoch = 0;
    size_t next = 0;
    std::vector<Entry> records;
    PassStats stats;
};
thread_local Plan plan;
std::mutex cache_mu;
Cache cache;
std::atomic<uint64_t> reset_epoch{0};
std::atomic<bool> installed{false};
constexpr int64_t kSlowPassLogMs = 50;
constexpr float kSlowNoteMs = 50.0f;
constexpr std::string_view kVoxelSaveHoldName = "kiln-build voxel save";

const KilnTickStatsHostApi* tickstats_host() noexcept {
    if (!g_api || !g_api->service) return nullptr;
    const auto* t = static_cast<const KilnTickStatsHostApi*>(
        g_api->service(kstr(KILN_TICKSTATS_HOST_SERVICE), 1u));
    if (!t || t->header.version < 1u || t->header.size < offsetof(KilnTickStatsHostApi, note_slow) + sizeof(t->note_slow))
        return nullptr;
    return t;
}

bool has_hold_api(const KilnTickStatsHostApi* t) noexcept {
    return t && t->header.version >= 2u &&
           t->header.size >= offsetof(KilnTickStatsHostApi, leave_hold) + sizeof(t->leave_hold) &&
           t->enter_hold && t->leave_hold;
}

bool note_voxel_save_slow(const KilnTickStatsHostApi* t, float ms) noexcept {
    if (ms < kSlowNoteMs || !t || !t->note_slow) return false;
    t->note_slow(kVoxelSaveHoldName.data(), kVoxelSaveHoldName.size(), ms);
    return true;
}

struct HoldScope {
    const KilnTickStatsHostApi* table = nullptr;
    uint64_t token = 0;

    explicit HoldScope(const KilnTickStatsHostApi* t) noexcept : table(t) {
        if (has_hold_api(table)) token = table->enter_hold(kVoxelSaveHoldName.data(), kVoxelSaveHoldName.size());
    }
    ~HoldScope() noexcept {
        if (token != 0 && has_hold_api(table)) table->leave_hold(token);
    }

    HoldScope(const HoldScope&) = delete;
    HoldScope& operator=(const HoldScope&) = delete;
};

void clear_cache_and_bump_epoch() noexcept {
    reset_epoch.fetch_add(1, std::memory_order_acq_rel);
    try {
        std::lock_guard lock(cache_mu);
        cache.clear();
        reset_epoch.fetch_add(1, std::memory_order_acq_rel);
    } catch (...) {
    }
}

enum class Skip { Hook, World, List, Rules, Level, Record, Materials, Baked, Invalid, Publish, Failure, Count };
void warn(Skip reason, const char* why) {
    static std::atomic<bool> told[static_cast<size_t>(Skip::Count)]{};
    if (!told[static_cast<size_t>(reason)].exchange(true))
        KB_W("voxel save: %s; leaving the game's terrain record unchanged", why);
}

bool enabled() {
    char path[1024];
    size_t len = 0;
    if (!g_api->path || g_api->path(KILN_PATH_CONFIG, path, sizeof path, &len) != KILN_OK || len >= sizeof path)
        return true;
    std::ifstream file(std::filesystem::path(std::u8string(reinterpret_cast<const char8_t*>(path), len)) / "build.json");
    if (!file) return true;
    const auto config = nlohmann::json::parse(file, nullptr, false);
    return !config.is_object() || !config.contains("compactBaseTerrain") || config["compactBaseTerrain"] != false;
}

SaveStep save_step() {
    KilnSessionInfo info{};
    info.size = sizeof info;
    if (!tick_thread() || !F.persist || !g_api->session || g_api->session(&info) != KILN_OK ||
        !info.lifecycle || !info.worlds[KILN_WORLD_SERVER] || info.worlds[KILN_WORLD_SERVER] != server_world()) return {};
    return {info.sessions[KILN_WORLD_SERVER], info.steps[KILN_WORLD_SERVER]};
}

// kiln.content snapshots this before boot patches. Read it once for the whole list, even when
// several altar levels have the same effective size. Level zero is the unused table slot.
bool read_sizes(Sizes& sizes) {
    const auto* rules = static_cast<const KilnBaseRulesApi*>(g_api->service(kstr(KILN_BASE_RULES_SERVICE), KILN_BASE_RULES_VERSION));
    if (!rules || rules->header.size < sizeof *rules || !rules->state) return false;
    std::vector<char> text(8192);
    size_t n = 0;
    auto rc = rules->state(text.data(), text.size(), &n);
    if (rc == KILN_ERR_BUFFER_TOO_SMALL && n < 1024 * 1024) {
        text.resize(n + 1);
        rc = rules->state(text.data(), text.size(), &n);
    }
    if (rc != KILN_OK || n >= text.size()) return false;
    const auto data = nlohmann::json::parse(text.begin(), text.begin() + n, nullptr, false);
    if (!data.is_object() || !data.contains("table") || data["table"] != true ||
        !data.contains("original") || !data["original"].contains("sizes")) return false;
    const auto& rows = data["original"]["sizes"];
    if (!rows.is_array()) return false;
    for (size_t i = 1; i < sizes.size() && i < rows.size(); ++i) {
        if (!rows[i].is_array() || rows[i].size() != 3) continue;
        for (size_t a = 0; a < 3; ++a)
            if (rows[i][a].is_number()) sizes[i][a] = rows[i][a].get<float>();
    }
    return true;
}

// Level.dataStorage holds {current, maximum}. Check the reflected field and its live
// AttributeComponent header before trusting the first word (docs/re/world-status.md §9).
struct Level {
    uint32_t root;
    uint16_t offset;
    uint8_t flags, count;
    uint32_t current, maximum;
};
struct LevelLayout {
    int64_t root = 0;
    uint64_t initialized = 0;

    bool resolve() {
        namespace ge = kiln::game_enum;
        const auto* types = ge::types(g_api);
        initialized = ge::bit(types, "keen::ecs::AttributeFlags", "Initialized", 8);
        auto field = [&](const char* type, const char* name, size_t offset, size_t size) {
            uint64_t at = 0;
            uint32_t bytes = 0;
            return ge::field(types, type, name, &at, &bytes) && at == offset && bytes == size;
        };
        constexpr auto attr = "keen::ecs::AttributeComponent";
        return g_world && g_world->component && initialized &&
               g_api->constant(kstr("players/attr.level"), &root) == KILN_OK &&
               ge::type_size(types, "keen::ecs::Level") == sizeof(Level) &&
               field(attr, "rootId", offsetof(Level, root), 4) &&
               field(attr, "storageOffset", offsetof(Level, offset), 2) &&
               field(attr, "flags", offsetof(Level, flags), 1) &&
               field(attr, "storageCount", offsetof(Level, count), 1) &&
               field("keen::ecs::Level", "dataStorage", offsetof(Level, current), 8);
    }

    uint32_t read(uint32_t altar) const {
        uint32_t n = 0;
        const void* p = g_world->component(altar, ecs_hash("Level"), &n);
        Level level{};
        if (!p || n != sizeof level || !seh_copy(&level, p, n) || level.root != root ||
            level.offset != offsetof(Level, current) || level.count != 2 || !(level.flags & initialized) ||
            level.current > level.maximum) return 0;
        return level.current;
    }
};

template<class T>
bool snapshot(const void* address, std::vector<T>& out, size_t limit) {
    Array<T> a{};
    if (!address || !seh_copy(&a, address, sizeof a) || a.count > a.capacity || a.count > limit) return false;
    out.resize(a.count);
    return !a.count || (a.data && seh_copy(out.data(), a.data, a.count * sizeof(T)));
}

bool matches(const Region& region, const Zone& zone) {
    if (region.id != zone.id || !zone.altar || zone.abandoned) return false;
    for (int a = 0; a < 3; ++a)
        if (region.box.lo[a] != static_cast<float>(fixed_to_m(zone.lo[a])) ||
            region.box.hi[a] != static_cast<float>(fixed_to_m(zone.hi[a]))) return false;
    return true;
}

void begin(const void* list, const void* zones) {
    const uint64_t epoch = reset_epoch.load(std::memory_order_acquire);
    const SaveStep when = save_step();
    if (!when.session || !zones || !F.zones || !block_base_available() || L.bzs_bases < 0 ||
        L.zone_stride != sizeof(Zone) || L.zone_entity != offsetof(Zone, altar) ||
        L.zone_abandoned != offsetof(Zone, abandoned) ||
        reinterpret_cast<uintptr_t>(zones) != g_api->singleton(server_world(), kstr("BuildZoneSystem")))
        return warn(Skip::World, "server tick, zone layout or qualified baked reader unavailable");

    std::vector<Region> bases;
    std::vector<Zone> active;
    if (!snapshot(list, bases, 256) ||
        !snapshot(static_cast<const uint8_t*>(zones) + L.bzs_bases, active, 4096))
        return warn(Skip::List, "unreadable region or zone list");
    if (bases.empty()) return;
    Sizes sizes{};
    LevelLayout levels;
    if (!read_sizes(sizes)) return warn(Skip::Rules, "original altar sizes unavailable");
    if (!levels.resolve()) return warn(Skip::Level, "altar Level layout unavailable");

    // The builder emits exactly the non-abandoned zones, in list order. Require identity
    // AND bounds to agree. The later writer takes only the bounds, once per list entry.
    std::vector<Entry> entries;
    for (const auto& zone : active) {
        if (zone.abandoned) continue;
        const size_t i = entries.size();
        if (i >= bases.size() || !matches(bases[i], zone))
            return warn(Skip::List, "active altar does not match the save list");
        const auto& box = bases[i].box;
        auto stock = original_zone(box, sizes, levels.read(zone.altar));
        if (!stock) warn(Skip::Level, "altar level or stock size unavailable");
        else {
            bool enlarged = false;
            for (int a = 0; a < 3; ++a)
                if (box.lo[a] < stock->lo[a] || box.hi[a] > stock->hi[a]) enlarged = true;
            if (!enlarged) stock.reset();
        }
        entries.push_back({box, zone.altar, stock});
    }
    if (entries.size() != bases.size()) return warn(Skip::List, "unmatched base records");
    if (reset_epoch.load(std::memory_order_acquire) != epoch) return;
    plan = {when, epoch, 0, std::move(entries), {}};
}

// The save wrapper forwards VoxelWorld's copy of the baked resource table. The loader
// maps nonzero GUIDs back through a separate hash map. Require identity in BOTH directions
// before comparing raw cell indices (docs/re/build.md §16). Zero GUIDs load by index.
bool same_materials(uintptr_t editor, const void* source, View saved) {
    int64_t guids = 0, map = 0;
    if (!source || g_api->constant(kstr("build/world.material_guids"), &guids) != KILN_OK || guids <= 0 ||
        g_api->constant(kstr("build/world.material_map"), &map) != KILN_OK || map <= 0 ||
        editor > UINTPTR_MAX - std::max(guids, map) || reinterpret_cast<uintptr_t>(source) != editor + guids)
        return false;
    std::array<Id, 256> table;
    if (!seh_copy(table.data(), source, sizeof table) ||
        std::memcmp(table.data(), saved.data() + 1, sizeof table) != 0) return false;
    auto field = [&](const char* name, auto& value) {
        int64_t offset = 0;
        return g_api->constant(kstr(name), &offset) == KILN_OK && offset >= 0 &&
               editor + map <= UINTPTR_MAX - offset &&
               seh_copy(&value, reinterpret_cast<const void*>(editor + map + offset), sizeof value);
    };
    uint64_t capacity = 0;
    uint32_t count = 0;
    uintptr_t bits = 0, keys = 0, values = 0;
    if (!field("content/hmap.count", count) || !field("content/hmap.capacity", capacity) ||
        capacity > 4096 || (capacity & (capacity - 1)) || count > capacity ||
        !field("content/hmap.bits", bits) || !field("content/hmap.keys", keys) || !field("content/hmap.values", values) ||
        bits > UINTPTR_MAX - ((capacity + 63) / 64) * sizeof(uint64_t) ||
        keys > UINTPTR_MAX - capacity * sizeof(Id) || values > UINTPTR_MAX - capacity)
        return false;
    for (size_t id = 0; id < table.size(); ++id) {
        const Id& guid = table[id];
        if (guid == Id{}) continue;
        if (!count || !bits || !keys || !values) return false;
        uint32_t hash;
        std::memcpy(&hash, guid.data(), sizeof hash);
        // Match the loader's linear probing, including wraparound and holes.
        for (uint64_t probe = 0; ; ++probe) {
            if (probe == capacity) return false;
            const auto slot = (hash + probe) & (capacity - 1);
            uint64_t word;
            Id key;
            if (!seh_copy(&word, reinterpret_cast<const void*>(bits + (slot / 64) * sizeof word), sizeof word) ||
                !(word & (uint64_t{1} << (slot % 64))) ||
                !seh_copy(&key, reinterpret_cast<const void*>(keys + slot * sizeof key), sizeof key)) return false;
            if (key != guid) continue;
            uint8_t loaded;
            if (!seh_copy(&loaded, reinterpret_cast<const void*>(values + slot), sizeof loaded) || loaded != id) return false;
            break;
        }
    }
    return true;
}

struct Reader {
    uintptr_t editor;
    uint64_t columns_x, columns_z;
    bool baked(const Brick& brick, Cells& cells) const {
        // Outside the grid the ordinary reader can synthesize a sentinel, even without a column.
        if (brick[0] < 0 || brick[1] < 0 || brick[2] < 0 || uint32_t(brick[1]) >= 8192 / kBlock || // vox_grid
            uint64_t(brick[0]) >= columns_x || uint64_t(brick[2]) >= columns_z) return false;
        const int rc = block_base_brick(editor, brick.data(), cells.data(), g_owner);
        if (rc < 0) block_base_fault();
        return rc == 1;
    }
    bool decode(View payload, Cells& cells) const {
        struct Span { const void* data; uint64_t count; };
        Span src{payload.data(), payload.size()}, dst{cells.data(), cells.size()};
        uint8_t result[8]{0xff};
        const auto call = gf::build::baseBrickDecode::call(g_owner, result, &dst, &src);
        return call.ok() && call.value == result && result[0] == 0;
    }
};

// The game owns the allocation. Only shorten its used prefix, publishing count last. Keep
// the original copy until publication succeeds, including a guarded write's fault path.
bool publish(void* blob, const Array<uint8_t>& a, View original, View replacement) {
    Array<uint8_t> live{};
    if (replacement.size() > original.size() || !seh_copy(&live, blob, sizeof live) ||
        live.data != a.data || live.count != a.count || live.capacity != a.capacity) return false;
    const uint64_t n = replacement.size();
    auto* count = static_cast<uint8_t*>(blob) + offsetof(Array<uint8_t>, count);
    if (seh_copy(a.data, replacement.data(), n) && seh_copy(count, &n, sizeof n)) return true;
    if (!seh_copy(a.data, original.data(), original.size()) || !seh_copy(count, &a.count, sizeof a.count))
        KB_E("voxel save: game buffer became unwritable during rollback");
    return false;
}

void after(Event& ev) {
    if (plan.next >= plan.records.size()) return;
    const uint64_t epoch = plan.epoch;
    if (reset_epoch.load(std::memory_order_acquire) != epoch) {
        plan = {};
        return;
    }
    const size_t index = plan.next++;
    const Entry entry = plan.records[index];
    const SaveStep when = plan.when;
    Box box{};
    if (ev.unwinding() || ev.cancelled() || !ev.result() || save_step() != when ||
        !ev.box || !seh_copy(&box, ev.box, sizeof box) || !entry.box.same(box)) {
        plan = {};
        return warn(Skip::Record, "writer failed or record sequence changed");
    }

    const KilnTickStatsHostApi* const ts_host = (entry.stock || plan.stats.enlarged > 0) ? tickstats_host() : nullptr;

    struct PassFinalizer {
        uint64_t epoch;
        const KilnTickStatsHostApi* ts;
        int uncaught = std::uncaught_exceptions();
        ~PassFinalizer() {
            if (std::uncaught_exceptions() != uncaught || reset_epoch.load(std::memory_order_acquire) != epoch ||
                plan.records.empty() || plan.next != plan.records.size()) return;
            const auto& s = plan.stats;
            if (!s.enlarged) return;
            const float total_ms = std::chrono::duration<float, std::milli>(s.elapsed).count();
            if (total_ms >= kSlowNoteMs && total_ms > s.noted_ms && note_voxel_save_slow(ts, total_ms))
                plan.stats.noted_ms = total_ms;
            const auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(s.elapsed).count();
            const bool any_rebuilt = s.cold > 0 || s.incremental > 0;
            if (any_rebuilt || ms >= kSlowPassLogMs) {
                KB_I("voxel save: pass finished in %lld ms (%zu enlarged: %zu cached, %zu incremental [%zu chunks rebuilt], %zu cold, %zu unchanged)",
                     static_cast<long long>(ms), s.enlarged, s.cached, s.incremental, s.rebuilt_chunks, s.cold, s.unchanged);
            } else {
                KB_D("voxel save: pass finished in %lld ms (%zu enlarged: %zu cached, %zu incremental, %zu cold, %zu unchanged)",
                     static_cast<long long>(ms), s.enlarged, s.cached, s.incremental, s.cold, s.unchanged);
            }
        }
    } finalizer{epoch, ts_host};

    if (!entry.stock) return;
    ++plan.stats.enlarged;
    const HoldScope hold(ts_host);
    struct RecordTimer {
        const KilnTickStatsHostApi* ts;
        std::chrono::steady_clock::time_point start = std::chrono::steady_clock::now();
        ~RecordTimer() {
            const auto elapsed = std::chrono::steady_clock::now() - start;
            plan.stats.elapsed += elapsed;
            const float ms = std::chrono::duration<float, std::milli>(elapsed).count();
            if (ms >= kSlowNoteMs && ms > plan.stats.noted_ms && note_voxel_save_slow(ts, ms))
                plan.stats.noted_ms = ms;
        }
    } timer{ts_host};

    const auto* v = vox();
    void* store = nullptr;
    if (!v || v->cell != 0.5 || L.level != 6 || v->origin[0] || v->origin[1] || v->origin[2] ||
        !block_base_available() || !seh_copy(&store, reinterpret_cast<void*>(v->voxels + L.world_store), sizeof store) ||
        !store || store != ev.store) return warn(Skip::World, "voxel store or level mismatch");

    Array<uint8_t> a{};
    if (!ev.blob || !seh_copy(&a, ev.blob, sizeof a) || !a.data || a.count < header_size ||
        a.count > a.capacity || a.count > 0xa00000) return warn(Skip::Record, "invalid or oversized terrain array");
    Bytes original(a.count);
    if (!seh_copy(original.data(), a.data, a.count)) return warn(Skip::Record, "unreadable terrain");
    if (original[0] != 6) return warn(Skip::Invalid, "unsupported terrain version");
    if (!same_materials(v->voxels, ev.materials, original))
        return warn(Skip::Materials, "missing or remapped terrain materials");

    Reader reader{v->voxels, uint64_t(v->tile[0]) * v->tiles[0] / kBlock, uint64_t(v->tile[1]) * v->tiles[1] / kBlock};
    const CacheScope scope{when.session, reader.editor, reader.columns_x, reader.columns_z};
    Cache::Lookup lk;
    {
        std::lock_guard lock(cache_mu);
        lk = cache.lookup(scope, entry.box, *entry.stock, original);
    }

    auto live_guards_ok = [&] {
        if (reset_epoch.load(std::memory_order_acquire) != epoch) {
            plan = {};
            return false;
        }
        return save_step() == when && plan.when == when && block_base_available() && v->voxels == reader.editor &&
               seh_copy(&store, reinterpret_cast<void*>(reader.editor + L.world_store), sizeof store) &&
               store == ev.store && same_materials(reader.editor, ev.materials, original);
    };

    if (lk.kind == CacheHit::Tier1Exact) {
        if (lk.exact_result.status == Status::Unchanged) {
            if (!live_guards_ok()) return warn(Skip::Publish, "world or material mapping changed during compaction");
            ++plan.stats.cached;
            ++plan.stats.unchanged;
            KB_D("voxel save: record %zu (altar %u) unchanged (cached)", index, entry.altar);
            return;
        }
        if (lk.exact_result.status != Status::Compacted)
            return warn(Skip::Invalid, "v6 terrain decode or validation failed");
        if (!live_guards_ok()) return warn(Skip::Publish, "world or material mapping changed during compaction");
        if (!publish(ev.blob, a, original, lk.exact_result.bytes))
            return warn(Skip::Publish, "could not publish terrain");
        ++plan.stats.cached;
        KB_D("voxel save: compacted record %zu (altar %u), %zu -> %zu chunks (cached)",
             index, entry.altar, lk.exact_result.before, lk.exact_result.after);
        return;
    }

    std::vector<ChunkSummary> summaries;
    size_t reused_chunks = 0, rebuilt_chunks = 0;
    const auto result = compact_with_prior(original, *entry.stock, reader,
                                           lk.kind == CacheHit::Tier2Chunk ? &lk.prior_chunks : nullptr,
                                           summaries, reused_chunks, rebuilt_chunks);
    if (result.status == Status::Unresolved) return warn(Skip::Baked, "baked brick unavailable");
    if (result.status != Status::Compacted && result.status != Status::Unchanged)
        return warn(Skip::Invalid, "v6 terrain decode or validation failed");
    if (!live_guards_ok()) return warn(Skip::Publish, "world or material mapping changed during compaction");
    if (result.status == Status::Compacted && !publish(ev.blob, a, original, result.bytes))
        return warn(Skip::Publish, "could not publish terrain");

    if (lk.cacheable) {
        std::lock_guard lock(cache_mu);
        cache.commit(scope, lk.generation, lk.region, lk.original_size, lk.record_digest, result, std::move(summaries));
    }

    if (lk.kind == CacheHit::Tier2Chunk) {
        ++plan.stats.incremental;
        plan.stats.rebuilt_chunks += rebuilt_chunks;
    } else {
        ++plan.stats.cold;
    }
    if (result.status == Status::Unchanged) {
        ++plan.stats.unchanged;
        KB_D("voxel save: record %zu (altar %u) unchanged (%s)",
             index, entry.altar, lk.kind == CacheHit::Tier2Chunk ? "incremental" : "cold");
        return;
    }
    if (lk.kind == CacheHit::Tier2Chunk) {
        KB_I("voxel save: compacted record %zu (altar %u), %zu -> %zu chunks (incremental: %zu reused, %zu rebuilt)",
             index, entry.altar, result.before, result.after, reused_chunks, rebuilt_chunks);
    } else {
        KB_I("voxel save: compacted record %zu (altar %u), %zu -> %zu chunks",
             index, entry.altar, result.before, result.after);
    }
}
} // namespace
} // namespace voxel_save

void voxel_save_reset() noexcept {
    voxel_save::clear_cache_and_bump_epoch();
    if (voxel_save::installed) voxel_save::plan = {};
}

void voxel_save_reset_plan() noexcept {
    if (voxel_save::installed) voxel_save::plan = {};
}

void voxel_save_world_closed() noexcept {
    voxel_save::clear_cache_and_bump_epoch();
    if (voxel_save::installed) voxel_save::plan = {};
}

void voxel_save_begin(const void* list, const void* zones) noexcept {
    using namespace voxel_save;
    if (!installed) return;
    plan = {};
    try {
        begin(list, zones);
    } catch (...) {
        warn(Skip::Failure, "could not prepare the save list");
    }
}

void voxel_save_install(bool world_site) {
    using namespace voxel_save;
    try {
        if (!enabled()) return KB_I("voxel save: off by kiln/config/build.json (compactBaseTerrain: false)");
        if (!world_site || !gf::build::voxelSaveRecord::is_resolved())
            return warn(Skip::Hook, "build/VoxelSaveRecord or world-save site unresolved");
        auto sub = gf::build::voxelSaveRecord::after(g_owner, [](Event& ev) {
            try { after(ev); }
            catch (...) {
                plan = {};
                warn(Skip::Failure, "terrain compaction interrupted");
            }
        }, 0, 0, "build/VoxelSaveRecord");
        if (!sub) return warn(Skip::Hook, "could not hook build/VoxelSaveRecord");
        (void)sub.detach();
        installed = true;
        KB_I("voxel save: enlarged altar terrain compaction on (kiln/config/build.json compactBaseTerrain)");
    } catch (...) {
        warn(Skip::Failure, "could not install terrain compaction");
    }
}
} // namespace kb
