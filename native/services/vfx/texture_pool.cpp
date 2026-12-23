// SPDX-License-Identifier: MIT
#include "texture_pool.h"

#include <algorithm>
#include <set>
#include <utility>

namespace kvx::texpool {
namespace {

constexpr char kMissPool[] = "[graphics] Could not create texture '";
constexpr char kMissSlot[] = "[texture_loader] Failed to create texture id '";
constexpr size_t kNamed = 4;  // mods a line names

uint64_t round_up(uint64_t v, uint64_t step) { return (v + step - 1) / step * step; }

// Whole MiB; something small is 1, not 0.
std::string mib(uint64_t bytes) { return std::to_string(std::max<uint64_t>((bytes + kMiB / 2) / kMiB, bytes ? 1 : 0)); }

// "More Spells 127, GlimmerFX 119[ MiB] and 2 more": the largest first; by bytes, or by textures.
std::string mod_list(const std::vector<ModUse>& mods, bool count, const char* unit) {
    std::vector<ModUse> sorted = mods;
    if (count)
        std::stable_sort(sorted.begin(), sorted.end(), [](const ModUse& a, const ModUse& b) { return a.textures > b.textures; });
    std::string out;
    for (size_t i = 0; i < sorted.size() && i < kNamed; ++i)
        out += (i ? ", " : "") + sorted[i].mod + " " + (count ? std::to_string(sorted[i].textures) : mib(sorted[i].bytes)) + unit;
    if (sorted.size() > kNamed) out += " and " + std::to_string(sorted.size() - kNamed) + " more";
    return out;
}

// The share of a full-size figure that is left when the card leaves `skip` levels out: a quarter for each.
uint64_t at_size(uint64_t full, uint32_t skip) { return full >> (2 * std::min(skip, 3u)); }

// What the pool should have beyond the game's own size.
uint64_t wanted(const Need& need, uint32_t skip) { return need.bytes + need.textures * kDriverRoom + at_size(kReserve, skip); }

uint64_t short_of(const Plan& p) {
    const uint64_t want = p.need.textures ? wanted(p.need, p.game.skip) : 0, added = p.pool - p.game.pool;
    return want > added ? want - added : 0;
}

// "the mods' 127 MiB (More Spells 127)"
std::string theirs(const Need& need) { return "the mods' " + mib(need.bytes) + " MiB (" + mod_list(need.mods, false, "") + ")"; }

}  // namespace

Need sum(const std::vector<Texture>& textures, uint32_t skip) {
    Need need;
    std::set<std::string> seen;
    for (const Texture& t : textures) {
        if (!seen.insert(t.id).second) continue;
        const uint64_t bytes = texture_bytes(t, skip);
        need.bytes += bytes;
        need.textures++;
        auto use = std::find_if(need.mods.begin(), need.mods.end(), [&](const ModUse& m) { return m.mod == t.mod; });
        if (use == need.mods.end()) use = need.mods.insert(need.mods.end(), ModUse{t.mod, 0, 0});
        use->bytes += bytes;
        use->textures++;
    }
    std::sort(need.mods.begin(), need.mods.end(),
              [](const ModUse& a, const ModUse& b) { return a.bytes != b.bytes ? a.bytes > b.bytes : a.mod < b.mod; });
    return need;
}

uint64_t most_added(uint64_t memory, uint32_t skip) {
    if (!memory) return (skip ? 32 : 256) * kMiB;
    return memory / (skip ? 32 : 16);
}

Plan plan(const Game& game, Need need) {
    Plan p;
    p.game = game;
    p.need = std::move(need);
    p.pool = game.pool;
    if (!p.need.textures) return p;
    const uint64_t want = std::max(wanted(p.need, game.skip), at_size(kModRoom + kReserve, game.skip));
    const uint64_t added = std::min(round_up(want, kMiB), most_added(game.memory, game.skip) / kMiB * kMiB);
    p.pool = std::max(game.pool, std::min(game.pool + added, kPoolMax));
    p.short_bytes = short_of(p);
    return p;
}

Plan refused(const Plan& p) {
    Plan own = p;
    own.refused = p.pool;
    own.pool = p.game.pool;
    own.short_bytes = short_of(own);
    return own;
}

std::string boot_line(const Plan& p, bool made) {
    if (!made) {
        std::string out = "effect textures: the game could not make ";
        if (p.refused) out += "a pool of " + mib(p.refused) + " MiB, nor ";
        return out + "its own of " + mib(p.pool) + " MiB: not enough graphics memory is free. Effects will be missing";
    }
    if (p.refused)
        return "effect textures: the game could not make a pool of " + mib(p.refused) + " MiB: it has its own " + mib(p.pool) + " MiB, and " +
               theirs(p.need) + " share it. Some effects may be invisible";
    std::string out = "effect textures: the game's " + mib(p.game.pool) + " MiB and " + mib(p.need.bytes) + " MiB of mods (" +
                      mod_list(p.need.mods, false, "") + ") in a pool of " + mib(p.pool) + " MiB";
    if (p.short_bytes) {
        const std::string added = mib(p.pool - p.game.pool);
        out += ". ";
        if (p.pool >= kPoolMax)
            out += "One pool holds " + mib(std::max(p.pool, kPoolMax)) + " MiB at most";
        else if (p.game.memory)
            out += mib(p.game.memory) + " MiB of graphics memory allow " + added + " MiB more at most";
        else
            out += "The graphics memory is not known, so Kiln adds " + added + " MiB at most";
        out += ": " + mib(round_up(p.short_bytes, kMiB)) + " MiB may not fit, and some effects may be invisible";
    }
    if (p.slots_short())
        out += ". The mods' " + std::to_string(p.need.textures) + " textures and the game's " + std::to_string(kOwnTextures) + " are more than its " +
               std::to_string(p.game.slots) + " texture slots, and some effects may be invisible";
    return out;
}

std::string off_line(const Need& need) {
    return "effect textures: Kiln can't enlarge the game's pool in this start, so " + theirs(need) +
           " share the game's own. Some effects may be invisible";
}

bool parse_game_line(std::string_view line, Miss* out) {
    if (const size_t at = line.find(kMissPool); at != std::string_view::npos) {
        const std::string_view rest = line.substr(at + sizeof kMissPool - 1);
        const size_t end = rest.find('\'');
        if (end == std::string_view::npos) return false;
        *out = {false, std::string(rest.substr(0, end))};
        return true;
    }
    if (line.find(kMissSlot) == std::string_view::npos) return false;
    if (line.find("out of (free list) memory") == std::string_view::npos && line.find("out of (map) memory") == std::string_view::npos)
        return false;
    *out = {true, {}};
    return true;
}

bool first_miss(std::string_view line, std::atomic<bool>& said, Miss* out) {
    if (said.load(std::memory_order_relaxed) || !parse_game_line(line, out)) return false;
    return !said.exchange(true);
}

std::string warning(const Miss& miss, const Need& need, uint32_t slots) {
    std::string out = miss.slot ? "effect textures: all " + (slots ? std::to_string(slots) + " " : std::string()) +
                                      "of the game's texture slots are in use: effects that need another texture are invisible"
                                : "effect textures: no room in the game's pool for '" + miss.name + "': effects that use it are invisible";
    if (!need.mods.empty()) out += ". Most used by " + mod_list(need.mods, miss.slot, miss.slot ? "" : " MiB");
    return out;
}

}  // namespace kvx::texpool
