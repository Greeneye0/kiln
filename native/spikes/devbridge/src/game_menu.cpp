// SPDX-License-Identifier: MIT
// See game_menu.h. Thin on purpose: the state machine is menu_start.cpp, the sigdb-to-layout and poster checks are
// menu_wire.cpp, both host-tested. Here are only Kiln's calls, the three hooks and the four posters.
#include "game_menu.h"

#include <atomic>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <memory>

#include "game_seh.h"
#include "kiln_hook.hpp"
#include "menu_wire.h"

namespace kiln::devbridge {

namespace {

using Log = std::function<void(int, const std::string&)>;

// ---- what the three hooks reach ----
std::atomic<MenuStart*> g_menu{nullptr};  // the instance is never freed: a hook handler may still be running when it is cleared
uintptr_t g_ui_ctx = 0;                   // the address of the game's UI context pointer (valid inside the UI frame only)
kiln::RawHook g_hook_check, g_hook_pregame, g_hook_frame;

void take_hooks_out();

void hk_ui_frame() {
    g_hook_frame.call<void>();  // the game's frame first: the UI context is valid after it as before it
    MenuStart* m = g_menu.load();
    if (!m) return;
    try {
        if (m->stopped()) {
            m->poll();  // no pipe poll after an unexpected stop, so finish a queued Start here
            if (!m->armed()) take_hooks_out();
            return;
        }
        uintptr_t ui = 0;
        if (game::seh_read(g_ui_ctx, &ui, sizeof ui) && ui) m->on_ui_frame(reinterpret_cast<void*>(ui));
    } catch (...) {
    }
}

// pregameState(Pregame*, u8 state, u8 phase (0 enter, 1 a command, 2 exit), Cmd*): a thunk passes a 6th byte on the stack,
// so two stack arguments are passed through too.
uint64_t hk_pregame_state(void* pregame, uint64_t state, uint64_t phase, void* cmd, uint64_t a5, uint64_t a6) {
    if (MenuStart* m = g_menu.load()) {
        try {
            const auto s = static_cast<uint8_t>(state & 0xFF), p = static_cast<uint8_t>(phase & 0xFF);
            if (s == kMainMenuState)
                m->on_menu_state(pregame, p);
            else
                m->on_other_state(pregame, s, p);
            // the selected character, on the thread that changes it, while the pregame is surely alive (Start Play can free
            // it inside the game's handler): the last note before a world is the character Start Play took
            m->note_character(pregame);
            if (p == 1) m->note_command(s, cmd);  // which command a menu button posted (rare: user actions)
        } catch (...) {
        }
    }
    return g_hook_pregame.call<uint64_t>(pregame, state, phase, cmd, a5, a6);
}

uint8_t* hk_character_selected(uint8_t* out, void* save2) {
    uint8_t* r = g_hook_check.call<uint8_t*>(out, save2);
    MenuStart* m = g_menu.load();
    if (m && m->armed()) {
        uint8_t* result = r ? r : out;
        try {
            m->guard(result, reinterpret_cast<uintptr_t>(save2));
        } catch (...) {
            if (result) result[0] = kNoCharacterSelected;
        }
    }
    return r;
}

// ---- Kiln's calls ----

bool api_has(const KilnApi* a, size_t member_end) { return a && a->size >= member_end; }

std::optional<uintptr_t> symbol(const KilnApi* a, const std::string& name) {
    if (!api_has(a, offsetof(KilnApi, symbol) + sizeof(a->symbol)) || !a->symbol) return std::nullopt;
    uintptr_t v = 0;
    if (a->symbol(KilnStr{name.data(), name.size()}, &v) != KILN_OK || !v) return std::nullopt;
    return v;
}

std::optional<int64_t> constant(const KilnApi* a, const std::string& name) {
    if (!api_has(a, offsetof(KilnApi, constant) + sizeof(a->constant)) || !a->constant) return std::nullopt;
    int64_t v = 0;
    if (a->constant(KilnStr{name.data(), name.size()}, &v) != KILN_OK) return std::nullopt;
    return v;
}

bool feature(const KilnApi* a, const std::string& name) {
    return api_has(a, offsetof(KilnApi, feature) + sizeof(a->feature)) && a->feature &&
           a->feature(KilnStr{name.data(), name.size()});
}

// A poster is only ever called after its live id byte was read and matched (menu_wire.h poster_problem), every time.
bool poster_ready(const PosterSite& site, uint8_t forbidden, const Log& log) {
    const std::string why = poster_problem(site, forbidden, [](uintptr_t a, void* out, size_t n) {
        return game::seh_read(a, out, n);
    });
    if (why.empty()) return true;
    log(KILN_LOG_ERROR, "dev bridge: load_world: a command is not posted: " + why);
    return false;
}

void take_hooks_out() {
    if (!g_menu.exchange(nullptr)) return;
    g_hook_frame.revoke();
    g_hook_pregame.revoke();
    g_hook_check.revoke();
}

}  // namespace

GameMenuResult game_menu_start(const GameMenuParams& p, GameMenu* out, std::string* why) {
    auto no = [why](const std::string& w) {
        if (why) *why = w;
        return GameMenuResult::Refused;
    };
    const KilnApi* api = p.api;
    const Log log = p.log ? p.log : [](int, const std::string&) {};
    if (!api_has(api, offsetof(KilnApi, side) + sizeof(api->side)) || !api->side || api->side() != KILN_SIDE_CLIENT) {
        if (why) *why = "this is not the game client";
        return GameMenuResult::NotQualified;
    }
    if (!feature(api, kQualifiedFeature)) {
        if (why) *why = "Kiln does not qualify this game build for it";
        return GameMenuResult::NotQualified;
    }
    if (!api_has(api, offsetof(KilnApi, session) + sizeof(api->session)) || !api->session)
        return no("Kiln cannot report the current session");
    const KilnClientApi* client = p.client;
    // The state table can exist without the build supporting local player observation. In the menu the player ID
    // is normally zero, so check support here and require an actual player only when reporting success.
    KilnClientState initial{};
    initial.size = sizeof initial;
    if (!client || client->header.size < offsetof(KilnClientApi, state) + sizeof(client->state) || !client->state ||
        client->state(&initial) != KILN_OK || !(initial.flags & KILN_CLIENT_LOCAL_PLAYER))
        return no("Kiln cannot report the local player");

    // 1. every number from sigdb
    const ConstantFn constants = [api](const std::string& name) { return constant(api, name); };
    MenuLayout layout;
    if (std::string w = fill_menu_layout(constants, &layout); !w.empty()) return no(w);
    PosterIds ids;
    if (std::string w = fill_poster_ids(constants, &ids); !w.empty()) return no(w);
    if (std::string w = poster_ids_problem(ids); !w.empty()) return no(w);

    // 2. every function and address sigdb resolved
    uintptr_t ui_frame = 0, pregame_state = 0, character_selected = 0, ui_ctx = 0;
    const struct {
        const char* name;
        uintptr_t* at;
    } singles[] = {{"emf/UiFrame", &ui_frame},
                   {"emf/PregameState", &pregame_state},
                   {"emf/CharacterSelected", &character_selected},
                   {"menu/UiFrameCtx", &ui_ctx}};
    for (const auto& s : singles) {
        const auto v = symbol(api, s.name);
        if (!v) return no(std::string("the symbol ") + s.name + " is not resolved on this game build");
        *s.at = *v;
    }
    PosterSite sites[4];
    const struct {
        const char* name;
        const char* entry;
        const char* id_site;
        uint8_t id;
    } posters[] = {{"PostSelectCharacter", "emf/PostSelectCharacter", "menu/PostSelectCharacter.id", ids.select_character},
                   {"PostSelectWorld", "emf/PostSelectWorld", "menu/PostSelectWorld.id", ids.select_world},
                   {"PostSessionArea", "emf/PostSessionArea", "menu/PostSessionArea.id", ids.session_area},
                   {"PostStart", "emf/PostStart", "menu/PostStart.id", ids.start}};
    for (size_t i = 0; i < 4; ++i) {
        const auto entry = symbol(api, posters[i].entry), site = symbol(api, posters[i].id_site);
        if (!entry || !site)
            return no(std::string("the symbol ") + (entry ? posters[i].id_site : posters[i].entry) +
                      " is not resolved on this game build");
        sites[i].name = posters[i].name;
        sites[i].entry = *entry;
        sites[i].id_site = *site;
        sites[i].id = posters[i].id;
    }

    // 3. the id byte each poster writes, read out of the live code now: any mismatch refuses the whole feature
    for (const PosterSite& s : sites) {
        const std::string w = poster_problem(s, ids.delete_world, [](uintptr_t a, void* o, size_t n) {
            return game::seh_read(a, o, n);
        });
        if (!w.empty()) return no(w);
    }

    {
        std::string line = "dev bridge: load_world: command ids read from the live code:";
        char t[96];
        for (const PosterSite& s : sites) {
            std::snprintf(t, sizeof t, " %s 0x%02x", s.name, s.id);
            line += t;
        }
        std::snprintf(t, sizeof t, " (never posted: 0x%02x, deletes a world)", ids.delete_world);
        log(KILN_LOG_INFO, line + t);
    }

    // 4. the instance, then the hooks: the guard first, so it is in place before anything can be started
    MenuStart::Deps d;
    d.layout = layout;
    d.read = [](uintptr_t a, void* o, size_t n) { return game::seh_read(a, o, n); };
    using Post = MenuStart::Post;
    const uint8_t forbidden = ids.delete_world;
    const PosterSite s_char = sites[0], s_world = sites[1], s_area = sites[2], s_start = sites[3];
    d.select_character = [s_char, forbidden, log](void* ui, uint16_t slot) {
        bool queued = false;
        if (!poster_ready(s_char, forbidden, log)) return Post::Refused;
        if (!game::call_post_character(s_char.entry, ui, slot, &queued)) return Post::Fault;
        return queued ? Post::Queued : Post::Full;
    };
    d.select_world = [s_world, forbidden, log](void* ui, uint16_t slot) {
        bool queued = false;
        if (!poster_ready(s_world, forbidden, log)) return Post::Refused;
        if (!game::call_post_slot(s_world.entry, ui, slot, &queued)) return Post::Fault;
        return queued ? Post::Queued : Post::Full;
    };
    d.session_area = [s_area, forbidden, log](void* ui, uint8_t area) {
        bool queued = false;
        if (!poster_ready(s_area, forbidden, log)) return Post::Refused;
        if (!game::call_post_area(s_area.entry, ui, area, &queued)) return Post::Fault;
        return queued ? Post::Queued : Post::Full;
    };
    d.start = [s_start, forbidden, log](void* ui) {
        bool queued = false;
        if (!poster_ready(s_start, forbidden, log)) return Post::Refused;
        if (!game::call_post_start(s_start.entry, ui, &queued)) return Post::Fault;
        return queued ? Post::Queued : Post::Full;
    };
    d.any_world_running = [api] {
        KilnSessionInfo si{};
        si.size = sizeof si;
        return api->session(&si) != KILN_OK || si.state != KILN_SESSION_NONE;  // only post from a known idle session
    };
    d.world_ready = [api, client] {
        KilnSessionInfo si{};
        si.size = sizeof si;
        if (api->session(&si) != KILN_OK || si.state != KILN_SESSION_HOST ||
            !si.worlds[KILN_WORLD_SERVER] || !si.steps[KILN_WORLD_SERVER])
            return false;
        KilnClientState cs{};
        cs.size = sizeof cs;
        return client->state(&cs) == KILN_OK && cs.session == KILN_SESSION_HOST &&
               (cs.flags & KILN_CLIENT_LOCAL_PLAYER) && cs.local_player != 0;
    };
    d.log = [log](const std::string& s) { log(KILN_LOG_INFO, "dev bridge: " + s); };
    d.now_ms = nullptr;  // MenuStart's own monotonic clock
    MenuStart* menu = new MenuStart(std::move(d));
    g_ui_ctx = ui_ctx;
    g_menu.store(menu);
    const struct {
        kiln::RawHook* hook;
        uintptr_t target;
        void* fn;
        const char* label;
    } hooks[] = {{&g_hook_check, character_selected, reinterpret_cast<void*>(&hk_character_selected), "devbridge/load_world guard"},
                 {&g_hook_pregame, pregame_state, reinterpret_cast<void*>(&hk_pregame_state), "devbridge/load_world pregame"},
                 {&g_hook_frame, ui_frame, reinterpret_cast<void*>(&hk_ui_frame), "devbridge/load_world ui frame"}};
    for (const auto& h : hooks) {
        if (!h.hook->install(api, p.owner, h.target, h.fn, h.label)) {
            const std::string e = h.hook->error() ? h.hook->error() : "kiln.hooks refused";
            take_hooks_out();
            return no(std::string(h.label) + " could not be hooked: " + e);
        }
    }

    out->load_world = [menu](const LoadWorldParams& lp, std::function<void(const LoadWorldReply&)> done) -> Refusal {
        LoadWorldRequest r;
        r.world = lp.slot;
        r.character = lp.character;
        r.expect_name = lp.expect_name;
        r.timeout_ms = lp.timeout_ms;
        r.test_refuse = lp.test_refuse;
        LoadWorldResult refused;
        const bool queued = menu->request(
            r,
            [done](const LoadWorldResult& res) {
                LoadWorldReply rep;
                rep.ok = res.ok;
                rep.code = res.code;
                rep.error = res.error;
                rep.slot = res.world;
                rep.character = res.character;
                rep.world = res.world_name;
                rep.character_name = res.character_name;
                rep.ms = res.ms;
                done(rep);
            },
            &refused);
        if (queued) return {};
        return Refusal{refused.code, refused.error.empty() ? std::string("load_world was refused") : refused.error};
    };
    out->character = [menu] { return menu->character(); };
    out->poll = [menu] { menu->poll(); };
    return GameMenuResult::Started;
}

void game_menu_stop(bool unloading) {
    if (MenuStart* m = g_menu.load()) {
        m->stop();
        if (unloading || !m->armed()) take_hooks_out();
    }
}

}  // namespace kiln::devbridge
