// SPDX-License-Identifier: MIT
// Host tests of kiln.client's aim mailbox (services/client_aim.cpp, kiln.internal.client.aim v1): what the next eligible
// input of the local player carries, read back from a stand-in ClientPlayerInput, never from the mailbox's own state.
// A stand-in "writer" plays the game's local input writer: it fills the input camera when the game has a camera object
// and skips the stores when it has none, as the writer's camera block does; then the observation visit runs.
#include <atomic>
#include <cmath>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <limits>
#include <thread>

#include "services/client_aim.h"

namespace ca = kiln::client_aim;
namespace bi = kiln::building_input;

namespace {
int passed = 0, failed = 0;
void check(bool ok, const char* text) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", text);
    ok ? ++passed : ++failed;
}

// The build's layout (render/client.cpi.*): the camera at +32 (position, z at +48), rotation +56, distance +72 .. far +88.
constexpr ca::Layout kLayout{32, 56};
constexpr uint32_t kSession = 3;
constexpr int64_t kNow = 1'000'000'000;
constexpr int64_t kWindow = 250'000'000;  // kiln.camera's validity window, given as valid_until_ns

struct Camera {
    int64_t position[3];
    float rotation[4];
    float distance, fov_y, aspect, near_plane, far_plane;
};
struct Record {  // stands for keen::ecs::ClientPlayerInput: what precedes and follows the camera stays untouched
    uint8_t before[32];
    Camera camera;
    uint8_t after[64];
};
static_assert(offsetof(Record, camera) == 32 && offsetof(Record, camera.rotation) == 56 && offsetof(Record, camera.distance) == 72);

Camera game_camera(int64_t x) {
    return {{x, x + 1, x + 2}, {0.f, 0.f, 0.f, 1.f}, 4.5f, 1.2f, 1.77f, 0.1f, 4000.f};
}
void writer(Record& r, const Camera& c, bool camera_object) {
    if (camera_object) r.camera = c;  // the writer's camera block (skipped without a camera object)
}
bool same_pose(const Record& r, const KilnClientAimPose& p) {
    return std::memcmp(r.camera.position, p.position, 24) == 0 && std::memcmp(r.camera.rotation, p.rotation, 16) == 0;
}
bool same_camera(const Record& r, const Camera& c) {
    return std::memcmp(&r.camera, &c, offsetof(Camera, far_plane) + sizeof c.far_plane) == 0;  // exclude tail padding
}
bool lens_is_games(const Record& r, const Camera& c) {
    return r.camera.distance == c.distance && r.camera.fov_y == c.fov_y && r.camera.aspect == c.aspect &&
           r.camera.near_plane == c.near_plane && r.camera.far_plane == c.far_plane;
}

KilnClientAimPose pose(uint64_t generation, int64_t x, int64_t valid_until = kNow + kWindow, uint32_t session = kSession) {
    KilnClientAimPose p{};
    p.size = sizeof p;
    p.session = session;
    p.generation = generation;
    p.position[0] = x << 32;  // 32.32 fixed point
    p.position[1] = -(x << 31);
    p.position[2] = 7;
    p.rotation[0] = 0.f;
    p.rotation[1] = 0.70710677f;
    p.rotation[2] = 0.f;
    p.rotation[3] = 0.70710677f;
    p.valid_until_ns = valid_until;
    return p;
}

struct Fake {
    uintptr_t fail_read = 0;   // a read of this address faults
    uintptr_t fail_write = 0;  // a write of this address faults
    int writes = 0;
};
bi::Memory memory(Fake* f) {
    return {+[](void* ctx, void* dst, uintptr_t src, size_t n) {
                if (static_cast<Fake*>(ctx)->fail_read == src) return false;
                std::memcpy(dst, reinterpret_cast<const void*>(src), n);
                return true;
            },
            +[](void* ctx, uintptr_t dst, const void* src, size_t n) {
                auto* fk = static_cast<Fake*>(ctx);
                if (fk->fail_write == dst) return false;
                ++fk->writes;
                std::memcpy(reinterpret_cast<void*>(dst), src, n);
                return true;
            },
            f};
}
uintptr_t at(Record& r) { return reinterpret_cast<uintptr_t>(&r); }
KilnClientAimStats stats() {
    KilnClientAimStats s{};
    s.size = sizeof s;
    ca::stats(&s);
    return s;
}

