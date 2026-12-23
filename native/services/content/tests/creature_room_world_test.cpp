// SPDX-License-Identifier: MIT
// kiln.content, host test: the reader behind the creature room line (gamedata_creature_room.cpp, the real file) over made-up
// worlds: a template table and an action sequence map with the game's layout, mods that own what they added, and what the
// template room (its bridge) and the sequence room (clones_sequence_room) say of that world. creature_room_test.cpp has the
// words; this one has what reaches them: the line in kiln.log and the two budgets mods read, `Expanded` included, when both
// lists are bigger, when a growth is refused with no count changed, when neither or only one is bigger.
#include <windows.h>

#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <set>
#include <string>
#include <vector>

#include "../gamedata_creature_room.cpp"

namespace {

int g_failed = 0;
void check(bool ok, const std::string& what) {
    if (!ok) std::printf("FAIL %s\n", what.c_str()), ++g_failed;
}
void same(const std::string& got, const std::string& want, const std::string& what) {
    if (got != want) std::printf("FAIL %s\n  got:  %s\n  want: %s\n", what.c_str(), got.c_str(), want.c_str()), ++g_failed;
}

using Id = std::array<uint8_t, 16>;
constexpr uint32_t kMod = 0x80000000u, kSequence = 0x10000000u;  // bits of a GUID's number: a mod's, a sequence's
constexpr uint32_t kGameTemplates = 12454, kGameSequences = 2170;  // Patch #2
constexpr uint32_t kTemplateType = 0x11, kSequenceType = 0x22;
Id make_id(uint32_t n) {
    Id g{};
    std::memcpy(g.data(), &n, sizeof n);
    g[15] = 0x5a;
    return g;
}

constexpr size_t kStorage = 0x40, kArray = 0x280, kCount = 8, kCap = 0x10, kRecord = 0xa8;
template <class T>
void put(std::vector<uint8_t>& b, size_t at, T v) {
    std::memcpy(&b[at], &v, sizeof v);
}

// A world: `templates` and `sequences` are the mods' (the game's own come on top), the first `bears` of each the mod bears',
// the rest the mod ants'.
struct World {
    std::vector<uint8_t> world = std::vector<uint8_t>(0x100), registry = std::vector<uint8_t>(0x500), infos, header = std::vector<uint8_t>(0x80);
    std::vector<uint64_t> bits;
    std::vector<uint32_t> keys;
    std::vector<Id> template_ids, sequence_ids;
    uint32_t bears_t, bears_s;

    World(uint32_t templates, uint32_t bt, uint64_t places, uint32_t sequences, uint32_t bs, uint64_t slots)
        : bits(static_cast<size_t>((slots + 63) / 64)), keys(static_cast<size_t>(slots)), bears_t(bt), bears_s(bs) {
        for (uint32_t i = 0; i < kGameTemplates; ++i) template_ids.push_back(make_id(i + 1));
        for (uint32_t i = 0; i < templates; ++i) template_ids.push_back(make_id(kMod | i));
        for (uint32_t i = 0; i < kGameSequences; ++i) sequence_ids.push_back(make_id(kSequence | i));
        for (uint32_t i = 0; i < sequences; ++i) sequence_ids.push_back(make_id(kMod | kSequence | i));
        infos.resize(template_ids.size() * kRecord, 0xee);
        for (size_t i = 0; i < template_ids.size(); ++i) std::memcpy(&infos[i * kRecord], template_ids[i].data(), 16);
        put(world, kStorage, reinterpret_cast<uintptr_t>(registry.data()));
        put(registry, kArray, reinterpret_cast<uintptr_t>(infos.data()));
        put(registry, kArray + kCount, uint64_t{template_ids.size()});
        put(registry, kArray + kCap, places);
        std::set<uint32_t> seen;
        for (const Id& g : sequence_ids) {
            const uint32_t key = kc::fnv1a(g.data(), g.size());
            check(seen.insert(key).second, "the made-up sequences have different ids");
            uint64_t at = key & (slots - 1);
            while ((bits[static_cast<size_t>(at >> 6)] >> (at & 63)) & 1) at = (at + 1) & (slots - 1);
            bits[static_cast<size_t>(at >> 6)] |= 1ull << (at & 63);
            keys[static_cast<size_t>(at)] = key;
        }
        put(header, 0x10, slots);
        put(header, 0x54, static_cast<uint32_t>(sequence_ids.size()));
        put(header, 0x08, reinterpret_cast<uintptr_t>(bits.data()));
        put(header, 0x28, reinterpret_cast<uintptr_t>(keys.data()));
    }
    uintptr_t address() const { return reinterpret_cast<uintptr_t>(world.data()); }
    uintptr_t storage() const { return reinterpret_cast<uintptr_t>(registry.data()); }
};

const World* g_now = nullptr;           // the world kiln.content serves
uintptr_t g_larger = 0;                 // the storage that has Kiln's larger template table
kc::gd::SequenceRoom g_sequence_room;   // what the sequence room says of that world
std::vector<std::string> g_info, g_warnings;
KilnApi g_fake{};
KilnAssetsApi g_assets{};

bool on_larger(uintptr_t storage) { return g_larger && storage == g_larger; }

}  // namespace

