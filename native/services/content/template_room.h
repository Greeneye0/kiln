// SPDX-License-Identifier: MIT
// kiln.content: how many creature templates are left. (stub: the test runs red against it)
#pragma once
#include <algorithm>
#include <array>
#include <cstdint>
#include <functional>
#include <optional>
#include <string>
#include <utility>
#include <vector>

namespace kc::gd::room {

using Guid = std::array<uint8_t, 16>;
using Reader = std::function<bool(uintptr_t at, void* out, size_t n)>;
struct Layout {
    int64_t storage, tmpl_array, count, cap, map, map_cap, map_bits, map_keys;
};
struct Table {
    uint64_t cap = 0;
    std::vector<Guid> guids;
};
inline bool read_table(const Reader&, uintptr_t, const Layout&, Table*) { return false; }
struct Added {
    std::string who;
    bool loader = false;
};
using Classify = std::function<std::optional<Added>(const Guid&)>;
struct Room {
    std::optional<uint64_t> game;
    uint64_t added() const { return 0; }
    uint64_t loaders() const { return 0; }
    uint64_t left() const { return 0; }
};
inline Room tally(const Table&, const Classify&, bool, std::optional<uint64_t>) { return {}; }
inline std::string line(const Room&) { return {}; }
inline bool low(const Room&) { return false; }
inline std::string warning(const Room&) { return {}; }
inline std::string users(const Room&) { return {}; }
struct Said {
    std::optional<std::string> line, warning;
};
struct Voice {
    Said say(const Room&) { return {}; }
};
struct Settle {
    bool look(uint64_t) { return false; }
    void reset() {}
};
inline std::optional<uint64_t> remembered(const std::string&, const std::string&) { return std::nullopt; }
inline std::string remember(const std::string&, const std::string&, uint64_t) { return {}; }
struct Counts {
    bool known = false;
    uint64_t capacity = 0, game = 0, mods = 0, loaders = 0;
};
inline Counts counts(const Room&) { return {}; }

}  // namespace kc::gd::room
