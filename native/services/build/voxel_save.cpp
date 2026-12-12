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
#include "nlohmann/json.hpp"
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
struct Plan {
    uint64_t session = 0;
    size_t next = 0;
    std::vector<Entry> records;
};
thread_local Plan plan;
bool installed = false;

enum class Skip { World, List, Rules, Level, Record, Baked, Invalid, Publish, Failure, Count };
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

uint64_t session() {
    KilnSessionInfo info{};
    info.size = sizeof info;
    if (!tick_thread() || !F.persist || !g_api->session || g_api->session(&info) != KILN_OK ||
        !info.lifecycle || !info.worlds[KILN_WORLD_SERVER]) return 0;
    return info.sessions[KILN_WORLD_SERVER];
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
    const uint64_t id = session();
    if (!id || !zones || !F.zones || !block_base_available() || L.bzs_bases < 0 ||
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
    plan = {id, 0, std::move(entries)};
}

struct Reader {
    uintptr_t editor;
    bool baked(const Brick& brick, Cells& cells) const {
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
    const size_t index = plan.next++;
    const Entry entry = plan.records[index];
    Box box{};
    if (ev.unwinding() || ev.cancelled() || !ev.result() || session() != plan.session ||
        !ev.box || !seh_copy(&box, ev.box, sizeof box) || !entry.box.same(box)) {
        plan = {};
        return warn(Skip::Record, "writer failed or record sequence changed");
    }
    if (!entry.stock) return;
    const auto* v = vox();
    void* store = nullptr;
    if (!v || v->cell != 0.5 || L.level != 6 || v->origin[0] || v->origin[1] || v->origin[2] ||
        !block_base_available() || !seh_copy(&store, reinterpret_cast<void*>(v->voxels + L.world_store), sizeof store) ||
        !store || store != ev.store) return warn(Skip::World, "voxel store or level mismatch");

    Array<uint8_t> a{};
    if (!ev.blob || !seh_copy(&a, ev.blob, sizeof a) || !a.data || a.count < header_size ||
        a.count > a.capacity || a.count > 0xa00000) return warn(Skip::Record, "invalid or oversized terrain array");
    Bytes original(a.count);
    std::array<uint8_t, header_size - 1> materials;
    if (!seh_copy(original.data(), a.data, a.count) || !ev.materials ||
        !seh_copy(materials.data(), ev.materials, materials.size()) ||
        !std::equal(materials.begin(), materials.end(), original.begin() + 1))
        return warn(Skip::Record, "unreadable terrain or material table mismatch");
    Reader reader{v->voxels};
    const auto result = compact(original, *entry.stock, reader);
    if (result.status == Status::Unchanged) return;
    if (result.status == Status::Unresolved) return warn(Skip::Baked, "baked brick unavailable");
    if (result.status != Status::Compacted) return warn(Skip::Invalid, "v6 terrain decode or validation failed");
    if (!publish(ev.blob, a, original, result.bytes)) return warn(Skip::Publish, "could not publish terrain");
    KB_I("voxel save: compacted record %zu (altar %u), %zu -> %zu chunks", index, entry.altar, result.before, result.after);
}
} // namespace
} // namespace voxel_save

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
            return warn(Skip::World, "build/VoxelSaveRecord or world-save site unresolved");
        auto sub = gf::build::voxelSaveRecord::after(g_owner, [](Event& ev) {
            try { after(ev); }
            catch (...) {
                plan = {};
                warn(Skip::Failure, "terrain compaction interrupted");
            }
        }, 0, 0, "build/VoxelSaveRecord");
        if (!sub) return warn(Skip::World, "could not hook build/VoxelSaveRecord");
        (void)sub.detach();
        installed = true;
        KB_I("voxel save: enlarged altar terrain compaction on (kiln/config/build.json compactBaseTerrain)");
    } catch (...) {
        warn(Skip::Failure, "could not install terrain compaction");
    }
}
} // namespace kb
