// SPDX-License-Identifier: MIT
// kiln.content gamedata, host test: the room of Kiln's copy of the game's buff collection (chapter 17.2).
// Compiles the real gamedata_clones.cpp over a made-up collection in one arena of this process (so every self-relative
// offset reaches), with a near allocator that can refuse: the 4,096-clone reservation, its 1,024 fallback, a refusal
// of both, the checked sizes, the map the game's own lookup reads (an emulation of getBuffType, server 0x933700), the
// slot checks (full, id 0, a game buff's id, two clones with one id) and a header that cannot be allocated.
// Where the copy and its header land is tested on the real near allocator (near_real.h).
// Game-memory paths this test does not take are discarded at link time (buffroom_test.sh).
#include <windows.h>
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cctype>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <set>
#include <unordered_set>
#include "../gamedata.h"
#include "services/kiln_capacity_util.hpp"  // libstdc++'s fstream has its own __try: parsed before the macro below
#undef __try
#define __try if (true)
#define __except(x) else if (false)
inline long long _InterlockedOr64(volatile long long* p, long long v) { auto old = *p; *p = old | v; return old; }
inline long long _InterlockedExchange64(volatile long long* p, long long v) { auto old = *p; *p = v; return old; }
#include "../gamedata_clones.cpp"
#include "near_real.h"

#include <cstdarg>
#include <stdexcept>
#include <string>

namespace {
// One arena for the made-up game data and everything the near allocator hands out: offsets between them stay small.
alignas(64) uint8_t g_arena[48u << 20];
uint8_t* g_arena_at = g_arena;  // where arena() takes from: the tests about placement put the game data elsewhere
size_t g_arena_size = sizeof g_arena;
fake::RealNear* g_near_real = nullptr;  // set where a test is about where memory lands: the real allocator
size_t g_arena_used = 0;
size_t g_alloc_limit = SIZE_MAX;  // near_alloc refuses a request larger than this
uint32_t g_alloc_fail_after = UINT32_MAX;  // ... and every request after this many
uint32_t g_allocs = 0;
uint8_t* arena(size_t n) {
    const size_t at = (g_arena_used + 15) & ~size_t(15);
    if (at + n > g_arena_size) throw std::runtime_error("test arena full");
    g_arena_used = at + n;
    std::memset(g_arena_at + at, 0, n);
    return g_arena_at + at;
}
std::string g_last_log;
std::string g_last_error;
uint32_t g_room_errors = 0;
}  // namespace

namespace kc {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
StoreMutex g_store;
StoreMutex& store_mutex() { return g_store; }
bool rd(uintptr_t p, void* out, size_t n) {
    if (!p) return false;
    std::memcpy(out, reinterpret_cast<void*>(p), n);
    return true;
}
uint32_t fnv1a(const void* p, size_t n) {
    uint32_t h = 2166136261u;
    for (size_t i = 0; i < n; i++) h = (h ^ static_cast<const uint8_t*>(p)[i]) * 16777619u;
    return h;
}
std::string lower(std::string s) {  // as code_frontend.cpp's
    for (char& c : s) c = static_cast<char>(c >= 'A' && c <= 'Z' ? c - 'A' + 'a' : c);
    return s;
}
std::string guid_text(const uint8_t* g) {  // the game's byte order, as content.cpp writes it
    char b[40];
    std::snprintf(b, sizeof b, "%08x-%04x-%04x-%02x%02x-%02x%02x%02x%02x%02x%02x", static_cast<unsigned>(g[0] | g[1] << 8 | g[2] << 16 | uint32_t{g[3]} << 24),
                  static_cast<unsigned>(g[4] | g[5] << 8), static_cast<unsigned>(g[6] | g[7] << 8), g[8], g[9], g[10], g[11], g[12], g[13], g[14],
                  g[15]);
    return b;
}
std::string owner_label(KilnOwner) { return "mod test"; }
void logf(int level, const char* fmt, ...) {
    char b[1024];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    g_last_log = b;
    if (level == KILN_LOG_ERROR && g_last_log.find("no near memory") != std::string::npos) {
        g_last_error = b;
        ++g_room_errors;
    }
    if (std::getenv("BUFFROOM_LOG")) std::fprintf(stderr, "log: %s\n", b);
}
void* near_alloc(uintptr_t target, size_t n) {
    if (g_near_real) return g_near_real->alloc(target, n);
    if (n > g_alloc_limit || ++g_allocs > g_alloc_fail_after) return nullptr;
    return arena(n);
}
void* near_alloc_between(uintptr_t target, uintptr_t lo, uintptr_t hi, size_t n) {
    return g_near_real ? g_near_real->between(target, lo, hi, n) : near_alloc(target, n);
}
void near_alloc_add(uintptr_t, size_t) {}
namespace gd {
TType coll_type, map_type, buff_type, perk_type, buff_id, text_ref, record_array, bucket_array, key_array, value_array, list_type;
const TType* TField::type() const {
    const TType* types[] = {nullptr, &map_type, &buff_id, &text_ref, &record_array, &bucket_array, &key_array, &value_array, &list_type};
    return type_rec < std::size(types) ? types[type_rec] : nullptr;
}
const TType* TType::resolved() const { return this; }
const TType* TType::inner() const { return nullptr; }
const TField* TType::field(const std::string& n) const {
    for (const TField& f : fields)
        if (f.name == n) return &f;
    return nullptr;
}
GRegistry buffs;
GRegistry& greg(uint32_t) { return buffs; }
const TType* type_named(const std::string& n) {
    if (n == "keen::BuffType") return &buff_type;
    if (n == "keen::Perk") return &perk_type;
    return n == "keen::BuffTypeCollectionResource" ? &coll_type : nullptr;
}
bool g_res_ready = true;
uintptr_t g_coll = 0;
bool res_list(uint32_t, std::vector<std::array<uint8_t, 16>>* out) {
    if (!g_res_ready) return false;
    out->assign(1, std::array<uint8_t, 16>{1});
    return true;
}
uintptr_t g_perk = 0;
uintptr_t res_data(const uint8_t*, uint32_t type, uint64_t* size) {
    if (!g_res_ready) return 0;
    if (g_perk && type == perk_type.hash) {
        if (size) *size = perk_type.size;
        return g_perk;
    }
    if (size) *size = g_arena_used;
    return g_coll;
}
bool blob_array(uintptr_t addr, uintptr_t* data, uint32_t* count) {
    int32_t rel = 0;
    std::memcpy(&rel, reinterpret_cast<void*>(addr), 4);
    std::memcpy(count, reinterpret_cast<void*>(addr + 4), 4);
    *data = rel ? addr + rel : 0;
    return true;
}
}  // namespace gd

// ---- the definition path (clones_define, register_def, gd_pack_add): what the buff path needs works, the rest throws ----
[[noreturn]] void unreachable(const char* what) { throw std::logic_error(std::string("the buff path reached ") + what); }
void StoreMutex::lock() { m_.lock(); }
void StoreMutex::unlock() { m_.unlock(); }
PhaseTimer::PhaseTimer(Phase) {}
PhaseTimer::~PhaseTimer() {}
LayerModScope::LayerModScope(const std::string&) {}
LayerModScope::~LayerModScope() {}
bool guid_parse(const std::string& s, uint8_t out[16]) {
    unsigned a, b, c, d[8];
    if (s.size() != 36 || std::sscanf(s.c_str(), "%8x-%4x-%4x-%2x%2x-%2x%2x%2x%2x%2x%2x", &a, &b, &c, &d[0], &d[1], &d[2], &d[3], &d[4],
                                      &d[5], &d[6], &d[7]) != 11)
        return false;
    const uint32_t aa = a;
    const uint16_t bb = b, cc = c;
    std::memcpy(out, &aa, 4);
    std::memcpy(out + 4, &bb, 2);
    std::memcpy(out + 6, &cc, 2);
    for (int i = 0; i < 8; ++i) out[8 + i] = static_cast<uint8_t>(d[i]);
    return true;
}
bool g_test_field_cache = false, g_field_error = false;
uint32_t g_field_puts = 0, g_field_flushes = 0;
uint64_t g_failed_flushes = 0;
uint64_t store_failed_flush_revision() { return g_failed_flushes; }
uintptr_t g_test_world = 0;
uintptr_t active_world() { return g_test_world; }
uint32_t active_kind() { return KILN_WORLD_SERVER; }
Engine E{};
const KilnAssetsApi* assets_api() { return nullptr; }
bool map_read(uintptr_t, std::vector<uint32_t>*, std::vector<uint64_t>*) { return false; }
const Entry* Registry::lookup(const std::string&) const { unreachable("Registry::lookup"); }
Registry& reg(uint32_t) { unreachable("reg"); }
const Field* Schema::find(const std::string&) const { unreachable("Schema::find"); }
bool store_drop(KilnOwner, uintptr_t) { return false; }
size_t store_flush(std::string*) { if (g_test_field_cache) ++g_field_flushes; return 0; }
void store_for_each(const std::function<void(uintptr_t, const Slot&)>&) {}
void store_originals(uintptr_t, size_t, uint8_t*) {}
std::string data_dir() {
    const char* out = std::getenv("KILN_OUT");
    return std::string(out ? out : ".") + "/content-tests/buffroom-data";
}
void set_owner_label(KilnOwner, const std::string&) {}
namespace gd {
bool g_test_ready = true;
bool gd_ready() { return g_test_ready; }
uint32_t g_after = 0;
void after_changes() { ++g_after; }
uint32_t apply_value(KilnOwner, uint64_t, uint32_t, const GEntry&, const std::string&, const gjson&, const std::string&,
                     std::vector<std::string>* errors) {
    if (!g_test_field_cache) return 0;
    ++g_field_puts;
    if (g_field_error) { errors->push_back("injected field failure"); return 0; }
    return 1;
}
void forget_added(KilnOwner, uintptr_t) {}
void forget_named_ids(KilnOwner) {}
void GRegistry::add(GEntry e) {
    by_id[e.id] = static_cast<uint32_t>(entries.size());
    by_name[e.name] = static_cast<uint32_t>(entries.size());
    entries.push_back(std::move(e));
}
void GRegistry::rename(uint32_t, const std::string&) { unreachable("GRegistry::rename"); }
const GEntry* GRegistry::get(uint32_t id) const {
    auto it = by_id.find(id);
    return it == by_id.end() ? nullptr : &entries[it->second];
}
const GEntry* GRegistry::lookup(const std::string& key) const {
    if (auto it = by_name.find(key); it != by_name.end()) return &entries[it->second];
    if (key.rfind("0x", 0) == 0) return get(static_cast<uint32_t>(std::stoul(key.substr(2), nullptr, 16)));
    return nullptr;
}
bool resolve(Root, Node, const std::string&, std::vector<Resolved>*, std::string*, bool*) { unreachable("resolve"); }
bool res_ready() { return g_res_ready; }
const char* section_name(uint32_t) { return "buffs"; }
void sequence_clone_entries(GRegistry&, const uint8_t*, const std::string&, uintptr_t, uint32_t, size_t) { unreachable("sequences"); }
const TType* type_hash(uint32_t) { return nullptr; }
}  // namespace gd
}  // namespace kc
extern "C" void kc_nc_set_texts(uint32_t, const char*, size_t) {}
extern "C" void kc_nc_set_text_fallback(uint32_t, uint32_t) {}

