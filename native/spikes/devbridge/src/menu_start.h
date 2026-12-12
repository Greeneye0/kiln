// SPDX-License-Identifier: MIT
#pragma once
// Starting a LOCAL save offline from the main menu without clicks (the bridge's load_world), the way the menu's own
// "Play -> Start a Session -> Start... -> Offline: Start" does it: commands posted to the pregame command queue from inside
// the UI frame. The state machine and its safety rules are EMF's core/menu_start (MIT, EMF contributors) without join and
// without local_only. Nothing here touches the game: every game access (memory reads, the four command posters, "does a
// world run") comes in through Deps, and every per-build number through MenuLayout, so the host tests run it against a fake
// game. Which build has which layout, and the code that fills Deps from the real game, are not part of this file.
//
// The bridge thread only stores a request; every post happens in on_ui_frame. While a load started here runs, and only then,
// guard() (the post-hook of the game's "character selected?" check) refuses a Steam character or world, a local slot
// other than the requested one and, when asked, a character with another name: the game then logs "No Character selected"
// and stays in the menu.
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <functional>
#include <mutex>
#include <optional>
#include <string>

namespace kiln::devbridge {

// Protocol facts of the game's save and menu objects that are not per build.
constexpr uint8_t kRecordExists = 2, kRecordLoaded = 3, kRecordChanged = 4;  // record states that count as a save (never 5, 6, 7)
constexpr uint8_t kStorageLocal = 0, kStorageSteam = 1;  // a slot id's high byte
constexpr uint32_t kSlotStorageByte = 1;                  // a slot id is a u16: low byte index + 1, the byte after it the storage
constexpr uint32_t kWorldSlots = 10;                      // world slots per storage
constexpr uint32_t kCharacterSlots = 16;                  // character slots per storage
constexpr uint8_t kMainMenuState = 2;                     // the pregame state handler's state id of the main menu
constexpr uint8_t kNoCharacterSelected = 0x1F;            // the "character selected?" check's error: back to the menu
constexpr uint8_t kWorldListLoaded = 3;                   // the world list's state once it is loaded
constexpr uint32_t kModeLobby = 0;                        // the game app's session mode of the main menu

// Where one build's game keeps what load_world reads: offsets in bytes inside the game's objects. A field of 0 means "not
// known", and MenuStart refuses to run with one.
struct MenuLayout {
    // Pregame
    uint32_t pregame_game_app = 0;  // Pregame -> gameApp*
    uint32_t pregame_save2 = 0;     // Pregame -> save2*
    // the UI's pregame command queue: ui + ui_data -> UiData*; *(UiData + ui_command_queue) -> queue; queue + queue_count: u32
    uint32_t ui_data = 0;
    uint32_t ui_command_queue = 0;
    uint32_t queue_count = 0;
    // game app
    uint32_t mode = 0;          // u32 (0 Lobby)
    uint32_t session_name = 0;  // {char* data; u64 length}: the world's name once the game took the world
    uint32_t play_slot = 0;     // u16 slot id of the save to load
    uint32_t play_slot_set = 0;  // u8
    uint32_t adventure = 0;     // u8: an adventure instead of a save (the game clears it when it takes a world); must be 0
    // save2: world list and records (record = save2 + records + storage * storage_stride + index * record_size)
    uint32_t world_list_job = 0;   // u8: 1 = the list job is busy
    uint32_t world_list_state = 0;  // u8: kWorldListLoaded when loaded
    uint32_t world_records = 0;
    uint32_t world_storage_stride = 0;
    uint32_t world_record_size = 0;
    uint32_t world_record_name = 0;  // {char* data; u64 length} inside a record
    // save2: character list and records
    uint32_t character_list_job = 0;  // u8: 1 = the list job is busy
    uint32_t character_records = 0;
    uint32_t character_storage_stride = 0;
    uint32_t character_record_size = 0;
    uint32_t character_record_name = 0;
    // save2: the selection (the slot id u16 and the byte after it, nonzero when a selection is made)
    uint32_t selected_world = 0;
    uint32_t selected_world_valid = 0;
    uint32_t selected_character = 0;
    uint32_t selected_character_valid = 0;

