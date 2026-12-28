// SPDX-License-Identifier: MIT
// kiln.assets internals (native/services/assets). Public contract: native/core/abi/services/kiln_assets.h.
#pragma once
#include <windows.h>

#include <atomic>
#include <cstdint>
#include <cstring>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <unordered_map>
#include <vector>

#include "kiln_api.h"
#include "services/kiln_assets.h"
#include "services/kiln_assets_vfx.h"

namespace ka {

extern const KilnApi* g_api;
extern KilnOwner g_self;
extern bool g_client;

void logf(int level, const char* fmt, ...);
#define LOGI(...) ::ka::logf(KILN_LOG_INFO, __VA_ARGS__)
#define LOGW(...) ::ka::logf(KILN_LOG_WARN, __VA_ARGS__)
#define LOGE(...) ::ka::logf(KILN_LOG_ERROR, __VA_ARGS__)
#define LOGD(...) ::ka::logf(KILN_LOG_DEBUG, __VA_ARGS__)

// ------------------------------------------------------------------------------------------- keys ------------
struct Key {  // the game's ResourceId without its 8 reserved bytes
    uint8_t g[16];
    uint32_t type;
    uint32_t part;
    bool operator==(const Key& o) const { return std::memcmp(this, &o, sizeof(Key)) == 0; }
};
static_assert(sizeof(Key) == 24);
struct KeyHash {
    size_t operator()(const Key& k) const {
        uint64_t a, b;
        std::memcpy(&a, k.g, 8);
        std::memcpy(&b, k.g + 8, 8);
        return static_cast<size_t>(a * 0x9E3779B97F4A7C15ull ^ b ^ (static_cast<uint64_t>(k.type) << 32 | k.part));
    }
};
struct Guid16 {
    uint8_t g[16];
    bool operator==(const Guid16& o) const { return std::memcmp(g, o.g, 16) == 0; }
};
struct GuidHash {
    size_t operator()(const Guid16& k) const {
        uint64_t a, b;
        std::memcpy(&a, k.g, 8);
        std::memcpy(&b, k.g + 8, 8);
        return static_cast<size_t>(a * 0x9E3779B97F4A7C15ull ^ b);
    }
};
struct HashK {  // keen::ContentHash
    uint32_t size, h0, h1, h2;
    bool operator==(const HashK& o) const { return std::memcmp(this, &o, sizeof(HashK)) == 0; }
};
struct HashKHash {
    size_t operator()(const HashK& k) const {
        return static_cast<size_t>((static_cast<uint64_t>(k.h0) << 32 | k.h1) * 0x9E3779B97F4A7C15ull ^ k.h2 ^ k.size);
    }
};

uint32_t fnv1a(const void* p, size_t n);
uint32_t type_hash(const std::string& name_or_hex, bool* ok);  // "keen::X" -> fnv1a, "0x..." -> value
std::string type_name(uint32_t hash);                           // known names, else "0x%08x"
bool parse_guid(const std::string& s, uint8_t out[16]);         // .NET Guid.Parse + ToByteArray order
std::string guid_str(const uint8_t g[16]);
std::string key_str(const Key& k);
std::string hash_str(const HashK& h);  // "size-h0-h1-h2": the size in decimal, the words in hex (8 digits)
bool parse_hash(const std::string& s, HashK* out);  // exactly <decimal size>-<h0>-<h1>-<h2>; *out only when it reads
// assets.json's "hash" of a blob entry (`text`: the value, nullptr when it is not a string; `shown`: the value as JSON, for the
// message): "" with *out for a hash that reads, else the reason to refuse the entry. Never a derived key instead: the game
// asks for the hash the mod named, and a blob under another key leaves it with nothing ("Could not find content").
std::string blob_hash_refusal(const std::string& file, const std::string* text, const std::string& shown, HashK* out);
HashK content_hash_of(const void* data, size_t len);  // SHA-256 rule (kiln_assets.h / docs)

// What of an assets.json only a game client uses, by what the entry is: a dedicated server skips it, whether or not its file is there
// (a server's cook makes no model or client sound, and the manifest is the same file on both sides). The types are the cook tools'
// client-only lists (modelcook CLIENT_ONLY_TYPES + soundcook CLIENT_ONLY: what a dedicated server's files never hold).
bool client_only_render_type(uint32_t type);
bool client_only_type(uint32_t type);
struct ManifestItem {  // one entry, as far as the rule looks at it
    std::string kind, file;
    uint32_t type = 0;                     // of a resource
    std::vector<std::string> patch_blobs;  // the blobs a resource names in "patch"
    bool fixed_hash = false;               // a blob with "hash": it overrides the game's content of that hash, whoever reads it
};
// For each entry: a resource of a client-only type, or a blob that only such resources patch in (a model's render data).
// A blob with a fixed "hash" is never one: it replaces game content a server mod may read by that hash, whatever else
// names the file. Only "side": "client" in the manifest keeps such a blob from a server.
std::vector<bool> client_only_entries(const std::vector<ManifestItem>& items);

// ------------------------------------------------------------------------------------------- engine ----------
// Game function signatures (MS x64). Layouts: docs/re/resources.md.
struct DataSpan {  // ResourceData's 24-byte result
    const uint8_t* data;
    uint64_t size;
    uint64_t flags;  // the game returns {u32 0, u32 1}
};
struct TypeList {  // ResourcesByType's result
    uint8_t error;
    uint8_t pad[3];
    uint32_t zero;
    const uint8_t* keys;  // 32-byte ResourceIds
    uint64_t count;
};
struct KeyOfResult {  // ResourceKeyOf's result: {u8 error, u32, ResourceId (32 B)}
    uint8_t error;
    uint8_t pad[3];
    uint32_t zero;
    uint8_t key[32];
};

// The service object (S) seen by the hooks; 0 until the resource system is up.
extern std::atomic<uintptr_t> g_S;

// Calls of the game's own functions (the hook trampolines). Valid when the resources feature is on.
uint32_t game_handle(uintptr_t S, const Key& k);                     // 0 = not in the game
bool game_data(uintptr_t S, uint32_t handle, DataSpan* out);
bool game_type_list(uintptr_t S, uint32_t type, const uint8_t** keys, uint64_t* count);
bool game_vfx_keys(uintptr_t S, std::vector<Key>* out);  // guarded, bounded copy of the original type list
bool game_key_of(uintptr_t S, uint32_t handle, Key* out);

// Hooks (hooks.cpp)
bool install_resource_hooks(std::string* why);
bool install_content_hooks(std::string* why);
bool install_ui_hooks(std::string* why);
bool verify_content_map(std::string* why);  // the game's map reads the way hooks.cpp assumes
bool ioring_gate_on();  // the game's I/O ring lookups are refused, so it reads through the queue Kiln serves (ioring_gate.h)
// The start's I/O ring decision (assets.cpp, ioring_gate.h), made once at the first call (the game making its async IO):
// true = Kiln serves files this start, so the game's I/O ring is hidden and Kiln's container joins its queue.
bool ioring_hidden();
int ioring_decided();  // -1 not yet, 0 ring visible (stock or disk), 1 hidden
// This start's Kiln container is the disk one (assets.disk_container; ioring_gate.h ioring_wants_disk): the game keeps its
// I/O ring and reads Kiln's blobs from the file itself. Decided with ioring_hidden (call that first).
bool ioring_disk();
const std::string& ioring_disk_path();  // the disk container's path (UTF-8), "" when none
// The disk container (container_disk.h): the Windows file (container_disk_win.cpp, once per process) and the store's
// admission of it (store.cpp: every blob so far written and read back, then every later one before it is advertised).
namespace disk {
class Container;
}
disk::Container* disk_container_open(std::string* why);
bool store_disk_admit(disk::Container* c, std::string* why);
// The assets.disk_container row (container_disk_win.cpp): pending on a client from on_ready, decided with the I/O ring.
void disk_report_capability();
void disk_report_queue();
struct IoRingDecision;
struct IoRingSetting;
void disk_report_decision(const IoRingDecision& d, const IoRingSetting& setting, const std::string& no_ring, const std::string& disk_why);
// A registration of files Kiln serves (a blob, an icon, a texture): remembered for the next start's decision
// (kiln/state/ioring-mods.json), and said once per mod when this start can no longer serve it. `mod`: the registration's
// mod, empty to take the owner's. icon: an icon's pixels; Kiln's own icons (no mod) are neither remembered nor said, as
// an icon that is not served keeps its item's base icon (icons_after_populate).
void ioring_note_files(KilnOwner owner, const std::string& mod, bool icon = false);
// store.cpp: who has blobs registered now (a mod id, else the owner's name), and an owner's mod id: "" for Kiln's own (a
// service, acting for itself or for a mod: then the registration's own mod names it), an unnamed owner's hint otherwise.
std::vector<std::string> blob_owners_now();
std::string owner_mod(KilnOwner owner, std::string* label = nullptr);
bool resources_on();
bool content_hooks_on();  // blobs may be registered (served once the container opens)
bool disk_close_hook_on();  // a disk queue must also be withdrawn when its handle closes
bool content_on();        // the container is live too
bool ui_on();
std::string hooks_status_json();

// Content: the kfc's own map (for reads of game blobs) and container paths.
struct GameBlob {
    uint64_t offset;
    uint16_t container;
};
// The game's content map (needs the resource system). lazy: when the game has not asked for its content index yet, ask its
// accessor here (only from the game's own threads, while loading cannot own the reader: blob_read's existing callers);
// false: answer not found until the game has opened its index (any thread: the item icon worker, the names task).
bool game_blob_find(const HashK& h, GameBlob* out, bool lazy = true);
// A copy of the game's resident memory that cannot fault (SEH): false when the bytes cannot be read (any thread).
bool game_copy(void* out, const void* game, size_t n);
std::string game_container_path(uint16_t index);   // UTF-8 path of enshrouded_NNN.dat, "" if unknown
// The keys of the game's own content index, copied (the catalog, catalog.cpp): the whole key array in one guarded copy,
// checked against its bucket layout on the copy, the header read again after it. Fetches the index when the game has not
// asked for it yet (as game_blob_find). `total`: the index's key count, also when it is over `max_keys` (nothing copied).
enum class GameIndex { ok, not_ready, unreadable, unsupported, too_many };
GameIndex game_index_keys(std::vector<HashK>* out, size_t max_keys, uint64_t* total, std::string* why);
uint32_t game_container_count();

// ------------------------------------------------------------------------------------------- store -----------
// What the hooks serve, rebuilt under g_mu and published as immutable snapshots (lock-free reads).
struct Served {
    const uint8_t* data = nullptr;
    size_t size = 0;
    uint32_t handle = 0;  // synthetic (new) or the game's (override); 0 until known
    bool is_new = false;
    uint64_t registration = 0;  // identifies this put, including replacements by the same owner/key
    uint32_t generation = 0;    // the put's layer generation (two stacks: a generation-1 put of a key is served over generation 0)
    KilnOwner owner = 0;        // VFX only, with mod: whose group of effects this is in the game's list (vfx_preflight.h): who made it
    const std::string* mod = nullptr;  // the cooker's mod id, process-lived; null or empty: none was named
    uint32_t put_world = 0;     // the run of worlds it was put in (store_world); 0: put while none ran
};
struct ResourceRegistration {
    Key key;
    uint64_t registration;
};
struct ResourceOmission {
    KilnOwner owner;
    Key key;
    std::string mod, why;
    bool quiet = false;     // one line for the whole mod was written already (report_vfx_trim)
    bool replaces = false;  // the owner's override of a resource another owner made, which is what was left out
};
// Collector/test seam. Called with no store lock, ReadGuard, merged mutex or pending lock held.
void report_resource_omission(const ResourceOmission& omission);
// The game's registries ask for each resource once per world and keep the pointer they got (docs/re/content.md "Two loader shapes"):
// what is put while a world runs reaches them in the next one. store_world: a world of `kind` (KILN_WORLD_*) started or is
// stopping (carry.cpp's world events). store_resource_late: `key` serves an override put while the worlds that run now ran.
void store_world(uint32_t kind, bool started);
// Tells kiln.bodies which mods' animation graphs are served (since 1.0); nothing while no mod has put one. Any thread, no lock held.
void store_graphs_tell();
bool store_resource_late(const KilnAssetKey* key);
uint32_t store_resource_block(const KilnAssetKey* key, const void* data, size_t len);  // KILN_ASSETS_BLOCK_* (kiln_assets_internal.h)
// Hook/list candidates copied inside a ReadGuard. Resolves only still-live matching puts under the store
// mutex, then reports outside it; an old enumeration cannot fault a replacement's mod.
void report_vfx_omissions(const std::vector<ResourceRegistration>& omitted, const char* why);
// One level of the resource index (immutable once published).
struct ResSnap {
    std::unordered_map<Key, Served, KeyHash> keys;
    std::unordered_map<uint32_t, Served> handles;
    std::unordered_map<uint32_t, std::vector<Key>> new_by_type;
    std::unordered_map<uint32_t, Key> synth_keys;  // synthetic handle -> key
    // Every key ever served as new in this process (a delta: those added since its base). A template stays registered in its world after
    // resource_remove (docs/kiln/services/gamedata.md), so a client without Kiln can still be sent its entities.
    std::unordered_map<Key, bool, KeyHash> ever_new;
    std::unordered_map<uint32_t, size_t> ever_new_by_type;
};
// Compact open-addressed power-of-2 lookup table for served handles (handle == 0 marks an empty slot).
// Avoids double delta + base std::unordered_map probing and node pointer-chasing on hot ResourceData lookups.
struct FlatHandleTable {
    std::vector<Served> slots;
    uint32_t mask = 0;
    uint32_t count = 0;

