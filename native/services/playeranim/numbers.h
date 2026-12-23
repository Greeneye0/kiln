// SPDX-License-Identifier: MIT
// kiln.playeranim: the numbers of a mod's own that a player's pose reads ("blend" in player-states.json; since 0.2.0-dev.33.28), and the
// start of a creature's sequence.
//
// The way a number goes. The server keeps it in the player's Actor.currentServerAction.animationFloatInputRequests, four places of
// {id, end time, value} the game has for a sequence's own numbers. actor_animation copies them into the graph's 16 float places in the
// server world and in the player's own prediction (Actor goes to that client); everyone else gets the graph's places from the server
// (NetworkAnimationGraphInput). So nothing of ours crosses the network, and a client needs nothing but the merged graph.
//
// The 16 places. The game fills 14 (15 on a hit) and one more by the time of day, always at the end and without looking for a free one,
// and writes a line into its log for each that finds none. Three of them the player's graph never reads (merge.h, kSpareFloats). So two
// stages around locomotion_animation, in the server world and in the client's prediction, take a pose's own numbers out and put them back
// into the places of those three. Where the stages are missing, the pose's numbers are first all the same and the game's last two find no
// place: the time of day (read by the state Sleep alone) and the glider's time (Gliding_Loop alone), neither of which runs beside a pose.
//
// The game goes first: a request of a sequence of its own is never overwritten, and ours are in the Actor only while the pose they were set
// for is the sequence it plays. A stage after actor_animation looks at every player in every step, so the places are free in the step in
// which the pose ends, whatever ended it. The game clears all four itself whenever a sequence begins or ends, so the start time of a pose on
// the server's clock, which is needed half a second longer, is kept here and written again (wants, set_requests).
//
// A start time is a number like the others: the second of the server's clock at which the clip was at its first picture. The graph subtracts it
// from its own time (GameplayStateProgression), so every screen shows the same place in the clip, whenever it hears of the pose, and a pose that
// plays once cannot be played a second time by a message that comes late or twice.
//
// A creature's sequence on the server's clock (ActorAnimations.DefineTimedSequence) has a start too, and nothing else here: with the same start
// as a player's pose, both bodies are drawn from the same moment on every screen. Its Actor goes to no client that predicts it, so the stage
// after locomotion_animation writes the number straight into its graph's places, behind the game's own and before those kiln.creatures holds for
// mods (its stage has the higher priority and runs last). The cook keeps a place for it in a graph with such states (graphgen.timed_clip).
//
// Threads: load, use, server_pre, client_pre and pose_numbers run where no slice of the server world runs (boot, Pre, or the tick thread
// outside programs), so the stages read what is held without a lock. Two slices can run at once, but a player is in one of them.
#pragma once
#include <cstdint>
#include <string>
#include <vector>

#include "blob.h"
#include "kiln_api.h"
#include "services/kiln_playeranim.h"

struct KilnCapsApi;
struct KilnWorldApi;

namespace kpa::numbers {

// The numbers a merged graph's poses read. Fixed before the first world.
struct Ids {
    std::vector<uint32_t> own;    // ids of mods, the start times too, sorted
    std::vector<uint32_t> start;  // the start times of the poses on the server's clock, sorted
    std::vector<uint32_t> spare;  // MergeResult::spare_floats
    std::vector<uint32_t> creature;  // the start times of creatures' sequences, sorted; none of them in `own`
    bool has(uint32_t id) const;     // a player's
};

// Where the game keeps the requests in an Actor and the float places in a graph's input.
struct Layout {
    size_t actor_size = 0, requests = 0, request_size = 0, request_count = 0, request_id = 0, request_end = 0, request_value = 0;
    size_t input_size = 0, places = 0, place_size = 0, place_count = 0, place_id = 0, place_value = 0;
};
bool read_layout(const TypeDb& db, Layout* out, std::string* why);

// The stages' work on one player's bytes. `requests` and `places` point at the first of them.
//
// Leaves exactly `want` of the own ids in the requests: updates, adds to empty ones, clears the rest. The numbers of the pose that plays (end
// kNoEnd) come first in it; *dropped counts those the game's own requests left no place for. After them the start of a pose that is over, for
// kFade more: the pose still fades out, and without the number its clip would jump to its end. It goes without when the places are short.
// True when a byte changed.
constexpr int64_t kFade = 500'000'000;
struct Request {
    uint32_t id;
    float value;
    int64_t end;
};
bool set_requests(uint8_t* requests, const Layout& l, const Ids& ids, const Request* want, size_t count, uint32_t* dropped);
// Takes the own numbers out and moves the others up: the game reads up to the first empty place.
void take_out(uint8_t* places, const Layout& l, const Ids& ids);
// Writes the own numbers the requests hold: over a spare one, else into an empty place, the last one left to the game. A start that only fades comes
// after the numbers of the pose that plays, and is not counted when it finds none.
void put_in(uint8_t* places, const uint8_t* requests, const Layout& l, const Ids& ids, uint32_t* dropped);
// Writes one number of a creature's over the place with its id (`over`; else leaves that), else into the first empty one. False when there is none.
bool put_one(uint8_t* places, const Layout& l, const KilnPaNumber& number, bool over);

void bind(const KilnApi* api, KilnOwner owner, const KilnWorldApi* world, const KilnCapsApi* caps);
void load(const TypeDb& db);  // the layouts, at boot
void use(Ids ids);            // the served graph's numbers, at boot
void server_pre();
void client_pre();
KilnResult KILN_CALL pose_numbers(const KilnPaTarget* target, const KilnPaSequence* sequence, const KilnPaNumber* numbers, uint32_t count);
struct Status {
    const char* state;  // "unused", "waiting", "on" or "off"
    std::string reason;
    size_t numbers, held, creatures;  // held: players
    uint64_t dropped;
};
Status status();

}  // namespace kpa::numbers
