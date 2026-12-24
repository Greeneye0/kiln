// SPDX-License-Identifier: MIT
// kiln-shroudforge: live progress counter for ShroudForge's startup asset pass (mod name, n of m).
// Other code in Kiln (the startup progress window, 1.0's start view, and kiln-prepass.exe's stdout IPC) reads this
// counter while the pass runs. Pure C++20 without Windows headers so tests/test-pass-progress.sh builds and checks it
// on Linux with ASan/UBSan.
#pragma once
#include <cstdint>
#include <mutex>
#include <optional>
#include <string>
#include <string_view>

#include "nlohmann/json.hpp"

namespace ksf::pass_progress {

constexpr size_t kMaxNameBytes = 160;

// Clean a UTF-8 label for single-line progress reporting: replace control characters with spaces, collapse runs of
// ASCII whitespace, and cut to kMaxNameBytes on a UTF-8 character boundary.
inline std::string clean_label(std::string_view raw) {
    std::string out;
    out.reserve(raw.size() < kMaxNameBytes ? raw.size() : kMaxNameBytes);
    bool last_space = true;
    for (unsigned char c : raw) {
        if (c < 0x20 || c == 0x7f) {
            if (!last_space) {
                out.push_back(' ');
                last_space = true;
            }
            continue;
        }
        if (c == ' ') {
            if (!last_space) {
                out.push_back(' ');
                last_space = true;
            }
            continue;
        }
        out.push_back(static_cast<char>(c));
        last_space = false;
    }
    while (!out.empty() && out.back() == ' ') out.pop_back();
    if (out.size() > kMaxNameBytes) {
        size_t cut = kMaxNameBytes;
        while (cut > 0 && (static_cast<unsigned char>(out[cut]) & 0xC0) == 0x80) --cut;
        out.resize(cut);
        while (!out.empty() && out.back() == ' ') out.pop_back();
    }
    return out;
}

struct Snapshot {
    bool active = false;
    uint64_t seq = 0;       // monotonically incremented on every begin/update/end
    std::string stage;      // "prepare", "mod", "commit", "done"
    std::string mod_id;     // current mod's manifest id (stage "mod")
    std::string mod_name;   // display name (falls back to mod_id when blank)
    uint32_t current = 0;   // n (1-based during "mod")
    uint32_t total = 0;     // m (total runnable startup mods)
};

class Counter {
    mutable std::mutex mu_;
    Snapshot state_;

public:
    void begin(std::string_view stage = "prepare") {
        std::lock_guard lock(mu_);
        state_.active = true;
        ++state_.seq;
        state_.stage = clean_label(stage.empty() ? std::string_view("prepare") : stage);
        state_.mod_id.clear();
        state_.mod_name.clear();
        state_.current = 0;
        state_.total = 0;
    }

    void update(std::string_view stage, std::string_view mod_id, std::string_view mod_name, uint32_t current,
                uint32_t total) {
        std::lock_guard lock(mu_);
        state_.active = true;
        ++state_.seq;
        state_.stage = clean_label(stage);
        state_.mod_id = clean_label(mod_id);
        state_.mod_name = clean_label(mod_name);
        if (state_.mod_name.empty()) state_.mod_name = state_.mod_id;
        state_.current = total > 0 && current > total ? total : current;
        state_.total = total;
    }

    void end() {
        std::lock_guard lock(mu_);
        state_.active = false;
        ++state_.seq;
        state_.stage = "done";
    }

    Snapshot read() const {
        std::lock_guard lock(mu_);
        return state_;
    }

    bool active() const {
        std::lock_guard lock(mu_);
        return state_.active;
    }
};

// Process-wide counter updated by kiln-shroudforge during shroudforge_prepare_startup and readable by other code.
inline Counter& current() {
    static Counter counter;
    return counter;
}

// Human-readable single-line status for Kiln's startup progress window.
inline std::string format_line(const Snapshot& s) {
    if (s.stage == "mod" && s.total > 0) {
        const std::string label = s.mod_name.empty() ? s.mod_id : s.mod_name;
        if (!label.empty()) {
            return "ShroudForge: " + label + " (" + std::to_string(s.current) + " of " + std::to_string(s.total) + ")";
        }
        return "ShroudForge: mod " + std::to_string(s.current) + " of " + std::to_string(s.total);
    }
    if (s.stage == "commit") return "ShroudForge: writing game data";
    return "ShroudForge: preparing mods";
}

// Machine-readable single-line JSON for kiln-prepass.exe stdout -> kiln-manage::prepass IPC.
inline std::string to_json_line(const Snapshot& s) {
    nlohmann::json j = {
        {"type", "progress"},
        {"stage", s.stage},
        {"modId", s.mod_id},
        {"modName", s.mod_name},
        {"current", s.current},
        {"total", s.total},
    };
    return j.dump(-1, ' ', false, nlohmann::json::error_handler_t::replace);
}

inline std::optional<Snapshot> parse_json_line(std::string_view line) {
    const auto doc = nlohmann::json::parse(line.begin(), line.end(), nullptr, false);
    if (doc.is_discarded() || !doc.is_object()) return std::nullopt;
    const auto type = doc.find("type");
    if (type == doc.end() || !type->is_string() || type->get<std::string>() != "progress") return std::nullopt;
    Snapshot s;
    s.active = true;
    if (const auto it = doc.find("stage"); it != doc.end() && it->is_string()) s.stage = clean_label(it->get<std::string>());
    if (const auto it = doc.find("modId"); it != doc.end() && it->is_string()) s.mod_id = clean_label(it->get<std::string>());
    if (const auto it = doc.find("modName"); it != doc.end() && it->is_string())
        s.mod_name = clean_label(it->get<std::string>());
    if (s.mod_name.empty()) s.mod_name = s.mod_id;
    if (const auto it = doc.find("current"); it != doc.end() && it->is_number_unsigned())
        s.current = static_cast<uint32_t>(it->get<uint64_t>());
    if (const auto it = doc.find("total"); it != doc.end() && it->is_number_unsigned())
        s.total = static_cast<uint32_t>(it->get<uint64_t>());
    if (s.total > 0 && s.current > s.total) s.current = s.total;
    return s;
}

}  // namespace ksf::pass_progress
