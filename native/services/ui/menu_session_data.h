// SPDX-License-Identifier: MIT
// gate: binder localRender (the client menu's own command and save records)
// gate: raw-function the UI context and the embedded command-id bytes are data anchors, never called
#pragma once
#include <array>
#include <charconv>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <string>
#include <string_view>
#include "sessions.h"
#include "ui.h"

namespace kui::sessions {
using Address = uintptr_t;

inline bool copy(void* dst, Address a, size_t size) noexcept {
    if (!a || size > UINTPTR_MAX - a) return false;
    __try {
        std::memcpy(dst, reinterpret_cast<const void*>(a), size);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
template<class T> bool get(Address a, T& v) { return copy(&v, a, sizeof v); }
template<class T> bool put(Address a, T v) noexcept {
    if (!a) return false;
    __try {
        std::memcpy(reinterpret_cast<void*>(a), &v, sizeof v);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

// Map the destination of the settings branch back to the unique byte accepted by the game's switch.
inline uint32_t save_command(Address base, Address branch, uint32_t bias, uint32_t limit,
                             uint32_t indices, uint32_t targets) {
    if (!base || branch <= base || bias < 128 || bias > 255 || limit >= bias || indices <= targets) return 0;
    uint32_t command{};
    for (uint32_t i = 0; i <= limit; ++i) {
        uint8_t slot{};
        uint32_t dest{};
        if (!get(base + indices + i, slot) || slot >= (indices - targets) / sizeof dest ||
            !get(base + targets + slot * sizeof dest, dest)) return 0;
        if (base + dest != branch) continue;
        if (command) return 0;
        command = 256 - bias + i;
    }
    return command;
}

struct Layout {
    Address root{}, ids[4]{};
    uint32_t data{}, queue{}, count{}, capacity{}, entries{}, used{}, starting{}, option{}, start_option{}, error_visible{};
    uint32_t text_length{}, page{}, list{}, text{}, password{}, close{}, join{}, choose_char{}, choose_world{}, area{}, play{}, erase{};
    uint32_t save{}, app{}, mode{}, play_slot{}, play_valid{}, adventure{}, selected_world{}, selected_character{};
    uint32_t valid_world{}, valid_character{}, list_state{};
    struct Records { uint32_t job{}, start{}, step{}, stride{}, name{}; } worlds, characters;
    uint32_t config{}, size{}, background{}, node{};
    uint32_t player_count{}, first_player{}, access_offset{}, save_settings{};
    Address save_id{};
    bool writes{}, tiles{};

    bool resolve() {
        auto field = [](const char* name, uint32_t& value) {
            int64_t x = 0;
            if (g_api->constant({name, std::strlen(name)}, &x) != KILN_OK || x <= 0 || x > UINT32_MAX) return false;
            value = static_cast<uint32_t>(x);
            return true;
        };
        auto anchor = [](const char* name, Address& value) {
            return g_api->symbol({name, std::strlen(name)}, &value) == KILN_OK && value;
        };
        if (!anchor("ui/UiApp", root)) return false;
        // Keep reads independent of the save command. A missing probe must not disable ordinary play.
        if (field("menu/settings.count", player_count) && field("menu/settings.first", first_player) &&
            field("menu/settings.access", access_offset) && uint64_t(first_player) + access_offset < player_count) {
            Address branch{};
            uint32_t bias{}, limit{}, indices{}, targets{};
            constexpr char save_feature[] = "ui.menu_save_access";
            if (g_api->feature({save_feature, sizeof save_feature - 1}) && anchor("menu/PostSaveSettings.id", save_id) &&
                anchor("menu/SaveSettings.case", branch) && field("menu/settings.bias", bias) &&
                field("menu/settings.limit", limit) && field("menu/settings.indices", indices) &&
                field("menu/settings.targets", targets))
                save_settings = save_command(reinterpret_cast<Address>(GetModuleHandleW(nullptr)), branch,
                                             bias, limit, indices, targets);
        } else access_offset = 0;
        constexpr char tile_layout[] = "ui.play_tiles";
        tiles = g_api->feature({tile_layout, sizeof(tile_layout) - 1}) &&
                field("ui/ui.config", config) && field("ui/scope.node", node) && node <= 248 &&
                field("menu/tile.size", size) && field("menu/tile.background", background);
        constexpr char checked[] = "qualified/devbridge.load_world";
        constexpr char feature[] = "ui.menu_sessions";
        writes = g_api->feature({checked, sizeof(checked) - 1}) && g_api->feature({feature, sizeof(feature) - 1}) &&
            field("menu/start.option", start_option) &&
            field("menu/ui.data", data) && field("menu/ui.command_queue", queue) &&
            field("menu/queue.count", count) && field("menu/queue.capacity", capacity) &&
            field("menu/queue.entries", entries) && field("menu/queue.used", used) &&
            field("menu/ui.starting", starting) && field("menu/ui.start_option", option) &&
            field("menu/error.visible", error_visible) && field("menu/text.length", text_length) &&
            field("menu/world.page", page) && field("menu/cmd.list", list) &&
            field("menu/cmd.text", text) && field("menu/cmd.password", password) &&
            field("menu/cmd.close_browser", close) && field("menu/cmd.join", join) &&
            field("menu/cmd.select_character", choose_char) && field("menu/cmd.select_world", choose_world) &&
            field("menu/cmd.session_area", area) && field("menu/cmd.start", play) && field("menu/cmd.delete_world", erase) &&
            anchor("menu/PostSelectCharacter.id", ids[0]) && anchor("menu/PostSelectWorld.id", ids[1]) &&
            anchor("menu/PostSessionArea.id", ids[2]) && anchor("menu/PostStart.id", ids[3]) &&
            field("menu/pregame.save2", save) && field("menu/pregame.game_app", app) &&
            field("menu/app.mode", mode) && field("menu/app.play_slot", play_slot) &&
            field("menu/app.play_slot_set", play_valid) && field("menu/app.adventure", adventure) &&
            field("menu/save2.selected_world", selected_world) && field("menu/save2.selected_character", selected_character) &&
            field("menu/save2.selected_world_valid", valid_world) && field("menu/save2.selected_character_valid", valid_character) &&
            field("menu/world.list_state", list_state) && field("menu/world.list_job", worlds.job) &&
            field("menu/world.records", worlds.start) && field("menu/world.record_size", worlds.step) &&
            field("menu/world.storage_stride", worlds.stride) && field("menu/world.record_name", worlds.name) &&
            field("menu/character.list_job", characters.job) && field("menu/character.records", characters.start) &&
            field("menu/character.record_size", characters.step) && field("menu/character.storage_stride", characters.stride) &&
            field("menu/character.record_name", characters.name);
        return true;
    }
    bool verified() const {
        if (!writes || text_length != 1026) return false;
        const uint32_t numbers[] = {choose_char, choose_world, area, play, erase, list, text, password, close, join};
        bool seen[256]{};
        for (uint32_t id : numbers) {
            if (!id || id > 255 || seen[id]) return false;
            seen[id] = true;
        }
        for (unsigned i = 0; i < 4; ++i) {
            uint8_t live{};
            if (!get(ids[i], live) || live != numbers[i]) return false;
        }
        return true;
    }
    bool can_save() const {
        uint8_t live{};
        return save_settings && save_settings != erase && get(save_id, live) && live == save_settings;
    }
};
inline Layout layout;

struct Menu {
    Address ui{}, data{}, queue{}, entries{};
    uint64_t capacity{};
    uint32_t used{};
    uint8_t latch{};
    bool open() {
        Address state{};
        return layout.writes && get(layout.root, ui) && ui && get(ui + layout.data, data) && data &&
               get(data, state) && state && get(data + layout.starting, latch) && get(data + layout.queue, queue) && queue &&
               get(queue + layout.capacity, capacity) && get(queue + layout.entries, entries) && entries &&
               get(queue + layout.used, used);
    }
    bool count_is(uint64_t n) const {
        uint64_t count{};
        return get(queue + layout.count, count) && count == n && n <= capacity;
    }
    Address access_byte() const {
        uint64_t players{};
        if (!data || !layout.access_offset || !get(data + layout.player_count, players) || !players) return 0;
        return data + layout.first_player + layout.access_offset;
    }
    uint8_t access() const {
        uint8_t value{};
        if (get(access_byte(), value) && value <= KILN_ACCESS_PUBLIC) return value;
        return KILN_ACCESS_UNKNOWN;
    }
    Address command(unsigned index, uint32_t id) const {
        Address p{};
        uint8_t actual{};
        if (index >= capacity || !get(entries + index * sizeof p, p) || !get(p, actual) || actual != id) return 0;
        return p;
    }
    // Only batches started with an empty queue. A failed second post must never leave the first one active.
    bool rewind(unsigned max) const {
        uint64_t n{};
        if (!get(queue + layout.count, n) || n > max) return false;
        return put(queue + layout.count, uint64_t{}) && put(queue + layout.used, used) && put(data + layout.starting, latch);
    }
    void* context() const { return reinterpret_cast<void*>(ui); }
};

struct Selection {
    uint16_t world{}, character{};
    uint8_t mode{};
    bool valid() const {
        return (world >> 8) <= 1 && (character >> 8) <= 1 && (world & 255) >= 1 && (world & 255) <= 10 &&
               (character & 255) >= 1 && (character & 255) <= 16 && (mode == KILN_MENU_OFFLINE || mode == KILN_MENU_HOSTED);
    }
};
struct Saves {
    Address save{}, app{};
    bool open(Address pg) {
        return pg && get(pg + layout.save, save) && save && get(pg + layout.app, app) && app;
    }
    bool lobby() const {
        uint32_t mode{};
        return app && get(app + layout.mode, mode) && mode == 0;
    }
    bool loaded() const {
        uint8_t a{}, b{}, s{};
        return save && get(save + layout.worlds.job, a) && a != 1 && get(save + layout.characters.job, b) && b != 1 &&
               get(save + layout.list_state, s) && s == 3;
    }
    Selection current() const {
        Selection v;
        uint8_t world{}, character{}, play{}, adventure{};
        uint16_t chosen{};
        if (!save || !app || !get(save + layout.valid_world, world) || !world ||
            !get(save + layout.valid_character, character) || !character ||
            !get(save + layout.selected_world, v.world) || !get(save + layout.selected_character, v.character) ||
            !get(app + layout.play_slot, chosen) || !get(app + layout.play_valid, play) || play != 1 ||
            !get(app + layout.adventure, adventure) || adventure || chosen != v.world) return {};
        return v;
    }
    bool matches(Selection want) const {
        auto v = current();
        return want.valid() && v.world == want.world && v.character == want.character;
    }
    bool record(const Layout::Records& r, uint16_t slot, KilnMenuSlot& out) const {
        const Address row = save + r.start + (slot >> 8) * r.stride + ((slot & 255) - 1) * r.step;
        uint8_t state{};
        if (!save || !get(row, state) || (state != 2 && state != 3 && state != 4)) return false;
        out = {};
        out.slot = slot;
        struct View { Address text; uint64_t n; } name{};
        if (get(row + r.name, name) && name.n && name.n <= sizeof out.name && copy(out.name, name.text, name.n))
            out.length = static_cast<uint16_t>(name.n);
        return true;
    }
    uint8_t list(const Layout::Records& r, int slots, KilnMenuSlot* dest) const {
        uint8_t n = 0;
        for (int store : {0, 1})
            for (int i = 1; i <= slots; ++i)
                if (record(r, static_cast<uint16_t>(store * 256 + i), dest[n])) ++n;
        return n;
    }
};

struct Endpoint {
    uint32_t ip{};
    uint16_t port{};
    uint64_t steam{};
    bool parse(std::string_view value) {
        if (value.starts_with("steam:")) {
            value.remove_prefix(6);
            auto res = std::from_chars(value.data(), value.data() + value.size(), steam);
            return res.ec == std::errc{} && res.ptr == value.data() + value.size() && steam;
        }
        for (int i = 0; i < 4; ++i) {
            const auto sep = value.find(i == 3 ? ':' : '.');
            if (sep == value.npos) return false;
            uint8_t octet{};
            auto res = std::from_chars(value.data(), value.data() + sep, octet);
            if (res.ec != std::errc{} || res.ptr != value.data() + sep) return false;
            ip = (ip << 8) | octet;
            value.remove_prefix(sep + 1);
        }
        auto res = std::from_chars(value.data(), value.data() + value.size(), port);
        return res.ec == std::errc{} && res.ptr == value.data() + value.size() && ip && port;
    }
    void format(char (&out)[64]) const {
        if (ip && port)
            std::snprintf(out, sizeof out, "%u.%u.%u.%u:%u", ip >> 24, ip >> 16 & 255, ip >> 8 & 255, ip & 255, unsigned(port));
        else if (steam) std::snprintf(out, sizeof out, "steam:%llu", static_cast<unsigned long long>(steam));
    }
};

// Only successful destinations. No command bytes, free-form fields, player names or passwords cross this boundary.
struct History {
    Selection last;
    uint8_t last_access = KILN_ACCESS_UNKNOWN;
    Endpoint server;
    std::filesystem::path file;

    void load() {
        if (!g_api->path) return;
        char dir[4096];
        size_t n{};
        if (g_api->path(KILN_PATH_STATE, dir, sizeof dir, &n) || !n || n >= sizeof dir) return;
        file = std::filesystem::path(std::u8string_view(reinterpret_cast<const char8_t*>(dir), n)) / "menu-sessions.txt";
        std::ifstream f(file);
        last_access = KILN_ACCESS_UNKNOWN;
        unsigned mode{};
        Selection picked;
        Endpoint target;
        if (f >> picked.world >> picked.character >> mode >> target.ip >> target.port >> target.steam) {
            picked.mode = static_cast<uint8_t>(mode);
            if (mode <= 2 && picked.valid()) last = picked;
            if ((target.ip && target.port) || target.steam) server = target;
            unsigned saved{};
            if (f >> saved && saved >= KILN_ACCESS_INVITE_ONLY && saved <= KILN_ACCESS_PUBLIC)
                last_access = static_cast<uint8_t>(saved);
        }
    }
    void store() const {
        if (file.empty()) return;
        std::ofstream f(file);
        f << last.world << ' ' << last.character << ' ' << unsigned(last.mode) << ' ' << server.ip << ' '
          << server.port << ' ' << server.steam << ' ' << unsigned(last_access) << '\n';
    }
};
}  // namespace kui::sessions
