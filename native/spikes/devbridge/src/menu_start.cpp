// SPDX-License-Identifier: MIT
// The load_world state machine, from EMF's core/menu_start.cpp (MIT, EMF contributors) without join and local_only, with the
// per-build offsets in MenuLayout. See menu_start.h.
#include "menu_start.h"

#include <chrono>
#include <cstdio>

namespace kiln::devbridge {

namespace {

std::string slot_text(uint16_t slot) {
    char b[16];
    std::snprintf(b, sizeof b, "0x%04x", slot);
    return b;
}

bool record_exists(uint8_t state) { return state == kRecordExists || state == kRecordLoaded || state == kRecordChanged; }

uint64_t steady_ms() {
    return static_cast<uint64_t>(
        std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now().time_since_epoch()).count());
}

constexpr uint64_t kNameMax = 256;  // a record name longer than this is not a name

}  // namespace

bool MenuLayout::complete() const {
    return pregame_game_app && pregame_save2 && ui_data && ui_command_queue && queue_count && mode && session_name &&
           play_slot && play_slot_set && adventure && world_list_job && world_list_state && world_records && world_storage_stride &&
           world_record_size && world_record_name && character_list_job && character_records && character_storage_stride &&
           character_record_size && character_record_name && selected_world && selected_world_valid && selected_character &&
           selected_character_valid;
}

MenuStart::MenuStart(Deps deps) : deps_(std::move(deps)) {
    if (!deps_.now_ms) deps_.now_ms = steady_ms;
    if (!deps_.log) deps_.log = [](const std::string&) {};
}

bool MenuStart::read_u8(uintptr_t a, uint8_t* v) const { return a && deps_.read && deps_.read(a, v, 1); }
bool MenuStart::read_u16(uintptr_t a, uint16_t* v) const { return a && deps_.read && deps_.read(a, v, 2); }
bool MenuStart::read_u32(uintptr_t a, uint32_t* v) const { return a && deps_.read && deps_.read(a, v, 4); }
bool MenuStart::read_ptr(uintptr_t a, uintptr_t* v) const { return a && deps_.read && deps_.read(a, v, 8); }

std::optional<std::string> MenuStart::read_name(uintptr_t field) const {
    uintptr_t data = 0;
    uint64_t len = 0;
    if (!read_ptr(field, &data) || !deps_.read(field + 8, &len, 8) || !data || len == 0 || len > kNameMax) return std::nullopt;
    std::string s(static_cast<size_t>(len), '\0');
    if (!deps_.read(data, s.data(), s.size())) return std::nullopt;
    for (char c : s)
        if (c == '\0') return std::nullopt;  // not a name: the layout is not what the code expects
    return s;
}

size_t MenuStart::queued_commands(void* ui) const {
    uintptr_t data = 0, queue = 0;
    uint32_t count = 0;
    if (!read_ptr(reinterpret_cast<uintptr_t>(ui) + deps_.layout.ui_data, &data) ||
        !read_ptr(data + deps_.layout.ui_command_queue, &queue) || !read_u32(queue + deps_.layout.queue_count, &count))
        return SIZE_MAX;
    return count;
}

bool MenuStart::busy() const {
    const std::lock_guard<std::mutex> l(lock_);
    return step_ != Step::Idle;
}

uintptr_t MenuStart::game_app() const { return app_.load(); }

std::optional<std::string> MenuStart::session_world_name() const {
    const uintptr_t app = game_app();
    if (!app) return std::nullopt;
    return read_name(app + deps_.layout.session_name);
}

void MenuStart::note_character(void* pregame) {
    if (!pregame) return;
    const MenuLayout& L = deps_.layout;
    CharacterSelection c;  // unknown unless every read works and the values are ones the layout knows
    uintptr_t save2 = 0;
    uint16_t sel = 0;
    uint8_t valid = 0;
    if (read_ptr(reinterpret_cast<uintptr_t>(pregame) + L.pregame_save2, &save2) && save2 &&
        read_u16(save2 + L.selected_character, &sel) && read_u8(save2 + L.selected_character_valid, &valid) && valid) {
        const uint32_t storage = sel >> 8, index = sel & 0xFF;  // slot id: low byte index + 1, high byte the storage
        if (storage <= kStorageSteam && index >= 1 && index <= kCharacterSlots) {
            c.storage = storage == kStorageLocal ? "local" : "steam";
            c.slot = index;
            c.name = read_name(save2 + L.character_records + storage * L.character_storage_stride +
                               (index - 1) * L.character_record_size + L.character_record_name);
        }
    }
    const std::lock_guard<std::mutex> l(character_lock_);
    character_ = std::move(c);
}