    // Every field is set.
    bool complete() const;
};

// A slot id: low byte = index + 1, high byte = storage (0 Local, 1 Steam).
constexpr uint16_t local_slot_id(uint32_t one_based) { return static_cast<uint16_t>(one_based & 0xFF); }

struct LoadWorldRequest {
    uint32_t world = 1;       // LOCAL world slot, 1-based (1..kWorldSlots)
    uint32_t character = 1;   // LOCAL character slot, 1-based (1..kCharacterSlots)
    std::string expect_name;  // "" = any; else the character must have this name
    uint32_t timeout_ms = 180000;
    bool test_refuse = false;  // dev check of the refusal path: the guard refuses even the LOCAL pair
};

// The character the game has selected, as the menu's character screen and load_world set it: "local" or "steam" with its
// 1-based slot and its record's name, or "unknown" (nothing selected, a value the layout does not know, unreadable memory).
struct CharacterSelection {
    std::string storage = "unknown";  // local | steam | unknown
    std::optional<uint32_t> slot;     // 1-based, in that storage's table
    std::optional<std::string> name;  // the character record's name
};

struct LoadWorldResult {
    bool ok = false;
    std::string code;  // when not ok: "unavailable", "refused", "timeout", "busy", "bad_request"
    std::string error;
    uint32_t world = 0, character = 0;
    std::string world_name, character_name;
    uint64_t ms = 0;  // from the request until the world ran
};

class MenuStart {
public:
    using Done = std::function<void(const LoadWorldResult&)>;
    enum class Post { Queued, Full, Refused, Fault };  // a fault inside a poster can leave a command queued
    struct Deps {
        std::function<bool(uintptr_t address, void* out, size_t n)> read;  // game memory, fault-guarded
        // the game's command posters (the UI context first). Only a full queue can be retried.
        std::function<Post(void* ui, uint16_t slot)> select_character;
        std::function<Post(void* ui, uint16_t slot)> select_world;
        std::function<Post(void* ui, uint8_t area)> session_area;
        std::function<Post(void* ui)> start;
        // the started world is ready: a world this game hosts steps and the local player is in it
        std::function<bool()> world_ready;
        std::function<bool()> any_world_running;  // any world steps (hosted or someone else's)
        std::function<uint64_t()> now_ms;         // default: a monotonic clock
        std::function<void(const std::string&)> log;
        MenuLayout layout;
    };
    static constexpr uint64_t kSelectMs = 5000;  // frame B: the selection must show within this
    // A request that ends (a timeout) after the start was posted leaves the guard on until the game is back in the main
    // menu or the world runs, at the latest this long after the start.
    static constexpr uint64_t kGuardLingerMs = 60000;

    explicit MenuStart(Deps deps);

    // Any thread (the bridge): checks the numbers and stores the request for the UI frame. False with a result (code,
    // error) when refused at once. Otherwise done comes once from the UI frame or poll(), unless the pipe stops.
    bool request(const LoadWorldRequest& r, Done done, LoadWorldResult* refused);
    // The main-menu state's calls (the pregame state handler with state kMainMenuState, before the game's handler runs):
    // phase 0 enter, 1 a command, 2 exit.
    void on_menu_state(void* pregame, uint8_t phase);
    // The pregame state handler with another state (Start Play, ...): the main menu is not active.
    void on_other_state(void* pregame, uint8_t state, uint8_t phase);
    // The UI frame hook (the UI context is valid now): the only place commands are posted.
    void on_ui_frame(void* ui);
    // Any thread: ends a request whose time is up even when no UI frame runs.
    void poll();
    // The pipe closed. Stop accepting and posting commands, preserving the guard on an outstanding Start.
    void stop();
    bool stopped() const { return stopped_.load(); }
    // The "character selected?" check's post-hook: while a load started here runs (and only then) a Steam character or
    // world, a different local slot, or a character with another name than expected, becomes the
    // error kNoCharacterSelected. True when it forced the error.
    bool guard(uint8_t* result, uintptr_t save2);
    // The pregame state handler's command (phase 1): logs the state and the command's number (never its bytes: they can
    // hold a password), so the command a menu button posts can be read off the log. Nothing for a null command.
    void note_command(uint8_t state, const void* cmd) const;

