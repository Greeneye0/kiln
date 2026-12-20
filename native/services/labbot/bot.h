// SPDX-License-Identifier: MIT
// kiln.labbot's portable part (no Windows, no game): what a bot player sends the dedicated server, how it appears in the
// session's published state, and its join and leave, step by step. labbot.cpp runs it on the game; tests/bot_test.cpp
// on a fake (tests/test-labbot-host.sh). Engine facts and RVAs: docs/re/labbot.md.
#ifndef KILN_LABBOT_BOT_H
#define KILN_LABBOT_BOT_H

#include <cstddef>
#include <array>
#include <cstdint>
#include <string>
#include <string_view>
#include <vector>

namespace labbot {

// ---------------------------------------------------------------------------------------------- wire ----------------
// FNV-1a 32: the game's hash over a whole character upload (Save2's chunk receive compares it).
uint32_t fnv1a32(const uint8_t* p, size_t n);

// The character upload of a new character: u8 compressed 0, u8 new character 1, u32 kCharacterBytes, the character
// creator's choices (u8, 9 x u32, u8; all 0: the defaults), u32 knowledge size 4, u32 knowledge count 0. A new character
// makes the server spawn the player from the game's own player template with those choices (the branch a character with
// no saved entity takes, which reads them from the section a saved entity fills otherwise: byte 1 = 0 makes the game
// deserialize the section as a saved entity), so the bot needs no character file.
constexpr size_t kCharacterBytes = 38;
std::vector<uint8_t> new_character_upload();
// One Save2 message on the player's save channel carrying `body` whole: u8 1, u32 hash, u32 total, u32 offset 0, u16
// length, the bytes. Empty when the body does not fit one chunk (65535 bytes).
std::vector<uint8_t> save_chunk(const std::vector<uint8_t>& body);
// The same upload as Save2 messages of at most `most` bytes each (1..65535), in order: each u8 1, u32 hash of the whole
// body, u32 total, u32 offset, u16 length, its bytes (docs/re/characters.md section 4: the receive reassembles them and
// checks the hash over the whole). A body of `most` bytes or less is the one message save_chunk makes. Empty for an
// empty body or `most` 0.
std::vector<std::vector<uint8_t>> save_chunks(const std::vector<uint8_t>& body, size_t most = 0xffff);
// u8 0, u8 4 (ack), u32 version: the client's acknowledgement of the server's save `version`.
std::vector<uint8_t> save_ack(uint32_t version);
// u8 0, u8 2: the client asks for its final save (it is leaving); the server's receive then ends the record's game.
std::vector<uint8_t> save_final_request();

// GameMessageLoginRequest as the server's reader fills it (0x140 bytes; offsets from sigdb, defaults = svn 1287369).
struct LoginLayout {
    uint32_t size = 0x140;
    uint32_t type = 0x0;             // u8 GameMessageLoginType: 0 Login, 1 SystemsReady, 2 GameplayReady, 3 Logout
    uint32_t name_len = 0x4;         // u32 length of `username`
    uint32_t name = 0x8;             // the bytes (no terminator needed)
    uint32_t name_max = 0x100;
    uint32_t character_present = 0x108;
    uint32_t character = 0x10c;      // 16 bytes CharacterId
    uint32_t toggle_present = 0x120; // inputToggleConfig: the server's receive requires it present
    uint32_t toggle = 0x128;
    uint32_t version_present = 0x130;  // buildVersion: left absent (the server then skips its version check)
    uint32_t new_present = 0x138;
    uint32_t is_new = 0x139;
};
// A Login message for `name` playing `character` (a new character when `is_new`). false: name too long or bad layout.
bool write_login(const LoginLayout& L, std::string_view name, const uint8_t character[16], bool is_new, uint8_t* out,
                 size_t cap);
// SystemsReady (1) and GameplayReady (2): only the type byte is read.
constexpr uint8_t kSystemsReady = 1, kGameplayReady = 2;

// ------------------------------------------------------------------------------------------ identity ----------------
// 1..32 bytes of [A-Za-z0-9 _-.], no leading or trailing space.
bool valid_name(std::string_view name, std::string* why);
// Stable per name: the same bot name is the same character (and account) on a world, so per-character data (pets,
// quests) carries over between joins. A version-5-shaped GUID from two FNV-1a 64 hashes; never an id the game made.
void derive_character(std::string_view name, uint8_t out[16]);
uint64_t derive_account(std::string_view name);
// Handles: the game's form (index | generation << 7 for machines, slot | generation << 6 for players), with a
// generation no session hands out early (real handles count up from 1).
constexpr uint32_t kGeneration = 0x55;
inline uint32_t machine_handle(uint32_t index) { return kGeneration << 7 | (index & 0x7f); }
inline uint32_t player_handle(uint32_t slot) { return kGeneration << 6 | (slot & 0x3f); }

// ------------------------------------------------------------------------------- the session snapshot ----------------
// One buffer of the session's published double buffer (what the GameServer reads its machines and players from).
struct SnapLayout {
    uint32_t size = 0x2668;
    uint32_t players = 0x178, player_stride = 0x150, player_count = 16;
    uint32_t machines = 0x1678, machine_stride = 0xf0, machine_count = 17;
    // a player entry
    uint32_t p_handle = 0x0, p_remote = 0x4, p_machine = 0x8, p_group = 0xc, p_account = 0x20;
    // a machine entry
    uint32_t m_handle = 0x0, m_remote = 0x4, m_players = 0xc0;  // m_players: {u32* data, u64 count, u64 capacity, ...}
    bool valid() const;
};
struct SnapEntry {
    uint32_t machine_index = 0, slot = 0;
    uint32_t machine = 0, player = 0;  // handles
    uint32_t group = 0;                // the user group id the GameServer looks its rights up by
    uint64_t account = 0;
};
enum class Put { Ok, NeedCapacity, Taken, Bad };
// Writes the bot's player and machine entries into `buf` (the back buffer, before it is published). NeedCapacity: the
// machine entry's player-handle array has no room; the caller grows it through the game's own reserve and calls again.
// Taken: the session itself uses that slot or machine now (a real connection): nothing written.
Put put_entries(uint8_t* buf, const SnapLayout& L, const SnapEntry& e);
// Whether `buf` (a published buffer) shows the bot: both entries, and the machine lists the player.
bool has_entries(const uint8_t* buf, const SnapLayout& L, const SnapEntry& e);
// After the bot left: removes its entries from `buf` (a back buffer, before it is published), each only while it still
// holds the bot's handle (a real connection's entry is never touched). The session copies the current buffer forward
// into the next, so without this a left bot stays listed until the session next copies its own state. true: something
// was removed.
bool clear_entries(uint8_t* buf, const SnapLayout& L, const SnapEntry& e);
// The real session's use of a slot / machine in `buf` (0: free there).
uint32_t player_in(const uint8_t* buf, const SnapLayout& L, uint32_t slot);
uint32_t machine_in(const uint8_t* buf, const SnapLayout& L, uint32_t index);

// Which entries each publish gets (labbot.cpp's publish hook, the session thread; list/unlist from the GameServer step).
// A live bot's entries go into every publish. A bot that left has its entries cleared from the next kClears publishes
// (the session copies the current buffer forward, and a buffer in flight may still hold them), whatever bot is listed
// in its place meanwhile: the clears run first, then the listed bots go in. Not thread-safe: the caller holds one lock.
class Publisher {
public:
    static constexpr uint32_t kBots = 4;      // KILN_LABBOT_MAX
    static constexpr uint8_t kClears = 8;
    static constexpr uint32_t kPending = 16;  // left bots' entries still being cleared
    // The game's buffer, under labbot.cpp's fault guard.
    struct Ops {
        virtual ~Ops() = default;
        virtual Put put(const SnapEntry& e) = 0;     // put_entries (Bad also for a fault)
        virtual bool grow(const SnapEntry& e) = 0;   // room for one handle in the machine's player array (ArrayReserve)
        virtual bool clear(const SnapEntry& e) = 0;  // clear_entries: true = something was removed
    };
    // The bot of `index` (0..kBots-1) is live: its entries go into every publish from now on.
    void list(uint32_t index, const SnapEntry& e);
    // The bot of `index` left (or never got in): its entries come out of the next kClears publishes.
    void unlist(uint32_t index);
    // Nothing to put or clear: the hook leaves the buffer alone.
    bool idle() const;
    // One publish into its back buffer: true when a bot was listed in it.
    bool apply(Ops& ops);
    uint64_t taken() const { return taken_; }    // publishes where the session itself held a bot's slot or machine
    uint64_t faults() const { return faults_; }

private:
    struct Listed {
        bool on = false;
        SnapEntry e;
    };
    struct Pending {
        SnapEntry e;
        uint8_t left = 0;
    };
    Listed listed_[kBots];
    Pending pending_[kPending];
    uint64_t taken_ = 0, faults_ = 0;
};

// ------------------------------------------------------------------------------------------- client input ----------------
// What the bot's client says in its input: PlayerInput, the component a client's input messages fill (ServerReceive's
// player channel 8 queues one per client tick, the GameServer's InputApply copies the step's into the component; no
// message ever arrives for a bot's slot, so nothing else writes a bot's PlayerInput). kiln.labbot writes the parts a
// script set after each GameServer receive until drive takes over all input writes in server Pre. The game's own
// programs read them as a client's: the camera is where an item's "Crosshair" spawn starts (a thrown bait: the
// SpawnEntityEvent's spawn transform, 0x40580: the camera position + its orientation x (0, 0, distance)), the readiness
// lets actor_is_ready_for_gameplay set IsReadyForGameplay (a use of an item refuses a player that is not ready).
struct InputLayout {
    uint32_t size = 0;                // the component's size (keen::ecs::PlayerInput)
    int64_t camera_position = -1;     // fromClient.camera.position: keen::WorldPosition, 3 x i64, 32.32 fixed metres
    int64_t camera_orientation = -1;  // fromClient.camera.orientation: keen::Quaternion, 4 x f32 (x y z w)
    int64_t camera_distance = -1;     // fromClient.camera.distance: f32, the camera's boom
    int64_t ready = -1;               // fromClientIsReadyForGameplay: bool
    int64_t stick = -1, digital = -1;
    std::array<uint64_t, 4> held{};  // Jump, Sprint, Sneak, Glider; actual bit positions are build-specific.
    bool valid() const;
    bool drive_valid() const;
};
struct ClientInput {
    bool camera = false;              // the camera parts are the bot's client's
    int64_t position[3] = {};
    float orientation[4] = {0, 0, 0, 1};
    float distance = 0;
    int ready = -1;                   // -1: never said; 0 or 1: what the bot's client says
    bool drive = false;
    float x = 0, y = 0;
    uint32_t buttons = 0;
    bool any() const { return camera || ready >= 0 || drive; }
};
// Writes the parts `in` sets into `pi`, a PlayerInput of `size` bytes; the rest of it stays as it is. false: nothing
// written (no input, a layout that is not valid, or a component smaller than the layout).
bool write_input(uint8_t* pi, size_t size, const InputLayout& L, const ClientInput& in);
// The game's reflection as kiln.types answers it (labbot.cpp; tests: a fake).
struct Fields {
    virtual ~Fields() = default;
    // The type's own field `name`: its offset, and its type's qualified name and size. false: no such type or field.
    virtual bool field(std::string_view type, std::string_view name, int64_t* offset, std::string* field_type,
                       uint32_t* field_size) = 0;
    virtual bool enum_value(std::string_view, std::string_view, int64_t*) { return false; }
    virtual uint32_t size_of(std::string_view type) = 0;  // 0: no such type
};
// PlayerInput's client parts by the game's reflection: fromClient (keen::ecs::ClientPlayerInputData) .camera
// (keen::ecs::ClientCamera) .position (keen::WorldPosition, 24 bytes), .orientation (keen::Quaternion, 16), .distance
// (4), and fromClientIsReadyForGameplay (1 byte). false with *why: a part is not there, or not of that type and size.
bool resolve_input(Fields& f, InputLayout* out, std::string* why);

// ------------------------------------------------------------------------------------------ machine indices ----------------
// The GameServer keeps a machine's sockets until another machine handle takes its index (SyncSockets 0x7bd3c0), and the
// session's sends to a bot are never acknowledged: what the server sent a bot stays queued on the sockets of its machine
// index. The next bot on that index (whatever its handles and name) gets its spawn message refused every frame (the
// GameServer's spawn send 0x7b6460 after the spawn position search), so its record stays in state 1 until the load limit
// (lab p1: 9,088 of 9,089 tries refused; a fresh index spawned at once, the same character too). kiln.labbot gives each bot
// a machine index no bot held before in this server session.
class SpentMachines {
public:
    void add(uint32_t index);
    bool has(uint32_t index) const;
    size_t size() const { return list_.size(); }

private:
    std::vector<uint32_t> list_;
};
// The highest index in [lowest, count) that is not busy and not spent (spent may be null); -1 when there is none. busy[i]:
// a real connection, a live bot or the published state holds it (real clients get the low ones from the session).
int pick_index(uint32_t count, uint32_t lowest, const std::vector<bool>& busy, const SpentMachines* spent);

// How the build's voxel store replicates to machines (labbot/StoreSync, the per-peer store serializer): per stored
// chunk it keeps one u64 per machine index, filled up to the machine's index. Server 26430253 grows that array; server
// 27054986 keeps it inline with room for 16 (SmallDynamicArray), so a machine with index 16 ends the server
// ("SmallDynamicArray is out of elements 16") as soon as any chunk is stored: the first Flame Altar's base terrain, a
// terrain edit (gu-altarcrash). sigdb: labbot/store.peer_slots (the inline room) or labbot/store.peers_capacity_at.
enum class StorePeers : uint8_t { Unknown, Growable, Fixed };
// The machine indices a bot may take: [1, the result). The session's own count when the array grows, at most the
// array's room when it is fixed, 0 when the build's shape is unknown (no index is known safe: kiln.labbot stays off).
uint32_t machine_limit(uint32_t machine_count, StorePeers shape, uint32_t slots);

// ---------------------------------------------------------------------------------- join and leave ----------------
enum class Phase : uint32_t {
    Free = 0,
    Connecting = 1,  // in the session's published state; waiting until the GameServer can see it, then the login
    LoggingIn = 2,   // the login made the record; the character upload goes in
    Loading = 3,     // the record searches a spawn position; then SystemsReady and GameplayReady
    Spawning = 4,    // the record is in game; the GameServer spawns the player entity
    InGame = 5,
    Leaving = 6,     // the final save was asked for; the GameServer removes the entity, then the record
    Left = 7,
    Failed = 8,
};
const char* phase_name(Phase p);

// The game's player record states (record +0x0A).
enum : uint8_t { kRecFree = 0, kRecLoading = 1, kRecLoaded = 2, kRecInGame = 3, kRecRemovingEntity = 4, kRecRemoving = 5, kRecFailed = 6 };
// Save2's per-player states (+0x0C): 1 waits for the client's upload, 2 idle, 3 sending, 4 waits for an ack, 5 final ack.
enum : uint8_t { kSaveWaitUpload = 1, kSaveIdle = 2, kSaveSending = 3, kSaveWaitAck = 4, kSaveFinalAcked = 5, kSaveCancelled = 6 };

struct RecordView {
    bool readable = false;
    uint32_t handle = 0, peer = 0, entity = 0;
    uint8_t state = 0, permissions = 0;
};
struct SaveView {
    bool readable = false;
    uint32_t handle = 0, version = 0;
    uint32_t generation = 0;  // read only for qualified keeping bots
    bool generation_read = false;
    uint8_t state = 0, status = 0, has_entity = 0;
    uint64_t upload_capacity = 0;  // bytes Save2's upload buffer holds (0: not known); a bigger upload is refused
};
// A copy of the character save the server is sending the bot (Save2 state 4), as its client would upload it again: a
// saved character (u8 0 not compressed, u8 0 not new, the entity, the knowledge; labbot.cpp converts it with server
// characters' own Snapshot, native/services/characters/server_wire.h). Copies only, never a game pointer.
struct SaveCopy {
    bool ok = false;
    uint32_t version = 0;        // the save's version (Save2 +0x104, what the bot acknowledges)
    uint32_t generation = 0;     // the slot's save generation at the copy
    bool final = false;          // the server marked it the final save (a logout)
    uint32_t entity_bytes = 0;   // the saved character's entity, uncompressed, with its S2BH header
    uint32_t knowledge = 0;      // knowledge pairs
    std::vector<uint8_t> upload; // the upload body
    std::string why;             // !ok: why there is no copy
};

// What a bot needs of the game: labbot.cpp implements it on the GameServer (inside its receive step, server thread);
// tests on a fake. Calls that run game code return false when the call faulted.
struct Bot;
struct Engine {
    virtual ~Engine() = default;
    virtual bool in_snapshot(const SnapEntry& e) = 0;
    virtual bool add_player(uint32_t machine, const uint8_t* login) = 0;
    virtual RecordView record(uint32_t slot) = 0;
    virtual SaveView save(uint32_t slot, bool read_generation = false) = 0;
    // The game's save-channel receive for `player`. *final_requested: the message asked for the final save.
    virtual bool save_receive(uint32_t player, const std::vector<uint8_t>& message, bool* final_requested) = 0;
    virtual bool machine_login(uint32_t machine, uint8_t type) = 0;
    // What the game's receive does after a final request of an in-game record: record state 4, and a world save.
    virtual bool end_game(uint32_t slot) = 0;
    // A copy of the save `player`'s Save2 slot is sending (KILN_LABBOT_JOIN_KEEP_SAVES only; called just before the
    // bot acknowledges it). Not ok with why when this build cannot copy one.
    virtual SaveCopy save_copy(const Bot&) {
        SaveCopy c;
        c.why = "this engine copies no saves";
        return c;
    }
};

// Milliseconds each phase may take before the bot gives up (Bot::step's `now` is a millisecond clock: the GameServer's
// receive step runs hundreds of times a second, so a count of steps is no measure of time; lab p1).
struct Limits {
    uint64_t connect = 10000;  // the session publishes within a frame or two, SyncSockets makes the sockets in the next
    uint64_t login = 10000;
    uint64_t load = 60000;     // the spawn position search streams the world around the spawn point
    uint64_t spawn = 60000;
    uint64_t leave = 20000;    // the final save waits up to 5 s for an ack, the record's removal a few frames
};

struct Bot {
    // the request
    std::string name;
    uint8_t character[16] = {};
    uint64_t account = 0;
    bool new_character = true;
    SnapEntry entry;  // slot, machine, handles, group
    // progress
    Phase phase = Phase::Free;
    std::string reason;            // Failed / Left: why; otherwise the last notable event
    uint64_t phase_since = 0;      // `now` the phase began
    uint64_t joined = 0, in_game = 0;  // `now` of the first step and of the entity's appearance
    uint32_t entity = 0;
    uint8_t record_state = 0, permissions = 0;
    bool upload_sent = false, ready_sent = false, final_sent = false;
    bool leave_requested = false, drop = false;
    bool logged_in = false;        // the game's AddPlayer made the bot's record: the game knows its character now
    uint32_t acked = 0;            // newest save version acknowledged
    uint32_t saves_acked = 0;
    // A saved rejoin (KILN_LABBOT_JOIN_KEEP_SAVES / SAVED_CHARACTER). With keep false, nothing below is used and the bot
    // is the new character it always was.
    bool keep = false;               // copy each save before acknowledging it
    std::vector<uint8_t> upload;     // the character upload; empty: a new character's (new_character_upload)
    uint32_t upload_version = 0;     // the kept save `upload` is (0: none)
    SaveCopy kept;                   // the newest save copied and acknowledged (kept.ok)
    SaveView logout_start;           // publication at the final request, even if earlier copies failed
    bool final_acked = false;        // the game took the acknowledgement of a final save (Save2 state 5)
    bool logged_out = false;        // the game freed the record after the requested logout
    bool final_confirmed = false;    // ... and kept is that final save
    std::string keep_why;            // the last save that could not be copied: why

