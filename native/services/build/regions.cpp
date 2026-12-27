// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.build's save regions: its chunks join the game's save list; keep/release are Kiln's records)
// gate: raw-function resolves return-address anchors build/RetSaveRegions* for caller classification
// Kiln save regions. The game saves voxel edits only inside player-base build zones. build/SaveRegions builds the list of
// the active (not abandoned) base zones from BuildZoneSystem: entries {BaseId[16], float3 min, pad, float3 max, pad},
// 0x30 bytes, in a game array {data, count, capacity, grow}. Three places in the game call it (docs/re/build.md §12):
//  - the world save, which writes one base record per entry: its BaseId, its bounds, the stored 32-cell chunks whose 16 m
//    box touches the bounds, of each only the 4 m blocks (8 cells a side) that touch them too (the rest written empty:
//    it regrows), and the water inside them. The loader applies every record it finds, base or not; the world list
//    counts the records as Flame Altars;
//  - the step that publishes the base zones to the ECS when BuildZoneSystem changed: the base areas the game's systems
//    group stations, storage and beds by, and every client receives;
//  - an ECS callback that asks which entities stand inside a base.
// Kiln remembers the 16 m chunks its own writes touched (kiln/data/kiln.build/regions/<world GUID>.json, written
// atomically when it changes). Into the world save's list only, after the game's own entries, it appends boxes for the
// kept chunks the entries of that same list do not save whole (every 4 m block), so the save keeps Kiln's edits outside
// bases too, without a box (and a Flame Altar in the world list) for chunks a base saves already. The other two callers
// get the game's list as its builder wrote it. When a game update breaks the world save's call-site pattern, every
// caller gets the boxes, as up to 0.2.0-dev.30.8: a lost edit is worse than extra altars. The game's voxel writer keeps
// at most 4,096 stored chunks per record, so a base that touches more chunks does not count as saving any. The loader
// accepts at most 256 records in total. Kiln counts the game's entries and reserves 32 more for non-base data (below).
// Pack exact neighbours first; for many records try spatial groups, normally <=512 chunk positions, <=1,024 under
// slot pressure. These are estimates for the separately limited terrain and water sections, not byte guarantees.
// If still short of slots keep groups saving the most uncovered chunks; break ties by lowest (x,y,z).
// A box's 0.05 m inset rounds half away from zero to chunk faces in the save's 0.5 m cells: min = 32*lo, max = 32*(hi+1).
// The loader requires min < max, every bound > -1000, y < 9192 and x/z < 21480 (all strict). Only chunks with
// x/z in [-31,670], y in [-31,286] can have boxes: others are left out before merging, with one warning per save.
// Skipped chunks stay in the JSON. Every caller that gets boxes uses the same budget and filters.
// Thanks bisdat (kiln#136) for the covered-chunk filter and its bounds checks.
#ifdef _WIN32
#include <windows.h>
#endif

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <optional>
#include <vector>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <map>
#include <set>
#include <sstream>
#include <string>
#include <string_view>

#include "kept_chunks.h"

#ifndef KILN_REGIONS_HOST_TEST
#include <cstddef>

#include "game_functions/build.g.h"
#include "internal.h"
#include "services/kiln_caps.h"
#include "services/kiln_saves.h"
#endif