namespace {
using namespace kc::gd;
int checks = 0, failures = 0;
void check(bool yes, const std::string& what) {
    ++checks;
    if (!yes) {
        ++failures;
        std::printf("FAIL %s\n", what.c_str());
    }
}

constexpr uint32_t kGameBuffs = 274, kStride = 184, kBuckets0 = 512;

// The game's collection: 274 records of 184 bytes (buffTypeId at +0), a map of 512 buckets, as the game has it.
void make_game() {
    g_arena_used = 0;
    g_allocs = 0;
    g_alloc_limit = SIZE_MAX;
    g_alloc_fail_after = UINT32_MAX;
    BM.~BuffMirror();
    new (&BM) BuffMirror();
    coll_type = TType{};
    coll_type.name = "keen::BuffTypeCollectionResource";
    coll_type.size = 32;
    coll_type.hash = 0x1be67cef;
    coll_type.fields = {TField{"buffMap", 1, 0}, TField{"buffs", 0, 0x18}};
    map_type = TType{};
    map_type.fields = {TField{"entries", 0, 0}, TField{"keys", 0, 8}, TField{"values", 0, 0x10}};
    buff_type = TType{};
    buff_type.size = kStride;
    buff_type.fields = {TField{"buffTypeId", 0, 0}};
    buffs = GRegistry{};
    buffs.type = &buff_type;
    buffs.available = true;
    uint8_t* coll = arena(32);
    uint8_t* recs = arena(size_t(kGameBuffs) * kStride);
    uint8_t* entries = arena(size_t(kBuckets0) * 8);
    for (uint32_t i = 0; i < kGameBuffs; ++i) {
        const uint32_t id = 0x9e3779b9u * (i + 1);
        std::memcpy(recs + size_t(i) * kStride, &id, 4);
    }
    auto blob = [&](size_t field, const uint8_t* data, uint32_t n) {
        const int32_t rel = static_cast<int32_t>(data - (coll + field));
        std::memcpy(coll + field, &rel, 4);
        std::memcpy(coll + field + 4, &n, 4);
    };
    blob(0, entries, kBuckets0);
    blob(0x18, recs, kGameBuffs);
    g_coll = reinterpret_cast<uintptr_t>(coll);
}

uint32_t room() { return BM.cap - BM.n; }

void test_room() {
    std::string err;
    make_game();
    check(mirror_init(&err), "the reservation succeeds when near memory has it: " + err);
    check(room() == 4096, "the room is 4,096 clones (it is " + std::to_string(room()) + ")");
    check(BM.n == kGameBuffs, "the game's 274 records are mirrored");

    make_game();
    g_alloc_limit = size_t(kGameBuffs + 1024) * kStride;  // near memory has room for the fallback only
    err.clear();
    check(mirror_init(&err), "a refused 4,096 reservation falls back: " + err);
    check(room() == 1024, "the fallback room is 1,024 clones (it is " + std::to_string(room()) + ")");

    make_game();
    g_alloc_limit = 64;  // nothing fits
    err.clear();
    check(!mirror_init(&err), "no reservation at all: no copy");
    check(err.find("no memory near the buff collection") != std::string::npos, "and the reason says so: " + err);
}
void use_real_near(fake::RealNear* real) {  // make_game's data at fake::kGameData; null: back to the arena
    g_near_real = real;
    g_arena_at = real ? reinterpret_cast<uint8_t*>(fake::kGameData) : g_arena;
    g_arena_size = real ? size_t{1} << 20 : sizeof g_arena;
}

uintptr_t game_lookup(uintptr_t coll, uint32_t id, uint32_t stride, bool* index_eq_count = nullptr);

// Lab 67 (a Windows server start, 33.30): the copy of the records was in the piece below the game's data, 1.7 GB away, and its
// header, placed near the game's data as well, more than 2 GB from the records it points at. Here it would go to the piece above.
void test_header_reaches_the_records() {
    fake::RealNear real;
    const uintptr_t g = fake::kGameData, below = g - fake::kBelow;
    const size_t records = size_t(kGameBuffs + kBuffRoomExpanded) * kStride;
    // a piece above the data, a piece below holding exactly the records, and more room beside that one
    if (!real.map(g, 1 << 20) || !real.map(below, 1 << 20) || !real.map_piece(g + fake::kAbove, 1 << 18) ||
        !real.map_piece(g - 0x78000000, 1 << 18))
        return;
    real.piece(below, records);
    use_real_near(&real);
    make_game();
    std::string err;
    check(mirror_init(&err) && BM.array == below, "lab 67: the copy of the records is in the lower piece: " + err);
    const bool built = BM.ok && build_header(&err);
    check(built, "lab 67: the header reaches the records: " + err);
    if (built)
        check(fake::rel32_holds(BM.header + BM.f_buffs, BM.array) && game_lookup(BM.header, BM.ids[7], kStride) == BM.array + 7 * uintptr_t{kStride},
              "lab 67: the game's lookup reads a record through the header");
    use_real_near(nullptr);
}

// A list Kiln put into a buff record before the copy was made can lie far from the game's data: the copy goes where it
// reaches that list too.
void test_records_reach_their_lists() {
    fake::RealNear real;
    const uintptr_t g = fake::kGameData, above = g + fake::kAbove, below = g - fake::kBelow;
    if (!real.map(g, 1 << 20) || !real.map(above, 1 << 21) || !real.map_piece(below, 1 << 21))
        return;
    real.piece(above + 0x10000, (1 << 21) - 0x10000);  // the list itself lies in the first 64 KB
    use_real_near(&real);
    make_game();
    list_type = TType{};
    list_type.kind = K_BLOBARRAY;
    buff_type.fields.push_back(TField{"impactValues", 8, 8});
    uintptr_t recs = 0;
    uint32_t count = 0;
    blob_array(g_coll + 0x18, &recs, &count);
    const uintptr_t field = recs + 5 * uintptr_t{kStride} + 8, list = above + 64;
    const int32_t rel = static_cast<int32_t>(list - field);
    const uint32_t one = 1;
    std::memcpy(reinterpret_cast<void*>(field), &rel, 4);
    std::memcpy(reinterpret_cast<void*>(field + 4), &one, 4);
    std::string err;
    const bool ok = mirror_init(&err);
    check(ok, "a far list: the copy of the records is made: " + err);
    if (ok) {
        const uintptr_t copied = BM.array + 5 * uintptr_t{kStride} + 8;
        int32_t r = 0;
        std::memcpy(&r, reinterpret_cast<void*>(copied), 4);
        check(copied + static_cast<intptr_t>(r) == list, "a far list: the copy's record points at the same list");
        check(kc::g_buff_copy_of && kc::g_buff_copy_of(field) == copied && kc::g_buff_copy_of(g_coll) == g_coll,
              "a list put into a record later is placed by the record's copy too (content.h g_buff_copy_of)");
    }
    use_real_near(nullptr);
}

// The game's getBuffType over a header (server 0x933700, docs/re/gamedata.md "Buffs"): bucket = id & (entries.count - 1),
// entries[bucket] one u64 {start, count}, keys[start..start+count), index = values[k], refused only when index > buffs.count
// (`ja`), record = buffs + index * stride. 0 = not found.
uintptr_t game_lookup(uintptr_t coll, uint32_t id, uint32_t stride, bool* index_eq_count) {
    auto u32 = [](uintptr_t a) { uint32_t v; std::memcpy(&v, reinterpret_cast<void*>(a), 4); return v; };
    auto rel = [&](uintptr_t a) { int32_t r; std::memcpy(&r, reinterpret_cast<void*>(a), 4); return r ? a + r : uintptr_t{0}; };
    if (!id || !coll) return 0;
    const uint32_t buckets = u32(coll + 4);
    if (!buckets) return 0;
    uint64_t q;
    std::memcpy(&q, reinterpret_cast<void*>(rel(coll) + (id & (buckets - 1)) * 8ull), 8);
    const uint32_t start = static_cast<uint32_t>(q), count = static_cast<uint32_t>(q >> 32);
    const uintptr_t keys = rel(coll + 8), values = rel(coll + 0x10);
    for (uint32_t i = 0; i < count; ++i)
        if (u32(keys + (start + i) * 4ull) == id) {
            const uint32_t index = u32(values + (start + i) * 4ull);
            if (index > u32(coll + 0x1c)) return 0;
            if (index_eq_count && index == u32(coll + 0x1c)) *index_eq_count = true;
            return rel(coll + 0x18) + uint64_t{index} * stride;
        }
    return 0;
}

void test_sizes() {
    uint32_t cap = 0;
    size_t bytes = 0;
    std::string why;
    check(buff_mirror_size(274, 4096, 184, &cap, &bytes, &why) && cap == 4370 && bytes == 804080,
          "4,096 clones next to 274 game records of 184 bytes: 4,370 records, 804,080 bytes (chapter 17.2 section 4)");
    check(!buff_mirror_size(UINT32_MAX - 100, 4096, 184, &cap, &bytes, &why) && why.find("32 bits") != std::string::npos,
          "a record count over 32 bits is refused: " + why);
    check(!buff_mirror_size(400000, 4096, 184, &cap, &bytes, &why), "records over one block are refused: " + why);
    check(!buff_mirror_size(0xFFFFF000u, 4095, 0xFFFFFFF8u, &cap, &bytes, &why), "a product past 64 bits never wraps into a small one");
    check(!buff_mirror_size(274, 4096, 0, &cap, &bytes, &why) && !buff_mirror_size(274, 4096, 12, &cap, &bytes, &why),
          "a zero or unaligned record size is refused");
    BuffHeaderSize hs;
    check(buff_header_size(32, 32, 4370, 512, &hs, &why) && hs.buckets == 8192 && hs.total == 100528,
          "one header for 4,370 records: 8,192 buckets, 100,528 bytes (chapter 17.2 section 4)");
    check(buff_header_size(32, 32, 1298, 512, &hs, &why) && hs.buckets == 2048, "1,298 records: 2,048 buckets (load under 3/4)");
    check(!buff_header_size(32, 32, 100, 500, &hs, &why), "a bucket count that is not a power of two is refused");
    check(!buff_header_size(24, 32, 100, 512, &hs, &why), "header fields past the struct are refused");
    check(!buff_header_size(32, 32, 0x80000000u, 512, &hs, &why) && why.find("would take") != std::string::npos,
          "a header over one block is refused: " + why);
}

void clone_guid(uint32_t i, uint8_t out[16]) {
    const uint8_t base[16] = {0x6b, 0x69, 0x6c, 0x6e};
    char salt[32];
    std::snprintf(salt, sizeof salt, "buffroom-%u", i);
    derive_guid(base, salt, out);
}

// Clones take records until the room is full; every header built over them is read right by the game's lookup.
void test_slots_and_map() {
    std::string err;
    make_game();
    check(mirror_init(&err), "mirror for the slot test: " + err);
    g_defs.clear();
    g_defs.reserve(kBuffRoomExpanded + 8);
    std::vector<uint32_t> ids;
    uint32_t salt = 0;
    while (g_defs.size() < kBuffRoomExpanded) {
        Def d;
        d.section = KILN_GD_BUFFS;
        clone_guid(salt++, d.guid);
        const uint32_t id = kc::fnv1a(d.guid, 16);
        if (!id || BM.by_id.count(id)) continue;  // the fixture keeps its own ids unique; the guard is tested below
        d.name = "Room_" + std::to_string(g_defs.size());
        g_defs.push_back(std::move(d));
        if (!take_buff_slot(g_defs.back(), id)) check(false, "clone " + std::to_string(g_defs.size()) + ": " + g_defs.back().problem);
        ids.push_back(id);
        if (g_defs.size() == 1 || g_defs.size() == 1024 || g_defs.size() == 1025) {
            check(build_header(&err), "a header over " + std::to_string(g_defs.size()) + " clones: " + err);
        }
    }
    check(BM.used == kBuffRoomExpanded, "4,096 clones took 4,096 records");
    Def over;
    over.section = KILN_GD_BUFFS;
    clone_guid(999999, over.guid);
    check(!take_buff_slot(over, kc::fnv1a(over.guid, 16)) && over.refusal == KILN_DEFINE_CAPACITY_EXCEEDED &&
              over.problem == "Kiln's buff collection is full (4096 clones)",
          "the 4,097th is refused, full, with its reason: " + over.problem);
    check(BM.used == kBuffRoomExpanded, "a refused clone takes no record");
    check(take_buff_slot(g_defs[7], ids[7]) && g_defs[7].slot == BM.n + 7 && BM.used == kBuffRoomExpanded,
          "a clone that has its record keeps it (a redefinition takes no second one)");
    Def zero, game, twin;
    zero.section = game.section = twin.section = KILN_GD_BUFFS;
    check(!take_buff_slot(zero, 0) && zero.refusal == KILN_DEFINE_ID_COLLISION, "buff id 0 is refused (the game never finds it)");
    check(!take_buff_slot(game, BM.ids[0]) && game.problem.find("game buff") != std::string::npos, "a game buff's id is refused");
    check(!take_buff_slot(twin, ids[3]) && twin.refusal == KILN_DEFINE_ID_COLLISION && twin.problem.find("Room_3") != std::string::npos,
          "a second clone with one clone's id is refused and names it: " + twin.problem);

    check(build_header(&err), "the header over 4,370 records: " + err);
    check(BM.header_count == kGameBuffs + kBuffRoomExpanded, "it lists every record");
    uint32_t found = 0, wrong = 0;
    bool eq = false;
    for (uint32_t i = 0; i < BM.n + BM.used; ++i) {
        const uintptr_t r = game_lookup(BM.header, BM.ids[i], kStride, &eq);
        if (r == BM.array + uintptr_t{i} * kStride) ++found;
        else ++wrong;
    }
    check(found == kGameBuffs + kBuffRoomExpanded && !wrong, "the game's lookup finds every game buff and clone in Kiln's copy (" +
                                                                std::to_string(found) + " found, " + std::to_string(wrong) + " wrong)");
    check(!eq, "no map entry has index == count (getBuffType's ja would take it)");
    uint32_t unknown = 0x12345678u;
    while (BM.by_id.count(unknown)) ++unknown;
    check(game_lookup(BM.header, unknown, kStride) == 0, "an id nobody has finds nothing");
    uint32_t c = 0;
    std::memcpy(&c, reinterpret_cast<void*>(BM.header + 0x1c), 4);
    check(c == BM.n + BM.used, "the header's buff count is the record count");
    check(BM.headers.size() == 4 && BM.header_bytes > 0, "four headers built, all kept (" + std::to_string(BM.header_bytes) + " bytes)");

    // near memory gone for the next header: a named refusal, and the registries keep the header they read
    const uintptr_t before = BM.header;
    g_alloc_fail_after = g_allocs;
    err.clear();
    check(!build_header(&err) && err.find("no memory near the buff collection for its header") != std::string::npos,
          "a header near memory cannot hold is refused with its reason: " + err);
    check(BM.header == before, "and the published header stays");
}
}  // namespace

