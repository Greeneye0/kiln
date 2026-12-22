// SPDX-License-Identifier: MIT
// kiln.world-internal landing checks, guarded moves and native standing verification for mortal rider recovery.
// Every function runs on the server tick thread in a world-safe phase (Pre), outside any program, unless noted.
#pragma once

#include "rider_recovery.h"
#include "services/kiln_attachments.h"
#include "services/kiln_world.h"

namespace kw::landing {

enum class Verdict : uint32_t { Clear, Blocked, Pending, Unresolved };

struct Candidate {
    KilnAttachmentKey rider{};
    KilnAttachmentKey pad{};  // the engine destination's stock spawn pad; zero for the other routes
    int64_t feet[3]{};        // exact native target, signed 32.32 metres
    int64_t base[3]{};        // Escape: the blocked feet it rises from; Nearby: the rider position at search
    uint64_t step = 0;        // server step of the last complete check
    uint32_t realm = 0;
    recover::Destination route = recover::Destination::Nearby;
    bool voxel_support = false;  // support under the centre and corners came from voxel rays
    bool prop_support = false;   // provisional slab contact for an Escape or engine destination
    bool has_start = false;      // Nearby, Escape: the way there starts at `start` (free_start), not at the rider's feet
    KilnVec3 start{};
};

// Seam events for the lab drill only (never set on a player's server).
enum class Seam : uint32_t { Submitted = 1, Revalidated = 2, Moved = 3 };
using SeamFn = void (*)(Seam event, const Candidate& candidate, void* user);
void set_lab_seam(SeamFn fn, void* user);
// Lab drill only: the next `count` final revalidations refuse with OriginBudget, as a starved origin scan would.
void set_lab_starve(uint32_t count);

// The rider's live feet position. Server tick thread.
bool rider_position(const KilnAttachmentKey& rider, KilnVec3* at);
// The first voxel surface below `from` within `down` metres (one voxel ray).
Verdict ground(const KilnAttachmentKey& rider, const KilnVec3& from, double down, double* hit_y, const char** why);
// Voxel line of sight from the rider to a Nearby or Escape destination (one ray from
// (at.x, at.y + 0.5, at.z) to (feet.x, feet.y + 1.0, feet.z) for segments > 0.01 m). Refuses solid walls
// with Verdict::Blocked ("PathBlocked"); passes dynamic creature/mount colliders because ray_voxels_by reads voxels only.
Verdict line_of_sight(const KilnAttachmentKey& rider, const KilnVec3& at, const KilnVec3& feet, const char** why);
// The complete check of one candidate: route invariant, the rider's current body outside the candidate's (the
// integrated origin check cannot exclude the rider), voxel-ray support, voxel line of sight (for Nearby and Escape),
// any entity origin in the body (kiln.queries placement_origins_by), and one placement volume (any positive collider
// contact, live collider residency, and every voxel cell above the surface cell). Spends at most one origin scan, one
// volume query and six rays (five support rays plus one LOS ray for local moves). Fills step and realm. Blocked and
// Unresolved reject the candidate; Pending asks again on a later step. Escape and engine destinations can be Clear without
// voxel_support. They need slab_support to submit and fresh voxel support to execute under the single-volume quota.
Verdict check(Candidate& c, const char** why);
// A positive collider or voxel contact in a thin slab under the feet (support by a prop). One volume query.
Verdict slab_support(Candidate& c, const char** why);
// The nearest stock spawn pad and its native landing target for this rider.
bool pad_near(const KilnAttachmentKey& rider, Candidate* out, const char** why);
// Submits one guarded stock teleport. The Pre of the consuming step repeats check() in full against the exact body,
// realm and destination; the worker then verifies the step-scoped proof immediately before the stock write.
// The callback reports the stock displacement only. One move at a time across all riders.
KilnResult move(const Candidate& c, uint64_t protection, KilnTeleportFn callback, void* user, uint64_t* ticket);
bool moving();
// The rider's recovery is over (finished, or placement stopped): the move `ticket`, if still in flight, is refused at its final
// revalidation, and its step's proof is withdrawn so the stock write in this step cannot use it either.
void abandon(uint64_t ticket);
// Why the last final revalidation refused its destination ("" if it did not); a static string.
const char* last_refusal();
// What one verification read, for the provider's stability rule and the lab drill's evidence.
struct Probe {
    KilnVec3 here{};
    float ground_distance = 0, stuck_timer = 0;
    uint64_t state = 0;           // keen::actor::StateFlag bits
    uint32_t attachment = 0;      // the entity the ground contact belongs to, 0 for terrain
    uint8_t result_set = 0, contact = 0, walkable = 0, spheroid = 0, player_spheroid = 0, emergency = 0;
    uint8_t prevent_fall = 0, origin_checked = 0, origin_hit = 0, volume_checked = 0;
};

// The creature the rider got off: its body (that generation only) never counts against the rider. Zero entity: none (a
// drill). in_air: it was in the air when the rider got off; that decides about ground contact on it once it is gone.
// While a body exists, the airborne book does (rider_airborne.h), for this creature and for any other.
struct Left {
    KilnAttachmentKey creature{};
    bool in_air = false;
};

// Where a rider who is inside something is searched from instead of from their own feet: the feet of the creature they got
// off, while those are the higher ones. A rider who hung under it (a body that is upside down) can be in the ground, where
// every ray starts inside it; the creature's collider kept its own feet out.
bool free_start(const KilnAttachmentKey& rider, const Left& left, KilnVec3* start);

// Native verification of the body where it stands: the stock movement resolver's own results (ground contact,
// walkable ground, no spheroid or emergency-ground collision, no penetration below the surface), Grounded and
// alive, no other entity origin above the feet and no solid voxel cell above the surface cell. With `at`, also
// within tolerance of that target (a lift onto a blocker fails). Blocked names a positive overlap or displacement;
// Pending means not yet grounded or no budget this step. Spends one origin scan and one volume query.
Verdict verify(const KilnAttachmentKey& rider, const Candidate* at, const char** why, Probe* probe = nullptr,
               const Left& left = {});

// The game's own view: the rider's actor is not Dead and is on the ground (Grounded, with ground contact where the
// movement results say), in water, climbing or on a hook. No Kiln check of that ground and no query budget spent. A
// released rider's drop is over once this holds for a moment.
bool grounded(const KilnAttachmentKey& rider, const Left& left = {});
// The Grounded flag of a rider who lives, and nothing else: how the drop after a ride that ended on the ground is over.
bool grounded_flag(const KilnAttachmentKey& rider);

// One look at the rider's own body box where it is now (one placement volume): is a voxel or a live collider inside it,
// other than the rider's own, the left creature's and those of the first seven of `others` (the riders who left that
// creature too)? Unknown when the query cannot tell (unverified cells), Busy when this step has no query left.
recover::Body clear_body(const KilnAttachmentKey& rider, const Left& left, const KilnAttachmentKey* others, uint32_t count,
                         const char** why);

// Lab drill only: one raw check of the rider's own body where it stands. mode 1: the placement volume's collider
// check on the full body; 2: the origin check on the full body; 3: the origin check above the feet; 4 and 5: the
// collider and origin checks on the same body box 3 m along +x (a prop placed there, not the rider); 6 and 7 there:
// the pre-move collider box (from the first whole voxel cell) and the pre-move origin box (reaching below the feet);
// 8: the collider check on the rider's own body from 0.25 m above its feet; 9: whether a stock spawn pad resolves.
Verdict lab_self(const KilnAttachmentKey& rider, uint32_t mode, const char** why);

void ready();
void stop();

}  // namespace kw::landing
