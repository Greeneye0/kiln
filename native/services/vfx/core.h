// SPDX-License-Identifier: MIT
// kiln.vfx internals. core.cpp is the queue, the handles and the guard's logic; it has no Windows or game dependency, so a host
// compiler can test it (tests/). The game sits behind class Game: game.cpp is the real one (signatures, hooks, SEH), sim.cpp
// a simulated one for tests and labs. Public header: native/core/abi/services/kiln_vfx.h. Evidence: docs/re/vfx.md section 4.
#pragma once
#include <cstddef>
#include <cstdint>
#include <string>

#include "data_store.h"
#include "kiln_api.h"
#include "services/kiln_vfx.h"

namespace kvx {

// ---- the game's structures (docs/re/vfx.md 4.1; sigdb/symbols/client.d/vfx.json checks the attach layout) ----

// keen::WorldTransform: position 32.32 fixed metres, orientation, scale.
struct WorldTransform {
    int64_t pos[3];
    float rot[4];
    float scale[3];
    float pad;
};
static_assert(sizeof(WorldTransform) == 56);

// What FxPlayAttached takes: entity, keen::AttachmentSlot, keen::ecs::Offset at +8, keep following at +0x30.
struct FxAttach {
    uint32_t entity;
    uint8_t slot;
    uint8_t pad0[3];
    float local[3];
    float world[3];
    float rot[4];
    uint8_t follow;
    uint8_t pad1[3];
};
static_assert(sizeof(FxAttach) == 52);

// std::optional<nanoseconds>.
struct FxTiming {
    int64_t ns;
    uint8_t has;
    uint8_t pad[7];
};
static_assert(sizeof(FxTiming) == 16);

// keen::VfxUserEffectParameterDataBlock + has-parameters + a flag FxStart fills in.
struct FxParams {
    uint32_t data[16];
    uint8_t has;
    uint8_t pad0[3];
    uint8_t ending;
    uint8_t pad1[3];
};
static_assert(sizeof(FxParams) == 72);

// ---- the VFX system's map of registered GUIDs ----

struct MapView {
    uint64_t count = 0, capacity = 0;
    const uint64_t* bits = nullptr;  // one bit per slot
    const uint64_t* keys = nullptr;  // 16 B per slot
    const uint32_t* values = nullptr;  // index into the system's VFX table, per slot
};

// VfxResolve's probe: slot = low 32 bits of the GUID & (capacity - 1), then linear. 1 found, 0 not, -1 the map is empty or not
// there yet. Touches the arrays: the real game calls it inside SEH.
int map_find(const MapView& m, const uint8_t guid[16]);

// The slot of a key, -1 if it isn't there.
int64_t map_slot(const MapView& m, const uint8_t guid[16]);

// Bit count equals the count field, capacity a power of two. false: this is not the layout the signatures promised.
bool map_valid(const MapView& m);

// ---- how long a one-shot runs: the game has no "finished" signal, so Kiln stops it (docs/re/vfx.md 3.5) ----

// Where a VfxResource holds what that takes (sigdb constants vfx/res.*).
struct ResLayout {
    int64_t kill = 8, params = 0x6c, defaults = 0x74;
};
struct VfxLengths {
    uint32_t kill_seconds = 0;
    float duration = -1.f, lifetime = -1.f;  // the "duration" and "lifetime" user parameters' defaults; < 0 = none
};
// Reads a VfxResource's bytes. The real game calls it inside SEH.
void read_lengths(const uint8_t* resource, const ResLayout& l, VfxLengths* out);

// ---- user parameters at the start (docs/re/vfx.md 2.6) ----
//
// A parameter set with VfxSetParameter reaches an instance one update after the start, when a burst has already spawned with the
// VFX's defaults (a colour then shows only on what spawns later). The game's own data passes them in the block it starts the VFX
// with instead (FxParams.has): Kiln does the same with every value the VFX describes.

// One VfxUserEffectParameterDescription: FNV-1a of the name, keen::DsTypeId, and where the value lives in the 64-byte block.
struct VfxParamSlot {
    uint32_t hash = 0, type = 0;
    uint8_t start = 0, count = 0;
};
struct VfxParamLayout {
    uint32_t defaults[16] = {};  // defaultParameterData
    uint32_t count = 0;
    VfxParamSlot slots[32];
};
// Reads a VfxResource's descriptions and defaults; a description outside the 64-byte block is left out. The real game calls it inside SEH.
void read_params(const uint8_t* resource, const ResLayout& l, VfxParamLayout* out);
// Writes one value into a start block that already holds the defaults, when the layout has a slot of that name, type and size.
bool put_start_param(const VfxParamLayout& l, uint32_t hash, uint32_t type, const void* data, size_t size, FxParams* block);
// The same rule on any 16-word block (Kiln's copy of a live effect's block), and its read: the value of the slot of that
// name, type and size. The game's VfxSetParameter takes the last description of a name and then checks the type; the two agree
// because no VFX names a parameter twice (the shipped catalog has none). The game does not check the size: it copies the caller's
// bytes as given, so a value of another size than the parameter's (only the C ABI can send one; the managed setters send each
// type's own size) would write past the parameter: since 1.0 core_set_param refuses it once the layout is known (mis_sized), and
// start_params drops one queued before the start.
bool mis_sized(const VfxParamLayout& l, uint32_t hash, uint32_t type, size_t size);  // the layout has that name and type, not that size
bool put_param(const VfxParamLayout& l, uint32_t hash, uint32_t type, const void* data, size_t size, uint32_t block[16]);
bool get_param(const VfxParamLayout& l, uint32_t hash, uint32_t type, void* out, size_t size, const uint32_t block[16]);
// The larger of the kill time and duration + lifetime; 10 s if the resource says nothing; 1 to 60 s.
int64_t one_shot_ns(const VfxLengths& v);
constexpr int64_t kOneShotFallbackNs = 10'000'000'000;

bool zero16(const uint8_t g[16]);
void guid_text(const uint8_t g[16], char out[40]);  // .NET Guid text form of the game's byte order

// The guard said no: one log line per GUID (per `where`), counted in status.refused. Any thread.
void guard_refused(const uint8_t guid[16], const char* where);

// The VFX builder (boot.cpp) plugs in here. `update` runs at the top of every FxController update. `refuses` says a registered VFX must not
// play after all: its GUID then counts as unknown, in the queue and in the guard. `one_shot_ns` is how long a built one-shot runs when it is
// played at that `speed` (Kiln's parameter at the start, 1 without it), which the builder knows exactly; 0 for anything else, which keeps
// one_shot_ns(VfxLengths)'s rule. `has_decals` says a built VFX draws ground decals
// (since 1.0): the game is given no end time for it, because past the cull distance it destroys an instance that has one and only parks one
// that has none, so the queue ends the effect itself. `name` is what a built VFX is called
// (<mod>:<block>), empty for any other. Any of them may be null.
void core_set_build_hooks(void (*update)(void*), bool (*refuses)(const uint8_t guid[16]), int64_t (*one_shot_ns)(const uint8_t guid[16], float speed),
                          bool (*has_decals)(const uint8_t guid[16]) = nullptr, std::string (*name)(const uint8_t guid[16]) = nullptr);
bool core_build_refuses(const uint8_t guid[16]);

// ---- what the resource budget reads of the VFX system (package 17a S2; ledger.h, docs/re/vfx.md 4.3) ----
struct Registry {
    uint64_t count = 0, slots = 0;  // the GUID map's entries and slots
    uint32_t limit = 0;             // the count limit it enforces: registering one more is fatal in the game
    uint32_t init_state = 0;        // VfxInitResources' state byte: 0 enlist, 1 waiting for mesh and curve data, 2 ready
};

// What the game's three effect pools hold now (KilnVfxUsage without the peaks, which Kiln keeps itself).
struct PoolUse {
    uint32_t effects = 0, effects_max = 0, instances = 0, instances_max = 0, simulating = 0, simulating_max = 0;
};
// The same as it stands in the game's memory. The FxController's pool keeps a peak too (vfx/pool.peak), which is not read: the
// game gives it no start value and only ever raises it, so it may be whatever lay in that memory before.
struct PoolRead {
    uint64_t live = 0, chunks = 0, chunk = 0, inst_cap = 0, sim_cap = 0;
    uint32_t inst = 0, sim = 0;
};
// false: the layout is not the expected one, and nothing is answered rather than nonsense.
bool pool_use(const PoolRead& r, PoolUse* out);

// ---- what the queue needs from the game; all called inside an FxController update, with Kiln's lock held ----

struct Frame {
    void* fxc;
    int64_t now;
};

class Game {
public:
    virtual ~Game() = default;
    virtual bool can_play() const = 0;  // signatures resolved, nothing faulted
    virtual bool has_guard() const = 0;
    virtual bool is_sim() const = 0;
    virtual MapView map(void* fxc) = 0;  // fxc may be null: the last system seen; a capacity of 0 = none
    virtual int is_registered(void* fxc, const uint8_t guid[16]) = 0;  // map_find through whatever protection it needs
    virtual bool vfx_lengths(void* fxc, const uint8_t guid[16], VfxLengths* out) = 0;  // false: not known
    virtual bool vfx_params(void* fxc, const uint8_t guid[16], VfxParamLayout* out) = 0;  // false: not known
    // The first n bytes of the VfxResource the system's table holds for this GUID. fxc may be null: the last system seen. false: not known
    // or not readable.
    virtual bool read_resource(void* fxc, const uint8_t guid[16], void* out, size_t n) = 0;
    virtual uint32_t play_at(const Frame& f, const uint8_t guid[16], const WorldTransform& t, const FxParams& p, const FxTiming& d) = 0;
    virtual uint32_t play_on(const Frame& f, const uint8_t guid[16], const FxAttach& a, const FxParams& p, const FxTiming& d) = 0;
    virtual void stop(const Frame& f, uint32_t fx, bool immediate) = 0;
    virtual bool lookup(const Frame& f, uint32_t fx, uint32_t* instance) = 0;  // false: the FxController dropped it
    virtual void set_param(const Frame& f, uint32_t instance, uint32_t hash, uint32_t type, const void* data, size_t size) = 0;
    virtual bool entity_position(const Frame& f, uint32_t entity, KilnVec3* out) = 0;
    // A server's world runs in this process (a hosting player) and has the entity. False on a client that joined.
    virtual bool server_has(uint32_t /*entity*/) { return false; }
    virtual uint32_t create_direct(const Frame& f, const uint8_t guid[16]) = 0;  // the game's RenderCreateVfx, returns the instance
    virtual void preload(const Frame& f, const uint8_t guid[16]) = 0;
    // Whether a preload may keep its reference now. It pins the VFX's textures in the effects' texture pool for the session
    // (texture_pool.h), so the real game says no while the mods' textures do not all fit.
    virtual bool may_hold() const { return true; }
    // The effects' data store, one buffer every loaded VFX takes a block of (data_store.h): what a VFX takes in it (fxc may be null:
    // the last system seen; -1: not known), and the bytes preloads may hold.
    virtual int64_t data_bytes(void* /*fxc*/, const uint8_t /*guid*/[16]) { return -1; }
    virtual uint32_t hold_limit() const { return UINT32_MAX; }
    // For the watch: the store's numbers (false: not known on this build, or no mod brings effects), and a VFX's index in the
    // system's table (-1: not known) and back. data_missing: what the VFX at an index still needs in the store, 0 when it has its
    // block, takes none or does not read.
    virtual bool data_use(void* /*fxc*/, datastore::Use* /*out*/) { return false; }
    virtual uint32_t data_missing(void* /*fxc*/, uint32_t /*index*/) { return 0; }
    virtual int64_t data_index(void* /*fxc*/, const uint8_t /*guid*/[16]) { return -1; }
    virtual bool data_guid(void* /*fxc*/, uint32_t /*index*/, uint8_t /*out*/[16]) { return false; }
    // The registry's numbers (fxc may be null: the last system seen), read without a game call. false: not known (no system yet,
    // its layout constants did not resolve, a read faulted). Game memory: on the FxController update thread only (boot.cpp's
    // build_on_update). Not inside the queue's lock.
    virtual bool registry(void* fxc, Registry* out) = 0;
    // nullptr when this build can read the registry; else the first constant that did not resolve or why the layout is not the
    // expected one (the capability row vfx.budget says it).
    virtual const char* registry_missing() const = 0;
    // nullptr when read_resource can compare a resource's bytes on this build (blocks.vfx_registration needs it); else why not.
    virtual const char* bytes_missing() const = 0;
    // How full the effect pools are (since 0.2.0-dev.33.28, feature vfx.usage). false: not known on this build, or a read failed.
    // FxController update thread only, not inside the queue's lock. Not pure, as can_move.
    virtual bool usage(void* /*fxc*/, PoolUse* /*out*/, bool /*warn_on_miss*/) { return false; }
    virtual bool enable_culling() { return false; }
    virtual uintptr_t culling_slot(void*, const uint8_t*, KilnVfxDistance*) { return 0; }
    virtual bool write_culling(uintptr_t, const KilnVfxDistance&) { return false; }
    // Moving a live instance (since 0.2.0-dev.32.12, feature vfx.move): the game's VfxSetTransform on the VFX scene. A stale
    // instance is a no-op in the game. Not pure, so an embedder without it (an older test double) answers "cannot".
    virtual bool can_move() const { return false; }
    virtual void set_transform(const Frame& /*f*/, uint32_t /*instance*/, const WorldTransform& /*t*/) {}
};

void core_set_game(Game* game);
Game* core_game();

// The FxController update (the hook, or the sim's tick): runs the queue. Any thread, but one at a time, as the game's update is.
void core_update(void* fxc, int64_t now);
// The client world is going away: its handles end without a game call.
void core_world_ended();
// A client world event (vfx.cpp on_world, KILN_WORLD_*): true when the world before has ended and core_world_ended is due.
bool core_client_world_ends(uint32_t event);

// The C table's functions (any thread).
KilnResult core_status(KilnVfxStatus* out);
KilnVfx core_play(KilnOwner owner, const KilnVfxPlay* play);
KilnResult core_stop(KilnVfx vfx, int immediate);
KilnResult core_set_param(KilnVfx vfx, uint32_t hash, uint32_t type, const void* data, size_t size);
KilnResult core_move(KilnVfx vfx, const KilnVec3* position, const float* rotation);
KilnResult core_get_param(KilnVfx vfx, uint32_t hash, uint32_t type, void* out, size_t size);  // since 0.2.0-dev.33.28
KilnResult core_get_block(KilnVfx vfx, uint32_t out[16]);                                       // since 0.2.0-dev.33.28
uint32_t core_state(KilnVfx vfx);
KilnResult core_info(KilnVfx vfx, KilnVfxInfo* out);
uint32_t core_stop_owner(KilnOwner owner, int immediate);
int32_t core_is_registered(const uint8_t guid[16]);
KilnResult core_preload(const uint8_t guid[16]);
KilnResult core_bind_guid(KilnVfx vfx, const uint8_t guid[16]);
KilnResult core_status_json(char* buf, size_t cap, size_t* out_len);
KilnResult core_usage(KilnVfxUsage* out);
KilnResult core_get_culling(KilnOwner, const uint8_t*, KilnVfxCullingInfo*);
KilnResult core_set_culling(KilnOwner, const uint8_t*, float, float);
KilnResult core_clear_culling(KilnOwner, const uint8_t*);
void core_culling_frame(void* renderer);
void core_culling_retire(KilnOwner);

// Supplied by the embedder (vfx.cpp, tests).
void vlog(int level, const char* fmt, ...);
uint32_t thread_id();
uint64_t now_ms();

int64_t m_to_fixed(double m);
double fixed_to_m(int64_t v);

}  // namespace kvx

#define KV_I(...) ::kvx::vlog(KILN_LOG_INFO, __VA_ARGS__)
#define KV_W(...) ::kvx::vlog(KILN_LOG_WARN, __VA_ARGS__)
#define KV_E(...) ::kvx::vlog(KILN_LOG_ERROR, __VA_ARGS__)
#define KV_D(...) ::kvx::vlog(KILN_LOG_DEBUG, __VA_ARGS__)