// A made-up API: one server world on this thread, whose BuffRegistry holds the game's collection at +0x20.
uint8_t* g_registry = nullptr;
KilnApi g_fake_api{};
void make_world() {
    g_registry = arena(0x40);
    std::memcpy(g_registry + 0x20, &g_coll, 8);
    g_fake_api = KilnApi{};
    g_fake_api.world = [](uint32_t kind) -> uintptr_t { return kind == KILN_WORLD_SERVER ? 0x7000 : 0; };
    g_fake_api.on_world_thread = [](uint32_t) -> bool { return true; };
    g_fake_api.singleton = [](uintptr_t, KilnStr) -> uintptr_t { return reinterpret_cast<uintptr_t>(g_registry); };
    kc::g_api = &g_fake_api;
    // the game's buffs as build_sections lists them: name buff_<id>, its record
    uintptr_t recs = 0;
    uint32_t n = 0;
    blob_array(g_coll + 0x18, &recs, &n);
    for (uint32_t i = 0; i < n; ++i) {
        GEntry e;
        std::memcpy(&e.id, reinterpret_cast<void*>(recs + uintptr_t{i} * kStride), 4);
        char b[24];
        std::snprintf(b, sizeof b, "buff_%08x", e.id);
        e.name = b;
        e.addr = recs + uintptr_t{i} * kStride;
        buffs.add(std::move(e));
    }
}