CharacterSelection MenuStart::character() const {
    const std::lock_guard<std::mutex> l(character_lock_);
    return character_;
}

bool MenuStart::request(const LoadWorldRequest& r, Done done, LoadWorldResult* refused) {
    auto no = [refused](const char* code, const std::string& why) {
        if (refused) {
            *refused = LoadWorldResult{};
            refused->code = code;
            refused->error = why;
        }
        return false;
    };
    if (!deps_.layout.complete() || !deps_.read || !deps_.select_character || !deps_.select_world || !deps_.session_area ||
        !deps_.start || !deps_.world_ready || !deps_.any_world_running)
        return no("unavailable", "load_world is off: the menu's layout or the game's commands are not complete on this build");
    if (r.world < 1 || r.world > kWorldSlots)
        return no("bad_request", "slot must be a LOCAL world slot from 1 to " + std::to_string(kWorldSlots));
    if (r.character < 1 || r.character > kCharacterSlots)
        return no("bad_request", "character must be a LOCAL character slot from 1 to " + std::to_string(kCharacterSlots));
    const std::lock_guard<std::mutex> l(lock_);
    if (step_ != Step::Idle) return no("busy", "a load_world is already in progress");
    lingering_ = false;  // the new request owns the guard from here
    req_ = r;
    done_ = std::move(done);
    requested_ms_ = deps_.now_ms();
    deadline_ms_ = requested_ms_ + r.timeout_ms;
    selected_ms_ = 0;
    start_posted_ = area_posted_ = left_menu_ = false;
    start_posted_ms_ = 0;
    test_refuse_ = r.test_refuse;
    waiting_for_ = "the main menu (it did not come up)";
    world_name_.clear();
    character_name_.clear();
    guard_fired_ = false;
    guard_name_ = r.expect_name;
    step_ = Step::Waiting;
    deps_.log("load_world: LOCAL world slot " + std::to_string(r.world) + ", LOCAL character " + std::to_string(r.character) +
              (r.expect_name.empty() ? "" : " ('" + r.expect_name + "')") + ": waiting for the main menu's UI frame");
    return true;
}

MenuStart::Pending MenuStart::finish_locked(bool ok, const char* code, const std::string& error) {
    Pending p;
    p.done = std::move(done_);
    p.result.ok = ok;
    if (!ok) {
        p.result.code = code;
        p.result.error = error;
    }
    p.result.world = req_.world;
    p.result.character = req_.character;
    p.result.world_name = world_name_;
    p.result.character_name = character_name_;
    const uint64_t now = deps_.now_ms();
    p.result.ms = now - requested_ms_;
    step_ = Step::Idle;
    done_ = nullptr;
    const bool back_in_menu = left_menu_ && menu_active_.load();
    if (!ok && start_posted_ && !back_in_menu && armed_.load()) {
        // the start may still come out of the game's queue: the guard stays on until the game is back in the main menu
        // or the world runs, at the latest kGuardLingerMs after the start
        lingering_ = true;
        linger_until_ms_ = start_posted_ms_ + kGuardLingerMs;
        if (now >= linger_until_ms_) disarm_locked("60 s after the start");
        else deps_.log("load_world: the guard stays on until the game is back in the main menu or the world runs");
    } else {
        disarm_locked(ok ? "the world runs" : "the request ended");
    }
    return p;
}

void MenuStart::disarm_locked(const std::string& why) {
    lingering_ = false;
    if (armed_.exchange(false)) deps_.log("load_world: the guard is off again (" + why + ")");
}

