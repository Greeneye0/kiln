// SPDX-License-Identifier: MIT
// See menu_wire.h. The names below are sigdb's (sigdb/symbols/client.d/menu-start.json); the values are not here.
#include "menu_wire.h"

#include <cstdio>

namespace kiln::devbridge {

const LayoutConstant kLayoutConstants[] = {
    {"menu/pregame.game_app", &MenuLayout::pregame_game_app},
    {"menu/pregame.save2", &MenuLayout::pregame_save2},
    {"menu/ui.data", &MenuLayout::ui_data},
    {"menu/ui.command_queue", &MenuLayout::ui_command_queue},
    {"menu/queue.count", &MenuLayout::queue_count},
    {"menu/app.mode", &MenuLayout::mode},
    {"menu/app.session_name", &MenuLayout::session_name},
    {"menu/app.play_slot", &MenuLayout::play_slot},
    {"menu/app.play_slot_set", &MenuLayout::play_slot_set},
    {"menu/app.adventure", &MenuLayout::adventure},
    {"menu/world.list_job", &MenuLayout::world_list_job},
    {"menu/world.list_state", &MenuLayout::world_list_state},
    {"menu/world.records", &MenuLayout::world_records},
    {"menu/world.storage_stride", &MenuLayout::world_storage_stride},
    {"menu/world.record_size", &MenuLayout::world_record_size},
    {"menu/world.record_name", &MenuLayout::world_record_name},
    {"menu/character.list_job", &MenuLayout::character_list_job},
    {"menu/character.records", &MenuLayout::character_records},
    {"menu/character.storage_stride", &MenuLayout::character_storage_stride},
    {"menu/character.record_size", &MenuLayout::character_record_size},
    {"menu/character.record_name", &MenuLayout::character_record_name},
    {"menu/save2.selected_world", &MenuLayout::selected_world},
    {"menu/save2.selected_world_valid", &MenuLayout::selected_world_valid},
    {"menu/save2.selected_character", &MenuLayout::selected_character},
    {"menu/save2.selected_character_valid", &MenuLayout::selected_character_valid},
};
const size_t kLayoutConstantCount = sizeof kLayoutConstants / sizeof kLayoutConstants[0];

namespace {

// A constant that must exist and fit [1, max]. "" and *out set, or one sentence.
std::string need(const ConstantFn& constants, const char* name, int64_t max, int64_t* out) {
    const std::optional<int64_t> v = constants ? constants(name) : std::nullopt;
    if (!v) return std::string("the constant ") + name + " is not defined on this game build";
    if (*v < 1 || *v > max) {
        char t[64];
        std::snprintf(t, sizeof t, " is %lld, not in 1..%lld", static_cast<long long>(*v), static_cast<long long>(max));
        return std::string("the constant ") + name + t;
    }
    *out = *v;
    return {};
}

std::string need_id(const ConstantFn& constants, const char* name, uint8_t* out) {
    int64_t v = 0;
    std::string why = need(constants, name, 255, &v);
    if (why.empty()) *out = static_cast<uint8_t>(v);
    return why;
}

std::string hex_byte(uint8_t b) {
    char t[8];
    std::snprintf(t, sizeof t, "0x%02x", b);
    return t;
}

}  // namespace

std::string fill_menu_layout(const ConstantFn& constants, MenuLayout* out) {
    MenuLayout l;
    for (size_t i = 0; i < kLayoutConstantCount; ++i) {
        int64_t v = 0;
        std::string why = need(constants, kLayoutConstants[i].name, 0xFFFFFFFFll, &v);
        if (!why.empty()) return why;
        l.*(kLayoutConstants[i].field) = static_cast<uint32_t>(v);
    }
    if (!l.complete()) return "the menu layout is not complete";  // a field with no constant behind it
    *out = l;
    return {};
}

std::string fill_poster_ids(const ConstantFn& constants, PosterIds* out) {
    PosterIds ids;
    const struct {
        const char* name;
        uint8_t* field;
    } wanted[] = {{"menu/cmd.select_character", &ids.select_character},
                  {"menu/cmd.select_world", &ids.select_world},
                  {"menu/cmd.session_area", &ids.session_area},
                  {"menu/cmd.start", &ids.start},
                  {"menu/cmd.delete_world", &ids.delete_world}};
    for (const auto& w : wanted) {
        std::string why = need_id(constants, w.name, w.field);
        if (!why.empty()) return why;
    }
    *out = ids;
    return {};
}

std::string poster_ids_problem(const PosterIds& ids) {
    const struct {
        const char* name;
        uint8_t id;
    } posters[] = {{"select_character", ids.select_character},
                   {"select_world", ids.select_world},
                   {"session_area", ids.session_area},
                   {"start", ids.start}};
    for (size_t i = 0; i < 4; ++i) {
        if (posters[i].id == 0) return std::string("the ") + posters[i].name + " command id is 0";
        if (posters[i].id == ids.delete_world)
            return std::string("the ") + posters[i].name + " command id " + hex_byte(posters[i].id) +
                   " is the command that deletes a world";
        for (size_t j = i + 1; j < 4; ++j)
            if (posters[i].id == posters[j].id)
                return std::string("the ") + posters[i].name + " and " + posters[j].name + " commands have the same id " +
                       hex_byte(posters[i].id);
    }
    if (ids.delete_world == 0) return "the delete command id is 0";
    return {};
}

std::string poster_problem(const PosterSite& site, uint8_t forbidden, const ReadFn& read) {
    const std::string name = site.name ? site.name : "a poster";
    if (!site.entry || !site.id_site) return name + ": its address or the address of its command id byte is not known";
    if (site.id_site <= site.entry || site.id_site - site.entry > kPosterBodyMax)
        return name + ": its command id byte is not inside its code";
    if (site.id == 0 || site.id == forbidden) return name + ": the command id " + hex_byte(site.id) + " is not one to post";
    uint8_t live = 0;
    if (!read || !read(site.id_site, &live, 1)) return name + ": its command id byte could not be read";
    if (live != site.id)
        return name + ": its code writes the command id " + hex_byte(live) + ", not " + hex_byte(site.id);
    return {};
}

}  // namespace kiln::devbridge