constexpr KilnEntity kPlayer = 19;
KilnResult publish(const KilnClientAimPose& p, bool bound) { return ca::publish(p, bound, kPlayer); }
void visit(uintptr_t r, uint32_t session, int64_t now, const ca::Layout& l, const bi::Memory& m) {
    ca::visit({r, kPlayer, session, 1}, now, l, m);
}

void invalid_poses() {
    ca::reset_for_tests();
    KilnClientAimPose p = pose(1, 10);
    p.size = 0;
    check(publish(p, true) == KILN_ERR_INVALID_ARGUMENT, "invalid: a pose without its size is refused");
    p = pose(1, 10, kNow + kWindow, 0);
    check(publish(p, true) == KILN_ERR_INVALID_ARGUMENT, "invalid: a pose without a session is refused");
    p = pose(0, 10);
    check(publish(p, true) == KILN_ERR_INVALID_ARGUMENT, "invalid: a pose without a generation is refused");
    p = pose(1, 10);
    p.rotation[2] = std::numeric_limits<float>::quiet_NaN();
    check(publish(p, true) == KILN_ERR_INVALID_ARGUMENT, "invalid: a NaN rotation is refused");
    p.rotation[2] = std::numeric_limits<float>::infinity();
    check(publish(p, true) == KILN_ERR_INVALID_ARGUMENT, "invalid: an infinite rotation is refused");
    std::memset(p.rotation, 0, sizeof p.rotation);
    check(publish(p, true) == KILN_ERR_INVALID_ARGUMENT, "invalid: a rotation without length is refused");
    check(publish(pose(1, 10), false) == KILN_ERR_UNAVAILABLE, "unbound: a valid pose before the link is in is unavailable");

    Record r{};
    Fake f;
    const Camera g = game_camera(100);
    writer(r, g, true);
    visit(at(r), kSession, kNow, kLayout, memory(&f));
    check(same_camera(r, g) && f.writes == 0 && stats().visits == 0 && stats().written == 0,
          "invalid: nothing refused reaches the input; a visit with nothing pending returns at once");
}

void carries_next_eligible_input() {
    ca::reset_for_tests();
    Record r{};
    std::memset(r.before, 0xa5, sizeof r.before);
    std::memset(r.after, 0x5a, sizeof r.after);
    Fake f;
    const Camera g1 = game_camera(100);
    const KilnClientAimPose p = pose(7, 10);
    check(publish(p, true) == KILN_OK, "carry: a valid pose is accepted once bound");
    writer(r, g1, true);
    visit(at(r), kSession, kNow, kLayout, memory(&f));
    bool untouched = true;
    for (uint8_t b : r.before) untouched &= b == 0xa5;
    for (uint8_t b : r.after) untouched &= b == 0x5a;
    check(same_pose(r, p), "carry: the next input carries the pose's position and rotation");
    check(lens_is_games(r, g1) && untouched, "carry: distance, fovY, aspect, near, far and the rest of the record stay the game's");
    check(stats().written == 1 && stats().last_generation == 7, "carry: counted, with its generation");

    // The next frame: the writer fills the game's fresh camera; the pose is still in its window: carried again.
    const Camera g2 = game_camera(200);
    writer(r, g2, true);
    visit(at(r), kSession, kNow + 16'000'000, kLayout, memory(&f));
    check(same_pose(r, p) && lens_is_games(r, g2) && stats().written == 2, "carry: every eligible input carries it");
}