void MenuStart::linger_check_locked(uint64_t now) {
    if (!lingering_) return;
    if (deps_.world_ready()) disarm_locked("the world runs");
    else if (now >= linger_until_ms_) disarm_locked("60 s after the start");
}

void MenuStart::deliver(Pending p) {
    if (p.result.ok)
        deps_.log("load_world: '" + p.result.world_name + "' runs with '" + p.result.character_name + "' (" +
                  std::to_string(p.result.ms) + " ms)");
    else
        deps_.log("load_world: " + p.result.code + ": " + p.result.error);
    if (p.done) p.done(p.result);
}

void MenuStart::note_app(void* pregame) {
    uintptr_t app = 0;
    if (pregame && read_ptr(reinterpret_cast<uintptr_t>(pregame) + deps_.layout.pregame_game_app, &app) && app) app_ = app;
}

void MenuStart::on_other_state(void* pregame, uint8_t state, uint8_t phase) {
    note_app(pregame);  // the game app outlives the pregame: keep it
    if (phase != 0) return;
    menu_active_ = false;  // entered another state (Start Play, ...)
    pregame_ = 0;          // a successful Start Play frees the pregame: never read it after this
    {
        const std::lock_guard<std::mutex> l(lock_);
        if (start_posted_) left_menu_ = true;
    }
    deps_.log("load_world: the pregame entered state " + std::to_string(state));
}

void MenuStart::on_menu_state(void* pregame, uint8_t phase) {
    note_app(pregame);
    if (pregame) pregame_ = reinterpret_cast<uintptr_t>(pregame);
    if (phase == 0) deps_.log("load_world: the main menu is up");
    if (phase == 2) {
        menu_active_ = false;
        const std::lock_guard<std::mutex> l(lock_);
        if (start_posted_) left_menu_ = true;
        return;
    }
    menu_active_ = true;  // entered (0), or a command for it (1)
    if (phase == 0) {     // back in the main menu after a start: a lingering guard turns off
        const std::lock_guard<std::mutex> l(lock_);
        if (lingering_ && left_menu_) disarm_locked("the game is back in the main menu");
    }
}

std::optional<MenuStart::Pending> MenuStart::frame_a_locked(void* ui, uint64_t now) {
    const MenuLayout& L = deps_.layout;
    if (deps_.any_world_running())
        return finish_locked(false, "unavailable", "not at the main menu: a world is running (quit to the menu first)");
    if (!menu_active_.load()) {
        waiting_for_ = "the main menu (it did not come up)";
        return std::nullopt;
    }
    const uintptr_t pg = pregame_.load();
    uintptr_t app = 0, save2 = 0;
    if (!read_ptr(pg + L.pregame_game_app, &app) || !read_ptr(pg + L.pregame_save2, &save2) || !app || !save2) {
        waiting_for_ = "the main menu's game objects";
        return std::nullopt;
    }
    uint32_t mode = 0;
    if (!read_u32(app + L.mode, &mode) || mode != kModeLobby) {
        waiting_for_ = "the menu's session mode to be Lobby (it is " + std::to_string(mode) + ")";
        return std::nullopt;
    }
    uint8_t world_job = 1, world_list = 0, char_job = 1;
    if (!read_u8(save2 + L.world_list_job, &world_job) || !read_u8(save2 + L.world_list_state, &world_list) ||
        !read_u8(save2 + L.character_list_job, &char_job) || world_job == 1 || world_list != kWorldListLoaded || char_job == 1) {
        waiting_for_ = "the save lists to load";
        return std::nullopt;
    }
    // LOCAL storage only: the storage byte of both slot ids is 0, so the storage stride never enters
    const uintptr_t world_rec = save2 + L.world_records + (req_.world - 1) * L.world_record_size;
    const uintptr_t char_rec = save2 + L.character_records + (req_.character - 1) * L.character_record_size;
    uint8_t world_state = 0, char_state = 0;
    if (!read_u8(world_rec, &world_state) || !record_exists(world_state))
        return finish_locked(false, "refused", "LOCAL world slot " + std::to_string(req_.world) + " does not exist");
    if (!read_u8(char_rec, &char_state) || !record_exists(char_state))
        return finish_locked(false, "refused", "LOCAL character slot " + std::to_string(req_.character) + " does not exist");
    world_name_ = read_name(world_rec + L.world_record_name).value_or("");
    character_name_ = read_name(char_rec + L.character_record_name).value_or("");
    if (!req_.expect_name.empty() && character_name_ != req_.expect_name)
        return finish_locked(false, "refused",
                             "LOCAL character slot " + std::to_string(req_.character) + " is '" + character_name_ +
                                 "', not '" + req_.expect_name + "'");
    armed_ = true;  // from the first post on, a Steam slot can never start
    if (!deps_.select_character(ui, local_slot_id(req_.character)) || !deps_.select_world(ui, local_slot_id(req_.world))) {
        waiting_for_ = "room in the menu's command queue";
        return std::nullopt;  // tried again next frame
    }
    deps_.log("load_world: selected LOCAL character " + std::to_string(req_.character) + " ('" + character_name_ +
              "') and LOCAL world slot " + std::to_string(req_.world) + " ('" + world_name_ + "')");
    step_ = Step::Selected;
    selected_ms_ = now;
    waiting_for_ = "the game to take the selection";
    return std::nullopt;
}