namespace kb {
#ifdef KILN_REGIONS_HOST_TEST
bool regions_lifecycle_safe();
#endif
namespace {

constexpr int kChunk = 32;              // cells per store chunk edge (16 m)
constexpr int kBlock = 8;               // cells per edge of the blocks the save keeps or drops (4 m)
constexpr int kBlocks = kChunk / kBlock;  // blocks per chunk edge: 4, 64 blocks per chunk
constexpr uint64_t kWholeChunk = ~uint64_t{0};
constexpr size_t kEntry = 0x30;         // one entry of the game's region list
constexpr size_t kContainerRecords = 256;  // client 0x14106d3b1: the entire container, not just baseNN
// This hook sees the bases but not metadata, settings, entities, etc. Observed: 10-11 other records. Reserve 32
// (roughly triple that) for those and variation; never subtract from an unsigned count that may exceed the limit.
constexpr size_t kBaseSlots = kContainerRecords - 32;
size_t box_budget(uint64_t entries) { return entries < kBaseSlots ? kBaseSlots - static_cast<size_t>(entries) : 0; }
// The game's voxel writer collects a record's stored chunks into a fixed scratch array of 4,096 keys on its stack and
// skips every chunk past it without a word, in hash order, so the loss is scattered over the whole record (server
// 0x83d200, the array set up at 0x83d2f8, grow callback 0x832de0; client 0x10b89b0, 0x10b8aa8, 0x10ae690;
// docs/re/build.md §12).
constexpr double kWriterChunks = 4096;
// The base reader checks two encoded byte lengths, terrain then water (client 0x140e1a721, 0x140e1a7ae).
// Here we have positions, not stored blocks, water columns or encoded lengths. At the observed ~1.1 KB/chunk,
// 512 positions cost ~0.55 MB, 1,024 ~1.1 MB vs 10 MiB *per section*. Include gaps in the volume. Splitting for
// worst-case encoding instead would itself make ordinary building-heavy saves exceed the hard container limit.
constexpr int kBoxChunks = 512, kPressureChunks = 1024;
static_assert(kPressureChunks <= kWriterChunks);
constexpr int64_t kLoadMin = -1000;
constexpr int64_t kLoadMax[3] = {21480, 9192, 21480};

struct Box {
    int32_t lo[3], hi[3];  // chunk coordinates, inclusive
};

// An entry's bounds, as the voxel serializer gets them.
struct RegionBounds {
    float lo[3], hi[3];
};
struct RegionCoverage {
    size_t overlaps_base = 0;  // kept chunks the entries save whole
    size_t outside_bases = 0;  // kept chunks they save in part or not at all: Kiln's boxes
};
bool valid_region(const RegionBounds& b) {
    for (int axis = 0; axis < 3; ++axis)
        if (!std::isfinite(b.lo[axis]) || !std::isfinite(b.hi[axis]) || b.lo[axis] > b.hi[axis])
            return false;
    return true;
}
// The serializer's own rule (docs/re/build.md §12), first step: a stored chunk goes into the blob of every entry its 16 m
// box [16c, 16c + 16] touches, edges included.
bool chunk_touches_region(const std::array<int32_t, 3>& chunk, const RegionBounds& region) {
    if (!valid_region(region)) return false;
    constexpr double metres_per_chunk = 0.5 * kChunk;
    for (int axis = 0; axis < 3; ++axis) {
        const double lo = static_cast<double>(chunk[axis]) * metres_per_chunk;
        const double hi = lo + metres_per_chunk;
        if (hi < region.lo[axis] || lo > region.hi[axis]) return false;
    }
    return true;
}
// Second step: of such a chunk, only the 4 m blocks whose own box touches the entry's bounds (edges included) keep their
// cells in that blob; the others are written empty, and the loader leaves an empty block as the world generates it. Bit
// x + 4y + 16z for block (x, y, z), as the serializer walks them. The values are whole metres and the entry's floats,
// so these comparisons in double give the game's float results.
uint64_t blocks_saved_by(const std::array<int32_t, 3>& chunk, const RegionBounds& region) {
    if (!chunk_touches_region(chunk, region)) return 0;
    constexpr double metres_per_block = 0.5 * kBlock;
    unsigned touched[3] = {};  // per axis: the block rows that touch the bounds
    for (int axis = 0; axis < 3; ++axis) {
        const double first = static_cast<double>(chunk[axis]) * (0.5 * kChunk);
        for (int i = 0; i < kBlocks; ++i) {
            const double lo = first + i * metres_per_block, hi = lo + metres_per_block;
            if (lo <= region.hi[axis] && region.lo[axis] <= hi) touched[axis] |= 1u << i;
        }
    }
    uint64_t saved = 0;
    for (int z = 0; z < kBlocks; ++z)
        for (int y = 0; y < kBlocks; ++y)
            for (int x = 0; x < kBlocks; ++x)
                if ((touched[0] >> x & 1) && (touched[1] >> y & 1) && (touched[2] >> z & 1))
                    saved |= uint64_t{1} << (x + kBlocks * y + kBlocks * kBlocks * z);
    return saved;
}
// The 16 m chunk positions an entry's bounds touch, edges included (the serializer's first step): chunk c of an axis
// touches [lo, hi] when 16c <= hi and lo <= 16c + 16. The most stored chunks the voxel writer can collect for it.
double chunk_positions(const RegionBounds& b) {
    double n = 1;
    for (int axis = 0; axis < 3; ++axis) n *= std::floor(b.hi[axis] / 16.0) - std::ceil(b.lo[axis] / 16.0) + 2;
    return n;
}
// Every block of the chunk is in the blob of some entry: the loader applies each blob's blocks and skips its empty ones,
// so blocks two bases save between them count too. An entry whose bounds touch more chunk positions than the writer
// collects may lose any of its chunks (a zone a mod made larger than 240 m, or exactly 240 m with faces on the 16 m
// grid): it counts as saving none, and Kiln's kept chunks in it keep their boxes.
bool chunk_saved_whole(const std::array<int32_t, 3>& chunk, const std::vector<RegionBounds>& native) {
    uint64_t saved = 0;
    for (const RegionBounds& b : native)
        if (chunk_positions(b) <= kWriterChunks && (saved |= blocks_saved_by(chunk, b)) == kWholeChunk) return true;
    return false;
}
// The kept chunks the game's entries do not save whole: those outside every base, and those on a base's edge that reach
// outside it (Kiln knows only which 16 m chunks its edits touched, not where in them). They stay in g_chunks and the
// JSON either way: a base can move, shrink, be abandoned or go, and the next save then needs Kiln's boxes for them again.
using ChunkSet = std::set<std::array<int32_t, 3>>;
ChunkSet chunks_outside_regions(const ChunkSet& chunks, const std::vector<RegionBounds>& native) {
    ChunkSet outside;
    for (const auto& chunk : chunks)
        if (!chunk_saved_whole(chunk, native)) outside.insert(chunk);
    return outside;
}
RegionCoverage classify_chunks(const ChunkSet& chunks, const std::vector<RegionBounds>& native) {
    const auto outside = chunks_outside_regions(chunks, native);
    return {chunks.size() - outside.size(), outside.size()};
}

// Who called the builder: its return address against the three call sites sigdb resolves (0 = not resolved).
enum class Caller { WorldSave, BaseZones, BaseQuery, Unknown };
struct CallSites {
    uintptr_t world_save = 0, base_zones = 0, base_query = 0;
};
Caller classify_caller(uintptr_t ret, const CallSites& s) {
    if (ret && ret == s.world_save) return Caller::WorldSave;
    if (ret && ret == s.base_zones) return Caller::BaseZones;
    if (ret && ret == s.base_query) return Caller::BaseQuery;
    return Caller::Unknown;
}
// Kiln's boxes go where the game saves terrain. With the world save's call site resolved, only the world save gets
// them: the base zones and the base query get the list as the game's builder wrote it, whether their own call sites
// resolved or not. Without it Kiln cannot tell the save from the other callers, so every caller gets them, as up to
// 0.2.0-dev.30.8: extra Flame Altars and base zones (the game's base grouping goes wrong past 16 zones) are better than
// edits the save drops. A call Kiln cannot place: judge_caller below.
bool kiln_boxes_for(Caller c, const CallSites& s) { return !s.world_save || c == Caller::WorldSave; }

// Another mod's detour in front of Kiln's (on the builder, or a caller of it) changes the return address Kiln's hook
// sees, so a call is also placed by the return addresses below it on the stack. Where one lies: in the game exe, in one
// of Kiln's own modules (kiln-core.dll, kiln-*.dll: another Kiln link on the builder), in one of the system's
// (system_module: Windows' or Wine's ntdll, kernel32 and kernelbase, the C runtime: a thread's start, never a mod's hook),
// or anywhere else: another module (named) or memory no module holds (a hook's relay or stub).
enum class Place { Game, Kiln, System, Other };
// The modules every thread starts in (ntdll!RtlUserThreadStart, kernel32!BaseThreadInitThunk) and the C runtime's, the
// same names under Wine. A worker thread's stack reaches them within a few frames: counted as another module, a
// base-zone or base-query call whose own site did not resolve would get Kiln's boxes, and past 16 zones the game's base
// areas go wrong. No mod's detour lives in them.
bool system_module(const std::string& file) {
    static constexpr const char* names[] = {"ntdll.dll",        "kernel32.dll",       "kernelbase.dll", "ucrtbase.dll",
                                            "msvcrt.dll",       "vcruntime140.dll",   "vcruntime140_1.dll",
                                            "msvcp140.dll"};
    std::string low = file;
    for (char& c : low) c = static_cast<char>(c >= 'A' && c <= 'Z' ? c + 32 : c);
    for (const char* n : names)
        if (low == n) return true;
    return false;
}
struct Frame {
    uintptr_t at = 0;
    Place place = Place::Game;
    std::string module;  // Other: the module's file name ("" = no module); Kiln: the module's file name
    uint64_t offset = 0;  // from the module's base
};
constexpr size_t kWalkFrames = 8;  // return addresses looked at, from the one Kiln's hook returns to
// How a call was placed: its return address is a known site, or a deeper frame is; or no known site within
// kWalkFrames (or above the first system frame, where the walk ends) and a frame outside the game exe, Kiln and the
// system (another module's code is on the way: it may be the world save), or a walk that did not get past the return
// address; or only the game's own frames (a caller Kiln does not know).
enum class Found { Site, Deeper, Foreign, Unwalked, GameOnly };
struct CallerVerdict {
    Caller kind = Caller::Unknown;
    Found how = Found::Site;
    bool boxes = false;
    Frame via;  // Deeper: the frame at the known site; Foreign: the first frame outside the game exe and Kiln
};
// `frames`: the return addresses from the one Kiln's hook returns to (`ret`, first) down, as far as the stack could
// be walked. A call Kiln cannot place gets the boxes, unless every frame looked at is the game's own: the world save's
// own call through another mod's detour must not lose players' edits at every save.
CallerVerdict judge_caller(uintptr_t ret, const std::vector<Frame>& frames, const CallSites& s) {
    CallerVerdict v;
    v.kind = classify_caller(ret, s);
    if (v.kind == Caller::Unknown) {
        v.how = Found::GameOnly;
        const size_t n = std::min(frames.size(), kWalkFrames);
        // the walk ends at the first frame in a system module: below it lies the thread's start, not the call chain
        // that reached the builder (and under Wine nothing that unwinds cleanly)
        size_t m = 0;
        while (m < n && frames[m].place != Place::System) ++m;
        for (size_t i = 0; i < m && v.kind == Caller::Unknown; ++i)
            if ((v.kind = classify_caller(frames[i].at, s)) != Caller::Unknown) {
                v.how = Found::Deeper;
                v.via = frames[i];
            }
        for (size_t i = 0; i < m && v.kind == Caller::Unknown; ++i)
            if (frames[i].place == Place::Other) {
                v.how = Found::Foreign;
                v.via = frames[i];
                break;
            }
        // the builder called straight from a system module: no game code placed it, so it may be the world save
        if (v.kind == Caller::Unknown && n > 0 && m == 0) {
            v.how = Found::Foreign;
            v.via = frames[0];
        }
        if (v.how == Found::GameOnly && n < 2) v.how = Found::Unwalked;
    }
    v.boxes = v.kind != Caller::Unknown ? kiln_boxes_for(v.kind, s) : !s.world_save || v.how != Found::GameOnly;
    return v;
}
std::string frame_text(const Frame& f) {
    char b[64];
    std::snprintf(b, sizeof b, "0x%llx", static_cast<unsigned long long>(f.at));
    if (f.place == Place::Game) return std::string(b) + " (in the game)";
    if (f.module.empty()) return std::string(b) + " (in no module: a hook's relay or stub)";
    std::snprintf(b, sizeof b, "+0x%llx", static_cast<unsigned long long>(f.offset));
    return f.module + b;
}
#ifdef _WIN32
// A Kiln module's file name: kiln-core.dll, kiln-<service or plugin>.dll (kiln.hooks' own rule).
bool kiln_module(const std::string& file) {
    std::string low = file;
    for (char& c : low) c = static_cast<char>(c >= 'A' && c <= 'Z' ? c + 32 : c);
    return low.size() > 9 && low.rfind("kiln-", 0) == 0 && low.compare(low.size() - 4, 4, ".dll") == 0;
}
// The module that holds a return address. RtlPcToFileHeader reads the loader's lookup table without its lock; a module's
// name is read once (GetModuleFileNameW) and kept.
Frame place_of(uintptr_t at) {
    static const uintptr_t game = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
    static std::mutex mu;
    static std::map<uintptr_t, std::string> names;
    Frame f;
    f.at = at;
    void* base = nullptr;
    if (!at || !RtlPcToFileHeader(reinterpret_cast<void*>(at), &base) || !base) {
        f.place = Place::Other;
        return f;
    }
    const uintptr_t b = reinterpret_cast<uintptr_t>(base);
    f.offset = at - b;
    if (b == game) return f;
    std::lock_guard lock(mu);
    auto it = names.find(b);
    if (it == names.end()) {
        wchar_t path[MAX_PATH]{};
        char text[MAX_PATH * 3]{};
        const DWORD len = GetModuleFileNameW(reinterpret_cast<HMODULE>(base), path, MAX_PATH);
        const wchar_t* name = path;
        for (DWORD i = 0; i < len; ++i)
            if (path[i] == L'\\' || path[i] == L'/') name = path + i + 1;
        if (!len || !WideCharToMultiByte(CP_UTF8, 0, name, -1, text, sizeof text, nullptr, nullptr)) text[0] = 0;
        it = names.emplace(b, text[0] ? text : "an unnamed module").first;
    }
    f.module = it->second;
    f.place = kiln_module(f.module) ? Place::Kiln : system_module(f.module) ? Place::System : Place::Other;
    return f;
}
// The stack below the caller of this function, from `ret` (the return address Kiln's hook returns to) down, at most
// kWalkFrames: RtlCaptureStackBackTrace unwinds through every frame with unwind data. `ret` comes first even when the
// walk does not reach it (then nothing follows it).
std::vector<Frame> walk_from(uintptr_t ret) {
    void* raw[32] = {};
    const USHORT n = RtlCaptureStackBackTrace(0, 32, raw, nullptr);
    std::vector<Frame> out;
    if (!ret) return out;
    out.push_back(place_of(ret));
    USHORT i = 0;
    while (i < n && reinterpret_cast<uintptr_t>(raw[i]) != ret) ++i;
    for (++i; i < n && out.size() < kWalkFrames; ++i) out.push_back(place_of(reinterpret_cast<uintptr_t>(raw[i])));
    return out;
}
#endif

// What kiln.build says when it starts about the three call sites: a line in kiln.log (a warning when a name did not
// resolve) and the text of its kiln.caps row, which is unavailable when Kiln's boxes reach every caller.
constexpr char kCallersRow[] = "build.persist_callers";
struct SitesNotice {
    bool warn = false, available = true;
    std::string text;
};
SitesNotice sites_notice(const CallSites& s) {
    const std::pair<const char*, uintptr_t> names[] = {{"build/RetSaveRegionsWorldSave", s.world_save},
                                                       {"build/RetSaveRegionsBaseZones", s.base_zones},
                                                       {"build/RetSaveRegionsBaseQuery", s.base_query}};
    std::string missing;
    for (const auto& [name, at] : names)
        if (!at) missing += (missing.empty() ? "" : ", ") + std::string(name);
    // a call Kiln cannot place (judge_caller) gets the boxes too: it may be the world save behind another mod's hook
    const char* unplaced = " (a call it cannot place, through another module or on a stack it cannot walk, gets them "
                           "too: it may be the world save)";
    if (missing.empty())
        return {false, true,
                std::string("the save-region builder's three call sites resolved: Kiln's save boxes go into the world "
                            "save's region list only") + unplaced};
    if (s.world_save)
        return {true, true,
                "sigdb names not resolved on this game build: " + missing + ". Kiln's save boxes still go into the world "
                "save's region list only" + unplaced + "; the other callers of the save-region builder get none"};
    return {true, false,
            "sigdb names not resolved on this game build: " + missing + ". Kiln cannot tell the world save from the "
            "other callers of the save-region builder, so every caller gets Kiln's save boxes, as up to "
            "0.2.0-dev.30.8: each box is one more Flame Altar in the world list and a base zone the game's systems "
            "group stations, storage and beds by"};
}
#ifndef KILN_REGIONS_HOST_TEST
void report_callers_row(bool available, const std::string& text) {
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(kstr(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(void*) || !caps->report) return;
    caps->report(g_owner, kstr(kCallersRow), available ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                 available ? KILN_CAP_REASON_NONE : KILN_CAP_REASON_SYMBOL_MISSING, kstr(text));
}
#endif
void announce_sites(const CallSites& s) {
    const SitesNotice n = sites_notice(s);
    if (n.warn) KB_W("save regions: %s", n.text.c_str());
    else KB_I("save regions: %s", n.text.c_str());
    report_callers_row(n.available, n.text);
}

std::atomic<bool> g_water_told{false};       // kiln.log said once that a Kiln box's water save got its chunk bounds
std::atomic<bool> g_base_water_told{false};  // ... and that a base's got the bounds its load reads
bool g_fix_base_water = true;  // kiln/config/build.json "fixBaseWaterSave" (default on); set before the hook installs
std::mutex g_mu;
std::set<std::array<int32_t, 3>> g_chunks;  // Kiln-kept chunks (cell coordinates / 32)
std::string g_world;                         // world GUID text the set belongs to ("" = unknown yet)
bool g_dirty = false;
bool g_lifecycle_ok = false;
std::filesystem::path g_dir;                 // kiln/data/kiln.build/regions
bool g_boxes_stale = true;                   // g_chunks changed since the last plan
std::filesystem::path g_file;
std::chrono::steady_clock::time_point g_next_unknown_warning{};
#ifndef KILN_REGIONS_HOST_TEST
const KilnSavesApi* g_saves = nullptr;
#endif
CallSites g_sites;  // set once by regions_install, before the hook can run
std::atomic<uint64_t> g_saves_seen{0}, g_boxes_added{0};
std::atomic<bool> g_unknown_told{false}, g_foreign_told{false}, g_unwalked_told{false}, g_deeper_told{false},
    g_header_told{false};

// What one save needs from Kiln, and the last one logged (under g_mu).
struct Omissions {
    size_t outside = 0, over_budget = 0;
    size_t total() const { return outside + over_budget; }
    bool operator==(const Omissions&) const = default;
};
struct SavePlan {
    std::vector<Box> boxes;
    size_t kept = 0, covered = 0;  // kept chunks; those the game's entries of the same list save whole already
    Omissions omitted;
    bool bounds = false;  // false: unreadable bounds do not count as game coverage
};
struct LoggedPlan {
    uint64_t added = ~uint64_t{0}, wanted = 0, kept = 0, covered = 0, entries = 0;
    Omissions omitted;
    bool bounds = false;
    bool operator==(const LoggedPlan&) const = default;
};
struct PlanCache {
    bool valid = false, bounds = false;
    std::vector<RegionBounds> native;
    size_t budget = 0;
    SavePlan plan;
};
PlanCache g_plan;
LoggedPlan g_last_log;

#ifndef KILN_REGIONS_HOST_TEST
std::string guid_text(const uint8_t g[16]) {
    char b[40];
    // Windows GUID text: first three groups little-endian
    std::snprintf(b, sizeof b, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", g[3], g[2], g[1],
                  g[0], g[5], g[4], g[7], g[6], g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]);
    return b;
}

std::string current_world() {
    if (!g_saves) return "";
    KilnSavesStatus st{};
    st.size = sizeof st;
    if (g_saves->status(&st) != KILN_OK || !st.has_guid) return "";
    return guid_text(st.world_guid);
}

#endif

// One file per world: kiln/data/kiln.build/regions/<world GUID>.json (a game client hosts several worlds).
void read_file_locked() {
    std::error_code ec;
    if (g_file.empty() || !std::filesystem::exists(g_file, ec)) return;
    std::ifstream f(g_file);
    std::stringstream ss;
    ss << f.rdbuf();
    const std::string s = ss.str();
    // tiny hand parser: {"format":1,"world":"<guid>","chunks":[x,y,z,x,y,z,...]}
    const size_t p = s.find("\"chunks\"");
    if (p == std::string::npos) return;
    const size_t a = s.find('[', p), e = a == std::string::npos ? a : s.find(']', a);
    if (e == std::string::npos) return;
    std::vector<int32_t> v;
    std::stringstream in(s.substr(a + 1, e - a - 1));
    for (std::string tok; std::getline(in, tok, ',');) {
        char* end = nullptr;
        const long n = std::strtol(tok.c_str(), &end, 10);
        if (end != tok.c_str()) v.push_back(static_cast<int32_t>(n));
    }
    for (size_t i = 0; i + 2 < v.size(); i += 3) g_chunks.insert({v[i], v[i + 1], v[i + 2]});
}

void save_locked() {
    if (!g_dirty || g_file.empty()) return;
    std::string s = "{\n  \"format\": 1,\n  \"world\": \"" + g_world + "\",\n  \"chunk_cells\": 32,\n  \"chunks\": [";
    bool first = true;
    for (const auto& c : g_chunks) {
        s += first ? "" : ",";
        s += std::to_string(c[0]) + "," + std::to_string(c[1]) + "," + std::to_string(c[2]);
        first = false;
    }
    s += "]\n}\n";
    std::error_code ec;
    std::filesystem::create_directories(g_file.parent_path(), ec);
    std::filesystem::path tmp = g_file;
    tmp += L".tmp";
    {
        std::ofstream f(tmp, std::ios::binary | std::ios::trunc);
        f << s;
        f.flush();
        if (!f) return;
    }
#ifdef KILN_REGIONS_HOST_TEST
    std::filesystem::rename(tmp, g_file, ec);
    if (ec) return;
#else
    if (!MoveFileExW(tmp.c_str(), g_file.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)) return;
#endif
    g_dirty = false;
}

// End a session even if it never acquired an identity. Never carry its pending chunks into another world.
void close_locked() {
    save_locked();  // same best-effort atomic flush used on a known-identity switch
    g_chunks.clear();
    g_world.clear();
    g_file.clear();
    g_next_unknown_warning = {};
    g_dirty = false;
    g_boxes_stale = true;
    g_last_log = {};
    g_plan = {};  // its region list was the closed world's (kept_chunks reads it; the next save plans again anyway)
}

void KILN_CALL on_world(const KilnWorldEvent* ev, void*) {
    if (ev->kind != KILN_WORLD_SERVER || ev->event != KILN_WORLD_STOPPING) return;
    terrain_budget_reset();
    vox_world_closed();
    voxel_save_world_closed();
    transient_world_closed();
    block_world_closed();
    fog_jobs_world_closed();
    std::lock_guard lock(g_mu);
    close_locked();  // independent of the order kiln.saves receives the same event
}

// Binds the set to the running world (kiln.saves' GUID): a different world saves the old set and loads its own.
// Chunks kept before the GUID is known (a brand-new world before its first save) move into the world's set.
void load_locked() {
    const std::string w = current_world();
    if (w == g_world) return;
    if (w.empty()) {
        close_locked();
        return;
    }
    std::set<std::array<int32_t, 3>> pending;
    if (g_world.empty()) pending.swap(g_chunks);
    else save_locked();
    g_chunks.clear();
    g_world = w;
    g_next_unknown_warning = {};
    g_file = g_dir.empty() ? std::filesystem::path{} : g_dir / (w + ".json");
    read_file_locked();
    const size_t loaded = g_chunks.size();
    for (const auto& c : pending) g_chunks.insert(c);
    g_dirty = g_chunks.size() != loaded;
    g_boxes_stale = true;
    g_last_log = {};
    g_plan = {};  // the old world's region list is not this world's (kept_chunks reads it; the next save plans again anyway)
    KB_I("save regions: %zu chunk(s) kept for world %s (%s)", loaded, w.c_str(), reinterpret_cast<const char*>(g_file.u8string().c_str()));
}

// A Kiln box's inset rounds to chunk faces (box_bounds, kept_bound). These int64 calculations are exact even for
// extreme coordinates in a record file: no float rounding or int32 overflow before an un-loadable chunk is rejected.
bool chunk_loadable(const std::array<int32_t, 3>& c) {
    for (int k = 0; k < 3; ++k) {
        const int64_t lo = static_cast<int64_t>(c[k]) * kChunk, hi = lo + kChunk;
        if (!(lo < hi && lo > kLoadMin && hi > kLoadMin && lo < kLoadMax[k] && hi < kLoadMax[k])) return false;
    }
    return true;
}
// Exact runs tile the uncovered chunks without overlapping. Pack their solid boxes into slabs, counting the
// actual uncovered chunks in each. All geometry below is after the coordinate filter (volume <= 702*318*702).
int box_volume(const Box& b) {
    return (b.hi[0] - b.lo[0] + 1) * (b.hi[1] - b.lo[1] + 1) * (b.hi[2] - b.lo[2] + 1);
}
int longest_axis(const Box& b) {
    int axis = 0;
    for (int k = 1; k < 3; ++k) if (b.hi[k] - b.lo[k] > b.hi[axis] - b.lo[axis]) axis = k;
    return axis;
}
struct Group { Box box; size_t kept; };
void split_solid(const Box& b, int cap, std::vector<Group>& out) {
    const int volume = box_volume(b);
    if (volume <= cap) {
        out.push_back({b, static_cast<size_t>(volume)});
        return;
    }
    const int axis = longest_axis(b), cross = volume / (b.hi[axis] - b.lo[axis] + 1);
    const int step = std::max(1, cap / cross);
    for (int lo = b.lo[axis]; lo <= b.hi[axis]; lo += step) {
        Box slab = b;
        slab.lo[axis] = lo;
        slab.hi[axis] = std::min(lo + step - 1, b.hi[axis]);
        split_solid(slab, cap, out);
    }
}
using Points = std::vector<ChunkSet::value_type>;
void include_point(Box& b, const Points::value_type& c) {
    for (int k = 0; k < 3; ++k) {
        b.lo[k] = std::min(b.lo[k], c[k]);
        b.hi[k] = std::max(b.hi[k], c[k]);
    }
}
Box point_bounds(const Points& points) {  // nonempty
    Box b{};
    for (int k = 0; k < 3; ++k) b.lo[k] = b.hi[k] = points.front()[k];
    for (const auto& c : points) include_point(b, c);
    return b;
}
// Try the midpoint of each non-flat axis. Prefer the cut with the smallest combined occupied bounds, not
// necessarily the longest axis: a cut between two long builds can save both, while a cut across both wastes slots.
// Children are nonempty and disjoint: empty gaps never need separate records and each kept chunk counts once.
void pack_points(Points::iterator first, Points::iterator last, const Box& b, int cap, std::vector<Group>& out) {
    const int volume = box_volume(b);
    if (volume <= cap) {
        out.push_back({b, static_cast<size_t>(last - first)});
        return;
    }
    const int longest = longest_axis(b);
    int axis = longest, mid = 0, best = volume + 1;
    Box children[2];
    for (int i = 0; i < 3; ++i) {
        const int k = (longest + i) % 3;
        if (b.lo[k] == b.hi[k]) continue;
        const int plane = b.lo[k] + (b.hi[k] - b.lo[k]) / 2;
        Box halves[2] = {b, b};
        for (Box& h : halves) std::swap(h.lo, h.hi);  // inverse bounds; both halves receive at least one point
        for (auto it = first; it != last; ++it) include_point(halves[(*it)[k] > plane], *it);
        const int cost = box_volume(halves[0]) + box_volume(halves[1]);
        if (cost < best) {
            best = cost;
            axis = k;
            mid = plane;
            children[0] = halves[0];
            children[1] = halves[1];
        }
    }
    auto cut = std::partition(first, last, [=](const auto& c) { return c[axis] <= mid; });
    pack_points(first, cut, children[0], cap, out);
    pack_points(cut, last, children[1], cap, out);
}

// Runs along x, merged across z when equal, then across y.
std::vector<Box> exact_runs(const Points& points) {
    std::map<std::pair<int32_t, int32_t>, std::vector<int32_t>> rows;  // (y, z) -> sorted x
    for (const auto& c : points) rows[{c[1], c[2]}].push_back(c[0]);
    std::vector<Box> runs;
    for (auto& [yz, xs] : rows) {
        std::sort(xs.begin(), xs.end());
        for (size_t i = 0; i < xs.size();) {
            size_t j = i;
            while (j + 1 < xs.size() && xs[j + 1] == xs[j] + 1) ++j;
            runs.push_back(Box{{xs[i], yz.first, yz.second}, {xs[j], yz.first, yz.second}});
            i = j + 1;
        }
    }
    auto merge_axis = [](std::vector<Box> in, int axis) {
        std::sort(in.begin(), in.end(), [&](const Box& a, const Box& b) {
            for (int k = 0; k < 3; ++k) {
                if (k == axis) continue;
                if (a.lo[k] != b.lo[k]) return a.lo[k] < b.lo[k];
                if (a.hi[k] != b.hi[k]) return a.hi[k] < b.hi[k];
            }
            return a.lo[axis] < b.lo[axis];
        });
        std::vector<Box> out;
        for (const Box& b : in) {
            if (!out.empty()) {
                Box& l = out.back();
                bool same = true;
                for (int k = 0; k < 3; ++k)
                    if (k != axis && (l.lo[k] != b.lo[k] || l.hi[k] != b.hi[k])) same = false;
                if (same && l.hi[axis] + 1 == b.lo[axis]) {
                    l.hi[axis] = b.hi[axis];
                    continue;
                }
            }
            out.push_back(b);
        }
        return out;
    };
    runs = merge_axis(std::move(runs), 2);
    return merge_axis(std::move(runs), 1);
}

// Never erase skipped chunks from g_chunks or its JSON. Try exact and spatial plans; prefer full coverage,
// then fewer altars, then exact bounds. Only try the larger size target if the normal plans cannot fit.
std::vector<Box> boxes_for_chunks(const ChunkSet& chunks, size_t budget = kBaseSlots, Omissions* omitted = nullptr) {
    Points points;
    Omissions loss;
    for (const auto& c : chunks) {
        if (!chunk_loadable(c)) ++loss.outside;
        else if (budget) points.push_back(c);
    }
    loss.over_budget = chunks.size() - loss.outside;
    std::vector<Box> best;
    if (!points.empty()) {
        const auto runs = exact_runs(points);
        auto consider = [&](std::vector<Group>& groups) {
            size_t missed = 0;
            if (groups.size() > budget) {
                std::partial_sort(groups.begin(), groups.begin() + budget, groups.end(), [](const Group& a, const Group& b) {
                    if (a.kept != b.kept) return a.kept > b.kept;
                    return std::lexicographical_compare(a.box.lo, a.box.lo + 3, b.box.lo, b.box.lo + 3);
                });
                for (size_t i = budget; i < groups.size(); ++i) missed += groups[i].kept;
                groups.resize(budget);
            }
            if (missed < loss.over_budget || (missed == loss.over_budget && groups.size() < best.size())) {
                loss.over_budget = missed;
                best.clear();
                for (const Group& g : groups) best.push_back(g.box);
            }
        };
        for (int cap : {kBoxChunks, kPressureChunks}) {
            std::vector<Group> groups;
            for (const Box& b : runs) split_solid(b, cap, groups);
            consider(groups);
            if (!loss.over_budget && best.size() <= 64) break;  // no need to include gaps in a small exact plan
            groups.clear();
            pack_points(points.begin(), points.end(), point_bounds(points), cap, groups);
            consider(groups);
            if (!loss.over_budget) break;
        }
    }
    if (omitted) *omitted = loss;
    return best;
}

bool same_bounds(const std::vector<RegionBounds>& a, const std::vector<RegionBounds>& b) {
    return a.size() == b.size() && (a.empty() || std::memcmp(a.data(), b.data(), a.size() * sizeof(RegionBounds)) == 0);
}
// The boxes this save needs: over the kept chunks the game's entries do not save whole, or over every kept chunk when the
// entries could not be read (`native` null). The header's count still costs slots when its bounds are unreadable.
const SavePlan& plan_locked(const std::vector<RegionBounds>* native, size_t budget) {
    const bool bounds = native != nullptr;
    if (g_boxes_stale || !g_plan.valid || g_plan.budget != budget || g_plan.bounds != bounds ||
        (bounds && !same_bounds(g_plan.native, *native))) {
        SavePlan p;
        p.kept = g_chunks.size();
        p.bounds = bounds;
        if (bounds) {
            const ChunkSet outside = chunks_outside_regions(g_chunks, *native);
            p.covered = p.kept - outside.size();
            p.boxes = boxes_for_chunks(outside, budget, &p.omitted);
            g_plan.native = *native;
        } else {
            p.boxes = boxes_for_chunks(g_chunks, budget, &p.omitted);
            g_plan.native.clear();
        }
        g_plan.plan = std::move(p);
        g_plan.budget = budget;
        g_plan.bounds = bounds;
        g_plan.valid = true;
        g_boxes_stale = false;
    }
    return g_plan.plan;
}

struct GameArray {
    uint8_t* data;
    uint64_t count;
    uint64_t capacity;
    bool (*grow)(GameArray*, int64_t, uint8_t);
};

// A Kiln box's bounds in its record: `inset` metres inside its chunks (kInset: the serializer counts touching chunks as
// overlapping), or on them (0).
constexpr double kInset = 0.05;
void box_bounds(const Box& b, double inset, float lo[3], float hi[3]) {
    const double cs = 0.5 * kChunk;  // metres per chunk
    for (int k = 0; k < 3; ++k) {
        lo[k] = static_cast<float>(b.lo[k] * cs + inset);
        hi[k] = static_cast<float>((b.hi[k] + 1) * cs - inset);
    }
}

// Appends one region; false when the array cannot grow.
bool append(GameArray* a, const Box& b, uint32_t index) {
    if (a->capacity < a->count + 1) {
        if (!a->grow || !a->grow(a, -static_cast<int64_t>(a->count + 1), 1)) return false;
    }
    uint8_t* e = a->data + a->count * kEntry;
    std::memset(e, 0, kEntry);
    const uint32_t id[4] = {0x4e4c494bu /* "KILN" */, 0x444c4942u /* "BILD" */, index, 0x6b69726eu};
    std::memcpy(e, id, 16);
    float lo[3], hi[3];
    box_bounds(b, kInset, lo, hi);
    std::memcpy(e + 0x10, lo, sizeof lo);
    std::memcpy(e + 0x20, hi, sizeof hi);
    ++a->count;
    return true;
}

// The water save of one record (docs/re/build.md §12) counts its columns from the bounds it is handed, the load from the
// bounds the save file keeps, in whole half metres: a Kiln box's water was saved 31 columns a chunk side and dropped at
// load, which wants 32. `box` {min xyz, pad, max xyz, pad} exactly a Kiln box's (append's bounds): `out` gets the box's
// chunk bounds, the ones its load reads back, and the pads; false for any other bounds (a base's: the game's own save).
bool water_save_bounds(const float* box, float* out) {
    const double cs = 0.5 * kChunk;
    Box b{};
    for (int k = 0; k < 3; ++k) {
        const double lo = box[k], hi = box[4 + k];
        if (!std::isfinite(lo) || !std::isfinite(hi)) return false;
        const double n = std::floor(lo / cs), m = std::floor(hi / cs);
        if (n < INT32_MIN || m > INT32_MAX - 1 || m < n) return false;
        b.lo[k] = static_cast<int32_t>(n);
        b.hi[k] = static_cast<int32_t>(m);
    }
    float lo[3], hi[3];
    box_bounds(b, kInset, lo, hi);
    for (int k = 0; k < 3; ++k)
        if (std::memcmp(&lo[k], &box[k], sizeof(float)) != 0 || std::memcmp(&hi[k], &box[4 + k], sizeof(float)) != 0)
            return false;
    box_bounds(b, 0, lo, hi);
    for (int k = 0; k < 3; ++k) out[k] = lo[k], out[4 + k] = hi[k];
    out[3] = box[3];
    out[7] = box[7];
    return true;
}

// One bound of a record as the save file keeps it and its load reads it back (docs/re/build.md §12): the save writes
// trunc(2 v + 0.5 sign(v)) as an i32 of half metres (server 27054986 0x6fccd0: mulss 2.0, addss the sign times 0.5,
// cvttss2si), the load reads i * 0.5. In float, as the game computes it. False when that i32 cannot hold it (2 v from
// -2^31 up to below 2^31; past it cvttss2si gives its "integer indefinite") or v is not finite: the game's own value
// then stands.
bool kept_bound(float v, float* out) {
    if (!std::isfinite(v)) return false;
    float twice = v * 2.0f;
    twice += v > 0.f ? 0.5f : v < 0.f ? -0.5f : 0.f;
    if (!(twice >= -2147483648.f && twice < 2147483648.f)) return false;
    *out = static_cast<float>(static_cast<int32_t>(twice)) * 0.5f;
    return true;
}

// What the game's water save of one record is handed (hk_water_save): a Kiln box's chunk bounds (water_save_bounds),
// with the base fix on any other record's bounds as its load reads them back (kept_bound: the save then writes exactly
// the columns the load puts back, where it puts them), else the game's own bounds. The pads go through as handed.
enum class WaterSave { Game, KilnBox, Rounded };

WaterSave water_save_box(const float* box, bool fix_bases, float* out) {
    if (water_save_bounds(box, out)) return WaterSave::KilnBox;
    std::memcpy(out, box, 8 * sizeof(float));
    if (!fix_bases) return WaterSave::Game;
    float kept[8];
    std::memcpy(kept, box, sizeof kept);
    for (int k : {0, 1, 2, 4, 5, 6})
        if (!kept_bound(box[k], &kept[k])) return WaterSave::Game;
    std::memcpy(out, kept, sizeof kept);
    return WaterSave::Rounded;
}

// kiln/config/build.json {"fixBaseWaterSave": false}: the server admin's switch for the base water fix (read once, at
// start). The value when the file says it, nothing otherwise (no file, another type, a typo: the default, on). A small
// reader for one key of the top-level object: strings (with their escapes) and nested objects or arrays are stepped
// over, the first such key wins, its value must be exactly true or false; no comments.
std::optional<bool> fix_base_water_save_setting(std::string_view text) {
    constexpr std::string_view ws = " \t\r\n";
    int depth = 0;
    for (size_t i = 0; i < text.size(); ++i) {
        const char c = text[i];
        if (c == '{' || c == '[') ++depth;
        else if (c == '}' || c == ']') --depth;
        if (c != '"') continue;
        const size_t start = ++i;
        while (i < text.size() && text[i] != '"') i += text[i] == '\\' ? 2 : 1;
        if (i >= text.size()) return std::nullopt;
        if (depth != 1 || text.substr(start, i - start) != "fixBaseWaterSave") continue;
        size_t j = text.find_first_not_of(ws, i + 1);
        if (j == std::string_view::npos || text[j] != ':') continue;  // a string value, not the key
        j = text.find_first_not_of(ws, j + 1);
        if (j == std::string_view::npos) return std::nullopt;
        auto word = [&](std::string_view w) {
            const size_t end = j + w.size();
            return text.substr(j, w.size()) == w && (end == text.size() || std::string_view(" \t\r\n,}").find(text[end]) != std::string_view::npos);
        };
        if (word("true")) return true;
        if (word("false")) return false;
        return std::nullopt;
    }
    return std::nullopt;
}

struct HookCtx {
    GameArray* list;
    const std::vector<Box>* boxes;
    uint32_t added;
};
void append_all(void* p) {
    auto* c = static_cast<HookCtx*>(p);
    for (uint32_t i = 0; i < c->boxes->size(); ++i) {
        if (!append(c->list, (*c->boxes)[i], i)) break;
        ++c->added;
    }
}

// Guards around game memory. No frame here holds a C++ object with a destructor, as __try requires.
#ifdef _WIN32
bool guarded_copy(void* dst, const void* src, size_t n) {
    __try {
        std::memcpy(dst, src, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool guarded_append(HookCtx* c) {
    __try {
        append_all(c);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
#else  // the Linux host test: no structured exceptions there, and no game memory either
bool guarded_copy(void* dst, const void* src, size_t n) {
    std::memcpy(dst, src, n);
    return true;
}
bool guarded_append(HookCtx* c) {
    append_all(c);
    return true;
}
#endif

// The game's own entries, the ones its builder just wrote; false when the list is implausible or cannot be read.
bool read_game_entries(const GameArray& head, std::vector<RegionBounds>* out) {
    out->clear();
    if (head.count > kContainerRecords) return false;
    std::vector<uint8_t> raw(static_cast<size_t>(head.count) * kEntry);
    if (!raw.empty() && !guarded_copy(raw.data(), head.data, raw.size())) return false;
    for (uint64_t i = 0; i < head.count; ++i) {
        RegionBounds b{};
        std::memcpy(b.lo, raw.data() + i * kEntry + 0x10, sizeof b.lo);
        std::memcpy(b.hi, raw.data() + i * kEntry + 0x20, sizeof b.hi);
        if (!valid_region(b)) return false;
        out->push_back(b);
    }
    return true;
}

struct SaveRegionsActions {
    bool reset_voxel_save = false;
    bool compact_transient = false;
    bool begin_voxel_save = false;
    bool append_boxes = false;
};

// Decide which save-time side effects run for a SaveRegions caller. BaseZones/BaseQuery (~140/sec) never trigger a
// world save and must not reset the voxel-save plan or lock/compact the transient journal.
SaveRegionsActions save_regions_actions(const CallerVerdict& who) {
    SaveRegionsActions a{};
    if (who.kind == Caller::WorldSave) {
        a.reset_voxel_save = true;
        a.compact_transient = true;
        a.begin_voxel_save = true;
        a.append_boxes = who.boxes;
    } else {
        a.append_boxes = who.boxes;
    }
    return a;
}

// After the game's builder returned `r` and `list`: into the world save's list (into every caller's when the world
// save's call site did not resolve), after the game's entries, Kiln's boxes for the kept chunks the game's entries do
// not save whole. Lists for anyone else stay untouched.
// `frames`: the stack from `ret` down (walk_from); null when it was not walked.
void after_save_regions(uintptr_t ret, const uint8_t* r, GameArray* list, const CallSites& sites,
                        const std::vector<Frame>* frames = nullptr, const CallerVerdict* judged = nullptr) {
    const CallerVerdict who = judged ? *judged : judge_caller(ret, frames ? *frames : std::vector<Frame>{}, sites);
    if (who.kind == Caller::Unknown && sites.world_save && F.persist) {
        const unsigned long long at = ret;
        if (who.how == Found::Foreign && !g_foreign_told.exchange(true))
            KB_W("save regions: the save-region builder was called from 0x%llx, none of its three known callers within "
                 "%zu frames, through %s (another mod's hook?): Kiln adds its boxes to that list, as it may be the world "
                 "save", at, kWalkFrames, frame_text(who.via).c_str());
        else if (who.how == Found::Unwalked && !g_unwalked_told.exchange(true))
            KB_W("save regions: the save-region builder was called from 0x%llx, none of its three known callers, and "
                 "the stack could not be walked past it: Kiln adds its boxes to that list, as it may be the world save",
                 at);
        else if (who.how == Found::GameOnly && sites.base_zones && sites.base_query && !g_unknown_told.exchange(true))
            KB_W("save regions: the save-region builder was called from 0x%llx in the game, none of its three known "
                 "callers within %zu frames: Kiln adds no boxes to that list", at, kWalkFrames);
    } else if (who.how == Found::Deeper && !g_deeper_told.exchange(true)) {
        KB_I("save regions: the save-region builder's %s call reached Kiln's hook through 0x%llx; its call site %s was "
             "found deeper on the stack", who.kind == Caller::WorldSave ? "world save" :
             who.kind == Caller::BaseZones ? "base-zone" : "base-query", static_cast<unsigned long long>(ret),
             frame_text(who.via).c_str());
    }
    if (!who.boxes) return;
    if (!regions_lifecycle_safe() || !F.persist) return;
    if (!r || r[0] != 0 || !list) return;  // the game failed itself: leave it alone
    GameArray head{};
    if (!guarded_copy(&head, list, sizeof head) || head.count > head.capacity || (head.capacity && !head.data)) {
        if (!g_header_told.exchange(true))
            KB_E("save regions: the game's region list header is unreadable or inconsistent; this save keeps only the game's own regions");
        return;
    }
    std::vector<RegionBounds> native;
    const bool bounds = read_game_entries(head, &native);
    std::vector<Box> boxes;
    LoggedPlan now;
    {
        std::lock_guard lock(g_mu);
        load_locked();
        if (g_world.empty() || g_chunks.empty()) return;
        const SavePlan& p = plan_locked(bounds ? &native : nullptr, box_budget(head.count));
        boxes = p.boxes;
        now.wanted = p.boxes.size();
        now.kept = p.kept;
        now.covered = p.covered;
        now.omitted = p.omitted;
        now.bounds = p.bounds;
        if (g_dirty) save_locked();
    }
    now.entries = head.count;
    HookCtx c{list, &boxes, 0};
    if (!boxes.empty() && !guarded_append(&c)) {
        list->count = head.count;  // never hand the game a half-written entry
        KB_E("save regions: appending faulted; this save keeps only the game's own regions");
        return;
    }
    g_boxes_added.fetch_add(c.added, std::memory_order_relaxed);
    now.added = c.added;
    // Known saves always warn. With missing anchors the hot ECS calls can also look like saves.
    bool warn = now.omitted.total() || c.added < boxes.size();
    if (warn && who.kind == Caller::Unknown) {
        std::lock_guard lock(g_mu);
        const auto time = std::chrono::steady_clock::now();
        warn = time >= g_next_unknown_warning;
        if (warn) g_next_unknown_warning = time + std::chrono::seconds(30);
    }
    if (warn && (who.kind == Caller::WorldSave || who.kind == Caller::Unknown)) {
        std::string why;
        if (now.omitted.outside)
            why = std::to_string(now.omitted.outside) + " outside the area the game can load (too low, too high or past the map edge)";
        if (now.omitted.over_budget) {
            if (!why.empty()) why += "; ";
            why += std::to_string(now.omitted.over_budget) + " would need more save records than the game has room for";
        }
        if (!why.empty()) why = "left out " + std::to_string(now.omitted.total()) + " kept chunk(s): " + why + ". Edits there are not saved.";
        if (c.added < boxes.size()) {
            if (!why.empty()) why += " ";
            why += "The game's list took only " + std::to_string(c.added) + " of " + std::to_string(boxes.size()) +
                   " Kiln boxes. Edits in the remaining boxes may not be saved.";
        }
        KB_W("save regions: %s", why.c_str());
    }
    bool tell = false;
    {
        std::lock_guard lock(g_mu);
        if (!(now == g_last_log)) {
            g_last_log = now;
            tell = true;
        }
    }
    if (!tell || c.added < boxes.size()) return;
    if (!now.bounds)
        KB_I("save regions: the game's save now writes %u Kiln box(es) for %llu loadable kept chunk(s) after its %llu base "
             "region(s), whose bounds could not be read", c.added, static_cast<unsigned long long>(now.kept - now.omitted.total()),
             static_cast<unsigned long long>(head.count));
    else
        KB_I("save regions: the game's save now writes %u Kiln box(es) for %llu kept chunk(s) its %llu base region(s) "
             "do not save whole; the other %llu are saved with the bases", c.added,
             static_cast<unsigned long long>(now.kept - now.covered - now.omitted.total()), static_cast<unsigned long long>(head.count),
             static_cast<unsigned long long>(now.covered));
}

#ifndef KILN_REGIONS_HOST_TEST
void on_save_regions_after(kiln::gate::functions::build::saveRegions::AfterEvent& ev) {
    const uintptr_t ret = ev.caller();
    g_saves_seen.fetch_add(1, std::memory_order_relaxed);
    // Fast path: direct BaseZones / BaseQuery calls (~140/sec) are read-only queries, not world saves.
    const Caller direct = classify_caller(ret, g_sites);
    if (g_sites.world_save && (direct == Caller::BaseZones || direct == Caller::BaseQuery)) return;
    try {
        // the stack is walked only for a return address that is no known site (another mod's detour in front of Kiln's),
        // and only while the world save's site is known (without it every call gets the boxes anyway)
        std::vector<Frame> frames;
        const bool walk = g_sites.world_save && direct == Caller::Unknown;
        if (walk) frames = walk_from(ret);
        const CallerVerdict who = judge_caller(ret, frames, g_sites);
        const SaveRegionsActions act = save_regions_actions(who);
        uint8_t status = 1;
        const auto* r = (act.begin_voxel_save || act.append_boxes) && !ev.unwinding() && !ev.cancelled() &&
                                ev.result() && guarded_copy(&status, ev.result(), 1)
                            ? &status
                            : nullptr;
        auto* list = static_cast<GameArray*>(ev.list);
        // A qualified world save resets only its per-pass plan so the session-scoped compaction cache
        // survives across 30s autosaves. Unidentified callers only get the fallback boxes.
        if (act.reset_voxel_save) voxel_save_reset_plan();  // a failed save can leave an unconsumed list, even on this same step
        if (act.compact_transient) {
            try {
                transient_before_save();
            } catch (...) {
            }
        }
        // Snapshot only the game's active bases, before any Kiln boxes are appended.
        if (act.begin_voxel_save) voxel_save_begin(r && !status ? list : nullptr, ev.zones);
        after_save_regions(ret, r, list, g_sites, walk ? &frames : nullptr, &who);
    } catch (...) {
        // nothing may escape into the game's save
    }
}

// The world save's water save of one record (water_save_box): a Kiln box's gets the box's chunk bounds; with
// fixBaseWaterSave on (the default) every other record's gets its bounds as the load reads them back, else it goes
// through as the game wrote it. `box` is 16-byte aligned (the game reads it with movaps), so is the thread_local copy.
alignas(16) thread_local float t_water_box[8];

void on_water_save_before(kiln::gate::functions::build::waterSaveRecord::BeforeEvent& ev) {
    const auto* box = static_cast<const float*>(ev.box);
    alignas(16) float in[8], own[8];
    try {
        if (box && guarded_copy(in, box, sizeof in)) {
            const WaterSave kind = water_save_box(in, g_fix_base_water, own);
            if (kind != WaterSave::Game) {
                std::memcpy(t_water_box, own, sizeof own);
                ev.box = t_water_box;
            }
            if (kind == WaterSave::KilnBox && !g_water_told.exchange(true))
                KB_I("save regions: the water inside Kiln's boxes is saved with their chunk bounds, the ones its load reads");
            if (kind == WaterSave::Rounded && std::memcmp(in, own, sizeof in) != 0 && !g_base_water_told.exchange(true))
                KB_I("save regions: a base's water is saved with its bounds as the load reads them back (whole cells), so it "
                     "comes back where it was (kiln/config/build.json fixBaseWaterSave)");
        }
    } catch (...) {
    }
}

// kiln/config/build.json (the config folder: kiln/config, or the active profile's configDir): fixBaseWaterSave
void read_build_config() {
    char b[1024];
    size_t n = 0;
    std::optional<bool> fix;
    if (g_api->path && g_api->path(KILN_PATH_CONFIG, b, sizeof b, &n) == KILN_OK && n < sizeof b) {
        try {
            const std::u8string dir(reinterpret_cast<const char8_t*>(b), n);
            std::ifstream f(std::filesystem::path(dir) / "build.json", std::ios::binary);
            if (f) fix = fix_base_water_save_setting(std::string((std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>()));
        } catch (const std::exception&) {
        }
    }
    g_fix_base_water = fix.value_or(true);
}
#endif

}  // namespace

#ifndef KILN_REGIONS_HOST_TEST
bool regions_install() {
    if (!F.persist) {
        KB_W("save regions: off on this game build (build.persist): Kiln's edits outside bases are not kept across a "
             "restart, and the water save fixes are off (Kiln's boxes, fixBaseWaterSave)");
        return false;
    }
    char buf[1024];
    size_t len = 0;
    g_dir.clear();
    if (g_api->path && g_api->path(KILN_PATH_DATA, buf, sizeof buf, &len) == KILN_OK && len && len < sizeof buf)
        g_dir = std::filesystem::path(std::u8string(reinterpret_cast<const char8_t*>(buf), len)) / "kiln.build" / "regions";  // UTF-8
    if (g_dir.empty())
        KB_W("save regions: Kiln's data folder is unavailable. The list of kept chunks will only last for this session.");
    namespace gf = kiln::gate::functions;
    if (!gf::build::saveRegions::is_resolved()) {
        KB_W("save regions: sigdb name build/SaveRegions not resolved on this game build: Kiln's edits outside bases are "
             "not kept across a restart, and the water save fixes are off (Kiln's boxes, fixBaseWaterSave)");
        return F.persist = false;
    }
    // The builder's three callers (docs/re/build.md §12): only the world save gets Kiln's boxes, or every caller when the
    // world save's site does not resolve. Read before the hook is installed.
    auto site = [](const char* name) {
        uintptr_t v = 0;
        return g_api->symbol(kstr(name), &v) == KILN_OK ? v : uintptr_t{0};
    };
    g_sites.world_save = site("build/RetSaveRegionsWorldSave");
    g_sites.base_zones = site("build/RetSaveRegionsBaseZones");
    g_sites.base_query = site("build/RetSaveRegionsBaseQuery");
    gf::Subscription save_sub = gf::build::saveRegions::after(g_owner, &on_save_regions_after, 0, 0, "build/SaveRegions");
    if (!save_sub) {
        KB_E("hooking the save-region builder failed: Kiln edits outside bases are not saved, and the water save fixes are "
             "off (Kiln's boxes, fixBaseWaterSave)");
        return F.persist = false;
    }
    (void)save_sub.detach();
    announce_sites(g_sites);
    voxel_save_install(g_sites.world_save != 0);
    // Water inside Kiln's boxes: without its own water save it is dropped at every load (water_save_bounds); the boxes'
    // terrain is kept either way. A base's water: the game's own save moves it half a metre where a bound lies on a half
    // cell; fixBaseWaterSave (default on) saves it with the bounds its load reads
    read_build_config();
    KB_I("save regions: base water save fix %s", g_fix_base_water ? "on (kiln/config/build.json fixBaseWaterSave)"
                                                                  : "off by kiln/config/build.json (fixBaseWaterSave: false)");
    if (!gf::build::waterSaveRecord::is_resolved()) {
        KB_W("save regions: sigdb name build/WaterSaveRecord not resolved on this game build: water inside Kiln's save "
             "boxes is not kept across a restart (their terrain is), and bases keep the game's own water save");
    } else {
        gf::Subscription water_sub =
            gf::build::waterSaveRecord::before(g_owner, &on_water_save_before, 0, 0, "build/WaterSaveRecord");
        if (!water_sub)
            KB_W("save regions: hooking the water save failed: water inside Kiln's save boxes is not kept across a restart "
                 "(their terrain is), and bases keep the game's own water save");
        else (void)water_sub.detach();
    }
    return true;
}

void regions_lifecycle_ready(bool subscribed, bool observed);

void regions_ready() {
    g_saves = static_cast<const KilnSavesApi*>(g_api->service(kstr(KILN_SAVES_SERVICE), 1));
    KilnHandle h{};
    const bool subscribed = g_api->subscribe_world(g_owner, &on_world, nullptr, &h) == KILN_OK;
    KilnSessionInfo session{};
    session.size = sizeof session;
    regions_lifecycle_ready(subscribed, g_api->session && g_api->session(&session) == KILN_OK && session.lifecycle);
    if (!g_lifecycle_ok) KB_W("persistent terrain writes require world.lifecycle and a world-stop subscription");
    std::lock_guard lock(g_mu);
    load_locked();
}

#endif

void regions_lifecycle_ready(bool subscribed, bool observed) {
    g_lifecycle_ok = subscribed && observed;
    if (!g_lifecycle_ok) {
        F.persist = false;
        set_detail("persistent terrain writes require world.lifecycle and a world-stop subscription");
    }
}

bool regions_lifecycle_safe() {
    if (!g_lifecycle_ok) {
        set_detail("persistent terrain writes require world.lifecycle and a world-stop subscription");
        return false;
    }
#ifndef KILN_REGIONS_HOST_TEST
    KilnSessionInfo session{};
    session.size = sizeof session;
    if (g_lifecycle_ok && (!g_api->session || g_api->session(&session) != KILN_OK || !session.lifecycle)) {
        set_detail("persistent terrain writes require world.lifecycle and a world-stop subscription");
        return false;
    }
#endif
    return g_lifecycle_ok;
}

void regions_keep(const int32_t origin[3], const uint32_t dims[3]) {
    if (!F.persist) return;
    std::lock_guard lock(g_mu);
    load_locked();
    const size_t before = g_chunks.size();
    auto chunk = [](int64_t c) { return static_cast<int32_t>(c >= 0 ? c / kChunk : -((-c + kChunk - 1) / kChunk)); };
    for (int32_t z = chunk(origin[2]); z <= chunk(static_cast<int64_t>(origin[2]) + dims[2] - 1); ++z)
        for (int32_t y = chunk(origin[1]); y <= chunk(static_cast<int64_t>(origin[1]) + dims[1] - 1); ++y)
            for (int32_t x = chunk(origin[0]); x <= chunk(static_cast<int64_t>(origin[0]) + dims[0] - 1); ++x)
                g_chunks.insert({x, y, z});
    if (g_chunks.size() != before) g_dirty = g_boxes_stale = true;
}

// write_blocks (since 0.2.0-dev.32.18): the chunks of every committed block, under one lock and one dirty mark, instead
// of a regions_keep per block.
void regions_keep_blocks(const std::vector<std::array<int32_t, 3>>& origins, uint32_t edge) {
    if (!F.persist || origins.empty() || edge == 0) return;
    std::lock_guard lock(g_mu);
    load_locked();
    const size_t before = g_chunks.size();
    auto chunk = [](int64_t c) { return static_cast<int32_t>(c >= 0 ? c / kChunk : -((-c + kChunk - 1) / kChunk)); };
    for (const auto& o : origins)
        for (int32_t z = chunk(o[2]); z <= chunk(static_cast<int64_t>(o[2]) + edge - 1); ++z)
            for (int32_t y = chunk(o[1]); y <= chunk(static_cast<int64_t>(o[1]) + edge - 1); ++y)
                for (int32_t x = chunk(o[0]); x <= chunk(static_cast<int64_t>(o[0]) + edge - 1); ++x)
                    g_chunks.insert({x, y, z});
    if (g_chunks.size() != before) g_dirty = g_boxes_stale = true;
}

size_t regions_release(const int32_t origin[3], const uint32_t dims[3]) {
    std::lock_guard lock(g_mu);
    load_locked();
    size_t n = 0;
    for (auto it = g_chunks.begin(); it != g_chunks.end();) {
        const auto& c = *it;
        bool in = true;
        for (int a = 0; a < 3; ++a) {
            const int64_t lo = static_cast<int64_t>(c[a]) * kChunk, hi = lo + kChunk;
            if (hi <= origin[a] || lo >= static_cast<int64_t>(origin[a]) + dims[a]) in = false;
        }
        if (in) {
            it = g_chunks.erase(it);
            ++n;
        } else {
            ++it;
        }
    }
    if (n) g_dirty = g_boxes_stale = true;
    return n;
}

void regions_flush() {
    std::lock_guard lock(g_mu);
    load_locked();
    if (g_dirty) save_locked();
}

#ifndef KILN_REGIONS_HOST_TEST
std::string regions_world() { return current_world(); }

bool regions_save_running() {
    if (!g_saves) return false;
    KilnSavesStatus st{};
    st.size = sizeof st;
    return g_saves->status(&st) == KILN_OK && (st.features & KILN_SAVES_CAN_LOAD) &&
        (st.state == KILN_SAVES_STATE_RUNNING || st.state == KILN_SAVES_STATE_SAVING);
}

bool regions_saves_written(uint64_t* written) {
    if (!g_saves) return false;
    KilnSavesStatus st{};
    st.size = sizeof st;
    if (g_saves->status(&st) != KILN_OK) return false;
    *written = st.written;
    return true;
}

#endif

// since 0.2.0-dev.33.2 (kiln.build's kept_chunks): a copy of the kept chunks, ascending (x, y, z). Read-only: it binds the store
// to the running world as keep, release and flush do (a first call after a start sees the world's file), and changes nothing
// else. base_known / in_base come from the game's region list of the last plan (a world save), the list kiln.build's boxes are
// planned against: chunk_saved_whole is that plan's own test, so in_base is the chunks that plan did not box.
std::vector<KeptChunk> regions_kept_chunks() {
    std::lock_guard lock(g_mu);
    load_locked();
    const bool known = g_plan.valid && g_plan.bounds;
    std::vector<KeptChunk> out;
    out.reserve(g_chunks.size());
    for (const auto& c : g_chunks) {
        KeptChunk k{};
        k.chunk[0] = c[0], k.chunk[1] = c[1], k.chunk[2] = c[2];
        k.base_known = known;
        k.in_base = known && chunk_saved_whole(c, g_plan.native);
        out.push_back(k);
    }
    return out;
}

void regions_status(uint64_t* chunks, uint64_t* saves, uint64_t* boxes) {
    std::lock_guard lock(g_mu);
    *chunks = g_chunks.size();
    *saves = g_saves_seen.load();
    *boxes = g_boxes_added.load();
}

}  // namespace kb