void stale_frame_and_session() {
    ca::reset_for_tests();
    Record r{};
    Fake f;
    const Camera g = game_camera(100);
    // Past its window: never carried, and the writer's own camera is left as it filled it.
    check(publish(pose(1, 10, kNow), true) == KILN_OK, "stale: published");
    writer(r, g, true);
    visit(at(r), kSession, kNow, kLayout, memory(&f));
    check(same_camera(r, g) && stats().written == 0 && stats().stale == 1, "stale: a pose at or past valid_until_ns is dropped unwritten");
    writer(r, g, true);
    visit(at(r), kSession, kNow + 1, kLayout, memory(&f));
    check(same_camera(r, g) && stats().stale == 1, "stale: and stays dropped (nothing pending after it)");

    // Another session (a world change between publish and visit): never carried.
    check(publish(pose(2, 10, kNow + kWindow, kSession + 1), true) == KILN_OK, "session: published for another session");
    writer(r, g, true);
    visit(at(r), kSession, kNow, kLayout, memory(&f));
    check(same_camera(r, g) && stats().written == 0 && stats().stale == 2, "session: a pose of another session is dropped unwritten");

    // Carried while fresh, then it ages out: the input after that is the game's own again.
    const KilnClientAimPose p = pose(3, 11);
    publish(p, true);
    writer(r, g, true);
    visit(at(r), kSession, kNow, kLayout, memory(&f));
    check(same_pose(r, p), "stale: carried inside its window");
    const Camera g2 = game_camera(300);
    writer(r, g2, true);
    visit(at(r), kSession, kNow + kWindow, kLayout, memory(&f));
    check(same_camera(r, g2) && stats().stale == 3 && stats().left == 1,
          "stale: past the window the writer's fresh camera stays (the record was no longer Kiln's: left as found)");
}

void clear_generation_and_restore() {
    ca::reset_for_tests();
    Record r{};
    Fake f;
    const Camera g = game_camera(100);
    writer(r, g, true);
    const KilnClientAimPose p1 = pose(1, 10);
    publish(p1, true);
    visit(at(r), kSession, kNow, kLayout, memory(&f));
    check(same_pose(r, p1), "generation: generation 1 carried");
    // A mode switch: the next plan publishes generation 2; the game has no camera object meanwhile (stores skipped).
    const KilnClientAimPose p2 = pose(2, 20);
    publish(p2, true);
    writer(r, g, false);
    visit(at(r), kSession, kNow + 1, kLayout, memory(&f));
    check(same_pose(r, p2) && stats().last_generation == 2, "generation: the newer plan's pose replaces the older one");
    ca::clear(1);  // the old plan's late clear: not the pending generation
    writer(r, g, false);
    visit(at(r), kSession, kNow + 2, kLayout, memory(&f));
    check(same_pose(r, p2) && stats().written == 3, "generation: clearing a stale generation leaves the newer pose");
    ca::clear(2);
    writer(r, g, false);  // still no camera object: the record holds exactly Kiln's last bytes
    visit(at(r), kSession, kNow + 3, kLayout, memory(&f));
    check(same_camera(r, g) && stats().restored == 1,
          "restore: the game's own camera (from before generation 1) is written back when the record still holds Kiln's bytes");
    const int writes = f.writes;
    writer(r, g, false);
    visit(at(r), kSession, kNow + 4, kLayout, memory(&f));
    check(same_camera(r, g) && f.writes == writes, "restore: once; nothing is written after it");

    // clear(0) ends whatever is pending.
    publish(pose(5, 30), true);
    ca::clear(0);
    writer(r, g, true);
    visit(at(r), kSession, kNow + 5, kLayout, memory(&f));
    check(same_camera(r, g) && f.writes == writes, "clear(0): ends any pending pose before it is carried");
}

void foreign_change_is_left() {
    ca::reset_for_tests();
    Record r{};
    Fake f;
    const Camera g = game_camera(100);
    writer(r, g, true);
    const KilnClientAimPose p = pose(1, 10);
    publish(p, true);
    visit(at(r), kSession, kNow, kLayout, memory(&f));
    // Someone else changes the record's camera after Kiln's write (no camera object: the game's writer does not).
    r.camera.position[1] = 12345;
    ca::clear(1);
    visit(at(r), kSession, kNow + 1, kLayout, memory(&f));
    check(r.camera.position[1] == 12345 && r.camera.position[0] == p.position[0] && stats().restored == 0 && stats().left == 1,
          "foreign: a record anyone else changed after Kiln's write is left as found at the restore");
    // A rotation-only change counts too.
    publish(p, true);
    visit(at(r), kSession, kNow + 2, kLayout, memory(&f));
    r.camera.rotation[0] = 0.25f;
    ca::clear(0);
    visit(at(r), kSession, kNow + 3, kLayout, memory(&f));
    check(r.camera.rotation[0] == 0.25f && stats().left == 2, "foreign: a changed rotation is left as well");
}

