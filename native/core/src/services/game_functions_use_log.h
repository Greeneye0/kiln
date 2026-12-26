// SPDX-License-Identifier: MIT
// gate: binder raw (kiln.gate.functions: per-mod non-advanced use log limiter; plain logic, no game access)
// Portable (no Win32): compiled into kiln-core.dll (game_functions_service.cpp) and tested on Linux under ASan+UBSan
// and TSan (tests/gate_functions_test.cpp).
#pragma once

#include <cstddef>
#include <functional>
#include <map>
#include <string>
#include <string_view>
#include <unordered_set>
#include <utility>
#include <vector>

#include "kiln_api.h"

namespace kiln::gate::game_functions {

struct NonAdvancedUseSummary {
    std::string owner_name;
    size_t count = 0;
};

inline std::string format_non_advanced_summary(std::string_view owner_name, size_t count) {
    std::string out;
    out.reserve(owner_name.size() + 128);
    out += "game_functions: ";
    out += owner_name;
    out += " uses ";
    out += std::to_string(count);
    out += " more functions of the game that may change in any Kiln release (kiln/state/hooks.json lists them).";
    return out;
}

// hooks.cpp passes "query" for h_map_json (in-memory read) and "boot" / "world" / "change" when writing
// kiln/state/hooks.json. Only state-file writes flush and log the per-mod summary lines.
inline bool phase_writes_hooks_map(const char* phase) noexcept {
    return !phase || std::string_view(phase) != "query";
}

// Protected by the core's existing mutex. The report remembers every (name, function) pair for the
// process, but the eight individual notices and the pending count belong to one load of the mod.
class NonAdvancedUseLog {
public:
    static constexpr size_t kVerboseLimit = 8;
    enum class Notice { Repeat, Individual, Summary };

    Notice note(KilnOwner owner, const std::string& name, uint32_t func_idx) {
        auto& entry = by_name_[name];
        entry.owners.insert(owner);
        if (!entry.functions.insert(func_idx).second) return Notice::Repeat;
        if (entry.functions.size() <= kVerboseLimit) return Notice::Individual;
        ++entry.pending;
        return Notice::Summary;
    }

    void drain_summaries(std::vector<NonAdvancedUseSummary>& out) {
        for (auto& [name, entry] : by_name_) {
            if (!entry.pending) continue;
            out.push_back({name, entry.pending});
            entry.pending = 0;
        }
    }

    void retire(KilnOwner owner) {
        for (auto it = by_name_.begin(); it != by_name_.end(); ++it) {
            auto& owners = it->second.owners;
            if (!owners.erase(owner)) continue;
            if (owners.empty()) by_name_.erase(it);
            return;
        }
    }

private:
    struct Entry {
        std::unordered_set<KilnOwner> owners;
        std::unordered_set<uint32_t> functions;
        size_t pending = 0;
    };
    std::map<std::string, Entry> by_name_;
};

}  // namespace kiln::gate::game_functions