    bool armed() const { return armed_.load(); }
    void log_line(const std::string& s) const { deps_.log(s); }
    bool busy() const;
    bool menu_active() const { return menu_active_.load(); }
    uintptr_t game_app() const;
    // The session's world name once the game has seen the menu; nothing before or when unreadable.
    std::optional<std::string> session_world_name() const;
    // The pregame state handler's thread, before the game's handler runs (the thread that changes the selection, and the
    // pregame is alive then): reads the selected character from the pregame's save2 and keeps it. A world never calls
    // this, so while it runs the character Start Play took stays. A null pregame keeps what was seen.
    void note_character(void* pregame);
    // The character last noted ("unknown" before the first note). Any thread.
    CharacterSelection character() const;

private:
    enum class Step { Idle, Waiting, Selected, Started };
    struct Pending {
        Done done;
        LoadWorldResult result;
    };
    std::optional<std::string> read_name(uintptr_t field) const;  // {char*, u64} at field
    bool read_u8(uintptr_t a, uint8_t* v) const;
    bool read_u16(uintptr_t a, uint16_t* v) const;
    bool read_u32(uintptr_t a, uint32_t* v) const;
    bool read_ptr(uintptr_t a, uintptr_t* v) const;
    // commands waiting in the UI's pregame command queue (SIZE_MAX: unreadable)
    size_t queued_commands(void* ui) const;
    void note_app(void* pregame);  // keeps the game app from a pregame call
    // with lock_ held: ends the request (done is called by the caller after the lock is released). After the start was
    // posted, a failure leaves the guard on (lingering) until the game is back in the menu or the world runs.
    Pending finish_locked(bool ok, const char* code, const std::string& error);
    void disarm_locked(const std::string& why);
    // with lock_ held, no request: a lingering guard turns off when the world runs or its time is up
    void linger_check_locked(uint64_t now);
    void deliver(Pending p);
    // with lock_ held, Step::Waiting: checks the menu and the slots; posts frame A. Returns a finished request, if any.
    std::optional<Pending> frame_a_locked(void* ui, uint64_t now);
    std::optional<Pending> frame_b_locked(void* ui, uint64_t now);

    Deps deps_;
    mutable std::mutex lock_;
    Step step_ = Step::Idle;
    LoadWorldRequest req_;
    Done done_;
    uint64_t requested_ms_ = 0, deadline_ms_ = 0, selected_ms_ = 0;
    bool start_posted_ = false;
    bool left_menu_ = false;  // the main menu was left (its exit, or another state entered) since selection
    uint64_t start_posted_ms_ = 0;
    bool lingering_ = false;  // no request, but the guard stays on (a request ended after its start was posted)
    uint64_t linger_until_ms_ = 0;
    std::string waiting_for_;  // what the request still waits for (named in a timeout)
    std::string world_name_, character_name_;
    uintptr_t pregame_ = 0;  // the main menu's Pregame; forgotten when Start Play begins (it is freed after)
    std::atomic<uintptr_t> app_{0};      // the game app (lives for the process)
    std::atomic<bool> menu_active_{false};
    std::atomic<bool> armed_{false};
    std::atomic<bool> stopped_{false};
    bool guard_fired_ = false;
    mutable std::mutex character_lock_;
    CharacterSelection character_;  // the last note_character (under character_lock_)
};

}  // namespace kiln::devbridge
