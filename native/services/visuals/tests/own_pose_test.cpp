// SPDX-License-Identifier: MIT
#include "../../owner_retire.h"
// Host unit tests for own_pose_core.h: the .kbones reader, the pose a set gets and the life of its game handle, against a
// fake scene. Built under ASan and UBSan, and once under TSan with the service's calls racing the stage's.
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <limits>
#include <map>
#include <memory>
#include <string>
#include <thread>
#include <vector>

#include "own_pose_core.h"

namespace {

int g_fail = 0;

void check(bool ok, const char* msg) {
    if (!ok) {
        std::fprintf(stderr, "FAIL: %s\n", msg);
        ++g_fail;
    }
}
bool near(float a, float b, float eps = 1e-4f) { return std::fabs(a - b) <= eps; }

void put16(std::vector<uint8_t>& v, uint16_t x) { v.push_back(x & 0xff), v.push_back(x >> 8); }
void put32(std::vector<uint8_t>& v, uint32_t x) { put16(v, x & 0xffff), put16(v, x >> 16); }
void putf(std::vector<uint8_t>& v, float f) {
    uint32_t u;
    std::memcpy(&u, &f, 4);
    put32(v, u);
}

constexpr float kHalf = 0.70710678f;

struct Bone {
    uint16_t parent;
    uint16_t flags;  // 1: swings
    float place[3];
};

// A set of skeleton `id`: own bones with rest turn identity, scale 1.
std::vector<uint8_t> kbones(uint32_t number, uint8_t id, const std::vector<Bone>& bones, uint16_t flags = 0) {
    std::vector<uint8_t> v{'K', 'B', 'N', '1'};
    put16(v, 1), put16(v, 102), put16(v, static_cast<uint16_t>(bones.size())), put16(v, flags);
    for (int i = 0; i < 16; ++i) v.push_back(id);
    for (int i = 0; i < 16; ++i) v.push_back(0);
    put32(v, number);
    for (const Bone& b : bones) {
        put16(v, b.parent), put16(v, b.flags);
        putf(v, 0), putf(v, 0), putf(v, 0), putf(v, 1);
        for (float f : b.place) putf(v, f);
        putf(v, 1), putf(v, 1), putf(v, 1);
        put32(v, 0);
    }
    v.push_back(0);
    return v;
}

std::shared_ptr<const kop::Set> set_of(const std::vector<uint8_t>& bytes) {
    kop::Set s;
    const char* why = nullptr;
    check(kop::Set::parse(bytes.data(), bytes.size(), s, &why), why ? why : "the set parses");
    s.name = "mymod:line";
    return std::make_shared<const kop::Set>(std::move(s));
}

// Set 1: an own bone on joint 16, a second on the first, a third that swings on the second.
std::shared_ptr<const kop::Set> tail(uint32_t number = 1, uint8_t id = 7) {
    return set_of(kbones(number, id, {{16, 0, {1, 0, 0}}, {102, 0, {1, 0, 0}}, {103, 1, {1, 0, 0}}}));
}

// A clip for skeleton `id`: one track per joint given, turning about z from 0 to `degrees` over 31 frames (one second).
std::shared_ptr<const kbc::Clip> turning(uint8_t id, const std::vector<uint16_t>& joints, float degrees, bool loop = false) {
    std::vector<uint8_t> v{'K', 'B', 'C', '1'};
    const uint16_t frames = 31;
    put16(v, 1), put16(v, 30), put16(v, frames), put16(v, static_cast<uint16_t>(joints.size())), put16(v, 0);
    put16(v, loop ? 5 : 4), putf(v, 1.f);
    for (int i = 0; i < 16; ++i) v.push_back(id);
    const size_t table = v.size();
    v.resize(v.size() + joints.size() * 12);
    for (size_t t = 0; t < joints.size(); ++t) {
        std::vector<uint8_t> row;
        put16(row, joints[t]), row.push_back(kbc::kTurn), row.push_back(0), putf(row, 1.f), put32(row, static_cast<uint32_t>(v.size()));
        std::memcpy(v.data() + table + t * 12, row.data(), 12);
        for (uint16_t f = 0; f < frames; ++f) {
            const float half = degrees * f / (frames - 1) * 3.14159265f / 360.f;
            put16(v, 0), put16(v, 0);
            put16(v, static_cast<uint16_t>(static_cast<int16_t>(std::lround(std::sin(half) * 32767))));
            put16(v, static_cast<uint16_t>(static_cast<int16_t>(std::lround(std::cos(half) * 32767))));
        }
    }
    auto clip = std::make_shared<kbc::Clip>();
    const char* why = nullptr;
    check(kbc::Clip::parse(v.data(), v.size(), *clip, &why), why ? why : "the clip parses");
    return clip;
}

float z_degrees(const kop::Joint& j) { return 2 * std::atan2(j.turn[2], j.turn[3]) * 180.f / 3.14159265f; }

struct Scene {
    std::vector<kop::Joint> finished;  // the character's own
    uint32_t next = 100, normal = 7;
    bool refuse = false;
    std::map<uint32_t, uint32_t> live;  // pose -> the joint count its skeleton has
    std::map<uint32_t, std::vector<kop::Joint>> last;
    int creates = 0, releases = 0, submits = 0, bad = 0;
    uint32_t own_of_skeleton = 3;
    std::vector<std::pair<uint32_t, uint32_t>> asks;  // the parts' stage: (character, set) it asks for before each step

