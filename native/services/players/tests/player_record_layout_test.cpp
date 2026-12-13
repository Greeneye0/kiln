// SPDX-License-Identifier: MIT
// Exercise the record and admin copy bounds with synthetic sigdb constants.
#include "kiln_api.h"
#include <cassert>
#include <cstddef>
#include <string_view>

static KilnApi api{};
static const KilnApi* g_api = &api;
static std::string_view changed;
static int64_t replacement;
static bool constant(std::string_view field, int64_t* value) {
    *value = field == changed ? replacement : field == "players/rec.stride" ? 128 :
             field == "players/info.stride" ? 160 : 4;
    return true;
}
#include "player_record_layout.inc"

int main() {
    api.feature = [](KilnStr) { return true; };
    load_layout();
    assert(L.records && L.admin);
    for (const auto field : {"players/rec.peer", "players/rec.group", "players/rec.state", "players/rec.permissions",
                             "players/rec.entity", "players/rec.account", "players/rec.name", "players/info.admin", "players/info.handle"}) {
        changed = field;
        const bool admin = changed.starts_with("players/info.");
        for (const auto invalid : {int64_t{-1}, INT64_MAX}) {
            replacement = invalid;
            load_layout();
            assert(L.records == admin && L.admin != admin);
        }
    }
    changed = "players/rec.peer";
    replacement = kRecCopy - sizeof(uint32_t);
    load_layout();
    assert(L.records);
    ++replacement;
    load_layout();
    assert(!L.records);
}