// ---- what gamedata_creature_room.cpp asks of the rest of kiln.content ----------------------------------------------------
namespace kc {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
Engine E{};
uintptr_t active_world() { return g_now ? g_now->address() : 0; }
uint32_t active_kind() { return KILN_WORLD_SERVER; }
bool rd(uintptr_t at, void* out, size_t n) {
    if (!at) return false;
    std::memcpy(out, reinterpret_cast<const void*>(at), n);
    return true;
}
uint32_t fnv1a(const void* data, size_t n) {
    uint32_t h = 2166136261u;
    for (size_t i = 0; i < n; ++i) h = (h ^ static_cast<const uint8_t*>(data)[i]) * 16777619u;
    return h;
}
std::string guid_text(const uint8_t g[16]) {
    std::string s;
    char b[4];
    for (int i = 0; i < 16; ++i) std::snprintf(b, sizeof b, "%02x", g[i]), s += b;
    return s;
}
bool guid_parse(const std::string&, uint8_t*) { return false; }
std::string lower(std::string s) { return s; }
void logf(int level, const char* fmt, ...) {
    char b[2048];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    (level == KILN_LOG_WARN ? g_warnings : g_info).emplace_back(b);
}
const KilnAssetsApi* assets_api() { return &g_assets; }
std::vector<std::filesystem::path> mod_folder_list() { return {}; }  // a mod is named by its id then

namespace gd {
const TType* type_named(const std::string& name) {
    static const auto make = [](uint32_t hash) {
        TType t;
        t.hash = hash;
        return t;
    };
    static const TType templates = make(kTemplateType), sequences = make(kSequenceType);
    return name == "keen::ecs::TemplateResource" ? &templates : name == "keen::actor::ActorSequenceResource" ? &sequences : nullptr;
}
bool res_list(uint32_t type, std::vector<std::array<uint8_t, 16>>* guids) {
    *guids = type == kTemplateType ? g_now->template_ids : g_now->sequence_ids;
    return true;
}
std::map<std::array<uint8_t, 16>, CreatureDef> creature_defs(uint32_t section) {
    const bool t = section == KILN_GD_TEMPLATES;
    const std::vector<Id>& all = t ? g_now->template_ids : g_now->sequence_ids;
    const size_t game = t ? kGameTemplates : kGameSequences, bears = t ? g_now->bears_t : g_now->bears_s;
    std::map<std::array<uint8_t, 16>, CreatureDef> out;
    for (size_t i = game; i < all.size(); ++i) out[all[i]].mod = i - game < bears ? "bears" : "ants";
    return out;
}
uintptr_t creature_sequence_map(uintptr_t world) {
    return g_now && world == g_now->address() ? reinterpret_cast<uintptr_t>(g_now->header.data()) : 0;
}
SequenceRoom clones_sequence_room(uintptr_t) { return g_sequence_room; }
bool loader_additions(std::map<std::string, std::string>*, std::map<std::string, std::string>*) { return true; }
}  // namespace gd
}  // namespace kc

namespace {

void make_process() {
    g_fake.size = sizeof g_fake;
    g_fake.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        const std::string n(name.ptr, name.len);
        if (n == "world.storage") *out = static_cast<int64_t>(kStorage);
        else if (n == "gamedata/tmpl.array") *out = static_cast<int64_t>(kArray);
        else if (n == "gamedata/tarr.count") *out = static_cast<int64_t>(kCount);
        else if (n == "gamedata/tarr.cap") *out = static_cast<int64_t>(kCap);
        else if (n == "gamedata/tinfo.size") *out = static_cast<int64_t>(kRecord);
        else return KILN_ERR_NOT_FOUND;
        return KILN_OK;
    };
    g_fake.service = [](KilnStr, uint32_t) -> const void* { return nullptr; };
    g_fake.on_world_thread = [](uint32_t) -> bool { return true; };
    kc::g_api = &g_fake;
    g_assets.header.size = sizeof g_assets;
    g_assets.resource_is_new = [](const KilnAssetKey* key) -> int32_t {
        uint32_t n = 0;
        std::memcpy(&n, key->guid, sizeof n);
        return n & kMod ? 1 : 0;
    };
    kc::gd::template_room::bridge().larger.store(&on_larger);
}

// The world's steps until its counts have held and were told.
void steps() {
    static uint64_t step = 17;
    g_info.clear(), g_warnings.clear();
    for (int i = 0; i < 3; ++i, step += 25) kc::gd::creature_room_tick(step);
}
std::string told() { return g_info.size() == 1 ? g_info[0] : std::to_string(g_info.size()) + " lines"; }