    Scene() {
        finished.resize(102);
        for (uint32_t i = 0; i < 102; ++i)
            finished[i] = {{0, 0, 0, 1}, {0.001f * i, 0.5f, -0.25f, 9.f}, {1, 1, 1, 9.f}};
    }
    uint32_t normal_pose() { return normal; }
    uint32_t joints(kop::Joint* out, uint32_t capacity) {
        const auto n = static_cast<uint32_t>(finished.size());
        if (n && n <= capacity) std::memcpy(out, finished.data(), n * sizeof *out);
        return n;
    }
    uint32_t create(const kop::Uuid&, const kop::Uuid&) {
        ++creates;
        if (refuse) return 0;
        live[++next] = 102 + own_of_skeleton;
        return next;
    }
    void submit(uint32_t pose, const kop::Joint* j, uint32_t count) {
        ++submits;
        if (!live.count(pose) || live[pose] != count) ++bad;  // the game drops it without a word
        last[pose].assign(j, j + count);
    }
    void release(uint32_t pose) {
        ++releases;
        if (!live.erase(pose)) ++bad;
    }
};

// One step of the stage over the characters there.
void step(kop::Table& t, Scene& s, uint64_t n, const std::vector<uint32_t>& here, int64_t now = 0, uint64_t world = 1,
          uintptr_t scene = 1) {
    std::vector<kop::Joint> scratch;
    for (const auto& [entity, set] : s.asks) (void)t.pose_for(entity, set);
    t.begin_step(s, n, world, scene);
    for (uint32_t e : here)
        if (t.has(e)) t.seen(e, n);
    for (uint32_t e : here)
        if (t.has(e)) t.update(s, e, now, scratch);
}

void reads_sets() {
    const std::vector<uint8_t> good = kbones(1, 7, {{16, 0, {1, 2, 3}}, {102, 1, {0, 0, 0}}});
    kop::Set s;
    const char* why = nullptr;
    check(kop::Set::parse(good.data(), good.size(), s, &why), why ? why : "parses");
    check(s.own() == 2 && s.number == 1 && s.skeleton[0] == 7 && !s.swings_only && s.parents[0] == 16 && s.parents[1] == 102 &&
              !s.swings[0] && s.swings[1] && s.rest[0].place[2] == 3 && s.rest[0].turn[3] == 1 && s.rest[0].size[0] == 1,
          "what it says");
    for (size_t n = 0; n < kop::kSetHeaderBytes + 2 * kop::kSetBoneBytes; ++n) {
        std::vector<uint8_t> cut(good.begin(), good.begin() + static_cast<ptrdiff_t>(n));
        if (kop::Set::parse(cut.data(), cut.size(), s, &why)) {
            check(false, "a cut set parsed");
            break;
        }
    }
    auto refused = [&](size_t at, std::vector<uint8_t> with, const char* what) {
        std::vector<uint8_t> b = good;
        std::memcpy(b.data() + at, with.data(), with.size());
        check(!kop::Set::parse(b.data(), b.size(), s, &why), what);
    };
    refused(0, {'K', 'B', 'C', '1'}, "another magic");
    refused(4, {2, 0}, "another version");
    refused(6, {101, 0}, "another skeleton size");
    refused(8, {0, 0}, "no bone");
    refused(8, {154, 0}, "more bones than a byte can number");
    refused(8, {3, 0}, "more bones than the file holds");
    refused(10, {2, 0}, "unknown flags");
    refused(44, {0, 0, 0, 0}, "number 0");
    refused(12, std::vector<uint8_t>(16, 0), "no skeleton");
    refused(48, {102, 0}, "a parent that isn't before its bone");
    refused(48 + 48, {103, 0}, "a parent that is the bone itself");
    refused(50, {2, 0}, "unknown bone flags");
    std::vector<uint8_t> nan;
    putf(nan, std::nanf(""));
    refused(48 + 4 + 16, nan, "a place that is no number");
    refused(48 + 4 + 12, std::vector<uint8_t>(4, 0), "a turn of all zeros");
}

void builds_and_keeps_the_pose() {
    kop::Table t;
    Scene s;
    const auto set = tail();
    t.set_sets(1, {set});

    check(t.pose_for(5, 2) == 0 && t.pose_for(5, 1) == 0, "nothing yet, and no such set");
    check(t.counts().wanted == 1, "one wanted");
    step(t, s, 1, {5});
    const uint32_t pose = t.pose_for(5, 1);
    check(pose && s.creates == 1 && s.submits == 1 && s.bad == 0, "made and filled");
    const auto& made = s.last[pose];
    check(made.size() == 105, "102 and three of its own");
    check(std::memcmp(made.data(), s.finished.data(), 102 * sizeof(kop::Joint)) == 0, "the game's joints, bit for bit");
    check(made[102].place[0] == 1 && made[104].turn[3] == 1 && made[102].size[2] == 1, "the own bones at rest");
    kop::OwnPoseRef refs[2]{};
    uint32_t n = 0;
    check(t.own_poses(5, refs, 2, &n) && n == 1 && refs[0].set == 1 && refs[0].pose == pose && refs[0].own_joints == 3 &&
              refs[0].parents[1] == 102,
          "own_poses");
    check(t.own_poses(5, nullptr, 0, &n) && n == 1 && t.own_poses(6, refs, 2, &n) && n == 0, "a count without room");

    // asked every step: it stays; no longer asked: given to nobody after two steps, released two later, once
    for (uint64_t i = 2; i <= 6; ++i) {
        step(t, s, i, {5});
        check(t.pose_for(5, 1) == pose, "kept while asked");
    }
    step(t, s, 7, {5});
    step(t, s, 8, {5});
    check(s.releases == 0 && t.own_poses(5, refs, 2, &n) && n == 1, "two steps without asking");
    const auto kept = refs[0];  // whoever draws by it holds on to the set's parents
    check(kept.set_file && kept.parents[1] == 102, "with the file its parents are in");
    for (uint64_t i = 9; i <= 13; ++i) step(t, s, i, {5});
    check(s.releases == 1 && s.live.empty() && t.idle() && s.creates == 1, "released once, and nothing left");

    // asked again: made again
    s.asks = {{5, 1}};
    for (uint64_t i = 14; i <= 23; ++i) step(t, s, i, {5});
    check(s.live.size() == 1 && s.creates == 2 && s.bad == 0, "wanted again");
}

// A pose the game hasn't been given joints for would draw its skeleton's rest, far from the character.
void a_pose_is_handed_out_once_it_is_filled() {
    kop::Table t;
    Scene s;
    t.set_sets(1, {tail()});
    s.asks = {{5, 1}};
    const std::vector<kop::Joint> ready = s.finished;
    s.finished.clear();  // the graph isn't ready
    step(t, s, 1, {5});
    step(t, s, 2, {5});
    kop::OwnPoseRef ref{};
    uint32_t n = 9;
    check(s.creates == 1 && s.submits == 0 && t.pose_for(5, 1) == 0, "made, not filled, not handed out");
    check(t.own_poses(5, &ref, 1, &n) && n == 0, "nor listed");
    s.finished = ready;
    step(t, s, 3, {5});
    check(t.pose_for(5, 1) != 0 && t.own_poses(5, &ref, 1, &n) && n == 1 && s.creates == 1, "filled: handed out");
}

void gone_entities_worlds_and_refusals() {
    kop::Table t;
    Scene s;
    t.set_sets(1, {tail()});
    s.asks = {{5, 1}};
    step(t, s, 1, {5});
    check(s.live.size() == 1, "made");
    step(t, s, 2, {});  // the character is not there in step 2
    step(t, s, 3, {});
    check(s.releases == 0 && t.pose_for(5, 1) == 0, "nobody gets the pose of a character that went");
    step(t, s, 4, {});
    step(t, s, 5, {});
    check(s.releases == 1 && s.live.empty() && s.bad == 0, "one release for it");
    step(t, s, 6, {5});
    check(s.releases == 1 && s.live.size() == 1 && s.creates == 2, "back: made again");
    // steps that the stage never ran do not count against it
    step(t, s, 30, {5});
    check(s.releases == 1 && s.creates == 2, "a gap in the steps");

    s.releases = 0;
    step(t, s, 31, {5}, 0, 2);  // another client world
    check(s.releases == 0 && s.creates == 3, "the old world's handle is forgotten, never released");
    step(t, s, 32, {5}, 0, 2, 9);  // another render scene
    check(s.releases == 0 && s.creates == 4, "and another scene's");
    t.forget_all();
    check(t.idle() && s.releases == 0, "forget all");

    // a refused pose is asked for again after kRetrySteps
    s = Scene{};
    s.refuse = true;
    s.asks = {{5, 1}};
    step(t, s, 1, {5});
    check(s.creates == 1 && s.submits == 0 && t.counts().refused == 1, "refused");
    check(t.refused_sets() == std::vector<std::string>{"mymod:line"} && t.refused_sets().empty(), "told once, by the set's name");
    for (uint64_t i = 2; i < 1 + kop::kRetrySteps; ++i) step(t, s, i, {5});
    check(s.creates == 1, "not tried again yet");
    s.refuse = false;
    step(t, s, 1 + kop::kRetrySteps, {5});
    check(s.creates == 2 && s.submits == 1 && s.bad == 0, "tried again");
    {  // one that never comes is tried less and less often
        kop::Table never;
        Scene n;
        never.set_sets(1, {tail()});
        n.refuse = true;
        n.asks = {{5, 1}};
        for (uint64_t i = 1; i <= 60 * (1 + 2 + 4 + 8) + 1; ++i) step(never, n, i, {5});
        check(n.creates == 5, "after 60 steps, then 120, 240, 480");
        for (uint64_t i = 902; i <= 902 + 10 * kop::kMaxRetrySteps; ++i) step(never, n, i, {5});
        check(n.creates >= 5 + 10 && never.refused_sets().size() == 1, "and at least every kMaxRetrySteps, without another word");
    }

    // another skeleton than the player's in the graph, or not ready: nothing is sent
    const uint32_t before = static_cast<uint32_t>(s.submits);
    s.finished.resize(101);
    step(t, s, 62, {5});
    s.finished.resize(103, s.finished[0]);
    step(t, s, 63, {5});
    s.finished.clear();
    step(t, s, 64, {5});
    check(static_cast<uint32_t>(s.submits) == before && s.live.size() == 1, "a count that isn't 102 is never submitted");
}

void sets_change_and_swing() {
    kop::Table t;
    Scene s;
    t.set_sets(1, {tail()});
    s.asks = {{5, 1}};
    step(t, s, 1, {5});
    check(s.creates == 1, "made");
    const uint32_t old = t.pose_for(5, 1);
    t.set_sets(1, {tail(1, 8)});  // the mod was loaded again: another skeleton
    step(t, s, 2, {5});
    check(s.creates == 2 && t.pose_for(5, 1) != old && s.live.count(old), "a new pose; the parts are on the old one still");
    step(t, s, 3, {5});
    check(s.releases == 0, "they let go of it as their stage runs next");
    step(t, s, 4, {5});
    check(s.releases == 1 && !s.live.count(old) && s.live.size() == 1, "then the old one is released");
    t.set_sets(1, {});
    step(t, s, 5, {5});
    check(s.releases == 1 && !t.idle() && t.pose_for(5, 1) == 0, "the set is gone, its pose goes after it");
    step(t, s, 6, {5});
    step(t, s, 7, {5});
    check(s.releases == 2 && t.idle() && s.bad == 0, "and is released");

    // a set whose bones all swing hangs on the character's own pose: no pose of its own
    s = Scene{};
    t.set_sets(1, {set_of(kbones(4, 9, {{16, 1, {1, 0, 0}}}, 1))});
    check(t.pose_for(5, 4) == 0, "not seen yet");
    step(t, s, 4, {5});
    check(t.pose_for(5, 4) == 7 && s.creates == 0 && s.submits == 0, "the normal pose");
    kop::OwnPoseRef ref{};
    uint32_t n = 9;
    check(t.own_poses(5, &ref, 1, &n) && n == 0, "which isn't an own one");
    t.retire(1);
    kiln::retire::mark(987654);
    check(!t.set_sets(987654, {tail()}) && !t.counts().sets, "retired owner cannot add sets");
    step(t, s, 5, {5});
    check(t.idle() && s.releases == 0 && t.pose_for(5, 4) == 0, "a retired owner's set is gone");
}

void clips_and_turns() {
    kop::Table t;
    Scene s;
    const auto set = tail();
    t.set_sets(1, {set});
    kop::Clips clips;
    clips[1] = turning(7, {102, 104, 3}, 90);
    clips[2] = turning(7, {102}, 0);
    clips[3] = turning(8, {102}, 90);  // another set's
    clips[4] = turning(7, {103}, 90, true);
    t.set_clips(1, std::move(clips));
    s.asks = {{5, 1}};

    const float nan = std::nanf("");
    auto row = [&](uint32_t clip, float weight, int32_t order, float place = std::nanf("")) {
        return kop::ClipRow{clip, order, weight, 1, place, 0, 0, 1000, 0};
    };
    uint64_t at = 0;
    auto play = [&](std::vector<kop::ClipRow> rows, int64_t now) -> const std::vector<kop::Joint>& {
        t.playing(1, 5, std::move(rows));
        step(t, s, ++at, {5}, now);
        return s.last.begin()->second;
    };
    // at its first frame, half way, its last, beyond it
    check(near(z_degrees(play({row(1, 1, 0)}, 1000)[102]), 0, 0.01f), "the first frame");
    check(near(z_degrees(play({row(1, 1, 0)}, 1500)[102]), 45, 0.01f), "half way");
    check(near(z_degrees(play({row(1, 1, 0)}, 2000)[102]), 90, 0.01f), "the last");
    check(near(z_degrees(play({row(1, 1, 0)}, 9000)[102]), 90, 0.01f), "held after");
    check(near(z_degrees(play({row(4, 1, 0)}, 1000 + 1500)[103]), 45, 0.01f), "a loop goes round");
    const auto& half = play({row(1, 0.5f, 0, 1)}, 5000);
    check(near(z_degrees(half[102]), 45, 0.01f), "held at its end with half a weight");
    check(z_degrees(half[104]) == 0 && half[104].turn[3] == 1, "a swinging bone takes no clip");
    check(std::memcmp(half.data(), s.finished.data(), 102 * sizeof(kop::Joint)) == 0, "and the player's bones none here");
    check(near(z_degrees(play({row(3, 1, 0, 1)}, 5000)[102]), 0), "a clip of another set");
    check(near(z_degrees(play({row(99, 1, 0, 1)}, 5000)[102]), 0), "a clip that isn't there");
    // by order: the later lies over the earlier
    check(near(z_degrees(play({row(2, 1, 1, 1), row(1, 1, 0, 1)}, 5000)[102]), 0, 0.01f), "the second by order wins");
    check(near(z_degrees(play({row(2, 1, 0, 1), row(1, 1, 1, 1)}, 5000)[102]), 90, 0.01f), "whichever way the list is");
    check(near(z_degrees(play({row(1, 1, 0, 1), row(2, 0.5f, 1, 1)}, 5000)[102]), 45, 0.01f), "blended by its weight");
    check(near(z_degrees(play({row(1, 40, 0, 1)}, 5000)[102]), 90, 0.01f), "a weight over 1 is 1");
    // fading: in over a second from its start
    kop::ClipRow in = row(1, 1, 0, 1);
    in.fade_in = 1;
    check(near(z_degrees(play({in}, 1500)[102]), 45, 0.01f), "half faded in");
    in.end_ms = 3000, in.fade_out = 1;
    check(near(z_degrees(play({in}, 3750)[102]), 21.6f, 0.05f), "a quarter left (the short blend of two turns: 21.6 of 90)");
    check(near(z_degrees(play({in}, 9000)[102]), 0), "gone");
    check(kop::valid(row(1, 1, 0)) && !kop::valid(row(1, nan, 0)) && !kop::valid(row(1, 1, 0, std::numeric_limits<float>::infinity())),
          "rows that are no numbers are refused");

    // code over the clip: added in the bone's own frame; for one bone and channel the last by order wins
    auto turn = [&](uint16_t joint, uint16_t flags, int32_t order, float deg, float dy, float scale) {
        const float h = deg * 3.14159265f / 360.f;
        return kop::TurnRow{1, joint, flags, order, 1, {0, 0, std::sin(h), std::cos(h)}, {0, dy, 0}, {scale, 1, 1}};
    };
    t.turns(1, 5, {turn(102, kbc::kTurn, 0, 30, 0, 1), turn(104, kbc::kTurn, 0, 30, 0, 1), turn(3, kbc::kTurn, 0, 30, 0, 1)});
    const auto& added = play({row(1, 1, 0, 1)}, 5000);
    check(near(z_degrees(added[102]), 120, 0.02f), "added to the clip");
    check(z_degrees(added[104]) == 0 && z_degrees(added[3]) == 0, "not to a swinging bone or a player's");
    t.turns(1, 5, {turn(102, kbc::kTurn | kbc::kPlace, 1, 10, 2, 1), turn(102, kbc::kTurn, 0, 30, 0, 1),
                   turn(102, kbc::kPlace | kbc::kSize, 0, 0, 5, 3)});
    const auto& won = play({}, 5000);
    check(near(z_degrees(won[102]), 10, 0.02f) && near(won[102].place[1], 2) && near(won[102].size[0], 3) && won[102].place[0] == 1,
          "per channel, the last by order; the size the other didn't ask for stays");
    t.turns(1, 5, {turn(102, kbc::kTurn | kbc::kReplaces, 0, 15, 0, 1)});
    check(near(z_degrees(play({row(1, 1, 0, 1)}, 5000)[102]), 15, 0.02f), "replaces the clip's");
    kop::TurnRow other = turn(102, kbc::kTurn, 0, 30, 0, 1);
    other.set = 2;
    t.turns(1, 5, {other});
    check(near(z_degrees(play({}, 5000)[102]), 0), "another set's turn");
    other.turn[0] = nan;
    check(!kop::valid(other), "a turn that is no number is refused");
    t.turns(1, 5, {});
    t.playing(1, 5, {});
    check(s.bad == 0, "every list fit its skeleton");
}

void where_a_bone_is() {
    kop::Table t;
    Scene s;
    t.set_sets(1, {tail()});
    s.asks = {{5, 1}};
    std::vector<uint16_t> parents(102, 0);
    parents[0] = 0xffff;
    parents[16] = 1;
    parents[1] = 0;
    for (uint32_t i = 2; i < 16; ++i) parents[i] = 0;
    for (uint32_t i = 0; i < 102; ++i) s.finished[i] = {{0, 0, 0, 1}, {0, 0, 0, 0}, {1, 1, 1, 0}};
    s.finished[1] = {{0, 0, 0, 1}, {0, 1, 0, 0}, {1, 1, 1, 0}};
    s.finished[16] = {{0, 0, kHalf, kHalf}, {0, 0.5f, 0, 0}, {2, 2, 2, 0}};  // turned 90 about z and twice the size
    kop::Drawn d{};
    check(!t.drawn(5, 1, 102, &d), "not drawn yet");
    step(t, s, 1, {5});
    check(!t.drawn(5, 1, 102, &d), "no parents of the player's joints yet");
    check(!t.set_player_parents(parents.data(), 101), "another count");
    std::vector<uint16_t> loop = parents;
    loop[3] = 3;
    check(!t.set_player_parents(loop.data(), 102) && t.set_player_parents(parents.data(), 102), "a parent comes first");
    check(t.drawn(5, 1, 102, &d), "drawn");
    // joint 16 sits at y 1.5; the own bone one metre along its x, which points up after the turn, doubled
    check(near(d.position[0], 0) && near(d.position[1], 3.5f) && near(d.position[2], 0), "under a moved parent");
    check(near(d.rotation[2], kHalf) && near(d.scale[0], 2) && near(d.local_position[0], 1) && near(d.local_rotation[3], 1),
          "its turn and size, and its own");
    check(t.drawn(5, 1, 103, &d) && near(d.position[1], 5.5f), "the next bone of the line");
    check(!t.drawn(5, 1, 105, &d) && !t.drawn(6, 1, 102, &d) && !t.drawn(5, 2, 102, &d), "no such bone, character or set");
}

// Nothing is cut: every character and set that is asked for gets its pose.
void as_many_as_are_asked_for() {
    kop::Table t;
    Scene s;
    std::vector<std::shared_ptr<const kop::Set>> sets;
    for (uint32_t n = 1; n <= 40; ++n) sets.push_back(tail(n));
    t.set_sets(1, sets);
    std::vector<uint32_t> here;
    for (uint32_t e = 1; e <= 60; ++e) {
        here.push_back(e);
        for (uint32_t n = 1; n <= 40; ++n) s.asks.push_back({e, n});
    }
    for (uint64_t i = 1; i <= 3; ++i) step(t, s, i, here);
    check(s.live.size() == 2400 && s.bad == 0 && t.counts().poses == 2400, "60 characters with 40 sets each");
    std::vector<kop::OwnPoseRef> refs(40);
    uint32_t n = 0;
    check(t.own_poses(60, refs.data(), 40, &n) && n == 40 && refs[39].set == 40 && refs[39].pose, "the last one's too");
}

// The service's callers and the parts' stage against the stage itself (TSan).
void racing() {
    kop::Table t;
    Scene s;
    const auto set = tail();
    t.set_sets(1, {set});
    std::atomic<bool> stop{false};
    std::thread parts([&] {
        kop::OwnPoseRef refs[4];
        uint32_t n = 0;
        while (!stop.load()) {
            (void)t.pose_for(5, 1);
            (void)t.own_poses(5, refs, 4, &n);
        }
    });
    std::thread service([&] {
        kop::Drawn d{};
        for (int i = 0; !stop.load(); ++i) {
            t.playing(1, 5, {kop::ClipRow{1, 0, 1, 1, std::nanf(""), 0, 0, 0, 0}});
            t.turns(1, 5, {kop::TurnRow{1, 102, kbc::kTurn, 0, 1, {0, 0, 0, 1}, {}, {1, 1, 1}}});
            if (i & 1) (void)t.pose_for(6, 1);
            if (i % 64 == 0) t.set_sets(1, {set});
            (void)t.drawn(5, 1, 102, &d);
            (void)t.counts();
        }
    });
    std::vector<kop::Joint> scratch;
    for (uint64_t i = 1; i < 3000; ++i) step(t, s, i, {5, 6}, static_cast<int64_t>(i * 16));
    stop.store(true);
    parts.join();
    service.join();
    check(s.bad == 0, "nothing wrong under load");
}

}  // namespace

int main(int argc, char** argv) {
    if (argc > 1 && !std::strcmp(argv[1], "--threads-only")) {
        racing();
    } else {
        reads_sets();
        builds_and_keeps_the_pose();
        a_pose_is_handed_out_once_it_is_filled();
        gone_entities_worlds_and_refusals();
        sets_change_and_swing();
        clips_and_turns();
        where_a_bone_is();
        as_many_as_are_asked_for();
        racing();
    }
    if (g_fail) {
        std::fprintf(stderr, "own_pose_test: %d failure(s)\n", g_fail);
        return 1;
    }
    std::puts("own_pose_test: PASS");
    return 0;
}
