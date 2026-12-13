// SPDX-License-Identifier: MIT
// kiln.client.build_cursor: a mod's session-scoped target for the game's own building cursor
// (abi/services/kiln_client_build_cursor.h, docs/kiln/services/client-build-cursor.md). This part has no game in it: the
// layout check, the session, the target store, the producer's write, the lazy installer's state. The hook and the
// service table are client_build_cursor_service.cpp's; host tests: native/core/tests/client_build_cursor_test.cpp.
//
// The game side (docs/re/client.md, "The building cursor's query"): the client world's program client_cursor calls its
// cursor query with rcx = a result in its own frame ([rbp + client/cursorq.result]). The result is an optional hit the
// building cursor is made of (every offset a sigdb capture of the build, sigdb/symbols/client.d/client-build-cursor.json):
//   +0      i64[3]  the position, world metres in 32.32 fixed point (x, y up, z)
//   +normal f32[3]  the surface normal (client/cursorq.normal)
//   +material u8    the hovered voxel material (client/cursorq.material_at - result)
//   +valid  u8      1: a hit (client/cursorq.valid)
// The producer runs at the instruction after the query's call (client/CursorQueryObserved): the result is complete there
// and nothing has read it yet. While the active session of the live client world has a target, it writes the target's
// position, normal, hovered material and valid 1 over it. With no explicit material supplied, a valid game hit at
// precisely the target position retains its material; otherwise Kiln samples the live client world's level-6 voxel grid
// at the target for terrain material (1..127), falling back to 0 when there is no terrain there, the tile is not loaded,
// the voxel is a building block, or the voxel grid is unavailable. No hit is cached across visits.
//
// Threads. apply() runs where the game runs client_cursor (the client step): it reads atomics, copies the target out of a
// seqlock (a write in progress: it tries again, then skips the visit), optionally reads a tiny box from the client
// world's VoxelWorld under the engine's own reader locks, and writes the game's result through the given Memory (a
// guarded copy in the game); it allocates nothing, logs nothing and takes no Kiln mutex. begin/set/end/status are any
// thread and take one mutex for a copy. session_live()/session_ended() come from the client world's Pre and STOPPING,
// owner_gone() from the registry's owner-retiring observer.
#pragma once
#include <cstddef>
#include <cstdint>

#include "services/kiln_client_build_cursor.h"