void world_end_and_record_change() {
    ca::reset_for_tests();
    Record a{}, b{};
    Fake f;
    const Camera ga = game_camera(100), gb = game_camera(500);
    writer(a, ga, true);
    const KilnClientAimPose p = pose(1, 10);
    publish(p, true);
    visit(at(a), kSession, kNow, kLayout, memory(&f));
    // The local player's input moves to another record (a new entity): the pose goes there; the old one is not touched.
    writer(b, gb, true);
    visit(at(b), kSession, kNow + 1, kLayout, memory(&f));
    check(same_pose(b, p) && same_pose(a, p), "record: the pose follows the local player's record");
    ca::clear(1);
    writer(b, gb, false);
    visit(at(b), kSession, kNow + 2, kLayout, memory(&f));
    check(same_camera(b, gb) && same_pose(a, p), "record: the restore touches only the record Kiln wrote last");

    // The client world ends: nothing pending, no record remembered, nothing written back into the destroyed records.
    writer(a, ga, true);
    publish(p, true);
    visit(at(a), kSession, kNow + 3, kLayout, memory(&f));
    ca::session_ended();
    const int writes = f.writes;
    visit(at(a), kSession, kNow + 4, kLayout, memory(&f));
    check(same_pose(a, p) && f.writes == writes, "world end: nothing is written after the world stops");
    visit(at(a), kSession + 1, kNow + 5, kLayout, memory(&f));
    check(f.writes == writes, "world end: and the next session starts clean");
}

void faults_and_layout() {
    ca::reset_for_tests();
    Record r{};
    Fake f;
    const Camera g = game_camera(100);
    writer(r, g, true);
    const KilnClientAimPose p = pose(1, 10);
    publish(p, true);
    f.fail_read = at(r) + kLayout.rotation;
    visit(at(r), kSession, kNow, kLayout, memory(&f));
    check(same_camera(r, g) && f.writes == 0 && stats().faults == 1, "fault: an unreadable camera is not written (counted)");
    f.fail_read = 0;
    publish(pose(2, 10), true);
    f.fail_write = at(r) + kLayout.rotation;
    visit(at(r), kSession, kNow + 1, kLayout, memory(&f));
    check(same_camera(r, g) && stats().faults == 2 && stats().written == 0,
          "fault: a rotation write that faults puts the position back: never half a pose");
    f.fail_write = 0;
    publish(pose(3, 10), true);
    visit(at(r), kSession, kNow + 2, kLayout, memory(&f));
    check(same_pose(r, p) && stats().written == 1, "fault: the next visit carries it (recovery)");
    // A transient restore fault must leave the restore pending while our bytes are still there.
    ca::clear(3);
    f.fail_write = at(r) + kLayout.position;
    writer(r, g, false);
    visit(at(r), kSession, kNow + 3, kLayout, memory(&f));
    f.fail_write = 0;
    const int writes = f.writes;
    visit(at(r), kSession, kNow + 4, kLayout, memory(&f));
    check(stats().faults == 3 && f.writes > writes && same_camera(r, g), "fault: retry a failed restore on the next eligible visit");

    publish(p, true);
    visit(at(r), kSession, kNow, kLayout, memory(&f));
    ca::clear(1);
    f.fail_write = at(r) + kLayout.rotation;
    visit(at(r), kSession, kNow + 1, kLayout, memory(&f));
    f.fail_write = 0;
    writer(r, game_camera(400), true);
    visit(at(r), kSession, kNow + 2, kLayout, memory(&f));
    check(same_camera(r, game_camera(400)), "fault: a foreign replacement before retry wins");

    publish(p, true);
    visit(at(r), kSession, kNow, kLayout, memory(&f));
    const int previous = f.writes;
    visit(at(r), kSession + 1, kNow + 1, kLayout, memory(&f));
    check(f.writes == previous, "session: never restore a previous session into a reused address");

    ca::reset_for_tests();
    publish(p, true);
    writer(r, g, true);
    visit(at(r), kSession, kNow, ca::Layout{0, 0}, memory(&f));
    visit(0, kSession, kNow, kLayout, memory(&f));
    check(same_camera(r, g) && stats().written == 0, "layout: no layout or no record writes nothing");
}

