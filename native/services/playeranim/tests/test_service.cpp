// SPDX-License-Identifier: MIT
// Execute the actual service lifecycle on the host, with fake assets/types/core tables, never a game process.
#include "../playeranim.cpp"

#include "../../../core/src/services/animation_sequences.h"
#include "../../world/kiln_world_lifetime_internal.h"
#include "services/kiln_abilities.h"
#include "services/kiln_players.h"
#include "services/kiln_world.h"

static_assert(std::string_view(kiln::animation::service).starts_with("kiln.internal."));
static_assert(sizeof(KilnPaTarget) == 32 && offsetof(KilnPaTarget, player_session) == 24);
#include <iostream>
#include <map>

using namespace kpa;
namespace {
std::string root;
int callbacks = 0;
KilnAssetsApi assets{};
KilnBootApiV1 boot_api{};
std::map<std::string, uint64_t> boot_committed_mods;
KilnApi api{};
KilnResult path(int32_t kind, char* out, size_t cap, size_t* n) {
    const std::string s = root + (kind == KILN_PATH_MODS ? "/mods" : "/state");
    *n = s.size();
    if (cap <= s.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(out, s.c_str(), s.size() + 1);
    return KILN_OK;
}
KilnResult KILN_CALL boot_owner_state(KilnStr mod, KilnBootOwnerStateV1* out) {
    if (!mod.ptr || !out || out->size < sizeof(KilnBootOwnerStateV1)) return KILN_ERR_INVALID_ARGUMENT;
    const auto it = boot_committed_mods.find(std::string(mod.ptr, mod.len));
    if (it == boot_committed_mods.end()) return KILN_ERR_NOT_FOUND;
    out->generation = it->second;
    out->state = 2;  // BootModState.Committed
    return KILN_OK;
}
const void* service(KilnStr name, uint32_t) {
    const std::string_view n(name.ptr, name.len);
    if (n == "kiln.assets") return &assets;
    if (n == KILN_BOOT_SERVICE) return &boot_api;
    return nullptr;
}
KilnResult ready(void(KILN_CALL* fn)(void*), void* user) {
    ++callbacks;
    fn(user);  // kiln.assets calls synchronously when already up; the callback must be able to take g_mu.
    return KILN_OK;
}
std::string logged;  // every kiln.log line since the last clear
void log(KilnOwner, int32_t, KilnStr s) {
    logged.append(s.ptr, s.len).push_back('\n');
    std::cout << std::string_view(s.ptr, s.len) << std::endl;
}
KilnTickFn watch_tick{};
KilnResult tick(KilnOwner, int32_t, KilnTickFn fn, void*, KilnHandle*) {
    watch_tick = fn;
    return KILN_OK;
}
uint32_t side() { return KILN_SIDE_SERVER; }

// The villager merge's lifecycle (villager_locked): a fake kiln.caps (the villagers.combat.body row, the reports), kiln.assets
// serving the synthetic villager and player graphs of gen_villager_cases.py, the bundled layouts as the types.
std::map<std::string, std::pair<uint32_t, std::string>> rows;  // reported: name -> (state, text)
bool body_row = false;
KilnResult caps_find(KilnStr name, KilnCapRow* out) {
    if (std::string_view(name.ptr, name.len) != "villagers.combat.body" || !body_row) return KILN_ERR_NOT_FOUND;
    out->state = KILN_CAP_AVAILABLE;
    out->reason = KILN_CAP_REASON_NONE;
    return KILN_OK;
}
KilnResult caps_report(KilnOwner, KilnStr name, uint32_t state, uint32_t, KilnStr text) {
    rows[std::string(name.ptr, name.len)] = {state, std::string(text.ptr, text.len)};
    return KILN_OK;
}
KilnCapsApi caps{};
// INT3: the asset registry's references kiln.playeranim declares (kiln.assets ref_declare)
std::vector<std::string> refs;
KilnResult ref_declare(KilnOwner, KilnStr json) {
    refs.emplace_back(json.ptr, json.len);
    return KILN_OK;
}
Bytes villager_bin, player_bin, merged_bin, put_bytes;
int reads = 0, puts = 0;
uint32_t put_flags = 0;
KilnResult put_rc = KILN_OK;
std::string guid_of(const KilnAssetKey* k) {
    Guid g;
    std::memcpy(g.b.data(), k->guid, 16);
    return g.text();
}
KilnResult res_read(const KilnAssetKey* k, void* buf, size_t cap, size_t* n) {
    ++reads;
    const Bytes* b = guid_of(k) == kVillagerGraph ? &villager_bin : guid_of(k) == kPlayerGraph ? &player_bin : nullptr;
    if (!b) return KILN_ERR_NOT_FOUND;
    *n = b->size();
    if (!buf || cap < b->size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buf, b->data(), b->size());
    return KILN_OK;
}
KilnResult res_put(KilnOwner, const KilnAssetKey* k, const void* data, size_t len, uint32_t flags) {
    ++puts;
    if (guid_of(k) != kVillagerGraph) return KILN_ERR_INVALID_ARGUMENT;
    put_flags = flags;
    put_bytes.assign(static_cast<const uint8_t*>(data), static_cast<const uint8_t*>(data) + len);
    return put_rc;
}
Bytes slurp(const std::string& p) {
    std::ifstream f(p, std::ios::binary);
    return Bytes(std::istreambuf_iterator<char>(f), {});
}
// One start of the villager merge alone: on_resources_ready with no player state to merge.
void villager_start() {
    g_started = false;
    g_state.store(KILN_PA_UNTOUCHED);
    g_vstate.store(KILN_PA_WAITING);
    g_voff_reason.clear();
    g_vhash = kZeroHash;
    g_ventered.clear();
    rows.clear();
    reads = puts = 0;
    put_bytes.clear();
    on_resources_ready(nullptr);
}
bool villager_tests(const std::string& cases, const std::string& types_json) {
    villager_bin = slurp(cases + "/v1.bin");
    player_bin = slurp(cases + "/p1.bin");
    merged_bin = slurp(cases + "/m1.bin");
    auto db = std::make_unique<TypeDb>();
    std::string why;
    const Bytes types_text = slurp(types_json);
    if (villager_bin.empty() || merged_bin.empty() || !TypeDb::from_json(std::string(types_text.begin(), types_text.end()), db.get(), &why)) {
        std::cout << "FAIL villager fixtures: " << why << std::endl;
        return false;
    }
    g_db = std::move(db);
    caps.header.size = sizeof caps;
    caps.find = caps_find;
    caps.report = caps_report;
    g_caps = &caps;
    assets.header.size = sizeof assets;
    assets.resource_read = res_read;
    assets.resource_put = res_put;
    g_assets = &assets;
    g_cfg = Config{};
    bool all = true;
    auto say = [&](bool ok, const char* what) {
        std::cout << (ok ? "PASS" : "FAIL") << " " << what << std::endl;
        all = all && ok;
    };
    // no bodies in this start: nothing read, nothing put, untouched and available
    body_row = false;
    villager_start();
    say(g_vstate == KILN_PA_UNTOUCHED && reads == 0 && puts == 0 && rows.count("anim.villager_states") && rows["anim.villager_states"].first == KILN_CAP_AVAILABLE &&
            t_villager_enters(0x12345678) == 0 && std::string_view(t_villager_hash().ptr) == kZeroHash,
        "villager merge: no combat bodies, nothing read or put, the game's graph, row available");
    // bodies: the merged graph is put once, pinned, the bytes the Python makes, and the lookup answers
    body_row = true;
    villager_start();
    const uint32_t hit = fnv_guid_text(derive("game", "state", "Hit"));
    say(g_vstate == KILN_PA_MERGED && puts == 1 && put_flags == (KILN_ASSET_PUT_OVERRIDE | KILN_ASSET_PUT_PIN) && put_bytes == merged_bin,
        "villager merge: bodies, the merged graph put once, pinned, byte for byte the reference's");
    say(t_villager_enters(hit) == 1 && t_villager_enters(0x12345678) == 0 && rows["anim.villager_states"].first == KILN_CAP_AVAILABLE &&
            std::string_view(t_villager_hash().ptr, 16) == g_vreport["graphHash"].get<std::string>() && t_villager_state() == KILN_PA_MERGED,
        "villager merge: the lookup enters the hit state, the hash and the row");
    say(status_text().find("\"villager\"") != std::string::npos, "villager merge: status.json has the villager part");
    auto reported = [](bool expected) {
        const auto status = ojson::parse(status_text());
        return status.at("capability").at("reported") == expected &&
               status.at("villager").at("capability").at("reported") == expected;
    };
    report_row();
    say(reported(true), "status counts both accepted capability rows");
    caps.report = [](KilnOwner, KilnStr, uint32_t, uint32_t, KilnStr) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    report_row();
    report_villager_row();
    say(reported(false), "status clears both reported flags when kiln.caps refuses the rows");
    caps.report = caps_report;
    // kiln.assets refuses the put: off, the reason, the row unavailable, nothing entered
    put_rc = KILN_ERR_UNAVAILABLE;
    villager_start();
    say(g_vstate == KILN_PA_OFF && g_voff_reason.find("refused the merged villager graph") != std::string::npos &&
            rows["anim.villager_states"].first == KILN_CAP_UNAVAILABLE && t_villager_enters(hit) == 0,
        "villager merge: a refused put turns it off with the reason");
    put_rc = KILN_OK;
    // the lab switch and the config switch fail closed
    g_cfg.test_villager_missing_field = "hierarchy";
    villager_start();
    say(g_vstate == KILN_PA_OFF && g_voff_reason.find("has no field hierarchy") != std::string::npos && puts == 0, "villager merge: the lab switch fails closed, nothing put");
    g_cfg = Config{};
    g_cfg.villager = false;
    villager_start();
    say(g_vstate == KILN_PA_OFF && reads == 0 && puts == 0 && rows["anim.villager_states"].first == KILN_CAP_UNAVAILABLE, "villager merge: \"villager\": false turns it off");
    g_cfg = Config{};
    g_caps = nullptr;
    g_assets = nullptr;
    g_db.reset();
    return all;
}

// Playback tests: pose sequences emit EnableAbilityEvent + SetAnimationEvent, fail closed when ability reflection is
// absent, and sequence_frame/sequence_change yield cleanly while RangedWeapon or InRangeCombat is active.
bool playback_tests() {
    bool all = true;
    auto say = [&](bool ok, const char* what) {
        std::cout << (ok ? "PASS" : "FAIL") << " " << what << std::endl;
        all = all && ok;
    };

    auto make_type = [](const char* name, uint32_t kind, uint32_t size, uint32_t align,
                        const char* inner = nullptr) {
        Type t;
        t.name = name;
        t.hash = fnv1a(name);
        t.kind = kind;
        t.size = size;
        t.align = align;
        if (inner) {
            t.inner = inner;
            t.has_inner = true;
        }
        return t;
    };
    auto add_field = [](Type& t, const char* name, const char* type, uint64_t off) {
        Field f;
        f.name = name;
        f.type = type;
        f.has_type = true;
        f.offset = off;
        t.fields.push_back(std::move(f));
        t.has_fields = true;
    };
    enum class BadLayout { None, Locomotion, Runtime, TriggerType, Playback, AbilityAlias, ActiveAlias, NoAim,
                           HolsterAlias, AbilityType, StateType, PlaybackType };
    auto build_db = [&](bool with_enable_event, bool with_primary_flag, bool with_holster = true,
                        BadLayout bad = BadLayout::None) {
        TypeDb db;
        db.add(make_type("keen::bool", K_BOOL, 1, 1));
        db.add(make_type("keen::uint8", K_U8, 1, 1));
        db.add(make_type("keen::uint32", K_U32, 4, 4));
        db.add(make_type("keen::int64", K_S64, 8, 8));
        db.add(make_type("keen::uint64", K_U64, 8, 8));
        db.add(make_type("keen::Guid", K_GUID, 16, 4));
        {
            auto t = make_type("keen::ecs::DynamicNetworkLocomotion", K_STRUCT, 8, 4);
            add_field(t, "currentIdleAnimation", "keen::uint32", 0);
            add_field(t, "currentWalkAnimation", "keen::uint32", bad == BadLayout::Locomotion ? 2 : 4);
            db.add(std::move(t));
        }
        db.add(make_type("keen::BlobString", K_BLOB_STRING, 8, 4));
        db.add(make_type("keen::BlobVariant", K_BLOB_VARIANT, 12, 4));
        db.add(make_type("keen::BlobArray<keen::BlobVariant>", K_BLOB_ARRAY, 8, 4, "keen::BlobVariant"));
        {
            auto t = make_type("keen::Time", K_STRUCT, 8, 8);
            add_field(t, "value", "keen::uint64", 0);
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::actor::MajorDirection", K_ENUM, 1, 1, "keen::uint8");
            t.values = {{"Invalid", 0}};
            t.has_values = true;
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::actor::AbilityFlag", K_ENUM, 1, 1, "keen::uint8");
            t.has_values = true;
            const std::vector<std::pair<const char*, uint64_t>> flags = {
                {"CanTriggerPrimary", 0}, {"CanTriggerHeavy", 1}, {"CanTriggerSecondary", 2},
                {"CanTriggerSpecialAbility", 3}, {"CanRangedCombatShoot", 4}, {"CanUseTool", 5},
                {"CanEvade", 6}, {"CanBlock", 7}, {"CanUseLongerStunParry", 8}, {"CanJump", 9},
                {"CanTriggerGlider", 10}, {"CanInteract", 11}, {"CanSprint", 12}, {"CanSneak", 13},
                {"CanStandUp", 14}, {"CanSit", 15}, {"CanClimb", 16}, {"CanTriggerStunBreak", 17},
                {"CanExternallyAbortSequence", 18}, {"CanAbortSequenceByDeath", 19}, {"CanShowHitReaction", 20},
                {"CanChangeCombatTargetOrHardLockCandidate", 21}, {"CanChangeVisceralTarget", 22},
                {"CanChangeInteractionTarget", 23}, {"CanChangeBuildingCursor", 24}, {"CanRecharge", 25},
                {"CanMove", 26}, {"CanRotate", 27}, {"CanCancel", 28},
            };
            for (const auto& [nm, val] : flags) {
                if (!with_primary_flag && std::string_view(nm) == "CanTriggerPrimary") continue;
                t.values.push_back({nm, bad == BadLayout::AbilityAlias && std::string_view(nm) == "CanMove" ? 0 : val});
            }
            db.add(std::move(t));
        }
        db.add(make_type("keen::Bitmask32<keen::actor::AbilityFlag>", K_BM32, 4, 4, "keen::actor::AbilityFlag"));
        db.add(make_type("keen::actor::AbilityMask", K_TYPEDEF, 4, 4, "keen::Bitmask32<keen::actor::AbilityFlag>"));
        {
            auto t = make_type("keen::ActionSequenceEvent", K_STRUCT, 16, 8);
            add_field(t, "time", "keen::Time", 0);
            add_field(t, "duration", "keen::Time", 8);
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::actor::SetAnimationEvent", K_STRUCT, 40, 8, "keen::ActionSequenceEvent");
            add_field(t, "animationName", "keen::Guid", 16);
            add_field(t, "retriggerAnimation", "keen::bool", 32);
            db.add(std::move(t));
        }
        if (with_enable_event) {
            auto t = make_type("keen::actor::EnableAbilityEvent", K_STRUCT, 24, 8, "keen::ActionSequenceEvent");
            add_field(t, "mask", bad == BadLayout::AbilityType ? "keen::uint32" : "keen::actor::AbilityMask", 16);
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::actor::SubSequence", K_STRUCT, 48, 8);
            add_field(t, "name", "keen::BlobString", 0);
            add_field(t, "length", "keen::Time", 8);
            add_field(t, "sourceSubSequenceId", "keen::Guid", 16);
            add_field(t, "majorDirection", "keen::actor::MajorDirection", 32);
            add_field(t, "events", "keen::BlobArray<keen::BlobVariant>", 40);
            db.add(std::move(t));
        }
        db.add(make_type("keen::BlobArray<keen::actor::SubSequence>", K_BLOB_ARRAY, 8, 4, "keen::actor::SubSequence"));
        {
            auto t = make_type("keen::actor::ActorSequenceResource", K_STRUCT, 24, 8);
            add_field(t, "resourceId", "keen::Guid", 0);
            add_field(t, "subSequences", "keen::BlobArray<keen::actor::SubSequence>", 16);
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::actor::StateFlag", K_ENUM, 1, 1, "keen::uint8");
            t.values = {{"Dead", 7}, {"InRangeCombat", 25}, {"InRangeCombatPreparing", 26}, {"InRangeCombatShooting", 27}};
            if (bad == BadLayout::NoAim) t.values.pop_back();
            t.has_values = true;
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::actor::ActionSequenceFlags", K_ENUM, 1, 1, "keen::uint8");
            t.values = {{"IsActive", 0}};
            t.has_values = true;
            if (bad == BadLayout::ActiveAlias) t.values.push_back({"Other", t.values.front().value});
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::ranged_weapon::State", K_ENUM, 1, 1, "keen::uint8");
            t.values = {{"Holster", 0}, {"Aim", 1}, {"AimAndCharge", 2}, {"Fire", 3}, {"FireEaseOut", 4}};
            if (bad == BadLayout::HolsterAlias) t.values.back().value = 0;
            if (!with_holster) t.values.erase(t.values.begin());
            t.has_values = true;
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::ranged_weapon::StateMachine", K_STRUCT, 8, 8);
            add_field(t, "currentState", "keen::ranged_weapon::State", 0);
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::ecs::RangedWeapon", K_STRUCT, 16, 8);
            add_field(t, "stateMachine", "keen::ranged_weapon::StateMachine", 0);
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::actor::SequenceRuntimeId", K_STRUCT, 24, 8);
            add_field(t, "sequenceId", "keen::uint32", 0);
            add_field(t, "triggerTime", "keen::int64", 8);
            add_field(t, "callIndex", "keen::uint8", bad == BadLayout::Runtime ? 15 : 16);
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::actor::ActionSequenceTriggerContext", K_STRUCT, 24, 8);
            add_field(t, "sequenceRuntimeId", "keen::actor::SequenceRuntimeId", 0);
            db.add(std::move(t));
        }
        db.add(make_type("keen::Bitmask64<keen::actor::StateFlag>", K_BM64, 8, 8, "keen::actor::StateFlag"));
        db.add(make_type("keen::actor::StateMask", K_TYPEDEF, 8, 8, "keen::Bitmask64<keen::actor::StateFlag>"));
        db.add(make_type("keen::Bitmask8<keen::actor::ActionSequenceFlags>", K_BM8, 1, 1,
                         bad == BadLayout::PlaybackType ? "keen::actor::StateFlag" : "keen::actor::ActionSequenceFlags"));
        db.add(make_type("keen::actor::ActionSequenceState", K_TYPEDEF, 1, 1, "keen::Bitmask8<keen::actor::ActionSequenceFlags>"));
        {
            auto t = make_type("keen::actor::PlaybackContext", K_STRUCT, 8, 8);
            add_field(t, "state", "keen::actor::ActionSequenceState", bad == BadLayout::Playback ? 8 : 0);
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::actor::CurrentAction", K_STRUCT, 8, 8);
            add_field(t, "playbackContext", "keen::actor::PlaybackContext", 0);
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::ecs::Actor", K_STRUCT, 48, 8);
            add_field(t, "currentState", bad == BadLayout::StateType ? "keen::uint64" : "keen::actor::StateMask", 0);
            add_field(t, "currentAction", "keen::actor::CurrentAction", 8);
            add_field(t, "sequenceRuntimeId", "keen::actor::SequenceRuntimeId", 16);
            db.add(std::move(t));
        }
        {
            auto t = make_type("keen::ecs::ActorInput", K_STRUCT, 24, 8);
            add_field(t, "triggerContext", bad == BadLayout::TriggerType ? "keen::actor::SequenceRuntimeId" :
                      "keen::actor::ActionSequenceTriggerContext", 0);
            db.add(std::move(t));
        }
        db.finish();
        return db;
    };

    static struct FakePlayback {
        std::map<uint32_t, Bytes> stored;
        std::vector<KilnAssetKey> listed;
        uint32_t last_played = 0, last_trigger = 0;
        uint8_t next_call = 1;
        uint32_t locomotion[2] = {10, 20};
        uint8_t actor_buf[48]{};
        uint8_t input_buf[24]{};
        uint8_t ranged_buf[16]{};
        bool has_ranged = true;
        uint32_t ranged_size = sizeof ranged_buf;
        uint64_t joined_step = 1;
        uint64_t live_account = 77;
        uint64_t session = 1;
        uint32_t generation = 1;
        uint32_t ecs = KILN_WORLD_CAP_ECS_READ;
        bool covered = true;
        KilnWorldLifetimeInternalApi lifetime{};
        KilnCapsApi caps{};
        KilnCapsChangedFn changed{};
        KilnApi api{};
        KilnAssetsApi assets{};
        KilnWorldApi world{};
        KilnPlayersApi players{};
        KilnAbilitiesApi abilities{};
        kiln::animation::Bridge bridge{};
    } fake;
    fake = {};

    fake.assets.header.size = sizeof fake.assets;
    fake.assets.resource_list = [](uint32_t, KilnAssetKey* out, size_t cap, size_t* count) -> KilnResult {
        *count = fake.listed.size();
        if (out) {
            const size_t n = std::min(cap, fake.listed.size());
            if (n) std::memcpy(out, fake.listed.data(), n * sizeof(KilnAssetKey));
        }
        return cap < *count ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
    };
    fake.assets.resource_put = [](KilnOwner, const KilnAssetKey* k, const void* data, size_t len, uint32_t) -> KilnResult {
        const uint32_t id = fnv1a(k->guid, 16);
        fake.stored[id].assign(static_cast<const uint8_t*>(data), static_cast<const uint8_t*>(data) + len);
        fake.listed.push_back(*k);
        return KILN_OK;
    };
    fake.bridge.header.size = sizeof fake.bridge;
    fake.bridge.stage = [](const uint8_t[16]) -> KilnResult { return KILN_OK; };
    fake.bridge.ready = [](uint32_t, uintptr_t) -> bool { return true; };

    fake.caps.header.size = sizeof fake.caps;
    fake.caps.report = caps_report;
    fake.caps.subscribe = [](KilnOwner, KilnCapsChangedFn cb, void*, KilnHandle* out) -> KilnResult {
        fake.changed = cb;
        *out = 1;
        return KILN_OK;
    };
    fake.lifetime.header = {sizeof fake.lifetime, KILN_WORLD_LIFETIME_INTERNAL_VERSION};
    fake.lifetime.ready = [](char*, size_t) -> KilnResult { return fake.covered ? KILN_OK : KILN_ERR_UNAVAILABLE; };
    fake.world.header.size = sizeof fake.world;
    fake.world.capabilities = []() -> uint32_t { return fake.ecs; };
    fake.world.in_program = []() -> uint32_t { return 0; };
    fake.world.entity_open = [](KilnOwner, uint64_t, uint32_t, uint64_t, KilnEntity, KilnObjectRef* out) -> KilnResult {
        *out = {};
        out->session = fake.session;
        out->generation = fake.generation;
        out->layout_stamp = 1;
        return KILN_OK;
    };
    fake.world.game_program_find = [](uint32_t, KilnStr name) -> int32_t {
        return std::string_view(name.ptr, name.len) == "locomotion_animation" ? 1 : 0;
    };
    fake.world.game_program_contract = [](uint32_t, int32_t index, uint32_t* c, char*, uint32_t, uint32_t*) -> KilnResult {
        *c = index == 1 ? 0xd318945f : 0xbf5abdf2;
        return KILN_OK;
    };
    fake.world.component = [](KilnEntity, uint32_t type, uint32_t* size) -> const void* {
        if (type == fnv1a("keen::ecs::DynamicNetworkLocomotion")) {
            *size = sizeof fake.locomotion;
            return fake.locomotion;
        }
        if (type == fnv1a("keen::ecs::Actor")) { *size = sizeof fake.actor_buf; return fake.actor_buf; }
        if (type == fnv1a("keen::ecs::ActorInput")) { *size = sizeof fake.input_buf; return fake.input_buf; }
        if (type == fnv1a("keen::ecs::RangedWeapon") && fake.has_ranged) {
            *size = fake.ranged_size;
            return fake.ranged_buf;
        }
        *size = 0;
        return nullptr;
    };

    fake.players.header.size = sizeof fake.players;
    fake.players.get = [](KilnEntity e, KilnPlayer* out) -> KilnResult {
        out->entity = e;
        out->slot = e - 1;
        out->handle = 64 + out->slot;
        out->account_id = 77;
        out->joined_step = fake.joined_step;
        out->state = KILN_PLAYER_IN_GAME;
        out->flags = KILN_PLAYER_FROM_RECORDS;
        return KILN_OK;
    };
    fake.players.raw_slot = [](uint32_t slot, KilnPlayerSlotRaw* out) -> KilnResult {
        if (out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
        out->state = 3;
        out->entity = slot + 1;
        out->handle = 64 + slot;
        out->account_id = fake.live_account;
        return KILN_OK;
    };

    fake.abilities.header.size = sizeof fake.abilities;
    fake.abilities.sequence_play = [](KilnEntity, uint32_t seq, uint32_t trigger) -> KilnResult {
        fake.last_played = seq;
        fake.last_trigger = trigger;
        const int64_t when = 500;
        const uint8_t call = fake.next_call++;
        std::memcpy(fake.input_buf + 0, &seq, 4);
        std::memcpy(fake.input_buf + 8, &when, 8);
        std::memcpy(fake.input_buf + 16, &call, 1);
        return KILN_OK;
    };

    fake.api.on_tick_thread = []() -> bool { return true; };
    fake.api.server_world = []() -> uintptr_t { return 1; };
    fake.api.feature = [](KilnStr) -> bool { return true; };
    fake.api.log = log;
    fake.api.service = [](KilnStr name, uint32_t) -> const void* {
        const std::string_view n(name.ptr, name.len);
        if (n == KILN_WORLD_SERVICE) return &fake.world;
        if (n == KILN_WORLD_LIFETIME_INTERNAL_SERVICE) return &fake.lifetime;
        if (n == KILN_CAPS_SERVICE) return &fake.caps;
        if (n == KILN_PLAYERS_SERVICE) return &fake.players;
        if (n == KILN_ABILITIES_SERVICE) return &fake.abilities;
        if (n == kiln::animation::service) return &fake.bridge;
        return nullptr;
    };

    playback::bind(&fake.api, 1, &fake.assets, nullptr);
    const TypeDb db = build_db(/*with_enable_event=*/true, /*with_primary_flag=*/true);
    playback::load_layouts(db);

    Guid stop_id, pose1_id, pose2_id, oneshot_id, anim_state;
    Guid::parse("11111111-1111-1111-1111-111111111111", &stop_id);
    Guid::parse("22222222-2222-2222-2222-222222222222", &pose1_id);
    Guid::parse("33333333-3333-3333-3333-333333333333", &pose2_id);
    Guid::parse("44444444-4444-4444-4444-444444444444", &oneshot_id);
    Guid::parse("55555555-5555-5555-5555-555555555555", &anim_state);

    const auto ready = fake.bridge.ready;
    fake.bridge.ready = nullptr;
    say(!playback::register_sequence(db, stop_id, {}, 6, "kiln.animation-stop") && fake.stored.empty(),
        "playback: a missing readiness callback prevents registration");
    fake.bridge.ready = ready;
    const auto list = fake.assets.resource_list;
    fake.assets.resource_list = [](uint32_t, KilnAssetKey*, size_t, size_t*) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    say(!playback::register_sequence(db, stop_id, {}, 6, "kiln.animation-stop") && fake.stored.empty(),
        "playback: a failed registry size probe cannot publish a sequence");
    fake.assets.resource_list = list;
    const bool stop_ok = playback::register_sequence(db, stop_id, {}, 6, "kiln.animation-stop");
    const bool pose1_ok = playback::register_sequence(db, pose1_id, anim_state, 216'000, "test.saddle", /*allow_actions=*/true);
    const bool pose2_ok = playback::register_sequence(db, pose2_id, anim_state, 216'000, "test.saddle_trot", /*allow_actions=*/true);
    const bool oneshot_ok = playback::register_sequence(db, oneshot_id, anim_state, 60, "test.oneshot", /*allow_actions=*/false);
    say(stop_ok && pose1_ok && pose2_ok && oneshot_ok, "playback: stop, pose (allow_actions), and one-shot sequences register");

    // Decode pose1 bytes and verify EnableAbilityEvent + SetAnimationEvent
    bool pose_events_ok = false;
    if (pose1_ok) {
        const auto& bytes = fake.stored.at(fnv_guid(pose1_id));
        const Value decoded = Decoder(db).decode(db.get("keen::actor::ActorSequenceResource"), bytes);
        const auto& subs = decoded.at("subSequences").items;
        if (subs.size() == 1) {
            const auto& evs = subs[0].at("events").items;
            if (evs.size() == 2 && evs[0].k == VK::Variant && evs[0].s == "keen::actor::EnableAbilityEvent" &&
                evs[1].k == VK::Variant && evs[1].s == "keen::actor::SetAnimationEvent") {
                const uint64_t m = evs[0].items[0].at("mask").u;
                const uint64_t expected_combat =
                    (1ull << 0) | (1ull << 1) | (1ull << 2) | (1ull << 3) | (1ull << 4) | (1ull << 5) |
                    (1ull << 7) | (1ull << 14) | (1ull << 18) | (1ull << 19) | (1ull << 20) | (1ull << 21) |
                    (1ull << 22) | (1ull << 23) | (1ull << 24) | (1ull << 25) | (1ull << 28);
                const uint64_t forbidden_locomotion =
                    (1ull << 6) | (1ull << 8) | (1ull << 9) | (1ull << 10) | (1ull << 11) | (1ull << 12) |
                    (1ull << 13) | (1ull << 15) | (1ull << 16) | (1ull << 17) | (1ull << 26) | (1ull << 27);
                const bool mask_exact = (m == expected_combat) && ((m & forbidden_locomotion) == 0);
                const bool zero_time = evs[0].items[0].at("time").at("value").u == 0 &&
                                       evs[0].items[0].at("duration").at("value").u == 0;
                const bool anim_ok = evs[1].items[0].at("animationName").g == anim_state &&
                                     evs[1].items[0].at("retriggerAnimation").u == 1;
                pose_events_ok = mask_exact && zero_time && anim_ok;
            }
        }
    }
    say(pose_events_ok, "playback: pose sequence encodes exact combat/abort EnableAbilityEvent (excluding dodge/locomotion/climb) + SetAnimationEvent");

    // Decode one-shot bytes and verify ONLY SetAnimationEvent is emitted
    bool oneshot_events_ok = false;
    if (oneshot_ok) {
        const auto& bytes = fake.stored.at(fnv_guid(oneshot_id));
        const Value decoded = Decoder(db).decode(db.get("keen::actor::ActorSequenceResource"), bytes);
        const auto& evs = decoded.at("subSequences").items[0].at("events").items;
        oneshot_events_ok = evs.size() == 1 && evs[0].k == VK::Variant && evs[0].s == "keen::actor::SetAnimationEvent";
    }
    say(oneshot_events_ok, "playback: one-shot sequence (allow_actions=false) emits only SetAnimationEvent");

    // Fail-closed checks when EnableAbilityEvent or required AbilityFlag is missing
    {
        Guid bad1, bad2;
        Guid::parse("66666666-6666-6666-6666-666666666666", &bad1);
        Guid::parse("77777777-7777-7777-7777-777777777777", &bad2);
        const TypeDb no_ev = build_db(/*with_enable_event=*/false, /*with_primary_flag=*/true);
        const TypeDb no_primary = build_db(/*with_enable_event=*/true, /*with_primary_flag=*/false);
        const size_t before = fake.stored.size();
        const bool r1 = playback::register_sequence(no_ev, bad1, anim_state, 60, "test.bad1", /*allow_actions=*/true);
        const bool r2 = playback::register_sequence(no_primary, bad2, anim_state, 60, "test.bad2", /*allow_actions=*/true);
        say(!r1 && !r2 && fake.stored.size() == before,
            "playback: allow_actions fails closed if EnableAbilityEvent or CanTriggerPrimary is absent");
        const auto aliased = build_db(true, true, true, BadLayout::AbilityAlias);
        say(!playback::register_sequence(aliased, bad1, anim_state, 60, "test.alias", true) && fake.stored.size() == before,
            "playback: a combat ability sharing its bit with movement refuses the pose");
        const auto scalar = build_db(true, true, true, BadLayout::AbilityType);
        say(!playback::register_sequence(scalar, bad1, anim_state, 60, "test.scalar", true) && fake.stored.size() == before,
            "playback: a scalar in place of the ability mask refuses the pose");
    }

    // sequence_frame & sequence_change behavior across idle, active pose, direct swap, ranged Aim/FireEaseOut, and Holster
    KilnPaTarget target{};
    const auto component = fake.world.component;
    fake.world.component = nullptr;
    playback::bind(&fake.api, 1, &fake.assets, nullptr);
    say(playback::capture(1, &target) == KILN_ERR_UNAVAILABLE, "playback: a missing world callback disables capture");
    auto identity = [] { return rows.at("anim.nonplayer_identity").first; };
    say(identity() == KILN_CAP_UNAVAILABLE, "playback: a missing world callback also holds nonplayer identity");
    fake.world.component = component;
    fake.ecs = 0;
    playback::bind(&fake.api, 1, &fake.assets, nullptr);
    KilnPaTarget actor{};
    say(identity() == KILN_CAP_UNAVAILABLE && playback::capture(2048, &actor) == KILN_ERR_UNAVAILABLE,
        "playback: a ledger alone cannot qualify actor capture before world reads are ready");
    fake.ecs = KILN_WORLD_CAP_ECS_READ;
    KilnCapRow row{};
    row.size = sizeof row;
    row.name = {"world.ecs_read", sizeof("world.ecs_read") - 1};
    row.state = KILN_CAP_AVAILABLE;
    if (fake.changed) fake.changed(&row, KILN_CAP_CHANGE_SET, nullptr);
    say(identity() == KILN_CAP_AVAILABLE && playback::capture(2048, &actor) == KILN_OK,
        "playback: a later world ready callback qualifies the same binding");
    uint32_t a = 100, b = 200;
    auto write = [&] { return playback::locomotion(&actor, &a, &b, &a, &b); };
    ++fake.generation;
    say(write() == KILN_ECS_ERR_STALE, "playback: reuse of the actor id invalidates the old target");
    fake.generation = 0;
    KilnPaTarget other{};
    say(playback::capture(2048, &other) == KILN_ERR_UNAVAILABLE, "playback: no incarnation refuses capture");
    fake.generation = 1;
    ++fake.session;
    say(write() == KILN_ECS_ERR_STALE, "playback: switching worlds invalidates the old target");
    fake.session = 1;
    fake.covered = false;
    say(write() == KILN_ERR_UNAVAILABLE && playback::capture(2048, &other) == KILN_ERR_UNAVAILABLE &&
        playback::capture(1, &other) == KILN_OK && fake.locomotion[0] == 10 && fake.locomotion[1] == 20,
        "playback: ledger loss blocks actor writes even before world withdraws the row, players still work");
    fake.covered = true;
    playback::bind(&fake.api, 1, &fake.assets, nullptr);
    say(identity() == KILN_CAP_AVAILABLE, "playback: a world already ready at bind qualifies actor capture");
    const bool cap_ok = playback::capture(1, &target) == KILN_OK;
    fake.players.header.size = offsetof(KilnPlayersApi, raw_slot);
    playback::bind(&fake.api, 1, &fake.assets, nullptr);
    say(playback::capture(1, &other) != KILN_OK && playback::capture(2048, &other) == KILN_OK,
        "playback: a short player table cannot qualify a login and leaves nonplayer identity intact");
    fake.players.header.size = sizeof fake.players;
    playback::bind(&fake.api, 1, &fake.assets, nullptr);
    KilnPaFrame frame{};
    KilnPaSequence idle{}, queued{};
    const uint32_t p1 = fnv_guid(pose1_id), p2 = fnv_guid(pose2_id);

    uint32_t rest = 30, walk = 40;
    playback::load_layouts(build_db(true, true, true, BadLayout::Locomotion));
    say(playback::locomotion(&target, &rest, &walk, &rest, &walk) == KILN_ERR_UNAVAILABLE &&
        fake.locomotion[0] == 10 && fake.locomotion[1] == 20,
        "playback: overlapping locomotion fields refuse the exchange before writing");
    for (const auto malformed : {BadLayout::Runtime, BadLayout::TriggerType, BadLayout::Playback,
                                 BadLayout::ActiveAlias, BadLayout::NoAim, BadLayout::StateType, BadLayout::PlaybackType}) {
        playback::load_layouts(build_db(true, true, true, malformed));
        say(playback::sequence_frame(&target, &frame) == KILN_ERR_UNAVAILABLE,
            "playback: refuse ambiguous tickets, nested states and unavailable actor flags");
    }
    playback::load_layouts(db);
    say(playback::locomotion(&target, &rest, &walk, &rest, &walk) == KILN_OK && rest == 10 && walk == 20 &&
        fake.locomotion[0] == 30 && fake.locomotion[1] == 40,
        "playback: in-place locomotion exchange writes both requested values and returns the previous pair");
    fake.world.in_program = []() -> uint32_t { return 1; };
    say(playback::sequence_change(&target, 42, &idle, &queued) == KILN_ERR_WRONG_THREAD,
        "playback: reject in-program requests before consulting the boot registry");
    fake.world.in_program = []() -> uint32_t { return 0; };
    const bool idle_ok = cap_ok && playback::sequence_frame(&target, &frame) == KILN_OK && frame.playing == 0 &&
                         playback::sequence_change(&target, p1, &idle, &queued) == KILN_OK && queued.id == p1;
    say(idle_ok, "playback: idle player reports playing=0 and starts saddle pose");

    KilnPaSequence cancel = queued;
    say(playback::sequence_change(&target, 0, &cancel, &cancel) == KILN_OK && !cancel.id &&
        playback::sequence_frame(&target, &frame) == KILN_OK && !frame.pending.id,
        "playback: an in-place ticket cancels its own pending trigger");

    // Simulate pose1 active on Actor, input cleared
    std::memset(fake.input_buf, 0, sizeof fake.input_buf);
    fake.actor_buf[8] = 1;  // playbackContext.state = IsActive
    std::memcpy(fake.actor_buf + 16, &queued.id, 4);
    std::memcpy(fake.actor_buf + 24, &queued.time, 8);
    std::memcpy(fake.actor_buf + 32, &queued.call, 1);

    KilnPaSequence swapped{};
    const bool swap_ok = playback::sequence_frame(&target, &frame) == KILN_OK && frame.playing == 1 &&
                         frame.active.id == p1 &&
                         playback::sequence_change(&target, p2, &queued, &swapped) == KILN_OK &&
                         swapped.id == p2 && fake.last_trigger == KILN_SEQUENCE_TRIGGER_ABORT_OVERRIDE;
    say(swap_ok, "playback: active pose swaps directly to next gait pose in one step");

    // Simulate Aim aborting pose (IsActive=0, stale runtime id still in Actor) while InRangeCombat is set
    std::memset(fake.input_buf, 0, sizeof fake.input_buf);
    fake.actor_buf[8] = 0;  // IsActive = 0
    const uint64_t in_ranged = uint64_t{1} << 25;
    std::memcpy(fake.actor_buf + 0, &in_ranged, 8);
    KilnPaSequence ignored{};
    const bool aim_ok = playback::sequence_frame(&target, &frame) == KILN_OK &&
                        frame.playing == 1 && frame.active.id == 0 &&
                        playback::sequence_change(&target, p1, &idle, &ignored) == KILN_ECS_ERR_CONFLICT &&
                        playback::sequence_change(&target, 0, &queued, &ignored) == KILN_ECS_ERR_CONFLICT;
    say(aim_ok, "playback: InRangeCombat reports playing=1 with empty active ticket and blocks pose re-trigger");

    // Simulate FireEaseOut via RangedWeapon.stateMachine.currentState = 4 (even if StateFlag bits were cleared)
    const uint64_t zero64 = 0;
    std::memcpy(fake.actor_buf + 0, &zero64, 8);
    fake.ranged_buf[0] = 4;  // FireEaseOut
    const bool easeout_ok = playback::sequence_frame(&target, &frame) == KILN_OK &&
                            frame.playing == 1 && frame.active.id == 0 &&
                            playback::sequence_change(&target, p1, &idle, &ignored) == KILN_ECS_ERR_CONFLICT;
    say(easeout_ok, "playback: RangedWeapon FireEaseOut reports playing=1 and prevents FireEaseOut deadlock");

    // Simulate returning to Holster (0): pose resumes cleanly
    fake.ranged_buf[0] = 0;  // Holster
    KilnPaSequence resumed{};
    const bool holster_ok = playback::sequence_frame(&target, &frame) == KILN_OK && frame.playing == 0 &&
                            playback::sequence_change(&target, p1, &idle, &resumed) == KILN_OK && resumed.id == p1;
    say(holster_ok, "playback: returning to Holster clears playing=0 and allows pose resume");

    // Simulate active pose coinciding with RangedWeapon Aim: direct swap must conflict, explicit stop still succeeds
    std::memset(fake.input_buf, 0, sizeof fake.input_buf);
    fake.actor_buf[8] = 1;  // IsActive = 1
    std::memcpy(fake.actor_buf + 16, &resumed.id, 4);
    std::memcpy(fake.actor_buf + 24, &resumed.time, 8);
    std::memcpy(fake.actor_buf + 32, &resumed.call, 1);
    fake.ranged_buf[0] = 1;  // Aim
    KilnPaSequence stopped{};
    const bool swap_blocked_by_ranged =
        playback::sequence_change(&target, p2, &resumed, &ignored) == KILN_ECS_ERR_CONFLICT &&
        playback::sequence_change(&target, 0, &resumed, &stopped) == KILN_OK &&
        stopped.id == fnv_guid(stop_id);
    say(swap_blocked_by_ranged, "playback: direct swap conflicts while RangedWeapon is non-Holster, while stop still succeeds");

    // Simulate pending direct swap cancelled before engine consumes it while previous pose is still active:
    // clearing pending must succeed without stopping active, and an immediate stop/swap of previous must succeed.
    {
        std::memset(fake.input_buf, 0, sizeof fake.input_buf);
        std::memset(fake.actor_buf, 0, sizeof fake.actor_buf);
        fake.ranged_buf[0] = 0;
        KilnPaSequence s1{}, s2{}, cleared{}, s_stop{};
        bool pending_cancel_ok = playback::sequence_change(&target, p1, &idle, &s1) == KILN_OK && s1.id == p1;
        // s1 becomes active on Actor
        std::memset(fake.input_buf, 0, sizeof fake.input_buf);
        fake.actor_buf[8] = 1;
        std::memcpy(fake.actor_buf + 16, &s1.id, 4);
        std::memcpy(fake.actor_buf + 24, &s1.time, 8);
        std::memcpy(fake.actor_buf + 32, &s1.call, 1);
        // Queue direct swap s1 -> s2 (s2 is now pending in input_buf while s1 remains active in actor_buf)
        pending_cancel_ok = pending_cancel_ok && playback::sequence_change(&target, p2, &s1, &s2) == KILN_OK && s2.id == p2;
        // The live slot can change before the next Pre scan advances joined_step.
        ++fake.live_account;
        const auto lost = playback::sequence_change(&target, 0, &s2, &cleared);
        --fake.live_account;
        say(lost == KILN_ERR_NOT_FOUND && playback::sequence_frame(&target, &frame) == KILN_OK && frame.pending.id == p2,
            "playback: a stale roster cannot cancel a replacement player's pending animation");
        // The same player slot on a later join must not consume the previous connection's cancellation.
        ++fake.joined_step;
        const bool stale = playback::sequence_change(&target, 0, &s2, &cleared) == KILN_ECS_ERR_STALE;
        --fake.joined_step;
        say(stale && playback::sequence_frame(&target, &frame) == KILN_OK && frame.pending.id == p2,
            "playback: late cancellation never clears a rejoined rider's matching pending ticket");
        // Cancel pending s2: clears input_buf, leaves s1 active, then stopping s1 queues stop_id cleanly
        pending_cancel_ok = pending_cancel_ok &&
                            playback::sequence_change(&target, 0, &s2, &cleared) == KILN_OK && cleared.id == 0 &&
                            playback::sequence_frame(&target, &frame) == KILN_OK &&
                            frame.pending.id == 0 && frame.active.id == p1 && frame.playing == 1 &&
                            playback::sequence_change(&target, 0, &s1, &s_stop) == KILN_OK &&
                            s_stop.id == fnv_guid(stop_id);
        say(pending_cancel_ok, "playback: cancelling pending swap clears input and allows immediate stop of previous active pose");
    }

    // An existing component with unknown layout is not evidence that the native animation finished.
    for (bool missing_enum : {false, true}) {
        std::memset(fake.input_buf, 0, sizeof fake.input_buf);
        std::memset(fake.actor_buf, 0, sizeof fake.actor_buf);
        fake.ranged_buf[0] = 4;
        fake.ranged_size = missing_enum ? sizeof fake.ranged_buf : sizeof fake.ranged_buf - 1;
        if (missing_enum) playback::load_layouts(build_db(true, true, false));
        const auto call = fake.next_call;
        say(playback::sequence_frame(&target, &frame) == KILN_OK && frame.playing && !frame.active.id &&
            playback::sequence_change(&target, p1, &idle, &ignored) == KILN_ECS_ERR_CONFLICT && fake.next_call == call,
            missing_enum ? "playback: missing Holster mapping blocks pose re-entry" :
                           "playback: mismatched animation component size blocks pose re-entry");
    }
    fake.ranged_size = sizeof fake.ranged_buf;
    fake.ranged_buf[0] = 0;
    playback::load_layouts(build_db(true, true, true, BadLayout::HolsterAlias));
    say(playback::sequence_frame(&target, &frame) == KILN_OK && frame.playing &&
        playback::sequence_change(&target, p1, &idle, &ignored) == KILN_ECS_ERR_CONFLICT,
        "playback: Holster sharing the FireEaseOut value blocks pose re-entry");
    playback::load_layouts(db);

    // Simulate actor without RangedWeapon component (creatures / non-ranged actors)
    std::memset(fake.input_buf, 0, sizeof fake.input_buf);
    std::memset(fake.actor_buf, 0, sizeof fake.actor_buf);
    fake.ranged_buf[0] = 4;  // ignored because has_ranged=false
    fake.has_ranged = false;
    KilnPaSequence no_ranged_queued{};
    const bool no_ranged_ok = playback::sequence_frame(&target, &frame) == KILN_OK && frame.playing == 0 &&
                              playback::sequence_change(&target, p1, &idle, &no_ranged_queued) == KILN_OK &&
                              no_ranged_queued.id == p1;
    fake.has_ranged = true;
    say(no_ranged_ok, "playback: actors without RangedWeapon component report playing=0 and play cleanly");

    return all;
}
}
int main(int argc, char** argv) {
    if (argc != 2 && argc != 4) return 2;
    root = argv[1];
    fs::remove_all(root);
    fs::create_directories(root + "/mods/a/assets");
    std::ofstream(root + "/mods/a/kiln.mod.json") << R"({"id":"a","side":"both","clients":"mod"})";
    std::ofstream(root + "/mods/a/assets/player-states.json") << R"({"format":1,"states":{"slash":{"clip":"slash","like":"Parry_FullBody"}}})";
    assets.header.size = sizeof assets;
    assets.when_resources_ready = ready;
    assets.resource_read = res_read;
    assets.resource_put = res_put;
    assets.ref_declare = ref_declare;
    api.path = path;
    api.service = service;
    api.log = log;
    api.subscribe_tick = tick;
    api.side = side;
    g_api = &api;
    g_assets = &assets;
    KilnTypesApi types{};
    types.header.size = sizeof types;
    g_types = &types;
    std::string why;
    uint32_t code = 0;
    const bool incomplete = !build_types(&why, &code) && code == KILN_CAP_REASON_SERVICE_MISSING;
    g_types = nullptr;
    std::cout << (incomplete ? "PASS" : "FAIL") << " boot layout loading refuses an incomplete type table" << std::endl;
    auto define = [](ojson generation, ojson duration) {
        const auto json = ojson{{"mod", "a"}, {"name", "idle"}, {"generation", generation}, {"duration", duration},
                                {"state", "55555555-5555-5555-5555-555555555555"}}.dump();
        return t_define({json.data(), json.size()}, nullptr, 0, nullptr);
    };
    const bool numbers = define(1, 0x1'0000'003cULL) == KILN_ERR_INVALID_ARGUMENT &&
                         define(1, 60.5) == KILN_ERR_INVALID_ARGUMENT &&
                         define(true, 60) == KILN_ERR_INVALID_ARGUMENT &&
                         define(-1, 60) == KILN_ERR_INVALID_ARGUMENT &&
                         define(1.5, 60) == KILN_ERR_INVALID_ARGUMENT && g_actor_sequences.empty() &&
                         define(1, 60) == KILN_OK && g_actor_sequences.size() == 1;
    std::cout << (numbers ? "PASS" : "FAIL") << " boot declarations require bounded integer ticks and unsigned generations" << std::endl;
    g_actor_sequences.clear();
    on_ready(nullptr);
    const bool ok = callbacks == 1 && g_started && g_state == KILN_PA_OFF && g_off_reason.find("kiln.types") != std::string::npos;
    std::cout << (ok ? "PASS" : "FAIL") << " synchronous assets-ready callback completes and publishes status" << std::endl;
    // INT3 (G12's seam): mod a's state is an asset reference of its own, a:animation/slash, in the player's graph
    bool ref = false;
    for (const std::string& r : refs) {
        const auto j = nlohmann::json::parse(r, nullptr, false);
        ref = ref || (j.is_object() && j.value("id", "") == "a:animation/slash" && j.value("kind", "") == "animation" &&
                      j.value("asset", "") == std::string("game:animation/") + kPlayerGraph && j.value("mod", "") == "a" &&
                      j.value("state", "").rfind("refused: ", 0) == 0);
    }
    std::cout << (ref ? "PASS" : "FAIL") << " a mod's player state is declared as the asset reference a:animation/slash" << std::endl;
    // A definition can quote the service's own words. Only a failure of the merge makes a state unavailable.
    g_mods.clear(); g_states.clear(); g_kept.clear(); g_errors.clear(); g_folders.clear(); g_dir_of.clear();
    g_started = false;
    std::ofstream(root + "/mods/a/assets/player-states.json") << R"({"format":1,"states":{
        "bad":{"clip":"x","like":"Parry_FullBody","kind":"pose","broken: the merge is off: key":1},
        "good":{"clip":"x","like":"Parry_FullBody","kind":"pose"}}})";
    logged.clear();
    on_ready(nullptr);
    const auto mixed_status = ojson::parse(status_text()).at("states");
    const bool mixed = g_kept.size() == 2 && g_kept[0].status == KILN_PA_REFUSED && g_kept[1].status == KILN_PA_UNAVAILABLE &&
        mixed_status.at(0).at("status") == "refused" && mixed_status.at(1).at("status") == "unavailable" &&
        logged.find("mod a, state bad: unknown keys broken: the merge is off: key") != std::string::npos &&
        logged.find("the game's graph is untouched, 1 state(s) unavailable") != std::string::npos;
    std::cout << (mixed ? "PASS" : "FAIL") << " individual refusals and merge failure agree across lookup, status and log" << std::endl;
    // A refused put takes back only the live state, leaving the definition error alone.
    if (g_states.size() == 2) {
        g_states[1].status = "live";
        g_states[1].merge_unavailable = false;
        take_back("put refused");
        keep_states();
    }
    const bool revoked = g_kept.size() == 2 && g_kept[0].status == KILN_PA_REFUSED && g_kept[1].status == KILN_PA_UNAVAILABLE &&
        std::string_view(g_kept[1].reason.ptr, g_kept[1].reason.len).ends_with("the merge is off: put refused");
    std::cout << (revoked ? "PASS" : "FAIL") << " taking back the graph preserves individual refusals" << std::endl;
    // A malformed definitions file must retain its named states as Refused in the public lookup.
    g_mods.clear(); g_states.clear(); g_kept.clear(); g_errors.clear(); g_folders.clear(); g_dir_of.clear();
    g_started = false; callbacks = 0;
    std::ofstream(root + "/mods/a/assets/player-states.json") << R"({"format":1,"states":{"slash":{"clip":"slash","like":"Parry_FullBody"},"guard": )";
    on_ready(nullptr);
    KilnPaState found{}; found.size = sizeof found;
    const bool malformed = t_mod_state(KilnStr{"a", 1}, KilnStr{"slash", 5}, &found) == KILN_OK &&
        found.status == KILN_PA_REFUSED && std::string_view(found.reason.ptr, found.reason.len).find("player-states.json") != std::string::npos &&
        g_row_text.find("no state in") == std::string::npos;
    std::cout << (malformed ? "PASS" : "FAIL") << " malformed definitions remain Refused through PlayerAnimStates lookup" << std::endl;
    const auto unreadable = refused_file("not json", "a", "player-states.json: invalid JSON");
    const bool sentinel = unreadable.states.size() == 1 && unreadable.states[0].name == "<file>" && unreadable.states[0].status == "refused";
    std::cout << (sentinel ? "PASS" : "FAIL") << " wholly unreadable file has a visible Refused file entry" << std::endl;
    g_mods.clear(); g_states.clear(); g_kept.clear(); g_errors.clear(); g_folders.clear(); g_dir_of.clear(); g_started = false;
    std::ofstream(root + "/mods/a/kiln.mod.json") << R"({"side":"both","clients":"mod"})";
    on_ready(nullptr);
    found.size = sizeof found;
    const bool manifest = t_mod_state(KilnStr{"a", 1}, KilnStr{"slash", 5}, &found) == KILN_OK && found.status == KILN_PA_REFUSED &&
        std::string_view(found.reason.ptr, found.reason.len).find("no \"id\"") != std::string::npos;
    std::cout << (manifest ? "PASS" : "FAIL") << " unreadable manifest uses folder identity and preserves the refusal" << std::endl;
    const bool villager = argc == 4 ? villager_tests(argv[2], argv[3]) : true;
    const bool playback_ok = playback_tests();
    // Multiple OnBoot poses from one mod must fold into a single ModStates entry so Merger does not refuse them as duplicates.
    g_mods.clear(); g_states.clear(); g_kept.clear(); g_errors.clear(); g_folders.clear(); g_dir_of.clear();
    g_boot_poses.clear(); boot_committed_mods.clear();
    boot_api.header.size = sizeof boot_api;
    boot_api.owner_state = &boot_owner_state;
    g_api = &api;
    fs::create_directories(root + "/mods/wh");
    std::ofstream(root + "/mods/wh/kiln.mod.json") << R"({"id":"kiln-warhorse","side":"both","clients":"mod"})";
    g_folders.push_back(root + "/mods/wh");
    boot_committed_mods["kiln-warhorse"] = 1;
    g_boot_poses[{"kiln-warhorse", "saddle"}] = {1, {{"clip", "clip_a"}, {"like", "SM_Main/Parry_FullBody"}, {"kind", "pose"}, {"blendIn", 0.15}}};
    g_boot_poses[{"kiln-warhorse", "saddle_trot"}] = {1, {{"clip", "clip_b"}, {"like", "SM_Main/Parry_FullBody"}, {"kind", "pose"}, {"blendIn", 0.15}}};
    g_boot_poses[{"kiln-warhorse", "saddle_gallop"}] = {1, {{"clip", "clip_c"}, {"like", "SM_Main/Parry_FullBody"}, {"kind", "pose"}, {"blendIn", 0.15}}};
    merge_boot_poses();
    auto no_facts = [](const std::string&) -> std::optional<ClipFacts> { return std::nullopt; };
    const MergeResult merged_3 = merge(GraphSource{}, TypeDb{}, g_mods, no_facts);
    bool multi_pose = g_mods.size() == 1 && g_mods[0].mod == "kiln-warhorse" && g_mods[0].states.size() == 3 &&
        merged_3.report.value("graph", "") == "off" && merged_3.states.size() == 3 &&
        std::all_of(merged_3.states.begin(), merged_3.states.end(), [](const State& st) {
            return st.merge_unavailable && st.reason && st.reason->find("given more than once") == std::string::npos;
        });
    // Coexistence with player-states.json: non-colliding OnBoot pose appends to the same ModStates, colliding name is shadowed.
    g_mods.clear(); g_boot_poses.clear();
    g_mods.push_back(load_bytes(R"({"format":1,"states":{"wave":{"clip":"clip_w","like":"Parry_FullBody"}}})",
        "kiln-warhorse", std::string("both"), std::string("mod"), "player-states.json"));
    g_boot_poses[{"kiln-warhorse", "wave"}] = {1, {{"clip", "clip_dup"}, {"like", "SM_Main/Parry_FullBody"}, {"kind", "pose"}, {"blendIn", 0.15}}};
    g_boot_poses[{"kiln-warhorse", "saddle"}] = {1, {{"clip", "clip_a"}, {"like", "SM_Main/Parry_FullBody"}, {"kind", "pose"}, {"blendIn", 0.15}}};
    merge_boot_poses();
    multi_pose = multi_pose && g_mods.size() == 1 && g_mods[0].states.size() == 2 &&
        g_mods[0].states[0].name == "wave" && g_mods[0].states[1].name == "saddle";
    refs.clear();
    g_assets = &assets;
    g_states = merge(GraphSource{}, TypeDb{}, g_mods, no_facts).states;
    declare_state_refs();
    const auto source_for = [](const char* id) {
        for (const auto& text : refs) {
            const auto entry = ojson::parse(text);
            if (entry.at("id") == id) return entry.at("source").get<std::string>();
        }
        return std::string{};
    };
    const bool origins = source_for("kiln-warhorse:animation/wave") == "file:assets/player-states.json" &&
                         source_for("kiln-warhorse:animation/saddle") == "code";
    std::cout << (origins ? "PASS" : "FAIL") << " asset references keep file and OnBoot origins within one mod" << std::endl;
    // Coexistence with a malformed player-states.json (<file> sentinel): file refusal stays, OnBoot poses are not refused as duplicates.
    g_mods.clear(); g_boot_poses.clear();
    g_mods.push_back(refused_file("{ broken json", "kiln-warhorse", "not strict JSON"));
    g_boot_poses[{"kiln-warhorse", "saddle"}] = {1, {{"clip", "clip_a"}, {"like", "SM_Main/Parry_FullBody"}, {"kind", "pose"}, {"blendIn", 0.15}}};
    g_boot_poses[{"kiln-warhorse", "saddle_trot"}] = {1, {{"clip", "clip_b"}, {"like", "SM_Main/Parry_FullBody"}, {"kind", "pose"}, {"blendIn", 0.15}}};
    merge_boot_poses();
    const MergeResult merged_sentinel = merge(GraphSource{}, TypeDb{}, g_mods, no_facts);
    multi_pose = multi_pose && g_mods.size() == 1 && g_mods[0].states.size() == 3 &&
        merged_sentinel.report.value("graph", "") == "off" && merged_sentinel.states.size() == 3 &&
        !merged_sentinel.states[0].merge_unavailable && merged_sentinel.states[1].merge_unavailable && merged_sentinel.states[2].merge_unavailable &&
        merged_sentinel.states[0].name == "<file>" && merged_sentinel.states[0].reason &&
        merged_sentinel.states[0].reason->find("not strict JSON") != std::string::npos &&
        merged_sentinel.states[1].reason && merged_sentinel.states[1].reason->find("given more than once") == std::string::npos &&
        merged_sentinel.states[2].reason && merged_sentinel.states[2].reason->find("given more than once") == std::string::npos;
    // Duplicate player-states.json files remain separate so Merger still rejects them, while OnBoot poses fold into one source entry.
    g_mods.clear(); g_boot_poses.clear();
    g_mods.push_back(load_bytes(R"({"format":1,"states":{"a":{"clip":"c1","like":"Parry_FullBody"}}})",
        "kiln-warhorse", std::string("both"), std::string("mod"), "a/player-states.json"));
    g_mods.push_back(load_bytes(R"({"format":1,"states":{"b":{"clip":"c2","like":"Parry_FullBody"}}})",
        "kiln-warhorse", std::string("both"), std::string("mod"), "b/player-states.json"));
    g_boot_poses[{"kiln-warhorse", "saddle"}] = {1, {{"clip", "clip_a"}, {"like", "SM_Main/Parry_FullBody"}, {"kind", "pose"}, {"blendIn", 0.15}}};
    g_boot_poses[{"kiln-warhorse", "saddle_trot"}] = {1, {{"clip", "clip_b"}, {"like", "SM_Main/Parry_FullBody"}, {"kind", "pose"}, {"blendIn", 0.15}}};
    merge_boot_poses();
    const MergeResult merged_dup = merge(GraphSource{}, TypeDb{}, g_mods, no_facts);
    multi_pose = multi_pose && g_mods.size() == 3 && g_mods[2].states.size() == 2 &&
        merged_dup.report.value("graph", "") == "untouched" && merged_dup.states.size() == 4 &&
        std::all_of(merged_dup.states.begin(), merged_dup.states.end(), [](const State& st) {
            return st.reason && st.reason->find("mod kiln-warhorse is given more than once (OnBoot player pose, a/player-states.json, b/player-states.json)") != std::string::npos;
        });
    std::cout << (multi_pose ? "PASS" : "FAIL") << " multiple OnBoot poses from one mod merge into one ModStates entry" << std::endl;
    g_mods.clear(); g_boot_poses.clear(); boot_committed_mods.clear();
    g_started = false;
    g_caps = nullptr;
    auto both_off = [] {
        auto status = ojson::parse(std::ifstream(root + "/state/playeranim/status.json"));
        return status.at("state") == "off" && status.at("villager").at("state") == "off" &&
               status.at("villager").at("reason") == status.at("reason");
    };
    g_vstate.store(KILN_PA_WAITING);
    assets.when_resources_ready = [](void(KILN_CALL*)(void*), void*) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    on_ready(nullptr);
    const bool persisted = both_off();
    std::cout << (persisted ? "PASS" : "FAIL") << " failed resource subscription writes both graph failures to status.json" << std::endl;
    const bool with_file = define(1, 60) == KILN_ERR_UNAVAILABLE && g_actor_sequences.empty();
    g_mods.clear();
    g_started = false;
    fs::remove(root + "/mods/a/assets/player-states.json");
    on_ready(nullptr);
    const bool closed = with_file && define(1, 60) == KILN_ERR_UNAVAILABLE && g_actor_sequences.empty();
    std::cout << (closed ? "PASS" : "FAIL") << " failed resource subscription closes boot declarations" << std::endl;
    g_started = false;
    g_vstate.store(KILN_PA_WAITING);
    assets.when_resources_ready = nullptr;
    on_ready(nullptr);
    const bool missing = both_off();
    std::cout << (missing ? "PASS" : "FAIL") << " missing resource callbacks write both graph failures to status.json" << std::endl;
    // No player-states.json anywhere. A committed pose still needs an unload notice.
    g_started = false;
    g_folders.clear(); g_dir_of.clear(); g_watched.clear(); g_states.clear(); g_errors.clear();
    watch_tick = nullptr;
    assets.when_resources_ready = ready;
    boot_committed_mods["kiln-warhorse"] = 1;
    g_boot_poses[{"kiln-warhorse", "saddle"}] = {1, {{"clip", "clip_a"}, {"like", "SM_Main/Parry_FullBody"}, {"kind", "pose"}}};
    logged.clear();
    on_ready(nullptr);
    // the documented line (docs/kiln/modding/animations.md) that mods/tests/player-anim-test looks for
    const bool no_file_line = logged.find("playeranim: no mod defines a player state in a player-states.json: the game's graph is "
                                          "untouched unless a mod defines a pose in OnBoot\n") != std::string::npos;
    std::cout << (no_file_line ? "PASS" : "FAIL") << " no player-states.json logs the documented line" << std::endl;
    g_mods_last = read_mods_state(R"({"pid":42,"mods":[{"id":"kiln-warhorse","state":"loaded"}]})", 42);
    const fs::path mods_file = root + "/state/mods.json";
    fs::create_directories(mods_file.parent_path());
    std::ofstream(mods_file) << R"({"pid":42,"mods":[]})";
    fs::last_write_time(mods_file, fs::file_time_type::clock::now() + std::chrono::seconds(1));
    if (watch_tick) watch_tick(nullptr, nullptr);
    const bool watched = g_changes.size() == 1 && g_changes[0].starts_with("mod kiln-warhorse is gone");
    std::cout << (watched ? "PASS" : "FAIL") << " OnBoot-only pose author unload is reported" << std::endl;
    fs::remove_all(root);
    return persisted && missing && no_file_line && watched && incomplete && closed && numbers && ok && ref && malformed && sentinel && manifest &&
           villager && playback_ok && mixed && revoked && origins && multi_pose ? 0 : 1;
}
