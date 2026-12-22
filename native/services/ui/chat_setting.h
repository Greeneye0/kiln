// SPDX-License-Identifier: MIT
// kiln.ui: the player's chat switches in kiln.json (chat_input_probe.cpp reads them once at start, but for a LiveSetting;
// host test tests/overlay_mode_test.cpp). No windows.h.
//
//   "ui": { "chatHistory": true }      Up/Down history in the game's chat field (off by default)
//   "ui": { "chatCompletion": false }  Tab completion of Kiln commands (on by default since 0.2.0-dev.29.22)
//   "ui": { "chatRich": false }        Kiln's rich lines in the game's chat (on by default; chat_rich.cpp)
//   "ui": { "chatClicks": false }      clickable Kiln lines in the game's chat (on by default; chat_click.cpp)
//   "ui": { "chatLog": false }         the chat log, memory only (on by default; chat_log.cpp)
//   "ui": { "chatLogLines": 2000 }     lines the chat log keeps, 200-10000 (chat_log.cpp)
//   "ui": { "wheelRings": false }      a wheel's sub-entries as one ring, not outer rings (on by default; wheel.cpp)
//
// KILN_CHAT_HISTORY / KILN_CHAT_COMPLETION, where they are set, win (chat_input_probe_install).
#pragma once
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <mutex>
#include <string>
#include <string_view>

#include "nlohmann/json.hpp"

namespace kui {

// kiln.json's text -> the switch `key` of its "ui" section: its value when it is a boolean; `fallback` (the setting's
// default) for a file, section or key that is missing, not readable or not a boolean. Comments allowed, as the core
// reads kiln.json.
inline bool chat_setting(std::string_view kiln_json, const char* key, bool fallback) {
    try {
        const auto doc = nlohmann::json::parse(kiln_json.begin(), kiln_json.end(), nullptr, false, true);
        if (!doc.is_object()) return fallback;
        const auto ui = doc.find("ui");
        if (ui == doc.end() || !ui->is_object()) return fallback;
        const auto v = ui->find(key);
        return v != ui->end() && v->is_boolean() ? v->get<bool>() : fallback;
    } catch (...) {
        return fallback;
    }
}

// A switch that has an environment variable too (KILN_UI_MEMORY_CHECK, KILN_FOG_PATCH): the variable, where it is set,
// wins over kiln.json. `forced` is chat_env_switch's answer: 1, 0, or -1 for unset (or anything else).
inline bool setting_with_env(int forced, bool from_kiln_json) { return forced >= 0 ? forced == 1 : from_kiln_json; }

// kiln.json's text -> the integer `key` of its "ui" section (chat_log.cpp: "chatLogLines"); `fallback` for a file,
// section or key that is missing, not readable or not an integer.
inline long long chat_setting_number(std::string_view kiln_json, const char* key, long long fallback) {
    try {
        const auto doc = nlohmann::json::parse(kiln_json.begin(), kiln_json.end(), nullptr, false, true);
        if (!doc.is_object()) return fallback;
        const auto ui = doc.find("ui");
        if (ui == doc.end() || !ui->is_object()) return fallback;
        const auto v = ui->find(key);
        return v != ui->end() && v->is_number_integer() ? v->get<long long>() : fallback;
    } catch (...) {
        return fallback;
    }
}

// A switch of kiln.json's "ui" section that works without a restart and may be asked for every frame, on any thread. The
// file's time and size are looked at once in kCheckMs, and the file is read again only when they changed. chat_setting's
// rules: `fallback` for a file, section or key that is missing, not readable or not a boolean.
class LiveSetting {
public:
    static constexpr uint64_t kCheckMs = 500;
    LiveSetting(const char* key, bool fallback) : key_(key), fallback_(fallback), value_(fallback) {}

    // `file()` -> kiln.json's path; called only when the file is looked at.
    template <typename File>
    bool get(uint64_t now_ms, File&& file) {
        std::lock_guard<std::mutex> lk(mu_);
        if (looked_ && now_ms - at_ms_ < kCheckMs) return value_;
        looked_ = true;
        at_ms_ = now_ms;
        try {
            const std::filesystem::path path = file();
            std::error_code no_time, no_size;
            // before the text is read: a change while it is being read is seen the next time
            const auto time = std::filesystem::last_write_time(path, no_time);
            const auto size = std::filesystem::file_size(path, no_size);
            const bool there = !no_time && !no_size;
            if (there && known_ && time == time_ && size == size_) return value_;
            known_ = false;  // until the text was read: a file that could not be opened is tried again
            value_ = fallback_;
            if (!there) return value_;
            std::ifstream in(path, std::ios::binary);
            if (!in) return value_;
            const std::string text((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
            ++reads_;
            value_ = chat_setting(text, key_, fallback_);
            time_ = time;
            size_ = size;
            known_ = !in.bad();
        } catch (...) {
            known_ = false;
            value_ = fallback_;
        }
        return value_;
    }
    uint32_t reads() const { return reads_; }  // tests: how often the text was read

private:
    std::mutex mu_;
    const char* key_;
    bool fallback_, value_;
    bool looked_ = false, known_ = false;
    uint64_t at_ms_ = 0;
    std::filesystem::file_time_type time_{};
    std::uintmax_t size_ = 0;
    uint32_t reads_ = 0;
};

}  // namespace kui
