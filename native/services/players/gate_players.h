// SPDX-License-Identifier: MIT
// gate: binder playerState (the Gate's character-keyed instance kind; its game access is kiln.progression's, kiln.knowledge's
// and kiln.rules' own code)
//
// The Gate's playerState binder inside kiln-players.dll (DESIGN 2.2-2.3, lane G8; schema/registry/playerState.json): one
// character's live values while it plays, keyed by its character (G1b: a, b = the CharacterId GUID's two little-endian
// halves; a build without character ids: the account and 0).
//  - progression: level, experience (writes are kiln.progression requests: PENDING, then complete() when the game's
//    step ran them), experienceNeeded, skillPoints, skillPointsTotal (read-only), nodes (a list: unlock / lock through
//    the game's skill functions, each owner's own unlocks are its layer, put back at its removal);
//  - knowledge (a list: grant / revoke through kiln.knowledge, layered per owner like nodes);
//  - rules.* (Kiln's per-player rules: kiln.rules get / set_by, applied at once);
//  - health and attributes.* are the character's creature values: playerState claims creatureState's keys that are a
//    character's entity (kiln.internal.gate register_claim), so both refs are this one character cell (one stack, the
//    persistent identity), applied through kiln.combat to whatever entity the character plays now (a rejoin re-targets);
//  - actions addExperience, giveSkillPoints, respec, unlock, lock, grantKnowledge, revokeKnowledge (G10's Table).
// Old APIs (kiln.progression submit, kiln.knowledge grant / revoke, kiln.rules set) keep their immediate behaviour and tell
// the Gate (coordinator rule 11-28): value setters note() ONCE under the caller's owner, actions Table::noted().
//
// The binder's game access goes through a Backend (production: gate_players_live.cpp; host tests: fakes), so the policy
// here runs on the host against the real Gate core (tests/gate_players_test.cpp).
#pragma once
#include <cstdint>
#include <set>
#include <string>
#include <string_view>
#include <vector>

#include "kiln_api.h"
#include "kiln_progression.h"
#include "services/kiln_rules.h"
#include "../rules/kiln_rules_internal.h"
#include "../quests/kiln_knowledge.h"
#include "../../core/src/gate_internal.h"
#include "../../core/src/gate_actions.h"