std::optional<MenuStart::Pending> MenuStart::frame_b_locked(void* ui, uint64_t now) {
    const MenuLayout& L = deps_.layout;
    const uintptr_t pg = pregame_.load();
    uintptr_t app = 0, save2 = 0;
    read_ptr(pg + L.pregame_game_app, &app);
    read_ptr(pg + L.pregame_save2, &save2);
    uint16_t sel_char = 0, sel_world = 0, play = 0;
    uint8_t char_valid = 0, world_valid = 0, play_set = 0, adventure = 1;  // unreadable counts as an adventure
    const bool read = app && save2 && read_u16(save2 + L.selected_character, &sel_char) &&
                read_u8(save2 + L.selected_character_valid, &char_valid) && read_u16(save2 + L.selected_world, &sel_world) &&
                read_u8(save2 + L.selected_world_valid, &world_valid) && read_u16(app + L.play_slot, &play) &&
                read_u8(app + L.play_slot_set, &play_set) && read_u8(app + L.adventure, &adventure);
    const uint16_t want_char = local_slot_id(req_.character), want_world = local_slot_id(req_.world);
    const bool taken = read && sel_char == want_char && char_valid && sel_world == want_world && world_valid &&
                       play == want_world && play_set == 1 && adventure == 0;
    if (!taken) {
        if (now - selected_ms_ <= kSelectMs) return std::nullopt;
        return finish_locked(false, "unavailable",
                             "the game did not take the selection (selected character " + slot_text(sel_char) +
                                 ", world " + slot_text(sel_world) + ", to load " + slot_text(play) + ")");
    }
    // still the main menu of a game that runs no world, in Lobby mode
    if (deps_.any_world_running())
        return finish_locked(false, "unavailable", "not at the main menu: a world is running");
    if (!menu_active_.load()) return finish_locked(false, "unavailable", "the main menu was left before the start");
    uint32_t mode = 0;
    if (!read_u32(app + L.mode, &mode) || mode != kModeLobby)
        return finish_locked(false, "unavailable",
                             "the menu's session mode is " + std::to_string(mode) + ", not Lobby: not started");
    if (!area_posted_) {
        // only into an empty queue: nothing the menu queued itself (a click) runs between the selection and the start
        if (queued_commands(ui) != 0) {
            waiting_for_ = "the menu's command queue to empty";
            return std::nullopt;
        }
        // both in the same frame, so nothing of ours is apart
        if (!deps_.session_area(ui, 0)) return std::nullopt;  // 0 = Offline; tried again next frame
        area_posted_ = true;
    }
    if (!deps_.start(ui)) return std::nullopt;
    start_posted_ = true;
    start_posted_ms_ = now;
    if (const auto name = read_name(app + L.session_name)) world_name_ = *name;
    deps_.log("load_world: offline start posted");
    step_ = Step::Started;
    waiting_for_ = "the world to run";
    return std::nullopt;
}

