// SPDX-License-Identifier: MIT
// Actual sequence registration and definition listing over a fake registry map.
#include <windows.h>
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cctype>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <set>
#include <unordered_set>
#include "../gamedata.h"
#include "services/kiln_capacity_util.hpp"  // libstdc++'s fstream has its own __try: parsed before the macro below
#undef __try
#define __try if (true)
#define __except(x) else if (false)
inline long long _InterlockedOr64(volatile long long* p, long long v) { auto old=*p; *p=old|v; return old; }
inline long long _InterlockedExchange64(volatile long long* p, long long v) { auto old=*p; *p=v; return old; }
#include "../gamedata_clones.cpp"
#include <stdexcept>
namespace kc {
uint64_t store_failed_flush_revision() { return 0; }

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
StoreMutex mu;
StoreMutex& store_mutex() { return mu; }
bool rd(uintptr_t p, void* out, size_t n) { if (p < 0x1000) return false; std::memcpy(out, reinterpret_cast<void*>(p), n); return true; }
uint32_t fnv1a(const void* p, size_t n) { uint32_t h=2166136261u; for(size_t i=0;i<n;i++) h=(h^static_cast<const uint8_t*>(p)[i])*16777619u; return h; }
std::string guid_text(const uint8_t* g) { char s[3]; std::snprintf(s, sizeof s, "%02x", g[0]); return s; }
std::string owner_label(KilnOwner) { return "mod test"; }
void logf(int, const char*, ...) {}
bool map_read(uintptr_t, std::vector<uint32_t>*, std::vector<uint64_t>*) { return false; }
Engine E{};
KilnAssetsApi assets{};
const KilnAssetsApi* assets_api() { return &assets; }
namespace gd {
GRegistry registry;
const char* section_name(uint32_t) { return "sequences"; }
GRegistry& greg(uint32_t) { return registry; }
bool have_type = false;
TType sequence_type;
const TType* type_named(const std::string&) { return have_type ? &sequence_type : nullptr; }
const TField* TType::field(const std::string&) const { return nullptr; }  // resourceId at 0, as in the game
const GEntry* GRegistry::get(uint32_t id) const {
    for (const GEntry& e : entries)
        if (e.id == id) return &e;
    return nullptr;
}
uintptr_t res_data(const uint8_t*, uint32_t, uint64_t*) { return 0; }
}
}
int main() {
    using namespace kc::gd;
    KilnApi api{};
    api.world = [](uint32_t kind)->uintptr_t { return kind == KILN_WORLD_CLIENT ? 2 : 1; };
    kc::g_api = &api;
    Def d; d.section = KILN_GD_SEQUENCES; d.data=16; d.state="registered"; d.worlds.insert(1);
    auto before = listing(d);
    if (before["registrations"]["client"]["state"] != "pending") throw std::runtime_error("client must be pending before attach");
    // No reflected sequence type: actual ensure_seq refuses this client's registry.
    if (ensure_seq(d, 2)) throw std::runtime_error("unavailable registry accepted");
    auto failed = listing(d);
    if (failed["registrations"]["client"]["state"] != "failed" || failed["state"] == "registered")
        throw std::runtime_error("failed client registration was hidden");
    if (attach_sequence(d, 2) || listing(d)["state"] == "registered") throw std::runtime_error("permanent failure overwritten");
    // Reflection is now present, but this world's missing registry is recoverable.
    have_type = true;
    api.singleton = [](uintptr_t, KilnStr)->uintptr_t { return 0; };
    Def recovering; recovering.section=KILN_GD_SEQUENCES; recovering.data=16; recovering.worlds.insert(1);
    if (ensure_seq(recovering, 2)) throw std::runtime_error("missing registry accepted");
    if (!listing(recovering)["registrations"]["client"]["retryable"].get<bool>()) throw std::runtime_error("startup failure must retry");
    // A validated cached map becomes available; actual map_put writes it on the retry.
    alignas(8) uint8_t header[128] = {};
    uint64_t bits=0, values[8]={}; uint32_t keys[8]={};
    auto set = [&](size_t off, auto value) { std::memcpy(header+off, &value, sizeof value); };
    set(kc::E.hm_cap, uint64_t{8}); set(kc::E.hm_bits, reinterpret_cast<uintptr_t>(&bits));
    set(kc::E.hm_keys, reinterpret_cast<uintptr_t>(keys)); set(kc::E.hm_values, reinterpret_cast<uintptr_t>(values));
    g_seq_maps.push_back({2, reinterpret_cast<uintptr_t>(header)});
    if (!attach_sequence(recovering, 2) || listing(recovering)["state"] != "registered") throw std::runtime_error("recoverable failure did not register");
    if (listing(recovering)["registrations"]["server"]["state"] != "registered") throw std::runtime_error("server outcome lost");
    if (attach_sequence(d, 2) || listing(d)["state"] == "registered") throw std::runtime_error("permanent failure was retried");
    static_assert(sizeof(KilnGamedataApi) == 176);  // since 0.2.0-dev.29: buff_budget, define_buff_result, buff_registration; .33.28: creature_budget; .33.29: waiting
    static_assert(offsetof(KilnGamedataApi, definitions) == 128);
    static_assert(offsetof(KilnGamedataApi, buff_budget) == 136 && offsetof(KilnGamedataApi, buff_registration) == 152);
    static_assert(offsetof(KilnContentApi, game_item_text) == 320);  // v4 through replace_offer_texts
    static_assert(offsetof(KilnContentApi, item_definition_version) == 344 && offsetof(KilnContentApi, item_definitions) == 352 &&
                  sizeof(KilnContentApi) == 360);
    static_assert(offsetof(KilnContentApi, text_language) == 288 && offsetof(KilnContentApi, item_name) == 296 &&
                  offsetof(KilnContentApi, own_text) == 304 && offsetof(KilnContentApi, replace_offer_texts) == 312);
    static_assert(offsetof(KilnContentApi, pack_mod_reloaded) == 280);
    static_assert(offsetof(KilnContentApi, txn_begin) == 248);
    static_assert(offsetof(KilnContentApi, txn_end) == 256);
    static_assert(offsetof(KilnContentApi, text) == 264 && offsetof(KilnContentApi, text_info) == 272);
    Def invalid; invalid.section=KILN_GD_SEQUENCES; invalid.state="error"; invalid.problem="sequence types unavailable";
    if (listing(invalid)["registrations"]["client"]["state"] != "failed") throw std::runtime_error("resource refusal was incorrectly pending");
    static const uint8_t asset[24] = {0x12};
    const auto generated_id = kc::fnv1a(asset, 16);
    kc::assets.header.size = sizeof(kc::assets);
    kc::assets.resource_data = [](const KilnAssetKey*, const void** data, size_t* len) -> KilnResult {
        *data = asset;
        *len = sizeof(asset);
        return KILN_OK;
    };
    if (stage_animation_sequence(asset) != KILN_ERR_UNAVAILABLE)
        throw std::runtime_error("generated definition accepted after world creation");
    api.world = [](uint32_t) -> uintptr_t { return 0; };
    if (stage_animation_sequence(asset) != KILN_OK)
        throw std::runtime_error("boot animation definition was refused");
    api.world = [](uint32_t kind) -> uintptr_t { return kind == KILN_WORLD_CLIENT ? 2 : 1; };
    auto& animation = g_animation_sequences.at(generated_id);
    if (animation_sequence_ready(generated_id, 2)) throw std::runtime_error("asset registration is not world readiness");
    // Client pre can run for many steps before build_sections has any source entries.
    for (int attempt = 0; attempt < 25; ++attempt) register_animation_sequences(1);
    if (animation.sequence_failures.contains(1)) throw std::runtime_error("loading spent the animation retry budget");
    registry.entries.emplace_back();
    alignas(8) uint8_t server_header[128]{};
    uint64_t server_bits = 0, server_values[8]{};
    uint32_t server_keys[8]{};
    auto server_set = [&](size_t off, auto value) { std::memcpy(server_header + off, &value, sizeof value); };
    server_set(kc::E.hm_cap, uint64_t{8});
    server_set(kc::E.hm_bits, reinterpret_cast<uintptr_t>(&server_bits));
    server_set(kc::E.hm_keys, reinterpret_cast<uintptr_t>(server_keys));
    server_set(kc::E.hm_values, reinterpret_cast<uintptr_t>(server_values));
    g_seq_maps.push_back({1, reinterpret_cast<uintptr_t>(server_header)});
    register_animation_sequences(1);
    if (!animation_sequence_ready(generated_id, 1)) throw std::runtime_error("late registry never received the animation");
    if (animation_sequence_ready(generated_id, 2))
        throw std::runtime_error("generated animation readiness crosses worlds");
    register_animation_sequences(2);
    if (!animation_sequence_ready(generated_id, 2)) throw std::runtime_error("host client did not receive the animation");
    Def generated;
    std::memcpy(generated.guid, asset, 16);
    generated.data = 32;
    if (ensure_seq(generated, 2, false) || !animation.worlds.contains(2))
        throw std::runtime_error("a generated sequence may not replace another entry");
    set(kc::E.hm_count, uint32_t{4});
    Def full; full.section=KILN_GD_SEQUENCES; full.data=16; full.guid[0]=0x55; full.worlds.insert(1);
    if (ensure_seq(full, 2) || listing(full)["registrations"]["client"]["retryable"].get<bool>()) throw std::runtime_error("full map must be a permanent refusal");
    if (attach_sequence(full, 2) || listing(full)["state"] == "registered") throw std::runtime_error("full map failure overwritten");
    Def bounded; bounded.section=KILN_GD_SEQUENCES; bounded.data=16;
    for (int attempt=0; attempt<20; ++attempt) ensure_seq(bounded, 3);
    if (!bounded.sequence_failures[3].permanent) throw std::runtime_error("recoverable retries were unbounded");
    // Hosted client stops while the server stays live. Reusing the address must discover a new registry.
    g_defs.push_back(full);
    const KilnWorldEvent stop{sizeof(KilnWorldEvent), KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, 1, 2};
    on_client_world(&stop, nullptr);
    if (animation_sequence_ready(generated_id, 2) || !animation_sequence_ready(generated_id, 1) ||
        g_defs.back().sequence_failures.contains(2) || !g_defs.back().worlds.contains(1))
        throw std::runtime_error("client teardown left stale sequence state or retired the server");
    register_animation_sequences(2);
    if (animation_sequence_ready(generated_id, 2) || animation.sequence_failures.at(2).permanent)
        throw std::runtime_error("a new client inherited the previous registry");
    bits = 0;
    set(kc::E.hm_count, uint32_t{0});
    g_seq_maps.push_back({2, reinterpret_cast<uintptr_t>(header)});
    register_animation_sequences(2);
    if (!bits || !animation_sequence_ready(generated_id, 2) || !server_bits || !animation_sequence_ready(generated_id, 1))
        throw std::runtime_error("client did not re-register alongside the same server");
    // the id-map scan's candidate size is where the captured HashMap fields end (content/hmap.*, 0.2.0-dev.32.16): 0x58 with
    // the u32 count at +0x54 on every build so far; a moved count moves it, a field before the header scans nothing
    if (map_header_extent() != 0x58) throw std::runtime_error("the id-map header is not the captured fields' extent");
    {
        const int64_t count_at = kc::E.hm_count;
        kc::E.hm_count = 0x5c;
        if (map_header_extent() != 0x60) throw std::runtime_error("a moved count did not move the id-map header's end");
        kc::E.hm_count = -4;
        if (map_header_extent() != 0) throw std::runtime_error("a field before the header was scanned");
        kc::E.hm_count = count_at;
    }
    // Two GUIDs, one id (the hash is 32 bit): the map's entry is another sequence's resource. It stays, and the refusal
    // names both.
    Def late; late.section = KILN_GD_SEQUENCES; late.name = "late"; late.guid[0] = 0x77; late.worlds.insert(1);
    static uint8_t theirs[16] = {0x21}, mine[16] = {0x77}, again[16] = {0x77};
    registry.entries.emplace_back();
    registry.entries.back().name = "games-own", registry.entries.back().guid[0] = 0x21;
    const uint32_t late_id = kc::fnv1a(late.guid, 16);
    auto slot_of = [&]() -> uint64_t& { for (int i = 0; i < 8; ++i) if (keys[i] == late_id) return values[i]; throw std::runtime_error("no slot"); };
    bits = 0; set(kc::E.hm_count, uint32_t{0});
    std::string put_err;
    if (!map_put(reinterpret_cast<uintptr_t>(header), late_id, reinterpret_cast<uintptr_t>(theirs), "test", &put_err))
        throw std::runtime_error("setup");
    late.data = reinterpret_cast<uintptr_t>(mine);
    if (ensure_seq(late, 2) || slot_of() != reinterpret_cast<uintptr_t>(theirs))
        throw std::runtime_error("a sequence with a taken id replaced the other one");
    for (const char* part : {"sequence late (77)", "sequence games-own's (21)"})
        if (late.problem.find(part) == std::string::npos) throw std::runtime_error("the refusal does not name both: " + late.problem);
    if (late.state != "error" || !late.sequence_failures[2].permanent) throw std::runtime_error("a taken id is retried");
    // Its own earlier resource (the mod defined the sequence again) is replaced.
    slot_of() = reinterpret_cast<uintptr_t>(again);
    late.sequence_failures.clear();
    if (!ensure_seq(late, 2) || slot_of() != reinterpret_cast<uintptr_t>(mine)) throw std::runtime_error("a sequence defined again kept its old resource");
    // What the map holds cannot be read: nothing says it is another sequence's, so the mod's is put there, as before.
    slot_of() = 0x20;
    late.worlds.erase(2);
    if (!ensure_seq(late, 2) || slot_of() != reinterpret_cast<uintptr_t>(mine)) throw std::runtime_error("an unreadable holder counted as another sequence");
    // The store's entry of the id is another sequence: said before anything is made for it; its own is no clash.
    registry.entries.back().id = late_id;
    Def fresh; fresh.section = KILN_GD_SEQUENCES; fresh.name = "fresh"; fresh.guid[0] = 0x77;
    const std::string clash = store_clash(fresh, registry);
    if (clash.find("sequence fresh (77)") == std::string::npos || clash.find("sequence games-own's (21)") == std::string::npos)
        throw std::runtime_error("the store's clash does not name both: " + clash);
    std::memcpy(registry.entries.back().guid, fresh.guid, 16);
    if (!store_clash(fresh, registry).empty()) throw std::runtime_error("a sequence's own entry counted as a clash");
    // A mod's animation has the id (kiln.playeranim's, in no list of the store): the same refusal, and its own is no clash.
    auto& pose = g_animation_sequences[late_id];
    pose.name = "a-pose", pose.guid[0] = 0x31;
    if (store_clash(fresh, registry).find("sequence a-pose's (31)") == std::string::npos) throw std::runtime_error("an animation's id was free");
    pose.guid[0] = 0x77;
    if (!store_clash(fresh, registry).empty()) throw std::runtime_error("the same GUID as an animation counted as a clash");
    std::puts("PASS sequence registration, world changes and gamedata/content ABI prefixes");
}