namespace kiln::gate_players {

// ---- keys (pure; any thread) ----
// The text inside playerState[...] (after "c:"):
//   "<account hex>.<character GUID, 32 hex as .NET's Guid N>"  (Kiln.Saves' CharacterKey.Text, what G1b saves)
//   "<account hex>.account"                                       (an account-only key: a = account, b = 0)
//   "<a hex>.<b decimal>"                                         (Kiln.Gate's GateKey.Character(a, b): the key words)
struct CharKey {
    uint64_t a = 0, b = 0;   // the key words
    uint64_t account = 0;    // the account the text named (0: not named)
};
bool parse_char(std::string_view text, CharKey* out);
// The GUID's two key words (its 16 bytes as two little-endian u64, .NET's byte order) and back.
void words_of(const uint8_t id[16], uint64_t* a, uint64_t* b);
void id_of(uint64_t a, uint64_t b, uint8_t id[16]);
// .NET Guid.ToString("N") of the 16 bytes (lower case)
std::string guid_n(const uint8_t id[16]);
// "c:<account hex16>.<guid N>" (b != 0) or "c:<account hex16>.account" (b == 0: a is the account)
std::string format_char(uint64_t a, uint64_t b, uint64_t account);
// True when a kiln.characters snapshot entry matches a live KilnPlayer session.
inline bool char_matches_player(uint32_t info_flags, uint32_t info_handle, const uint8_t info_id[16],
                                uint32_t player_handle) {
    if (!info_id) return false;
    bool zero = true;
    for (int i = 0; i < 16; ++i)
        if (info_id[i]) {
            zero = false;
            break;
        }
    if (zero) return false;
    constexpr uint32_t kCharLive = 0x01u, kCharSimulated = 0x02u;
    if (!(info_flags & (kCharLive | kCharSimulated))) return false;
    return (info_flags & kCharSimulated) != 0 || (player_handle != 0 && info_handle == player_handle);
}

// ---- list ops (pure) ----
// A list field's write: a JSON array (the list it must be: add what is missing, remove what is not in it), or an object
// {"add": [ids]} / {"remove": [ids]} (both may be given). ids are whole numbers 1..2^32-1. false: malformed (why).
// add / remove: what differs from `now`, and what the write says of an id in `open` whatever `now` holds (another change of it is
// on its way, or other mods' lists hold it too).
bool list_op(std::string_view json, const std::vector<uint32_t>& now, const std::set<uint32_t>& open, std::vector<uint32_t>* add,
             std::vector<uint32_t>* remove, std::string* why);

// ---- the game, as the binder sees it ----
// kiln.knowledge's answer to one request of the binder's (KilnKnowledgeResult)
struct KnowledgeAnswer {
    bool applied = false;            // its status was KILN_OK
    uint32_t before = 0, after = 0;  // the entry's value before and after the apply (both 0 when a grant was only queued)
    std::string why;                 // refused: why; applied: its note, "" when the value changed as asked
};
struct LiveChar {
    uint64_t a = 0, b = 0;
    KilnEntity entity = 0;
    uint64_t place = 0;
    uint32_t handle = 0;
};
struct Backend {
    void* user = nullptr;
    // the player entity a character key plays now (0: not in game). Any thread
    KilnEntity (*entity_of)(void* user, uint64_t a, uint64_t b) = nullptr;
    // a player entity's key words and account (false: no character known for it). Any thread
    bool (*key_of)(void* user, KilnEntity e, uint64_t* a, uint64_t* b, uint64_t* account) = nullptr;
    // tick thread
    KilnResult (*progression)(void* user, KilnEntity e, KilnProgression* out) = nullptr;
    KilnResult (*nodes)(void* user, KilnEntity e, std::vector<KilnSkillNodeState>* out) = nullptr;
    // a kiln.progression request of the binder's own (no front-end note); rq.callback / rq.user are the binder's
    KilnResult (*submit)(void* user, const KilnProgressionRequest& rq, uint64_t* id) = nullptr;
    KilnResult (*knowledge)(void* user, KilnEntity e, std::vector<uint32_t>* ids) = nullptr;
    // one knowledge entry: its value and type (KILN_KNOW_BOOL / COUNTER / FLAGS; NOT_FOUND: a player has no such entry)
    KilnResult (*knowledge_get)(void* user, KilnEntity e, uint32_t id, uint32_t* value, uint32_t* type) = nullptr;
    // the character's record arrived: its nodes and knowledge are its own now, no longer what a joining character starts with
    // (none: always)
    bool (*loaded)(void* user, KilnEntity e) = nullptr;
    // on: knowledge_done below is told the game's own grants too (owner 0), until it is off. false: this build cannot (a removed
    // mod's knowledge list then stays, with that reason: what the character earned cannot be told from what the mod gave)
    bool (*knowledge_tell)(void* user, bool on) = nullptr;
    // a kiln.knowledge request (op: KILN_KNOW_OP_*) for one knowledge id under the binder's owner; *request: to poll. value is
    // kiln.knowledge's own as it is (grant: a Counter's amount, a Flags entry's flag, ignored for a Bool; revoke: a flag, or
    // KILN_KNOW_ALL for the whole entry, which the binder's revokes ask; set: the exact value, what a put-back asks)
    KilnResult (*knowledge_change)(void* user, KilnEntity e, uint32_t id, uint32_t op, uint32_t value, uint64_t* request) = nullptr;
    // a knowledge request's answer; false: still waiting. Every request the binder made is answered once
    // (the live backend keeps kiln.knowledge's callback answers by request: its result() ring holds the last 256 only)
    bool (*knowledge_done)(void* user, uint64_t request, KnowledgeAnswer* out) = nullptr;
    KilnResult (*rules_get)(void* user, KilnEntity e, KilnRulesPlayer* out) = nullptr;
    KilnResult (*rules_set)(void* user, KilnEntity e, const KilnRulesPlayer& r) = nullptr;
    // kiln.internal.rules v1: one-truth layered store shared with Kiln.Rules and kiln.rules native mods (when wired,
    // used in place of rules_get / rules_set so Gate rules compose with Rules.Apply, rules.json and native set_by).
    KilnResult (*rules_effective)(void* user, KilnEntity e, KilnRulesPlayer* out) = nullptr;
    KilnResult (*rules_below_gate)(void* user, KilnEntity e, KilnRulesPlayer* out) = nullptr;
    KilnResult (*rules_set_gate_field)(void* user, KilnEntity e, uint32_t field, uint32_t present, uint32_t from_hold,
                                       double value, double saved_below, uint32_t owner_handle, double* out_after,
                                       uint32_t* out_status) = nullptr;
    KilnResult (*rules_set_gate_layer)(void* user, KilnEntity e, const KilnRulesGateLayer* layer) = nullptr;
    KilnResult (*rules_get_gate_layer)(void* user, KilnEntity e, KilnRulesGateLayer* out) = nullptr;
    // Optional fast-path hooks for sync_char_rules(): lock-free external_revision + single-pass live roster snapshot
    // + current player connection handle (KilnPlayer::handle) for Gate layer ownership tagging.
    uint64_t (*rules_external_rev)(void* user) = nullptr;
    size_t (*live_chars)(void* user, LiveChar* out, size_t cap) = nullptr;
    uint32_t (*handle_of)(void* user, KilnEntity e) = nullptr;
    // the character's creature values on its entity now (kiln.combat's own unjournaled get / set; attr: KILN_ATTR_*)
    KilnResult (*combat_get)(void* user, KilnEntity e, uint32_t attr, int32_t* out) = nullptr;
    KilnResult (*combat_set)(void* user, KilnEntity e, uint32_t attr, int32_t value) = nullptr;
    // kiln.world's generation of an entity now (what a creatureState key's b names; false: not known). Any thread. A claimed
    // creatureState key with a generation is the character's only while it names the entity alive now (none: not claimed)
    bool (*generation)(void* user, KilnEntity e, uint32_t* out) = nullptr;
    // the Kiln identity stamp of the player session on entity e now (../../core/src/entity_stamp.h player(): Kiln.Players'
    // StampOf, what GateKey.Of(EntityRef) of a player sends in b); false: no player in game there. Any thread. A claimed
    // creatureState key with a stamp is the character's only while that session plays the entity (none: not claimed)
    bool (*session_stamp)(void* user, KilnEntity e, uint64_t* out) = nullptr;
    // the world step (results and notes carry it)
    uint64_t (*step)(void* user) = nullptr;
};

// Registers playerState (register_kind, the actions table, the aliases). service: kiln-players' own owner (its writes
// through the old APIs below are not noted again). false: the Gate is not here or refused the kind (logged by the caller).
bool start(const KilnGateInternalApi* gate, const KilnGateActionsInternalApi* actions, KilnOwner service, const Backend& b,
           std::string* why);
void stop();
bool started();
// tick thread, every server-world Pre (before player join/leave events are delivered): detaches departing characters'
// Gate rules and projects incoming characters' Gate rules onto their entities.
void sync_rules();
// tick thread, every server-world Pre (after kiln.progression's): completes the binder's requests that finished, asks the list
// changes that waited, and puts back what is left of removed mods' lists
void pump();
// the server world's session ended (after kiln.progression's session_end): what the game did is answered, every other ticket is
// DROPPED (a removed mod's list on its way back too), the lists' changes are forgotten
void session_end();

// ---- front-ends (old APIs, not the binder's own calls): tell the Gate ----
// A kiln.progression request of `owner` the game finished (finish(), tick thread): SET_LEVEL / SET_EXPERIENCE note() the
// value under the owner (ONCE, revertible); ADD_EXPERIENCE, GIVE_POINTS, UNLOCK, LOCK and RESPEC are actions: noted().
// applied: the step its program made the change in (the result comes two steps later)
void progression_done(KilnOwner owner, const KilnProgressionRequest& rq, const KilnProgressionResult& r, uint64_t applied);
// Another owner's respec answered after its character left (session: kiln.progression's session_of then; applied: the step its
// program made it in): the character's skill tree was reset all the same
void respec_left(uint64_t session, uint64_t applied);
// kiln.knowledge's change of `owner` (op: KILN_KNOW_OP_*), in the order the game made them, the binder's own answers included: a
// grant or revoke is an action: noted(). Any change, also the game's own grant (owner 0), is the character's own: no removed
// mod's list takes it back
void knowledge_done(KilnOwner owner, KilnEntity e, uint32_t id, uint32_t value, uint32_t op, bool ok, std::string_view why);
// tick thread: the nodes of the player on e are not what they were (its points or node count changed): they are read again
void nodes_changed(KilnEntity e);
// kiln.rules' set of `owner` (or kiln.rules' own owner for the unowned set): each changed rule note()d ONCE
void rules_set(KilnOwner owner, KilnEntity e, const KilnRulesPlayer& before, const KilnRulesPlayer& after);

// for tests: the handle of field `name` (0: none)
uint32_t field(std::string_view name);
// for tests: the character's active Gate ONCE rule mask (bit i = KILN_RULES_FIELD_*)
uint32_t rules_once_mask(uint64_t a, uint64_t b);

}  // namespace kiln::gate_players