std::string guid_of(uint32_t i) {
    uint8_t g[16];
    clone_guid(i, g);
    char b[40];
    std::snprintf(b, sizeof b, "%08x-%04x-%04x-%02x%02x-%02x%02x%02x%02x%02x%02x", static_cast<unsigned>(g[0] | g[1] << 8 | g[2] << 16 | uint32_t{g[3]} << 24),
                  static_cast<unsigned>(g[4] | g[5] << 8), static_cast<unsigned>(g[6] | g[7] << 8), g[8], g[9], g[10], g[11], g[12], g[13], g[14],
                  g[15]);
    return b;
}

kc::gjson clone_list(uint32_t from, uint32_t n, const std::string& base) {
    kc::gjson list = kc::gjson::array();
    for (uint32_t i = from; i < from + n; ++i) list.push_back({{"guid", guid_of(i)}, {"name", "Batch_" + std::to_string(i)}, {"base", base}});
    return list;
}

uint32_t registered() {
    uint32_t n = 0;
    for (const Def& d : g_defs) n += d.section == KILN_GD_BUFFS && d.state == "registered";
    return n;
}

// One data pack's list while a world runs, and a world's load: one header each, not one per clone (chapter 17.2 section 4).
void test_batches() {
    make_game();
    g_defs.clear();
    make_world();
    char base[16];
    std::snprintf(base, sizeof base, "0x%08x", 0x9e3779b9u);
    std::string err;
    kc::g_test_world = 0;  // no world yet: definitions wait, then the world's load registers them all
    {
        kc::ApplyResult r;
        gd_pack_add(1, KILN_GD_BUFFS, clone_list(0, 2000, base), "pack test/content/a.json", &r);
        check(r.errors.empty() && r.applied == 2000, "2,000 definitions accepted before a world (" + std::to_string(r.errors.size()) + " errors)");
    }
    check(BM.headers.empty() && registered() == 0, "no world: no header, nothing registered");
    kc::g_test_world = 0x7000;
    clones_world_ready(0x7000, KILN_WORLD_SERVER);
    check(registered() == 2000, "the world's load registers all 2,000 (" + std::to_string(registered()) + ")");
    check(BM.headers.size() == 1, "with one header (" + std::to_string(BM.headers.size()) + ")");
    uintptr_t slot = 0;
    std::memcpy(&slot, g_registry + 0x20, 8);
    check(slot == BM.header && BM.attaches == 1, "and one swap of the world's registry to it");
    {
        // The pass every 25th step tells the player Buff room of a change only when a record of the game changed: its answer
        // to one is to read the definitions again.
        static int told = 0;
        buff_slots_content_changed_fn().store(+[] { ++told; });
        for (int i = 0; i < 40; ++i) buffs_sync();
        check(told == 0, "40 passes over unchanged records tell nobody (" + std::to_string(told) + ")");
        auto* byte = reinterpret_cast<uint8_t*>(BM.orig + 7 * uintptr_t{kStride} + kStride - 8);
        *byte ^= 1;
        buffs_sync();
        check(told == 1, "a record that changed is told (" + std::to_string(told) + ")");
        *byte ^= 1;
        buffs_sync(), buffs_sync();
        check(told == 2, "and so is its way back, once (" + std::to_string(told) + ")");
        buff_slots_content_changed_fn().store(nullptr);
    }

    const size_t headers = BM.headers.size();
    {
        kc::ApplyResult r;
        gd_pack_add(1, KILN_GD_BUFFS, clone_list(2000, 2096, base), "pack test/content/b.json", &r);
        check(r.errors.empty() && r.applied == 2096, "a second pack of 2,096 while the world runs: accepted");
    }
    check(registered() == 4096 && BM.headers.size() == headers + 1, "registered with one more header (" + std::to_string(BM.headers.size()) + ")");
    check(BM.used == 4096 && BM.header_count == kGameBuffs + 4096, "the room is used up exactly");
    {
        kc::ApplyResult r;
        gd_pack_add(1, KILN_GD_BUFFS, clone_list(4096, 1, base), "pack test/content/c.json", &r);
        check(r.errors.size() == 1 && r.errors[0].find("full (4096 clones)") != std::string::npos,
              "the 4,097th is refused with its reason: " + (r.errors.empty() ? std::string("none") : r.errors[0]));
    }
    check(BM.headers.size() == headers + 1, "a refused clone builds no header");
    uint32_t found = 0;
    for (const Def& d : g_defs)
        if (d.state == "registered" && game_lookup(BM.header, kc::fnv1a(d.guid, 16), kStride) == d.data) ++found;
    check(found == 4096, "the game's lookup finds all 4,096 clones (" + std::to_string(found) + ")");
    check(BM.header_bytes < (1u << 20), "two headers for 4,096 clones keep under 1 MiB (" + std::to_string(BM.header_bytes) + " bytes)");
}

KilnCapacityInfo budget() {
    KilnCapacityInfo b{};
    b.size = sizeof b;
    buff_budget(&b);
    return b;
}

struct Answer {
    KilnResult rc;
    KilnDefinitionReply r;
    kc::gjson report;
};
Answer define(KilnOwner owner, const kc::gjson& def, uint32_t timing) {
    Answer a{};
    a.r.size = sizeof a.r;
    std::string rep;
    a.rc = define_buff_result(owner, def.dump(), timing, &a.r, &rep);
    a.report = kc::gjson::parse(rep, nullptr, false);
    return a;
}
Answer receipt(const uint8_t id[16]) {
    Answer a{};
    a.r.size = sizeof a.r;
    std::string rep;
    a.rc = buff_receipt(id, &a.r, &rep);
    a.report = kc::gjson::parse(rep, nullptr, false);
    return a;
}
kc::gjson with(kc::gjson d, const char* key, kc::gjson v) {
    d[key] = std::move(v);
    return d;
}
std::string why(const Answer& a) { return a.report.is_object() && a.report["reason"].is_string() ? a.report["reason"].get<std::string>() : ""; }