void MenuStart::on_ui_frame(void* ui) {
    std::optional<Pending> done;
    {
        const std::lock_guard<std::mutex> l(lock_);
        const uint64_t now = deps_.now_ms();
        if (step_ == Step::Idle) {
            linger_check_locked(now);
            return;
        }
        if (!ui) return;
        if (now > deadline_ms_) {
            done = finish_locked(false, "timeout", "timed out waiting for " + waiting_for_);
        } else if (step_ == Step::Waiting) {
            done = frame_a_locked(ui, now);
        } else if (step_ == Step::Selected) {
            done = frame_b_locked(ui, now);
        } else if (step_ == Step::Started) {
            if (deps_.world_ready()) {
                if (const auto name = session_world_name()) world_name_ = *name;
                done = finish_locked(true, "", "");
            } else if (left_menu_ && menu_active_.load()) {  // Start Play gave up: the game is back at the main menu
                done = guard_fired_.load()
                           ? finish_locked(false, "refused",
                                           "the guard stopped the start (a Steam character or world, or another name)")
                           : finish_locked(false, "unavailable",
                                           "the game went back to the main menu instead of starting (see the game's log)");
            }
        }
    }
    if (done) deliver(std::move(*done));
}

void MenuStart::poll() {
    std::optional<Pending> done;
    {
        const std::lock_guard<std::mutex> l(lock_);
        const uint64_t now = deps_.now_ms();
        if (step_ == Step::Idle) {
            linger_check_locked(now);
            return;
        }
        if (now <= deadline_ms_) return;
        done = finish_locked(false, "timeout", "timed out waiting for " + waiting_for_);
    }
    deliver(std::move(*done));
}

bool MenuStart::guard(uint8_t* result, uintptr_t save2) {
    if (!armed_.load() || !result || !save2) return false;  // outside a load started here: never anything
    const MenuLayout& L = deps_.layout;
    std::string expect;
    bool test_refuse = false;
    uint32_t want_slot = 0;
    {
        const std::lock_guard<std::mutex> l(lock_);
        expect = guard_name_;
        test_refuse = test_refuse_;
        want_slot = req_.character;
    }
    std::string why;
    uint8_t char_storage = 0, world_storage = 0;
    uint16_t sel = 0;
    if (!read_u8(save2 + L.selected_character + kSlotStorageByte, &char_storage) || char_storage != kStorageLocal)
        why = "the selected character is not LOCAL storage";
    const uintptr_t app = game_app();
    if (why.empty() && (!app || !read_u8(app + L.play_slot + kSlotStorageByte, &world_storage) || world_storage != kStorageLocal))
        why = "the world to load is not LOCAL storage";
    if (why.empty() && test_refuse) why = "test_refuse: the request asked for a refusal (dev check)";
    if (why.empty() && !read_u16(save2 + L.selected_character, &sel)) why = "the selected character cannot be read";
    if (why.empty() && want_slot && (sel & 0xFF) != want_slot)
        why = "the selected character is not LOCAL slot " + std::to_string(want_slot);
    if (why.empty() && !expect.empty()) {
        std::optional<std::string> name;
        if ((sel & 0xFF) >= 1 && (sel & 0xFF) <= kCharacterSlots)
            name = read_name(save2 + L.character_records + ((sel & 0xFF) - 1) * L.character_record_size +
                             L.character_record_name);
        if (!name || *name != expect) why = "the selected character is not '" + expect + "'";
    }
    if (why.empty()) return false;
    result[0] = kNoCharacterSelected;
    guard_fired_ = true;
    deps_.log("load_world: the guard stopped the start: " + why);
    return true;
}

void MenuStart::note_command(uint8_t state, const void* cmd) const {
    // the command's number only: its bytes can hold a password
    if (!cmd) return;
    uint8_t id = 0;
    if (!deps_.read || !deps_.read(reinterpret_cast<uintptr_t>(cmd), &id, 1)) return;
    char t[8];
    std::snprintf(t, sizeof t, "0x%02x", id);
    deps_.log("menu command: state " + std::to_string(state) + ", " + t);
}

}  // namespace kiln::devbridge