    static uint32_t hash_handle(uint32_t h) noexcept {
        h ^= h >> 16;
        h *= 0x45d9f3bu;
        h ^= h >> 16;
        return h;
    }

    void insert(const Served& sv) {
        if (!sv.handle) return;
        if (slots.empty() || (static_cast<size_t>(count) + 1) * 2 >= slots.size()) {
            grow(slots.empty() ? 16u : static_cast<uint32_t>(slots.size()) * 2u);
        }
        uint32_t idx = hash_handle(sv.handle) & mask;
        for (;;) {
            Served& cur = slots[idx];
            if (cur.handle == 0) {
                cur = sv;
                ++count;
                return;
            }
            if (cur.handle == sv.handle) {
                if (sv.generation >= cur.generation) cur = sv;
                return;
            }
            idx = (idx + 1u) & mask;
        }
    }

    const Served* find(uint32_t h) const noexcept {
        if (!count || !h) return nullptr;
        uint32_t idx = hash_handle(h) & mask;
        for (;;) {
            const Served& cur = slots[idx];
            if (cur.handle == h) return &cur;
            if (cur.handle == 0) return nullptr;
            idx = (idx + 1u) & mask;
        }
    }

private:
    void grow(uint32_t cap) {
        std::vector<Served> old = std::move(slots);
        slots.assign(cap, Served{});
        mask = cap - 1u;
        count = 0;
        for (const Served& sv : old)
            if (sv.handle) insert(sv);
    }
};

// 64-bit 2-hash bloom mask for new-resource type hashes (fast-bails ResourceByKey on non-modded resource types).
inline uint64_t type_bloom_mask(uint32_t type) noexcept {
    const uint32_t h1 = type ^ (type >> 16);
    const uint32_t h2 = (type * 0x9E3779B1u) >> 26;
    return (uint64_t{1} << (h1 & 63u)) | (uint64_t{1} << (h2 & 63u));
}

// Memory order for g_res / g_content / g_icons loads inside a ReadGuard (plain MOV on x64, orders after seq_cst epoch
// store on the symmetric Wine/Proton/TSan EBR path).
inline constexpr std::memory_order kEbrLoad = std::memory_order_seq_cst;

// What the hooks read: a base, built again now and then, and a small delta of the resources added since, built again at each put. So a
// put costs about the same however many resources are served (mods with thousands of clones put one at a time).
struct ResView {
    uint64_t gen = 0;
    const ResSnap* base = nullptr;                  // never null once published
    const ResSnap* delta = nullptr;                 // never null once published
    const FlatHandleTable* vanilla_handles = nullptr;  // merged flat lookup for served vanilla handles (< kSynthBase); may be null
    // vanilla + new key lists per type, built on first use. The game keeps the list it was given: never freed.
    mutable std::mutex merged_mu;
    mutable std::unordered_map<uint32_t, const std::vector<uint8_t>*> merged;
    mutable std::vector<Key> vfx_original;  // VFX cache also follows other loaders' original enumeration
    mutable uint32_t vfx_capacity = 0;
    mutable bool vfx_final = false;  // the cached list's omissions were reported (vfx_listing)
    const Served* key(const Key& k) const;
    const Served* handle(uint32_t h) const;
    const Key* synth(uint32_t h) const;
    bool ever_new(const Key& k) const;
    size_t new_count(uint32_t type) const;
    void new_keys(uint32_t type, std::vector<Key>* out) const;  // base's, then delta's
    bool any_keys() const { return !base->keys.empty() || !delta->keys.empty(); }
    bool any_handles() const { return !base->handles.empty() || !delta->handles.empty(); }
    bool any_new() const { return !base->new_by_type.empty() || !delta->new_by_type.empty(); }
};

struct EbrSlot;

// Readers on any thread hold a ReadGuard while they use what g_res, g_content or g_icons point at. A writer frees what it replaced once
// every reader that could have seen it has left (per-thread alignas(64) EBR slots, zero cross-core cache-line bouncing on reads).
// Supports nesting on one thread. A reader must not wait for g_mu inside one.
class ReadGuard {
public:
    ReadGuard() noexcept;
    ~ReadGuard() noexcept;
    ReadGuard(const ReadGuard&) = delete;
    ReadGuard& operator=(const ReadGuard&) = delete;

private:
    EbrSlot* slot_ = nullptr;
    uint64_t fallback_epoch_ = 0;
};
// A streamed sound's blob (docs/kiln/services/assets.md "Sound blobs"). The game's sound loader keeps a blob only when the
// game's own ContentHash of its bytes is the one the SoundResource names, so Kiln serves it under that hash. Process-lived;
// sounds with the same bytes share one.
struct SoundNote {
    Guid16 sound;               // the first SoundResource that named it
    HashK hash;                 // what the resource names, as Kiln serves it
    uint32_t size = 0;
    std::string refusal;        // why the game will refuse it; empty: it will not. Set before the note is published
    std::atomic<bool> read{false};  // Kiln answered a read of it
    std::atomic<bool> told{false};  // said once that the game reads Kiln's content file itself
};
constexpr uint32_t kSoundType = 0xdf74e485u;  // fnv1a("keen::SoundResource")
constexpr uint32_t kRenderModelType = 0x177394c7u;  // fnv1a("keen::RenderModel") (registry.cpp asserts it)
void sound_note_read(SoundNote& note, uint64_t bytes);  // hk_ReadFile answered `bytes` of it; says so once
bool content_reads_visible();                           // hooks.cpp: the game reads Kiln's container through Kiln's ReadFile
uint32_t store_sound_take(const uint8_t guid[16]);      // KILN_ASSETS_SOUND_* (kiln_assets_internal.h)
struct Extent {
    uint64_t offset;
    uint64_t size;
    const uint8_t* data;
    SoundNote* note = nullptr;
};
struct ContentSnap {
    uint64_t gen = 0;
    std::unordered_map<HashK, uint64_t, HashKHash> entries;  // hash -> offset in Kiln's container
    std::vector<Extent> extents;                             // sorted by offset
};
extern std::atomic<const ResView*> g_res;
// Active resource-hook mask published lock-free by store.cpp:
//   kResHookNew:     at least one new (synthetic-handle) resource is currently served
//   kResHookHandles: at least one resource override or new resource is currently served
//   kResHookEverNew: at least one synthetic handle has ever been minted in this process
constexpr uint8_t kResHookNew = 1u;
constexpr uint8_t kResHookHandles = 2u;
constexpr uint8_t kResHookEverNew = 4u;
extern std::atomic<uint8_t> g_res_hook_mask;
// Count of currently served vanilla resource overrides (handle < kSynthBase): 0 lets ResourceData fast-bail on vanilla handles.
extern std::atomic<uint32_t> g_res_vanilla_overrides;
// 64-bit bloom filter of type hashes of currently served new resources (is_new): fast-bails ResourceByKey on non-modded types.
extern std::atomic<uint64_t> g_res_new_type_bloom;
// Arms the resource hooks the mask wants (hooks.cpp). False when one did not install: the store calls it again at its
// next calls (up to kResHooksRetries in a row; a new mask starts the count again).
using ResHooksSyncFn = bool (*)();
constexpr uint32_t kResHooksRetries = 8;
void set_res_hooks_sync(ResHooksSyncFn fn);
extern std::atomic<const ContentSnap*> g_content;
extern std::atomic<uint64_t> g_content_gen;
extern std::atomic<uint16_t> g_container_index;  // Kiln's container index (the game's count), 0xFFFF until the IO queue opened it
extern std::wstring g_container_path;

constexpr uint32_t kSynthBase = 0x70000000u;
// One past the newest synthetic handle Kiln has given out (kSynthBase: none). Kiln answers lookups only for those: another
// loader further down the chain numbers resources of its own (Enshwick's served handles have the top bit set).
extern std::atomic<uint32_t> g_res_synth_end;
inline bool own_synth(uint32_t h) { return h >= kSynthBase && h < g_res_synth_end.load(std::memory_order_acquire); }

// The player's animation graph, reserved for kiln.playeranim (KILN_ASSET_PUT_PIN in kiln_assets.h): store.cpp refuses every other put.
constexpr uint32_t kPlayerGraphType = 0xa345050eu;  // keen::anim_graph::runtime_graph::AnimationGraphResource2_0
bool player_graph_key(const Key& k);

// UI icons (client)
struct IconSnap {
    uint64_t gen = 0;
    std::unordered_map<Guid16, std::shared_ptr<std::atomic<int32_t>>, GuidHash> state;
};
extern std::atomic<const IconSnap*> g_icons;
extern std::atomic<uint64_t> g_icon_want;    // generation of the newest icon key set
extern std::atomic<uint64_t> g_icon_served;  // generation the UI cache has taken in
void icons_after_populate(uint64_t gen_used);  // hooks.cpp -> assets.cpp
void on_resource_system_ready(uintptr_t S);    // hooks.cpp -> store.cpp
bool store_note_resource_system(uintptr_t S);  // publish S under the store mutex; serializes the boot-only capacity gate
void flush_pending_textures();                 // store.cpp -> assets.cpp: apply boot-time textures once S is up

// Images (image.cpp)
struct Rgba {
    uint32_t w = 0, h = 0;
    std::vector<uint8_t> px;  // w*h*4
};
bool png_decode(const void* data, size_t len, Rgba* out, std::string* why);
Rgba resize(const Rgba& src, uint32_t w, uint32_t h);
// Encodes `levels` mips of `img` (already at the texture's size) to the game's PixelFormat; empty + why on failure.
std::vector<uint8_t> encode_texture(const Rgba& img, uint32_t format, uint32_t levels, std::string* why);
size_t texture_bytes(uint32_t w, uint32_t h, uint32_t format, uint32_t levels);  // 0 = unknown format
const char* pixel_format_name(uint32_t format);
bool format_is_srgb(uint32_t format);

// Memory that the game may keep pointers into: never freed.
uint8_t* keep_alloc(size_t n);
const uint8_t* keep_copy(const void* data, size_t n);

// ---- content blob provenance (since 0.2.0-dev.28; the catalog, catalog.cpp) ----
// Every blob registration on a thread is tagged with that thread's origin: KILN_BLOB_ORIGIN_NATIVE_API unless an
// OriginScope says otherwise (load_manifest: MANIFEST; blob_add_ex/override_ex: the caller's).
class OriginScope {
public:
    explicit OriginScope(uint32_t origin);
    ~OriginScope();
    OriginScope(const OriginScope&) = delete;
    OriginScope& operator=(const OriginScope&) = delete;

private:
    uint32_t prev_;
};
uint32_t current_origin();

// ---- the asset registry's provenance (since 0.2.0-dev.32 round 3; registry.h, DESIGN 6.1) ----
// Every registration on a thread carries that thread's registration context: what it is (via), where it came from (origin),
// what gave the bytes (source: file:<path in the mod's assets folder>, code, kiln, or a Gate override's asset id), the mod the
// caller named, its own words (label) and, for a blob or resource made for another asset (an icon's pixels, a retexture), that
// asset's id. Unset: a call of the API (via resource/blob, origin api or managed, source code).
struct RegCtx {
    std::string via, origin, source, mod, label, for_asset;
    int gen = -1;  // the layer's generation when the caller knows it (a manifest: its folder's kiln.mod.json); -1: its owner's
};
class RegScope {
public:
    explicit RegScope(RegCtx ctx);
    ~RegScope();
    RegScope(const RegScope&) = delete;
    RegScope& operator=(const RegScope&) = delete;
    static const RegCtx* current();

private:
    RegCtx ctx_;
    const RegCtx* prev_;
};
// The asset registry: the entries built from every live registration (cached per store change), registry.json's "assets"
// member, references other services declare (kiln_assets.h ref_declare / ref_remove), and who an owner is (the Gate's owner
// table, gate_binder.cpp; host tests set their own).
struct OwnerNameRec {
    std::string mod, label;
    uint32_t generation = 0;
    bool known = false;
    bool service = false;  // Kiln acting for itself or for a mod (kiln.vfx's cook): its layers take the mod's generation, else 0
    // An owner no rule names ("skills:<mod>", kiln.skills' owner of a mod's talent icons): the part after its prefix when it
    // reads as a mod id, for the I/O ring decision only (owner_mod); the registry still names such a layer by its own mod.
    std::string hint;
};
using OwnerNameFn = OwnerNameRec (*)(KilnOwner owner);
void set_owner_names(OwnerNameFn fn);
// Two stacks (owner decision Q1, DESIGN 3.2): every layer has its mod's generation, taken when it is registered (outside the
// store's lock). A generation-1 layer of an asset is served over every generation-0 one, whatever the order; within one
// generation the store's order decides as before (the last registration of a key or hash), so old mods keep their bytes.
// The owner's generation as the Gate composes it (a mod, a native mod, a plugin; a hosted package is 0); a service acting for
// a mod, or an owner no rule names (a manifest's folder owner), takes that mod's (RegCtx::gen, else mod_generation(mod));
// Kiln's own layers keep today's place (0).
using ModGenerationFn = int (*)(const std::string& mod);  // a loaded mod's generation by its id (assets.cpp: its kiln.mod.json)
void set_mod_generations(ModGenerationFn fn);
uint32_t layer_generation(KilnOwner owner, const std::string& mod, const RegCtx* ctx);
int owner_generation(KilnOwner owner, const std::string& mod, const RegCtx* ctx);  // the same; -1: Kiln's own layer
void store_composed_by(const KilnAssetKey* key, KilnStr mods, uint32_t again);  // kiln_assets_internal.h composed_by
uint32_t store_serves(KilnOwner owner, const KilnAssetKey* key);               // and serves
std::string store_registry_json();
std::string store_registry_entry(const std::string& asset_id);  // one entry's JSON, "" when it has no layer
std::string store_registry_entry(const KilnAssetKey& key);         // the same for a resource's key (kiln_assets_internal.h)
uint64_t store_registry_generation();                             // moves with every change of a layer
namespace reg { struct Snapshot; }
std::shared_ptr<const reg::Snapshot> store_registry_snapshot();  // the built entries (cached per generation)
// The entries that hold one asset id's (the kept build when current, else that entry alone: what a Gate read needs)
std::shared_ptr<const reg::Snapshot> store_registry_snapshot_of(const std::string& asset_id);
KilnResult op_ref_declare(KilnOwner owner, KilnStr json);
KilnResult op_ref_remove(KilnOwner owner, KilnStr id);
void store_remove_layer(KilnOwner owner, const KilnAssetKey& key, const std::string& asset_id);
// The Gate's asset kind (gate_binder.cpp; kiln.internal.gate, DESIGN 6.1): registered at on_ready when the Gate is there.
void gate_register_assets_kind();
// A committed loaded-resource write (loaded_prod.cpp): journaled by the Gate as the caller's one-time write of the scalar.
void gate_note_loaded(KilnOwner owner, const KilnAssetKey& key, size_t offset, uint32_t width, uint64_t before, uint64_t after,
                      const std::string& writer);
// assets.cpp's halves the binder uses: a file of a loaded mod's assets folder, and a retexture from a picture.
KilnResult gate_read_mod_file(const std::string& mod, const std::string& rel, std::vector<uint8_t>* out, std::string* why);
KilnResult gate_texture_png(KilnOwner owner, const KilnAssetKey* key, const void* png, size_t len, std::string* why);
// loaded_prod.cpp: one scalar of a loaded resource now (a full checked copy), and its compare-exchange back to `bits` off the
// world thread (the engine's write gate refuses a world's own thread): retried a few times while busy; the outcome logged and
// handed to the Gate (gate_revert_done with the revert's ticket: its removal row says reverted, drifted, dropped or kept then).
bool loaded_scalar_now(const KilnAssetKey& key, size_t offset, uint32_t width, uint64_t* bits);
void loaded_revert_async(const KilnAssetKey& key, size_t offset, uint32_t width, uint64_t expect_bits, uint64_t bits, std::string label,
                         uint64_t ticket);
// gate_binder.cpp: what became of a revert the binder answered PENDING (kiln.internal.gate complete). outcome: KILN_GATE_APPLIED
// (put back), KILN_GATE_DROPPED (the resource is not loaded), KILN_GATE_REFUSED with a gate: reason (gate:drifted: another writer
// changed it since). Any thread; nothing without a ticket or a Gate.
void gate_revert_done(uint64_t ticket, uint32_t outcome, const std::string& reason);
// One live blob registration, as the catalog copies it (the store's own record, without the bytes).
struct LedgerEntry {
    HashK hash;
    KilnOwner owner;
    uint32_t origin;    // one KILN_BLOB_ORIGIN_* bit (never GAME)
    uint64_t sequence;  // the registration's number (process-wide, from 1; a re-registration takes a new one)
    bool is_override;
    uint32_t generation = 0;  // its layer generation: a generation-1 registration of a hash is served over generation 0
};
// Every live registration in the store's order (the order that decides which one is served: the last of a hash wins, a
// generation-1 one over every generation-0 one),
// copied under the store lock; `generation`: the catalog generation the copy belongs to.
std::vector<LedgerEntry> blob_ledger(uint64_t* generation);
// The catalog generation: moves on every blob registration, removal, owner revert and readiness change.
enum CatalogChange : uint32_t { kChangeNone = 0, kChangeReady = 1, kChangeRegistration = 2, kChangeRemove = 3, kChangeRevoke = 4 };
uint64_t catalog_generation();
void catalog_changed(CatalogChange why);  // any thread (hooks.cpp: the game's content index became readable)
std::string catalog_status_json();        // "catalog":{...} for status (the generation and the last change)
void catalog_release_owner(KilnOwner owner, bool revoked = false);  // closes handles and pending opens; a native revoke is terminal
bool catalog_start();  // subscribes to native owner revocation (catalog handles, store_owner_retired) before the table is published
KilnResult op_catalog_open(KilnOwner owner, uint32_t mode, KilnHandle* handle, KilnBlobCatalogInfo* info);
KilnResult op_catalog_read(KilnHandle handle, uint64_t first, KilnBlobCatalogEntry* out, uint32_t entry_size, size_t cap,
                           size_t* written);
KilnResult op_catalog_close(KilnHandle handle);

// Store operations (store.cpp).
KilnResult op_resource_put(KilnOwner owner, const KilnAssetKey* key, const void* data, size_t len, uint32_t flags);
KilnResult op_resource_remove(KilnOwner owner, const KilnAssetKey* key);
KilnResult op_resource_read(const KilnAssetKey* key, void* buffer, size_t cap, size_t* out_len);
KilnResult op_resource_data(const KilnAssetKey* key, const void** ptr, size_t* len);
KilnResult op_when_resources_ready(void(KILN_CALL* fn)(void*), void* user);
KilnResult resource_list_json(uint32_t type, std::string& json, size_t& count);
KilnResult op_resource_list(uint32_t type, KilnAssetKey* out, size_t cap, size_t* out_count);
// loaded_prod.cpp: the loaded-resource reads (kiln_assets.h loaded_snapshot, loaded_list) and their capability row.
KilnResult op_loaded_snapshot(KilnOwner owner, const KilnAssetKey* key, void* bytes, size_t capacity, size_t* required,
                              KilnLoadedInfo* info);
KilnResult op_loaded_list(KilnOwner owner, uint32_t type, KilnAssetKey* out, size_t capacity, size_t* required,
                          KilnLoadedInfo* info);
KilnResult op_loaded_scalar_cas(KilnOwner owner, const KilnAssetKey* key, uint64_t expected_session, const void* expected_full,
                               size_t resource_size, size_t offset, const void* desired, uint32_t width, KilnMutationReply* reply);
// The named loaded writes (sfi R3, kiln_assets.h loaded_scalar_compare_exchange_named, loaded_write_records).
KilnResult op_loaded_scalar_cas_named(KilnOwner owner, const KilnAssetKey* key, uint64_t expected_session, const void* expected_full,
                                     size_t resource_size, size_t offset, const void* desired, uint32_t width, KilnStr writer,
                                     KilnStr field, KilnMutationReply* reply);
KilnResult op_loaded_write_records(KilnLoadedWriteRecord* out, uint32_t record_size, size_t capacity, size_t* required);
std::string loaded_writes_json();  // the committed loaded-resource writes, for status
void loaded_report_capability();
int32_t op_resource_is_new(const KilnAssetKey* key);
size_t op_resource_new_count(uint32_t type);
KilnResult op_blob_add(KilnOwner owner, const void* data, size_t len, KilnContentHash* out);
KilnResult op_blob_override(KilnOwner owner, const KilnContentHash* hash, const void* data, size_t len);
KilnResult op_blob_add_ex(KilnOwner owner, const void* data, size_t len, KilnContentHash* out, uint32_t origin);
KilnResult op_blob_override_ex(KilnOwner owner, const KilnContentHash* hash, const void* data, size_t len, uint32_t origin);
KilnResult op_blob_remove(KilnOwner owner, const KilnContentHash* hash);
// resident: never asks the game for its content index itself (game_blob_find lazy false): blob_read_resident, texture_rgba.
KilnResult op_blob_read(const KilnContentHash* hash, void* buffer, size_t cap, size_t* out_len, bool resident = false);
KilnResult op_icon_register(KilnOwner owner, const uint8_t guid[16], const Rgba& img);
KilnResult op_icon_remove(KilnOwner owner, const uint8_t guid[16]);
int32_t op_icon_state(const uint8_t guid[16]);
void op_revert_owner(KilnOwner owner);
std::string store_status_json();
// What Kiln keeps of what it serves, for the host's memory line (kiln_assets_internal.h memory, model_mods).
std::string store_memory_json();
std::string store_model_mods(std::string_view debug_name);
void store_blob_for(KilnOwner owner, std::string_view mod, const KilnContentHash& hash);
// An owner the core revoked (the owner-retiring observer, which must not wait): marks it without waiting. From the mark on
// its registrations are refused (KILN_ERR_REVOKED); what it had registered is reverted, as revert_owner does, by the next
// store operation or by a cleanup thread the mark starts, whichever takes g_mu first. Until then its bytes may still be
// served (a few milliseconds: the thread waits for g_mu and for the hooks' readers to leave the old snapshots).
void store_owner_retired(KilnOwner owner);
void store_drain_retired();  // runs that revert now if one is due (may wait: not from a reader or the observer)
bool store_cleanup_idle();   // no revert due and no cleanup thread running (the host test)

// ---- an override that keeps the game's layout follows the game's copy (carry.cpp; KILN_ASSET_PUT_GAME_LAYOUT, 0.2.0-dev.32.14) ----
// store.cpp, under g_mu, after a publication: `key` is served now as `served` (size bytes, the put `registration`) for the
// game's `handle`; off_why: a live item of the key was put without the flag (who and why, for kiln.log), else nullptr. A key
// carried before keeps its claims; a newer put (on the putting thread) claims the words its layer changed from the read it
// composed over (carry_note_read), an older item served again is brought in step with the game's copy outside the claims. A
// key never carried starts from the game's copy now: the words the served copy changed from it are Kiln's.
void carry_served_locked(const Key& key, uint32_t handle, const uint8_t* served, size_t size, uint64_t registration, const char* off_why);
// store.cpp, under g_mu: `key` is not served as an override of a game resource any more (removed, or a new resource).
void carry_forget_locked(const Key& key);
// store.cpp's resource_data / resource_read, before the caller sees the bytes: the calling thread reads `copy` (a no-op unless
// it is a carried served copy): its read of the key with a baseline. With `out` (resource_read), the first n bytes are copied
// there under the same lock, exactly as the baseline has them; true when they were (else the caller copies).
bool carry_note_read(const uint8_t* copy, void* out = nullptr, size_t n = 0);
// store.cpp's resource_put of a KILN_ASSET_PUT_GAME_LAYOUT override, under g_mu before anything is added: takes this thread's
// read of `key` for the put (carry_served_locked compares with it). False: this thread's read of the key was lost to the caps
// and it has not read the key again: the put is refused (nothing published; the caller reads the key again and puts again).
// carry_put_end after the put, on every way out: a read the put did not use stands again.
bool carry_put_begin(const Key& key);
void carry_put_end();
// Whether `key` is carried now, and every key carried now (store.cpp syncs them after every rebuild).
bool carry_tracked(const Key& key);
std::vector<Key> carry_keys();
// One pass now: at most 1 MiB of the game's copies, round robin over the carried keys (the 250 ms thread's body; host tests
// call it themselves). Returns the words carried.
size_t carry_poll();
// kiln.internal.assets carry_now / carry_scalars (kiln_assets_internal.h): 1 when `data` starts a carried served copy.
uint32_t carry_now(const void* data, size_t offset, size_t length);
uint32_t carry_scalars(const void* data, size_t offset, size_t length, size_t stride, size_t count);
// Lifetime: assets.cpp subscribes to the worlds' starts and stops (a stopping server or client world parks carrying until a
// world starts) and parks it for good at exit. carry_park waits (at most 250 ms) for the game reads in flight.
void carry_lifecycle(const KilnApi* api, KilnOwner owner);
void carry_park(const char* why);
void carry_resume();
void carry_unload();
// A scalar write into the served copy of a carried key (loaded_scalar_compare_exchange of such a key, loaded_prod.cpp).
enum class CarryWrite {
    not_carried,  // kiln.assets carries no served copy of the key (the caller answers NOT_WRITABLE as before)
    written,      // *observed == expected: desired is in the served copy
    conflict,     // the served copy is not expected_full (*observed: the scalar now when it is not the expected one)
    kiln_word,    // the scalar lies in a word a Kiln layer changed: Kiln's value stays
    outside,      // the scalar is not a numeric scalar carried in both copies (a blob header, padding, past the game copy's size)
    stale,        // carrying is paused, or session_now(user) is not expected_session any more (checked under the lock)
};
CarryWrite carry_exchange(const Key& key, const void* expected_full, size_t size, size_t offset, uint32_t width,
                          uint64_t expected, uint64_t desired, uint64_t* observed, uint64_t (*session_now)(void*), void* user,
                          uint64_t expected_session);
std::string carry_status_json();
#ifdef KILN_ASSETS_CATALOG_TEST
void carry_test_caps(size_t reads, size_t baseline_bytes);  // host tests: lower caps of the open reads (0: the default)
#endif  // "carried":[...],"carriedOff":[...],"carryState":{...} for status

// Called before installing the resource hooks; path is the original KFC metadata (a .bak when present).
void vfx_preflight_start(const std::wstring& path, uint32_t capacity);
KilnResult KILN_CALL op_vfx_budget(KilnAssetsVfxBudget* out);
KilnResult KILN_CALL op_vfx_set_capacity(KilnOwner owner, uint32_t capacity);
KilnResult KILN_CALL op_vfx_resource_put(KilnOwner owner, KilnStr mod, const KilnAssetKey* key,
                                      const void* data, size_t len, uint32_t flags);
uint32_t vfx_capacity();  // the admission limit for new keys
// What the game's list may hold: the number in the game's code, until kiln.vfx has read the table itself (set_live_capacity: only
// where it made the table larger, or where the code is not the game's own).
// `final`: that number will not rise any more, so what does not fit now is really not loaded. Lock-free.
struct VfxListing {
    uint32_t capacity;
    bool final;
};
VfxListing vfx_listing();
KilnResult KILN_CALL op_vfx_set_live_capacity(KilnOwner owner, uint32_t capacity);
KilnResult KILN_CALL op_vfx_set_room_request(KilnOwner owner, uint32_t(KILN_CALL* fn)(void*, uint32_t), void* user);
uint32_t store_vfx_need_room(uint32_t extra_vfx);
void store_vfx_data_notify(std::string_view mod, std::string_view id, uint32_t bytes);
void store_vfx_set_data_sink(void(KILN_CALL* fn)(KilnStr mod, KilnStr id, uint32_t bytes, void* user), void* user);
void KILN_CALL store_on_windy_model(void(KILN_CALL* fn)(void* user), void* user);  // kiln_assets_internal.h on_windy_model
// The participants of a boot generation whose content is required, and the owners their manifests loaded under: their
// effects are listed first. Takes its own lock only.
void vfx_required_mods(std::set<std::string> mods);
void vfx_required_owner(KilnOwner owner, const std::string& mod);
struct VfxMod {
    std::string group;  // one per mod, else one per owner
    std::string mod;    // empty: not known
    bool required = false;
};
VfxMod vfx_mod_of(const Served& sv);
// Mods left out of the game's list because the table is full, each as the registrations not listed: one line and one
// activation fault per mod. `room`: the slots mods have; `left`: those still free.
void report_vfx_trim(const std::vector<std::vector<ResourceRegistration>>& mods, uint32_t room, uint32_t left);

std::string api_path(int kind);
std::wstring widen(const std::string& s);
std::string narrow(const std::wstring& s);
bool read_file(const std::wstring& path, std::vector<uint8_t>* out, std::string* why);
// `size` bytes of a file at `offset`, and no other: a game container is about 1 GB (read_file would read all of it).
// `out` null: only whether the file holds the range. short_file: the file ends before offset + size.
enum class RangeRead { ok, short_file, failed };
RangeRead read_file_range(const std::wstring& path, uint64_t offset, size_t size, void* out, std::string* why);

}  // namespace ka