// #292: two failed reservations are final for the process. This is not a timing refusal.
void test_no_room_results() {
    namespace fs = std::filesystem;
    std::error_code ec;
    fs::remove_all(kc::data_dir(), ec);
    make_game();
    g_defs.clear();
    g_receipts.clear();
    g_receipt_age.clear();
    g_gone.clear();
    g_budget = KilnCapacityInfo{};
    make_world();
    g_room_errors = 0;
    g_last_error.clear();
    g_alloc_limit = 64;
    kc::g_test_world = 0;
    const auto defs = clone_list(0, 41, "0x9e3779b9");
    for (size_t i = 0; i < 39; ++i) {
        std::string rep;
        check(clones_define(5, KILN_GD_BUFFS, defs[i].dump(), false, "", &rep) == KILN_OK, "OnLoad accepts a pending definition");
    }
    auto pending = define(5, defs[39], KILN_DEFINE_ALLOW_NEXT_START);
    check(pending.r.ok, "storage is allowed while the room is still unknown");
    kc::g_test_world = 0x7000;
    clones_world_ready(0x7000, KILN_WORLD_SERVER);
    check(g_defs.size() == 39 && !registered() && !BM.array && !BM.used, "no partial registration or slot charges");
    for (const auto& d : g_defs)
        check(d.state == "error" && d.refusal == KILN_DEFINE_CAPACITY_EXCEEDED && d.problem == BM.why && !d.problem.empty(),
              "OnLoad refusal identifies the missing room for " + d.name);
    const auto rows = kc::gjson::parse(clones_json());
    check(rows.size() == 39 && std::all_of(rows.begin(), rows.end(), [](const auto& row) {
        return row.at("state") == "error" && row.at("error") == BM.why;
    }), "Definitions reports all 39 errors and the actual reason");
    std::string report;
    check(clones_define(5, KILN_GD_BUFFS, defs[0].dump(), false, "", &report) != KILN_OK &&
          kc::gjson::parse(report).at("error") == BM.why, "a fresh plain definition also refuses immediately");
    for (auto timing : {KILN_DEFINE_REQUIRE_REGISTERED, KILN_DEFINE_ALLOW_NEXT_START}) {
        auto a = define(5, defs[timing == KILN_DEFINE_REQUIRE_REGISTERED ? 39 : 40], timing);
        check(a.rc == KILN_OK && !a.r.ok && a.r.reason_code == KILN_DEFINE_CAPACITY_EXCEEDED &&
              a.r.disposition == KILN_DEFINITION_REFUSED && !a.r.slots_consumed && why(a) == BM.why, "direct no-room refusal: " + why(a));
        auto r = receipt(a.r.registration_id);
        check(!r.r.ok && r.r.reason_code == KILN_DEFINE_CAPACITY_EXCEEDED && why(r) == BM.why, "receipt agrees with the refusal");
    }
    size_t files = 0;
    for (auto it = fs::recursive_directory_iterator(kc::data_dir(), ec); !ec && it != fs::recursive_directory_iterator(); ++it)
        if (it->is_regular_file()) ++files;
    check(files == 1, "leave the accepted file intact and never queue a new one on a known capacity failure");
    check(g_room_errors == 1 && g_last_error.find("no near memory") != std::string::npos &&
          g_last_error.find("collection ") != std::string::npos && g_last_error.find("window ") != std::string::npos &&
          g_last_error.find("buff") != std::string::npos, "one actionable no-room error for all the definitions");

    // Between worlds (after a world reset), a brand-new plain definition still refuses immediately once BM.no_room is known.
    clones_world_reset();
    kc::g_test_world = 0;
    const auto post_reset = clone_list(41, 1, "0x9e3779b9");
    report.clear();
    check(clones_define(5, KILN_GD_BUFFS, post_reset[0].dump(), false, "", &report) != KILN_OK &&
          kc::gjson::parse(report).at("error") == BM.why && g_defs.back().state == "error" &&
          g_defs.back().refusal == KILN_DEFINE_CAPACITY_EXCEEDED,
          "plain definition refuses immediately after world reset once no-room is permanent");

    // Next-start replay from disk when the new process also has no near memory: receipt settles to Refused/CapacityExceeded
    // while leaving the pending file on disk for a later restart.
    make_game();
    g_defs.clear();
    {
        std::lock_guard rl(g_rc_mu);
        g_receipts.clear();
        g_receipt_age.clear();
    }
    g_gone.clear();
    g_budget = KilnCapacityInfo{};
    g_pending_boot_captured = false;
    g_pending_boot_files.clear();
    g_pending_filter_known = false;
    g_pending_mods.clear();
    g_pending_replayed.clear();
    g_pending_standins.clear();
    g_pending_real_owners.clear();
    g_pending_owners.clear();
    make_world();
    g_fake_api.owner_create = [](KilnStr) -> KilnOwner { return 77; };
    g_alloc_limit = 64;
    kc::g_test_world = 0;
    pending_replay();
    g_pending_filter_known = true;
    g_pending_mods = {"test"};
    pending_replay();
    kc::g_test_world = 0x7000;
    clones_world_ready(0x7000, KILN_WORLD_SERVER);
    auto replayed = receipt(pending.r.registration_id);
    check(replayed.rc == KILN_OK && !replayed.r.ok && replayed.r.disposition == KILN_DEFINITION_REFUSED &&
          replayed.r.reason_code == KILN_DEFINE_CAPACITY_EXCEEDED && why(replayed) == BM.why,
          "replayed pending file settles to CapacityExceeded when room fails: " + why(replayed));
    files = 0;
    for (auto it = fs::recursive_directory_iterator(kc::data_dir(), ec); !ec && it != fs::recursive_directory_iterator(); ++it)
        if (it->is_regular_file()) ++files;
    check(files == 1, "replayed pending file stays on disk after a no-room failure (" + std::to_string(files) + ")");
    g_pending_boot_captured = false;
    g_pending_boot_files.clear();
    g_pending_filter_known = false;
    g_pending_mods.clear();
    g_pending_replayed.clear();
    g_pending_standins.clear();
    g_pending_real_owners.clear();
    g_pending_owners.clear();
}

