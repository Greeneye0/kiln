// SPDX-License-Identifier: MIT
#include "data_store.h"

#include <algorithm>
#include <set>
#include <utility>

namespace kvx::datastore {
namespace {

constexpr size_t kNamed = 4;  // mods a line names
constexpr uint64_t kMaxPendingBits = 0x10000;  // more is no count of a VFX table

// Whole KiB; something small is 1, not 0.
std::string kib(uint64_t bytes) { return std::to_string(std::max<uint64_t>((bytes + kKiB / 2) / kKiB, bytes ? 1 : 0)); }

// "More Spells 377, War Horse 36[ KiB] and 2 more": the largest first.
std::string mod_list(const std::vector<ModUse>& mods, const char* unit) {
    std::string out;
    for (size_t i = 0; i < mods.size() && i < kNamed; ++i) out += (i ? ", " : "") + mods[i].mod + " " + kib(mods[i].bytes) + unit;
    if (mods.size() > kNamed) out += " and " + std::to_string(mods.size() - kNamed) + " more";
    return out;
}

// "the mods' 414 KiB (More Spells 377, War Horse 36)"
std::string theirs(const Need& need) { return "the mods' " + kib(need.bytes) + " KiB (" + mod_list(need.mods, "") + ")"; }

std::string effects(uint64_t n) { return std::to_string(n) + (n == 1 ? " effect" : " effects"); }

bool bit(const uint64_t* bits, uint32_t i) { return (bits[i / 64] >> (i % 64)) & 1; }

}  // namespace

Need sum(const std::vector<Effect>& effects) {
    Need need;
    std::set<std::string> seen;
    for (const Effect& e : effects) {
        if (!seen.insert(e.id).second) continue;
        need.bytes += e.bytes;
        need.effects++;
        auto use = std::find_if(need.mods.begin(), need.mods.end(), [&](const ModUse& m) { return m.mod == e.mod; });
        if (use == need.mods.end()) use = need.mods.insert(need.mods.end(), ModUse{e.mod, 0, 0});
        use->bytes += e.bytes;
        use->effects++;
    }
    std::sort(need.mods.begin(), need.mods.end(),
              [](const ModUse& a, const ModUse& b) { return a.bytes != b.bytes ? a.bytes > b.bytes : a.mod < b.mod; });
    return need;
}

Plan plan(Need need, bool textures_fit, uint32_t places) {
    Plan p;
    p.need = std::move(need);
    if (!p.need.effects) return p;
    if (!textures_fit) {
        p.state = State::textures;
        return p;
    }
    p.state = State::grown;
    const uint64_t want = (kGameSize + p.need.bytes + kReserve + kStep - 1) / kStep * kStep;
    p.size = static_cast<uint32_t>(std::min<uint64_t>(want, kMaxSize));
    p.blocks = std::max(places, kGameBlocks);
    return p;
}

uint32_t hold_limit(const Plan& p) {
    if (p.state == State::grown) return p.size - kGameSize;
    if (p.state == State::textures) return 0;
    return kHoldInGameSize;
}

bool read_use(const Reader& read, uintptr_t sys, const UseLayout& at, Use* out) {
    if (!sys || at.data_store <= 0 || at.idle_count <= 0 || at.pending <= 0 || at.pending_bits <= 0) return false;
    const auto field = [&](int64_t offset, void* to, size_t n) { return read(sys + static_cast<uintptr_t>(offset), to, n); };
    const uint64_t stock = static_cast<uint64_t>(at.pending_bits);
    uint64_t bits = 0;
    if (at.pending_count <= 0 || !field(at.pending_count, &bits, sizeof bits) || bits <= stock || bits > kMaxPendingBits) bits = stock;
    Use use;
    uint32_t store[6] = {};  // from +8 of the allocator: size, its blocks, free bytes, used bytes, effects, most so far
    uintptr_t pending = 0;
    if (!field(at.data_store + 8, store, sizeof store) || !field(at.idle_count, &use.idle, sizeof use.idle) ||
        !field(at.pending, &pending, sizeof pending) || !pending ||
        !read(pending, use.pending, std::min<size_t>(sizeof use.pending, static_cast<size_t>(bits / 64 * 8))))
        return false;
    use.size = store[0], use.free = store[2], use.used = store[3], use.effects = store[4], use.most = store[5];
    // a layout that is not the expected one answers nothing rather than nonsense
    if (use.size < kGameSize || use.size > kMaxSize || use.used > use.size || use.free > use.size) return false;
    *out = std::move(use);
    return true;
}

std::string boot_line(const Plan& p) {
    if (!p.need.effects) return {};
    const std::string game = kib(kGameSize), held = kib(kHoldInGameSize);
    const std::string tail = "so at most " + held + " KiB of " + theirs(p.need) + " stay loaded. Some effects may show late or not at all";
    switch (p.state) {
        case State::textures:
            return "effect data: the mods' effect textures do not all fit their pool, so the store stays at the game's " + game +
                   " KiB and none of " + theirs(p.need) + " stay loaded: an effect loads when it first plays";
        case State::refused:
            return "effect data: the game could not make a store of " + kib(p.refused) + " KiB: it has its own " + game + " KiB, and at most " +
                   held + " KiB of " + theirs(p.need) + " stay loaded. Some effects may show late or not at all";
        case State::off: return "effect data: Kiln can't enlarge the game's store in this start, " + tail;
        case State::unseen: return "effect data: the game made its store without Kiln, " + tail;
        default: break;
    }
    std::string out = "effect data: the game's " + game + " KiB and " + kib(p.need.bytes) + " KiB of mods (" + mod_list(p.need.mods, "") +
                      ") in a store of " + kib(p.size) + " KiB";
    if (p.blocks > kGameBlocks) out += " with room for " + std::to_string(p.blocks) + " effects at once";
    if (const uint32_t room = hold_limit(p); p.size >= kMaxSize && p.need.bytes > room)
        out += ". One store holds " + kib(kMaxSize) + " KiB at most: " + kib(p.need.bytes - room) + " KiB load when they first play";
    return out;
}

std::string held_line(uint32_t count, uint64_t bytes, uint32_t later) {
    std::string out = "effect data: " + effects(count) + (count == 1 ? " stays" : " stay") + " loaded for the session (" + kib(bytes) + " KiB)";
    if (later) out += ", " + std::to_string(later) + (later == 1 ? " loads when it first plays" : " load when they first play");
    return out;
}

std::string ready_line(uint32_t count, uint64_t after_ms) {
    const uint64_t tenths = (after_ms + 50) / 100;
    return "effect data: " + (count == 1 ? std::string("the 1 effect is") : "all " + std::to_string(count) + " are") + " ready after " + std::to_string(tenths / 10) + "." + std::to_string(tenths % 10) +
           " s";
}

std::string use_line(const Use& use) {
    return "effect data: in use " + kib(use.used) + " of " + kib(use.size) + " KiB by " + effects(use.effects) + " (most so far " +
           std::to_string(use.most) + ")";
}

std::string no_room_line(const std::string& name, uint32_t bytes, const Use& use) {
    std::string out = "effect data: no room for '" + name + "' (" + kib(bytes) + " KiB): the store's " + kib(use.size) + " KiB are taken by " +
                      std::to_string(use.effects) + " effects that are all in use. Effects that need room are invisible";
    if (!use.mods.empty()) out += ". Most used by " + mod_list(use.mods, " KiB");
    return out;
}

std::string waiting_line(const std::string& name, const Use& use) {
    return "effect data: '" + name + "' is not ready after 1.5 s: it waits for its shaders or textures" + (use.idle ? ", not for room" : "") +
           " (in use " + kib(use.used) + " of " + kib(use.size) + " KiB)";
}

void Watch::hold(uint64_t now_ms) {
    if (!holding_) holding_ = true, hold_ms_ = now_ms;
}

Watch::Said Watch::tick(uint64_t now_ms, const Use& use, const uint64_t* pending_bits, const std::vector<uint32_t>& held,
                        const Missing& missing) {
    Said said;
    if (!started_) started_ = true, first_ms_ = now_ms;
    if (!ready_said_ && holding_ && !held.empty() &&
        std::none_of(held.begin(), held.end(), [&](uint32_t i) { return i < kIndices && bit(pending_bits, i); })) {
        ready_said_ = said.ready = true;
        said.ready_effects = static_cast<uint32_t>(held.size());
        said.ready_ms = now_ms - hold_ms_;
    }
    // once a while into the world, then every further eighth of the store
    const uint64_t eighth = use.size ? uint64_t{use.used} * 8 / use.size : 0;
    if (use_lines_ < kMaxUseLines && (use_lines_ ? eighth > eighth_ : now_ms - first_ms_ >= kPreloadsMs)) {
        said.use = true;
        ++use_lines_;
        eighth_ = eighth;
    }
    // The preloads queue up at the start: nothing is late before they are in, or they have had their time.
    const bool open = ready_said_ || now_ms - first_ms_ >= kPreloadsMs;
    for (uint32_t i = 0; i < kIndices; ++i) {
        if (!bit(pending_bits, i)) {
            pending_[i] = false;
            continue;
        }
        if (!pending_[i]) pending_[i] = true, since_[i] = now_ms;
        if (!open || now_ms - since_[i] < kLateMs) continue;
        // The game tries for the effect's block every frame, and throws out what nobody uses for it: none left, and still no block.
        if (!use.idle && !room_said_[i] && room_lines_ < kMaxRoomLines) {
            if (const uint32_t bytes = missing(i); bytes > use.free) {
                room_said_[i] = true;
                ++room_lines_;
                said.late.push_back({i, bytes, true});
                continue;
            }
        }
        if (!room_said_[i] && !waiting_said_[i] && waiting_lines_ < kMaxWaitingLines) {
            waiting_said_[i] = true;
            ++waiting_lines_;
            said.late.push_back({i, 0, false});
        }
    }
    return said;
}

}  // namespace kvx::datastore
