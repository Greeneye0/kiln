// SPDX-License-Identifier: MIT
// gate: binder localRender (client main menu, named calls and game menu command posters)
#include "sessions.h"
#include "menu_requests.h"
#include "game_functions/emf.g.h"

namespace kui::sessions {
// Gate removal is nonblocking. The lock protects publication and snapshots, never a call into a mod.
// Layout and slideshow descriptors become immutable before the first corresponding wrapper is published.
static std::recursive_mutex mu;
static Items items;
static KilnHandle sequence;
static std::unordered_set<KilnOwner> readers;
static Requests requests;
static bool initialized, art_resolved, observing, stopped, drawing;
static struct Hooks {
    gf::Subscription play, focus, box, size, join_size, image, spacing;
    gf::Subscription state, frame, command, check, error, start;
} hooks;

static bool active() {
    return drawing || !items.empty() || !readers.empty() || requests.pending.owner || requests.change.pending();
}
static void idle() {
    if (active()) return;
    hooks = {};
    observing = false;
    requests = {};
}
// A click may dispose the last tile. Keep its width reserved until the game's own two tiles are sized.
void end_row() {
    std::lock_guard lock(mu);
    row.items.clear();
    drawing = false;
    idle();
}
static Items snapshot(uint32_t location) {
    std::lock_guard lock(mu);
    Items result;
    for (const auto& item : items)
        if (item->location == location && item->visible()) result.push_back(item);
    return result;
}

static void state(gf::emf::pregameState::BeforeEvent& e) {
    std::lock_guard lock(mu);
    if (!observing) return;
    requests.pregame = e.nextState == 2 && e.flag != 2 ? reinterpret_cast<Address>(e.stateMachine) : 0;
    if (!requests.pregame) {
        requests.ready = false;
        if (requests.pending.step == Step::Selecting) requests.finish(KILN_MENU_NOT_READY);
    }
}

static void command(ui::pregameCommand::BeforeEvent& e) {
    std::lock_guard lock(mu);
    if (!observing) return;
    const Address a = reinterpret_cast<Address>(e.command);
    uint8_t op{};
    if (!get(a, op)) return;
    // Observe the player's own requests too. Ignore all text commands, including the password.
    if (op == layout.join) {
        Endpoint target;
        if (get(a + 2, target.steam) && get(a + 10, target.ip) && get(a + 14, target.port)) {
            requests.destination = target;
            requests.candidate = {};
            requests.busy = true;
        }
    } else if (op == layout.area) {
        Saves s;
        if (s.open(requests.pregame)) {
            auto selected = s.current();
            if (get(a + 1, selected.mode) && selected.valid()) requests.candidate = selected;
        }
    } else if (op == layout.play) {
        Menu m;
        if (m.open()) requests.candidate_access = requests.access = m.access();
        requests.destination = {};
        requests.busy = true;
    }
}

static void check(gf::emf::characterSelected::AfterEvent& e) {
    std::lock_guard lock(mu);
    const auto& p = requests.pending;
    if (p.step != Step::Starting || e.unwinding() || e.cancelled() || !e.self) return;
    // The game's last check can run after the pregame object has gone. Use the live selection argument.
    // Only turn an otherwise successful check into "no character selected". Never clear a game failure.
    const Saves s{reinterpret_cast<Address>(e.selection), p.app};
    uint8_t result{};
    if (!s.matches(p.want) && get(reinterpret_cast<Address>(e.self), result) && !result)
        put(reinterpret_cast<Address>(e.self), uint8_t{0x1f});
}

static void start_options(ui::startWorld::BeforeEvent& e) {
    std::lock_guard lock(mu);
    if (observing && e.options) {
        Menu m;
        if (m.open()) requests.candidate_access = requests.access = m.access();
        requests.have_option = get(reinterpret_cast<Address>(e.options) + layout.start_option, requests.option);
    }
}

static void error(ui::errorWindow::BeforeEvent& e) {
    std::lock_guard lock(mu);
    if (!observing || !e.error) return;
    const Address desc = reinterpret_cast<Address>(e.error);
    uint8_t visible{}, kind{};
    if (!get(desc + layout.error_visible, visible) || !visible || !get(desc + 12, kind)) return;
    requests.error = true;
    requests.ready = false;
    if (requests.busy || requests.pending.owner) requests.dismissed_latch = true;
    requests.finish(KILN_MENU_GAME_ERROR, kind);
}

static void frame(ui::gameUiFrame::AfterEvent&) {
    std::lock_guard lock(mu);
    if (drawing) end_row();  // an interrupted row did not reach the Join size call
    if (!observing) return;
    requests.frame();
    requests.error = false;
    idle();
}

static void menu() {
    {
        std::lock_guard lock(mu);
        if (observing && !requests.seen) requests.menu();
    }
    for (auto& item : snapshot(KILN_MENU_FRAME)) item->invoke();
}

static bool play(void* state, const void* desc) {
    menu();
    above_play(state, desc, snapshot(KILN_MENU_BEFORE_PLAY));
    return next_entry.load()(state, desc);
}

static void* focus(void* group, void* config) {
    menu();
    {
        std::lock_guard lock(mu);
        drawing = row.prepare(reinterpret_cast<Address>(config), snapshot(KILN_MENU_TILE));
    }
    return next_focus.load()(group, config);
}

template<class Site, class Fn>
static bool link(gf::Subscription& sub, Fn fn, std::atomic<Fn>& next) {
    if (sub) return true;
    KilnHandle h{};
    if (Site::wrap(g_owner, nullptr, reinterpret_cast<void*>(fn), reinterpret_cast<void**>(&next), &h) != KILN_OK)
        return false;
    sub = gf::Subscription(gf::bound(), h);
    return sub.ok();
}

static bool setup() {
    if (stopped || !gf::bound()) return false;
    if (!initialized) initialized = layout.resolve();
    return initialized;
}

static bool screens() {
    return link<ui::mainMenu::call_playEntry>(hooks.play, play, next_entry) &&
           link<ui::playSelectMenu::call_tileFocus>(hooks.focus, focus, next_focus);
}

static bool tiles(bool picture) {
    if (!layout.tiles || !ui::uiScopeOpen::is_resolved() || !ui::frameSetSize::is_resolved() ||
        !ui::playSelectTile::is_resolved() || !ui::playSelectTileTexts::is_resolved() || !ui::frameEnd::is_resolved())
        return false;
    if (!art_resolved) {
        auto* types = static_cast<const KilnTypesApi*>(g_api->service({KILN_TYPES_SERVICE, sizeof(KILN_TYPES_SERVICE) - 1},
                                                                    KILN_TYPES_VERSION));
        intro.resolve(types);
        art_resolved = true;
    }
    if (!hooks.frame) hooks.frame = ui::gameUiFrame::after<&frame>(gf::bound(), g_owner);
    return hooks.frame && link<ui::playSelectMenu::call_tileFocus>(hooks.focus, focus, next_focus) &&
           link<ui::playSelectMenu::call_tileRow>(hooks.spacing, tile_row, next_row) &&
           link<ui::playSelectMenu::call_tileSize>(hooks.size, start_size, next_start_size) &&
           link<ui::playSelectMenu::call_joinTileSize>(hooks.join_size, join_size, next_join_size) &&
           link<ui::playSelectMenu::call_sessionStarterTile>(hooks.box, tile_box, next_box) &&
           (!picture || link<ui::playSelectTile::call_picture>(hooks.image, tile_picture, next_image));
}

static bool observe(KilnOwner owner) {
    if (!observing) {
        if (!setup() || !layout.writes || !screens()) return false;
        auto* api = gf::bound();
        hooks.state = gf::emf::pregameState::before<&state>(api, g_owner);
        if (!hooks.frame) hooks.frame = ui::gameUiFrame::after<&frame>(api, g_owner);
        hooks.command = ui::pregameCommand::before<&command>(api, g_owner);
        hooks.check = gf::emf::characterSelected::after<&check>(api, g_owner);
        hooks.error = ui::errorWindow::before<&error>(api, g_owner);
        hooks.start = ui::startWorld::before<&start_options>(api, g_owner);
        if (!hooks.state || !hooks.frame || !hooks.command || !hooks.check || !hooks.error || !hooks.start)
            return false;
        requests.history.load();
        observing = true;
        // First use can be a click, without an earlier read or a menu-frame subscription.
        if (callback) requests.menu();
    }
    readers.insert(owner);
    return true;
}

static KilnResult KILN_CALL read(KilnOwner owner, KilnMenuState* out) {
    if (!owner || !out || out->size < offsetof(KilnMenuState, access)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(mu);
    if (owner_gone(owner)) return KILN_ERR_REVOKED;
    if (!observe(owner)) { idle(); return KILN_ERR_UNAVAILABLE; }
    const auto it = requests.outcomes.find(owner);
    const Outcome result = it != requests.outcomes.end() ? it->second : Outcome{};
    auto* dest = out->slots;
    const auto size = (std::min)(size_t(out->size), sizeof *out);
    std::memset(out, 0, size);
    out->size = static_cast<uint32_t>(size);
    if (size == sizeof *out) {
        out->access = requests.access;
        out->last_access = requests.history.last_access;
    }
    out->ready = requests.ready && !requests.occupied();
    out->busy = requests.occupied();
    out->result = result.result;
    out->game_error = result.error;
    out->world = requests.history.last.world;
    out->character = requests.history.last.character;
    out->mode = requests.history.last.mode;
    requests.history.server.format(out->server);
    if (dest) {
        requests.need_list = true;
        out->slots = dest;
        out->worlds = requests.worlds;
        out->characters = requests.characters;
        std::copy_n(requests.slots.data(), out->worlds + out->characters, dest);
    }
    return KILN_OK;
}

static uint32_t admission(KilnOwner owner) {
    if (!owner || owner_gone(owner)) return KILN_MENU_UNLOADED;
    const auto status = session();
    if (status == UINT32_MAX) return KILN_MENU_UNAVAILABLE;
    if (status != KILN_SESSION_NONE) return KILN_MENU_IN_WORLD;
    if (observe(owner)) return KILN_MENU_IDLE;
    idle();
    return KILN_MENU_UNAVAILABLE;
}
static uint32_t KILN_CALL join(KilnOwner owner, KilnStr address, KilnStr password) {
    std::lock_guard lock(mu);
    const uint32_t status = admission(owner);
    return status == KILN_MENU_IDLE ? requests.join(owner, address, password) : status;
}
static uint32_t KILN_CALL start_with_access(KilnOwner owner, uint16_t world, uint16_t character, uint8_t mode, uint8_t access) {
    std::lock_guard lock(mu);
    const uint32_t status = admission(owner);
    return status == KILN_MENU_IDLE ? requests.start(owner, {world, character, mode}, access) : status;
}
static uint32_t KILN_CALL start(KilnOwner owner, uint16_t world, uint16_t character, uint8_t mode) {
    return start_with_access(owner, world, character, mode, KILN_ACCESS_UNKNOWN);
}
static uint32_t KILN_CALL cancel(KilnOwner owner) {
    std::lock_guard lock(mu);
    if (!owner || owner_gone(owner)) return KILN_MENU_UNLOADED;
    return requests.cancel(owner);
}

static KilnResult KILN_CALL add(KilnOwner owner, const KilnMenuItem* spec, KilnHandle* out) {
    if (!owner || !spec || spec->size < sizeof *spec || !out || !spec->run || !spec->title.ptr || !spec->title.len ||
        (spec->description.len && !spec->description.ptr)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(mu);
    if (owner_gone(owner)) return KILN_ERR_REVOKED;
    if (!setup()) return KILN_ERR_UNAVAILABLE;
    bool ok{};
    switch (spec->location) {
    case KILN_MENU_BEFORE_PLAY:
        ok = ui::mainMenuEntry::is_resolved() && link<ui::mainMenu::call_playEntry>(hooks.play, play, next_entry);
        break;
    case KILN_MENU_FRAME: ok = screens(); break;
    case KILN_MENU_TILE: ok = tiles(spec->picture != 0); break;
    default: return KILN_ERR_INVALID_ARGUMENT;
    }
    if (!ok) { idle(); return KILN_ERR_UNAVAILABLE; }
    auto item = std::make_shared<Item>();
    item->owner = owner;
    item->handle = ++sequence;
    item->order = spec->order;
    item->location = spec->location;
    item->slide = spec->slide;
    item->picture = spec->picture;
    item->key = label("kiln.play." + std::to_string(item->handle));
    item->title = label({spec->title.ptr, spec->title.len});
    item->description = label({spec->description.ptr ? spec->description.ptr : "", spec->description.len});
    item->run = spec->run;
    items.insert(std::upper_bound(items.begin(), items.end(), item, [](auto& a, auto& b) {
        return a->order < b->order;
    }), item);
    *out = item->handle;
    return KILN_OK;
}

static KilnResult KILN_CALL remove(KilnOwner owner, KilnHandle handle) {
    std::lock_guard lock(mu);
    const auto n = std::erase_if(items, [&](const auto& item) {
        if (item->owner != owner || item->handle != handle) return false;
        item->live = false;
        return true;
    });
    idle();
    return n ? KILN_OK : KILN_ERR_NOT_FOUND;
}
static void retire(KilnOwner owner) {
    std::lock_guard lock(mu);
    std::erase_if(items, [&](const auto& item) {
        if (item->owner != owner) return false;
        item->live = false;
        return true;
    });
    readers.erase(owner);
    requests.cancel(owner);
    requests.outcomes.erase(owner);
    idle();
}
}  // namespace kui::sessions

namespace kui {
void sessions_owner_retired(KilnOwner owner) { sessions::retire(owner); }
void sessions_unload() {
    std::lock_guard lock(sessions::mu);
    sessions::stopped = true;
    sessions::drawing = false;
    for (auto& item : sessions::items) item->live = false;
    sessions::items.clear();
    sessions::readers.clear();
    sessions::requests.pending = {};
    sessions::requests.change = {};
    sessions::idle();
}
const KilnUiSessionsApi* sessions_table() {
    static const KilnUiSessionsApi table{{sizeof(KilnUiSessionsApi), KILN_UI_SESSIONS_VERSION},
        sessions::read, sessions::join, sessions::start, sessions::cancel, sessions::add, sessions::remove,
        sessions::start_with_access};
    return &table;
}
}  // namespace kui