// The result-bearing define (chapter 17 I1): registered now, the same again, refusals that take nothing, a definition
// stored for the next start and replayed there, receipts that follow what became of a definition, the budget.
void test_results() {
    namespace fs = std::filesystem;
    std::error_code ec;
    fs::remove_all(kc::data_dir(), ec);
    make_game();
    g_defs.clear();
    g_receipts.clear();
    g_receipt_age.clear();
    g_gone.clear();
    g_budget = KilnCapacityInfo{};
    make_world();
    g_fake_api.owner_create = [](KilnStr) -> KilnOwner { return 77; };
    char base[16];
    std::snprintf(base, sizeof base, "0x%08x", 0x9e3779b9u);
    auto def = [&](uint32_t i) { return kc::gjson{{"guid", guid_of(i)}, {"name", "Result_" + std::to_string(i)}, {"base", base}}; };

    KilnCapacityInfo b = budget();
    check(b.readiness == KILN_CAPACITY_NOT_READY && !b.capacity && (b.flags & KILN_CAPACITY_PROCESS), "before the first world the budget is NotReady");
    kc::g_test_world = 0;
    Answer a = define(5, def(1), KILN_DEFINE_REQUIRE_REGISTERED);
    check(a.rc == KILN_OK && !a.r.ok && a.r.reason_code == KILN_DEFINE_NO_WORLD && a.r.slots_consumed == 0 && !why(a).empty(),
          "RequireRegistered with no world: refused NoWorld, nothing taken: " + why(a));
    check(!fs::exists(kc::data_dir() + "/gamedata/pending"), "and no file written");
    check(g_defs.empty(), "and no definition kept");
    a = define(5, with(def(10), "description", std::string(70000, 'x')), KILN_DEFINE_ALLOW_NEXT_START);
    check(!a.r.ok && a.r.reason_code == KILN_DEFINE_STORAGE_FAILURE,
          "a pending definition over the replay limit is refused before accepting it");
    a = define(5, def(2), KILN_DEFINE_ALLOW_NEXT_START);
    check(a.rc == KILN_OK && a.r.ok && a.r.disposition == KILN_DEFINITION_ACCEPTED_NEXT_START && a.r.slots_consumed == 0,
          "AllowNextStart with no world: accepted for the next start, no slot");
    size_t files = 0;
    for (auto it = fs::recursive_directory_iterator(kc::data_dir(), ec); !ec && it != fs::recursive_directory_iterator(); ++it)
        files += it->is_regular_file();
    check(files == 1, "one file written (" + std::to_string(files) + ")");
    uint8_t stored[16];
    std::memcpy(stored, a.r.registration_id, 16);
    check(receipt(stored).r.disposition == KILN_DEFINITION_ACCEPTED_NEXT_START, "its receipt says so");
    check(define(5, def(12), KILN_DEFINE_ALLOW_NEXT_START).r.ok, "store a second boot request to test current-mod precedence");

    kc::g_test_world = 0x7000;
    clones_world_ready(0x7000, KILN_WORLD_SERVER);
    b = budget();
    check(b.readiness == KILN_CAPACITY_VALID && b.capacity == 4096 && b.game_used == 0 && b.kiln_used == 0 && b.reserved == 0 &&
              (b.flags & KILN_CAPACITY_EXPANDED),
          "the world's load reserved the room: Capacity=4096 GameUsed=0 KilnUsed=0 before the first clone, Expanded");
    const uint64_t rev0 = b.revision;
    a = define(5, def(3), KILN_DEFINE_REQUIRE_REGISTERED);
    check(a.rc == KILN_OK && a.r.ok && a.r.disposition == KILN_DEFINITION_REGISTERED && a.r.slots_consumed == 1 && a.r.reason_code == 0 &&
              a.report["reason"].is_null(),
          "RequireRegistered in a world: Registered, SlotsConsumed 1");
    KilnGateFunctionsApi fake_gf{};
    fake_gf.header = {sizeof fake_gf, KILN_GATE_FUNCTIONS_VERSION};
    fake_gf.call = [](KilnOwner, uint32_t sid, KilnCallFrame* f) -> KilnResult {
        if (sid != kiln::gate::functions::gamedata::getBuffType::kStableId) return KILN_ERR_NOT_FOUND;
        const uint32_t id = static_cast<uint32_t>(f->gpr[0]);
        const uintptr_t reg = static_cast<uintptr_t>(f->gpr[1]);
        uintptr_t header = 0; std::memcpy(&header, reinterpret_cast<void*>(reg + 0x20), 8);
        f->rax = static_cast<uint64_t>(game_lookup(header, id, kStride));
        return KILN_OK;
    };
    kiln::gate::functions::bind(&fake_gf);
    g_can_get_buff = true;
    auto& looked = g_defs.front();
    looked.probed.clear(); probe_buff(looked, 0x7000);
    check(clones_status()["buffLookups"][kc::guid_text(looked.guid)]["server"] == true,
          "boundary proof names the GUID whose ordinary game lookup succeeded");
    g_can_get_buff = false;
    kiln::gate::functions::bind(nullptr);
    uint8_t first[16];
    std::memcpy(first, a.r.registration_id, 16);
    b = budget();
    check(b.kiln_used == 1 && b.revision > rev0 && a.r.snapshot_revision == b.revision, "KilnUsed=1, the answer carries the budget's revision");
    Answer again = define(5, def(3), KILN_DEFINE_REQUIRE_REGISTERED);
    check(again.r.ok && again.r.slots_consumed == 1 && std::memcmp(again.r.registration_id, first, 16) == 0 && budget().kiln_used == 1 &&
              budget().revision == b.revision,
          "the same definition again: the same receipt, SlotsConsumed 1, nothing charged, the revision unchanged");
    a = define(5, with(def(3), "fields", {{"defaultLifeTime", 9}}), KILN_DEFINE_REQUIRE_REGISTERED);
    check(a.r.ok && std::memcmp(a.r.registration_id, first, 16) != 0 && budget().kiln_used == 1, "new content: a new receipt, the same record");
    Answer old = receipt(first);
    check(!old.r.ok && old.r.reason_code == KILN_DEFINE_SUPERSEDED, "the first receipt now says Superseded");
    a = define(5, kc::gjson{{"guid", guid_of(4)}, {"name", "Result_3"}, {"base", base}}, KILN_DEFINE_ALLOW_NEXT_START);
    check(!a.r.ok && a.r.reason_code == KILN_DEFINE_NAME_TAKEN && a.r.slots_consumed == 0, "a taken name: NameTaken, even with AllowNextStart");
    a = define(5, kc::gjson{{"guid", guid_of(5)}, {"name", "Result_5"}, {"base", "no_such_buff"}}, KILN_DEFINE_REQUIRE_REGISTERED);
    check(!a.r.ok && a.r.reason_code == KILN_DEFINE_UNKNOWN_BASE, "an unknown base: UnknownBase");
    a = define(5, kc::gjson{{"guid", guid_of(6)}, {"name", 7}, {"base", base}}, KILN_DEFINE_REQUIRE_REGISTERED);
    check(a.rc == KILN_ERR_INVALID_ARGUMENT && !why(a).empty(), "a malformed definition is a bad argument: " + why(a));
    a = define(5, def(6), 9);
    check(a.rc == KILN_ERR_INVALID_ARGUMENT, "a bad timing is a bad argument");
    a = define(5, with(def(6), "placeholder", {{"mod", "x"}}), KILN_DEFINE_REQUIRE_REGISTERED);
    check(a.rc == KILN_ERR_INVALID_ARGUMENT, "a placeholder is not a mod's definition");
    uint8_t unknown[16] = {9, 9, 9};
    a = receipt(unknown);
    check(a.rc == KILN_OK && !a.r.ok && a.r.reason_code == KILN_DEFINE_NOT_FOUND, "an unknown receipt: NotFound");
    uint8_t zero[16] = {};
    check(receipt(zero).rc == KILN_ERR_INVALID_ARGUMENT, "the empty receipt id is a bad argument");

    // the owner goes: its record stays, reserved; its receipt says OwnerInactive
    uint8_t latest[16];
    std::memcpy(latest, define(5, with(def(3), "fields", {{"defaultLifeTime", 9}}), KILN_DEFINE_REQUIRE_REGISTERED).r.registration_id, 16);
    clones_owner_revoked(5);
    b = budget();
    a = receipt(latest);
    check(b.kiln_used == 0 && b.reserved == 1 && !a.r.ok && a.r.disposition == KILN_DEFINITION_RETAINED && a.r.slots_consumed == 1 &&
              a.r.reason_code == KILN_DEFINE_OWNER_INACTIVE,
          "a revoked owner: KilnUsed 0, Reserved 1, its receipt Retained/OwnerInactive with its record");
    a = define(5, def(7), KILN_DEFINE_REQUIRE_REGISTERED);
    check(!a.r.ok && a.r.reason_code == KILN_DEFINE_OWNER_INACTIVE, "a revoked owner defines nothing");
    a = define(6, with(def(3), "fields", {{"defaultLifeTime", 9}}), KILN_DEFINE_REQUIRE_REGISTERED);
    check(a.r.ok && budget().kiln_used == 1 && budget().reserved == 0, "a loaded mod's definition of it takes the record back");

    // kiln.hooks says the owner is retiring (a mod unloads): its callback only queues; the next publication reserves the record
    on_owner_retiring(6, nullptr);
    check(budget().kiln_used == 1, "the retiring callback changes nothing by itself (it must not wait for the clone lock)");
    {
        std::lock_guard l(g_mu);
        publish_budget();
    }
    check(budget().kiln_used == 0 && budget().reserved == 1, "the next publication: the retired owner's record is reserved");
    check(define(7, with(def(3), "fields", {{"defaultLifeTime", 9}}), KILN_DEFINE_REQUIRE_REGISTERED).r.ok && budget().kiln_used == 1,
          "the reloaded mod's definition takes it back");

    const uint32_t used_before_retire = BM.used;
    on_owner_retiring(8, nullptr);
    a = define(8, def(9), KILN_DEFINE_REQUIRE_REGISTERED);
    check(!a.r.ok && a.r.reason_code == KILN_DEFINE_OWNER_INACTIVE && BM.used == used_before_retire,
          "retiring notice before Define: refuse without spending an immortal record");

    // full: CapacityExceeded before anything is taken, also for AllowNextStart and for a repeat of a pre-world AllowNextStart receipt
    kc::g_test_world = 0;
    auto pre_full = define(7, def(13), KILN_DEFINE_ALLOW_NEXT_START);
    check(pre_full.r.ok && pre_full.r.disposition == KILN_DEFINITION_ACCEPTED_NEXT_START,
          "pre-world AllowNextStart accepted before testing full-room repeat");
    kc::g_test_world = 0x7000;
    BM.used = BM.room;
    a = define(7, def(8), KILN_DEFINE_ALLOW_NEXT_START);
    check(!a.r.ok && a.r.reason_code == KILN_DEFINE_CAPACITY_EXCEEDED && a.r.slots_consumed == 0, "full: CapacityExceeded, also with AllowNextStart");
    auto repeat_full = define(7, def(13), KILN_DEFINE_REQUIRE_REGISTERED);
    check(!repeat_full.r.ok && repeat_full.r.disposition == KILN_DEFINITION_REFUSED &&
          repeat_full.r.reason_code == KILN_DEFINE_CAPACITY_EXCEEDED && repeat_full.r.slots_consumed == 0,
          "full: repeat of pre-world AllowNextStart refuses CapacityExceeded instead of masking with AcceptedNextStart");
    fs::remove(u8path(pending_file("test", pre_full.r.definition_guid)), ec);
    b = budget();
    check(b.readiness == KILN_CAPACITY_ACCOUNTING_MISMATCH || b.readiness == KILN_CAPACITY_VALID, "the budget stays a valid reply");
    std::string big(9000, 'x');
    check(report_json(big, std::vector<std::string>(40, big)).size() < kReportMax, "a report never exceeds 4096 bytes");

    // the next start: the stored definition is defined before mods, registers with the world's load, its file goes
    make_game();
    g_defs.clear();
    {
        std::lock_guard rl(g_rc_mu);
        g_receipts.clear();
        g_receipt_age.clear();
    }
    g_gone.clear();
    g_budget = KilnCapacityInfo{};
    make_world();
    g_fake_api.owner_create = [](KilnStr) -> KilnOwner { return 77; };
    kc::g_test_world = 0;
    const auto malformed = u8path(pending_dir()) / "test" / "malformed.json";
    fs::create_directories(malformed.parent_path());
    { std::ofstream out(malformed); out << R"({"format":"wrong"})"; }
    pending_replay();
    check(g_defs.empty(), "pending replay waits for the reliable loaded-mod filter");
    a = define(5, def(11), KILN_DEFINE_ALLOW_NEXT_START);
    check(a.r.ok, "a new OnLoad request is accepted for the next process start");
    const auto fresh_file = u8path(pending_file("test", a.r.definition_guid));
    g_defs.clear(); g_receipts.clear(); g_pending_owners.clear();
    g_pending_filter_known = true;
    g_pending_mods = {"another-mod"};
    pending_replay();
    check(g_defs.empty(), "disabled mod's pending file is not applied");
    std::string current_report;
    clones_define(77, KILN_GD_BUFFS, with(def(12), "description", "current OnLoad definition").dump(), false, "mod OnLoad", &current_report);
    g_pending_mods = {"test"};
    bool replay_threw = false;
    try { pending_replay(); } catch (const std::exception&) { replay_threw = true; }
    check(!replay_threw && fs::exists(malformed), "malformed pending field types are refused without throwing and left in place");
    auto resumed = std::find_if(g_defs.begin(), g_defs.end(), [](const Def& d) { return d.name == "Result_2"; });
    check(g_defs.size() == 2 && resumed != g_defs.end() && resumed->state != "registered", "the next start defines the stored clone before the world");
    auto current = std::find_if(g_defs.begin(), g_defs.end(), [](const Def& d) { return d.name == "Result_12"; });
    check(current != g_defs.end() && current->body.value("description", "") == "current OnLoad definition",
          "deferred replay never overwrites this start's newer OnLoad definition");
    check(receipt(stored).r.disposition == KILN_DEFINITION_ACCEPTED_NEXT_START, "its receipt: still AcceptedNextStart before the world");
    pending_owner_loaded(90, "test");
    check(resumed->owner == 90 && g_receipts.at(resumed->reg_id).owner == 90, "pending stand-in handed to real mod owner");
    kc::g_test_world = 0x7000;
    clones_world_ready(0x7000, KILN_WORLD_SERVER);
    a = receipt(stored);
    check(a.r.ok && a.r.disposition == KILN_DEFINITION_REGISTERED && a.r.slots_consumed == 1, "after the world's load: Registered");
    files = 0;
    for (auto it = fs::recursive_directory_iterator(kc::data_dir(), ec); !ec && it != fs::recursive_directory_iterator(); ++it)
        files += it->is_regular_file();
    fs::remove(malformed);
    check(files == 3 && fs::exists(fresh_file), "the refused file and new next-start request remain (" + std::to_string(files) + " left)");
    on_owner_retiring(90, nullptr);
    pending_owner_loaded(91, "test");
    check(budget().kiln_used == 0 && budget().reserved == 2, "real owner's retirement reserves replayed clone");
    pending_owner_loaded(91, "test");
    check(budget().kiln_used == 0 && budget().reserved == 2,
          "a later loaded owner does not resurrect retired clones without defining them again");
    fs::remove_all(kc::data_dir(), ec);
}