    // Whether the published state must list this bot now (the session thread asks).
    bool injected() const { return phase >= Phase::Connecting && phase <= Phase::Leaving; }
    // One server frame. `now` = a millisecond clock (Limits are in milliseconds); it never goes back.
    void step(Engine& g, uint64_t now, const LoginLayout& L, const Limits& lim = {});
    // Ends the bot's game: a clean logout (final save, the game removes it), or `drop` = as a lost connection (the
    // published state stops listing it and the game resets the record). Before the bot is in game: always a drop.
    void leave(bool drop_now);

private:
    void go(Phase p, uint64_t now, std::string why = {});
    void fail(uint64_t now, std::string why) { go(Phase::Failed, now, std::move(why)); }
    void ack_saves(Engine& g);
};

// ------------------------------------------------------------------------------------- kept saves (lab only) ----------
// What a client's character file is between its sessions, for bots that ask (KILN_LABBOT_JOIN_KEEP_SAVES): per
// character (the derived CharacterId and account), the final save its last keeping join had confirmed. In memory only,
// in this server process; clear() when the world stops. Not thread-safe: the caller holds labbot.cpp's lock.
enum class Kept : uint8_t {
    Ok = 0,
    Missing,     // no keeping join of this character in this server session
    Incomplete,  // its last keeping join ended without a confirmed final save (a drop, a logout that did not finish, a
                 // failure), or a join of it is still live
    Stale,       // a join that kept nothing (a new character) played this character after its last kept save
    Refused,     // its final save was confirmed but could not be copied (the reason says why)
};
const char* kept_name(Kept k);

class KeptSaves {
public:
    // A join of `character` starts (any join: a new character too). A keeping join holds the character as live until it
    // ends; a join that keeps nothing makes an earlier kept save stale (that character played on without it). A
    // character never kept stays unknown (Missing).
    void joined(uint64_t owner, const uint8_t character[16], uint64_t account, bool keeps);
    // The join of `b` ended (Left or Failed): its confirmed final save is kept for the next saved join, else the reason
    // the character has none. Only a keeping join that holds the character changes it.
    void ended(uint64_t owner, const Bot& b);
    void retire(uint64_t owner);
    // What a saved join of `character` uploads: Ok with *upload and *version, else why not (*why).
    Kept find(uint64_t owner, const uint8_t character[16], uint64_t account, std::vector<uint8_t>* upload, uint32_t* version,
              std::string* why) const;
    void clear() { list_.clear(); }
    size_t size() const { return list_.size(); }

private:
    struct Entry {
        uint8_t character[16] = {};
        uint64_t account = 0;
        uint64_t owner = 0;
        Kept state = Kept::Missing;
        bool live = false;
        uint32_t version = 0;
        std::vector<uint8_t> upload;
        std::string why;
    };
    Entry* at(const uint8_t character[16], uint64_t account);
    const Entry* at(const uint8_t character[16], uint64_t account) const;
    std::vector<Entry> list_;
};

}  // namespace labbot

#endif
