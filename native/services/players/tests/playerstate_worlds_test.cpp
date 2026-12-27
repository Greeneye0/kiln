// SPDX-License-Identifier: MIT
// The same player lookup selects prediction for gear visibility and reports the local player. And on whom a missing
// Grounded flag says something (KILN_PLAYERSTATE_WANT_GROUND), in the server's world and in a joined client's. And where a
// client gets a player's state from: its own player's from the prediction, but whether an enemy is after them (HasAggro)
// and in a fight with them (InCombat) from the copy the server sent.
#include <cassert>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include "services/kiln_client.h"
#include "services/kiln_playerstate.h"

static KilnClientApi table{};
static const KilnClientApi* g_client = &table;
static KilnApi api{};
static const KilnApi* g_api = &api;
enum Comp : uint32_t { C_COLLIDER = 1, C_NPC = 2, C_NPC_DIALOG = 4, C_NETACTOR = 8 };
static uint32_t has = 0;          // the Comps of the one body
static uintptr_t asked_world = 0;
static uint64_t sent[3] = {};     // the NetworkActor of the one body: its state, and what the running sequence sets and unsets
static const uint8_t* comp_of(uintptr_t world, Comp c, uint32_t entity) {
    static const uint8_t bytes[1] = {};
    asked_world = world;
    if (c == C_NETACTOR) return entity == 7 && (has & c) ? reinterpret_cast<const uint8_t*>(sent) : nullptr;
    return entity == 7 && (has & c) ? bytes : nullptr;
}
#include "playerstate_worlds.inc"

struct Field {
    int32_t off = -1;
    explicit operator bool() const { return off >= 0; }
};
static struct { Field na_state{0}, na_set{8}, na_unset{16}, na_seq, na_seq_time, na_seq_call, na_item, na_trigger; } L;
template <class T>
static T rd_field(const uint8_t* p, const Field& f) {
    T v{};
    if (f) std::memcpy(&v, p + f.off, sizeof v);
    return v;
}
static constexpr uint64_t kGrounded = 1ull << 0, kSneaking = 1ull << 21, kHasAggro = 1ull << 23, kInCombat = 1ull << 24;
static uint64_t g_enemy_flags = kHasAggro | kInCombat;
static uint64_t predicted = 0;   // Actor.currentState in the prediction
static bool has_actor = true;
static void read_authoritative(uintptr_t world, KilnEntity, uint32_t, KilnPlayerSnapshot* s) {
    assert(world == 12);
    if (!has_actor) return;
    s->values[1] = predicted;
    s->known |= 1u << 1;
}
#define __try if (true)
#define __except(...) else
#include "playerstate_client.inc"
#undef __try
#undef __except

static KilnPlayerSnapshot on_client(const Worlds& w) {
    KilnPlayerSnapshot s{};
    read_on_client(w, 7, KILN_PLAYERSTATE_WANT_ACTOR, &s);
    return s;
}

static void client_reads() {
    Worlds own;
    own.client = 11;
    own.prediction = 12;
    own.local = 7;
    // In a fight: the prediction has neither flag and is ahead with the rest.
    has = C_NETACTOR;
    predicted = kGrounded | kSneaking;
    sent[0] = kGrounded | kHasAggro | kInCombat;
    KilnPlayerSnapshot s = on_client(own);
    assert(s.world == KILN_PLAYERSTATE_PREDICTION && s.values[1] == (kGrounded | kSneaking | kHasAggro | kInCombat));
    assert(asked_world == own.client);
    // An enemy has noticed them, no attack yet.
    sent[0] = kHasAggro;
    assert(on_client(own).values[1] == (predicted | kHasAggro));
    // The fight is over at the server: a flag the prediction still holds goes too.
    sent[0] = kGrounded;
    predicted = kSneaking | kInCombat;
    assert(on_client(own).values[1] == kSneaking);
    // What the running sequence sets and unsets counts, as for every other player.
    sent[0] = kHasAggro;
    sent[1] = kInCombat;
    sent[2] = kHasAggro;
    assert(on_client(own).values[1] == (kSneaking | kInCombat));
    sent[1] = sent[2] = 0;
    // No copy from the server yet, or a game version without the names: the prediction's word stays.
    has = 0;
    assert(on_client(own).values[1] == predicted);
    has = C_NETACTOR;
    g_enemy_flags = 0;
    assert(on_client(own).values[1] == predicted);
    g_enemy_flags = kHasAggro | kInCombat;
    L.na_state.off = -1;
    assert(on_client(own).values[1] == predicted);
    L.na_state.off = 0;
    // Not predicted (yet): all of it is the server's copy. Another player's always is.
    has_actor = false;
    sent[0] = kGrounded | kInCombat;
    s = on_client(own);
    assert(s.world == KILN_PLAYERSTATE_REPLICATED && s.values[1] == sent[0]);
    has_actor = true;
    own.local = 8;
    s = on_client(own);
    assert(s.world == KILN_PLAYERSTATE_REPLICATED && s.values[1] == sent[0]);
}

static bool seeks(const Worlds& w, uint32_t comps) {
    has = comps;
    return seeks_ground(w, 7);
}

int main() {
    api.on_world_thread = [](uint32_t kind) { return kind == KILN_WORLD_CLIENT; };
    api.world = [](uint32_t kind) -> uintptr_t { return kind + 10; };
    table.header.size = sizeof table;
    assert(!worlds_here().local && !t_local_player());
    table.state = [](KilnClientState* out) -> KilnResult { out->local_player = 2; return KILN_OK; };
    table.header.size = offsetof(KilnClientApi, state);
    assert(!worlds_here().local && !t_local_player());
    table.header.size = sizeof table;
    assert(worlds_here().local == 2 && t_local_player() == 2);
    api.on_world_thread = [](uint32_t kind) { return kind == KILN_WORLD_SERVER; };
    const auto worlds = worlds_here();
    assert(worlds.server == 10 && !worlds.local && !worlds.prediction && !worlds.client);

    assert(seeks(worlds, C_COLLIDER) && asked_world == worlds.server);
    assert(!seeks(worlds, 0));                   // an actor without a mover: nobody looks for its ground
    assert(!seeks(worlds, C_COLLIDER | C_NPC));  // a villager who stands has no Grounded flag
    Worlds joined;
    joined.client = 11;
    joined.prediction = 12;
    assert(seeks(joined, 0) && asked_world == joined.client);  // whether a client has the collider isn't known: no word on it
    assert(!seeks(joined, C_COLLIDER | C_NPC_DIALOG));
    client_reads();
}