// A buff whose mod is there and which the world refused gets a stand-in under its id, like one whose mod is gone. The mod's
// receipt still says refused, and why; its own definition takes the id back once it is right.
void test_stand_in_for_a_refused_buff() {
    make_game();
    g_defs.clear();
    g_receipts.clear();
    g_receipt_age.clear();
    g_gone.clear();
    g_budget = KilnCapacityInfo{};
    make_world();
    kc::g_test_world = 0;
    const auto def = [](const char* base) { return kc::gjson{{"guid", guid_of(1)}, {"name", "Refused_1"}, {"base", base}}; };
    const auto stand_in = [&](const char* base) { return with(def(base), "placeholder", {{"mod", "test"}}); };
    std::string rep;
    check(clones_define(5, KILN_GD_BUFFS, def("No_Such_Buff").dump(), false, "", &rep) == KILN_OK, "setup: the mod's buff, before a world");
    const std::array<uint8_t, 16> id{1, 2, 3};
    g_defs.back().reg_id = id;
    {
        std::lock_guard rl(g_rc_mu);
        Receipt& r = g_receipts[id];
        std::memcpy(r.guid.data(), g_defs.back().guid, 16);
        r.mod = "test", r.owner = 5, r.accepted = true;
    }
    kc::g_test_world = 0x7000;
    clones_world_ready(0x7000, KILN_WORLD_SERVER);
    check(g_defs.back().state == "error" && g_defs.back().refusal == KILN_DEFINE_UNKNOWN_BASE && !registered(), "setup: the world refuses it");
    check(receipt(id.data()).r.reason_code == KILN_DEFINE_UNKNOWN_BASE, "setup: and its receipt says why");

    check(clones_define(9, KILN_GD_BUFFS, stand_in("No_Such_Buff").dump(), false, "", &rep) != KILN_OK && !g_defs.back().placeholder &&
              g_defs.back().refusal == KILN_DEFINE_UNKNOWN_BASE && g_defs.back().reg_id == id,
          "a stand-in the world refuses as well leaves the mod's definition: " + rep);
    g_res_ready = false;
    check(clones_define(9, KILN_GD_BUFFS, stand_in("0x9e3779b9").dump(), false, "", &rep) != KILN_OK &&
              !g_defs.back().placeholder && g_defs.back().reg_id == id && g_defs.back().owner == 5,
          "an unready world cannot erase a refusal or claim a placeholder");
    g_res_ready = true;
    check(clones_define(9, KILN_GD_BUFFS, stand_in("0x9e3779b9").dump(), false, "", &rep) == KILN_OK && registered() == 1 &&
              g_defs.back().placeholder,
          "a stand-in takes its place: " + rep);
    const Answer after = receipt(id.data());
    check(!after.r.ok && after.r.disposition == KILN_DEFINITION_REFUSED && after.r.reason_code == KILN_DEFINE_UNKNOWN_BASE &&
              why(after).find("unknown base buff") != std::string::npos,
          "the mod's receipt still says refused, with its reason: " + why(after));
    check(budget().kiln_used == 0 && budget().reserved == 1, "the stand-in's record is reserved, not a mod's");
    check(clones_define(5, KILN_GD_BUFFS, def("0x9e3779b9").dump(), false, "", &rep) == KILN_OK && registered() == 1 &&
              !g_defs.back().placeholder && budget().kiln_used == 1 && budget().reserved == 0,
          "the mod's own takes its id and its record back once it is right: " + rep);
    check(receipt(id.data()).r.disposition == KILN_DEFINITION_REFUSED, "and the receipt of the refused one stays refused");

    // refused because another mod's buff has its name: the saves know a buff by its id, so its stand-in goes under another name
    check(clones_define(6, KILN_GD_BUFFS, kc::gjson{{"guid", guid_of(2)}, {"name", "Shared_Name"}, {"base", "0x9e3779b9"}}.dump(), false, "", &rep) == KILN_OK,
          "setup: another mod's buff " + rep);
    const kc::gjson late = {{"guid", guid_of(3)}, {"name", "Shared_Name"}, {"base", "0x9e3779b9"}};
    check(clones_define(5, KILN_GD_BUFFS, late.dump(), false, "", &rep) != KILN_OK && rep.find("is taken") != std::string::npos, "setup: the name is taken " + rep);
    check(clones_define(9, KILN_GD_BUFFS, with(late, "placeholder", {{"mod", "test"}}).dump(), false, "", &rep) == KILN_OK &&
              g_defs.back().placeholder && registered() == 3 && BM.by_id.count(kc::fnv1a(g_defs.back().guid, 16)) == 1,
          "a buff whose name is taken has a stand-in under its id too: " + rep);
    const auto alias = kc::guid_text(g_defs.back().guid);
    check(g_defs.back().name == alias && g_defs.back().body["name"] == alias, "sync exports the unique name");
    check(clones_define(9, KILN_GD_BUFFS, with(late, "placeholder", {{"mod", "test"}}).dump(), false, "", &rep) == KILN_OK &&
              registered() == 3 && g_defs.back().name == alias && g_defs.back().body["name"] == alias,
          "the same stand-in again still uses its GUID, leaving the other mod's name alone");

}

void test_unchanged_live_fields() {
    using namespace kc::gd;
    g_defs.clear();
    g_defs_layered.clear();
    kc::g_test_field_cache = true;
    kc::g_field_puts = kc::g_field_flushes = 0;
    kc::g_failed_flushes = 0;
    Def d;
    d.section = KILN_GD_BUFFS; d.name = "CacheProbe"; d.mod = "test";
    d.fields = {{"x", 2}};
    GEntry e; e.id = 0x1234; e.addr = 0x7000;
    apply_fields(d, e);
    check(kc::g_field_puts == 1, "live fields: the initial definition applies");
    d.warnings = {"a prior call's parse note"};
    apply_fields(d, e);
    check(d.warnings.empty(), "live fields: a no-op registration still clears the prior call's notes");
    check(kc::g_field_puts == 1 && kc::g_field_flushes == 0,
          "live fields: an identical definition neither resets nor reapplies its store layers");
    d.fields["x"] = 3;
    apply_fields(d, e);
    check(kc::g_field_puts == 2, "live fields: changed fields still apply");
    ++kc::g_failed_flushes;
    apply_fields(d, e);
    check(kc::g_field_puts == 3, "live fields: a failed write invalidates the unchanged-field fast path");
    g_defs_layered.clear();
    apply_fields(d, e);
    check(kc::g_field_puts == 4, "live fields: a world reset reapplies even at the same address");
    e.addr = 0x8000;
    apply_fields(d, e);
    check(kc::g_field_puts == 5, "live fields: another live record reapplies");
    d.fields["x"] = 4; kc::g_field_error = true;
    apply_fields(d, e);
    kc::g_field_error = false;
    apply_fields(d, e);
    check(kc::g_field_puts == 7, "live fields: a refused field remains retryable");
    // A child with an unchanged body must still follow a changed ancestor's fields.
    Def parent; parent.section = KILN_GD_BUFFS; parent.name = "CacheParent"; parent.fields = {{"p", 1}};
    parent.guid[0] = 0xfe;
    GEntry pe; pe.id = kc::fnv1a(parent.guid, 16); pe.name = parent.name; pe.clone = true;
    std::memcpy(pe.guid, parent.guid, 16);
    buffs.add(pe); g_defs.push_back(parent);
    d.base = parent.name;
    apply_fields(d, e);
    const auto before = kc::g_field_puts;
    g_defs[0].fields["p"] = 2;
    apply_fields(d, e);
    check(kc::g_field_puts == before + 2, "live fields: changed ancestor fields invalidate an unchanged child");
    d.base.clear();
    d.fields = {{"x", UINT64_C(9007199254740993)}};
    apply_fields(d, e);
    auto numeric_before = kc::g_field_puts;
    d.fields["x"] = 9007199254740992.0;
    apply_fields(d, e);
    check(kc::g_field_puts == numeric_before + 1,
          "live fields: lossy integer-to-float equality cannot skip a changed field");
    d.fields["x"] = 0.0;
    apply_fields(d, e);
    numeric_before = kc::g_field_puts;
    d.fields["x"] = -0.0;
    apply_fields(d, e);
    check(kc::g_field_puts == numeric_before + 1, "live fields: signed zero is a different encoded field value");
    kc::g_test_field_cache = false;
}