void message_guard() {
    ca::reset_for_tests();
    Record r{};
    Fake f;
    const auto m = memory(&f);
    const Camera g = game_camera(500);
    writer(r, g, true);
    const bi::Observation v{at(r), kPlayer, kSession, 41};
    const bi::Observation next{at(r), kPlayer, kSession, 42};
    const auto p = pose(15, 12);
    publish(p, true);
    ca::visit(v, kNow, kLayout, m);
    check(same_pose(r, p) && !stats().confirmed_generation, "message: a write alone is not confirmed");
    ca::message({at(r), 8, kSession, 41}, kNow, kLayout, m);
    ca::message({at(r), kPlayer, kSession + 1, 41}, kNow, kLayout, m);
    check(same_pose(r, p) && !stats().confirmed_generation, "message: foreign entity and session cannot confirm or restore");
    ca::message({at(r), kPlayer, kSession, 40}, kNow, kLayout, m);
    check(same_pose(r, p) && !stats().confirmed_generation, "message: a delayed older step cannot clear a newer writer");
    ca::message(v, kNow, kLayout, m);
    ca::message(v, kNow, kLayout, m);
    check(same_pose(r, p) && stats().confirmed_generation == 15, "message: same step sees the exact pose including repeat");
    ca::message(next, kNow + 1, kLayout, m);
    check(same_camera(r, g), "blocked writer: later message restores stock even with a fresh publication");
    ca::visit(next, kNow + 2, kLayout, m);
    ca::clear(15);
    ca::message(next, kNow + 3, kLayout, m);
    check(same_camera(r, g), "message: clear between observation and copy restores stock");
    publish(pose(16, 13), true);
    ca::visit(v, kNow, kLayout, m);
    ca::message(v, kNow + kWindow, kLayout, m);
    check(same_camera(r, g) && stats().confirmed_generation == 15, "message: expiry before copy cannot confirm");
    publish(pose(17, 14), true);
    ca::visit(v, kNow, kLayout, m);
    writer(r, game_camera(600), true);
    ca::message(v, kNow, kLayout, m);
    check(same_camera(r, game_camera(600)) && stats().failed_generation == 17 && stats().confirmed_generation == 15,
          "message: foreign bytes win and fail only that generation");
    publish(pose(18, 15), true);
    ca::visit(v, kNow, kLayout, m);
    ca::clear(18);
    f.fail_write = at(r) + kLayout.rotation;
    ca::message(next, kNow, kLayout, m);
    check(same_pose(r, pose(18, 15)), "message: failed restore rolls back the position before a repeat");
    f.fail_write = 0;
    ca::message(next, kNow + 1, kLayout, m);
    check(same_camera(r, game_camera(600)), "message: restore retry after a partial write");
    publish(pose(19, 16), true);
    ca::visit({at(r), 8, kSession, 42}, kNow, kLayout, m);
    check(same_camera(r, game_camera(600)), "visit: a different local entity cannot inherit a pending pose");
    publish(pose(20, 17), true);
    ca::visit({at(r), kPlayer, kSession, UINT32_MAX}, kNow, kLayout, m);
    ca::message({at(r), kPlayer, kSession, 0}, kNow + 1, kLayout, m);
    check(same_camera(r, game_camera(600)), "message: a skipped writer at step wrap still restores stock");
}

void threads() {
    // The publisher (kiln.camera's client Pre) and the visit (the input writer) never wait for each other's work; any
    // pose the record holds is one whole published pose (TSan run: test-client-aim.sh tsan).
    ca::reset_for_tests();
    Record r{};
    Fake f;
    const Camera g = game_camera(100);
    std::atomic<bool> stop{false};
    std::thread pub([&] {
        for (int i = 1; i < 20000; ++i) publish(pose(static_cast<uint64_t>(i), i), true);
        stop.store(true);
    });
    bool whole = true;
    while (!stop.load()) {
        writer(r, g, true);
        visit(at(r), kSession, kNow, kLayout, memory(&f));
        const int64_t x = r.camera.position[0] >> 32;
        if (!same_camera(r, g)) whole &= x > 0 && r.camera.position[1] == -(x << 31) && r.camera.position[2] == 7;
    }
    pub.join();
    const KilnClientAimStats s = stats();
    check(whole && s.visits + s.skipped > 0, "threads: every carried pose is one whole published pose");
}
}  // namespace

int main() {
    invalid_poses();
    carries_next_eligible_input();
    stale_frame_and_session();
    clear_generation_and_restore();
    foreign_change_is_left();
    world_end_and_record_change();
    faults_and_layout();
    message_guard();
    threads();
    std::printf("client aim: %d passed, %d failed\n", passed, failed);
    return failed ? 1 : 0;
}