namespace kiln::build_cursor {

constexpr uint32_t kMaxFrameOffset = 0x10000;  // the result must lie in client_cursor's frame (0x1978 bytes on 26430625)
constexpr uint32_t kMaxResultBytes = 0x100;    // the result's fields must lie within this much of its start

// The result's layout on this build, from sigdb (all offsets relative to the frame or the result as named).
struct Layout {
    uint32_t result = 0;    // client/cursorq.result: the result in the frame
    uint32_t normal = 0;    // client/cursorq.normal: in the result
    uint32_t material = 0;  // client/cursorq.material_at - result: in the result
    uint32_t valid = 0;     // client/cursorq.valid: in the result
};
// The layout from the build's captures, checked against each other: client_cursor's read of the set byte must be the
// transform builder's (valid_at = result + valid), the fields must not overlap the 24-byte position or each other and
// must lie inside the result. nullptr when it holds (and *out is filled), else the reason (a static string).
const char* make_layout(uint64_t result, uint64_t valid, uint64_t normal, uint64_t valid_at, uint64_t material_at,
                        Layout* out);

// The game's memory, under a guard: false when the copy faulted.
struct Memory {
    bool (*copy)(void* ctx, uintptr_t dst, const void* src, size_t n);
    void* ctx;
};

// Geometry of the live client world's level-6 voxel grid (cells [0, cells_max[a]) per axis, world = origin + c * cell_size).
struct VoxelGridGeom {
    double origin[3]{};
    double cell_size = 0;
    int32_t cells_max[3]{};
};

// Read-only view of the live client world's level-6 voxel grid (bound to the game client's ecs::VoxelGrid interface in
// client_build_cursor_voxel.cpp; faked in client_build_cursor_test.cpp).
// `geometry` fills the grid bounds for `session` (false when unavailable or for another world).
// `read_box` checks tile residency without triggering streaming and fills out[(z * dims[1] + y) * dims[0] + x] with
// u16 cells ((fill << 8) | material); returns false when not loaded, out of bounds, unavailable, or faulted.
struct Voxels {
    bool (*geometry)(void* ctx, uint32_t session, VoxelGridGeom* out);
    bool (*read_box)(void* ctx, uint32_t session, const int32_t origin[3], const uint32_t dims[3], uint16_t* out,
                     size_t count);
    void* ctx;
};

// The process facts the members check, from the live state (client_build_cursor_service.cpp).
struct Env {
    bool client_side;       // the game client (a dedicated server has no building cursor)
    bool hooks;             // not safe idle
    bool owner_alive;       // the calling owner is not revoked
    uint32_t live_session;  // the live client world's session, 0 = none
};

KilnResult begin(const Env& env, KilnOwner owner, uint64_t* out_session);
KilnResult set(const Env& env, KilnOwner owner, uint64_t session, const KilnBuildCursorTarget* target);
KilnResult end(KilnOwner owner, uint64_t session, uint32_t reason);
KilnResult status(KilnOwner owner, uint64_t session, KilnBuildCursorStatus* out);

// Checks a target's fields (KILN_ERR_INVALID_ARGUMENT's rules) and gives the position in 32.32 fixed point and the
// normal normalised. A target without KILN_BUILD_CURSOR_TARGET_SET is valid (it clears).
bool target_ok(const KilnBuildCursorTarget& t, int64_t fixed[3], float normal[3]);

// Samples the terrain material byte (1..127) at a 32.32 target position and unit surface normal from `voxels` for
// `session`. Returns true and writes *out_material when occupied terrain is found at the surface; returns false (and
// writes 0) when there is no terrain there, the surface is a building block (128..255), the tile is not loaded, the
// target is outside the grid, or the voxel source is unavailable.
bool sample_terrain_material(const int64_t fixed[3], const float normal[3], uint32_t session, const Voxels& voxels,
                             uint8_t* out_material);

// The producer's binding: the layout, given when the hook is installed. Unbound, apply() does nothing.
void bind(const Layout& layout);
// One visit: `frame` is client_cursor's rbp at the instruction after the cursor query's call.
void apply(uintptr_t frame, const Memory& m, const Voxels* voxels = nullptr);

// The client world's Pre: its live session. A session of another world ends (WORLD).
void session_live(uint32_t session);
// The client world's STOPPING: the active session of that world (or an older one) ends (WORLD).
void session_ended(uint32_t session);
// A revoked owner: its active session ends (UNLOADED).
void owner_gone(KilnOwner owner);

// The lazy producer, as kiln.client.crosshair's (client_crosshair.h): client_build_cursor_service.cpp gives an installer
// at its start and installs nothing; the first begin() that passes its own checks calls it, once at a time, on the
// calling thread. Install::Again (kiln.hooks could not check every thread and wrote nothing) answers that begin
// KILN_ERR_UNAVAILABLE and lets a later begin try again, at least kInstallRetryNs later and up to kInstallAttempts in
// all. Anything else, or the last attempt, is final for the process: the installer goes, install_failed() turns true,
// its reason (a static string) becomes usable()'s answer, and begin answers KILN_ERR_UNAVAILABLE.
enum class Install { Bound, Again, Failed };
constexpr uint32_t kInstallAttempts = 3;
constexpr int64_t kInstallRetryNs = 1'000'000'000;
using Installer = Install (*)(Layout* layout, const char** why);
void set_installer(Installer install);  // nullptr: none (the default); clears install_failed()
// The reason usable() gives while there is neither an installer nor a binding (a static string; nullptr: the default).
void unbound_reason(const char* why);
// Whether begin can succeed here: bound, or an installer waits for the first begin. *why says why not; *installed: the
// hook is in.
bool usable(const char** why, bool* installed);
bool install_failed();
// Grows at every change of usable()'s answer, for kiln.caps' row client.build_cursor.
uint64_t generation();

struct Stats {
    uint64_t applied;   // visits that wrote a target
    uint64_t skipped;   // visits with a target that skipped: a set was being written every time it looked
    uint64_t faults;    // guarded writes that faulted (the session ended FAULT)
    uint64_t installs;  // installer calls that returned
};
Stats stats();

// Host tests.
void set_clock_for_tests(int64_t (*ns)());  // nullptr: the steady clock
void reset_for_tests();                     // no session, unbound (default reason), no installer, zero stats
void hold_write_for_tests(bool held);       // a target write stays half-done: apply() skips

}  // namespace kiln::build_cursor
