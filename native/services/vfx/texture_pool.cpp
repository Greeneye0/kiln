// SPDX-License-Identifier: MIT
#include "texture_pool.h"

#include <algorithm>
#include <set>

namespace kvx::texpool {
namespace {

constexpr char kMissPool[] = "[graphics] Could not create texture '";
constexpr char kMissSlot[] = "[texture_loader] Failed to create texture id '";
constexpr size_t kNamed = 4;  // mods a line names

uint64_t round_up(uint64_t v, uint64_t step) { return (v + step - 1) / step * step; }

std::string mib(uint64_t bytes) { return std::to_string((bytes + kMiB / 2) / kMiB); }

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

uint64_t short_of(const Plan& p) {
    const uint64_t wanted = p.need.bytes + kReserve, added = p.pool - p.game.pool;
    return wanted > added ? wanted - added : 0;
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
    return skip ? memory / 32 : std::min(memory / 16, 1024 * kMiB);
}

Plan plan(const Game& game, Need need, bool active, const std::function<bool(uint32_t)>& bindless_has) {
    Plan p;
    p.game = game;
    p.need = std::move(need);
    p.pool = game.pool;
    p.slots = game.slots;
    if (!active) return p;
    const uint64_t room = p.need.textures ? std::max(p.need.bytes, kModRoom >> (2 * std::min(game.skip, 3u))) : 0;
    const uint64_t target = round_up(game.pool + std::min(room + kReserve, most_added(game.memory, game.skip)), kMiB);
    p.pool = std::max(game.pool, std::min(target, kPoolMax));
    p.short_bytes = short_of(p);
    if (p.need.textures) {
        const uint64_t all = round_up(uint64_t{game.slots} + p.need.textures, kSlotStep);
        const uint32_t slots = static_cast<uint32_t>(std::max<uint64_t>(game.slots, std::min<uint64_t>(all, kSlotMax)));
        if (slots > game.slots && bindless_has && bindless_has(slots + kBindlessHeadroom)) p.slots = slots;
    }
    return p;
}

std::vector<uint64_t> smaller_pools(const Plan& p) {
    std::vector<uint64_t> out;
    const uint64_t added = p.pool - p.game.pool;
    if (added / 2 > kReserve) out.push_back(p.game.pool + round_up(added / 2, kMiB));
    if (added > kReserve) out.push_back(p.game.pool + kReserve);
    out.push_back(p.game.pool);
    return out;
}

Plan smaller(const Plan& p, uint64_t pool) {
    Plan s = p;
    s.refused = p.pool;
    s.pool = pool;
    if (pool == p.game.pool) s.slots = p.game.slots;  // the last try: the game's values as they were
    s.short_bytes = short_of(s);
    return s;
}

std::string boot_line(const Plan& p) {
    if (p.refused && p.pool == p.game.pool) {
        std::string out = "effect textures: the game could not make a pool of " + mib(p.refused) + " MiB: it has its own " + mib(p.pool) + " MiB";
        if (p.need.textures) out += ", and " + theirs(p.need) + " share it. Some effects will be invisible";
        return out;
    }
    std::string out = "effect textures: the game's " + mib(p.game.pool) + " MiB";
    out += p.need.textures ? " and " + mib(p.need.bytes) + " MiB of mods (" + mod_list(p.need.mods, false, "") + ")"
                           : ", mods bring none of their own,";
    out += " in a pool of " + mib(p.pool) + " MiB, " + std::to_string(p.slots) + " texture slots";
    if (p.slots != p.game.slots)
        out += " (the game's " + std::to_string(p.game.slots) + ")";
    else if (p.need.textures && p.slots < uint64_t{p.game.slots} + p.need.textures)
        out += " (no room for more)";
    if (p.refused) out += ". The game could not make a pool of " + mib(p.refused) + " MiB";
    if (p.short_bytes && p.refused) {
        out += ": " + mib(p.short_bytes) + " MiB do not fit, and some effects will be invisible";
    } else if (p.short_bytes) {
        const uint64_t added = p.pool - p.game.pool;
        out += ". ";
        if (p.game.memory && p.pool < kPoolMax)
            out += mib(p.game.memory) + " MiB of graphics memory allow " + mib(added) + " MiB more at most";
        else if (!p.game.memory)
            out += "The graphics memory is not known, so Kiln adds " + mib(added) + " MiB at most";
        else
            out += "One pool holds " + mib(kPoolMax) + " MiB at most";
        out += ": " + mib(p.short_bytes) + " MiB do not fit, and some effects will be invisible";
    }
    return out;
}

std::string off_line(const Need& need) {
    return "effect textures: Kiln can't enlarge the game's pool on this game build, so " + theirs(need) +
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
