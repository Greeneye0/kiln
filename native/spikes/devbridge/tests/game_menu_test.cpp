// SPDX-License-Identifier: MIT
// Run the bridge's real KilnApi checks with an incomplete host. No successful lookup may reach game code.
#include <doctest.h>

#include <string_view>

#include "game_menu.h"
#include "game_seh.h"

using namespace kiln::devbridge;

namespace kiln::devbridge::game {

bool seh_read(uintptr_t, void*, size_t) { FAIL("unexpected game read"); return false; }
bool call_post_character(uintptr_t, void*, uint16_t, bool*) { FAIL("unexpected character post"); return false; }
bool call_post_slot(uintptr_t, void*, uint16_t, bool*) { FAIL("unexpected world post"); return false; }
bool call_post_area(uintptr_t, void*, uint8_t, bool*) { FAIL("unexpected Offline post"); return false; }
bool call_post_start(uintptr_t, void*, bool*) { FAIL("unexpected Start post"); return false; }

}  // namespace kiln::devbridge::game

TEST_CASE("load_world: startup requires the client, exact qualification and readiness before resolving game data") {
    KilnApi api{};
    api.size = sizeof api;
    api.side = []() -> uint32_t { return KILN_SIDE_CLIENT; };
    api.feature = [](KilnStr name) {
        CHECK(std::string_view(name.ptr, name.len) == "qualified/devbridge.load_world");
        return true;
    };
    static int constants;
    constants = 0;
    api.constant = [](KilnStr, int64_t*) -> KilnResult {
        ++constants;
        return KILN_ERR_NOT_FOUND;
    };
    api.session = [](KilnSessionInfo*) -> KilnResult { return KILN_OK; };
    KilnClientApi client{};
    client.header = {sizeof client, KILN_CLIENT_VERSION};
    client.state = [](KilnClientState* state) -> KilnResult {
        state->flags = KILN_CLIENT_LOCAL_PLAYER;  // support is known, but there is no player in the menu
        return KILN_OK;
    };
    GameMenuParams p;
    p.client = &client;
    p.api = &api;
    GameMenuResult expected = GameMenuResult::NotQualified;
    int lookups = 0;
    SUBCASE("short host table") { api.size = offsetof(KilnApi, side); }
    SUBCASE("server") {
        api.side = []() -> uint32_t { return KILN_SIDE_SERVER; };
        api.feature = [](KilnStr) { FAIL("a server cannot query the client feature"); return true; };
    }
    SUBCASE("unqualified client") { api.feature = [](KilnStr) { return false; }; }
    SUBCASE("no local player source") {
        p.client = nullptr;
        expected = GameMenuResult::Refused;
    }
    SUBCASE("missing session source") {
        api.session = nullptr;
        expected = GameMenuResult::Refused;
    }
    SUBCASE("short client service table") {
        client.header.size = offsetof(KilnClientApi, state);
        expected = GameMenuResult::Refused;
    }
    SUBCASE("local player observation unavailable") {
        client.state = [](KilnClientState*) -> KilnResult { return KILN_OK; };
        expected = GameMenuResult::Refused;
    }
    SUBCASE("session failed") {
        client.state = [](KilnClientState*) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
        expected = GameMenuResult::Refused;
    }
    SUBCASE("missing build constant") {
        lookups = 1;
        expected = GameMenuResult::Refused;
    }
    GameMenu out;
    std::string why;
    CHECK(game_menu_start(p, &out, &why) == expected);
    CHECK(constants == lookups);
    CHECK_FALSE(why.empty());
    CHECK_FALSE(out.load_world);
    CHECK_FALSE(out.character);
    CHECK_FALSE(out.poll);
    game_menu_stop();
}