void budget(uint32_t section, uint32_t capacity, uint32_t game, uint32_t mods, bool expanded, const std::string& what) {
    KilnCapacityInfo b{};
    b.size = sizeof b;
    kc::gd::creature_budget(section, &b);
    check(b.readiness == KILN_CAPACITY_VALID && b.capacity == capacity && b.game_used == game && b.kiln_used == mods && b.reserved == 0,
          what + ": capacity " + std::to_string(b.capacity) + ", game " + std::to_string(b.game_used) + ", mods " + std::to_string(b.kiln_used));
    check(((b.flags & KILN_CAPACITY_EXPANDED) != 0) == expanded, what + (expanded ? ": is Expanded" : ": is not Expanded"));
}
uint32_t readiness(uint32_t section) {
    KilnCapacityInfo b{};
    b.size = sizeof b;
    kc::gd::creature_budget(section, &b);
    return b.readiness;
}

constexpr uint64_t kGrowsTo = 8388608;

void both_bigger_then_refused() {
    const World w(1000, 900, 16384, 5000, 4800, 16384);
    g_now = &w, g_larger = w.storage(), g_sequence_room = {kGrowsTo, true};
    steps();
    same(told(),
         "creature room: mods use 1,000 of the 3,930 templates the larger table leaves free (bears 900, ants 100); 2,930 left; mods use "
         "5,000 action sequences (bears 4,800, ants 200); Kiln makes the list bigger when they need more",
         "both bigger: what kiln.log gets");
    check(g_warnings.empty(), "both bigger: no warning");
    budget(KILN_GD_TEMPLATES, 16384, kGameTemplates, 1000, true, "both bigger: templates");
    budget(KILN_GD_SEQUENCES, static_cast<uint32_t>(kGrowsTo), kGameSequences, 5000, true, "both bigger: sequences");
    check(kc::gd::g_creature_users != nullptr, "refusals can ask who uses the room");
    if (kc::gd::g_creature_users)
        same(kc::gd::g_creature_users(w.address(), KILN_GD_SEQUENCES), "; used by bears 4,800, ants 200", "a refusal names the users");
    steps();
    check(g_info.empty() && g_warnings.empty(), "nothing changed: nothing said");

    // The next growth is refused and no count changes: it is told, and the list is still Kiln's bigger one.
    g_sequence_room = {0, true};
    steps();
    same(told(),
         "creature room: mods use 1,000 of the 3,930 templates the larger table leaves free (bears 900, ants 100); 2,930 left; mods use "
         "5,000 of the 6,022 action sequences the larger table leaves free (bears 4,800, ants 200); 1,022 left",
         "a refused growth is told with no count changed");
    budget(KILN_GD_SEQUENCES, 8192, kGameSequences, 5000, true, "a refused growth: sequences");
    g_now = nullptr;
    kc::gd::creature_room_reset();
    check(readiness(KILN_GD_TEMPLATES) == KILN_CAPACITY_NOT_READY && readiness(KILN_GD_SEQUENCES) == KILN_CAPACITY_NOT_READY,
          "between worlds no budget is known");
}

// The next world of the process has the game's own tables: nothing of the last one stays.
void neither_bigger() {
    const World w(312, 312, 13000, 100, 100, 8192);
    g_now = &w, g_larger = 0, g_sequence_room = {kGrowsTo, false};
    steps();
    same(told(),
         "creature room: mods use 312 of the 546 templates the game leaves free (bears 312); 234 left; mods use 100 action sequences "
         "(bears 100); Kiln makes the list bigger when they need more",
         "neither bigger");
    budget(KILN_GD_TEMPLATES, 13000, kGameTemplates, 312, false, "neither bigger: templates");
    budget(KILN_GD_SEQUENCES, static_cast<uint32_t>(kGrowsTo), kGameSequences, 100, false, "neither bigger: sequences");
    g_now = nullptr;
    kc::gd::creature_room_reset();
}

// Only the template table is bigger, and the list cannot grow here.
void templates_only() {
    const World w(1000, 1000, 16384, 100, 100, 8192);
    g_now = &w, g_larger = w.storage(), g_sequence_room = {0, false};
    steps();
    same(told(),
         "creature room: mods use 1,000 of the 3,930 templates the larger table leaves free (bears 1,000); 2,930 left; mods use 100 of the "
         "1,926 action sequences the game leaves free (bears 100); 1,826 left",
         "only the template table bigger");
    budget(KILN_GD_TEMPLATES, 16384, kGameTemplates, 1000, true, "templates only: templates");
    budget(KILN_GD_SEQUENCES, 4096, kGameSequences, 100, false, "templates only: sequences");
    g_now = nullptr;
    kc::gd::creature_room_reset();
}

}  // namespace

int main() {
    make_process();
    check(kc::gd::creature_room_boot(), "the made-up build has the template table");
    both_bigger_then_refused();
    neither_bigger();
    templates_only();
    if (g_failed) {
        std::printf("creature-room-world-test: %d FAILED\n", g_failed);
        return 1;
    }
    std::printf("creature-room-world-test: ok\n");
    return 0;
}