// Execute the production lookups with reflected types, a stock buff hash table and a moving perk map.
void test_stock_text_records() {
    make_game();
    make_world();
    g_defs.clear();
    g_def_at.clear();
    auto type = [](TType& t, const char* name, uint32_t kind, uint32_t size) {
        t.name = name;
        t.hash = kc::fnv1a(name, std::strlen(name));
        t.kind = kind;
        t.size = size;
    };
    type(text_ref, "keen::ObjectReference<keen::LocaTag>", K_REF, 16);
    type(buff_id, "keen::HashKey32", K_STRUCT, 4);
    type(buff_type, "keen::BuffType", K_STRUCT, kStride);
    type(coll_type, "keen::BuffTypeCollectionResource", K_STRUCT, 32);
    type(map_type, "keen::BuffTypeMap", K_STRUCT, 24);
    type(perk_type, "keen::Perk", K_STRUCT, 204);
    type(record_array, "keen::BlobArray<keen::BuffType>", K_BLOBARRAY, 8);
    type(bucket_array, "keen::BlobArray<keen::StaticHashMapEntry>", K_BLOBARRAY, 8);
    type(key_array, "keen::BlobArray<keen::BuffTypeId>", K_BLOBARRAY, 8);
    type(value_array, "keen::BlobArray<keen::uint32>", K_BLOBARRAY, 8);
    coll_type.fields[1].type_rec = 4;
    map_type.fields = {{"entries", 5, 0}, {"keys", 6, 8}, {"values", 7, 16}};
    buff_type.fields = {{"buffTypeId", 2, 0}, {"name", 3, 16}, {"description", 3, 32}};
    perk_type.fields = {{"name", 3, 0}, {"description", 3, 16}};
    kc::GameTextSlotLayout layout;
    g_can_get_buff = false;
    g_buff_slot_sig = -1;
    g_perk_grow = 0;
    check(!gd_text_layout(kc::kGameTextBuffs, &layout) && !gd_text_layout(kc::kGameTextPerks, &layout),
          "no registry slot or map evidence: no stock text backend even if the tables look plausible");
    g_can_get_buff = true;
    g_buff_slot_sig = 0x20;
    g_perk_grow = 1;
    g_perkreg_map = 0x90;
    check(gd_text_layout(kc::kGameTextPerks, &layout) && layout.name_off == 0 && layout.desc_off == 16,
          "perk tag at offset zero is valid");
    check(gd_text_layout(kc::kGameTextBuffs, &layout) && layout.name_off == 16 && layout.desc_off == 32,
          "buff fields and collection verified together");
    value_array.kind = K_STRUCT;
    check(!gd_text_layout(kc::kGameTextBuffs, &layout), "unknown buff index storage fails closed");
    value_array.kind = K_BLOBARRAY;
    map_type.fields[2].offset = 8;
    check(!gd_text_layout(kc::kGameTextBuffs, &layout), "overlapping keys and values cannot qualify the map");
    map_type.fields[2].offset = 16;
    text_ref.name = "keen::OtherLocaTag";
    check(!gd_text_layout(kc::kGameTextPerks, &layout), "an unrelated field with a similar name cannot qualify");
    text_ref.name = "keen::ObjectReference<keen::LocaTag>";

    std::string why;
    bool transient = false;
    kc::GameTextEntryLoc loc;
    uint8_t collection[16]{};
    check(gd_text_buff_coll_guid(collection), "the stock collection has one local identity");
    uintptr_t entries = 0, recs = 0;
    uint32_t n = 0;
    blob_array(g_coll, &entries, &n);
    blob_array(g_coll + 24, &recs, &n);
    auto* keys = reinterpret_cast<uint32_t*>(arena(n * 4));
    auto* indices = reinterpret_cast<uint32_t*>(arena(n * 4));
    auto array = [&](uintptr_t addr, uint32_t* data) {
        const int32_t rel = static_cast<int32_t>(uintptr_t(data) - addr);
        std::memcpy(reinterpret_cast<void*>(addr), &rel, 4);
        std::memcpy(reinterpret_cast<void*>(addr + 4), &n, 4);
    };
    array(g_coll + 8, keys);
    array(g_coll + 16, indices);
    for (uint32_t i = 0; i < n; ++i) {
        indices[i] = i;
        std::memcpy(&keys[i], reinterpret_cast<void*>(recs + i * kStride), 4);
        const uint32_t bucket[] = {i, 1};  // the fixture uses distinct low nine bits
        std::memcpy(reinterpret_cast<void*>(entries + (keys[i] & (kBuckets0 - 1)) * 8), bucket, sizeof bucket);
    }
    auto resolve_buff = [&] { return gd_text_resolve(kc::kGameTextBuffs, 0x7000, keys[1], collection, &loc, &transient, &why); };
    // Real client Pre ticks before build_sections initializes res_ready(); resolution must retry transiently, never refuse permanently.
    g_res_ready = false;
    check(!resolve_buff() && transient, "unready resource reader marks buff lookup transient");
    g_res_ready = true;
    check(resolve_buff() && loc.record == recs + kStride && !loc.mirrored, "stock buff resolves by id and row");
    const auto bucket = entries + (keys[1] & (kBuckets0 - 1)) * 8;
    const auto old_key = keys[2];
    keys[2] = keys[1];
    *reinterpret_cast<uint32_t*>(bucket + 4) = 2;
    check(!resolve_buff(), "ambiguous key in the same bucket refuses the lookup");
    keys[2] = old_key;
    *reinterpret_cast<uint32_t*>(bucket + 4) = 1;
    indices[1] = n;
    check(!resolve_buff(), "the buff count is never a valid record index");
    indices[1] = 1;
    check(mirror_init(&why) && build_header(&why) && buff_world(0x7000, &why), "install the production buff mirror");
    check(resolve_buff() && loc.record == BM.array + kStride && loc.orig == recs + kStride && loc.mirrored,
          "both the stock and live index must agree after relocation");
    ++*reinterpret_cast<uint32_t*>(BM.array + kStride);
    check(!resolve_buff(), "a recycled live buff row cannot authorize a write");
    --*reinterpret_cast<uint32_t*>(BM.array + kStride);
    indices[1] = 2;
    check(!resolve_buff(), "a conflicting stock index cannot authorize a mirror write");

    g_registry = arena(0x100);
    const auto map = uintptr_t(g_registry) + g_perkreg_map;
    auto set = [&](size_t off, const auto& value) { std::memcpy(reinterpret_cast<void*>(map + off), &value, sizeof value); };
    kc::E.hm_bits = 8; kc::E.hm_cap = 16; kc::E.hm_keys = 40; kc::E.hm_values = 64; kc::E.hm_count = 84;
    GEntry base;
    clone_guid(99999, base.guid);
    const uint32_t id = kc::fnv1a(base.guid, 16), index = id & 63;
    g_perk = uintptr_t(arena(perk_type.size));
    uint64_t bits = uint64_t{1} << index;
    uint32_t ids[64]{};
    ids[index] = id;
    uintptr_t records[64]{}, moved[64]{};
    records[index] = g_perk;
    set(8, &bits); set(16, uint64_t{64}); set(40, ids + 0); set(64, records + 0); set(84, 1u);
    auto resolve_perk = [&] { return gd_text_resolve(kc::kGameTextPerks, 0x7000, id, base.guid, &loc, &transient, &why); };
    g_res_ready = false;
    check(!resolve_perk() && transient, "unready resource reader marks perk lookup transient");
    g_res_ready = true;
    g_perk_grow = 0;
    check(!resolve_perk() && !transient, "unverified perk map layout fails non-transiently");
    g_perk_grow = 1;
    check(resolve_perk() && loc.record == g_perk, "lookup agrees with the resource for this GUID");
    set(64, moved + 0);
    moved[index] = g_perk + 4;
    check(!resolve_perk(), "replaced perk map pointing elsewhere is refused");
    moved[index] = g_perk;
    check(resolve_perk(), "grown map pointing at the same resource is valid");
    ++base.guid[0];
    check(!resolve_perk(), "different resource identity refused before a lookup");
    --base.guid[0];
    kc::game_text_strip_originals = [](uint8_t kind, uint32_t, uintptr_t addr, uint8_t* copy, size_t) {
        if (kind == kc::kGameTextPerks && addr == g_perk) copy[0] = 77;
    };
    Def clone;
    clone.section = KILN_GD_PERKS;
    std::vector<uint8_t> bytes;
    check(build_bytes(clone, base, &perk_type, "debugName", &bytes, &why) && bytes[0] == 77,
          "perk clone invokes stock tag restoration on its private copy");
    kc::game_text_strip_originals = nullptr;
}

int main() {
    try {
        test_room();
        test_header_reaches_the_records();
        test_records_reach_their_lists();
        test_sizes();
        test_slots_and_map();
        test_batches();
        test_no_room_results();
        test_results();
        test_stand_in_for_a_refused_buff();
        test_unchanged_live_fields();
        test_stock_text_records();
    } catch (const std::exception& e) {
        std::printf("FAIL threw: %s\n", e.what());
        ++failures;
    }
    std::printf("buffroom-test: %d checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
